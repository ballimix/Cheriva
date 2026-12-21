using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cheriva.Shared.Protocol;

/// <summary>
/// Control message types exchanged over the WSS JSON channel.
/// </summary>
public enum MessageType
{
    Heartbeat = 1,
    DevicePresenceUpdate = 2,
    SessionLockStateChanged = 3,
    HeartbeatAck = 4,
    DeviceConnectionQuality = 5,
    SyncActivityRequest = 10,
    SyncActivityResponse = 11,
    SyncPowerEventsRequest = 12,
    SyncPowerEventsResponse = 13,
    RemoteSessionRequest = 20,
    RemoteSessionConsent = 21,
    RemoteSessionTerminate = 22,
    RemoteSessionRevokedOnLock = 23,
    ScreenPreviewRequest = 24,
    ScreenPreviewResponse = 25,
    RemoteAudioToggle = 26,
    ParentVoiceStart = 27,
    ParentVoiceStop = 28,
    ChildMicStart = 29,
    ChildMicStop = 31,
    ChildMicConsent = 32,
    ChildCameraStart = 33,
    ChildCameraStop = 34,
    ChildCameraConsent = 35,
    AuditNotification = 30,
    ChatMessage = 40,
    Error = 99
}

/// <summary>
/// Standard JSON envelope for all WebSocket text frames.
/// </summary>
public sealed record WireEnvelope
{
    public required MessageType Type { get; init; }
    public string CorrelationId { get; init; } = Guid.NewGuid().ToString("N");
    public string? TargetDeviceId { get; init; }
    public string? SessionId { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public JsonElement Payload { get; init; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize<T>(MessageType type, T payload, string? targetDeviceId = null, string? sessionId = null, string? correlationId = null)
    {
        var envelope = new WireEnvelope
        {
            Type = type,
            CorrelationId = correlationId ?? Guid.NewGuid().ToString("N"),
            TargetDeviceId = targetDeviceId,
            SessionId = sessionId,
            TimestampUtc = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.SerializeToElement(payload, JsonOptions)
        };
        return JsonSerializer.Serialize(envelope, JsonOptions);
    }

    public static WireEnvelope? Deserialize(string json) =>
        JsonSerializer.Deserialize<WireEnvelope>(json, JsonOptions);

    public T? DeserializePayload<T>() =>
        Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? default
            : Payload.Deserialize<T>(JsonOptions);
}
