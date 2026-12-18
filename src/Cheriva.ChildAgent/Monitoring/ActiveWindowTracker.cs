using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Cheriva.ChildAgent.Data;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.Monitoring;

/// <summary>
/// Tracks foreground application usage intervals with minimal CPU/RAM overhead.
/// </summary>
public sealed class ActiveWindowTracker : IDisposable
{
    private readonly ChildDatabase _db;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    private string? _currentProcess;
    private string _currentExe = string.Empty;
    private string _currentTitle = string.Empty;
    private DateTimeOffset _currentStartUtc;
    private bool _isPaused;

    public ActiveWindowTracker(ChildDatabase db, int pollIntervalMs = 1000)
    {
        _db = db;
        _timer = new System.Threading.Timer(OnTick, null, pollIntervalMs, pollIntervalMs);
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (paused && !_isPaused)
                FlushCurrentLocked(DateTimeOffset.UtcNow);
            _isPaused = paused;
        }
    }

    private void OnTick(object? state)
    {
        lock (_gate)
        {
            if (_isPaused) return;

            var now = DateTimeOffset.UtcNow;
            var (proc, exe, title) = GetForegroundAppInfo();
            if (string.IsNullOrEmpty(proc))
            {
                FlushCurrentLocked(now);
                return;
            }

            if (!string.Equals(_currentProcess, proc, StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrentLocked(now);
                _currentProcess = proc;
                _currentExe = exe;
                _currentTitle = title;
                _currentStartUtc = now;
            }
        }
    }

    public void FlushNow()
    {
        lock (_gate)
        {
            FlushCurrentLocked(DateTimeOffset.UtcNow);
        }
    }

    private void FlushCurrentLocked(DateTimeOffset endUtc)
    {
        if (_currentProcess is null) return;

        long seconds = (long)Math.Round((endUtc - _currentStartUtc).TotalSeconds);
        if (seconds >= 1)
        {
            var record = new AppUsageRecord
            {
                ProcessName = _currentProcess,
                ExecutablePath = _currentExe,
                WindowTitle = _currentTitle,
                StartUtc = _currentStartUtc,
                EndUtc = endUtc,
                DurationSeconds = seconds,
                UsageDate = _currentStartUtc.ToLocalTime().ToString("yyyy-MM-dd")
            };
            _ = _db.RecordAppUsageAsync(record);
        }

        _currentProcess = null;
        _currentExe = string.Empty;
        _currentTitle = string.Empty;
    }

    private static (string ProcessName, string ExePath, string Title) GetForegroundAppInfo()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return (string.Empty, string.Empty, string.Empty);

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return (string.Empty, string.Empty, string.Empty);

            using var proc = Process.GetProcessById((int)pid);
            string exe = string.Empty;
            try { exe = proc.MainModule?.FileName ?? string.Empty; } catch { }

            var sb = new StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            return (proc.ProcessName, exe, sb.ToString());
        }
        catch
        {
            return (string.Empty, string.Empty, string.Empty);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    public void Dispose()
    {
        _timer.Dispose();
        FlushNow();
    }
}
