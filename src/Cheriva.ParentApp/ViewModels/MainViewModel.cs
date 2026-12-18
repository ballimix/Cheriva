using System.Collections.ObjectModel;
using System.ComponentModel;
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
public sealed record AppSummaryRow(string UsageDate, string ProcessName, double TotalMinutes, int LaunchCount);
public sealed record PowerEventRow(string Timestamp, PowerEventType EventType, long? SessionDurationSeconds, string Details);
public sealed record AuditLogRow(string Timestamp, string ActorRole, string Action, string Outcome, string Details);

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
    private readonly ParentRelayClient _relay;
    private readonly LocalCacheService _cache;
    private readonly DispatcherTimer _previewTimer;

    private readonly List<PowerEventRecord> _rawPowerEvents = [];
    private readonly List<AuditLogEntry> _rawAuditLogs = [];

    private bool _isAuthenticated;
    private string _email = string.Empty;
    private string _parentNickname = "Parent";
    private string _childNicknameInput = string.Empty;
    private string _chatDraft = string.Empty;
    private string _statusMessage = string.Empty;
    private string _pairingCodeDisplay = string.Empty;
    private DeviceItemViewModel? _selectedDevice;
    private BitmapImage? _previewImage;
    private ISeries[] _dailyChartSeries = [];
    private Axis[] _dailyXAxes = [new Axis { Labels = [] }];
    private GmtOption _selectedGmtOption;
    private int _openLiveViewers;

    private bool _showActivityModal;
    private bool _showSettingsModal;
    private bool _showTasksModal;
    private bool _showAddChildModal;

    public ObservableCollection<DeviceItemViewModel> Devices { get; } = [];
    public ObservableCollection<ChatMessageItem> ChatMessages { get; } = [];
    public ObservableCollection<AppSummaryRow> AppSummaries { get; } = [];
    public ObservableCollection<PowerEventRow> PowerHistory { get; } = [];
    public ObservableCollection<AuditLogRow> AuditLogs { get; } = [];
    public IReadOnlyList<GmtOption> GmtOptions { get; }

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

        RefreshDevicesCommand = new AsyncRelayCommand(LoadDevicesAndAuditAsync, () => IsAuthenticated);
        GeneratePairingCodeCommand = new AsyncRelayCommand(GeneratePairingCodeAsync, () => IsAuthenticated);
        RefreshReportsCommand = new AsyncRelayCommand(RefreshSelectedDeviceDataAsync, () => IsAuthenticated && SelectedDevice is not null);
        SendChatCommand = new AsyncRelayCommand(SendChatAsync, () => IsAuthenticated && SelectedDevice is not null);
        ManualRefreshCommand = new AsyncRelayCommand(ManualRefreshAsync, () => IsAuthenticated);

        // Refresh child screen preview every 10 seconds (paused while a live viewer is open)
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _previewTimer.Tick += async (_, _) => await RequestPreviewIfOnlineAsync();

        _relay.PresenceUpdated += (deviceId, online, state, ts) => Application.Current.Dispatcher.Invoke(() =>
        {
            var dev = Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (dev is not null)
            {
                dev.IsOnline = online;
                dev.SessionState = state;
                dev.LastSeenUtc = ts;
                if (dev == SelectedDevice && online)
                    _ = RequestPreviewIfOnlineAsync();
            }
            else if (online)
            {
                _ = LoadDevicesAndAuditAsync();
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
            StatusMessage = "Please enter both email and password.";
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

        IsAuthenticated = true;
        StatusMessage = string.Empty;
        await LoadDevicesAndAuditAsync();
        _previewTimer.Start();
        return true;
    }

    public async Task SaveSettingsAsync()
    {
        string nick = string.IsNullOrWhiteSpace(ParentNickname) ? "Parent" : ParentNickname.Trim();
        ParentNickname = nick;
        await _cache.SetSettingAsync("ParentNickname", nick);
        await _cache.SetSettingAsync("GmtOffsetMinutes", SelectedGmtOption.OffsetMinutes.ToString());

        if (SelectedDevice is not null)
        {
            string childName = string.IsNullOrWhiteSpace(ChildNicknameInput) ? SelectedDevice.DeviceName : ChildNicknameInput.Trim();
            SelectedDevice.DisplayName = childName;
            await _cache.SetSettingAsync($"ChildName:{SelectedDevice.DeviceId}", childName);
        }

        RefreshFormattedTimestamps();
        ShowSettingsModal = false;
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

        var logs = await _relay.GetAuditLogsAsync();
        _rawAuditLogs.Clear();
        _rawAuditLogs.AddRange(logs);
        RefreshFormattedTimestamps();
    }

    private async Task GeneratePairingCodeAsync()
    {
        var res = await _relay.GeneratePairingCodeAsync();
        PairingCodeDisplay = res is not null
            ? $"Pairing Code: {res.PairingCode}  (expires {res.ExpiresUtc.ToLocalTime():t})"
            : "Failed to generate pairing code.";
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
