using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Cheriva.ParentApp.Services;

namespace Cheriva.ParentApp.Views;

public partial class CameraViewerWindow : Window
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly ParentRelayClient _relay;
    private readonly string _deviceId;
    private readonly Guid _sessionId;
    private readonly Action _onClosedCallback;

    public CameraViewerWindow(ParentRelayClient relay, string deviceId, string deviceName, Guid sessionId, Action onClosedCallback)
    {
        InitializeComponent();
        _relay = relay;
        _deviceId = deviceId;
        _sessionId = sessionId;
        _onClosedCallback = onClosedCallback;

        Topmost = true;
        Title = $"Cheriva — {deviceName} Camera";
        CameraBanner.Text = $"{deviceName} — Live Camera";

        _relay.ChildCameraFrameReceived += OnCameraFrameReceived;
        _relay.ChildCameraStopped += OnCameraStopped;

        Closed += async (_, _) =>
        {
            _relay.ChildCameraFrameReceived -= OnCameraFrameReceived;
            _relay.ChildCameraStopped -= OnCameraStopped;
            _onClosedCallback();
            await _relay.StopChildCameraAsync(_deviceId, _sessionId);
        };
    }

    public void BringAboveFullscreen()
    {
        Topmost = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    public static void BringAllToFront()
    {
        if (Application.Current is null) return;
        foreach (Window win in Application.Current.Windows)
        {
            if (win is CameraViewerWindow cam && cam.IsVisible)
            {
                cam.BringAboveFullscreen();
            }
        }
    }

    private void OnCameraFrameReceived(Guid sessionId, byte[] jpegBytes)
    {
        if (sessionId != _sessionId) return;
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                using var ms = new MemoryStream(jpegBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                CameraImage.Source = bmp;
            }
            catch { }
        });
    }

    private void OnCameraStopped(Guid sessionId)
    {
        if (sessionId == _sessionId)
            Dispatcher.Invoke(Close);
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => Close();
}
