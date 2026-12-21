using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Cheriva.Shared.Models;
using Cheriva.Shared.Protocol;

namespace Cheriva.ParentApp.Services;

public sealed class AuthResult
{
    public required string AccountId { get; init; }
    public required string AccessToken { get; init; }
    public DateTimeOffset ExpiresUtc { get; init; }
}

public sealed class PairingCodeResult
{
    public required string PairingCode { get; init; }
    public DateTimeOffset ExpiresUtc { get; init; }
}

/// <summary>
/// Manages REST authentication/pairing and persistent WSS communication with the Secure Relay Server.
/// Includes automatic reconnect and heartbeat keepalive.
/// </summary>
public sealed class ParentRelayClient : IDisposable
{
    private readonly string _wsUrl;
    private readonly string _httpBaseUrl;
    private readonly string _pinnedThumbprint;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private bool _reconnectLoopStarted;
    private bool _disposed;

    public string? AccountId { get; private set; }
    public string? AccessToken { get; private set; }
    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public event Action<string, bool, DeviceSessionState, DateTimeOffset>? PresenceUpdated;
    public event Action<int>? ParentLatencyUpdated;
    public event Action<string, int>? DeviceLatencyUpdated;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<SevenDayReport>? ActivityReportReceived;
    public event Action<string, IReadOnlyList<PowerEventRecord>>? PowerHistoryReceived;
    public event Action<string, byte[]>? ScreenPreviewReceived;
    public event Action<string, ChatMessagePayload>? ChatMessageReceived;
    public event Action<Guid, byte[]>? ScreenFrameReceived;
    public event Action<Guid, byte[]>? AudioFrameReceived;
    public event Action<Guid, byte[]>? ChildMicFrameReceived;
    public event Action<ChildMicConsentPayload>? ChildMicConsentReceived;
    public event Action<Guid>? ChildMicStopped;
    public event Action<Guid, byte[]>? ChildCameraFrameReceived;
    public event Action<ChildCameraConsentPayload>? ChildCameraConsentReceived;
    public event Action<Guid>? ChildCameraStopped;
    public event Action<RemoteSessionConsentResponse>? ConsentReceived;
    public event Action<string, string>? SessionRevokedOnLock;
    public event Action<string>? SessionTerminated;
    public event Action<string>? ErrorReceived;

