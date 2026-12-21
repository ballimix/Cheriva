using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Cheriva.RelayServer.Data;
using Cheriva.Shared.Models;
using Cheriva.Shared.Protocol;
using Cheriva.Shared.Security;

namespace Cheriva.RelayServer.Services;

/// <summary>
/// Routes authenticated WebSocket control and binary frames between Parent and Child clients
/// while enforcing RBAC ownership and Windows lock-state security policies.
/// </summary>
public sealed class RelayRouter
{
    private readonly ConnectionRegistry _registry;
    private readonly RelayRepository _repo;
    private readonly ILogger<RelayRouter> _logger;

    private sealed record HeartbeatPayload(DateTimeOffset TimestampUtc, int? LatencyMs = null);

    public RelayRouter(ConnectionRegistry registry, RelayRepository repo, ILogger<RelayRouter> logger)
    {
        _registry = registry;
        _repo = repo;
        _logger = logger;
    }

    public async Task HandleAgentConnectionAsync(string deviceId, string parentAccountId, WebSocket socket, string remoteIp, CancellationToken ct)
    {
        _registry.RegisterAgent(deviceId, socket);
        await _repo.UpdateDevicePresenceAsync(deviceId, isOnline: true);
        await NotifyParentsPresenceAsync(parentAccountId, deviceId, isOnline: true, _registry.GetDeviceLockState(deviceId), ct);
        await _repo.AddAuditLogAsync(Roles.ChildAgent, deviceId, deviceId, "AgentConnected", "Success", "WebSocket established", remoteIp);

        try
        {
            await ReceiveLoopAsync(socket,
                onText: json => HandleAgentTextAsync(deviceId, parentAccountId, json, remoteIp, ct),
                onBinary: bytes => HandleAgentBinaryAsync(deviceId, parentAccountId, bytes, ct),
                ct);
        }
        finally
        {
            _registry.UnregisterAgent(deviceId);
            await _repo.UpdateDevicePresenceAsync(deviceId, isOnline: false, DeviceSessionState.Unknown);
            await NotifyParentsPresenceAsync(parentAccountId, deviceId, isOnline: false, DeviceSessionState.Unknown, CancellationToken.None);
            await _repo.AddAuditLogAsync(Roles.ChildAgent, deviceId, deviceId, "AgentDisconnected", "Info", "WebSocket closed", remoteIp);
        }
    }

    public async Task HandleParentConnectionAsync(string parentAccountId, WebSocket socket, string remoteIp, CancellationToken ct)
    {
        var (connId, parentClient) = _registry.RegisterParent(parentAccountId, socket);
        await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, null, "ParentConnected", "Success", "Parent WebSocket established", remoteIp);

        // Push any cached connection quality readings for currently online devices
        try
        {
            var devices = await _repo.GetDevicesForParentAsync(parentAccountId);
            foreach (var d in devices)
            {
                if (d.IsOnline && _registry.TryGetDeviceLatency(d.DeviceId, out int latencyMs))
                {
                    string qMsg = WireEnvelope.Serialize(
                        MessageType.DeviceConnectionQuality,
                        new { DeviceId = d.DeviceId, LatencyMs = latencyMs },
                        targetDeviceId: d.DeviceId);
                    await parentClient.SendTextAsync(qMsg, ct);
                }
            }
        }
        catch { }

