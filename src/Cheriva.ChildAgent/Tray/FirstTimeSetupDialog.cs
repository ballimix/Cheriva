using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using Cheriva.ChildAgent.Data;

namespace Cheriva.ChildAgent.Tray;

/// <summary>
/// One-time setup dialog matching the Parent App's dark Cheriva login screen:
/// lily artwork + tagline on the left, Cheriva wordmark + pairing code &amp; relay URL on the right.
/// </summary>
public sealed class FirstTimeSetupDialog : Form
{
    private readonly TextBox _codeBox;
    private readonly TextBox _serverUrlBox;
    private readonly Button _pairButton;
    private readonly Label _statusLabel;
    private readonly Func<string, string, Task<bool>> _onPairAsync;

    private readonly Image? _lilyImg;
    private readonly Image? _taglineImg;
    private readonly Image? _logoImg;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    public FirstTimeSetupDialog(string currentServerUrl, Func<string, string, Task<bool>> onPairAsync)
    {
        _onPairAsync = onPairAsync;

        Text = "Cheriva";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Width = 860;
        Height = 500;
        BackColor = Color.FromArgb(12, 12, 12);
        ForeColor = Color.FromArgb(248, 250, 252);
        Font = new Font("Segoe UI", 9.5f);
        DoubleBuffered = true;

        if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        }

        _lilyImg = LoadEmbeddedImage("lily_with_bud.jpg");
        _taglineImg = LoadEmbeddedImage("cherish_tagline.png");
        _logoImg = LoadEmbeddedImage("cheriva_logo.png");

