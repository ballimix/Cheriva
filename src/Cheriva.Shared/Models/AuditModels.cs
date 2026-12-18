namespace Cheriva.Shared.Models;

/// <summary>
/// Security audit log entry persisted on the Relay Server and viewable by the Parent.
/// </summary>
public sealed record AuditLogEntry(
    long Id,
    DateTimeOffset TimestampUtc,
    string ActorRole,
    string ActorId,
    string? DeviceId,
    string Action,
    string Outcome,
    string Details,
    string IpAddress);

/// <summary>
/// Request from Parent to initiate a remote screen-sharing or interactive assistance session.
/// </summary>
public sealed record RemoteSessionRequest(
    string SessionId,
    string DeviceId,
    RemoteAssistanceMode Mode,
    string RequestedByParentId,
    DateTimeOffset RequestedUtc);

/// <summary>
/// Decision returned by the Child Agent's visible consent prompt.
/// </summary>
public sealed record RemoteSessionConsentResponse(
    string SessionId,
    string DeviceId,
    bool Approved,
    string Reason,
    DateTimeOffset RespondedUtc);

/// <summary>
/// Toggles system audio loopback streaming during an active screen-sharing session.
/// </summary>
public sealed record RemoteAudioTogglePayload(
    string SessionId,
    bool Enabled);

/// <summary>
/// Mouse/keyboard input event transmitted from Parent to Child during an approved Interactive session.
/// </summary>
public sealed record RemoteInputEvent(
    RemoteInputKind Kind,
    double NormalizedX,
    double NormalizedY,
    int MouseButton,
    int WheelDelta,
    ushort VirtualKeyCode,
    bool IsKeyUp);

public enum RemoteInputKind : byte
{
    MouseMove = 1,
    MouseDown = 2,
    MouseUp = 3,
    MouseWheel = 4,
    KeyDown = 5,
    KeyUp = 6
}

/// <summary>
/// One-way parent-to-child chat message payload.
/// </summary>
public sealed record ChatMessagePayload(
    string SenderName,
    string Message,
    DateTimeOffset SentUtc);

/// <summary>
/// Single-frame JPEG thumbnail payload for the 10-second parent dashboard preview.
/// </summary>
public sealed record ScreenPreviewPayload(
    string DeviceId,
    string ImageBase64,
    DateTimeOffset CapturedUtc);

public sealed record ChildMicConsentPayload(
    string SessionId,
    bool Approved,
    bool MicAvailable,
    string? Reason);

public sealed record ChildCameraConsentPayload(
    string SessionId,
    bool Approved,
    bool CameraAvailable,
    string? Reason);
