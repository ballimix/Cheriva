using Microsoft.Win32;
using Cheriva.ChildAgent.Data;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.Monitoring;

/// <summary>
/// Logs Windows startup, clean shutdown, and detectable unexpected shutdowns/interruptions.
/// </summary>
public sealed class PowerEventMonitor : IDisposable
{
    private const string KeyLastBoot = "LastBootUtc";
    private const string KeyLastHeartbeat = "LastHeartbeatUtc";
    private const string KeyCleanShutdown = "CleanShutdownRecorded";

    private readonly ChildDatabase _db;
    private readonly System.Threading.Timer _heartbeatTimer;
    private DateTimeOffset _bootTimeUtc;

    public PowerEventMonitor(ChildDatabase db)
    {
        _db = db;
        _heartbeatTimer = new System.Threading.Timer(_ => _ = RecordHeartbeatAsync(), null, Timeout.Infinite, Timeout.Infinite);
        SystemEvents.SessionEnding += OnSessionEnding;
    }

    public async Task InitializeOnStartupAsync()
    {
        var now = DateTimeOffset.UtcNow;
        string? prevBootStr = await _db.GetStateAsync(KeyLastBoot);
        string? prevHbStr = await _db.GetStateAsync(KeyLastHeartbeat);
        string? cleanFlag = await _db.GetStateAsync(KeyCleanShutdown);

        if (cleanFlag == "0" &&
            DateTimeOffset.TryParse(prevBootStr, out var prevBoot) &&
            DateTimeOffset.TryParse(prevHbStr, out var prevHb))
        {
            long duration = Math.Max(0, (long)(prevHb - prevBoot).TotalSeconds);
            await _db.RecordPowerEventAsync(
                PowerEventType.UnexpectedShutdown,
                prevHb,
                duration,
                "Previous session ended without a clean Windows shutdown signal.");
        }

        _bootTimeUtc = now;
        await _db.RecordPowerEventAsync(PowerEventType.Startup, now, null, Environment.MachineName);
        await _db.SetStateAsync(KeyLastBoot, now.ToString("O"));
        await _db.SetStateAsync(KeyLastHeartbeat, now.ToString("O"));
        await _db.SetStateAsync(KeyCleanShutdown, "0");

        _heartbeatTimer.Change(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    private async Task RecordHeartbeatAsync()
    {
        try
        {
            await _db.SetStateAsync(KeyLastHeartbeat, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch { }
    }

    public async Task RecordCleanShutdownAsync(string reason = "Normal Windows shutdown/exit")
    {
        var now = DateTimeOffset.UtcNow;
        long duration = Math.Max(0, (long)(now - _bootTimeUtc).TotalSeconds);
        await _db.RecordPowerEventAsync(PowerEventType.Shutdown, now, duration, reason);
        await _db.SetStateAsync(KeyCleanShutdown, "1");
        await _db.SetStateAsync(KeyLastHeartbeat, now.ToString("O"));
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        RecordCleanShutdownAsync($"Windows {e.Reason}").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        _heartbeatTimer.Dispose();
    }
}