        // Custom dark title bar matching Parent App
        var titleBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 36,
            BackColor = Color.FromArgb(12, 12, 12)
        };
        titleBar.MouseDown += DragWindow;

        var barLabel = new Label
        {
            Text = "CHERIVA",
            ForeColor = Color.FromArgb(100, 116, 139),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Location = new Point(14, 10),
            AutoSize = true
        };
        barLabel.MouseDown += DragWindow;

        var closeBtn = new Button
        {
            Text = string.Empty,
            Dock = DockStyle.Right,
            Width = 46,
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
            using var pen = new Pen(closeBtn.ForeColor, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            int cx = closeBtn.Width / 2, cy = closeBtn.Height / 2;
            pe.Graphics.DrawLine(pen, cx - 4, cy - 4, cx + 4, cy + 4);
            pe.Graphics.DrawLine(pen, cx + 4, cy - 4, cx - 4, cy + 4);
        };
        closeBtn.Click += (_, _) => Close();

        titleBar.Controls.Add(barLabel);
        titleBar.Controls.Add(closeBtn);

        // Left artwork panel (lily_with_bud + cherish_tagline)
        var leftPanel = new DoubleBufferedPanel
        {
            Location = new Point(0, 36),
            Size = new Size(450, 464),
            BackColor = Color.FromArgb(12, 12, 12)
        };
        leftPanel.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            if (_lilyImg is not null)
            {
                g.DrawImage(_lilyImg, new Rectangle(0, 0, leftPanel.Width, leftPanel.Height));
            }
            using (var rightFade = new LinearGradientBrush(
                new Point(leftPanel.Width - 54, 0),
                new Point(leftPanel.Width, 0),
                Color.FromArgb(0, 12, 12, 12),
                Color.FromArgb(255, 12, 12, 12)))
            {
                rightFade.WrapMode = WrapMode.TileFlipXY;
                g.FillRectangle(rightFade, leftPanel.Width - 54, 0, 54, leftPanel.Height);
            }
            using (var bottomFade = new LinearGradientBrush(
                new Point(0, leftPanel.Height - 140),
                new Point(0, leftPanel.Height),
                Color.FromArgb(0, 12, 12, 12),
                Color.FromArgb(205, 12, 12, 12)))
            {
                bottomFade.WrapMode = WrapMode.TileFlipXY;
                g.FillRectangle(bottomFade, 0, leftPanel.Height - 140, leftPanel.Width, 140);
            }
            if (_taglineImg is not null)
            {
                int tagH = 82;
                int tagW = (int)Math.Round(tagH * ((double)_taglineImg.Width / _taglineImg.Height));
                g.DrawImage(_taglineImg, new Rectangle(20, leftPanel.Height - tagH - 18, tagW, tagH));
            }
        };

        // Right form panel (Cheriva wordmark + pairing code + relay url)
        int formX = 486;
        int formW = 320;

        if (_logoImg is not null)
        {
            int logoH = 52;
            int logoW = (int)Math.Round(logoH * ((double)_logoImg.Width / _logoImg.Height));
            var logoBox = new PictureBox
            {
                Image = _logoImg,
                SizeMode = PictureBoxSizeMode.Zoom,
                Location = new Point(formX + formW - logoW, 92),
                Size = new Size(logoW, logoH),
                BackColor = Color.FromArgb(12, 12, 12)
            };
            Controls.Add(logoBox);
        }

        var codeLabel = new Label
        {
            Text = "Pairing Code:",
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Segoe UI", 9f),
            Location = new Point(formX, 168),
            Size = new Size(formW, 18),
            TextAlign = ContentAlignment.MiddleRight
        };
        _codeBox = new TextBox
        {
            Location = new Point(formX, 190),
            Width = formW,
            BackColor = Color.FromArgb(214, 223, 232),
            ForeColor = Color.FromArgb(15, 23, 42),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 12f)
        };

        var urlLabel = new Label
        {
            Text = "Relay URL:",
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Segoe UI", 9f),
            Location = new Point(formX, 234),
            Size = new Size(formW, 18),
            TextAlign = ContentAlignment.MiddleRight
        };
        _serverUrlBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(currentServerUrl) ? "https://localhost:8443" : currentServerUrl,
            Location = new Point(formX, 256),
            Width = formW,
            BackColor = Color.FromArgb(214, 223, 232),
            ForeColor = Color.FromArgb(15, 23, 42),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 10.5f)
        };

        var urlHintLabel = new Label
        {
            Text = "e.g. https://localhost:8443 or https://...trycloudflare.com",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Segoe UI", 8f),
            Location = new Point(formX, 286),
            Size = new Size(formW, 18),
            TextAlign = ContentAlignment.MiddleRight
        };

        _pairButton = new Button
        {
            Text = "Pair",
            Location = new Point(formX + formW - 116, 318),
            Width = 116,
            Height = 36,
            BackColor = Color.FromArgb(94, 102, 110),
            ForeColor = Color.FromArgb(248, 250, 252),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _pairButton.FlatAppearance.BorderSize = 0;
        _pairButton.Click += async (_, _) => await HandlePairAsync();

        _statusLabel = new Label
        {
            Text = string.Empty,
            ForeColor = Color.FromArgb(248, 113, 113),
            Font = new Font("Segoe UI", 8.5f),
            Location = new Point(formX, 366),
            Size = new Size(formW, 40),
            TextAlign = ContentAlignment.TopRight
        };

        var versionLabel = new Label
        {
            Text = "version 0.1.3",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Location = new Point(formX, Height - 32),
            Size = new Size(formW, 20),
            TextAlign = ContentAlignment.MiddleRight
        };

        AcceptButton = _pairButton;
        Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(38, 38, 38), 1);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        Controls.AddRange([titleBar, leftPanel, codeLabel, _codeBox, urlLabel, _serverUrlBox, urlHintLabel, _pairButton, _statusLabel, versionLabel]);
    }

    private void DragWindow(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            ReleaseCapture();
            SendMessage(Handle, 0xA1, 0x2, 0);
        }
    }

    private static Image? LoadEmbeddedImage(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
        if (resName is null) return null;
        using var stream = asm.GetManifestResourceStream(resName);
        return stream is null ? null : Image.FromStream(stream);
    }

    private async Task HandlePairAsync()
    {
        string code = _codeBox.Text.Trim();
        string url = _serverUrlBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(code))
        {
            _statusLabel.Text = "Please enter the pairing code from the Parent App.";
            return;
        }

        _pairButton.Enabled = false;
        _statusLabel.ForeColor = Color.FromArgb(203, 213, 225);
        _statusLabel.Text = "Pairing...";

        bool ok = await _onPairAsync(code, url);
        if (ok)
        {
            AutoStartHelper.EnableAutoStart();
            DialogResult = DialogResult.OK;
            Close();
        }
        else
        {
            _pairButton.Enabled = true;
            _statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
            _statusLabel.Text = "Pairing failed. Check the code and Relay URL.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lilyImg?.Dispose();
            _taglineImg?.Dispose();
            _logoImg?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel() => DoubleBuffered = true;
    }
}
