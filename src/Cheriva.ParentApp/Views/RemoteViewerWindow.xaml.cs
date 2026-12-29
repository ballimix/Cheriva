using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cheriva.ParentApp.Services;
using Cheriva.Shared.Models;

namespace Cheriva.ParentApp.Views;

public partial class RemoteViewerWindow : Window
{
    private const double PipMinWidth = 140;
    private const double PipMinHeight = 95;
    private const double PipDefaultMargin = 18;

    private readonly ParentRelayClient _relay;
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly object _sessionLock = new();
    private readonly CancellationTokenSource _windowCts = new();
    private readonly HashSet<ushort> _pressedKeys = [];
    private readonly RemoteAudioPlayer _audioPlayer = new();

    private readonly Channel<byte[]> _frameChannel = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Channel<(Guid SessionId, RemoteInputEvent Event)> _inputChannel =
        Channel.CreateUnbounded<(Guid, RemoteInputEvent)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private Guid _sessionId;
    private Guid? _cameraSessionId;
    private RemoteAssistanceMode _requestedMode;
    private bool _interactiveActive;
    private bool _unlockPending;
    private bool _audioEnabled;
    private bool _isStreamPaused;
    private bool _isFullScreen;
    private WindowState _restoreState = WindowState.Normal;
    private DateTime _lastMoveSentUtc = DateTime.MinValue;

    // PiP Camera drag & positioning state
    private bool _pipPositioned;
    private bool _isDraggingPip;
    private Point _pipDragStartMouse;
    private double _pipDragStartLeft;
    private double _pipDragStartTop;

    private BitmapImage? _pendingFrame;
    private int _uiRenderScheduled;

    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M 1,1 L 9,1 L 9,9 L 1,9 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M 1,3 L 7,3 L 7,9 L 1,9 Z M 3,3 L 3,1 L 9,1 L 9,7 L 7,7");

    private static readonly Geometry LockedGeometry = Geometry.Parse(
        "M18,8H17V6A5,5 0 0,0 7,6V8H6A2,2 0 0,0 4,10V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V10A2,2 0 0,0 18,8M8.9,6C8.9,4.29 10.29,2.9 12,2.9C13.71,2.9 15.1,4.29 15.1,6V8H8.9V6M18,20H6V10H18V20Z");
    private static readonly Geometry UnlockedGeometry = Geometry.Parse(
        "M18,8H17V6A5,5 0 0,0 7,6H8.9A3.1,3.1 0 0,1 12,2.9A3.1,3.1 0 0,1 15.1,6V8H6A2,2 0 0,0 4,10V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V10A2,2 0 0,0 18,8M18,20H6V10H18V20Z");

    private static readonly BitmapImage MuteIcon = LoadAssetIcon("mute.png");
    private static readonly BitmapImage SoundLowIcon = LoadAssetIcon("sound1.png");
    private static readonly BitmapImage SoundHighIcon = LoadAssetIcon("sound2.png");

