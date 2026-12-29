using System.IO;
using System.Threading.Channels;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Extensions.Configuration;
using Cheriva.ParentApp.Services;
using Cheriva.ParentApp.ViewModels;
using Cheriva.Shared.Models;

namespace Cheriva.ParentApp.Views;

public partial class MainWindow : Window
{
    private readonly ParentRelayClient _relay;
    private readonly LocalCacheService _cache;
    private readonly MainViewModel _vm;
    private readonly double _lockedAspectRatio;
    private readonly ParentMicCaptureService _parentMic = new();
    private readonly RemoteAudioPlayer _childMicPlayer = new();
    private Guid? _activeChildMicSessionId;
    private string? _activeChildMicDeviceId;
    private Guid? _activeChildCameraSessionId;
    private string? _activeChildCameraDeviceId;
    private CameraViewerWindow? _cameraWindow;
    private Guid? _activeVoiceSessionId;
    private string? _activeVoiceDeviceId;
    private CancellationTokenSource? _voiceCts;

    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M 1,1 L 9,1 L 9,9 L 1,9 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M 1,3 L 7,3 L 7,9 L 1,9 Z M 3,3 L 3,1 L 9,1 L 9,7 L 7,7");

    public MainWindow()
    {
        InitializeComponent();

        // Size window to ~60% of the user's screen work area and lock its aspect ratio
        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Round(workArea.Width * 0.77));
        Height = Math.Max(MinHeight, Math.Round(workArea.Height * 0.78));
        _lockedAspectRatio = Width / Height;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        };

        StateChanged += (_, _) =>
        {
            bool isMax = WindowState == WindowState.Maximized;
            RootGrid.Margin = isMax ? new Thickness(7) : new Thickness(0);
            MaxRestoreIcon.Data = isMax ? RestoreGeometry : MaximizeGeometry;
            MaxRestoreBtn.ToolTip = isMax ? "Restore" : "Maximize";
        };

        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("parent.appsettings.json", optional: true)
            .Build();

        var section = config.GetSection("ParentApp");
        string wsUrl = section["RelayWebSocketUrl"] ?? "wss://localhost:8443/ws/parent";
        string httpUrl = section["RelayHttpBaseUrl"] ?? "https://localhost:8443";
        string thumb = section["PinnedCertThumbprint"] ?? "";
        string dbPath = section["DatabasePath"] ?? "%LOCALAPPDATA%\\Cheriva\\ParentApp\\parent_cache.db";

        _relay = new ParentRelayClient(wsUrl, httpUrl, thumb);
        _cache = new LocalCacheService(dbPath);

        _vm = new MainViewModel(_relay, _cache);
        DataContext = _vm;

        _parentMic.Gain = (float)_vm.ParentVoiceGain;
        _childMicPlayer.Gain = (float)_vm.ChildMicGain;
        _vm.ParentVoiceGainChanged += gain => _parentMic.Gain = gain;
        _vm.ChildMicGainChanged += gain => _childMicPlayer.Gain = gain;
        _vm.ChildCameOnlineNotificationRequested += OnChildCameOnlineNotificationRequested;

        _vm.ChatMessages.CollectionChanged += (_, _) =>
            Dispatcher.InvokeAsync(() => ChatScrollViewer?.ScrollToEnd());

        Loaded += async (_, _) =>
        {
            string schema = Path.Combine(AppContext.BaseDirectory, "parent_schema.sql");
            if (File.Exists(schema))
                await _cache.InitializeAsync(schema);
        };

        _relay.ChildMicConsentReceived += OnChildMicConsentReceived;
        _relay.ChildMicFrameReceived += OnChildMicFrameReceived;
        _relay.ChildMicStopped += OnChildMicStopped;
        _relay.ChildCameraConsentReceived += OnChildCameraConsentReceived;

        Closed += async (_, _) =>
        {
            _vm.ChildCameOnlineNotificationRequested -= OnChildCameOnlineNotificationRequested;
            _relay.ChildMicConsentReceived -= OnChildMicConsentReceived;
            _relay.ChildMicFrameReceived -= OnChildMicFrameReceived;
            _relay.ChildMicStopped -= OnChildMicStopped;
            _relay.ChildCameraConsentReceived -= OnChildCameraConsentReceived;
            await StopViewingCameraAsync();
            await StopListeningChildMicAsync();
            await StopTalkingAsync();
            _childMicPlayer.Dispose();
            _parentMic.Dispose();
            _relay.Dispose();
        };
    }

    private void OnChildCameOnlineNotificationRequested(string deviceId, string displayName)
    {
        Dispatcher.Invoke(() =>
        {
            var toast = new OnlineNotificationWindow(displayName, () =>
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
                _vm.SelectDeviceById(deviceId);
            });
            toast.Show();
        });
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SIZING = 0x0214;
        if (msg == WM_SIZING && WindowState == WindowState.Normal)
        {
            var rect = Marshal.PtrToStructure<RECT>(lParam);
            int edge = wParam.ToInt32();
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            switch (edge)
            {
                case 1: // Left
                case 2: // Right
                    rect.Bottom = rect.Top + (int)Math.Round(width / _lockedAspectRatio);
                    break;
                case 3: // Top
                case 6: // Bottom
                    rect.Right = rect.Left + (int)Math.Round(height * _lockedAspectRatio);
                    break;
                case 4: // Top-Left
                case 5: // Top-Right
                    rect.Top = rect.Bottom - (int)Math.Round(width / _lockedAspectRatio);
                    break;
                case 7: // Bottom-Left
                case 8: // Bottom-Right
                    rect.Bottom = rect.Top + (int)Math.Round(width / _lockedAspectRatio);
                    break;
            }

            Marshal.StructureToPtr(rect, lParam, fDeleteOld: false);
            handled = true;
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) =>
        Close();

    private async void OnLoginClick(object sender, RoutedEventArgs e) =>
        await _vm.LoginAsync(EmailBox.Text, PasswordBox.Password, register: false);

    private async void OnRegisterClick(object sender, RoutedEventArgs e) =>
        await _vm.LoginAsync(EmailBox.Text, PasswordBox.Password, register: true);

    private void OnChatInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm.SendChatCommand.CanExecute(null))
        {
            _vm.SendChatCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnChildDropdownItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ComboBoxItem item && item.DataContext is DeviceItemViewModel device)
        {
            e.Handled = true;
            ChildSelectorComboBox.IsDropDownOpen = false;
            _vm.RequestRemoveDevice(device);
        }
    }

    private void OnCancelRemoveChildClick(object sender, RoutedEventArgs e) =>
        _vm.CancelRemoveDevice();

    private async void OnConfirmRemoveChildClick(object sender, RoutedEventArgs e) =>
        await _vm.ConfirmRemoveDeviceAsync();

    private async void OnPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.SelectedDevice is null || !_vm.SelectedDevice.IsOnline)
        {
            _vm.StatusMessage = "Selected child device is offline.";
            return;
        }

        Guid sessionId = Guid.NewGuid();
        var viewer = new RemoteViewerWindow(_relay, _vm.SelectedDevice.DeviceId, _vm.SelectedDevice.DisplayName, sessionId, RemoteAssistanceMode.ViewOnly);
        _vm.NotifyLiveViewerOpened();
        viewer.Closed += (_, _) => _vm.NotifyLiveViewerClosed();
        viewer.Show();
        CameraViewerWindow.BringAllToFront();
        await _relay.StartRemoteSessionAsync(_vm.SelectedDevice.DeviceId, RemoteAssistanceMode.ViewOnly, sessionId);
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        _vm.ChildNicknameInput = _vm.SelectedDevice?.DisplayName ?? string.Empty;
        _vm.ShowSettingsModal = true;
    }

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e) =>
        await _vm.SaveSettingsAsync();

    private void OnAddChildClick(object sender, RoutedEventArgs e) =>
        _vm.ShowAddChildModal = true;

    private void OnCopyPairingCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_vm.PairingCodeRaw)) return;
        try
        {
            Clipboard.SetText(_vm.PairingCodeRaw);
            _vm.PairingCodeCopiedText = "Copied to clipboard!";
        }
        catch
        {
            _vm.PairingCodeCopiedText = "Could not access clipboard. Please try again.";
        }
    }

    private void OnViewActivityLogClick(object sender, RoutedEventArgs e)
    {
        _vm.ShowActivityModal = true;
        if (_vm.RefreshReportsCommand.CanExecute(null))
            _vm.RefreshReportsCommand.Execute(null);
    }

    private async void OnTalkToggleClick(object sender, RoutedEventArgs e)
    {
        if (_activeVoiceSessionId.HasValue)
        {
            await StopTalkingAsync();
            return;
        }

        if (_vm.SelectedDevice is null || !_vm.SelectedDevice.IsOnline)
        {
            _vm.StatusMessage = "Selected child device is offline.";
            return;
        }

        _parentMic.Gain = (float)_vm.ParentVoiceGain;
        if (!_parentMic.TryStart(out string? err))
        {
            _vm.StatusMessage = err ?? "Microphone not available.";
            return;
        }

        string deviceId = _vm.SelectedDevice.DeviceId;
        Guid voiceSid = Guid.NewGuid();
        _activeVoiceSessionId = voiceSid;
        _activeVoiceDeviceId = deviceId;

        var cts = new CancellationTokenSource();
        _voiceCts = cts;
        var token = cts.Token;

        var outboundVoice = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        Action<byte[]> onMicChunk = chunk => outboundVoice.Writer.TryWrite(chunk);
        _parentMic.AudioCaptured += onMicChunk;

        TalkBtn.Content = "Talking... (Click to stop)";
        TalkBtn.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
        TalkBtn.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
        _vm.StatusMessage = $"Speaking to {_vm.SelectedDevice.DisplayName}...";

        await _relay.StartParentVoiceAsync(deviceId, voiceSid);

        _ = Task.Run(async () =>
        {
            uint seq = 0;
            try
            {
                await foreach (byte[] chunk in outboundVoice.Reader.ReadAllAsync(token))
                {
                    await _relay.SendParentVoiceFrameAsync(voiceSid, chunk, ++seq, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                _parentMic.AudioCaptured -= onMicChunk;
            }
        }, token);
    }

    private async Task StopTalkingAsync()
    {
        var sid = _activeVoiceSessionId;
        var devId = _activeVoiceDeviceId;
        _activeVoiceSessionId = null;
        _activeVoiceDeviceId = null;

        _parentMic.Stop();
        try { _voiceCts?.Cancel(); } catch { }
        _voiceCts?.Dispose();
        _voiceCts = null;

        TalkBtn.Content = "Talk to child";
        TalkBtn.ClearValue(BackgroundProperty);
        TalkBtn.ClearValue(ForegroundProperty);

        if (sid.HasValue && !string.IsNullOrEmpty(devId))
        {
            await _relay.StopParentVoiceAsync(devId, sid.Value);
            _vm.StatusMessage = "Voice stopped.";
        }
    }

    private async void OnListenMicToggleClick(object sender, RoutedEventArgs e)
    {
        if (_activeChildMicSessionId.HasValue)
        {
            await StopListeningChildMicAsync();
            return;
        }

        if (_vm.SelectedDevice is null || !_vm.SelectedDevice.IsOnline)
        {
            _vm.StatusMessage = "Selected child device is offline.";
            return;
        }

        Guid micSid = Guid.NewGuid();
        string deviceId = _vm.SelectedDevice.DeviceId;
        _activeChildMicSessionId = micSid;
        _activeChildMicDeviceId = deviceId;

        ListenMicBtn.Content = "Waiting...";
        _vm.StatusMessage = $"Requesting microphone access from {_vm.SelectedDevice.DisplayName}...";
        await _relay.StartChildMicAsync(deviceId, micSid);
    }

    private void OnChildMicConsentReceived(ChildMicConsentPayload consent)
    {
        if (!_activeChildMicSessionId.HasValue || consent.SessionId != _activeChildMicSessionId.Value.ToString("D"))
            return;

        Dispatcher.Invoke(() =>
        {
            if (!consent.MicAvailable)
            {
                ResetChildMicUi();
                string msg = consent.Reason ?? "Child microphone is not available or not reachable.";
                _vm.StatusMessage = msg;
                MessageBox.Show(this, msg, "Microphone Not Available", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!consent.Approved)
            {
                ResetChildMicUi();
                _vm.StatusMessage = consent.Reason ?? "Child declined microphone access.";
                return;
            }

            _childMicPlayer.Gain = (float)_vm.ChildMicGain;
            _childMicPlayer.Start();
            ListenMicBtn.Content = "Listening... (Stop)";
            ListenMicBtn.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            ListenMicBtn.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            _vm.StatusMessage = $"Listening to {_vm.SelectedDevice?.DisplayName ?? "child"}'s microphone.";
        });
    }

    private void OnChildMicFrameReceived(Guid sessionId, byte[] pcmBytes)
    {
        if (_activeChildMicSessionId != sessionId) return;
        // Parent-side echo gate: suppress incoming child mic playback while parent is actively speaking
        if (_parentMic.IsActivelySpeaking) return;
        _childMicPlayer.AddSamplesAndGetLevel(pcmBytes);
    }

    private void OnChildMicStopped(Guid sessionId)
    {
        if (_activeChildMicSessionId != sessionId) return;
        Dispatcher.Invoke(() =>
        {
            ResetChildMicUi();
            _vm.StatusMessage = "Child microphone stopped.";
        });
    }

    private void ResetChildMicUi()
    {
        _activeChildMicSessionId = null;
        _activeChildMicDeviceId = null;
        _childMicPlayer.Stop();
        ListenMicBtn.Content = "Listen to mic";
        ListenMicBtn.ClearValue(BackgroundProperty);
        ListenMicBtn.ClearValue(ForegroundProperty);
    }

    private async Task StopListeningChildMicAsync()
    {
        var sid = _activeChildMicSessionId;
        var devId = _activeChildMicDeviceId;
        ResetChildMicUi();

        if (sid.HasValue && !string.IsNullOrEmpty(devId))
        {
            await _relay.StopChildMicAsync(devId, sid.Value);
            _vm.StatusMessage = "Child microphone stopped.";
        }
    }

    private async void OnViewCameraToggleClick(object sender, RoutedEventArgs e)
    {
        if (_activeChildCameraSessionId.HasValue)
        {
            await StopViewingCameraAsync();
            return;
        }

        if (_vm.SelectedDevice is null || !_vm.SelectedDevice.IsOnline)
        {
            _vm.StatusMessage = "Selected child device is offline.";
            return;
        }

        Guid camSid = Guid.NewGuid();
        string deviceId = _vm.SelectedDevice.DeviceId;
        _activeChildCameraSessionId = camSid;
        _activeChildCameraDeviceId = deviceId;

        ViewCameraBtn.Content = "Waiting...";
        _vm.StatusMessage = $"Requesting camera access from {_vm.SelectedDevice.DisplayName}...";
        await _relay.StartChildCameraAsync(deviceId, camSid);
    }

    private void OnChildCameraConsentReceived(ChildCameraConsentPayload consent)
    {
        if (!_activeChildCameraSessionId.HasValue || consent.SessionId != _activeChildCameraSessionId.Value.ToString("D"))
            return;

        Dispatcher.Invoke(() =>
        {
            if (!consent.CameraAvailable)
            {
                ResetChildCameraUi();
                string msg = consent.Reason ?? "Child camera is not available or not reachable.";
                _vm.StatusMessage = msg;
                MessageBox.Show(this, msg, "Camera Not Available", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!consent.Approved)
            {
                ResetChildCameraUi();
                _vm.StatusMessage = consent.Reason ?? "Child declined camera access.";
                return;
            }

            ViewCameraBtn.Content = "Camera On";
            ViewCameraBtn.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            ViewCameraBtn.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            _vm.StatusMessage = $"Viewing {_vm.SelectedDevice?.DisplayName ?? "child"}'s camera.";

            string devId = _activeChildCameraDeviceId ?? _vm.SelectedDevice?.DeviceId ?? "";
            string devName = _vm.SelectedDevice?.DisplayName ?? "Child";
            _cameraWindow = new CameraViewerWindow(_relay, devId, devName, _activeChildCameraSessionId.Value, () =>
            {
                Dispatcher.Invoke(ResetChildCameraUi);
            });
            _cameraWindow.Show();
            CameraViewerWindow.BringAllToFront();
        });
    }

    private void ResetChildCameraUi()
    {
        _activeChildCameraSessionId = null;
        _activeChildCameraDeviceId = null;
        _cameraWindow = null;
        ViewCameraBtn.Content = "Access camera";
        ViewCameraBtn.ClearValue(BackgroundProperty);
        ViewCameraBtn.ClearValue(ForegroundProperty);
    }

    private async Task StopViewingCameraAsync()
    {
        var sid = _activeChildCameraSessionId;
        var devId = _activeChildCameraDeviceId;
        var win = _cameraWindow;
        ResetChildCameraUi();
        if (win is not null)
        {
            try { win.Close(); } catch { }
        }
        if (sid.HasValue && !string.IsNullOrEmpty(devId))
        {
            await _relay.StopChildCameraAsync(devId, sid.Value);
            _vm.StatusMessage = "Child camera stopped.";
        }
    }

    private void OnManageTasksClick(object sender, RoutedEventArgs e) =>
        _vm.ShowTasksModal = true;

    private void OnCloseModalsClick(object sender, RoutedEventArgs e)
    {
        _vm.ShowSettingsModal = false;
        _vm.ShowAddChildModal = false;
        _vm.ShowActivityModal = false;
        _vm.ShowTasksModal = false;
        _vm.CancelRemoveDevice();
    }
}
