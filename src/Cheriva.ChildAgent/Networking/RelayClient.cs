using System.Net;
using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Cheriva.ChildAgent.Data;
using Cheriva.ChildAgent.RemoteAssistance;
using Cheriva.Shared.Models;
using Cheriva.Shared.Protocol;
using Cheriva.Shared.Security;

namespace Cheriva.ChildAgent.Networking;

/// <summary>
/// Outbound WSS client with TLS validation, exponential-backoff auto-reconnect,
/// 7-day report syncing, 10s preview snapshots, parent messages, and low-latency
/// adaptive screen/input streaming with latest-frame-wins flow control.
/// </summary>
public sealed class RelayClient : IDisposable
{
    private string _wsUrl;
    private string _httpBaseUrl;
    private readonly string _pinnedThumbprint;
    private readonly int _maxFps;
    private readonly ChildDatabase _db;
    private readonly DpapiSecretStore _secretStore;
    private readonly AssistanceCoordinator _coordinator;
    private readonly ScreenCaptureService _screenCapture;
    private readonly InputInjector _inputInjector;
    private readonly SystemAudioCaptureService _audioCapture = new();
    private readonly ParentVoicePlayer _parentVoicePlayer = new();
    private readonly ChildMicCaptureService _childMicCapture = new();
    private CancellationTokenSource? _childMicCts;
    private Guid? _activeChildMicSessionId;
    private Channel<byte[]>? _childMicChannel;
    private uint _childMicSeq;
    public Func<Task<bool>>? ChildMicConsentRequested;
    private readonly ChildCameraCaptureService _childCameraCapture = new();
    private CancellationTokenSource? _childCameraCts;
    private Guid? _activeChildCameraSessionId;
    private Channel<byte[]>? _childCameraChannel;
    private uint _childCameraSeq;
    public Func<Task<bool>>? ChildCameraConsentRequested;
    private Guid? _activeVoiceSessionId;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _streamCts;
    private CancellationTokenSource? _audioCts;
    private StoredDeviceCredentials? _credentials;

    private byte[]? _lastStreamedJpeg;
    private long _lastStreamedTicks;
    private int? _lastLatencyMs;

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public bool IsPaired => _credentials is not null;
    public string CurrentHttpBaseUrl => _httpBaseUrl;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<ChatMessagePayload>? ChatMessageReceived;
    public event Action? CredentialsInvalidated;

    public RelayClient(
        string wsUrl,
        string httpBaseUrl,
        string pinnedThumbprint,
        int maxFps,
        ChildDatabase db,
        DpapiSecretStore secretStore,
        AssistanceCoordinator coordinator,
        ScreenCaptureService screenCapture,
        InputInjector inputInjector)
    {
        _wsUrl = wsUrl;
        _httpBaseUrl = httpBaseUrl.TrimEnd('/');
        _pinnedThumbprint = pinnedThumbprint;
        _maxFps = Math.Clamp(maxFps, 1, 30);
        _db = db;
        _secretStore = secretStore;
        _coordinator = coordinator;
        _screenCapture = screenCapture;
        _inputInjector = inputInjector;

        _childMicCapture.AudioCaptured += OnChildMicCaptured;
        _childCameraCapture.FrameCaptured += OnChildCameraCaptured;
        _credentials = _secretStore.Load();
        if (!string.IsNullOrWhiteSpace(_credentials?.RelayHttpBaseUrl))
        {
            ApplyServerUrl(_credentials.RelayHttpBaseUrl);
        }
        NetworkChange.NetworkAvailabilityChanged += (_, args) =>
        {
            if (args.IsAvailable && !IsConnected)
                _ = Task.Run(() => ConnectOnceOrWaitAsync());
        };
    }

    private void ApplyServerUrl(string httpBaseUrl)
    {
        _httpBaseUrl = httpBaseUrl.Trim().TrimEnd('/');
        if (_httpBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            _wsUrl = "wss://" + _httpBaseUrl[8..] + "/ws/agent";
        else if (_httpBaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            _wsUrl = "ws://" + _httpBaseUrl[7..] + "/ws/agent";
    }

    public async Task<bool> PairWithCodeAsync(string pairingCode, string? relayHttpBaseUrlOverride = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(relayHttpBaseUrlOverride))
                ApplyServerUrl(relayHttpBaseUrlOverride);
            var (pubPem, privPem) = CryptoHelpers.GenerateDeviceKeyPair();
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, errors) => ValidateServerCert(cert, errors)
            };
            using var http = new HttpClient(handler);
            var req = new PairingRequest(pairingCode, Environment.MachineName, Environment.OSVersion.VersionString, pubPem);
            var resp = await http.PostAsJsonAsync($"{_httpBaseUrl}/api/pairing/redeem", req);
            if (!resp.IsSuccessStatusCode) return false;