    private static BitmapImage LoadAssetIcon(string fileName)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri($"pack://application:,,,/Assets/{fileName}", UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public RemoteViewerWindow(
        ParentRelayClient relay,
        string deviceId,
        string deviceName,
        Guid sessionId,
        RemoteAssistanceMode mode)
    {
        InitializeComponent();
        _relay = relay;
        _deviceId = deviceId;
        _deviceName = deviceName;
        _sessionId = sessionId;
        _requestedMode = mode;
        _interactiveActive = false; // Always starts locked (View-Only)

        Title = $"Cheriva — {deviceName}";
        _audioPlayer.Gain = (float)(StreamVolumeSlider.Value / 100.0);
        UpdateLockUi(isUnlocked: false, pending: false);
        UpdateSoundUi();
        UpdatePauseUi();

        StateChanged += (_, _) =>
        {
            if (_isFullScreen) return;
            bool isMax = WindowState == WindowState.Maximized;
            RootGrid.Margin = isMax ? new Thickness(7) : new Thickness(0);
            MaxRestoreIcon.Data = isMax ? RestoreGeometry : MaximizeGeometry;
            MaxRestoreBtn.ToolTip = isMax ? "Restore" : "Maximize";
        };

        Activated += (_, _) =>
        {
            // Keep any open CameraViewerWindow in the prior layer above the stream window (especially in fullscreen)
            CameraViewerWindow.BringAllToFront();
        };

        _relay.ScreenFrameReceived += OnScreenFrameReceived;
        _relay.AudioFrameReceived += OnAudioFrameReceived;
        _relay.ConsentReceived += OnConsentReceived;
        _relay.SessionRevokedOnLock += OnSessionRevoked;
        _relay.SessionTerminated += OnSessionTerminated;
        _relay.ErrorReceived += OnRelayError;
        _relay.ChildCameraConsentReceived += OnViewerCameraConsent;
        _relay.ChildCameraFrameReceived += OnViewerCameraFrame;
        _relay.ChildCameraStopped += OnViewerCameraStopped;

        _ = Task.Run(() => RunFrameDecodeLoopAsync(_windowCts.Token));
        _ = Task.Run(() => RunInputSendLoopAsync(_windowCts.Token));

        Closed += async (_, _) =>
        {
            ReleaseAllPressedKeys();
            _audioPlayer.Dispose();
            _relay.ScreenFrameReceived -= OnScreenFrameReceived;
            _relay.AudioFrameReceived -= OnAudioFrameReceived;
            _relay.ConsentReceived -= OnConsentReceived;
            _relay.SessionRevokedOnLock -= OnSessionRevoked;
            _relay.SessionTerminated -= OnSessionTerminated;
            _relay.ErrorReceived -= OnRelayError;
            _relay.ChildCameraConsentReceived -= OnViewerCameraConsent;
            _relay.ChildCameraFrameReceived -= OnViewerCameraFrame;
            _relay.ChildCameraStopped -= OnViewerCameraStopped;
            if (_cameraSessionId.HasValue)
                await _relay.StopChildCameraAsync(_deviceId, _cameraSessionId.Value);

            Guid closingSessionId;
            lock (_sessionLock) closingSessionId = _sessionId;

            _frameChannel.Writer.TryComplete();
            _inputChannel.Writer.TryComplete();
            _windowCts.Cancel();

            await _relay.TerminateRemoteSessionAsync(_deviceId, closingSessionId);
        };
    }

    private void UpdateLockUi(bool isUnlocked, bool pending = false)
    {
        bool paused;
        lock (_sessionLock) paused = _isStreamPaused;
        string pausedSuffix = paused ? " — Paused" : string.Empty;

        if (pending)
        {
            LockIconPath.Data = LockedGeometry;
            LockIconPath.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            LockLabel.Text = "Unlocking...";
            SessionBanner.Text = $"{_deviceName} — Unlocking full control...{pausedSuffix}";
        }
        else if (isUnlocked)
        {
            LockIconPath.Data = UnlockedGeometry;
            LockIconPath.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            LockLabel.Text = "Unlocked (Full Access)";
            SessionBanner.Text = $"{_deviceName} — Interactive Control Active{pausedSuffix}";
        }
        else
        {
            LockIconPath.Data = LockedGeometry;
            LockIconPath.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            LockLabel.Text = "View Mode";
            SessionBanner.Text = $"{_deviceName} — View Mode{pausedSuffix}";
        }
    }

    private void UpdatePauseUi()
    {
        bool paused;
        bool unlocked;
        bool pending;
        lock (_sessionLock)
        {
            paused = _isStreamPaused;
            unlocked = _interactiveActive;
            pending = _unlockPending;
        }

        if (paused)
        {
            PauseStreamBtn.Content = "Resume";
            PauseStreamBtn.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)); // Amber
            PauseStreamBtn.ToolTip = "Resume live stream video and audio";
        }
        else
        {
            PauseStreamBtn.Content = "Pause";
            PauseStreamBtn.Background = new SolidColorBrush(Color.FromRgb(38, 38, 38));
            PauseStreamBtn.ToolTip = "Freeze/pause stream video and audio";
        }

