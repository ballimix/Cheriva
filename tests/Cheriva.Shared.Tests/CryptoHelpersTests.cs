using Cheriva.Shared.Security;
using Xunit;

namespace Cheriva.Shared.Tests;

public sealed class CryptoHelpersTests
{
    [Fact]
    public void GeneratePairingCode_MatchesExpectedFormat()
    {
        string code = CryptoHelpers.GeneratePairingCode();
        Assert.Equal(9, code.Length);
        Assert.Equal('-', code[4]);
    }

    [Fact]
    public void HashAndVerifyPassword_WorksAndRejectsWrongPassword()
    {
        var (hash, salt) = CryptoHelpers.HashPassword("StrongP@ssword!2026");

        Assert.True(CryptoHelpers.VerifyPassword("StrongP@ssword!2026", hash, salt));
        Assert.False(CryptoHelpers.VerifyPassword("WrongPassword", hash, salt));
    }

    [Fact]
    public void DeviceKeyPair_SignAndVerifyChallenge_Succeeds()
    {
        var (pubPem, privPem) = CryptoHelpers.GenerateDeviceKeyPair();
        const string challenge = "nonce-123456";

        string signature = CryptoHelpers.SignChallenge(privPem, challenge);

        Assert.True(CryptoHelpers.VerifyChallengeSignature(pubPem, challenge, signature));
        Assert.False(CryptoHelpers.VerifyChallengeSignature(pubPem, "tampered", signature));
    }
}
