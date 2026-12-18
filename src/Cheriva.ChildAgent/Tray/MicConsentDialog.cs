namespace Cheriva.ChildAgent.Tray;

/// <summary>
/// Explicit Accept / Decline prompt shown on the Child PC when the Parent requests microphone access.
/// </summary>
public sealed class MicConsentDialog : Form
{
    public MicConsentDialog()
    {
        Text = "Cheriva — Microphone Access Request";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(18, 18, 18);
        ForeColor = Color.FromArgb(248, 250, 252);
        ClientSize = new Size(420, 160);

        var label = new Label
        {
            Text = "Your parent is requesting to listen to your microphone.\n\n" +
                   "Do you want to accept or decline?",
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Segoe UI", 9.5f),
            Location = new Point(20, 20),
            Size = new Size(380, 72)
        };

        var acceptBtn = new Button
        {
            Text = "Accept",
            DialogResult = DialogResult.Yes,
            Location = new Point(218, 110),
            Size = new Size(88, 32),
            BackColor = Color.FromArgb(22, 163, 74),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        acceptBtn.FlatAppearance.BorderSize = 0;

        var declineBtn = new Button
        {
            Text = "Decline",
            DialogResult = DialogResult.No,
            Location = new Point(314, 110),
            Size = new Size(88, 32),
            BackColor = Color.FromArgb(63, 63, 70),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        declineBtn.FlatAppearance.BorderSize = 0;

        Controls.Add(label);
        Controls.Add(acceptBtn);
        Controls.Add(declineBtn);
        AcceptButton = declineBtn;
        CancelButton = declineBtn;
    }
}
