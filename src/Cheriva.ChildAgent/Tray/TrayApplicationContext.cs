using Cheriva.ChildAgent.RemoteAssistance;
using Cheriva.Shared.Models;

namespace Cheriva.ChildAgent.Tray;

/// <summary>
/// Minimal, distraction-free system tray presence without persistent banners, overlays, or sounds.
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon = null!;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _stopAssistanceItem;
    private readonly AssistanceCoordinator _coordinator;
    private readonly Func<Task> _onExitAsync;
    private readonly Action _onStopAssistance;
    private readonly Action _onResetPairing;
    private readonly Func<string, string, Task<bool>> _onPairAsync;
    private readonly Func<string> _getServerUrl;
    private bool _pairingDialogOpen;

    public TrayApplicationContext(
        AssistanceCoordinator coordinator,
        Action onStopAssistance,
        Action onResetPairing,
        Func<string, string, Task<bool>> onPairAsync,
        Func<string> getServerUrl,
        Func<Task> onExitAsync)
    {
        _coordinator = coordinator;
        _onStopAssistance = onStopAssistance;
        _onResetPairing = onResetPairing;
        _onPairAsync = onPairAsync;
        _getServerUrl = getServerUrl;
        _onExitAsync = onExitAsync;

        _statusItem = new ToolStripMenuItem("Status: Starting...") { Enabled = false };
        _stopAssistanceItem = new ToolStripMenuItem("Stop Remote Assistance", null, (_, _) => _onStopAssistance())
        {
            Visible = false
        };
        var pairItem = new ToolStripMenuItem("Pair Device with Parent Code...", null, (_, _) => ShowPairingDialog());
        var resetPairItem = new ToolStripMenuItem("Reset Pairing / Change Server...", null, (_, _) =>
        {
            var confirm = MessageBox.Show(
                "Clear saved pairing credentials and pair with a new code or Relay URL?",
                "Reset Pairing",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (confirm == DialogResult.Yes)
            {
                _onResetPairing();
                ShowPairingDialog();
            }
        });
        var aboutItem = new ToolStripMenuItem("About Cheriva Child Agent", null, (_, _) =>
            MessageBox.Show(
                "Cheriva Child Agent v0.1.4\n" +
                "Developed by ballimix\n\n" +
                "Standard Windows background monitoring & remote support.\n" +
                "To uninstall, use Windows Settings > Apps > Installed Apps.",
                "Cheriva Child Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information));
        var exitItem = new ToolStripMenuItem("Exit Agent", null, async (_, _) =>
        {
            await _onExitAsync();
            if (_trayIcon is not null) _trayIcon.Visible = false;
            Application.ExitThread();
        });

        var menu = new ContextMenuStrip();
        menu.Items.AddRange([_statusItem, _stopAssistanceItem, new ToolStripSeparator(), pairItem, resetPairItem, aboutItem, exitItem]);

        _trayIcon = new NotifyIcon
        {
            Icon = (!string.IsNullOrEmpty(Environment.ProcessPath) ? Icon.ExtractAssociatedIcon(Environment.ProcessPath) : null) ?? SystemIcons.Shield,
            Text = "Cheriva Child Agent",
            ContextMenuStrip = menu,
            Visible = true
        };

        _coordinator.InteractiveStateChanged += active =>
        {
            if (menu.InvokeRequired)
                menu.Invoke(() => UpdateInteractiveUi(active));
            else
                UpdateInteractiveUi(active);
        };
    }

    public void ShowPairingDialog()
    {
        if (_pairingDialogOpen) return;
        _pairingDialogOpen = true;
        try
        {
            using var dlg = new FirstTimeSetupDialog(_getServerUrl(), _onPairAsync);
            dlg.ShowDialog();
        }
        finally
        {
            _pairingDialogOpen = false;
        }
    }

    public void UpdateStatus(bool connected, DeviceSessionState lockState)
    {
        string text = $"Status: {(connected ? "Online" : "Reconnecting")} ({lockState})";
        _statusItem.Text = text;
        _trayIcon.Text = $"Cheriva — {(connected ? "Online" : "Offline")}";
    }

    private void UpdateInteractiveUi(bool active)
    {
        _stopAssistanceItem.Visible = active;
        _trayIcon.Text = active
            ? "Cheriva — Interactive Assistance Active"
            : "Cheriva Child Agent";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _trayIcon?.Dispose();
        base.Dispose(disposing);
    }
}
