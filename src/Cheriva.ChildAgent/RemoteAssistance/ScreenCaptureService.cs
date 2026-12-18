using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Captures the active desktop screen into lightweight JPEG frames with reusable buffers,
/// remote cursor overlay, fast change detection, and adaptive quality/resolution support.
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    private readonly object _captureLock = new();
    private readonly ImageCodecInfo _jpegCodec;
    private readonly long _defaultQuality;
    private readonly int _defaultMaxWidth;
    private readonly MemoryStream _jpegStream = new(128 * 1024);

    private Bitmap? _rawBitmap;
    private Graphics? _rawGraphics;
    private int _rawWidth;
    private int _rawHeight;

    private Bitmap? _scaledBitmap;
    private Graphics? _scaledGraphics;
    private int _scaledWidth;
    private int _scaledHeight;

    private ulong _lastFrameHash;
    private bool _hasLastFrameHash;
    private bool _disposed;

    public long DefaultQuality => _defaultQuality;
    public int DefaultMaxWidth => _defaultMaxWidth;

    public ScreenCaptureService(long jpegQuality = 50, int maxWidth = 1280)
    {
        _defaultQuality = Math.Clamp(jpegQuality, 20, 95);
        _defaultMaxWidth = Math.Clamp(maxWidth, 640, 2560);
        _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public void ResetChangeDetector()
    {
        lock (_captureLock)
        {
            _hasLastFrameHash = false;
            _lastFrameHash = 0;
        }
    }

    public byte[]? CaptureJpegFrame() =>
        CaptureJpegFrame(forceKeyframe: true, qualityOverride: null, maxWidthOverride: null);

    public byte[]? CaptureJpegFrame(bool forceKeyframe, long? qualityOverride = null, int? maxWidthOverride = null)
    {
        lock (_captureLock)
        {
            if (_disposed) return null;

            try
            {
                Rectangle bounds = SystemInformation.VirtualScreen;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    bounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
                if (bounds.Width <= 0 || bounds.Height <= 0) return null;

                EnsureRawBuffer(bounds.Width, bounds.Height);
                _rawGraphics!.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

                DrawCursorOverlay(_rawGraphics, bounds.Location);

                int targetMaxWidth = Math.Clamp(maxWidthOverride ?? _defaultMaxWidth, 640, 2560);
                Bitmap target = _rawBitmap!;

                if (bounds.Width > targetMaxWidth)
                {
                    int newHeight = Math.Max(1, (int)Math.Round(bounds.Height * (targetMaxWidth / (double)bounds.Width)));
                    EnsureScaledBuffer(targetMaxWidth, newHeight);
                    _scaledGraphics!.DrawImage(_rawBitmap!, 0, 0, targetMaxWidth, newHeight);
                    target = _scaledBitmap!;
                }

                ulong frameHash = ComputeFastFrameHash(target);
                if (!forceKeyframe && _hasLastFrameHash && frameHash == _lastFrameHash)
                {
                    return null;
                }
                _lastFrameHash = frameHash;
                _hasLastFrameHash = true;

                long quality = Math.Clamp(qualityOverride ?? _defaultQuality, 20, 95);
                _jpegStream.SetLength(0);
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
                target.Save(_jpegStream, _jpegCodec, encParams);
                return _jpegStream.ToArray();
            }
            catch
            {
                return null;
            }
        }
    }

    private void EnsureRawBuffer(int width, int height)
    {
        if (_rawBitmap is not null && _rawWidth == width && _rawHeight == height)
            return;

        _rawGraphics?.Dispose();
        _rawBitmap?.Dispose();
        _rawBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        _rawGraphics = Graphics.FromImage(_rawBitmap);
        _rawWidth = width;
        _rawHeight = height;
        _hasLastFrameHash = false;
    }

    private void EnsureScaledBuffer(int width, int height)
    {
        if (_scaledBitmap is not null && _scaledWidth == width && _scaledHeight == height)
            return;

        _scaledGraphics?.Dispose();
        _scaledBitmap?.Dispose();
        _scaledBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        _scaledGraphics = Graphics.FromImage(_scaledBitmap);
        _scaledGraphics.InterpolationMode = InterpolationMode.Bilinear;
        _scaledGraphics.CompositingQuality = CompositingQuality.HighSpeed;
        _scaledGraphics.PixelOffsetMode = PixelOffsetMode.Half;
        _scaledWidth = width;
        _scaledHeight = height;
        _hasLastFrameHash = false;
    }

    private static ulong ComputeFastFrameHash(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;
            ulong hash = fnvOffset;

            int stride = Math.Abs(data.Stride);
            int rowBytes = bmp.Width * 3;
            byte[] rowBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                int rowStep = Math.Max(1, bmp.Height / 120);
                int colStep = Math.Max(3, (rowBytes / 160) * 3);

                for (int y = 0; y < bmp.Height; y += rowStep)
                {
                    IntPtr rowPtr = IntPtr.Add(data.Scan0, y * stride);
                    Marshal.Copy(rowPtr, rowBuf, 0, rowBytes);
                    for (int x = 0; x + 2 < rowBytes; x += colStep)
                    {
                        uint px = (uint)(rowBuf[x] | (rowBuf[x + 1] << 8) | (rowBuf[x + 2] << 16));
                        hash ^= px;
                        hash *= fnvPrime;
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rowBuf);
            }

            return hash;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static void DrawCursorOverlay(Graphics g, Point virtualOrigin)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
            return;

        IntPtr hIcon = CopyIcon(ci.hCursor);
        if (hIcon == IntPtr.Zero) return;

        try
        {
            int drawX = ci.ptScreenPos.x - virtualOrigin.X;
            int drawY = ci.ptScreenPos.y - virtualOrigin.Y;

            if (GetIconInfo(hIcon, out var iconInfo))
            {
                drawX -= iconInfo.xHotspot;
                drawY -= iconInfo.yHotspot;
                if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
                if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
            }

            IntPtr hdc = g.GetHdc();
            try
            {
                DrawIconEx(hdc, drawX, drawY, hIcon, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed) return;
            _disposed = true;
            _scaledGraphics?.Dispose();
            _scaledBitmap?.Dispose();
            _rawGraphics?.Dispose();
            _rawBitmap?.Dispose();
            _jpegStream.Dispose();
        }
    }

    private const int CURSOR_SHOWING = 0x00000001;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
