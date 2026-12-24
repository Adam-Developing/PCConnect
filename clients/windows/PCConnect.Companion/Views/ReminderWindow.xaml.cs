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

public sealed class AlertReminderRowItem : INotifyPropertyChanged
{
    private string _body;
    private TimeSpan? _snoozedFor;
    private TimeSpan _selectedSnooze;

    public AlertReminderRowItem(
        DueAlertItem source,
        bool use24HourClock,
        Brush foregroundBrush,
        Brush surfaceBrush,
        Brush borderBrush,
        Brush controlBorderBrush)
    {
        Key = source.Key;
        ReminderId = source.ReminderId;
        _body = source.Body;
        DueAt = source.DueAt;
        IsRecurring = source.IsRecurring;
        _snoozedFor = source.SnoozedFor;
        _selectedSnooze = source.SnoozedFor ?? TimeSpan.FromMinutes(10);
        FormattedSchedule = ReminderWindow.FormatDueSchedule(source.DueAt, use24HourClock);
        RowForegroundBrush = foregroundBrush;
        RowSurfaceBrush = surfaceBrush;
        RowBorderBrush = borderBrush;
        RowControlBorderBrush = controlBorderBrush;
    }

    public string Key { get; }
    public string ReminderId { get; }
    public DateTimeOffset DueAt { get; }
    public bool IsRecurring { get; }
    public string FormattedSchedule { get; }

    public Brush RowForegroundBrush { get; }
    public Brush RowSurfaceBrush { get; }
    public Brush RowBorderBrush { get; }
    public Brush RowControlBorderBrush { get; }

    public string Body
    {
        get => _body;
        set
        {
            if (_body == value) return;
            _body = value;
            OnPropertyChanged();
        }
    }

    public TimeSpan? SnoozedFor
    {
        get => _snoozedFor;
        set
        {
            if (_snoozedFor == value) return;
            _snoozedFor = value;
            if (value is { } d)
            {
                _selectedSnooze = d;
                OnPropertyChanged(nameof(SelectedSnoozeShortLabel));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(SnoozedVisibility));
            OnPropertyChanged(nameof(SnoozedLabel));
        }
    }

