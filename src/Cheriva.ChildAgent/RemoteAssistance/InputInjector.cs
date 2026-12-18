using System.Runtime.InteropServices;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Injects mouse and keyboard input via Win32 SendInput with layout-aware scan codes,
/// accurate virtual-desktop coordinates, and stuck-key cleanup on session termination.
/// Strictly gated by the AssistanceCoordinator (only active when Unlocked + approved).
/// </summary>
public sealed class InputInjector
{
    private readonly object _keyLock = new();
    private readonly HashSet<ushort> _pressedKeys = [];

    public void Inject(RemoteInputEvent evt)
    {
        switch (evt.Kind)
        {
            case RemoteInputKind.MouseMove:
                SendMouse(evt.NormalizedX, evt.NormalizedY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                break;
            case RemoteInputKind.MouseDown:
                SendMouse(evt.NormalizedX, evt.NormalizedY, MOUSEEVENTF_MOVE | GetMouseFlag(evt.MouseButton, down: true) | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                break;
            case RemoteInputKind.MouseUp:
                SendMouse(evt.NormalizedX, evt.NormalizedY, MOUSEEVENTF_MOVE | GetMouseFlag(evt.MouseButton, down: false) | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                break;
            case RemoteInputKind.MouseWheel:
                SendMouse(evt.NormalizedX, evt.NormalizedY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_WHEEL, evt.WheelDelta);
                break;
            case RemoteInputKind.KeyDown:
                SendKey(evt.VirtualKeyCode, isKeyUp: false);
                break;
            case RemoteInputKind.KeyUp:
                SendKey(evt.VirtualKeyCode, isKeyUp: true);
                break;
        }
    }

    /// <summary>
    /// Releases any keys currently held down by remote input (e.g., on disconnect, lock, or session end).
    /// </summary>
    public void ReleaseAllKeys()
    {
        ushort[] toRelease;
        lock (_keyLock)
        {
            if (_pressedKeys.Count == 0) return;
            toRelease = [.. _pressedKeys];
            _pressedKeys.Clear();
        }

        foreach (ushort vk in toRelease)
        {
            SendKeyRaw(vk, isKeyUp: true);
        }
    }

    private static void SendMouse(double nx, double ny, uint flags, int mouseData)
    {
        int absX = (int)Math.Clamp(Math.Round(nx * 65535.0), 0, 65535);
        int absY = (int)Math.Clamp(Math.Round(ny * 65535.0), 0, 65535);
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT { dx = absX, dy = absY, mouseData = mouseData, dwFlags = flags }
                }
            }
        };
        _ = SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    private void SendKey(ushort vk, bool isKeyUp)
    {
        if (vk == 0) return;

        lock (_keyLock)
        {
            if (isKeyUp)
                _pressedKeys.Remove(vk);
            else
                _pressedKeys.Add(vk);
        }

        SendKeyRaw(vk, isKeyUp);
    }

    private static void SendKeyRaw(ushort vk, bool isKeyUp)
    {
        uint flags = isKeyUp ? KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vk))
            flags |= KEYEVENTF_EXTENDEDKEY;

        IntPtr hkl = GetForegroundKeyboardLayout();
        ushort scan = hkl != IntPtr.Zero
            ? (ushort)MapVirtualKeyEx(vk, 0, hkl)
            : (ushort)MapVirtualKey(vk, 0);

        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
                }
            }
        };
        _ = SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    private static IntPtr GetForegroundKeyboardLayout()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        uint tid = GetWindowThreadProcessId(hwnd, IntPtr.Zero);
        return tid != 0 ? GetKeyboardLayout(tid) : IntPtr.Zero;
    }

    private static bool IsExtendedKey(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or // PageUp, PageDown, End, Home
        0x25 or 0x26 or 0x27 or 0x28 or // Arrow keys
        0x2C or                         // PrintScreen
        0x2D or 0x2E or                 // Insert, Delete
        0x5B or 0x5C or 0x5D or         // Win keys, Apps
        0xA3 or 0xA5 or                 // RControl, RMenu
        0x6F or 0x90;                   // Divide, NumLock

    private static uint GetMouseFlag(int button, bool down) => button switch
    {
        0 => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        1 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
        2 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
        _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP
    };

    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public int type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy, mouseData;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }
}