        try
        {
            await ReceiveLoopAsync(socket,
                onText: json => HandleParentTextAsync(parentAccountId, parentClient, json, remoteIp, ct),
                onBinary: bytes => HandleParentBinaryAsync(parentAccountId, bytes, ct),
                ct);
        }
        finally
        {
            _registry.UnregisterParent(parentAccountId, connId);
            await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, null, "ParentDisconnected", "Info", "Parent WebSocket closed", remoteIp);
        }
    }

    private async Task HandleAgentTextAsync(string deviceId, string parentAccountId, string json, string remoteIp, CancellationToken ct)
    {
        var envelope = WireEnvelope.Deserialize(json);
        if (envelope is null) return;

        switch (envelope.Type)
        {
            case MessageType.ChatMessage:
                var chat = envelope.DeserializePayload<ChatMessagePayload>();
                if (chat is not null)
                {
                    string forwarded = WireEnvelope.Serialize(MessageType.ChatMessage, chat, targetDeviceId: deviceId);
                    await BroadcastToParentAsync(parentAccountId, forwarded, ct);
                }
                break;

            case MessageType.Heartbeat:
                await _repo.UpdateDevicePresenceAsync(deviceId, isOnline: true);
                var hb = envelope.DeserializePayload<HeartbeatPayload>();
                if (hb is not null)
                {
                    var agentSock = _registry.GetAgent(deviceId);
                    if (agentSock is not null)
                    {
                        string ack = WireEnvelope.Serialize(MessageType.HeartbeatAck, new { hb.TimestampUtc });
                        await agentSock.SendTextAsync(ack, ct);
                    }
                    if (hb.LatencyMs.HasValue)
                    {
                        int ms = Math.Max(1, hb.LatencyMs.Value);
                        _registry.SetDeviceLatency(deviceId, ms);
                        string qualityMsg = WireEnvelope.Serialize(
                            MessageType.DeviceConnectionQuality,
                            new { DeviceId = deviceId, LatencyMs = ms },
                            targetDeviceId: deviceId);
                        await BroadcastToParentAsync(parentAccountId, qualityMsg, ct);
                    }
                }
                break;

            case MessageType.SessionLockStateChanged:
                var lockState = envelope.DeserializePayload<DeviceSessionState>();
                _registry.SetDeviceLockState(deviceId, lockState);
                await _repo.UpdateDevicePresenceAsync(deviceId, isOnline: true, lockState);
                await NotifyParentsPresenceAsync(parentAccountId, deviceId, true, lockState, ct);

                if (lockState == DeviceSessionState.Locked)
                {
                    foreach (var session in _registry.GetActiveInteractiveSessionsForDevice(deviceId).ToList())
                    {
                        session.Status = RemoteSessionStatus.RevokedOnLock;
                        await _repo.UpdateRemoteSessionStatusAsync(session.SessionId, RemoteSessionStatus.RevokedOnLock);
                        await _repo.AddAuditLogAsync(Roles.ChildAgent, deviceId, deviceId, "InteractiveControlRevoked", "RevokedOnLock", $"Session {session.SessionId} revoked on Windows lock", remoteIp);

                        string revokeMsg = WireEnvelope.Serialize(
                            MessageType.RemoteSessionRevokedOnLock,
                            new { session.SessionId, DeviceId = deviceId, Reason = "Windows session locked" },
                            targetDeviceId: deviceId,
                            sessionId: session.SessionId);
                        await BroadcastToParentAsync(parentAccountId, revokeMsg, ct);
                    }
                }
                break;

            case MessageType.RemoteSessionConsent:
                var consent = envelope.DeserializePayload<RemoteSessionConsentResponse>();
                if (consent is not null && Guid.TryParse(consent.SessionId, out var sid))
                {
                    var session = _registry.GetSession(sid);
                    if (session is not null && session.DeviceId == deviceId)
                    {
                        var newStatus = consent.Approved ? RemoteSessionStatus.Active : RemoteSessionStatus.Denied;
                        session.Status = newStatus;
                        await _repo.UpdateRemoteSessionStatusAsync(consent.SessionId, newStatus);
                        await _repo.AddAuditLogAsync(Roles.ChildAgent, deviceId, deviceId, "InteractiveConsent", consent.Approved ? "Approved" : "Denied", consent.Reason, remoteIp);
                        await BroadcastToParentAsync(parentAccountId, json, ct);
                    }
                }
                break;

            case MessageType.SyncActivityResponse:
            case MessageType.SyncPowerEventsResponse:
            case MessageType.ScreenPreviewResponse:
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;

            case MessageType.ChildCameraConsent:
                var camConsent = envelope.DeserializePayload<ChildCameraConsentPayload>();
                if (camConsent is not null && !camConsent.Approved && Guid.TryParse(camConsent.SessionId, out var deniedCamSid))
                    _registry.UnregisterChildCameraSession(deniedCamSid);
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;

            case MessageType.ChildCameraStop:
                if (Guid.TryParse(envelope.SessionId, out var stoppedCamSid))
                    _registry.UnregisterChildCameraSession(stoppedCamSid);
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;

            case MessageType.ChildMicConsent:
                var micConsent = envelope.DeserializePayload<ChildMicConsentPayload>();
                if (micConsent is not null && !micConsent.Approved && Guid.TryParse(micConsent.SessionId, out var deniedMicSid))
                    _registry.UnregisterChildMicSession(deniedMicSid);
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;

            case MessageType.ChildMicStop:
                if (Guid.TryParse(envelope.SessionId, out var stoppedMicSid))
                    _registry.UnregisterChildMicSession(stoppedMicSid);
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;

            case MessageType.RemoteSessionTerminate:
                if (envelope.Type == MessageType.RemoteSessionTerminate && Guid.TryParse(envelope.SessionId, out var termGuid))
                {
                    await _repo.UpdateRemoteSessionStatusAsync(termGuid.ToString("D"), RemoteSessionStatus.Ended);
                    _registry.RemoveSession(termGuid);
                }
                await BroadcastToParentAsync(parentAccountId, json, ct);
                break;
        }
    }

    private async Task HandleParentTextAsync(string parentAccountId, ClientSocket parentClient, string json, string remoteIp, CancellationToken ct)
    {
        var envelope = WireEnvelope.Deserialize(json);
        if (envelope is null)
            return;

        if (envelope.Type == MessageType.Heartbeat)
        {
            var hb = envelope.DeserializePayload<HeartbeatPayload>();
            if (hb is not null)
            {
                string ack = WireEnvelope.Serialize(MessageType.HeartbeatAck, new { hb.TimestampUtc });
                await parentClient.SendTextAsync(ack, ct);
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
            return;

        string targetDeviceId = envelope.TargetDeviceId;
        string? owner = await _repo.GetDeviceOwnerAsync(targetDeviceId);
        if (owner != parentAccountId)
        {
            _logger.LogWarning("RBAC violation: Parent {ParentId} attempted access to device {DeviceId}", parentAccountId, targetDeviceId);
            await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, targetDeviceId, "UnauthorizedDeviceAccess", "Denied", "Parent does not own target device", remoteIp);
            return;
        }

        var agentSocket = _registry.GetAgent(targetDeviceId);
        if (agentSocket is null)
        {
            string offlineErr = WireEnvelope.Serialize(MessageType.Error, new { Message = "Target device is currently offline." }, targetDeviceId, envelope.SessionId, envelope.CorrelationId);
            await parentClient.SendTextAsync(offlineErr, ct);
            return;
        }

        if (envelope.Type == MessageType.RemoteSessionRequest)
        {
            var req = envelope.DeserializePayload<RemoteSessionRequest>();
            if (req is null) return;

            var lockState = _registry.GetDeviceLockState(targetDeviceId);
            if (req.Mode == RemoteAssistanceMode.Interactive && lockState == DeviceSessionState.Locked)
            {
                await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, targetDeviceId, "InteractiveControlRequest", "BlockedOnLock", "Device Windows session is locked", remoteIp);
                string denied = WireEnvelope.Serialize(MessageType.Error, new { Message = "Interactive remote assistance is disabled while the Windows session is locked." }, targetDeviceId, req.SessionId, envelope.CorrelationId);
                await parentClient.SendTextAsync(denied, ct);
                return;
            }

            if (Guid.TryParse(req.SessionId, out var sessionGuid))
            {
                _registry.UpsertSession(sessionGuid, new ActiveSessionState
                {
                    SessionId = req.SessionId,
                    DeviceId = targetDeviceId,
                    ParentAccountId = parentAccountId,
                    Mode = req.Mode,
                    Status = RemoteSessionStatus.Active
                });
                await _repo.CreateRemoteSessionAsync(req.SessionId, targetDeviceId, parentAccountId, req.Mode);
                await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, targetDeviceId, $"RemoteSession_{req.Mode}", "Requested", $"Session {req.SessionId}", remoteIp);
            }
        }
        else if (envelope.Type == MessageType.RemoteSessionTerminate && Guid.TryParse(envelope.SessionId, out var termGuid))
        {
            await _repo.UpdateRemoteSessionStatusAsync(termGuid.ToString("D"), RemoteSessionStatus.Ended);
            _registry.RemoveSession(termGuid);
            await _repo.AddAuditLogAsync(Roles.Parent, parentAccountId, targetDeviceId, "RemoteSessionTerminated", "Ended", $"Session {envelope.SessionId}", remoteIp);
        }
        else if (envelope.Type == MessageType.ParentVoiceStart && Guid.TryParse(envelope.SessionId, out var voiceStartGuid))
        {
            _registry.UpsertVoiceSession(voiceStartGuid, targetDeviceId, parentAccountId);
        }
        else if (envelope.Type == MessageType.ChildCameraStart && Guid.TryParse(envelope.SessionId, out var camStartGuid))
        {
            _registry.RegisterChildCameraSession(camStartGuid, targetDeviceId, parentAccountId);
        }
        else if (envelope.Type == MessageType.ChildCameraStop && Guid.TryParse(envelope.SessionId, out var camStopGuid))
        {
            _registry.UnregisterChildCameraSession(camStopGuid);
        }
        else if (envelope.Type == MessageType.ChildMicStart && Guid.TryParse(envelope.SessionId, out var micStartGuid))
        {
            _registry.RegisterChildMicSession(micStartGuid, targetDeviceId, parentAccountId);
        }
        else if (envelope.Type == MessageType.ChildMicStop && Guid.TryParse(envelope.SessionId, out var micStopGuid))
        {
            _registry.UnregisterChildMicSession(micStopGuid);
        }
        else if (envelope.Type == MessageType.ParentVoiceStop && Guid.TryParse(envelope.SessionId, out var voiceStopGuid))
        {
            _registry.RemoveVoiceSession(voiceStopGuid);
        }

        await agentSocket.SendTextAsync(json, ct);
    }

    private Task HandleAgentBinaryAsync(string deviceId, string parentAccountId, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (!BinaryFrameCodec.TryDecode(frame.Span, out var kind, out var sessionId, out _, out _))
            return Task.CompletedTask;

        if (kind == BinaryFrameKind.ChildCameraFrame)
        {
            if (!_registry.TryGetChildCameraSession(sessionId, out var camDeviceId, out var camParentId) ||
                camDeviceId != deviceId || camParentId != parentAccountId)
            {
                return Task.CompletedTask;
            }

            foreach (var parentSocket in _registry.GetParentSockets(parentAccountId))
                parentSocket.EnqueueCameraFrame(frame);

            return Task.CompletedTask;
        }

        if (kind == BinaryFrameKind.ChildMicFrame)
        {
            if (!_registry.TryGetChildMicSession(sessionId, out var micDeviceId, out var micParentId) ||
                micDeviceId != deviceId || micParentId != parentAccountId)
            {
                return Task.CompletedTask;
            }

            foreach (var parentSocket in _registry.GetParentSockets(parentAccountId))
                parentSocket.EnqueueAudioFrame(frame);

            return Task.CompletedTask;
        }

        if (kind != BinaryFrameKind.ScreenFrame && kind != BinaryFrameKind.AudioFrame)
            return Task.CompletedTask;

        var session = _registry.GetSession(sessionId);
        if (session is null || session.DeviceId != deviceId || session.Status != RemoteSessionStatus.Active)
            return Task.CompletedTask;

        // Non-blocking bounded fan-out prevents slow parent tunnels from stalling the child agent.
        foreach (var parentSocket in _registry.GetParentSockets(parentAccountId))
        {
            if (kind == BinaryFrameKind.ScreenFrame)
                parentSocket.EnqueueScreenFrame(frame);
            else
                parentSocket.EnqueueAudioFrame(frame);
        }

        return Task.CompletedTask;
    }

    private async Task HandleParentBinaryAsync(string parentAccountId, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (!BinaryFrameCodec.TryDecode(frame.Span, out var kind, out var sessionId, out _, out _))
            return;

        if (kind == BinaryFrameKind.ParentVoiceFrame)
        {
            var voice = _registry.GetVoiceSession(sessionId);
            if (voice is null || voice.Value.ParentAccountId != parentAccountId)
                return;

            var voiceAgent = _registry.GetAgent(voice.Value.DeviceId);
            voiceAgent?.EnqueueAudioFrame(frame);
            return;
        }

        if (kind != BinaryFrameKind.InputEvent)
            return;

        var session = _registry.GetSession(sessionId);
        if (session is null ||
            session.ParentAccountId != parentAccountId ||
            session.Mode != RemoteAssistanceMode.Interactive ||
            session.Status != RemoteSessionStatus.Active)
        {
            return;
        }

        if (_registry.GetDeviceLockState(session.DeviceId) == DeviceSessionState.Locked)
            return;

        var agent = _registry.GetAgent(session.DeviceId);
        if (agent is not null)
            await agent.SendBinaryAsync(frame, ct);
    }

    private async Task NotifyParentsPresenceAsync(string parentAccountId, string deviceId, bool isOnline, DeviceSessionState lockState, CancellationToken ct)
    {
        string msg = WireEnvelope.Serialize(
            MessageType.DevicePresenceUpdate,
            new { DeviceId = deviceId, IsOnline = isOnline, SessionState = lockState, TimestampUtc = DateTimeOffset.UtcNow },
            targetDeviceId: deviceId);

        await BroadcastToParentAsync(parentAccountId, msg, ct);
    }

    private async Task BroadcastToParentAsync(string parentAccountId, string json, CancellationToken ct)
    {
        foreach (var parent in _registry.GetParentSockets(parentAccountId))
        {
            await parent.SendTextAsync(json, ct);
        }
    }

    private static async Task ReceiveLoopAsync(
        WebSocket socket,
        Func<string, Task> onText,
        Func<ReadOnlyMemory<byte>, Task> onBinary,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var ms = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > BinaryFrameCodec.MaxPayloadBytes + BinaryFrameCodec.HeaderSize)
                        return;
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    await onText(json);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    byte[] copy = ms.ToArray();
                    await onBinary(copy);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
