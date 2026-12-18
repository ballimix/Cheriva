using Cheriva.ChildAgent.RemoteAssistance;
using Cheriva.Shared.Models;
using Xunit;

namespace Cheriva.ChildAgent.Tests;

public sealed class AssistanceStateMachineTests
{
    [Fact]
    public async Task LockedState_RejectsInteractiveControl_AndDoesNotPrompt()
    {
        bool prompted = false;
        var coord = new AssistanceCoordinator(_ => { prompted = true; return Task.FromResult(true); });
        coord.OnLockStateChanged(DeviceSessionState.Locked);

        var sid = Guid.NewGuid();
        var req = new RemoteSessionRequest(sid.ToString("D"), "dev_1", RemoteAssistanceMode.Interactive, "par_1", DateTimeOffset.UtcNow);
        var resp = await coord.HandleSessionRequestAsync(req, "dev_1");

        Assert.False(resp.Approved);
        Assert.False(prompted);
        Assert.False(coord.CanInjectInput(sid));
    }

    [Fact]
    public async Task UnlockedState_RequiresConsent_AndRevokesAutomaticallyOnLock()
    {
        var coord = new AssistanceCoordinator(_ => Task.FromResult(true));
        coord.OnLockStateChanged(DeviceSessionState.Unlocked);

        bool revokedFired = false;
        coord.SessionRevokedOnLock += (_, _) => revokedFired = true;

        var sid = Guid.NewGuid();
        var req = new RemoteSessionRequest(sid.ToString("D"), "dev_1", RemoteAssistanceMode.Interactive, "par_1", DateTimeOffset.UtcNow);
        var resp = await coord.HandleSessionRequestAsync(req, "dev_1");

        Assert.True(resp.Approved);
        Assert.True(coord.CanInjectInput(sid));
        Assert.True(coord.CanStreamScreen(sid));

        // Transition to Locked -> must immediately revoke interactive permissions
        coord.OnLockStateChanged(DeviceSessionState.Locked);

        Assert.True(revokedFired);
        Assert.False(coord.CanInjectInput(sid));
        Assert.False(coord.CanStreamScreen(sid));
        Assert.False(coord.IsInteractiveApproved);
    }
}
