namespace Cheriva.Shared.Models;

/// <summary>
/// Represents a single foreground application usage interval recorded on the child device.
/// </summary>
public sealed record AppUsageRecord
{
    public long Id { get; init; }
    public required string ProcessName { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public DateTimeOffset StartUtc { get; init; }
    public DateTimeOffset EndUtc { get; init; }
    public long DurationSeconds { get; init; }
    public required string UsageDate { get; init; } // YYYY-MM-DD
}

/// <summary>
/// Aggregated usage for a single application on a given day or across the 7-day window.
/// </summary>
public sealed record DailyAppSummary(
    string UsageDate,
    string ProcessName,
    long TotalSeconds,
    int LaunchCount);

/// <summary>
/// Overall computer usage total for a single day.
/// </summary>
public sealed record DailyTotalUsage(
    string UsageDate,
    long TotalActiveSeconds);

/// <summary>
/// Complete 7-day rolling activity report transmitted from Child Agent / Relay to Parent App.
/// </summary>
public sealed record SevenDayReport(
    string DeviceId,
    DateTimeOffset GeneratedUtc,
    IReadOnlyList<DailyTotalUsage> DailyTotals,
    IReadOnlyList<DailyAppSummary> AppBreakdowns,
    IReadOnlyList<AppUsageRecord> RecentSessions);

/// <summary>
/// System power and availability event types.
/// </summary>
public enum PowerEventType
{
    Startup = 0,
    Shutdown = 1,
    UnexpectedShutdown = 2,
    OnlineHeartbeat = 3
}

/// <summary>
/// Chronological system startup, shutdown, or interruption record.
/// </summary>
public sealed record PowerEventRecord(
    long Id,
    PowerEventType EventType,
    DateTimeOffset TimestampUtc,
    long? SessionDurationSeconds,
    string Details);
