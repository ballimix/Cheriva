using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Cheriva.Shared.Models;

namespace Cheriva.RelayServer.Services;

public sealed class ActiveSessionState
{
    public required string SessionId { get; init; }
    public required string DeviceId { get; init; }
    public required string ParentAccountId { get; init; }
    public RemoteAssistanceMode Mode { get; set; }
    public RemoteSessionStatus Status { get; set; }
}

public sealed class ClientSocket
{
    public required WebSocket Socket { get; init; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);

    private readonly Channel<ReadOnlyMemory<byte>> _screenFrameQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Channel<ReadOnlyMemory<byte>> _cameraFrameQueue =
        Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Channel<ReadOnlyMemory<byte>> _audioFrameQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(6)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private int _pumpStarted;

    public void StartScreenPump()
    {
        if (Interlocked.Exchange(ref _pumpStarted, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (ReadOnlyMemory<byte> frame in _screenFrameQueue.Reader.ReadAllAsync())
                {
                    if (Socket.State != WebSocketState.Open)
                        break;

                    await SendBinaryAsync(frame);
                }
            }
            catch { }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (ReadOnlyMemory<byte> cam in _cameraFrameQueue.Reader.ReadAllAsync())
                {
                    if (Socket.State != WebSocketState.Open) break;
                    await SendBinaryAsync(cam);
                }
            }
            catch { }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (ReadOnlyMemory<byte> audio in _audioFrameQueue.Reader.ReadAllAsync())
                {
                    if (Socket.State != WebSocketState.Open)
                        break;

                    await SendBinaryAsync(audio);
                }
            }
            catch { }
        });
    }

    public void StopScreenPump()
    {
        _screenFrameQueue.Writer.TryComplete();
        _audioFrameQueue.Writer.TryComplete();
        _cameraFrameQueue.Writer.TryComplete();
    }

    /// <summary>
    /// Enqueues a video frame in latest-frame-wins mode so slow parent connections
    /// never block the child agent's receive loop or build up multi-second lag.
    /// </summary>
    public void EnqueueScreenFrame(ReadOnlyMemory<byte> frame)
    {
        if (Socket.State == WebSocketState.Open)
        {
            _screenFrameQueue.Writer.TryWrite(frame);
        }
    }

    /// <summary>
    /// Enqueues a system audio chunk in a separate bounded queue so audio and video do not overwrite each other.
    /// </summary>
    public void EnqueueCameraFrame(ReadOnlyMemory<byte> frame)
    {
        if (Socket.State == WebSocketState.Open)
            _cameraFrameQueue.Writer.TryWrite(frame);
    }

    public void EnqueueAudioFrame(ReadOnlyMemory<byte> frame)
    {
        if (Socket.State == WebSocketState.Open)
        {
            _audioFrameQueue.Writer.TryWrite(frame);
        }
    }

    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        if (Socket.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await SendLock.WaitAsync(ct);
        try
        {
            if (Socket.State == WebSocketState.Open)
                await Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            SendLock.Release();
        }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (Socket.State != WebSocketState.Open) return;
        await SendLock.WaitAsync(ct);
        try
        {
            if (Socket.State == WebSocketState.Open)
                await Socket.SendAsync(data, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        finally
        {
            SendLock.Release();
        }
    }
}

/// <summary>
/// Thread-safe registry of connected Child Agents, Parent Desktop clients, lock states, latencies, and active assistance sessions.
/// </summary>
public sealed class ConnectionRegistry
{
    private readonly ConcurrentDictionary<string, ClientSocket> _agents = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ClientSocket>> _parents = new();
    private readonly ConcurrentDictionary<string, DeviceSessionState> _deviceLockStates = new();
    private readonly ConcurrentDictionary<string, int> _deviceLatencies = new();
    private readonly ConcurrentDictionary<Guid, ActiveSessionState> _sessions = new();
    private readonly ConcurrentDictionary<Guid, (string DeviceId, string ParentAccountId)> _voiceSessions = new();
    private readonly ConcurrentDictionary<Guid, (string DeviceId, string ParentAccountId)> _childMicSessions = new();
    private readonly ConcurrentDictionary<Guid, (string DeviceId, string ParentAccountId)> _childCameraSessions = new();

    public void RegisterAgent(string deviceId, WebSocket socket)
    {
        var client = new ClientSocket { Socket = socket };
        client.StartScreenPump();
        _agents[deviceId] = client;
    }

    public void UnregisterAgent(string deviceId)
    {
        if (_agents.TryRemove(deviceId, out var client))
        {
            client.StopScreenPump();
        }
        _deviceLockStates[deviceId] = DeviceSessionState.Unknown;
        _deviceLatencies.TryRemove(deviceId, out _);
    }

    public async Task DisconnectAgentAsync(string deviceId)
    {
        if (_agents.TryRemove(deviceId, out var client))
        {
            client.StopScreenPump();
            try
            {
                if (client.Socket.State == WebSocketState.Open)
                    await client.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Device removed", CancellationToken.None);
            }
            catch { }
        }
        _deviceLockStates.TryRemove(deviceId, out _);
        _deviceLatencies.TryRemove(deviceId, out _);
    }

    public (string ConnId, ClientSocket Client) RegisterParent(string parentAccountId, WebSocket socket)
    {
        string connId = Guid.NewGuid().ToString("N");
        var client = new ClientSocket { Socket = socket };
        client.StartScreenPump();
        var map = _parents.GetOrAdd(parentAccountId, _ => new ConcurrentDictionary<string, ClientSocket>());
        map[connId] = client;
        return (connId, client);
    }

    public void UnregisterParent(string parentAccountId, string connId)
    {
        if (_parents.TryGetValue(parentAccountId, out var map) && map.TryRemove(connId, out var client))
        {
            client.StopScreenPump();
        }
    }

    public ClientSocket? GetAgent(string deviceId) =>
        _agents.TryGetValue(deviceId, out var client) ? client : null;

    public IEnumerable<ClientSocket> GetParentSockets(string parentAccountId) =>
        _parents.TryGetValue(parentAccountId, out var map) ? map.Values : [];

    public void SetDeviceLockState(string deviceId, DeviceSessionState state) =>
        _deviceLockStates[deviceId] = state;

    public DeviceSessionState GetDeviceLockState(string deviceId) =>
        _deviceLockStates.TryGetValue(deviceId, out var state) ? state : DeviceSessionState.Unknown;

    public void SetDeviceLatency(string deviceId, int latencyMs) =>
        _deviceLatencies[deviceId] = Math.Max(1, latencyMs);

    public bool TryGetDeviceLatency(string deviceId, out int latencyMs) =>
        _deviceLatencies.TryGetValue(deviceId, out latencyMs);

    public void UpsertSession(Guid sessionGuid, ActiveSessionState state) =>
        _sessions[sessionGuid] = state;

    public ActiveSessionState? GetSession(Guid sessionGuid) =>
        _sessions.TryGetValue(sessionGuid, out var s) ? s : null;

    public IEnumerable<ActiveSessionState> GetActiveInteractiveSessionsForDevice(string deviceId) =>
        _sessions.Values.Where(s =>
            s.DeviceId == deviceId &&
            s.Mode == RemoteAssistanceMode.Interactive &&
            s.Status == RemoteSessionStatus.Active);

    public void RemoveSession(Guid sessionGuid) =>
        _sessions.TryRemove(sessionGuid, out _);

    public void UpsertVoiceSession(Guid sessionGuid, string deviceId, string parentAccountId) =>
        _voiceSessions[sessionGuid] = (deviceId, parentAccountId);

    public (string DeviceId, string ParentAccountId)? GetVoiceSession(Guid sessionGuid) =>
        _voiceSessions.TryGetValue(sessionGuid, out var v) ? v : null;

    public void RemoveVoiceSession(Guid sessionGuid) =>
        _voiceSessions.TryRemove(sessionGuid, out _);

    public void RegisterChildMicSession(Guid sessionGuid, string deviceId, string parentAccountId) =>
        _childMicSessions[sessionGuid] = (deviceId, parentAccountId);

    public void UnregisterChildMicSession(Guid sessionGuid) =>
        _childMicSessions.TryRemove(sessionGuid, out _);

    public void RegisterChildCameraSession(Guid sessionGuid, string deviceId, string parentAccountId) =>
        _childCameraSessions[sessionGuid] = (deviceId, parentAccountId);

    public void UnregisterChildCameraSession(Guid sessionGuid) =>
        _childCameraSessions.TryRemove(sessionGuid, out _);

    public bool TryGetChildCameraSession(Guid sessionGuid, out string deviceId, out string parentAccountId)
    {
        if (_childCameraSessions.TryGetValue(sessionGuid, out var entry))
        {
            deviceId = entry.DeviceId;
            parentAccountId = entry.ParentAccountId;
            return true;
        }
        deviceId = string.Empty;
        parentAccountId = string.Empty;
        return false;
    }

    public bool TryGetChildMicSession(Guid sessionGuid, out string deviceId, out string parentAccountId)
    {
        if (_childMicSessions.TryGetValue(sessionGuid, out var entry))
        {
            deviceId = entry.DeviceId;
            parentAccountId = entry.ParentAccountId;
            return true;
        }
        deviceId = string.Empty;
        parentAccountId = string.Empty;
        return false;
    }
}
