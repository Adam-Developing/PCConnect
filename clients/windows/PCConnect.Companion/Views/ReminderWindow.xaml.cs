using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PCConnect.Companion.Services;

namespace PCConnect.Companion.Views;

public partial class ReminderWindow : Window
{
    private readonly Func<Task>? _onDone;
    private readonly Action<TimeSpan>? _onSnooze;
    private TimeSpan _selectedSnooze = TimeSpan.FromMinutes(10);
    private bool _isClosing;

    public ReminderWindow(
        string body,
        DateTimeOffset dueAt,
        string background,
        string foreground,
        string pcName,
        Func<Task>? onDone = null,
        Action<TimeSpan>? onSnooze = null,
        TimeSpan? snoozedFor = null,
        bool use24HourClock = true)
    {
        InitializeComponent();

        _onDone = onDone;
        _onSnooze = onSnooze;

        BodyText.Text = body;
        EyebrowText.Text = $"REMINDER · {pcName.ToUpperInvariant()}";

        var timeStr = TimeFormatting.FormatTime(dueAt, use24HourClock);

        if (snoozedFor is { } duration)
        {
            var formatted = Services.ReminderSnoozeInfo.FormatDuration(duration);
            SnoozedBadge.Visibility = Visibility.Visible;
            SnoozedBadgeText.Text = $"Snoozed for {formatted}";
            TimeText.Text = $"{Describe(dueAt)} at {timeStr} · Snoozed for {formatted}";
            _selectedSnooze = duration;
            SnoozeDurationText.Text = formatted;
        }
        else
        {
            SnoozedBadge.Visibility = Visibility.Collapsed;
            TimeText.Text = $"{Describe(dueAt)} at {timeStr}";
        }

        // The v1 client let people pick the reminder colours to cope with eye
        // strain. That setting survives the rewrite; it was a real accessibility
        // affordance, not decoration.
        TryApply(background, brush => Card.Background = brush);
        TryApply(foreground, brush =>
        {
            BodyText.Foreground = brush;
            TimeText.Foreground = brush;
            HintText.Foreground = brush;
            SnoozeBorder.BorderBrush = brush;
            SnoozeButton.Foreground = brush;
            SnoozeDropdownButton.Foreground = brush;
        });

        Loaded += (_, _) =>
        {
            var fadeAnimation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            RootGrid.BeginAnimation(UIElement.OpacityProperty, fadeAnimation);

            var scaleAnimation = new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
            CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
        };

        // Escape marks the reminder as completed.
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!_isClosing && CompletedButton.IsEnabled)
                {
                    OnCompleted(this, new RoutedEventArgs());
                }
            }
        };

        PreviewMouseWheel += (_, e) =>
        {
            if (e.Handled || e.Delta == 0 || BodyScrollViewer.ScrollableHeight <= 0.5)
            {
                return;
            }

            var notches = (double)e.Delta / Mouse.MouseWheelDeltaForOneLine;
            var target = Math.Clamp(BodyScrollViewer.VerticalOffset - (48.0 * notches), 0.0, BodyScrollViewer.ScrollableHeight);
            BodyScrollViewer.ScrollToVerticalOffset(target);
            e.Handled = true;
        };
    }

    private static string Describe(DateTimeOffset dueAt)
    {
        var day = DateOnly.FromDateTime(dueAt.ToLocalTime().Date);
        var today = DateOnly.FromDateTime(DateTime.Today);

        return day == today ? "Today"
            : day == today.AddDays(1) ? "Tomorrow"
            : dueAt.ToLocalTime().ToString("dddd d MMMM", CultureInfo.CurrentCulture);
    }

    private static void TryApply(string colour, Action<Brush> apply)
    {
        try
        {
            if (ColorConverter.ConvertFromString(colour) is Color parsed)
            {
                apply(new SolidColorBrush(parsed));
            }
        }
        catch (FormatException)
        {
            // Keep the default rather than failing to show the reminder at all.
        }
    }

    private void AnimateAndClose(Action? afterClosed = null)
    {
        if (_isClosing) return;
        _isClosing = true;

        var fadeAnimation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var scaleAnimation = new DoubleAnimation(1.0, 0.95, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeAnimation.Completed += (_, _) =>
        {
            afterClosed?.Invoke();
            Close();
        };

        RootGrid.BeginAnimation(UIElement.OpacityProperty, fadeAnimation);
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
    }

    private void OnCompleted(object sender, RoutedEventArgs e)
    {
        CompletedButton.IsEnabled = false;
        AnimateAndClose(() =>
        {
            if (_onDone is not null)
            {
                _ = _onDone();
            }
        });
    }

    private void OnSnoozeDefault(object sender, RoutedEventArgs e)
    {
        AnimateAndClose(() => _onSnooze?.Invoke(_selectedSnooze));
    }

    private void OnSnoozeDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeContextMenu != null)
        {
            SnoozeContextMenu.PlacementTarget = SnoozeDropdownButton;
            SnoozeContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            SnoozeContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSnooze10m(object sender, RoutedEventArgs e)
    {
        _selectedSnooze = TimeSpan.FromMinutes(10);
        SnoozeDurationText.Text = "10 mins";
        AnimateAndClose(() => _onSnooze?.Invoke(_selectedSnooze));
    }

    private void OnSnooze30m(object sender, RoutedEventArgs e)
    {
        _selectedSnooze = TimeSpan.FromMinutes(30);
        SnoozeDurationText.Text = "30 mins";
        AnimateAndClose(() => _onSnooze?.Invoke(_selectedSnooze));
    }

    private void OnSnooze1h(object sender, RoutedEventArgs e)
    {
        _selectedSnooze = TimeSpan.FromHours(1);
        SnoozeDurationText.Text = "1 hour";
        AnimateAndClose(() => _onSnooze?.Invoke(_selectedSnooze));
    }

    /// <summary>
    /// Closes this window without completing or snoozing the reminder (used when
    /// upgrading a single due popup to the batched missed-reminders screen).
    /// </summary>
    public void CloseSilently()
    {
        if (_isClosing) return;
        _isClosing = true;
        Close();
    }
}
