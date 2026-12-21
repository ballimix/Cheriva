using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Cheriva.ParentApp.Views;

public partial class OnlineNotificationWindow : Window
{
    private static readonly List<OnlineNotificationWindow> ActiveToasts = [];
    private readonly DispatcherTimer _autoCloseTimer;
    private readonly Action? _onBodyClicked;

    public OnlineNotificationWindow(string childName, Action? onBodyClicked = null)
    {
        InitializeComponent();
        _onBodyClicked = onBodyClicked;

        TitleText.Text = $"{childName} turned online!";
        SubtitleText.Text = "Check out what they're doing.";

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };

        Loaded += (_, _) =>
        {
            ActiveToasts.Add(this);
            RepositionAllToasts();
            _autoCloseTimer.Start();
        };

        Closed += (_, _) =>
        {
            _autoCloseTimer.Stop();
            ActiveToasts.Remove(this);
            RepositionAllToasts();
        };
    }

    private static void RepositionAllToasts()
    {
        var workArea = SystemParameters.WorkArea;
        const double marginRight = 16;
        const double marginBottom = 16;
        const double gap = 10;

        double bottomY = workArea.Bottom - marginBottom;
        for (int i = ActiveToasts.Count - 1; i >= 0; i--)
        {
            var toast = ActiveToasts[i];
            toast.Left = workArea.Right - toast.Width - marginRight;
            toast.Top = bottomY - toast.Height;
            bottomY = toast.Top - gap;
        }
    }

    private void OnWindowMouseEnter(object sender, MouseEventArgs e) =>
        _autoCloseTimer.Stop();

    private void OnWindowMouseLeave(object sender, MouseEventArgs e) =>
        _autoCloseTimer.Start();

    private void OnBodyClick(object sender, MouseButtonEventArgs e)
    {
        _onBodyClicked?.Invoke();
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) =>
        Close();
}
