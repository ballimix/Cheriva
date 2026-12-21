using System.Security.Authentication;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Cheriva.RelayServer.Data;
using Cheriva.RelayServer.Security;
using Cheriva.RelayServer.Services;
using Cheriva.Shared.Models;
using Cheriva.Shared.Security;

var builder = WebApplication.CreateBuilder(args);

var relaySection = builder.Configuration.GetSection("Relay");
string dbPath = relaySection["DatabasePath"] ?? "relay.db";
string certPath = relaySection["CertificatePath"] ?? "";
string certPwd = relaySection["CertificatePassword"] ?? "";
int pairingTtl = relaySection.GetValue("PairingCodeTtlMinutes", 10);

var jwtOptions = new JwtOptions
{
    SigningKeyBase64 = relaySection["JwtSigningKeyBase64"] ?? "",
    Issuer = relaySection["JwtIssuer"] ?? "Cheriva.RelayServer",
    Audience = relaySection["JwtAudience"] ?? "Cheriva.Clients",
    AccessTokenMinutes = relaySection.GetValue("AccessTokenMinutes", 30)
};

var tokenService = new JwtTokenService(jwtOptions);
var repository = new RelayRepository(dbPath);
string schemaPath = Path.Combine(AppContext.BaseDirectory, "relay_schema.sql");
if (!File.Exists(schemaPath))
    schemaPath = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "db", "relay_schema.sql");
await repository.InitializeAsync(schemaPath);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ConfigureHttpsDefaults(https =>
    {
        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        if (!string.IsNullOrWhiteSpace(certPath) && File.Exists(certPath))
        {
            https.ServerCertificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(certPath, certPwd);
        }
    });
});

builder.Services.AddSingleton(tokenService);
builder.Services.AddSingleton(repository);
builder.Services.AddSingleton(new SlidingWindowRateLimiter(maxRequests: 12, TimeSpan.FromMinutes(1)));
builder.Services.AddSingleton<ConnectionRegistry>();
builder.Services.AddSingleton<RelayRouter>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = tokenService.CreateValidationParameters();
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) && context.Request.Path.StartsWithSegments("/ws"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(PolicyNames.ParentOnly, p => p.RequireRole(Roles.Parent));
    options.AddPolicy(PolicyNames.ChildAgentOnly, p => p.RequireRole(Roles.ChildAgent));
});

var app = builder.Build();
app.UseHttpsRedirection();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseAuthentication();
app.UseAuthorization();

// --- Auth & Pairing REST API ---
app.MapPost("/api/auth/register", async (AuthCredentials req, RelayRepository repo, JwtTokenService jwt, SlidingWindowRateLimiter limiter, HttpContext ctx) =>
{
    string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
    if (!limiter.IsAllowed($"reg:{ip}")) return Results.StatusCode(429);
    if (string.IsNullOrWhiteSpace(req.Email) || req.Password.Length < 8)
        return Results.BadRequest(new { Error = "Valid email and password (min 8 chars) required." });

    string? accountId = await repo.CreateParentAccountAsync(req.Email, req.Password);
    if (accountId is null) return Results.Conflict(new { Error = "Account already exists." });

    await repo.AddAuditLogAsync(Roles.Parent, accountId, null, "ParentRegistered", "Success", req.Email, ip);
    var (token, expires) = jwt.IssueParentToken(accountId, req.Email);
    return Results.Ok(new { AccountId = accountId, AccessToken = token, ExpiresUtc = expires });
});

app.MapPost("/api/auth/login", async (AuthCredentials req, RelayRepository repo, JwtTokenService jwt, SlidingWindowRateLimiter limiter, HttpContext ctx) =>
{
    string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
    if (!limiter.IsAllowed($"login:{ip}")) return Results.StatusCode(429);

    string? accountId = await repo.AuthenticateParentAsync(req.Email, req.Password);
    if (accountId is null)
    {
        await repo.AddAuditLogAsync(Roles.Parent, req.Email, null, "ParentLogin", "Failed", "Invalid credentials", ip);
        return Results.Unauthorized();
    }

    await repo.AddAuditLogAsync(Roles.Parent, accountId, null, "ParentLogin", "Success", req.Email, ip);
    var (token, expires) = jwt.IssueParentToken(accountId, req.Email);
    return Results.Ok(new { AccountId = accountId, AccessToken = token, ExpiresUtc = expires });
});

