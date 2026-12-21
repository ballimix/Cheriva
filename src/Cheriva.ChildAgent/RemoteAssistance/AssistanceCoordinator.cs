using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Enforces State A (Locked = monitoring-only, no input) and State B (Unlocked = consent-gated assistance),
/// automatically revoking interactive permissions whenever the Windows session locks.
/// </summary>
public sealed class AssistanceCoordinator
{
    private readonly object _gate = new();
    private readonly Func<RemoteSessionRequest, Task<bool>> _promptConsentAsync;

    public DeviceSessionState LockState { get; private set; } = DeviceSessionState.Unlocked;
    public Guid? ActiveSessionId { get; private set; }
    public RemoteAssistanceMode? ActiveMode { get; private set; }
    public bool IsInteractiveApproved { get; private set; }

    public event Action<Guid, string>? SessionRevokedOnLock;
    public event Action<bool>? InteractiveStateChanged;

    public AssistanceCoordinator(Func<RemoteSessionRequest, Task<bool>> promptConsentAsync)
    {
        _promptConsentAsync = promptConsentAsync;
    }

    public void OnLockStateChanged(DeviceSessionState newState)
    {
        Guid? revokedSession = null;
        lock (_gate)
        {
            LockState = newState;
            if (newState == DeviceSessionState.Locked && ActiveSessionId.HasValue)
            {
                if (ActiveMode == RemoteAssistanceMode.Interactive || IsInteractiveApproved)
                {
                    revokedSession = ActiveSessionId;
                    ActiveSessionId = null;
                    ActiveMode = null;
                    IsInteractiveApproved = false;
                }
            }
        }

        if (revokedSession.HasValue)
        {
            InteractiveStateChanged?.Invoke(false);
            SessionRevokedOnLock?.Invoke(revokedSession.Value, "Windows session locked; interactive remote assistance revoked.");
        }
    }

    public async Task<RemoteSessionConsentResponse> HandleSessionRequestAsync(RemoteSessionRequest request, string deviceId)
    {
        if (!Guid.TryParse(request.SessionId, out var sessionGuid))
        {
            return new RemoteSessionConsentResponse(request.SessionId, deviceId, false, "Invalid session ID.", DateTimeOffset.UtcNow);
        }

        lock (_gate)
        {
            // State A: Windows Session Locked -> never allow interactive assistance
            if (LockState == DeviceSessionState.Locked)
            {
                return new RemoteSessionConsentResponse(
                    request.SessionId,
                    deviceId,
                    false,
                    "Windows session is locked; remote assistance is disabled.",
                    DateTimeOffset.UtcNow);
            }

            if (request.Mode == RemoteAssistanceMode.ViewOnly)
            {
                ActiveSessionId = sessionGuid;
                ActiveMode = RemoteAssistanceMode.ViewOnly;
                IsInteractiveApproved = false;
                return new RemoteSessionConsentResponse(request.SessionId, deviceId, true, "View Mode session started.", DateTimeOffset.UtcNow);
            }
        }

        // State B: Interactive assistance requires visible user consent
        bool approved = await _promptConsentAsync(request);

        lock (_gate)
        {
            if (LockState == DeviceSessionState.Locked)
            {
                return new RemoteSessionConsentResponse(request.SessionId, deviceId, false, "Session locked during consent.", DateTimeOffset.UtcNow);
            }

            if (approved)
            {
                ActiveSessionId = sessionGuid;
                ActiveMode = RemoteAssistanceMode.Interactive;
                IsInteractiveApproved = true;
            }
        }

        if (approved)
            InteractiveStateChanged?.Invoke(true);

        return new RemoteSessionConsentResponse(
            request.SessionId,
            deviceId,
            approved,
            approved ? "User approved interactive assistance." : "User declined interactive assistance.",
            DateTimeOffset.UtcNow);
    }

    public bool CanInjectInput(Guid sessionId)
    {
        lock (_gate)
        {
            return LockState == DeviceSessionState.Unlocked
                && ActiveSessionId == sessionId
                && ActiveMode == RemoteAssistanceMode.Interactive
                && IsInteractiveApproved;
        }
    }

    public bool CanStreamScreen(Guid sessionId)
    {
        lock (_gate)
        {
            return LockState == DeviceSessionState.Unlocked && ActiveSessionId == sessionId;
        }
    }

    public void TerminateSession(Guid? sessionId = null)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!sessionId.HasValue || ActiveSessionId == sessionId)
            {
                changed = IsInteractiveApproved;
                ActiveSessionId = null;
                ActiveMode = null;
                IsInteractiveApproved = false;
            }
        }
        if (changed)
            InteractiveStateChanged?.Invoke(false);
    }
}
