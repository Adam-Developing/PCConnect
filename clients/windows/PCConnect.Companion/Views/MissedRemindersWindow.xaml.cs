using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PCConnect.Companion.Services;

namespace PCConnect.Companion.Views;

public sealed class MissedReminderItem : INotifyPropertyChanged
{
    private TimeSpan _selectedSnooze = TimeSpan.FromMinutes(10);

    public required string ReminderId { get; init; }
    public required string Body { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public required bool IsRecurring { get; init; }
    public required string ScheduleText { get; init; }
    public TimeSpan? SnoozedFor { get; init; }
    public required Brush ForegroundBrush { get; init; }
    public required Brush RowBackground { get; init; }
    public required Brush RowBorder { get; init; }

    public string SnoozedBadgeText => SnoozedFor is { } d
        ? $"Snoozed for {ReminderSnoozeInfo.FormatDuration(d)}"
        : string.Empty;

    public bool HasSnoozedBadge => SnoozedFor.HasValue;
    public Visibility SnoozedVisibility => HasSnoozedBadge ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RecurringVisibility => IsRecurring ? Visibility.Visible : Visibility.Collapsed;

    public TimeSpan SelectedSnooze
    {
        get => _selectedSnooze;
        set
        {
            if (_selectedSnooze != value)
            {
                _selectedSnooze = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SnoozeLabel));
            }
        }
    }

    public string SnoozeLabel => SelectedSnooze.TotalMinutes < 60
        ? $"{(int)Math.Round(SelectedSnooze.TotalMinutes)}m"
        : $"{(int)Math.Round(SelectedSnooze.TotalHours)}h";

    public string OccurrenceKey => $"{ReminderId}@{DueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class MissedRemindersWindow : Window
{
    private readonly string _pcName;
    private readonly bool _use24HourClock;
    private readonly Func<IReadOnlyList<MissedReminderItem>, Task> _onCompleteAll;
    private readonly Action<IReadOnlyList<MissedReminderItem>, TimeSpan> _onSnoozeAll;
    private readonly Func<MissedReminderItem, Task> _onCompleteOne;
    private readonly Action<MissedReminderItem, TimeSpan> _onSnoozeOne;

    private readonly Brush _foregroundBrush;
    private readonly Brush _rowBackground;
    private readonly Brush _rowBorder;

    private TimeSpan _selectedBulkSnooze = TimeSpan.FromMinutes(10);
    private bool _isClosing;

    public ObservableCollection<MissedReminderItem> Items { get; } = new();

    public MissedRemindersWindow(
        IEnumerable<DueReminderCandidate> candidates,
        string background,
        string foreground,
        string pcName,
        bool use24HourClock,
        Func<IReadOnlyList<MissedReminderItem>, Task> onCompleteAll,
        Action<IReadOnlyList<MissedReminderItem>, TimeSpan> onSnoozeAll,
        Func<MissedReminderItem, Task> onCompleteOne,
        Action<MissedReminderItem, TimeSpan> onSnoozeOne)
    {
        InitializeComponent();

        _pcName = pcName;
        _use24HourClock = use24HourClock;
        _onCompleteAll = onCompleteAll;
        _onSnoozeAll = onSnoozeAll;
        _onCompleteOne = onCompleteOne;
        _onSnoozeOne = onSnoozeOne;

        var fgColor = ParseColor(foreground) ?? Color.FromRgb(0xF8, 0xFA, 0xFC);
        _foregroundBrush = new SolidColorBrush(fgColor);
        _rowBackground = new SolidColorBrush(Color.FromArgb(18, fgColor.R, fgColor.G, fgColor.B));
        _rowBorder = new SolidColorBrush(Color.FromArgb(46, fgColor.R, fgColor.G, fgColor.B));

        TryApply(background, brush => Card.Background = brush);
        SubtitleText.Foreground = _foregroundBrush;
        SnoozeAllBorder.BorderBrush = _rowBorder;
        SnoozeAllButton.Foreground = _foregroundBrush;
        SnoozeAllDropdownButton.Foreground = _foregroundBrush;

        RemindersList.ItemsSource = Items;

        foreach (var candidate in candidates.OrderBy(static c => c.DueAt))
        {
            var item = CreateItem(candidate);
            if (!Items.Any(existing => string.Equals(existing.OccurrenceKey, item.OccurrenceKey, StringComparison.OrdinalIgnoreCase)))
            {
                Items.Add(item);
            }
        }

        UpdateHeader();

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

        PreviewMouseWheel += (_, e) =>
        {
            if (e.Handled || e.Delta == 0 || ItemsScrollViewer.ScrollableHeight <= 0.5)
            {
                return;
            }

            var notches = (double)e.Delta / Mouse.MouseWheelDeltaForOneLine;
            var target = Math.Clamp(ItemsScrollViewer.VerticalOffset - (48.0 * notches), 0.0, ItemsScrollViewer.ScrollableHeight);
            ItemsScrollViewer.ScrollToVerticalOffset(target);
            e.Handled = true;
        };
    }

    public bool AddItem(DueReminderCandidate candidate)
    {
        if (_isClosing)
        {
            return false;
        }

        var item = CreateItem(candidate);
        if (Items.Any(existing => string.Equals(existing.OccurrenceKey, item.OccurrenceKey, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        Items.Add(item);
        UpdateHeader();
        Topmost = true;
        Activate();
        return true;
    }

    private MissedReminderItem CreateItem(DueReminderCandidate candidate)
    {
        var timeStr = TimeFormatting.FormatTime(candidate.DueAt, _use24HourClock);
        var scheduleText = $"{DescribeDay(candidate.DueAt)} at {timeStr}";
        var item = new MissedReminderItem
        {
            ReminderId = candidate.ReminderId,
            Body = candidate.Body,
            DueAt = candidate.DueAt,
            IsRecurring = candidate.IsRecurring,
            ScheduleText = scheduleText,
            SnoozedFor = candidate.SnoozedFor,
            ForegroundBrush = _foregroundBrush,
            RowBackground = _rowBackground,
            RowBorder = _rowBorder,
        };

        if (candidate.SnoozedFor is { } snoozed)
        {
            item.SelectedSnooze = snoozed;
        }

        return item;
    }

    private void UpdateHeader()
    {
        var count = Items.Count;
        var hasPastMissed = Items.Any(i => i.DueAt < DateTimeOffset.UtcNow.AddMinutes(-5));
        EyebrowText.Text = hasPastMissed
            ? $"MISSED REMINDERS · {_pcName.ToUpperInvariant()}"
            : $"DUE REMINDERS · {_pcName.ToUpperInvariant()}";

        CountPillText.Text = count == 1 ? "1 reminder" : $"{count} reminders";
        SubtitleText.Text = hasPastMissed
            ? "These reminders were due while your PC was off or offline. Complete or snooze them below."
            : "These reminders came due together. Complete or snooze them below.";
    }

    private static string DescribeDay(DateTimeOffset dueAt)
    {
        var day = DateOnly.FromDateTime(dueAt.ToLocalTime().Date);
        var today = DateOnly.FromDateTime(DateTime.Today);

        return day == today ? "Today"
            : day == today.AddDays(-1) ? "Yesterday"
            : day == today.AddDays(1) ? "Tomorrow"
            : dueAt.ToLocalTime().ToString("dddd d MMMM", CultureInfo.CurrentCulture);
    }

    private static Color? ParseColor(string colour)
    {
        try
        {
            return ColorConverter.ConvertFromString(colour) as Color?;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static void TryApply(string colour, Action<Brush> apply)
    {
        if (ParseColor(colour) is { } parsed)
        {
            apply(new SolidColorBrush(parsed));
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

    private void OnCompleteAll(object sender, RoutedEventArgs e)
    {
        if (_isClosing) return;
        CompleteAllButton.IsEnabled = false;
        var snapshot = Items.ToList();
        AnimateAndClose(() =>
        {
            if (snapshot.Count > 0)
            {
                _ = _onCompleteAll(snapshot);
            }
        });
    }

    private void OnSnoozeAllDefault(object sender, RoutedEventArgs e) => SnoozeAll(_selectedBulkSnooze);

    private void OnSnoozeAllDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeAllContextMenu is not null)
        {
            SnoozeAllContextMenu.PlacementTarget = SnoozeAllDropdownButton;
            SnoozeAllContextMenu.Placement = PlacementMode.Bottom;
            SnoozeAllContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSnoozeAll10m(object sender, RoutedEventArgs e) => ApplyAndSnoozeAll(TimeSpan.FromMinutes(10), "10 mins");
    private void OnSnoozeAll30m(object sender, RoutedEventArgs e) => ApplyAndSnoozeAll(TimeSpan.FromMinutes(30), "30 mins");
    private void OnSnoozeAll1h(object sender, RoutedEventArgs e) => ApplyAndSnoozeAll(TimeSpan.FromHours(1), "1 hour");

    private void ApplyAndSnoozeAll(TimeSpan duration, string label)
    {
        _selectedBulkSnooze = duration;
        SnoozeAllDurationText.Text = label;
        SnoozeAll(duration);
    }

    private void SnoozeAll(TimeSpan duration)
    {
        if (_isClosing) return;
        var snapshot = Items.ToList();
        AnimateAndClose(() =>
        {
            if (snapshot.Count > 0)
            {
                _onSnoozeAll(snapshot, duration);
            }
        });
    }

    private void OnCompleteOne(object sender, RoutedEventArgs e)
    {
        if (_isClosing || sender is not FrameworkElement { Tag: MissedReminderItem item })
        {
            return;
        }

        Items.Remove(item);
        _ = _onCompleteOne(item);
        AfterSingleAction();
    }

    private void OnSnoozeOneDefault(object sender, RoutedEventArgs e)
    {
        if (_isClosing || sender is not FrameworkElement { Tag: MissedReminderItem item })
        {
            return;
        }

        Items.Remove(item);
        _onSnoozeOne(item, item.SelectedSnooze);
        AfterSingleAction();
    }

    private void OnSnoozeOneDropdownClick(object sender, RoutedEventArgs e)
    {
        if (_isClosing || sender is not Button { Tag: MissedReminderItem item } btn)
        {
            return;
        }

        var menu = BuildItemSnoozeMenu(item);
        menu.PlacementTarget = btn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private ContextMenu BuildItemSnoozeMenu(MissedReminderItem item)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
            BorderThickness = new Thickness(1),
        };

        void AddOption(string header, TimeSpan duration)
        {
            var option = new MenuItem
            {
                Header = header,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                Background = Brushes.Transparent,
                FontSize = 13,
                Padding = new Thickness(12, 8, 12, 8),
                Cursor = Cursors.Hand,
            };
            option.Click += (_, _) =>
            {
                if (_isClosing) return;
                item.SelectedSnooze = duration;
                Items.Remove(item);
                _onSnoozeOne(item, duration);
                AfterSingleAction();
            };
            menu.Items.Add(option);
        }

        AddOption("10 mins", TimeSpan.FromMinutes(10));
        AddOption("30 mins", TimeSpan.FromMinutes(30));
        AddOption("1 hour", TimeSpan.FromHours(1));
        return menu;
    }

    private void AfterSingleAction()
    {
        if (Items.Count == 0)
        {
            AnimateAndClose();
        }
        else
        {
            UpdateHeader();
        }
    }
}
