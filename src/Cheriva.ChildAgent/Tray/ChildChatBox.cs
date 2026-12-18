using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Cheriva.ChildAgent.Tray;

/// <summary>
/// Minimal, distraction-free message box shown when a parent sends a message.
/// Auto-hides after 10 seconds unless the child clicks into the reply box.
/// </summary>
public sealed class ChildChatBox : Form
{
    private readonly Label _senderLabel;
    private readonly Label _messageLabel;
    private readonly TextBox _replyBox;
    private readonly Button _replyButton;
    private readonly System.Windows.Forms.Timer _autoHideTimer;
    private readonly Func<string, Task> _onSendReplyAsync;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    public ChildChatBox(Func<string, Task> onSendReplyAsync)
    {
        _onSendReplyAsync = onSendReplyAsync;

        Text = "Message";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(12, 12, 12);
        ForeColor = Color.FromArgb(248, 250, 252);
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(340, 178);

        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(workArea.Right - Width - 20, workArea.Bottom - Height - 20);

        // Draggable top bar with close button only (no CHERIVA label)
        var titleBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 28,
            BackColor = Color.FromArgb(12, 12, 12)
        };
        titleBar.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, 0x2, 0);
            }
        };

        var closeBtn = new Button
        {
            Text = string.Empty,
            Dock = DockStyle.Right,
            Width = 36,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(12, 12, 12),
            ForeColor = Color.FromArgb(203, 213, 225),
            Cursor = Cursors.Hand
        };
        closeBtn.FlatAppearance.BorderSize = 0;
        closeBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(185, 28, 28);
        closeBtn.Paint += (_, pe) =>
        {
            pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(closeBtn.ForeColor, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            int cx = closeBtn.Width / 2, cy = closeBtn.Height / 2;
            pe.Graphics.DrawLine(pen, cx - 4, cy - 4, cx + 4, cy + 4);
            pe.Graphics.DrawLine(pen, cx + 4, cy - 4, cx - 4, cy + 4);
        };
        closeBtn.Click += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
        };
        titleBar.Controls.Add(closeBtn);

        _senderLabel = new Label
        {
            Location = new Point(16, 30),
            Size = new Size(308, 20),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(248, 250, 252)
        };

        _messageLabel = new Label
        {
            Location = new Point(16, 52),
            Size = new Size(308, 66),
            Font = new Font("Segoe UI", 9.5f),
            ForeColor = Color.FromArgb(203, 213, 225),
            AutoEllipsis = true
        };

        _replyBox = new TextBox
        {
            Location = new Point(16, 130),
            Width = 228,
            BackColor = Color.FromArgb(214, 223, 232),
            ForeColor = Color.FromArgb(15, 23, 42),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
            PlaceholderText = "Reply..."
        };
        // Stop auto-hide as soon as the child clicks or focuses the reply box
        _replyBox.MouseDown += (_, _) => _autoHideTimer.Stop();
        _replyBox.Enter += (_, _) => _autoHideTimer.Stop();
        _replyBox.TextChanged += (_, _) => _autoHideTimer.Stop();
        _replyBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await SendReplyAsync();
            }
        };

        _replyButton = new Button
        {
            Text = "Reply",
            Location = new Point(252, 129),
            Width = 72,
            Height = 27,
            BackColor = Color.FromArgb(94, 102, 110),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _replyButton.FlatAppearance.BorderSize = 0;
        _replyButton.MouseDown += (_, _) => _autoHideTimer.Stop();
        _replyButton.Click += async (_, _) => await SendReplyAsync();

        _autoHideTimer = new System.Windows.Forms.Timer { Interval = 10000 };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
        };

        Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(45, 45, 45), 1);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        Controls.AddRange([titleBar, _senderLabel, _messageLabel, _replyBox, _replyButton]);
    }

    protected override bool ShowWithoutActivation => true;

    public void ShowMessage(string senderName, string message)
    {
        _senderLabel.Text = senderName;
        _messageLabel.Text = message;
        _replyBox.Text = string.Empty;

        _autoHideTimer.Stop();
        _autoHideTimer.Start();

        if (!Visible) Show();
        BringToFront();
    }

    private async Task SendReplyAsync()
    {
        _autoHideTimer.Stop();
        string text = _replyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            _replyBox.Focus();
            return;
        }

        _replyButton.Enabled = false;
        try
        {
            await _onSendReplyAsync(text);
            _replyBox.Text = string.Empty;
            Hide();
        }
        finally
        {
            _replyButton.Enabled = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _autoHideTimer.Dispose();
        base.Dispose(disposing);
    }
}
