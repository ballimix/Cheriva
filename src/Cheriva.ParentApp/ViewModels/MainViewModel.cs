using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using Cheriva.ParentApp.Services;
using Cheriva.Shared.Models;

namespace Cheriva.ParentApp.ViewModels;

public sealed record ChatMessageItem(string Sender, string Text, DateTimeOffset TimestampUtc);
public sealed record GmtOption(string Label, int OffsetMinutes);
public sealed record MaxGainOption(string Label, double MaxMultiplier);
public sealed record AppSummaryRow(string UsageDate, string ProcessName, double TotalMinutes, int LaunchCount);
public sealed record PowerEventRow(string Timestamp, PowerEventType EventType, long? SessionDurationSeconds, string Details);
public sealed record AuditLogRow(string Timestamp, string ActorRole, string Action, string Outcome, string Details);

public sealed class OnlineConnectionItem : INotifyPropertyChanged
{
    private static readonly SolidColorBrush StrongBrush = FreezeBrush(Color.FromRgb(34, 197, 94));   // Green
    private static readonly SolidColorBrush MediumBrush = FreezeBrush(Color.FromRgb(245, 158, 11));  // Amber
    private static readonly SolidColorBrush WeakBrush = FreezeBrush(Color.FromRgb(239, 68, 68));     // Red
    private static readonly SolidColorBrush InactiveBrush = FreezeBrush(Color.FromRgb(196, 196, 196));

    private string _displayName = string.Empty;
    private int? _latencyMs;