    public ParentRelayClient(string wsUrl, string httpBaseUrl, string pinnedThumbprint)
    {
        _wsUrl = wsUrl;
        _httpBaseUrl = httpBaseUrl.TrimEnd('/');
        _pinnedThumbprint = pinnedThumbprint;

        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => ValidateServerCert(cert, errors)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<(bool Success, string? Error)> RegisterAsync(string email, string password)
    {
        try
        {
            var resp = await _http.PostAsJsonAsync($"{_httpBaseUrl}/api/auth/register", new { Email = email, Password = password });
            if (resp.StatusCode == HttpStatusCode.Conflict)
                return (false, "An account with this email already exists. Try Sign In.");
            if (resp.StatusCode == HttpStatusCode.BadRequest)
                return (false, "Enter a valid email and a password of at least 8 characters.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"Registration failed (HTTP {(int)resp.StatusCode}).");

            var auth = await resp.Content.ReadFromJsonAsync<AuthResult>(WireEnvelope.JsonOptions);
            if (auth is null) return (false, "Invalid server response.");
            SetAuth(auth);
            await ConnectWebSocketAsync();
            StartReconnectLoopIfNeeded();
            return (true, null);
        }
        catch (HttpRequestException ex)
        {
            return (false, $"Cannot reach Relay Server ({_httpBaseUrl}): {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, $"Registration error: {ex.Message}");
        }
    }

    public async Task<(bool Success, string? Error)> LoginAsync(string email, string password)
    {
        try
        {
            var resp = await _http.PostAsJsonAsync($"{_httpBaseUrl}/api/auth/login", new { Email = email, Password = password });
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "Invalid email or password.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"Sign in failed (HTTP {(int)resp.StatusCode}).");

            var auth = await resp.Content.ReadFromJsonAsync<AuthResult>(WireEnvelope.JsonOptions);
            if (auth is null) return (false, "Invalid server response.");
            SetAuth(auth);
            await ConnectWebSocketAsync();
            StartReconnectLoopIfNeeded();
            return (true, null);
        }
        catch (HttpRequestException ex)
        {
            return (false, $"Cannot reach Relay Server ({_httpBaseUrl}): {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, $"Sign in error: {ex.Message}");
        }
    }

    private void SetAuth(AuthResult auth)
    {
        AccountId = auth.AccountId;
        AccessToken = auth.AccessToken;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
    }

    public async Task<PairingCodeResult?> GeneratePairingCodeAsync()
    {
        var resp = await _http.PostAsync($"{_httpBaseUrl}/api/pairing/code", null);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<PairingCodeResult>(WireEnvelope.JsonOptions);
    }

    public async Task<IReadOnlyList<DeviceStatusDto>> GetDevicesAsync()
    {
        var list = await _http.GetFromJsonAsync<List<DeviceStatusDto>>($"{_httpBaseUrl}/api/devices", WireEnvelope.JsonOptions);
        return list ?? [];
    }

    public async Task<bool> DeleteDeviceAsync(string deviceId)
    {
        try
        {
            var resp = await _http.DeleteAsync($"{_httpBaseUrl}/api/devices/{Uri.EscapeDataString(deviceId)}");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<AuditLogEntry>> GetAuditLogsAsync()
    {
        var list = await _http.GetFromJsonAsync<List<AuditLogEntry>>($"{_httpBaseUrl}/api/audit", WireEnvelope.JsonOptions);
        return list ?? [];
    }

    public async Task ConnectWebSocketAsync()
    {
        if (_disposed || string.IsNullOrEmpty(AccessToken)) return;

        await _connectLock.WaitAsync();
        try
        {
            if (IsConnected || _disposed) return;

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            _ws?.Dispose();

            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidateServerCert(cert, errors);

            await ws.ConnectAsync(new Uri($"{_wsUrl}?access_token={Uri.EscapeDataString(AccessToken)}"), _cts.Token);
            _ws = ws;
            ConnectionStateChanged?.Invoke(true);

            var token = _cts.Token;
            _ = Task.Run(() => ReceiveLoopAsync(ws, token));
            _ = Task.Run(() => HeartbeatLoopAsync(ws, token));
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void StartReconnectLoopIfNeeded()
    {
        if (_reconnectLoopStarted) return;
        _reconnectLoopStarted = true;
        _ = Task.Run(async () =>
        {
            int attempt = 0;
            while (!_disposed)
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                if (_disposed || string.IsNullOrEmpty(AccessToken) || IsConnected)
                {
                    attempt = 0;
                    continue;
                }

                try
                {
                    await ConnectWebSocketAsync();
                    attempt = 0;
                }
                catch
                {
                    attempt = Math.Min(attempt + 1, 4);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                }
            }
        });
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await SendTextAsync(WireEnvelope.Serialize(MessageType.Heartbeat, new { TimestampUtc = DateTimeOffset.UtcNow }));
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch
            {
                break;
            }
        }
    }

    public Task RequestActivitySyncAsync(string deviceId) =>
        SendTextAsync(WireEnvelope.Serialize(MessageType.SyncActivityRequest, new { Days = 7 }, targetDeviceId: deviceId));

    public Task RequestPowerHistorySyncAsync(string deviceId) =>
        SendTextAsync(WireEnvelope.Serialize(MessageType.SyncPowerEventsRequest, new { Limit = 200 }, targetDeviceId: deviceId));

    public Task RequestScreenPreviewAsync(string deviceId) =>
        SendTextAsync(WireEnvelope.Serialize(MessageType.ScreenPreviewRequest, new { RequestedUtc = DateTimeOffset.UtcNow }, targetDeviceId: deviceId));

    public Task SendChatMessageAsync(string deviceId, string senderName, string message) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ChatMessage,
            new ChatMessagePayload(senderName, message, DateTimeOffset.UtcNow),
            targetDeviceId: deviceId));

    public async Task<Guid> StartRemoteSessionAsync(string deviceId, RemoteAssistanceMode mode, Guid? sessionId = null)
    {
        if (!IsConnected)
        {
            try { await ConnectWebSocketAsync(); }
            catch (Exception ex) { ErrorReceived?.Invoke($"Relay WebSocket not connected: {ex.Message}"); }
        }

        var sid = sessionId ?? Guid.NewGuid();
        var req = new RemoteSessionRequest(sid.ToString("D"), deviceId, mode, AccountId ?? "parent", DateTimeOffset.UtcNow);
        await SendTextAsync(WireEnvelope.Serialize(MessageType.RemoteSessionRequest, req, targetDeviceId: deviceId, sessionId: req.SessionId));
        return sid;
    }

    public Task TerminateRemoteSessionAsync(string deviceId, Guid sessionId) =>
        SendTextAsync(WireEnvelope.Serialize(MessageType.RemoteSessionTerminate, new { SessionId = sessionId }, targetDeviceId: deviceId, sessionId: sessionId.ToString("D")));

    public Task SetRemoteAudioAsync(string deviceId, Guid sessionId, bool enabled) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.RemoteAudioToggle,
            new RemoteAudioTogglePayload(sessionId.ToString("D"), enabled),
            targetDeviceId: deviceId,
            sessionId: sessionId.ToString("D")));

    public Task StartParentVoiceAsync(string deviceId, Guid voiceSessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ParentVoiceStart,
            new { SessionId = voiceSessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: voiceSessionId.ToString("D")));

    public Task StartChildCameraAsync(string deviceId, Guid sessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ChildCameraStart,
            new { SessionId = sessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: sessionId.ToString("D")));

    public Task StopChildCameraAsync(string deviceId, Guid sessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ChildCameraStop,
            new { SessionId = sessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: sessionId.ToString("D")));

    public Task StartChildMicAsync(string deviceId, Guid sessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ChildMicStart,
            new { SessionId = sessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: sessionId.ToString("D")));

    public Task StopChildMicAsync(string deviceId, Guid sessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ChildMicStop,
            new { SessionId = sessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: sessionId.ToString("D")));

    public Task StopParentVoiceAsync(string deviceId, Guid voiceSessionId) =>
        SendTextAsync(WireEnvelope.Serialize(
            MessageType.ParentVoiceStop,
            new { SessionId = voiceSessionId.ToString("D") },
            targetDeviceId: deviceId,
            sessionId: voiceSessionId.ToString("D")));

    public async Task SendParentVoiceFrameAsync(Guid voiceSessionId, byte[] pcmBytes, uint seq, CancellationToken ct = default)
    {
        if (!IsConnected || pcmBytes.Length == 0) return;
        byte[] frame = BinaryFrameCodec.Encode(BinaryFrameKind.ParentVoiceFrame, voiceSessionId, seq, pcmBytes);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally { _sendLock.Release(); }
    }

    public async Task SendInputEventAsync(Guid sessionId, RemoteInputEvent evt, CancellationToken ct = default)
    {
        if (!IsConnected) return;
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(evt, WireEnvelope.JsonOptions);
        byte[] frame = BinaryFrameCodec.Encode(BinaryFrameKind.InputEvent, sessionId, 0, jsonBytes);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally { _sendLock.Release(); }
    }

    private async Task SendTextAsync(string json)
    {
        if (!IsConnected)
        {
            try { await ConnectWebSocketAsync(); } catch { return; }
        }
        if (!IsConnected) return;

        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync();
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally { _sendLock.Release(); }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleText(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinary(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorReceived?.Invoke($"Connection interrupted ({ex.Message}). Reconnecting...");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (ReferenceEquals(_ws, ws))
            {
                _ws = null;
                ConnectionStateChanged?.Invoke(false);
            }
        }
    }

    private void HandleBinary(ReadOnlySpan<byte> frame)
    {
        if (!BinaryFrameCodec.TryDecode(frame, out var kind, out var sid, out _, out var payload))
            return;

        if (kind == BinaryFrameKind.ScreenFrame)
            ScreenFrameReceived?.Invoke(sid, payload.ToArray());
        else if (kind == BinaryFrameKind.AudioFrame)
            AudioFrameReceived?.Invoke(sid, payload.ToArray());
        else if (kind == BinaryFrameKind.ChildMicFrame)
            ChildMicFrameReceived?.Invoke(sid, payload.ToArray());
        else if (kind == BinaryFrameKind.ChildCameraFrame)
            ChildCameraFrameReceived?.Invoke(sid, payload.ToArray());
    }

    private void HandleText(string json)
    {
        var env = WireEnvelope.Deserialize(json);
        if (env is null) return;

        switch (env.Type)
        {
            case MessageType.HeartbeatAck:
                var ack = env.DeserializePayload<HeartbeatAckPayload>();
                if (ack is not null)
                {
                    int rtt = (int)Math.Clamp((DateTimeOffset.UtcNow - ack.TimestampUtc).TotalMilliseconds, 1, 9999);
                    ParentLatencyUpdated?.Invoke(rtt);
                }
                break;

            case MessageType.DeviceConnectionQuality:
                var q = env.DeserializePayload<ConnectionQualityPayload>();
                if (q is not null && !string.IsNullOrWhiteSpace(q.DeviceId))
                    DeviceLatencyUpdated?.Invoke(q.DeviceId, Math.Max(1, q.LatencyMs));
                break;

            case MessageType.DevicePresenceUpdate:
                var p = env.DeserializePayload<PresencePayload>();
                if (p is not null)
                    PresenceUpdated?.Invoke(p.DeviceId, p.IsOnline, p.SessionState, p.TimestampUtc);
                break;

            case MessageType.SyncActivityResponse:
                var report = env.DeserializePayload<SevenDayReport>();
                if (report is not null)
                    ActivityReportReceived?.Invoke(report);
                break;

            case MessageType.SyncPowerEventsResponse:
                var events = env.DeserializePayload<List<PowerEventRecord>>();
                if (events is not null)
                    PowerHistoryReceived?.Invoke(env.TargetDeviceId ?? string.Empty, events);
                break;

            case MessageType.ScreenPreviewResponse:
                var preview = env.DeserializePayload<ScreenPreviewPayload>();
                if (preview is not null && !string.IsNullOrEmpty(preview.ImageBase64))
                {
                    try
                    {
                        ScreenPreviewReceived?.Invoke(preview.DeviceId, Convert.FromBase64String(preview.ImageBase64));
                    }
                    catch { }
                }
                break;

            case MessageType.ChatMessage:
                var chat = env.DeserializePayload<ChatMessagePayload>();
                if (chat is not null)
                    ChatMessageReceived?.Invoke(env.TargetDeviceId ?? string.Empty, chat);
                break;

            case MessageType.ChildCameraConsent:
                var camConsent = env.DeserializePayload<ChildCameraConsentPayload>();
                if (camConsent is not null)
                    ChildCameraConsentReceived?.Invoke(camConsent);
                break;

            case MessageType.ChildCameraStop:
                if (Guid.TryParse(env.SessionId, out var camStopSid))
                    ChildCameraStopped?.Invoke(camStopSid);
                break;

            case MessageType.ChildMicConsent:
                var micConsent = env.DeserializePayload<ChildMicConsentPayload>();
                if (micConsent is not null)
                    ChildMicConsentReceived?.Invoke(micConsent);
                break;

            case MessageType.ChildMicStop:
                if (Guid.TryParse(env.SessionId, out var micStopSid))
                    ChildMicStopped?.Invoke(micStopSid);
                break;

            case MessageType.RemoteSessionConsent:
                var consent = env.DeserializePayload<RemoteSessionConsentResponse>();
                if (consent is not null)
                    ConsentReceived?.Invoke(consent);
                break;

            case MessageType.RemoteSessionRevokedOnLock:
                SessionRevokedOnLock?.Invoke(env.SessionId ?? "", "Child Windows session locked. Interactive control revoked.");
                break;

            case MessageType.RemoteSessionTerminate:
                SessionTerminated?.Invoke(env.SessionId ?? "");
                break;

            case MessageType.Error:
                var err = env.DeserializePayload<ErrorPayload>();
                if (err is not null) ErrorReceived?.Invoke(err.Message);
                break;
        }
    }

    private bool ValidateServerCert(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (cert is null) return false;
        if (!string.IsNullOrWhiteSpace(_pinnedThumbprint))
        {
            var cert2 = cert as X509Certificate2 ?? new X509Certificate2(cert);
            string actual = cert2.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
            return string.Equals(actual, _pinnedThumbprint.Replace(":", ""), StringComparison.OrdinalIgnoreCase);
        }
        return IsLocalOrPrivateRelayHost(_httpBaseUrl);
    }

    private static bool IsLocalOrPrivateRelayHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.IsLoopback) return true;
        string host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            byte[] b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        _cts?.Cancel();
        _ws?.Dispose();
        _http.Dispose();
    }

    private sealed record PresencePayload(string DeviceId, bool IsOnline, DeviceSessionState SessionState, DateTimeOffset TimestampUtc);
    private sealed record HeartbeatAckPayload(DateTimeOffset TimestampUtc);
    private sealed record ConnectionQualityPayload(string DeviceId, int LatencyMs);
    private sealed record ErrorPayload(string Message);
}
