using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Cheriva.ParentApp.Services;

namespace Cheriva.ParentApp.Views;

public partial class CameraViewerWindow : Window
{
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
