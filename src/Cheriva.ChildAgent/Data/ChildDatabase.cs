using Microsoft.Data.Sqlite;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.Data;

/// <summary>
/// Manages local SQLite storage for 7-day rolling application usage and system power events.
/// </summary>
public sealed class ChildDatabase
{
    private readonly string _connectionString;

    public ChildDatabase(string databasePath)
    {
        string expanded = Environment.ExpandEnvironmentVariables(databasePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(expanded));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = expanded,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public async Task InitializeAsync(string schemaSqlPath)
    {
        string sql = await File.ReadAllTextAsync(schemaSqlPath);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RecordAppUsageAsync(AppUsageRecord record)
    {
        if (record.DurationSeconds <= 0) return;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppUsageRecords (ProcessName, ExecutablePath, WindowTitle, StartUtc, EndUtc, DurationSeconds, UsageDate)
            VALUES ($proc, $exe, $title, $start, $end, $dur, $date);
            """;
        cmd.Parameters.AddWithValue("$proc", record.ProcessName);
        cmd.Parameters.AddWithValue("$exe", record.ExecutablePath);
        cmd.Parameters.AddWithValue("$title", record.WindowTitle);
        cmd.Parameters.AddWithValue("$start", record.StartUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$end", record.EndUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$dur", record.DurationSeconds);
        cmd.Parameters.AddWithValue("$date", record.UsageDate);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RecordPowerEventAsync(PowerEventType eventType, DateTimeOffset timestampUtc, long? sessionDurationSeconds = null, string details = "")
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PowerEvents (EventType, TimestampUtc, SessionDurationSeconds, Details)
            VALUES ($type, $ts, $dur, $details);
            """;
        cmd.Parameters.AddWithValue("$type", eventType.ToString());
        cmd.Parameters.AddWithValue("$ts", timestampUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$dur", (object?)sessionDurationSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$details", details);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetStateAsync(string key)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM AgentState WHERE Key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return await cmd.ExecuteScalarAsync() as string;
    }

    public async Task SetStateAsync(string key, string value)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AgentState (Key, Value, UpdatedUtc) VALUES ($k, $v, $now)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value, UpdatedUtc = excluded.UpdatedUtc;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Automatically removes activity and power records older than the rolling retention window (default 7 days).
    /// </summary>
    public async Task<int> PurgeExpiredRecordsAsync(int retentionDays = 7, DateTimeOffset? nowUtc = null)
    {
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).AddDays(-retentionDays);
        string cutoffIso = cutoff.ToString("O");

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        int deleted = 0;
        await using (var cmd1 = conn.CreateCommand())
        {
            cmd1.CommandText = "DELETE FROM AppUsageRecords WHERE StartUtc < $cutoff;";
            cmd1.Parameters.AddWithValue("$cutoff", cutoffIso);
            deleted += await cmd1.ExecuteNonQueryAsync();
        }

        await using (var cmd2 = conn.CreateCommand())
        {
            cmd2.CommandText = "DELETE FROM PowerEvents WHERE TimestampUtc < $cutoff;";
            cmd2.Parameters.AddWithValue("$cutoff", cutoffIso);
            deleted += await cmd2.ExecuteNonQueryAsync();
        }

        if (deleted > 0)
        {
            await using var opt = conn.CreateCommand();
            opt.CommandText = "PRAGMA optimize;";
            await opt.ExecuteNonQueryAsync();
        }

        return deleted;
    }

    public async Task<SevenDayReport> BuildSevenDayReportAsync(string deviceId, int retentionDays = 7, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        string cutoffIso = now.AddDays(-retentionDays).ToString("O");

        var dailyTotals = new List<DailyTotalUsage>();
        var appBreakdowns = new List<DailyAppSummary>();
        var recentSessions = new List<AppUsageRecord>();

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        await using (var cmdTotals = conn.CreateCommand())
        {
            cmdTotals.CommandText = """
                SELECT UsageDate, SUM(DurationSeconds)
                FROM AppUsageRecords
                WHERE StartUtc >= $cutoff
                GROUP BY UsageDate
                ORDER BY UsageDate ASC;
                """;
            cmdTotals.Parameters.AddWithValue("$cutoff", cutoffIso);
            await using var r = await cmdTotals.ExecuteReaderAsync();
            while (await r.ReadAsync())
                dailyTotals.Add(new DailyTotalUsage(r.GetString(0), r.GetInt64(1)));
        }

        await using (var cmdApps = conn.CreateCommand())
        {
            cmdApps.CommandText = """
                SELECT UsageDate, ProcessName, SUM(DurationSeconds), COUNT(*)
                FROM AppUsageRecords
                WHERE StartUtc >= $cutoff
                GROUP BY UsageDate, ProcessName
                ORDER BY UsageDate DESC, SUM(DurationSeconds) DESC;
                """;
            cmdApps.Parameters.AddWithValue("$cutoff", cutoffIso);
            await using var r = await cmdApps.ExecuteReaderAsync();
            while (await r.ReadAsync())
                appBreakdowns.Add(new DailyAppSummary(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt32(3)));
        }

        await using (var cmdRecent = conn.CreateCommand())
        {
            cmdRecent.CommandText = """
                SELECT Id, ProcessName, ExecutablePath, WindowTitle, StartUtc, EndUtc, DurationSeconds, UsageDate
                FROM AppUsageRecords
                WHERE StartUtc >= $cutoff
                ORDER BY Id DESC
                LIMIT 200;
                """;
            cmdRecent.Parameters.AddWithValue("$cutoff", cutoffIso);
            await using var r = await cmdRecent.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                recentSessions.Add(new AppUsageRecord
                {
                    Id = r.GetInt64(0),
                    ProcessName = r.GetString(1),
                    ExecutablePath = r.GetString(2),
                    WindowTitle = r.GetString(3),
                    StartUtc = DateTimeOffset.Parse(r.GetString(4)),
                    EndUtc = DateTimeOffset.Parse(r.GetString(5)),
                    DurationSeconds = r.GetInt64(6),
                    UsageDate = r.GetString(7)
                });
            }
        }

        return new SevenDayReport(deviceId, now, dailyTotals, appBreakdowns, recentSessions);
    }

    public async Task<IReadOnlyList<PowerEventRecord>> GetPowerHistoryAsync(int limit = 200)
    {
        var list = new List<PowerEventRecord>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, EventType, TimestampUtc, SessionDurationSeconds, Details
            FROM PowerEvents
            ORDER BY TimestampUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var type = Enum.TryParse<PowerEventType>(r.GetString(1), out var parsed)
                ? parsed
                : PowerEventType.OnlineHeartbeat;
            list.Add(new PowerEventRecord(
                r.GetInt64(0),
                type,
                DateTimeOffset.Parse(r.GetString(2)),
                r.IsDBNull(3) ? null : r.GetInt64(3),
                r.GetString(4)));
        }
        return list;
    }
}
