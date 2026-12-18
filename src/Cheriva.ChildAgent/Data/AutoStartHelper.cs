using Microsoft.Win32;

namespace Cheriva.ChildAgent.Data;

/// <summary>
/// Registers Cheriva Child Agent in standard per-user Windows Startup (HKCU\...\Run).
/// </summary>
public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "CherivaChildAgent";

    public static void EnableAutoStart()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key?.SetValue(AppName, $"\"{exePath}\"");
        }
        catch
        {
            // Non-fatal if registry is restricted
        }
    }

    public static void DisableAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(AppName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }
}