    public required string Key { get; init; }
    public bool IsParent { get; init; }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (_displayName == value) return;
            _displayName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TooltipText));
        }
    }

    public int? LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (_latencyMs == value) return;
            _latencyMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SignalBars));
            OnPropertyChanged(nameof(Bar1Brush));
            OnPropertyChanged(nameof(Bar2Brush));
            OnPropertyChanged(nameof(Bar3Brush));
            OnPropertyChanged(nameof(Bar4Brush));
            OnPropertyChanged(nameof(TooltipText));
        }
    }

    public int SignalBars => _latencyMs switch
    {
        null => 4,
        <= 80 => 4,
        <= 160 => 3,
        <= 300 => 2,
        _ => 1
    };

    private Brush ActiveBrush => SignalBars switch
    {
        >= 3 => StrongBrush,
        2 => MediumBrush,
        _ => WeakBrush
    };

    public Brush Bar1Brush => SignalBars >= 1 ? ActiveBrush : InactiveBrush;
    public Brush Bar2Brush => SignalBars >= 2 ? ActiveBrush : InactiveBrush;
    public Brush Bar3Brush => SignalBars >= 3 ? ActiveBrush : InactiveBrush;
    public Brush Bar4Brush => SignalBars >= 4 ? ActiveBrush : InactiveBrush;

    public string TooltipText
    {
        get
        {
            string who = IsParent ? $"{DisplayName} (You)" : DisplayName;
            if (_latencyMs is null)
                return $"{who} • Measuring ms...";
            string quality = SignalBars switch
            {
                4 => "Excellent",
                3 => "Good",
                2 => "Fair",
                _ => "Weak"
            };
            return $"{who} • {_latencyMs} ms ({quality})";
        }
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DeviceItemViewModel : INotifyPropertyChanged
{
    private bool _isOnline;
    private DeviceSessionState _sessionState;
    private DateTimeOffset _lastSeenUtc;
    private string _displayName = string.Empty;

    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public string OsVersion { get; init; } = string.Empty;

    public string DisplayName
    {
        get => string.IsNullOrWhiteSpace(_displayName) ? DeviceName : _displayName;
        set { _displayName = value; OnPropertyChanged(); }
    }

    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            _isOnline = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OnlineText));
            OnPropertyChanged(nameof(StatusDotBrush));
            OnPropertyChanged(nameof(StatusSummary));
        }
    }

    public DeviceSessionState SessionState
    {
        get => _sessionState;
        set
        {
            _sessionState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusSummary));
            OnPropertyChanged(nameof(CanInteractiveAssist));
        }
    }

    public DateTimeOffset LastSeenUtc
    {
        get => _lastSeenUtc;
        set { _lastSeenUtc = value; OnPropertyChanged(); }
    }

    public string OnlineText => IsOnline ? "Online" : "Offline";
    public Brush StatusDotBrush => IsOnline
        ? new SolidColorBrush(Color.FromRgb(34, 197, 94))   // Green
        : new SolidColorBrush(Color.FromRgb(82, 82, 91));  // Dark gray

    public bool CanInteractiveAssist => IsOnline && SessionState == DeviceSessionState.Unlocked;
    public string StatusSummary => IsOnline ? $"Online • {SessionState}" : $"Offline • Last seen {LastSeenUtc.ToLocalTime():g}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private const string ParentConnectionKey = "__parent__";

    private readonly ParentRelayClient _relay;
    private readonly LocalCacheService _cache;
    private readonly DispatcherTimer _previewTimer;
    private readonly SemaphoreSlim _loadDevicesLock = new(1, 1);

    private readonly List<PowerEventRecord> _rawPowerEvents = [];
    private readonly List<AuditLogEntry> _rawAuditLogs = [];
    private readonly Dictionary<string, int> _deviceLatencies = new(StringComparer.Ordinal);
    private int? _parentLatencyMs;
    private bool _parentConnected;

    private bool _isAuthenticated;
    private string _email = string.Empty;
    private string _parentNickname = "Parent";
    private string _childNicknameInput = string.Empty;
    private string _chatDraft = string.Empty;
    private string _statusMessage = string.Empty;
    private string _pairingCodeDisplay = string.Empty;
    private string _pairingCodeRaw = string.Empty;
    private string _pairingCodeExpiryText = string.Empty;
    private string _pairingCodeCopiedText = string.Empty;
    private MaxGainOption _selectedMaxGainOption;
    private DeviceItemViewModel? _selectedDevice;
    private DeviceItemViewModel? _devicePendingRemoval;
    private BitmapImage? _previewImage;
    private ISeries[] _dailyChartSeries = [];
    private Axis[] _dailyXAxes = [new Axis { Labels = [] }];
    private GmtOption _selectedGmtOption;
    private int _openLiveViewers;

    private bool _notifyChildOnline = true;
    private double _parentVoiceGain = 1.0;
    private double _childMicGain = 1.0;

    private bool _showActivityModal;
    private bool _showSettingsModal;
    private bool _showTasksModal;
    private bool _showAddChildModal;
    private bool _showRemoveChildModal;

    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    public ObservableCollection<OnlineConnectionItem> OnlineConnections { get; } = [];
    public ObservableCollection<ChatMessageItem> ChatMessages { get; } = [];
    public ObservableCollection<AppSummaryRow> AppSummaries { get; } = [];
    public ObservableCollection<PowerEventRow> PowerHistory { get; } = [];
    public ObservableCollection<AuditLogRow> AuditLogs { get; } = [];
    public IReadOnlyList<GmtOption> GmtOptions { get; }
    public IReadOnlyList<MaxGainOption> MaxGainOptions { get; }

    public event Action<string, string>? ChildCameOnlineNotificationRequested;
    public event Action<float>? ParentVoiceGainChanged;
    public event Action<float>? ChildMicGainChanged;

    public bool HasOnlineConnections => OnlineConnections.Count > 0;

    public bool NotifyChildOnline
    {
        get => _notifyChildOnline;
        set
        {
            if (_notifyChildOnline == value) return;
            _notifyChildOnline = value;
            OnPropertyChanged();
        }
    }

    public MaxGainOption SelectedMaxGainOption
    {
        get => _selectedMaxGainOption;
        set
        {
            if (value is null || _selectedMaxGainOption == value) return;
            _selectedMaxGainOption = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MaxAudioGain));
            if (_parentVoiceGain > MaxAudioGain)
                ParentVoiceGain = MaxAudioGain;
            if (_childMicGain > MaxAudioGain)
                ChildMicGain = MaxAudioGain;
            OnPropertyChanged(nameof(ParentVoiceGainTooltip));
            OnPropertyChanged(nameof(ChildMicGainTooltip));
        }
    }

    public double MaxAudioGain => _selectedMaxGainOption.MaxMultiplier;

    public double ParentVoiceGain
    {
        get => _parentVoiceGain;
        set
        {
            double clamped = Math.Clamp(value, 1.0, MaxAudioGain);
            if (Math.Abs(_parentVoiceGain - clamped) < 0.001) return;
            _parentVoiceGain = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ParentVoiceGainTooltip));
            ParentVoiceGainChanged?.Invoke((float)_parentVoiceGain);
            if (IsAuthenticated)
                _ = _cache.SetSettingAsync("ParentVoiceGain", _parentVoiceGain.ToString("F2", CultureInfo.InvariantCulture));
        }
    }

    public string ParentVoiceGainTooltip => $"Your voice boost: {Math.Round(_parentVoiceGain * 100):0}% (100% normal – {Math.Round(MaxAudioGain * 100):0}% amplified)";

    public double ChildMicGain
    {
        get => _childMicGain;
        set
        {
            double clamped = Math.Clamp(value, 1.0, MaxAudioGain);
            if (Math.Abs(_childMicGain - clamped) < 0.001) return;
            _childMicGain = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChildMicGainTooltip));
            ChildMicGainChanged?.Invoke((float)_childMicGain);
            if (IsAuthenticated)
                _ = _cache.SetSettingAsync("ChildMicGain", _childMicGain.ToString("F2", CultureInfo.InvariantCulture));
        }
    }

    public string ChildMicGainTooltip => $"Child mic boost: {Math.Round(_childMicGain * 100):0}% (100% normal – {Math.Round(MaxAudioGain * 100):0}% amplified)";

    public GmtOption SelectedGmtOption
    {
        get => _selectedGmtOption;
        set
        {
            if (value is null || _selectedGmtOption == value) return;
            _selectedGmtOption = value;
            OnPropertyChanged();
            RefreshFormattedTimestamps();
        }
    }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        set { _isAuthenticated = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowLoginPanel)); }
    }

    public bool ShowLoginPanel => !IsAuthenticated;

    public string Email
    {
        get => _email;
        set { _email = value; OnPropertyChanged(); }
    }

    public string ParentNickname
    {
        get => _parentNickname;
        set { _parentNickname = value; OnPropertyChanged(); }
    }

    public string ChildNicknameInput
    {
        get => _childNicknameInput;
        set { _childNicknameInput = value; OnPropertyChanged(); }
    }

    public string ChatDraft
    {
        get => _chatDraft;
        set { _chatDraft = value; OnPropertyChanged(); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public string PairingCodeDisplay
    {
        get => _pairingCodeDisplay;
        set { _pairingCodeDisplay = value; OnPropertyChanged(); }
    }

    public string PairingCodeRaw
    {
        get => _pairingCodeRaw;
        set { _pairingCodeRaw = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPairingCode)); }
    }

    public bool HasPairingCode => !string.IsNullOrWhiteSpace(_pairingCodeRaw);

    public string PairingCodeExpiryText
    {
        get => _pairingCodeExpiryText;
        set { _pairingCodeExpiryText = value; OnPropertyChanged(); }
    }

    public string PairingCodeCopiedText
    {
        get => _pairingCodeCopiedText;
        set { _pairingCodeCopiedText = value; OnPropertyChanged(); }
    }

    public BitmapImage? PreviewImage
    {
        get => _previewImage;
        set { _previewImage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPreviewImage)); }
    }

    public bool HasPreviewImage => PreviewImage is not null;

    public bool ShowActivityModal { get => _showActivityModal; set { _showActivityModal = value; OnPropertyChanged(); } }
    public bool ShowSettingsModal { get => _showSettingsModal; set { _showSettingsModal = value; OnPropertyChanged(); } }
    public bool ShowTasksModal { get => _showTasksModal; set { _showTasksModal = value; OnPropertyChanged(); } }
    public bool ShowAddChildModal { get => _showAddChildModal; set { _showAddChildModal = value; OnPropertyChanged(); } }
    public bool ShowRemoveChildModal { get => _showRemoveChildModal; set { _showRemoveChildModal = value; OnPropertyChanged(); } }

    public DeviceItemViewModel? DevicePendingRemoval
    {
        get => _devicePendingRemoval;
        private set
        {
            _devicePendingRemoval = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RemoveChildPromptText));
        }
    }

    public string RemoveChildPromptText => DevicePendingRemoval is null
        ? string.Empty
        : $"Are you sure you want to remove \"{DevicePendingRemoval.DisplayName}\"? This will unpair the device from your account.";

    public DeviceItemViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            _selectedDevice = value;
            OnPropertyChanged();
            ChildNicknameInput = value?.DisplayName ?? string.Empty;
            PreviewImage = null;
            if (value is not null && IsAuthenticated)
            {
                _ = RefreshSelectedDeviceDataAsync();
                _ = RequestPreviewIfOnlineAsync();
            }
        }
    }

    public ISeries[] DailyChartSeries
    {
        get => _dailyChartSeries;
        set { _dailyChartSeries = value; OnPropertyChanged(); }
    }

    public Axis[] DailyXAxes
    {
        get => _dailyXAxes;
        set { _dailyXAxes = value; OnPropertyChanged(); }
    }

    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand GeneratePairingCodeCommand { get; }
    public AsyncRelayCommand RefreshReportsCommand { get; }
    public AsyncRelayCommand SendChatCommand { get; }
    public AsyncRelayCommand ManualRefreshCommand { get; }

    public void NotifyLiveViewerOpened() => Interlocked.Increment(ref _openLiveViewers);

    public void NotifyLiveViewerClosed()
    {
        if (Interlocked.Decrement(ref _openLiveViewers) < 0)
            Interlocked.Exchange(ref _openLiveViewers, 0);
    }

    public MainViewModel(ParentRelayClient relay, LocalCacheService cache)
    {
        _relay = relay;
        _cache = cache;

        var gmtList = new List<GmtOption>();
        for (int h = -12; h <= 14; h++)
        {
            string sign = h >= 0 ? "+" : "-";
            gmtList.Add(new GmtOption($"GMT{sign}{Math.Abs(h):D2}:00", h * 60));
        }
        GmtOptions = gmtList;
        int localMins = (int)TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes;
        _selectedGmtOption = GmtOptions.FirstOrDefault(g => g.OffsetMinutes == localMins)
            ?? GmtOptions.First(g => g.OffsetMinutes == 0);

        var gainList = new List<MaxGainOption>();
        for (int pct = 100; pct <= 1000; pct += 100)
            gainList.Add(new MaxGainOption($"{pct}%", pct / 100.0));
        MaxGainOptions = gainList;
        _selectedMaxGainOption = MaxGainOptions.First(o => Math.Abs(o.MaxMultiplier - 4.0) < 0.001);

        RefreshDevicesCommand = new AsyncRelayCommand(LoadDevicesAndAuditAsync, () => IsAuthenticated);
        GeneratePairingCodeCommand = new AsyncRelayCommand(GeneratePairingCodeAsync, () => IsAuthenticated);
        RefreshReportsCommand = new AsyncRelayCommand(RefreshSelectedDeviceDataAsync, () => IsAuthenticated && SelectedDevice is not null);
        SendChatCommand = new AsyncRelayCommand(SendChatAsync, () => IsAuthenticated && SelectedDevice is not null);
        ManualRefreshCommand = new AsyncRelayCommand(ManualRefreshAsync, () => IsAuthenticated);

        // Refresh child screen preview every 10 seconds (paused while a live viewer is open)
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _previewTimer.Tick += async (_, _) => await RequestPreviewIfOnlineAsync();

        _relay.ConnectionStateChanged += connected => Application.Current.Dispatcher.Invoke(() =>
        {
            _parentConnected = connected;
            if (!connected)
                _parentLatencyMs = null;
            else if (IsAuthenticated)
                _ = LoadDevicesAndAuditAsync();
            RefreshOnlineConnections();
        });

        _relay.ParentLatencyUpdated += latencyMs => Application.Current.Dispatcher.Invoke(() =>
        {
            _parentConnected = true;
            _parentLatencyMs = latencyMs;
            var item = OnlineConnections.FirstOrDefault(c => c.Key == ParentConnectionKey);
            if (item is not null)
                item.LatencyMs = latencyMs;
            else
                RefreshOnlineConnections();
        });

        _relay.DeviceLatencyUpdated += (deviceId, latencyMs) => Application.Current.Dispatcher.Invoke(() =>
        {
            _deviceLatencies[deviceId] = latencyMs;
            var item = OnlineConnections.FirstOrDefault(c => c.Key == deviceId);
            if (item is not null)
                item.LatencyMs = latencyMs;
            else
                RefreshOnlineConnections();
        });

        _relay.PresenceUpdated += (deviceId, online, state, ts) => Application.Current.Dispatcher.Invoke(() =>
        {
            var dev = Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (dev is not null)
            {
                bool wasOnline = dev.IsOnline;
                dev.IsOnline = online;
                dev.SessionState = state;
                dev.LastSeenUtc = ts;
                if (!online)
                    _deviceLatencies.Remove(deviceId);

                RefreshOnlineConnections();

                if (!wasOnline && online && NotifyChildOnline && IsAuthenticated)
                    ChildCameOnlineNotificationRequested?.Invoke(dev.DeviceId, dev.DisplayName);

                if (dev == SelectedDevice && online)
                    _ = RequestPreviewIfOnlineAsync();
            }
            else if (online)
            {
                _ = LoadDevicesAndNotifyIfNewOnlineAsync(deviceId);
            }
        });

        _relay.ChatMessageReceived += (deviceId, chat) => Application.Current.Dispatcher.Invoke(() =>
        {
            var dev = Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            string sender = dev?.DisplayName ?? chat.SenderName;
            ChatMessages.Add(new ChatMessageItem(sender, chat.Message, chat.SentUtc.ToLocalTime()));
        });

        _relay.ScreenPreviewReceived += (deviceId, jpegBytes) => Application.Current.Dispatcher.Invoke(() =>
        {
            if (SelectedDevice?.DeviceId != deviceId) return;
            using var ms = new MemoryStream(jpegBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            PreviewImage = bmp;
        });

        _relay.ActivityReportReceived += report => Application.Current.Dispatcher.Invoke(async () =>
        {
            await _cache.SaveSevenDayReportAsync(report);
            AppSummaries.Clear();
            foreach (var item in report.AppBreakdowns)
            {
                AppSummaries.Add(new AppSummaryRow(
                    item.UsageDate,
                    item.ProcessName,
                    Math.Round(item.TotalSeconds / 60.0, 1),
                    item.LaunchCount));
            }

            var labels = report.DailyTotals.Select(d => d.UsageDate).ToArray();
            var values = report.DailyTotals.Select(d => Math.Round(d.TotalActiveSeconds / 60.0, 1)).ToArray();

            DailyXAxes = [new Axis { Labels = labels, Name = "Date" }];
            DailyChartSeries = [new ColumnSeries<double> { Name = "Minutes", Values = values }];
            StatusMessage = $"Synced 7-day activity report ({report.AppBreakdowns.Count} app entries).";
        });

        _relay.PowerHistoryReceived += (_, events) => Application.Current.Dispatcher.Invoke(() =>
        {
            _rawPowerEvents.Clear();
            _rawPowerEvents.AddRange(events);
            RefreshFormattedTimestamps();
        });

        _relay.ErrorReceived += msg => Application.Current.Dispatcher.Invoke(() => StatusMessage = msg);
    }

    public async Task<bool> LoginAsync(string email, string password, bool register)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            StatusMessage = "Please enter both username and password.";
            return false;
        }

        StatusMessage = register ? "Creating account..." : "Signing in...";
        var (ok, error) = register
            ? await _relay.RegisterAsync(email, password)
            : await _relay.LoginAsync(email, password);

        if (!ok)
        {
            StatusMessage = error ?? "Authentication failed.";
            return false;
        }

        Email = email;
        string? savedNick = await _cache.GetSettingAsync("ParentNickname");
        if (!string.IsNullOrWhiteSpace(savedNick))
            ParentNickname = savedNick;

        string? savedGmt = await _cache.GetSettingAsync("GmtOffsetMinutes");
        if (int.TryParse(savedGmt, out int gmtMins))
        {
            var match = GmtOptions.FirstOrDefault(g => g.OffsetMinutes == gmtMins);
            if (match is not null)
                SelectedGmtOption = match;
        }

        string? savedNotify = await _cache.GetSettingAsync("NotifyChildOnline");
        if (bool.TryParse(savedNotify, out bool notifyEnabled))
            NotifyChildOnline = notifyEnabled;

        string? savedMaxGain = await _cache.GetSettingAsync("MaxAudioGain");
        if (double.TryParse(savedMaxGain, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxG))
        {
            var matchGain = MaxGainOptions.FirstOrDefault(o => Math.Abs(o.MaxMultiplier - maxG) < 0.01);
            if (matchGain is not null)
                SelectedMaxGainOption = matchGain;
        }

        string? savedVoiceGain = await _cache.GetSettingAsync("ParentVoiceGain");
        if (double.TryParse(savedVoiceGain, NumberStyles.Float, CultureInfo.InvariantCulture, out double vGain))
            ParentVoiceGain = vGain;
        else
            ParentVoiceGainChanged?.Invoke((float)_parentVoiceGain);

        string? savedMicGain = await _cache.GetSettingAsync("ChildMicGain");
        if (double.TryParse(savedMicGain, NumberStyles.Float, CultureInfo.InvariantCulture, out double mGain))
            ChildMicGain = mGain;
        else
            ChildMicGainChanged?.Invoke((float)_childMicGain);

        _parentConnected = _relay.IsConnected;
        IsAuthenticated = true;
        StatusMessage = string.Empty;
        await LoadDevicesAndAuditAsync();
        RefreshOnlineConnections();
        _previewTimer.Start();
        return true;
    }

    public async Task SaveSettingsAsync()
    {
        string nick = string.IsNullOrWhiteSpace(ParentNickname) ? "Parent" : ParentNickname.Trim();
        ParentNickname = nick;
        await _cache.SetSettingAsync("ParentNickname", nick);
        await _cache.SetSettingAsync("GmtOffsetMinutes", SelectedGmtOption.OffsetMinutes.ToString());
        await _cache.SetSettingAsync("NotifyChildOnline", NotifyChildOnline.ToString());
        await _cache.SetSettingAsync("MaxAudioGain", MaxAudioGain.ToString("F2", CultureInfo.InvariantCulture));

        if (SelectedDevice is not null)
        {
            string childName = string.IsNullOrWhiteSpace(ChildNicknameInput) ? SelectedDevice.DeviceName : ChildNicknameInput.Trim();
            SelectedDevice.DisplayName = childName;
            await _cache.SetSettingAsync($"ChildName:{SelectedDevice.DeviceId}", childName);
        }

        RefreshOnlineConnections();
        RefreshFormattedTimestamps();
        ShowSettingsModal = false;
    }

    public void SelectDeviceById(string deviceId)
    {
        var dev = Devices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (dev is not null)
            SelectedDevice = dev;
    }

    public void RequestRemoveDevice(DeviceItemViewModel device)
    {
        DevicePendingRemoval = device;
        ShowRemoveChildModal = true;
    }

    public void CancelRemoveDevice()
    {
        ShowRemoveChildModal = false;
        DevicePendingRemoval = null;
    }

    public async Task ConfirmRemoveDeviceAsync()
    {
        var dev = DevicePendingRemoval;
        ShowRemoveChildModal = false;
        DevicePendingRemoval = null;
        if (dev is null) return;

        bool removed = await _relay.DeleteDeviceAsync(dev.DeviceId);
        if (!removed)
        {
            StatusMessage = $"Could not remove {dev.DisplayName}. Please check relay connection.";
            return;
        }

        await _cache.DeleteSettingAsync($"ChildName:{dev.DeviceId}");
        _deviceLatencies.Remove(dev.DeviceId);

        bool wasSelected = SelectedDevice == dev;
        Devices.Remove(dev);

        if (wasSelected)
        {
            SelectedDevice = Devices.FirstOrDefault(x => x.IsOnline) ?? Devices.FirstOrDefault();
        }

        RefreshOnlineConnections();
        StatusMessage = $"Removed {dev.DisplayName}.";
    }

    private void RefreshOnlineConnections()
    {
        if (!IsAuthenticated)
        {
            if (OnlineConnections.Count > 0)
            {
                OnlineConnections.Clear();
                OnPropertyChanged(nameof(HasOnlineConnections));
            }
            return;
        }

        var desired = new List<(string Key, string Name, bool IsParent, int? LatencyMs)>();

        foreach (var dev in Devices.Where(d => d.IsOnline).OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            int? rtt = _deviceLatencies.TryGetValue(dev.DeviceId, out int ms) ? ms : null;
            desired.Add((dev.DeviceId, dev.DisplayName, false, rtt));
        }

        if (_parentConnected || _relay.IsConnected)
        {
            string parentName = string.IsNullOrWhiteSpace(ParentNickname) ? "Parent" : ParentNickname;
            desired.Add((ParentConnectionKey, parentName, true, _parentLatencyMs));
        }

        var existingByKey = OnlineConnections.ToDictionary(c => c.Key, StringComparer.Ordinal);
        OnlineConnections.Clear();
        foreach (var entry in desired)
        {
            if (existingByKey.TryGetValue(entry.Key, out var item))
            {
                item.DisplayName = entry.Name;
                item.LatencyMs = entry.LatencyMs;
                OnlineConnections.Add(item);
            }
            else
            {
                OnlineConnections.Add(new OnlineConnectionItem
                {
                    Key = entry.Key,
                    IsParent = entry.IsParent,
                    DisplayName = entry.Name,
                    LatencyMs = entry.LatencyMs
                });
            }
        }

        OnPropertyChanged(nameof(HasOnlineConnections));
    }

    private async Task LoadDevicesAndNotifyIfNewOnlineAsync(string newlyOnlineDeviceId)
    {
        await LoadDevicesAndAuditAsync();
        var dev = Devices.FirstOrDefault(d => d.DeviceId == newlyOnlineDeviceId);
        if (dev is not null && dev.IsOnline && NotifyChildOnline && IsAuthenticated)
            ChildCameOnlineNotificationRequested?.Invoke(dev.DeviceId, dev.DisplayName);
    }

    private string FormatWithGmt(DateTimeOffset utc)
    {
        var offset = TimeSpan.FromMinutes(SelectedGmtOption.OffsetMinutes);
        return $"{utc.ToOffset(offset):yyyy-MM-dd HH:mm:ss} ({SelectedGmtOption.Label})";
    }

    private void RefreshFormattedTimestamps()
    {
        PowerHistory.Clear();
        foreach (var ev in _rawPowerEvents)
            PowerHistory.Add(new PowerEventRow(FormatWithGmt(ev.TimestampUtc), ev.EventType, ev.SessionDurationSeconds, ev.Details));

        AuditLogs.Clear();
        foreach (var log in _rawAuditLogs)
            AuditLogs.Add(new AuditLogRow(FormatWithGmt(log.TimestampUtc), log.ActorRole, log.Action, log.Outcome, log.Details));
    }

    private async Task ManualRefreshAsync()
    {
        await LoadDevicesAndAuditAsync();
        await RequestPreviewIfOnlineAsync();
        await RefreshSelectedDeviceDataAsync();
        StatusMessage = "Refreshed.";
    }

    private async Task RequestPreviewIfOnlineAsync()
    {
        if (Volatile.Read(ref _openLiveViewers) > 0) return;
        if (!IsAuthenticated || SelectedDevice is null || !SelectedDevice.IsOnline) return;
        await _relay.RequestScreenPreviewAsync(SelectedDevice.DeviceId);
    }

    private async Task SendChatAsync()
    {
        if (SelectedDevice is null || string.IsNullOrWhiteSpace(ChatDraft)) return;
        string text = ChatDraft.Trim();
        ChatDraft = string.Empty;

        string sender = string.IsNullOrWhiteSpace(ParentNickname) ? "Parent" : ParentNickname;
        ChatMessages.Add(new ChatMessageItem(sender, text, DateTimeOffset.Now));
        await _relay.SendChatMessageAsync(SelectedDevice.DeviceId, sender, text);
    }

    private async Task LoadDevicesAndAuditAsync()
    {
        await _loadDevicesLock.WaitAsync();
        try
        {
            var devices = await _relay.GetDevicesAsync();
            string? previousSelectedId = SelectedDevice?.DeviceId;
            Devices.Clear();

            foreach (var d in devices)
            {
                string? customName = await _cache.GetSettingAsync($"ChildName:{d.DeviceId}");
                Devices.Add(new DeviceItemViewModel
                {
                    DeviceId = d.DeviceId,
                    DeviceName = d.DeviceName,
                    DisplayName = customName ?? d.DeviceName,
                    OsVersion = d.OsVersion,
                    IsOnline = d.IsOnline,
                    SessionState = d.SessionState,
                    LastSeenUtc = d.LastSeenUtc
                });
            }

            SelectedDevice = Devices.FirstOrDefault(x => x.DeviceId == previousSelectedId && x.IsOnline)
                ?? Devices.FirstOrDefault(x => x.IsOnline)
                ?? Devices.FirstOrDefault(x => x.DeviceId == previousSelectedId)
                ?? Devices.FirstOrDefault();

            RefreshOnlineConnections();

            var logs = await _relay.GetAuditLogsAsync();
            _rawAuditLogs.Clear();
            _rawAuditLogs.AddRange(logs);
            RefreshFormattedTimestamps();
        }
        finally
        {
            _loadDevicesLock.Release();
        }
    }

    private async Task GeneratePairingCodeAsync()
    {
        PairingCodeCopiedText = string.Empty;
        var res = await _relay.GeneratePairingCodeAsync();
        if (res is not null)
        {
            PairingCodeRaw = res.PairingCode;
            PairingCodeExpiryText = $"Expires {res.ExpiresUtc.ToLocalTime():t} — click the code to copy";
            PairingCodeDisplay = string.Empty;
        }
        else
        {
            PairingCodeRaw = string.Empty;
            PairingCodeExpiryText = string.Empty;
            PairingCodeDisplay = "Failed to generate pairing code.";
        }
    }

    private async Task RefreshSelectedDeviceDataAsync()
    {
        if (SelectedDevice is null || !SelectedDevice.IsOnline) return;
        await _relay.RequestActivitySyncAsync(SelectedDevice.DeviceId);
        await _relay.RequestPowerHistorySyncAsync(SelectedDevice.DeviceId);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