    public TimeSpan SelectedSnooze
    {
        get => _selectedSnooze;
        set
        {
            if (_selectedSnooze == value) return;
            _selectedSnooze = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedSnoozeShortLabel));
        }
    }

    public Visibility RecurringVisibility => IsRecurring ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SnoozedVisibility => _snoozedFor.HasValue ? Visibility.Visible : Visibility.Collapsed;

    public string SnoozedLabel => _snoozedFor is { } d
        ? $"Snoozed {ReminderSnoozeInfo.FormatDuration(d)}"
        : string.Empty;

    public string SelectedSnoozeShortLabel => _selectedSnooze.TotalMinutes < 60
        ? $"Snooze {(int)Math.Round(_selectedSnooze.TotalMinutes)}m"
        : $"Snooze {(int)Math.Round(_selectedSnooze.TotalHours)}h";

    public DueAlertItem ToDueAlertItem() =>
        new(Key, ReminderId, Body, DueAt, IsRecurring, SnoozedFor);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class ReminderWindow : Window
{
    private readonly ObservableCollection<AlertReminderRowItem> _items = [];
    private readonly Func<DueAlertItem, Task>? _onCompleteOne;
    private readonly Func<IReadOnlyList<DueAlertItem>, Task>? _onCompleteAll;
    private readonly Action<DueAlertItem, TimeSpan>? _onSnoozeOne;
    private readonly Action<IReadOnlyList<DueAlertItem>, TimeSpan>? _onSnoozeAll;
    private readonly string _pcName;
    private readonly bool _use24HourClock;

    private Brush _foregroundBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F8FAFC"));
    private Brush _rowSurfaceBrush = new SolidColorBrush(Color.FromArgb(0x16, 0xF8, 0xFA, 0xFC));
    private Brush _rowBorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xF8, 0xFA, 0xFC));
    private Brush _rowControlBorderBrush = new SolidColorBrush(Color.FromArgb(0x52, 0xF8, 0xFA, 0xFC));

    private TimeSpan _selectedSnooze = TimeSpan.FromMinutes(10);
    private TimeSpan _selectedBatchSnooze = TimeSpan.FromMinutes(10);
    private bool _isBatchMode;
    private bool _isClosing;
    private bool _isClosed;

    public bool IsClosingOrClosed => _isClosing || _isClosed;

    public IReadOnlyList<DueAlertItem> ActiveItems =>
        _items.Select(i => i.ToDueAlertItem()).ToList();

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
        : this(
            [new DueAlertItem(ReminderSnoozeService.OccurrenceKey("single", dueAt), "single", body, dueAt, false, snoozedFor)],
            background,
            foreground,
            pcName,
            onCompleteOne: _ => onDone is not null ? onDone() : Task.CompletedTask,
            onCompleteAll: _ => onDone is not null ? onDone() : Task.CompletedTask,
            onSnoozeOne: (_, d) => onSnooze?.Invoke(d),
            onSnoozeAll: (_, d) => onSnooze?.Invoke(d),
            use24HourClock: use24HourClock)
    {
    }

    public ReminderWindow(
        IReadOnlyList<DueAlertItem> initialItems,
        string background,
        string foreground,
        string pcName,
        Func<DueAlertItem, Task>? onCompleteOne = null,
        Func<IReadOnlyList<DueAlertItem>, Task>? onCompleteAll = null,
        Action<DueAlertItem, TimeSpan>? onSnoozeOne = null,
        Action<IReadOnlyList<DueAlertItem>, TimeSpan>? onSnoozeAll = null,
        bool use24HourClock = true)
    {
        InitializeComponent();

        _pcName = pcName;
        _use24HourClock = use24HourClock;
        _onCompleteOne = onCompleteOne;
        _onCompleteAll = onCompleteAll;
        _onSnoozeOne = onSnoozeOne;
        _onSnoozeAll = onSnoozeAll;

        ApplyThemeColours(background, foreground);

        BatchItemsControl.ItemsSource = _items;
        Closed += (_, _) => _isClosed = true;

        AddOrUpdateItems(initialItems);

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

        // Escape marks a single reminder as completed; disabled in Multi-Reminder
        // List Mode so an accidental Esc never marks multiple missed tasks done.
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!_isBatchMode && !_isClosing && CompletedButton.IsEnabled)
                {
                    OnCompleted(this, new RoutedEventArgs());
                }
            }
        };

        PreviewMouseWheel += OnWindowPreviewMouseWheel;
    }

    public void AddOrUpdateItems(IReadOnlyList<DueAlertItem> incoming)
    {
        if (incoming.Count == 0 || IsClosingOrClosed)
        {
            return;
        }

        foreach (var item in incoming)
        {
            var existing = _items.FirstOrDefault(x => string.Equals(x.Key, item.Key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Body = item.Body;
                existing.SnoozedFor = item.SnoozedFor;
                continue;
            }

            var row = new AlertReminderRowItem(
                item,
                _use24HourClock,
                _foregroundBrush,
                _rowSurfaceBrush,
                _rowBorderBrush,
                _rowControlBorderBrush);

            var insertAt = 0;
            while (insertAt < _items.Count && _items[insertAt].DueAt <= row.DueAt)
            {
                insertAt++;
            }

            _items.Insert(insertAt, row);
        }

        if (_items.Count >= 2)
        {
            _isBatchMode = true;
        }

        RefreshModeLayout();
    }

    public void RemoveItemExternally(string occurrenceKey)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        var match = _items.FirstOrDefault(x => string.Equals(x.Key, occurrenceKey, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        _items.Remove(match);
        if (_items.Count == 0)
        {
            AnimateAndClose();
            return;
        }

        RefreshModeLayout();
    }

    private void RefreshModeLayout()
    {
        if (_items.Count == 0)
        {
            return;
        }

        var upperPc = _pcName.ToUpperInvariant();

        if (!_isBatchMode && _items.Count == 1)
        {
            var single = _items[0];
            SingleModePanel.Visibility = Visibility.Visible;
            BatchModePanel.Visibility = Visibility.Collapsed;
            CountBadge.Visibility = Visibility.Collapsed;
            HintText.Visibility = Visibility.Visible;
            EyebrowText.Text = $"REMINDER · {upperPc}";
            BodyText.Text = single.Body;

            if (single.SnoozedFor is { } duration)
            {
                var formatted = ReminderSnoozeInfo.FormatDuration(duration);
                SnoozedBadge.Visibility = Visibility.Visible;
                SnoozedBadgeText.Text = $"Snoozed for {formatted}";
                TimeText.Text = $"{single.FormattedSchedule} · Snoozed for {formatted}";
                _selectedSnooze = duration;
                SnoozeDurationText.Text = formatted;
            }
            else
            {
                SnoozedBadge.Visibility = Visibility.Collapsed;
                TimeText.Text = single.FormattedSchedule;
            }
        }
        else
        {
            SingleModePanel.Visibility = Visibility.Collapsed;
            BatchModePanel.Visibility = Visibility.Visible;
            SnoozedBadge.Visibility = Visibility.Collapsed;
            HintText.Visibility = Visibility.Collapsed;
            CountBadge.Visibility = Visibility.Visible;

            var count = _items.Count;
            EyebrowText.Text = $"REMINDERS · {upperPc}";
            CountBadgeText.Text = $"{count} due";
            BatchTitleText.Text = count == 1
                ? "1 reminder remaining"
                : $"You have {count} due reminders";
        }
    }

    private void ApplyThemeColours(string background, string foreground)
    {
        TryApplyColor(background, color => Card.Background = new SolidColorBrush(color));
        TryApplyColor(foreground, color =>
        {
            var fg = new SolidColorBrush(color);
            _foregroundBrush = fg;
            _rowSurfaceBrush = new SolidColorBrush(Color.FromArgb(0x14, color.R, color.G, color.B));
            _rowBorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));
            _rowControlBorderBrush = new SolidColorBrush(Color.FromArgb(0x52, color.R, color.G, color.B));

            BodyText.Foreground = fg;
            TimeText.Foreground = fg;
            HintText.Foreground = fg;
            SnoozeBorder.BorderBrush = _rowControlBorderBrush;
            SnoozeButton.Foreground = fg;
            SnoozeDropdownButton.Foreground = fg;

            BatchTitleText.Foreground = fg;
            BatchSubtitleText.Foreground = fg;
            SnoozeAllBorder.BorderBrush = _rowControlBorderBrush;
            SnoozeAllButton.Foreground = fg;
            SnoozeAllDropdownButton.Foreground = fg;
        });
    }

    internal static string FormatDueSchedule(DateTimeOffset dueAt, bool use24HourClock)
    {
        var timeStr = TimeFormatting.FormatTime(dueAt, use24HourClock);
        return $"{DescribeDay(dueAt)} at {timeStr}";
    }

    private static string DescribeDay(DateTimeOffset dueAt)
    {
        var local = dueAt.ToLocalTime();
        var day = DateOnly.FromDateTime(local.Date);
        var today = DateOnly.FromDateTime(DateTime.Today);

        return day == today ? "Today"
            : day == today.AddDays(-1) ? "Yesterday"
            : day == today.AddDays(1) ? "Tomorrow"
            : local.ToString("ddd d MMM", CultureInfo.CurrentCulture);
    }

    private static void TryApplyColor(string colour, Action<Color> apply)
    {
        try
        {
            if (ColorConverter.ConvertFromString(colour) is Color parsed)
            {
                apply(parsed);
            }
        }
        catch (FormatException)
        {
            // Keep the default rather than failing to show the reminder at all.
        }
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0)
        {
            return;
        }

        var activeScroller = _isBatchMode ? BatchListScrollViewer : BodyScrollViewer;
        if (activeScroller.Visibility != Visibility.Visible || activeScroller.ScrollableHeight <= 0.5)
        {
            return;
        }

        var notches = (double)e.Delta / Mouse.MouseWheelDeltaForOneLine;
        var target = Math.Clamp(activeScroller.VerticalOffset - (48.0 * notches), 0.0, activeScroller.ScrollableHeight);
        activeScroller.ScrollToVerticalOffset(target);
        e.Handled = true;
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

    // ── Single-Reminder Actions ──────────────────────────────────────────────

    private void OnCompleted(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        CompletedButton.IsEnabled = false;
        var single = _items[0].ToDueAlertItem();
        AnimateAndClose(() =>
        {
            if (_onCompleteOne is not null)
            {
                _ = _onCompleteOne(single);
            }
        });
    }

    private void OnSnoozeDefault(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var single = _items[0].ToDueAlertItem();
        AnimateAndClose(() => _onSnoozeOne?.Invoke(single, _selectedSnooze));
    }

    private void OnSnoozeDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeContextMenu != null)
        {
            SnoozeContextMenu.PlacementTarget = SnoozeDropdownButton;
            SnoozeContextMenu.Placement = PlacementMode.Bottom;
            SnoozeContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSnooze10m(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromMinutes(10), "10 mins");
    private void OnSnooze30m(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromMinutes(30), "30 mins");
    private void OnSnooze1h(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromHours(1), "1 hour");

    private void SnoozeSingle(TimeSpan duration, string label)
    {
        if (_items.Count == 0) return;
        _selectedSnooze = duration;
        SnoozeDurationText.Text = label;
        var single = _items[0].ToDueAlertItem();
        AnimateAndClose(() => _onSnoozeOne?.Invoke(single, duration));
    }

    // ── Multi-Reminder Bulk Actions ──────────────────────────────────────────

    private void OnCompleteAll(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        CompleteAllButton.IsEnabled = false;
        SnoozeAllButton.IsEnabled = false;
        SnoozeAllDropdownButton.IsEnabled = false;

        var snapshot = _items.Select(i => i.ToDueAlertItem()).ToList();
        AnimateAndClose(() =>
        {
            if (_onCompleteAll is not null)
            {
                _ = _onCompleteAll(snapshot);
            }
        });
    }

    private void OnSnoozeAllDefault(object sender, RoutedEventArgs e) =>
        SnoozeAllWith(_selectedBatchSnooze);

    private void OnSnoozeAllDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeAllContextMenu != null)
        {
            SnoozeAllContextMenu.PlacementTarget = SnoozeAllDropdownButton;
            SnoozeAllContextMenu.Placement = PlacementMode.Bottom;
            SnoozeAllContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSnoozeAll10m(object sender, RoutedEventArgs e)
    {
        _selectedBatchSnooze = TimeSpan.FromMinutes(10);
        SnoozeAllDurationText.Text = "10 mins";
        SnoozeAllWith(_selectedBatchSnooze);
    }

    private void OnSnoozeAll30m(object sender, RoutedEventArgs e)
    {
        _selectedBatchSnooze = TimeSpan.FromMinutes(30);
        SnoozeAllDurationText.Text = "30 mins";
        SnoozeAllWith(_selectedBatchSnooze);
    }

    private void OnSnoozeAll1h(object sender, RoutedEventArgs e)
    {
        _selectedBatchSnooze = TimeSpan.FromHours(1);
        SnoozeAllDurationText.Text = "1 hour";
        SnoozeAllWith(_selectedBatchSnooze);
    }

    private void SnoozeAllWith(TimeSpan duration)
    {
        if (_items.Count == 0) return;
        CompleteAllButton.IsEnabled = false;
        SnoozeAllButton.IsEnabled = false;
        SnoozeAllDropdownButton.IsEnabled = false;

        var snapshot = _items.Select(i => i.ToDueAlertItem()).ToList();
        AnimateAndClose(() => _onSnoozeAll?.Invoke(snapshot, duration));
    }

    // ── Multi-Reminder Per-Row Actions ───────────────────────────────────────

    private void OnCompleteRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AlertReminderRowItem row || _isClosing)
        {
            return;
        }

        var alert = row.ToDueAlertItem();
        _items.Remove(row);

        if (_items.Count == 0)
        {
            AnimateAndClose(() =>
            {
                if (_onCompleteOne is not null)
                {
                    _ = _onCompleteOne(alert);
                }
            });
            return;
        }

        RefreshModeLayout();
        if (_onCompleteOne is not null)
        {
            _ = _onCompleteOne(alert);
        }
    }

    private void OnSnoozeRowDefaultClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AlertReminderRowItem row || _isClosing)
        {
            return;
        }

        SnoozeRowItem(row, row.SelectedSnooze);
    }

    private void OnSnoozeRowDropdownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AlertReminderRowItem row || _isClosing)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F8FAFC")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
            BorderThickness = new Thickness(1)
        };

        var itemStyle = TryFindResource("AlertSnoozeMenuItemStyle") as Style;
        void AddOption(string label, TimeSpan duration)
        {
            var mi = new MenuItem { Header = label, Style = itemStyle };
            mi.Click += (_, _) =>
            {
                row.SelectedSnooze = duration;
                SnoozeRowItem(row, duration);
            };
            menu.Items.Add(mi);
        }

        AddOption("10 mins", TimeSpan.FromMinutes(10));
        AddOption("30 mins", TimeSpan.FromMinutes(30));
        AddOption("1 hour", TimeSpan.FromHours(1));

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void SnoozeRowItem(AlertReminderRowItem row, TimeSpan duration)
    {
        var alert = row.ToDueAlertItem();
        _items.Remove(row);

        if (_items.Count == 0)
        {
            AnimateAndClose(() => _onSnoozeOne?.Invoke(alert, duration));
            return;
        }

        RefreshModeLayout();
        _onSnoozeOne?.Invoke(alert, duration);
    }
}