app.MapPost("/api/pairing/code", [Authorize(Policy = PolicyNames.ParentOnly)] async (ClaimsPrincipal user, RelayRepository repo, HttpContext ctx) =>
{
    string parentId = user.FindFirstValue("parent_id")!;
    var (code, expires) = await repo.CreatePairingCodeAsync(parentId, pairingTtl);
    await repo.AddAuditLogAsync(Roles.Parent, parentId, null, "PairingCodeGenerated", "Success", $"Expires {expires:O}", ctx.Connection.RemoteIpAddress?.ToString() ?? "");
    return Results.Ok(new { PairingCode = code, ExpiresUtc = expires });
});

app.MapPost("/api/pairing/redeem", async (PairingRequest req, RelayRepository repo, JwtTokenService jwt, SlidingWindowRateLimiter limiter, HttpContext ctx) =>
{
    string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
    if (!limiter.IsAllowed($"redeem:{ip}")) return Results.StatusCode(429);

    var result = await repo.RedeemPairingCodeAsync(req);
    if (result is null)
    {
        await repo.AddAuditLogAsync(Roles.ChildAgent, "unpaired", null, "PairingRedeem", "Failed", "Invalid or expired pairing code", ip);
        return Results.BadRequest(new { Error = "Invalid or expired pairing code." });
    }

    var (deviceId, parentId, refreshToken) = result.Value;
    var (token, expires) = jwt.IssueChildAgentToken(deviceId, parentId);
    await repo.AddAuditLogAsync(Roles.ChildAgent, deviceId, deviceId, "DevicePaired", "Success", $"Paired to {parentId}", ip);
    return Results.Ok(new PairingResponse(deviceId, parentId, token, refreshToken, expires));
});

app.MapGet("/api/devices", [Authorize(Policy = PolicyNames.ParentOnly)] async (ClaimsPrincipal user, RelayRepository repo) =>
{
    string parentId = user.FindFirstValue("parent_id")!;
    return Results.Ok(await repo.GetDevicesForParentAsync(parentId));
});

app.MapDelete("/api/devices/{deviceId}", [Authorize(Policy = PolicyNames.ParentOnly)] async (string deviceId, ClaimsPrincipal user, RelayRepository repo, ConnectionRegistry registry, HttpContext ctx) =>
{
    string parentId = user.FindFirstValue("parent_id")!;
    bool deleted = await repo.DeleteDeviceForParentAsync(parentId, deviceId);
    if (!deleted)
        return Results.NotFound();

    await registry.DisconnectAgentAsync(deviceId);
    await repo.AddAuditLogAsync(Roles.Parent, parentId, deviceId, "DeviceRemoved", "Success", $"Removed device {deviceId}", ctx.Connection.RemoteIpAddress?.ToString() ?? "");
    return Results.NoContent();
});

app.MapGet("/api/audit", [Authorize(Policy = PolicyNames.ParentOnly)] async (ClaimsPrincipal user, RelayRepository repo) =>
{
    string parentId = user.FindFirstValue("parent_id")!;
    return Results.Ok(await repo.GetAuditLogsForParentAsync(parentId));
});

// --- WebSocket Endpoints ---
app.Map("/ws/agent", [Authorize(Policy = PolicyNames.ChildAgentOnly)] async (HttpContext ctx, RelayRouter router, RelayRepository repo) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    string deviceId = ctx.User.FindFirstValue("device_id")!;
    string parentId = ctx.User.FindFirstValue("parent_id")!;
    string? owner = await repo.GetDeviceOwnerAsync(deviceId);
    if (owner != parentId)
    {
        ctx.Response.StatusCode = 401;
        return;
    }
    using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
    await router.HandleAgentConnectionAsync(deviceId, parentId, socket, ctx.Connection.RemoteIpAddress?.ToString() ?? "", ctx.RequestAborted);
});

app.Map("/ws/parent", [Authorize(Policy = PolicyNames.ParentOnly)] async (HttpContext ctx, RelayRouter router) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    string parentId = ctx.User.FindFirstValue("parent_id")!;
    using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
    await router.HandleParentConnectionAsync(parentId, socket, ctx.Connection.RemoteIpAddress?.ToString() ?? "", ctx.RequestAborted);
});

app.Run();

public sealed record AuthCredentials(string Email, string Password);
