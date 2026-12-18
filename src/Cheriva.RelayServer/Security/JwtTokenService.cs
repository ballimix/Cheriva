using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using Cheriva.Shared.Security;

namespace Cheriva.RelayServer.Security;

public sealed class JwtOptions
{
    public string SigningKeyBase64 { get; init; } = string.Empty;
    public string Issuer { get; init; } = "Cheriva.RelayServer";
    public string Audience { get; init; } = "Cheriva.Clients";
    public int AccessTokenMinutes { get; init; } = 30;
}

/// <summary>
/// Issues and validates role-scoped JWT access tokens for Parent and ChildAgent clients.
/// </summary>
public sealed class JwtTokenService
{
    private readonly JwtOptions _options;
    private readonly SymmetricSecurityKey _signingKey;

    public JwtTokenService(JwtOptions options)
    {
        _options = options;
        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(options.SigningKeyBase64);
        }
        catch
        {
            keyBytes = [];
        }

        // Fallback ephemeral 256-bit key for local dev if placeholder is still present
        if (keyBytes.Length < 32)
        {
            keyBytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.IsNullOrEmpty(options.SigningKeyBase64) ? "dev-ephemeral-key" : options.SigningKeyBase64));
        }

        _signingKey = new SymmetricSecurityKey(keyBytes);
    }

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = _options.Issuer,
        ValidateAudience = true,
        ValidAudience = _options.Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _signingKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30)
    };

    public (string Token, DateTimeOffset ExpiresUtc) IssueParentToken(string parentAccountId, string email)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(Math.Max(_options.AccessTokenMinutes, 1440));
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, parentAccountId),
            new Claim(JwtRegisteredClaimNames.Email, email),
            new Claim(ClaimTypes.Role, Roles.Parent),
            new Claim("parent_id", parentAccountId),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        return (WriteToken(claims, expires.UtcDateTime), expires);
    }

    public (string Token, DateTimeOffset ExpiresUtc) IssueChildAgentToken(string deviceId, string parentAccountId)
    {
        var expires = DateTimeOffset.UtcNow.AddDays(365);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, deviceId),
            new Claim(ClaimTypes.Role, Roles.ChildAgent),
            new Claim("device_id", deviceId),
            new Claim("parent_id", parentAccountId),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        return (WriteToken(claims, expires.UtcDateTime), expires);
    }

    private string WriteToken(IEnumerable<Claim> claims, DateTime expiresUtc)
    {
        var creds = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: DateTime.UtcNow.AddSeconds(-5),
            expires: expiresUtc,
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
