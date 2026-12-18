using Microsoft.Data.Sqlite;
using Cheriva.ChildAgent.Data;
using Cheriva.Shared.Models;
using Xunit;

namespace Cheriva.ChildAgent.Tests;

public sealed class RetentionPolicyTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"child_ret_{Guid.NewGuid():N}.db");
    private ChildDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new ChildDatabase(_dbPath);
        string schema = Path.Combine(AppContext.BaseDirectory, "child_schema.sql");
        await _db.InitializeAsync(schema);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task PurgeExpiredRecords_RemovesOlderThan7Days_AndKeepsRecent()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        // 8 days old -> should be purged
        await _db.RecordAppUsageAsync(new AppUsageRecord
        {
            ProcessName = "old_game",
            StartUtc = now.AddDays(-8),
            EndUtc = now.AddDays(-8).AddMinutes(10),
            DurationSeconds = 600,
            UsageDate = now.AddDays(-8).ToString("yyyy-MM-dd")
        });

        // 2 days old -> should be retained
        await _db.RecordAppUsageAsync(new AppUsageRecord
        {
            ProcessName = "chrome",
            StartUtc = now.AddDays(-2),
            EndUtc = now.AddDays(-2).AddMinutes(20),
            DurationSeconds = 1200,
            UsageDate = now.AddDays(-2).ToString("yyyy-MM-dd")
        });

        int purged = await _db.PurgeExpiredRecordsAsync(retentionDays: 7, nowUtc: now);
        Assert.Equal(1, purged);

        var report = await _db.BuildSevenDayReportAsync("dev_1", 7, now);
        Assert.Single(report.DailyTotals);
        Assert.Equal(1200, report.DailyTotals[0].TotalActiveSeconds);
        Assert.Single(report.AppBreakdowns);
        Assert.Equal("chrome", report.AppBreakdowns[0].ProcessName);
    }
}
