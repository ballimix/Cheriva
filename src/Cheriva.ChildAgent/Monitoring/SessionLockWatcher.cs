using System.Runtime.InteropServices;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.Monitoring;

/// <summary>
/// Subscribes to OS-authoritative Windows session lock/unlock events via WTSRegisterSessionNotification.
/// </summary>
public sealed class SessionLockWatcher : NativeWindow, IDisposable
{
    private const int WM_WTSSESSION_CHANGE = 0x02B1;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;
    private const int NOTIFY_FOR_THIS_SESSION = 0;

    public DeviceSessionState CurrentState { get; private set; } = DeviceSessionState.Unlocked;
    public event Action<DeviceSessionState>? LockStateChanged;

    public SessionLockWatcher()
    {
        CreateHandle(new CreateParams());
        WTSRegisterSessionNotification(Handle, NOTIFY_FOR_THIS_SESSION);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_WTSSESSION_CHANGE)
        {
            int reason = m.WParam.ToInt32();
            if (reason == WTS_SESSION_LOCK)
            {
                CurrentState = DeviceSessionState.Locked;
                LockStateChanged?.Invoke(DeviceSessionState.Locked);
            }
            else if (reason == WTS_SESSION_UNLOCK)
            {
                CurrentState = DeviceSessionState.Unlocked;
                LockStateChanged?.Invoke(DeviceSessionState.Unlocked);
            }
        }
        base.WndProc(ref m);
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            WTSUnRegisterSessionNotification(Handle);
            DestroyHandle();
        }
    }
}
