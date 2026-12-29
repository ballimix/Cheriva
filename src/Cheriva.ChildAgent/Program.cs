using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Cheriva.ChildAgent.Data;
using Cheriva.ChildAgent.Monitoring;
using Cheriva.ChildAgent.Networking;
using Cheriva.ChildAgent.RemoteAssistance;
using Cheriva.ChildAgent.Tray;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent;

internal static class Program
{
    private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    private static void Main()
    {
        try { SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2); } catch { }

        using var singleInstance = new Mutex(initiallyOwned: true, "Global\\Cheriva.ChildAgent.SingleInstance", out bool createdNew);
        if (!createdNew) return;

        ApplicationConfiguration.Initialize();

        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("child.appsettings.json", optional: true)
            .Build();

        var agentSection = config.GetSection("Agent");
        string wsUrl = agentSection["RelayWebSocketUrl"] ?? "wss://localhost:8443/ws/agent";
        string httpUrl = agentSection["RelayHttpBaseUrl"] ?? "https://localhost:8443";
        string pinnedThumb = agentSection["PinnedCertThumbprint"] ?? "";
        string dbPath = agentSection["DatabasePath"] ?? "%LOCALAPPDATA%\\Cheriva\\ChildAgent\\child_activity.db";
        int pollMs = agentSection.GetValue("ActivityPollIntervalMs", 1000);
        int retentionDays = agentSection.GetValue("RetentionDays", 7);
        int maxFps = agentSection.GetValue("MaxScreenFps", 15);
        long jpegQuality = agentSection.GetValue("JpegQuality", 50L);

        var db = new ChildDatabase(dbPath);
        string schemaPath = Path.Combine(AppContext.BaseDirectory, "child_schema.sql");
        db.InitializeAsync(schemaPath).GetAwaiter().GetResult();
        db.PurgeExpiredRecordsAsync(retentionDays).GetAwaiter().GetResult();

        using var powerMonitor = new PowerEventMonitor(db);
        powerMonitor.InitializeOnStartupAsync().GetAwaiter().GetResult();

        using var retentionTimer = new System.Threading.Timer(_ => _ = db.PurgeExpiredRecordsAsync(retentionDays), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
        using var windowTracker = new ActiveWindowTracker(db, pollMs);
        using var lockWatcher = new SessionLockWatcher();

        TrayApplicationContext? tray = null;
        var uiDispatcher = new Control();
        uiDispatcher.CreateControl();
        _ = uiDispatcher.Handle;
        var coordinator = new AssistanceCoordinator(_ => Task.FromResult(true));

        var secretStore = new DpapiSecretStore();
        using var screenCapture = new ScreenCaptureService(jpegQuality);
        var inputInjector = new InputInjector();
        using var relayClient = new RelayClient(wsUrl, httpUrl, pinnedThumb, maxFps, db, secretStore, coordinator, screenCapture, inputInjector);
        using var chatBox = new ChildChatBox(msg => relayClient.SendChatReplyAsync(msg));

        relayClient.ChildCameraConsentRequested = () =>
        {
            var tcs = new TaskCompletionSource<bool>();
            uiDispatcher.BeginInvoke(() =>
            {
                using var dlg = new CameraConsentDialog();
                tcs.TrySetResult(dlg.ShowDialog() == DialogResult.Yes);
            });
            return tcs.Task;
        };

        relayClient.ChildMicConsentRequested = () =>
        {
            var tcs = new TaskCompletionSource<bool>();
            uiDispatcher.BeginInvoke(() =>
            {
                using var dlg = new MicConsentDialog();
                tcs.TrySetResult(dlg.ShowDialog() == DialogResult.Yes);
            });
            return tcs.Task;
        };

        relayClient.ChatMessageReceived += chat =>
        {
            uiDispatcher.BeginInvoke(() => chatBox.ShowMessage(chat.SenderName, chat.Message));
        };

        relayClient.CredentialsInvalidated += () =>
        {
            uiDispatcher.BeginInvoke(() => tray?.ShowPairingDialog());
        };

        lockWatcher.LockStateChanged += state =>
        {
            if (state == DeviceSessionState.Locked)
            {
                relayClient.StopChildMic();
                relayClient.StopChildCamera();
            }
            windowTracker.SetPaused(state == DeviceSessionState.Locked);
            coordinator.OnLockStateChanged(state);
            _ = relayClient.SendLockStateAsync(state);
            tray?.UpdateStatus(relayClient.IsConnected, state);
        };

        coordinator.SessionRevokedOnLock += (sid, reason) => _ = relayClient.SendSessionRevokedOnLockAsync(sid, reason);
        relayClient.ConnectionStateChanged += connected => tray?.UpdateStatus(connected, lockWatcher.CurrentState);

        tray = new TrayApplicationContext(
            coordinator,
            onStopAssistance: () =>
            {
                var active = coordinator.ActiveSessionId;
                coordinator.TerminateSession();
                _ = relayClient.SendTerminateSessionAsync(active);
            },
            onResetPairing: () => relayClient.ClearCredentialsAndDisconnect(),
            onPairAsync: (code, serverUrl) => relayClient.PairWithCodeAsync(code, serverUrl),
            getServerUrl: () => relayClient.CurrentHttpBaseUrl,
            onExitAsync: async () =>
            {
                windowTracker.FlushNow();
                await powerMonitor.RecordCleanShutdownAsync("Agent exited by user");
            });

        AutoStartHelper.EnableAutoStart();
        if (!relayClient.IsPaired)
        {
            uiDispatcher.BeginInvoke(() => tray.ShowPairingDialog());
        }

        relayClient.StartBackgroundLoop();
        Application.Run(tray);
    }
}
