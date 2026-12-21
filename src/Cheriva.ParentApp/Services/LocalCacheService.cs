using System.IO;
using Microsoft.Data.Sqlite;
using Cheriva.Shared.Models;

namespace Cheriva.ParentApp.Services;

/// <summary>
/// Local SQLite cache for Parent Desktop Application so reports and nickname settings persist offline.
/// </summary>
public sealed class LocalCacheService
{
    private readonly string _connectionString;

    public LocalCacheService(string databasePath)
    {
        string expanded = Environment.ExpandEnvironmentVariables(databasePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(expanded));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = expanded,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public async Task InitializeAsync(string schemaPath)
    {
        string sql = await File.ReadAllTextAsync(schemaPath).ConfigureAwait(false);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task<string?> GetSettingAsync(string key)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM ParentSettings WHERE Key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return await cmd.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    public async Task SetSettingAsync(string key, string value)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ParentSettings (Key, Value) VALUES ($k, $v)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task DeleteSettingAsync(string key)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ParentSettings WHERE Key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task SaveSevenDayReportAsync(SevenDayReport report)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);

        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM CachedDailyUsage WHERE DeviceId = $did;";
            del.Parameters.AddWithValue("$did", report.DeviceId);
            await del.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        foreach (var item in report.AppBreakdowns)
        {
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO CachedDailyUsage (DeviceId, UsageDate, ProcessName, TotalSeconds, LaunchCount)
                VALUES ($did, $date, $proc, $sec, $cnt);
                """;
            ins.Parameters.AddWithValue("$did", report.DeviceId);
            ins.Parameters.AddWithValue("$date", item.UsageDate);
            ins.Parameters.AddWithValue("$proc", item.ProcessName);
            ins.Parameters.AddWithValue("$sec", item.TotalSeconds);
            ins.Parameters.AddWithValue("$cnt", item.LaunchCount);
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await tx.CommitAsync().ConfigureAwait(false);
    }
}
