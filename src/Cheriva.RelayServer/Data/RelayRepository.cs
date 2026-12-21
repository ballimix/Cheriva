using Microsoft.Data.Sqlite;
using Cheriva.Shared.Models;
using Cheriva.Shared.Security;

namespace Cheriva.RelayServer.Data;

/// <summary>
/// SQLite persistence layer for Parent accounts, paired devices, pairing codes, remote sessions, and audit logs.
/// </summary>
public sealed class RelayRepository
{
    private readonly string _connectionString;

    public RelayRepository(string databasePath)
    {
        string expanded = Environment.ExpandEnvironmentVariables(databasePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(expanded));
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

        await using var resetCmd = conn.CreateCommand();
        resetCmd.CommandText = "UPDATE Devices SET IsOnline = 0, SessionState = 'Unknown';";
        await resetCmd.ExecuteNonQueryAsync();
    }

    public async Task<string?> CreateParentAccountAsync(string email, string password)
    {
        string normalizedEmail = email.Trim().ToLowerInvariant();
        string accountId = $"par_{Guid.NewGuid():N}";
        var (hash, salt) = CryptoHelpers.HashPassword(password);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ParentAccounts (AccountId, Email, PasswordHash, PasswordSalt, CreatedUtc)
            VALUES ($id, $email, $hash, $salt, $created);
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$email", normalizedEmail);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$salt", salt);
        cmd.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));

        try
        {
            await cmd.ExecuteNonQueryAsync();
            return accountId;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // UNIQUE constraint failed
        {
            return null;
        }
    }

    public async Task<string?> AuthenticateParentAsync(string email, string password)
    {
        string normalizedEmail = email.Trim().ToLowerInvariant();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AccountId, PasswordHash, PasswordSalt FROM ParentAccounts WHERE Email = $email;";
        cmd.Parameters.AddWithValue("$email", normalizedEmail);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        string accountId = reader.GetString(0);
        string hash = reader.GetString(1);
        string salt = reader.GetString(2);
        return CryptoHelpers.VerifyPassword(password, hash, salt) ? accountId : null;
    }

    public async Task<(string Code, DateTimeOffset ExpiresUtc)> CreatePairingCodeAsync(string parentAccountId, int ttlMinutes)
    {
        string code = CryptoHelpers.GeneratePairingCode();
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(ttlMinutes);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PairingCodes (Code, ParentAccountId, CreatedUtc, ExpiresUtc, IsUsed)
            VALUES ($code, $parentId, $created, $expires, 0);
            """;
        cmd.Parameters.AddWithValue("$code", code);
        cmd.Parameters.AddWithValue("$parentId", parentAccountId);
        cmd.Parameters.AddWithValue("$created", now.ToString("O"));
        cmd.Parameters.AddWithValue("$expires", expires.ToString("O"));
        await cmd.ExecuteNonQueryAsync();

        return (code, expires);
    }

    public async Task<(string DeviceId, string ParentAccountId, string RefreshToken)?> RedeemPairingCodeAsync(PairingRequest request)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        string normalizedCode = request.PairingCode.Trim().ToUpperInvariant();
        string? parentAccountId = null;
        string? expiresText = null;
        int isUsed = 1;

        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = "SELECT ParentAccountId, ExpiresUtc, IsUsed FROM PairingCodes WHERE Code = $code;";
            selectCmd.Parameters.AddWithValue("$code", normalizedCode);
            await using var reader = await selectCmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                parentAccountId = reader.GetString(0);
                expiresText = reader.GetString(1);
                isUsed = reader.GetInt32(2);
            }
        }

        if (parentAccountId is null || isUsed != 0 || !DateTimeOffset.TryParse(expiresText, out var expiresUtc) || expiresUtc < DateTimeOffset.UtcNow)
        {
            await tx.RollbackAsync();
            return null;
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using (var markCmd = conn.CreateCommand())
        {
            markCmd.Transaction = tx;
            markCmd.CommandText = "UPDATE PairingCodes SET IsUsed = 1, UsedUtc = $now WHERE Code = $code AND IsUsed = 0;";
            markCmd.Parameters.AddWithValue("$now", now);
            markCmd.Parameters.AddWithValue("$code", normalizedCode);
            if (await markCmd.ExecuteNonQueryAsync() != 1)
            {
                await tx.RollbackAsync();
                return null;
            }
        }

        string deviceId = $"dev_{Guid.NewGuid():N}";
        string refreshToken = CryptoHelpers.GenerateSecureToken(48);
        string refreshHash = CryptoHelpers.Sha256Hex(refreshToken);

        await using (var insertDev = conn.CreateCommand())
        {
            insertDev.Transaction = tx;
            insertDev.CommandText = """
                INSERT INTO Devices (DeviceId, ParentAccountId, DeviceName, OsVersion, PublicKeyPem, RefreshTokenHash, IsOnline, SessionState, LastSeenUtc, PairedUtc)
                VALUES ($id, $parentId, $name, $os, $pub, $rtHash, 0, 'Unknown', $now, $now);
                """;
            insertDev.Parameters.AddWithValue("$id", deviceId);
            insertDev.Parameters.AddWithValue("$parentId", parentAccountId);
            insertDev.Parameters.AddWithValue("$name", request.DeviceName.Trim());
            insertDev.Parameters.AddWithValue("$os", request.OsVersion.Trim());
            insertDev.Parameters.AddWithValue("$pub", request.PublicKeyPem);
            insertDev.Parameters.AddWithValue("$rtHash", refreshHash);
            insertDev.Parameters.AddWithValue("$now", now);
            await insertDev.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return (deviceId, parentAccountId, refreshToken);
    }

    public async Task<IReadOnlyList<DeviceStatusDto>> GetDevicesForParentAsync(string parentAccountId)
    {
        var list = new List<DeviceStatusDto>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, OsVersion, IsOnline, SessionState, LastSeenUtc, PairedUtc
            FROM Devices
            WHERE ParentAccountId = $parentId
            ORDER BY IsOnline DESC, LastSeenUtc DESC, DeviceName ASC;
            """;
        cmd.Parameters.AddWithValue("$parentId", parentAccountId);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new DeviceStatusDto
            {
                DeviceId = reader.GetString(0),
                DeviceName = reader.GetString(1),
                OsVersion = reader.GetString(2),
                IsOnline = reader.GetInt32(3) == 1,
                SessionState = Enum.TryParse<DeviceSessionState>(reader.GetString(4), out var st) ? st : DeviceSessionState.Unknown,
                LastSeenUtc = DateTimeOffset.Parse(reader.GetString(5)),
                PairedUtc = DateTimeOffset.Parse(reader.GetString(6))
            });
        }
        return list;
    }

    public async Task<bool> DeleteDeviceForParentAsync(string parentAccountId, string deviceId)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        await using (var delSessions = conn.CreateCommand())
        {
            delSessions.Transaction = tx;
            delSessions.CommandText = "DELETE FROM RemoteSessions WHERE DeviceId = $id AND ParentAccountId = $parentId;";
            delSessions.Parameters.AddWithValue("$id", deviceId);
            delSessions.Parameters.AddWithValue("$parentId", parentAccountId);
            await delSessions.ExecuteNonQueryAsync();
        }

        int rows;
        await using (var delDevice = conn.CreateCommand())
        {
            delDevice.Transaction = tx;
            delDevice.CommandText = "DELETE FROM Devices WHERE DeviceId = $id AND ParentAccountId = $parentId;";
            delDevice.Parameters.AddWithValue("$id", deviceId);
            delDevice.Parameters.AddWithValue("$parentId", parentAccountId);
            rows = await delDevice.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return rows > 0;
    }

    public async Task<string?> GetDeviceOwnerAsync(string deviceId)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ParentAccountId FROM Devices WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        var result = await cmd.ExecuteScalarAsync();
        return result as string;
    }

    public async Task UpdateDevicePresenceAsync(string deviceId, bool isOnline, DeviceSessionState? sessionState = null)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sessionState.HasValue
            ? "UPDATE Devices SET IsOnline = $online, SessionState = $state, LastSeenUtc = $now WHERE DeviceId = $id;"
            : "UPDATE Devices SET IsOnline = $online, LastSeenUtc = $now WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$online", isOnline ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", deviceId);
        if (sessionState.HasValue)
            cmd.Parameters.AddWithValue("$state", sessionState.Value.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task CreateRemoteSessionAsync(string sessionId, string deviceId, string parentAccountId, RemoteAssistanceMode mode)
    {
        var status = mode == RemoteAssistanceMode.ViewOnly
            ? RemoteSessionStatus.Active
            : RemoteSessionStatus.PendingConsent;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO RemoteSessions (SessionId, DeviceId, ParentAccountId, Mode, Status, RequestedUtc, ApprovedUtc)
            VALUES ($sid, $did, $pid, $mode, $status, $now, $approved);
            """;
        var now = DateTimeOffset.UtcNow.ToString("O");
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$did", deviceId);
        cmd.Parameters.AddWithValue("$pid", parentAccountId);
        cmd.Parameters.AddWithValue("$mode", mode.ToString());
        cmd.Parameters.AddWithValue("$status", status.ToString());
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$approved", status == RemoteSessionStatus.Active ? now : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateRemoteSessionStatusAsync(string sessionId, RemoteSessionStatus status)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = status switch
        {
            RemoteSessionStatus.Active => "UPDATE RemoteSessions SET Status = $status, ApprovedUtc = $now WHERE SessionId = $sid;",
            _ => "UPDATE RemoteSessions SET Status = $status, EndedUtc = $now WHERE SessionId = $sid;"
        };
        cmd.Parameters.AddWithValue("$status", status.ToString());
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task AddAuditLogAsync(string actorRole, string actorId, string? deviceId, string action, string outcome, string details, string ipAddress = "")
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AuditLogs (TimestampUtc, ActorRole, ActorId, DeviceId, Action, Outcome, Details, IpAddress)
            VALUES ($ts, $role, $actor, $dev, $action, $outcome, $details, $ip);
            """;
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$role", actorRole);
        cmd.Parameters.AddWithValue("$actor", actorId);
        cmd.Parameters.AddWithValue("$dev", (object?)deviceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$outcome", outcome);
        cmd.Parameters.AddWithValue("$details", details);
        cmd.Parameters.AddWithValue("$ip", ipAddress);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<AuditLogEntry>> GetAuditLogsForParentAsync(string parentAccountId, int limit = 100)
    {
        var list = new List<AuditLogEntry>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.Id, a.TimestampUtc, a.ActorRole, a.ActorId, a.DeviceId, a.Action, a.Outcome, a.Details, a.IpAddress
            FROM AuditLogs a
            LEFT JOIN Devices d ON a.DeviceId = d.DeviceId
            WHERE a.ActorId = $parentId OR d.ParentAccountId = $parentId
            ORDER BY a.Id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$parentId", parentAccountId);
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new AuditLogEntry(
                reader.GetInt64(0),
                DateTimeOffset.Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8)));
        }
        return list;
    }
}
