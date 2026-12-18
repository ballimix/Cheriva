using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using FlashCap;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Captures the child PC's webcam into lightweight JPEG frames (~12 FPS) ONLY after explicit user consent.
/// </summary>
public sealed class ChildCameraCaptureService : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ImageCodecInfo _jpegCodec;
    private CaptureDevice? _device;
    private DateTime _lastFrameUtc = DateTime.MinValue;
    private bool _disposed;

    public ChildCameraCaptureService()
    {
        _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public static bool HasCamera()
    {
        try
        {
            var devices = new CaptureDevices();
            return devices.EnumerateDescriptors().Any(d => d.Characteristics.Length > 0);
        }
        catch
        {
            return false;
        }
    }

    public event Action<byte[]>? FrameCaptured;

    public async Task<(bool Success, string? Error)> TryStartAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();

            lock (_gate)
            {
                if (_disposed)
                    return (false, "Camera service is closed.");
            }

            var devices = new CaptureDevices();
            var descriptor = devices.EnumerateDescriptors().FirstOrDefault(d => d.Characteristics.Length > 0);
            if (descriptor is null)
                return (false, "No camera detected on child PC.");

            var candidates = descriptor.Characteristics
                .Where(c => c.PixelFormat != PixelFormats.Unknown && c.Width > 0 && c.Height > 0)
                .OrderBy(c => c.PixelFormat == PixelFormats.JPEG ? 0 : 1)
                .ThenBy(c => Math.Abs(c.Width - 640) + Math.Abs(c.Height - 480))
                .ToList();

            if (candidates.Count == 0)
                candidates = descriptor.Characteristics.ToList();

            Exception? lastEx = null;
            foreach (var characteristics in candidates)
            {
                CaptureDevice? device = null;
                try
                {
                    device = await descriptor.OpenAsync(
                        characteristics,
                        TranscodeFormats.Auto,
                        bufferScope =>
                        {
                            byte[] raw;
                            try
                            {
                                raw = bufferScope.Buffer.ExtractImage();
                            }
                            finally
                            {
                                bufferScope.ReleaseNow();
                            }

                            var now = DateTime.UtcNow;
                            if (raw.Length == 0 || (now - _lastFrameUtc).TotalMilliseconds < 80)
                                return Task.CompletedTask;
                            _lastFrameUtc = now;

                            try
                            {
                                if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xD8 && raw.Length <= 80_000)
                                {
                                    FrameCaptured?.Invoke(raw);
                                    return Task.CompletedTask;
                                }

                                using var inMs = new MemoryStream(raw);
                                using var img = Image.FromStream(inMs);
                                int targetW = Math.Min(640, img.Width);
                                int targetH = (int)Math.Round(img.Height * (targetW / (double)Math.Max(1, img.Width)));

                                using var bmp = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
                                using (var g = Graphics.FromImage(bmp))
                                {
                                    g.InterpolationMode = InterpolationMode.Low;
                                    g.CompositingQuality = CompositingQuality.HighSpeed;
                                    g.DrawImage(img, 0, 0, targetW, targetH);
                                }

                                using var outMs = new MemoryStream();
                                using var encParams = new EncoderParameters(1);
                                encParams.Param[0] = new EncoderParameter(Encoder.Quality, 45L);
                                bmp.Save(outMs, _jpegCodec, encParams);
                                FrameCaptured?.Invoke(outMs.ToArray());
                            }
                            catch { }

                            return Task.CompletedTask;
                        });

                    await device.StartAsync();

                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            _ = device.DisposeAsync();
                            return (false, "Camera service is closed.");
                        }
                        _device = device;
                    }

                    return (true, null);
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (device is not null)
                    {
                        try { await device.DisposeAsync(); } catch { }
                    }
                }
            }

            return (false, $"Child camera is not reachable: {lastEx?.Message ?? "No supported format"}");
        }
        catch (Exception ex)
        {
            await StopInternalAsync();
            return (false, $"Child camera is not reachable: {ex.Message}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        CaptureDevice? dev;
        lock (_gate)
        {
            dev = _device;
            _device = null;
        }

        if (dev is not null)
        {
            try { await dev.StopAsync(); } catch { }
            try { await dev.DisposeAsync(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _ = StopAsync();
    }
}