            var pairing = await resp.Content.ReadFromJsonAsync<PairingResponse>(WireEnvelope.JsonOptions);
            if (pairing is null) return false;

            _credentials = new StoredDeviceCredentials(
                pairing.DeviceId,
                pairing.ParentAccountId,
                pairing.AccessToken,
                pairing.RefreshToken,
                pubPem,
                privPem,
                _httpBaseUrl,
                DpapiSecretStore.CurrentCredentialVersion);
            _secretStore.Save(_credentials);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ClearCredentialsAndDisconnect()
    {
        _credentials = null;
        _secretStore.Clear();
        StopScreenStream();
        StopChildMic();
        StopChildCamera();
        _parentVoicePlayer.Stop();
        _activeVoiceSessionId = null;
        try { _ws?.Abort(); } catch { }
        _ws = null;
        ConnectionStateChanged?.Invoke(false);
    }

    public void StartBackgroundLoop()
    {
        _ = Task.Run(RunReconnectLoopAsync);
    }

    private async Task RunReconnectLoopAsync()
    {
        int attempt = 0;
        while (!_cts.IsCancellationRequested)
        {
            if (_credentials is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token);
                continue;
            }

            try
            {
                await ConnectOnceOrWaitAsync();
                attempt = 0;
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (WebSocketException wex) when (wex.Message.Contains("401", StringComparison.Ordinal))
            {
                // Saved token/device was removed or invalidated on the relay server; auto-clear stale credentials.dpapi
                ClearCredentialsAndDisconnect();
                CredentialsInvalidated?.Invoke();
                attempt = 0;
            }
            catch
            {
                attempt = Math.Min(attempt + 1, 5);
                int delaySeconds = (int)Math.Min(60, Math.Pow(2, attempt)) + Random.Shared.Next(0, 3);
                ConnectionStateChanged?.Invoke(false);
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ConnectOnceOrWaitAsync()
    {
        if (_credentials is null) return;

        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.SetRequestHeader("Authorization", $"Bearer {_credentials.AccessToken}");
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidateServerCert(cert, errors);

        await ws.ConnectAsync(new Uri($"{_wsUrl}?access_token={Uri.EscapeDataString(_credentials.AccessToken)}"), _cts.Token);
        _ws = ws;
        ConnectionStateChanged?.Invoke(true);
        await SendLockStateAsync(_coordinator.LockState);

        using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _ = Task.Run(() => HeartbeatLoopAsync(hbCts.Token));

        await ReceiveLoopAsync(ws, hbCts.Token);
        hbCts.Cancel();
        _ws = null;
        ConnectionStateChanged?.Invoke(false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        bool first = true;
        while (!ct.IsCancellationRequested && IsConnected)
        {
            await SendTextAsync(WireEnvelope.Serialize(MessageType.Heartbeat, new { TimestampUtc = DateTimeOffset.UtcNow, LatencyMs = _lastLatencyMs }), ct);
            await Task.Delay(first ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5), ct);
            first = false;
        }
    }

    public async Task SendChatReplyAsync(string message)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(message)) return;
        var payload = new ChatMessagePayload(Environment.MachineName, message.Trim(), DateTimeOffset.UtcNow);
        await SendTextAsync(WireEnvelope.Serialize(MessageType.ChatMessage, payload), _cts.Token);
    }

    private async Task HandleChildCameraStartAsync(Guid sessionId)
    {
        StopChildCamera();

        if (!ChildCameraCaptureService.HasCamera())
        {
            var noCam = new ChildCameraConsentPayload(sessionId.ToString("D"), false, false, "Camera not available on child PC.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildCameraConsent, noCam, sessionId: noCam.SessionId), _cts.Token);
            return;
        }

        bool approved = ChildCameraConsentRequested is not null && await ChildCameraConsentRequested();
        if (!approved)
        {
            var denied = new ChildCameraConsentPayload(sessionId.ToString("D"), false, true, "Child declined camera access.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildCameraConsent, denied, sessionId: denied.SessionId), _cts.Token);
            return;
        }

        var (started, error) = await _childCameraCapture.TryStartAsync();
        if (!started)
        {
            var failed = new ChildCameraConsentPayload(sessionId.ToString("D"), false, false, error ?? "Child camera is not reachable.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildCameraConsent, failed, sessionId: failed.SessionId), _cts.Token);
            return;
        }

        _childCameraSeq = 0;
        _activeChildCameraSessionId = sessionId;
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _childCameraCts = localCts;
        var token = localCts.Token;

        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _childCameraChannel = channel;

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (byte[] packet in channel.Reader.ReadAllAsync(token))
                {
                    if (!IsConnected || _activeChildCameraSessionId != sessionId)
                        break;
                    await SendBinaryAsync(packet, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);

        var ok = new ChildCameraConsentPayload(sessionId.ToString("D"), true, true, null);
        await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildCameraConsent, ok, sessionId: ok.SessionId), _cts.Token);
    }

    private void OnChildCameraCaptured(byte[] jpegBytes)
    {
        var sid = _activeChildCameraSessionId;
        var ch = _childCameraChannel;
        if (!sid.HasValue || ch is null || !IsConnected) return;
        byte[] packet = BinaryFrameCodec.Encode(BinaryFrameKind.ChildCameraFrame, sid.Value, Interlocked.Increment(ref _childCameraSeq), jpegBytes);
        ch.Writer.TryWrite(packet);
    }

    public void StopChildCamera()
    {
        _activeChildCameraSessionId = null;
        _childCameraChannel?.Writer.TryComplete();
        _childCameraChannel = null;
        try { _childCameraCts?.Cancel(); } catch { }
        _childCameraCts?.Dispose();
        _childCameraCts = null;
        _ = _childCameraCapture.StopAsync();
    }

    private async Task HandleChildMicStartAsync(Guid sessionId)
    {
        StopChildMic();

        if (!ChildMicCaptureService.HasMicrophone)
        {
            var noMic = new ChildMicConsentPayload(sessionId.ToString("D"), false, false, "Microphone not available on child PC.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildMicConsent, noMic, sessionId: noMic.SessionId), _cts.Token);
            return;
        }

        bool approved = ChildMicConsentRequested is not null && await ChildMicConsentRequested();
        if (!approved)
        {
            var denied = new ChildMicConsentPayload(sessionId.ToString("D"), false, true, "Child declined microphone access.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildMicConsent, denied, sessionId: denied.SessionId), _cts.Token);
            return;
        }

        if (!_childMicCapture.TryStart(out string? error))
        {
            var failed = new ChildMicConsentPayload(sessionId.ToString("D"), false, false, error ?? "Child microphone is not reachable.");
            await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildMicConsent, failed, sessionId: failed.SessionId), _cts.Token);
            return;
        }

        _childMicSeq = 0;
        _activeChildMicSessionId = sessionId;
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _childMicCts = localCts;
        var token = localCts.Token;

        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _childMicChannel = channel;

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (byte[] packet in channel.Reader.ReadAllAsync(token))
                {
                    if (!IsConnected || _activeChildMicSessionId != sessionId)
                        break;
                    await SendBinaryAsync(packet, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);

        var ok = new ChildMicConsentPayload(sessionId.ToString("D"), true, true, null);
        await SendTextAsync(WireEnvelope.Serialize(MessageType.ChildMicConsent, ok, sessionId: ok.SessionId), _cts.Token);
    }

    private void OnChildMicCaptured(byte[] pcmBytes)
    {
        var sid = _activeChildMicSessionId;
        var ch = _childMicChannel;
        if (!sid.HasValue || ch is null || !IsConnected) return;
        // Acoustic echo suppression: suppress child mic transmission while parent voice is playing on child speakers
        if (_parentVoicePlayer.IsActivelyPlayingVoice) return;
        byte[] packet = BinaryFrameCodec.Encode(BinaryFrameKind.ChildMicFrame, sid.Value, Interlocked.Increment(ref _childMicSeq), pcmBytes);
        ch.Writer.TryWrite(packet);
    }

    public void StopChildMic()
    {
        _activeChildMicSessionId = null;
        _childMicChannel?.Writer.TryComplete();
        _childMicChannel = null;
        try { _childMicCts?.Cancel(); } catch { }
        _childMicCts?.Dispose();
        _childMicCts = null;
        _childMicCapture.Stop();
    }

    public async Task SendLockStateAsync(DeviceSessionState state)
    {
        if (!IsConnected) return;
        string json = WireEnvelope.Serialize(MessageType.SessionLockStateChanged, state);
        await SendTextAsync(json, _cts.Token);
    }

    public async Task SendSessionRevokedOnLockAsync(Guid sessionId, string reason)
    {
        StopScreenStream();
        if (!IsConnected) return;
        string json = WireEnvelope.Serialize(MessageType.RemoteSessionRevokedOnLock, new { SessionId = sessionId, Reason = reason }, sessionId: sessionId.ToString("D"));
        await SendTextAsync(json, _cts.Token);
    }

    public async Task SendTerminateSessionAsync(Guid? sessionId)
    {
        StopScreenStream();
        if (!IsConnected || !sessionId.HasValue) return;
        string json = WireEnvelope.Serialize(MessageType.RemoteSessionTerminate, new { SessionId = sessionId.Value }, sessionId: sessionId.Value.ToString("D"));
        await SendTextAsync(json, _cts.Token);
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
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    await HandleControlMessageAsync(json, ct);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinaryInput(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            StopScreenStream();
            StopChildMic();
            StopChildCamera();
            _parentVoicePlayer.Stop();
            _activeVoiceSessionId = null;
        }
    }

    private async Task HandleControlMessageAsync(string json, CancellationToken ct)
    {
        var env = WireEnvelope.Deserialize(json);
        if (env is null || _credentials is null) return;

        switch (env.Type)
        {
            case MessageType.HeartbeatAck:
                var ack = env.DeserializePayload<HeartbeatAckPayload>();
                if (ack is not null)
                {
                    int rtt = (int)Math.Clamp((DateTimeOffset.UtcNow - ack.TimestampUtc).TotalMilliseconds, 1, 9999);
                    _lastLatencyMs = rtt;
                }
                break;

            case MessageType.SyncActivityRequest:
                var report = await _db.BuildSevenDayReportAsync(_credentials.DeviceId);
                await SendTextAsync(WireEnvelope.Serialize(MessageType.SyncActivityResponse, report, correlationId: env.CorrelationId), ct);
                break;

            case MessageType.SyncPowerEventsRequest:
                var events = await _db.GetPowerHistoryAsync();
                await SendTextAsync(WireEnvelope.Serialize(MessageType.SyncPowerEventsResponse, events, correlationId: env.CorrelationId), ct);
                break;

            case MessageType.ScreenPreviewRequest:
                // Run preview capture off the ReceiveLoop thread so incoming mouse/keyboard events never stall.
                string deviceId = _credentials.DeviceId;
                string? correlationId = env.CorrelationId;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (_coordinator.LockState == DeviceSessionState.Locked) return;

                        byte[]? jpeg = null;
                        long ageTicks = DateTime.UtcNow.Ticks - Volatile.Read(ref _lastStreamedTicks);
                        if (_streamCts is not null && ageTicks < TimeSpan.FromSeconds(2).Ticks)
                        {
                            jpeg = Volatile.Read(ref _lastStreamedJpeg);
                        }

                        jpeg ??= _screenCapture.CaptureJpegFrame(forceKeyframe: true, qualityOverride: 40, maxWidthOverride: 960);
                        if (jpeg is not null)
                        {
                            var payload = new ScreenPreviewPayload(deviceId, Convert.ToBase64String(jpeg), DateTimeOffset.UtcNow);
                            await SendTextAsync(WireEnvelope.Serialize(MessageType.ScreenPreviewResponse, payload, correlationId: correlationId), ct);
                        }
                    }
                    catch { }
                }, ct);
                break;

            case MessageType.ChatMessage:
                var chat = env.DeserializePayload<ChatMessagePayload>();
                if (chat is not null)
                    ChatMessageReceived?.Invoke(chat);
                break;

            case MessageType.RemoteSessionRequest:
                var req = env.DeserializePayload<RemoteSessionRequest>();
                if (req is null) return;
                var decision = await _coordinator.HandleSessionRequestAsync(req, _credentials.DeviceId);
                await SendTextAsync(WireEnvelope.Serialize(MessageType.RemoteSessionConsent, decision, sessionId: req.SessionId), ct);
                if (decision.Approved && Guid.TryParse(req.SessionId, out var sid))
                    StartScreenStream(sid);
                break;

            case MessageType.RemoteAudioToggle:
                var audioToggle = env.DeserializePayload<RemoteAudioTogglePayload>();
                if (audioToggle is not null && audioToggle.Enabled &&
                    Guid.TryParse(audioToggle.SessionId, out var audioSid) &&
                    _coordinator.CanStreamScreen(audioSid))
                {
                    StartAudioStream(audioSid);
                }
                else
                {
                    StopAudioStream();
                }
                break;

            case MessageType.ParentVoiceStart:
                if (Guid.TryParse(env.SessionId, out var voiceStartSid))
                {
                    _activeVoiceSessionId = voiceStartSid;
                    _parentVoicePlayer.Start();
                }
                break;

            case MessageType.ParentVoiceStop:
                _parentVoicePlayer.Stop();
                _activeVoiceSessionId = null;
                break;

            case MessageType.ChildMicStart:
                if (Guid.TryParse(env.SessionId, out var micStartSid))
                    _ = Task.Run(() => HandleChildMicStartAsync(micStartSid), ct);
                break;

            case MessageType.ChildMicStop:
                StopChildMic();
                break;

            case MessageType.ChildCameraStart:
                if (Guid.TryParse(env.SessionId, out var camStartSid))
                    _ = Task.Run(() => HandleChildCameraStartAsync(camStartSid), ct);
                break;

            case MessageType.ChildCameraStop:
                StopChildCamera();
                break;

            case MessageType.RemoteSessionTerminate:
                if (Guid.TryParse(env.SessionId, out var termSid))
                {
                    bool wasActive = _coordinator.ActiveSessionId == termSid;
                    _coordinator.TerminateSession(termSid);
                    if (wasActive)
                        StopScreenStream();
                }
                else
                {
                    _coordinator.TerminateSession();
                    StopScreenStream();
                }
                break;
        }
    }

    private void HandleBinaryInput(ReadOnlySpan<byte> frame)
    {
        if (!BinaryFrameCodec.TryDecode(frame, out var kind, out var sessionId, out _, out var payload))
            return;

        if (kind == BinaryFrameKind.ParentVoiceFrame)
        {
            if (_activeVoiceSessionId == sessionId)
                _parentVoicePlayer.AddSamples(payload.ToArray());
            return;
        }

        if (kind != BinaryFrameKind.InputEvent || !_coordinator.CanInjectInput(sessionId))
            return;

        var evt = JsonSerializer.Deserialize<RemoteInputEvent>(payload, WireEnvelope.JsonOptions);
        if (evt is not null)
            _inputInjector.Inject(evt);
    }

    private void StartScreenStream(Guid sessionId)
    {
        StopScreenStream();
        _screenCapture.ResetChangeDetector();

        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _streamCts = localCts;
        var token = localCts.Token;

        // Single-slot latest-frame-wins channel: if Cloudflare Tunnel / TCP stalls, stale frames drop immediately.
        var outboundFrames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });

        int ewmaSendMs = 30;

        // Network sender loop (adaptive congestion measurement)
        _ = Task.Run(async () =>
        {
            var sendSw = new Stopwatch();
            try
            {
                await foreach (byte[] packet in outboundFrames.Reader.ReadAllAsync(token))
                {
                    if (!IsConnected || !_coordinator.CanStreamScreen(sessionId))
                        break;

                    sendSw.Restart();
                    await SendBinaryAsync(packet, token);
                    sendSw.Stop();

                    int sampleMs = (int)Math.Min(sendSw.ElapsedMilliseconds, 2000);
                    int prev = Volatile.Read(ref ewmaSendMs);
                    int updated = (prev * 3 + sampleMs) / 4;
                    Volatile.Write(ref ewmaSendMs, updated);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);

        // Capture & encode loop with compensated frame pacing and adaptive quality
        _ = Task.Run(async () =>
        {
            uint seq = 0;
            int targetFrameMs = Math.Max(33, 1000 / _maxFps);
            long baseQuality = _screenCapture.DefaultQuality;
            int baseWidth = _screenCapture.DefaultMaxWidth;
            long currentQuality = baseQuality;
            int currentWidth = baseWidth;

            var frameSw = new Stopwatch();
            var lastSentSw = Stopwatch.StartNew();
            bool firstFrame = true;

            try
            {
                while (!token.IsCancellationRequested && IsConnected && _coordinator.CanStreamScreen(sessionId))
                {
                    frameSw.Restart();

                    int latencyMs = Volatile.Read(ref ewmaSendMs);
                    if (latencyMs > 120)
                    {
                        currentQuality = Math.Max(28, currentQuality - 6);
                        currentWidth = Math.Max(960, currentWidth - 160);
                    }
                    else if (latencyMs > 75)
                    {
                        currentQuality = Math.Max(34, currentQuality - 3);
                    }
                    else if (latencyMs < 40)
                    {
                        currentQuality = Math.Min(baseQuality, currentQuality + 2);
                        currentWidth = Math.Min(baseWidth, currentWidth + 80);
                    }

                    bool forceKeyframe = firstFrame || lastSentSw.ElapsedMilliseconds >= 2000;
                    byte[]? jpeg = _screenCapture.CaptureJpegFrame(forceKeyframe, currentQuality, currentWidth);

                    if (jpeg is not null)
                    {
                        firstFrame = false;
                        lastSentSw.Restart();
                        Volatile.Write(ref _lastStreamedJpeg, jpeg);
                        Volatile.Write(ref _lastStreamedTicks, DateTime.UtcNow.Ticks);

                        byte[] packet = BinaryFrameCodec.Encode(BinaryFrameKind.ScreenFrame, sessionId, ++seq, jpeg);
                        outboundFrames.Writer.TryWrite(packet);
                    }

                    int elapsedMs = (int)frameSw.ElapsedMilliseconds;
                    int waitMs = Math.Max(5, targetFrameMs - elapsedMs);
                    await Task.Delay(waitMs, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                outboundFrames.Writer.TryComplete();
            }
        }, token);
    }

    private void StartAudioStream(Guid sessionId)
    {
        StopAudioStream();
        var localCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _audioCts = localCts;
        var token = localCts.Token;

        var outboundAudio = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        uint seq = 0;
        Action<byte[]> onChunk = chunk =>
        {
            if (token.IsCancellationRequested || !IsConnected || !_coordinator.CanStreamScreen(sessionId))
                return;
            // Avoid looping the parent's own voice back through WASAPI speaker loopback
            if (_parentVoicePlayer.IsActivelyPlayingVoice)
                return;
            byte[] packet = BinaryFrameCodec.Encode(BinaryFrameKind.AudioFrame, sessionId, Interlocked.Increment(ref seq), chunk);
            outboundAudio.Writer.TryWrite(packet);
        };

        _audioCapture.AudioChunkCaptured += onChunk;
        _audioCapture.Start();

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (byte[] packet in outboundAudio.Reader.ReadAllAsync(token))
                {
                    if (!IsConnected || !_coordinator.CanStreamScreen(sessionId))
                        break;
                    await SendBinaryAsync(packet, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                _audioCapture.AudioChunkCaptured -= onChunk;
                _audioCapture.Stop();
            }
        }, token);
    }

    private void StopAudioStream()
    {
        try { _audioCts?.Cancel(); } catch { }
        _audioCts?.Dispose();
        _audioCts = null;
        _audioCapture.Stop();
    }

    private void StopScreenStream()
    {
        StopAudioStream();
        try { _streamCts?.Cancel(); } catch { }
        _streamCts?.Dispose();
        _streamCts = null;
        _inputInjector.ReleaseAllKeys();
    }

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        if (_ws?.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally { _sendLock.Release(); }
    }

    private async Task SendBinaryAsync(byte[] data, CancellationToken ct)
    {
        if (_ws?.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);
        }
        finally { _sendLock.Release(); }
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
        _cts.Cancel();
        StopScreenStream();
        _audioCapture.Dispose();
        StopChildMic();
        StopChildCamera();
        _childMicCapture.Dispose();
        _childCameraCapture.Dispose();
        _parentVoicePlayer.Dispose();
        _ws?.Dispose();
        _cts.Dispose();
    }

    private sealed record HeartbeatAckPayload(DateTimeOffset TimestampUtc);
}
