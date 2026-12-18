namespace Cheriva.Shared.Models;

/// <summary>
/// Represents the Windows session lock state on the monitored child machine.
/// </summary>
public enum DeviceSessionState
{
    Unknown = 0,
    Locked = 1,
    Unlocked = 2
}

/// <summary>
/// Operating mode of a remote assistance session.
/// </summary>
public enum RemoteAssistanceMode
{
    ViewOnly = 0,
    Interactive = 1
}

/// <summary>
/// Lifecycle state of a remote assistance session.
/// </summary>
public enum RemoteSessionStatus
{
    PendingConsent = 0,
    Active = 1,
    Denied = 2,
    Ended = 3,
    RevokedOnLock = 4
}

/// <summary>
/// Real-time device status DTO shown in the Parent Desktop Application.
/// </summary>
public sealed record DeviceStatusDto
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public string OsVersion { get; init; } = string.Empty;
    public bool IsOnline { get; init; }
    public DeviceSessionState SessionState { get; init; } = DeviceSessionState.Unknown;
    public DateTimeOffset LastSeenUtc { get; init; }
    public DateTimeOffset PairedUtc { get; init; }
}

/// <summary>
/// Request sent by a Child Agent to pair with a Parent account using a single-use pairing code.
/// </summary>
public sealed record PairingRequest(
    string PairingCode,
    string DeviceName,
    string OsVersion,
    string PublicKeyPem);

/// <summary>
/// Response returned by the Relay Server upon successful device pairing.
/// </summary>
public sealed record PairingResponse(
    string DeviceId,
    string ParentAccountId,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresUtc);