        UpdateLockUi(unlocked, pending);
    }

    private void OnPauseToggleClick(object sender, RoutedEventArgs e)
    {
        bool nowPaused;
        bool audioEnabled;
        lock (_sessionLock)
        {
            _isStreamPaused = !_isStreamPaused;
            nowPaused = _isStreamPaused;
            audioEnabled = _audioEnabled;
        }

        if (nowPaused)
        {
            _audioPlayer.Stop();
        }
        else if (audioEnabled)
        {
            _audioPlayer.Gain = (float)(StreamVolumeSlider.Value / 100.0);
            _audioPlayer.Start();
        }

        UpdatePauseUi();
        ScreenImage.Focus();
    }

    private void UpdateSoundUi()
    {
        if (SoundIconImage is null || SoundToggleBtn is null || StreamVolumeSlider is null) return;

        int vol = (int)Math.Round(StreamVolumeSlider.Value);
        StreamVolumeSlider.ToolTip = $"Stream volume ({vol}%)";

        bool enabled;
        lock (_sessionLock) enabled = _audioEnabled;

        if (!enabled || vol <= 0)
        {
            SoundIconImage.Source = MuteIcon;
            SoundToggleBtn.ToolTip = enabled
                ? "Stream sound at 0% (click to mute)"
                : "Stream sound off (click to unmute)";
        }
        else if (vol < 50)
        {
            SoundIconImage.Source = SoundLowIcon;
            SoundToggleBtn.ToolTip = $"Stream sound on ({vol}%) — click to mute";
        }
        else
        {
            SoundIconImage.Source = SoundHighIcon;
            SoundToggleBtn.ToolTip = $"Stream sound on ({vol}%) — click to mute";
        }
    }

    private void OnStreamVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _audioPlayer.Gain = (float)(e.NewValue / 100.0);
        UpdateSoundUi();
    }

    private async void OnSoundToggleClick(object sender, RoutedEventArgs e)
    {
        bool enableNow;
        bool paused;
        Guid sid;
        lock (_sessionLock)
        {
            _audioEnabled = !_audioEnabled;
            enableNow = _audioEnabled;
            paused = _isStreamPaused;
            sid = _sessionId;
        }

        if (enableNow)
        {
            if (StreamVolumeSlider.Value <= 0)
                StreamVolumeSlider.Value = 50;
            _audioPlayer.Gain = (float)(StreamVolumeSlider.Value / 100.0);
            if (!paused)
                _audioPlayer.Start();
        }
        else
        {
            _audioPlayer.Stop();
        }

        UpdateSoundUi();
        await _relay.SetRemoteAudioAsync(_deviceId, sid, enableNow);
        ScreenImage.Focus();
    }

    private void OnAudioFrameReceived(Guid sessionId, byte[] pcmBytes)
    {
        Guid activeSid;
        bool enabled;
        bool paused;
        lock (_sessionLock)
        {
            activeSid = _sessionId;
            enabled = _audioEnabled;
            paused = _isStreamPaused;
        }

        if (!enabled || paused || sessionId != activeSid) return;
        _audioPlayer.AddSamplesAndGetLevel(pcmBytes);
    }

    private async void OnLockToggleClick(object sender, RoutedEventArgs e) =>
        await ToggleLockAsync();

    private async Task ToggleLockAsync()
    {
        Guid oldSessionId;
        Guid nextSessionId = Guid.NewGuid();
        bool unlocking;

        lock (_sessionLock)
        {
            if (_unlockPending) return;
            oldSessionId = _sessionId;
            _sessionId = nextSessionId;
            unlocking = !_interactiveActive;

            if (unlocking)
            {
                _requestedMode = RemoteAssistanceMode.Interactive;
                _unlockPending = true;
                _interactiveActive = false;
            }
            else
            {
                _requestedMode = RemoteAssistanceMode.ViewOnly;
                _unlockPending = false;
                _interactiveActive = false;
            }
        }

        if (unlocking)
        {
            UpdateLockUi(isUnlocked: false, pending: true);
            await _relay.StartRemoteSessionAsync(_deviceId, RemoteAssistanceMode.Interactive, nextSessionId);
            await _relay.TerminateRemoteSessionAsync(_deviceId, oldSessionId);
        }
        else
        {
            ReleaseAllPressedKeys();
            UpdateLockUi(isUnlocked: false, pending: false);
            await _relay.StartRemoteSessionAsync(_deviceId, RemoteAssistanceMode.ViewOnly, nextSessionId);
            await _relay.TerminateRemoteSessionAsync(_deviceId, oldSessionId);
        }
    }

    private void ToggleFullScreen()
    {
        ReleaseAllPressedKeys();
        _isFullScreen = !_isFullScreen;

        if (_isFullScreen)
        {
            _restoreState = WindowState;
            RootGrid.Margin = new Thickness(0);
            TitleBarGrid.Visibility = Visibility.Collapsed;
            ControlToolbar.Visibility = Visibility.Collapsed;
            TitleBarRow.Height = new GridLength(0);
            ViewerChrome.CaptionHeight = 0;
            ViewerChrome.ResizeBorderThickness = new Thickness(0);
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            Topmost = true;
            // Ensure any open camera window remains in the layer above fullscreen stream
            Dispatcher.InvokeAsync(CameraViewerWindow.BringAllToFront, DispatcherPriority.Render);
        }
        else
        {
            Topmost = false;
            ResizeMode = ResizeMode.CanResize;
            ViewerChrome.CaptionHeight = 36;
            ViewerChrome.ResizeBorderThickness = new Thickness(6);
            TitleBarRow.Height = new GridLength(36);
            TitleBarGrid.Visibility = Visibility.Visible;
            ControlToolbar.Visibility = Visibility.Visible;
            WindowState = WindowState.Normal;
            if (_restoreState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
                RootGrid.Margin = new Thickness(7);
                MaxRestoreIcon.Data = RestoreGeometry;
                MaxRestoreBtn.ToolTip = "Restore";
            }
            else
            {
                RootGrid.Margin = new Thickness(0);
                MaxRestoreIcon.Data = MaximizeGeometry;
                MaxRestoreBtn.ToolTip = "Maximize";
            }
        }

        Dispatcher.InvokeAsync(ClampPipWithinCanvas, DispatcherPriority.Render);
        ScreenImage.Focus();
    }

    private void OnScreenFrameReceived(Guid sessionId, byte[] jpegBytes)
    {
        Guid activeSid;
        bool paused;
        lock (_sessionLock)
        {
            activeSid = _sessionId;
            paused = _isStreamPaused;
        }
        if (sessionId != activeSid || paused) return;

        // Latest-frame-wins: drops stale frames instead of queuing UI-thread decodes.
        _frameChannel.Writer.TryWrite(jpegBytes);
    }

    private async Task RunFrameDecodeLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (byte[] jpegBytes in _frameChannel.Reader.ReadAllAsync(ct))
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

                    Interlocked.Exchange(ref _pendingFrame, bmp);
                    if (Interlocked.Exchange(ref _uiRenderScheduled, 1) == 0)
                    {
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            Interlocked.Exchange(ref _uiRenderScheduled, 0);
                            bool paused;
                            lock (_sessionLock) paused = _isStreamPaused;
                            var frame = Interlocked.Exchange(ref _pendingFrame, null);
                            if (frame is not null && !paused)
                                ScreenImage.Source = frame;
                        }, DispatcherPriority.Render);
                    }
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunInputSendLoopAsync(CancellationToken ct)
    {
        try
        {
            var reader = _inputChannel.Reader;
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var item))
                {
                    // Coalesce consecutive MouseMove events in the queue so pointer tracking never lags behind.
                    if (item.Event.Kind == RemoteInputKind.MouseMove)
                    {
                        while (reader.TryPeek(out var next) &&
                               next.SessionId == item.SessionId &&
                               next.Event.Kind == RemoteInputKind.MouseMove)
                        {
                            reader.TryRead(out item);
                        }
                    }

                    await _relay.SendInputEventAsync(item.SessionId, item.Event, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void EnqueueInput(RemoteInputEvent evt)
    {
        Guid sid;
        lock (_sessionLock)
        {
            if (!_interactiveActive) return;
            sid = _sessionId;
        }
        _inputChannel.Writer.TryWrite((sid, evt));
    }

    private void ReleaseAllPressedKeys()
    {
        ushort[] keys;
        Guid sid;
        lock (_sessionLock)
        {
            if (_pressedKeys.Count == 0) return;
            keys = [.. _pressedKeys];
            _pressedKeys.Clear();
            sid = _sessionId;
        }

        foreach (ushort vk in keys)
        {
            _inputChannel.Writer.TryWrite((sid, new RemoteInputEvent(RemoteInputKind.KeyUp, 0, 0, 0, 0, vk, true)));
        }
    }

    private async void OnConsentReceived(RemoteSessionConsentResponse consent)
    {
        Guid activeSid;
        lock (_sessionLock) activeSid = _sessionId;
        if (consent.SessionId != activeSid.ToString("D")) return;

        await Dispatcher.InvokeAsync(async () =>
        {
            RemoteAssistanceMode reqMode;
            bool audioWasEnabled;
            lock (_sessionLock)
            {
                _unlockPending = false;
                reqMode = _requestedMode;
                audioWasEnabled = _audioEnabled;
            }

            if (reqMode != RemoteAssistanceMode.Interactive)
            {
                lock (_sessionLock) _interactiveActive = false;
                UpdateLockUi(isUnlocked: false);
                if (consent.Approved && audioWasEnabled)
                    await _relay.SetRemoteAudioAsync(_deviceId, activeSid, true);
                return;
            }

            if (consent.Approved)
            {
                lock (_sessionLock) _interactiveActive = true;
                UpdateLockUi(isUnlocked: true);
                ScreenImage.Focus();
                if (audioWasEnabled)
                    await _relay.SetRemoteAudioAsync(_deviceId, activeSid, true);
            }
            else
            {
                lock (_sessionLock)
                {
                    _requestedMode = RemoteAssistanceMode.ViewOnly;
                    _interactiveActive = false;
                }
                UpdateLockUi(isUnlocked: false);
                SessionBanner.Text = $"{_deviceName} — Unlock declined ({consent.Reason ?? "declined"}). Staying in View Mode.";
                Guid fallbackSid = await _relay.StartRemoteSessionAsync(_deviceId, RemoteAssistanceMode.ViewOnly);
                lock (_sessionLock) _sessionId = fallbackSid;
            }
        });
    }

    private void OnSessionRevoked(string sessionId, string reason)
    {
        Guid activeSid;
        lock (_sessionLock) activeSid = _sessionId;
        if (sessionId != activeSid.ToString("D")) return;

        Dispatcher.Invoke(() =>
        {
            ReleaseAllPressedKeys();
            _audioPlayer.Stop();
            lock (_sessionLock)
            {
                _requestedMode = RemoteAssistanceMode.ViewOnly;
                _interactiveActive = false;
                _unlockPending = false;
                _audioEnabled = false;
                _isStreamPaused = false;
            }
            UpdatePauseUi();
            UpdateSoundUi();
            MessageBox.Show(reason, "Session Revoked", MessageBoxButton.OK, MessageBoxImage.Warning);
            Close();
        });
    }

    private void OnRelayError(string msg) =>
        Dispatcher.Invoke(() => SessionBanner.Text = $"{_deviceName} — {msg}");

    private void OnSessionTerminated(string sessionId)
    {
        Guid activeSid;
        lock (_sessionLock) activeSid = _sessionId;
        if (sessionId != activeSid.ToString("D")) return;
        Dispatcher.Invoke(Close);
    }

    private (double X, double Y) NormalizeCoords(MouseEventArgs e)
    {
        var pos = e.GetPosition(ScreenImage);
        double w = Math.Max(1, ScreenImage.ActualWidth);
        double h = Math.Max(1, ScreenImage.ActualHeight);
        return (Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));
    }

    private void OnScreenMouseMove(object sender, MouseEventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastMoveSentUtc).TotalMilliseconds < 16) return;
        _lastMoveSentUtc = now;
        var (x, y) = NormalizeCoords(e);
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.MouseMove, x, y, 0, 0, 0, false));
    }

    private void OnScreenMouseDown(object sender, MouseButtonEventArgs e)
    {
        ScreenImage.Focus();
        var (x, y) = NormalizeCoords(e);
        int btn = e.ChangedButton == MouseButton.Right ? 2 : e.ChangedButton == MouseButton.Middle ? 1 : 0;
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.MouseDown, x, y, btn, 0, 0, false));
    }

    private void OnScreenMouseUp(object sender, MouseButtonEventArgs e)
    {
        var (x, y) = NormalizeCoords(e);
        int btn = e.ChangedButton == MouseButton.Right ? 2 : e.ChangedButton == MouseButton.Middle ? 1 : 0;
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.MouseUp, x, y, btn, 0, 0, false));
    }

    private void OnScreenMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (x, y) = NormalizeCoords(e);
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.MouseWheel, x, y, 0, e.Delta, 0, false));
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Alt+Enter toggles true edge-to-edge full screen (navigation buttons and taskbar hidden)
        if (key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            e.Handled = true;
            if (!e.IsRepeat) ToggleFullScreen();
            return;
        }

        // F3 toggles lock/unlock remote access
        if (key == Key.F3)
        {
            e.Handled = true;
            if (!e.IsRepeat) _ = ToggleLockAsync();
            return;
        }

        // F4 toggles child camera PiP overlay
        if (key == Key.F4)
        {
            e.Handled = true;
            if (!e.IsRepeat) _ = ToggleViewerCameraAsync();
            return;
        }

        bool active;
        lock (_sessionLock) active = _interactiveActive;
        if (!active) return;

        ushort vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        e.Handled = true;
        lock (_sessionLock) _pressedKeys.Add(vk);
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.KeyDown, 0, 0, 0, 0, vk, false));
    }

    private void OnWindowKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.F3 || key == Key.F4 || (key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Alt) != 0))
        {
            e.Handled = true;
            return;
        }

        bool active;
        lock (_sessionLock) active = _interactiveActive;
        if (!active) return;

        ushort vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        e.Handled = true;
        lock (_sessionLock) _pressedKeys.Remove(vk);
        EnqueueInput(new RemoteInputEvent(RemoteInputKind.KeyUp, 0, 0, 0, 0, vk, true));
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) =>
        ReleaseAllPressedKeys();

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_isFullScreen)
        {
            ToggleFullScreen();
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    // ==================== MOVABLE & RESIZABLE PiP CAMERA ====================

    private void PlacePipDefaultBottomRight()
    {
        double canvasW = PipCanvas.ActualWidth;
        double canvasH = PipCanvas.ActualHeight;
        if (canvasW <= 0 || canvasH <= 0) return;

        double left = Math.Max(0, canvasW - CameraPipBorder.Width - PipDefaultMargin);
        double top = Math.Max(0, canvasH - CameraPipBorder.Height - PipDefaultMargin);
        Canvas.SetLeft(CameraPipBorder, left);
        Canvas.SetTop(CameraPipBorder, top);
        _pipPositioned = true;
    }

    private void ClampPipWithinCanvas()
    {
        if (CameraPipBorder.Visibility != Visibility.Visible) return;
        double canvasW = PipCanvas.ActualWidth;
        double canvasH = PipCanvas.ActualHeight;
        if (canvasW <= 0 || canvasH <= 0) return;

        if (!_pipPositioned)
        {
            PlacePipDefaultBottomRight();
            return;
        }

        double width = Math.Clamp(CameraPipBorder.Width, PipMinWidth, Math.Max(PipMinWidth, canvasW));
        double height = Math.Clamp(CameraPipBorder.Height, PipMinHeight, Math.Max(PipMinHeight, canvasH));
        CameraPipBorder.Width = width;
        CameraPipBorder.Height = height;

        double left = Canvas.GetLeft(CameraPipBorder);
        double top = Canvas.GetTop(CameraPipBorder);
        if (double.IsNaN(left)) left = canvasW - width - PipDefaultMargin;
        if (double.IsNaN(top)) top = canvasH - height - PipDefaultMargin;

        Canvas.SetLeft(CameraPipBorder, Math.Clamp(left, 0, Math.Max(0, canvasW - width)));
        Canvas.SetTop(CameraPipBorder, Math.Clamp(top, 0, Math.Max(0, canvasH - height)));
    }

    private void OnViewerSurfaceSizeChanged(object sender, SizeChangedEventArgs e) =>
        ClampPipWithinCanvas();

    private void OnCameraPipMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsDescendantOf(dep, CameraPipResizeThumb))
            return;

        _isDraggingPip = true;
        _pipDragStartMouse = e.GetPosition(PipCanvas);
        double left = Canvas.GetLeft(CameraPipBorder);
        double top = Canvas.GetTop(CameraPipBorder);
        _pipDragStartLeft = double.IsNaN(left) ? 0 : left;
        _pipDragStartTop = double.IsNaN(top) ? 0 : top;
        CameraPipBorder.CaptureMouse();
        e.Handled = true;
    }

    private void OnCameraPipMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingPip) return;

        Point current = e.GetPosition(PipCanvas);
        double dx = current.X - _pipDragStartMouse.X;
        double dy = current.Y - _pipDragStartMouse.Y;

        double maxLeft = Math.Max(0, PipCanvas.ActualWidth - CameraPipBorder.Width);
        double maxTop = Math.Max(0, PipCanvas.ActualHeight - CameraPipBorder.Height);

        Canvas.SetLeft(CameraPipBorder, Math.Clamp(_pipDragStartLeft + dx, 0, maxLeft));
        Canvas.SetTop(CameraPipBorder, Math.Clamp(_pipDragStartTop + dy, 0, maxTop));
        e.Handled = true;
    }

    private void OnCameraPipMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingPip) return;
        _isDraggingPip = false;
        CameraPipBorder.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnCameraPipResizeDelta(object sender, DragDeltaEventArgs e)
    {
        double left = Canvas.GetLeft(CameraPipBorder);
        double top = Canvas.GetTop(CameraPipBorder);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double maxW = Math.Max(PipMinWidth, PipCanvas.ActualWidth - left);
        double maxH = Math.Max(PipMinHeight, PipCanvas.ActualHeight - top);

        CameraPipBorder.Width = Math.Clamp(CameraPipBorder.Width + e.HorizontalChange, PipMinWidth, maxW);
        CameraPipBorder.Height = Math.Clamp(CameraPipBorder.Height + e.VerticalChange, PipMinHeight, maxH);
        e.Handled = true;
    }

    private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
    {
        DependencyObject? current = child;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    // ==================== STREAM WINDOW CAMERA TOGGLE ====================

    private async void OnCameraToggleClick(object sender, RoutedEventArgs e) =>
        await ToggleViewerCameraAsync();

    private async Task ToggleViewerCameraAsync()
    {
        if (_cameraSessionId.HasValue)
        {
            var sid = _cameraSessionId.Value;
            ResetViewerCameraUi();
            await _relay.StopChildCameraAsync(_deviceId, sid);
            return;
        }

        Guid camSid = Guid.NewGuid();
        _cameraSessionId = camSid;
        CameraToggleBtn.Content = "Waiting...";
        await _relay.StartChildCameraAsync(_deviceId, camSid);
    }

    private void OnViewerCameraConsent(ChildCameraConsentPayload consent)
    {
        if (!_cameraSessionId.HasValue || consent.SessionId != _cameraSessionId.Value.ToString("D"))
            return;

        Dispatcher.Invoke(() =>
        {
            if (!consent.CameraAvailable)
            {
                ResetViewerCameraUi();
                string msg = consent.Reason ?? "Child camera is not available or not reachable.";
                MessageBox.Show(this, msg, "Camera Not Available", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!consent.Approved)
            {
                ResetViewerCameraUi();
                SessionBanner.Text = consent.Reason ?? "Child declined camera access.";
                return;
            }

            CameraToggleBtn.Content = "Camera On";
            CameraToggleBtn.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            CameraPipBorder.Visibility = Visibility.Visible;
            if (!_pipPositioned)
                PlacePipDefaultBottomRight();
            else
                ClampPipWithinCanvas();
        });
    }

    private void OnViewerCameraFrame(Guid sessionId, byte[] jpegBytes)
    {
        if (_cameraSessionId != sessionId) return;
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
                CameraPipImage.Source = bmp;
            }
            catch { }
        });
    }

    private void OnViewerCameraStopped(Guid sessionId)
    {
        if (_cameraSessionId == sessionId)
            Dispatcher.Invoke(ResetViewerCameraUi);
    }

    private void ResetViewerCameraUi()
    {
        _cameraSessionId = null;
        _isDraggingPip = false;
        if (CameraPipBorder.IsMouseCaptured)
            CameraPipBorder.ReleaseMouseCapture();
        CameraPipBorder.Visibility = Visibility.Collapsed;
        CameraPipImage.Source = null;
        CameraToggleBtn.Content = "Camera";
        CameraToggleBtn.Background = new SolidColorBrush(Color.FromRgb(38, 38, 38));
    }

    private void OnEndSessionClick(object sender, RoutedEventArgs e) => Close();
}
