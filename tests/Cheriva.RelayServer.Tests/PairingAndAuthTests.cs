using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Cheriva.RelayServer.Data;
using Cheriva.RelayServer.Security;
using Cheriva.Shared.Models;
using Cheriva.Shared.Security;
using Xunit;

namespace Cheriva.RelayServer.Tests;

public sealed class PairingAndAuthTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"relay_test_{Guid.NewGuid():N}.db");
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
    public async Task ParentAccount_And_SingleUsePairingCode_WorkEndToEnd()
    {
        string? parentId = await _repo.CreateParentAccountAsync("parent@example.com", "SecurePass123!");
        Assert.NotNull(parentId);
        Assert.Null(await _repo.CreateParentAccountAsync("parent@example.com", "SecurePass123!"));

        string? authId = await _repo.AuthenticateParentAsync("parent@example.com", "SecurePass123!");
        Assert.Equal(parentId, authId);

        var (code, _) = await _repo.CreatePairingCodeAsync(parentId!, 10);
        var (pubPem, _) = CryptoHelpers.GenerateDeviceKeyPair();

        var redeem1 = await _repo.RedeemPairingCodeAsync(new PairingRequest(code, "Kids-Laptop", "Windows 11", pubPem));
        Assert.NotNull(redeem1);
        Assert.Equal(parentId, redeem1.Value.ParentAccountId);

        // Single-use enforcement: second redemption must fail
        var redeem2 = await _repo.RedeemPairingCodeAsync(new PairingRequest(code, "Attacker-PC", "Windows 11", pubPem));
        Assert.Null(redeem2);
    }

    [Fact]
    public void JwtTokenService_IssuesRoleScopedTokens()
    {
        var jwt = new JwtTokenService(new JwtOptions { SigningKeyBase64 = Convert.ToBase64String(new byte[32]) });
        var (parentToken, _) = jwt.IssueParentToken("par_1", "parent@example.com");
        var (childToken, _) = jwt.IssueChildAgentToken("dev_1", "par_1");

        var handler = new JwtSecurityTokenHandler();
        var parentPrincipal = handler.ValidateToken(parentToken, jwt.CreateValidationParameters(), out _);
        var childPrincipal = handler.ValidateToken(childToken, jwt.CreateValidationParameters(), out _);

        Assert.Equal(Roles.Parent, parentPrincipal.FindFirstValue(ClaimTypes.Role));
        Assert.Equal(Roles.ChildAgent, childPrincipal.FindFirstValue(ClaimTypes.Role));
    }
}
