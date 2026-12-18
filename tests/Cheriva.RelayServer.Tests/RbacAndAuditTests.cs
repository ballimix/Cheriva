using Microsoft.Data.Sqlite;
using Cheriva.RelayServer.Data;
using Cheriva.RelayServer.Services;
using Cheriva.Shared.Models;
using Cheriva.Shared.Security;
using Xunit;

namespace Cheriva.RelayServer.Tests;

public sealed class RbacAndAuditTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"relay_rbac_{Guid.NewGuid():N}.db");
    private RelayRepository _repo = null!;

    public async Task InitializeAsync()
    {
        _repo = new RelayRepository(_dbPath);
        string schema = Path.Combine(AppContext.BaseDirectory, "relay_schema.sql");
        await _repo.InitializeAsync(schema);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task DeviceOwnership_And_AuditLogs_AreIsolatedPerParent()
    {
        string parentA = (await _repo.CreateParentAccountAsync("a@example.com", "Password123!"))!;
        string parentB = (await _repo.CreateParentAccountAsync("b@example.com", "Password123!"))!;

        var (codeA, _) = await _repo.CreatePairingCodeAsync(parentA, 10);
        var (pubPem, _) = CryptoHelpers.GenerateDeviceKeyPair();
        var paired = (await _repo.RedeemPairingCodeAsync(new PairingRequest(codeA, "Child-PC", "Windows 10", pubPem)))!.Value;

        Assert.Equal(parentA, await _repo.GetDeviceOwnerAsync(paired.DeviceId));
        Assert.Empty(await _repo.GetDevicesForParentAsync(parentB));
        Assert.Single(await _repo.GetDevicesForParentAsync(parentA));

        await _repo.AddAuditLogAsync(Roles.Parent, parentA, paired.DeviceId, "RemoteSession_Interactive", "Approved", "User consented");
        Assert.Single(await _repo.GetAuditLogsForParentAsync(parentA));
        Assert.Empty(await _repo.GetAuditLogsForParentAsync(parentB));
    }

    [Fact]
    public void ConnectionRegistry_TracksLockStateAndActiveInteractiveSessions()
    {
        var registry = new ConnectionRegistry();
        var sid = Guid.NewGuid();
        registry.SetDeviceLockState("dev_1", DeviceSessionState.Unlocked);
        registry.UpsertSession(sid, new ActiveSessionState
        {
            SessionId = sid.ToString("D"),
            DeviceId = "dev_1",
            ParentAccountId = "par_1",
            Mode = RemoteAssistanceMode.Interactive,
            Status = RemoteSessionStatus.Active
        });

        Assert.Single(registry.GetActiveInteractiveSessionsForDevice("dev_1"));
        registry.SetDeviceLockState("dev_1", DeviceSessionState.Locked);
        Assert.Equal(DeviceSessionState.Locked, registry.GetDeviceLockState("dev_1"));
    }
}
