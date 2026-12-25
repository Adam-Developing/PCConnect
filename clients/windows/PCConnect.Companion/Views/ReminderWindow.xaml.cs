using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using PCConnect.Companion.Services;

namespace PCConnect.Companion.Views;

public sealed class AlertReminderRowItem : INotifyPropertyChanged
{
    private string _key;
    private string _reminderId;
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
        _key = source.Key;
        _reminderId = source.ReminderId;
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

    public string Key => _key;
    public string ReminderId => _reminderId;
    public DateTimeOffset DueAt { get; }
    public bool IsRecurring { get; }
    public string FormattedSchedule { get; }

    public Brush RowForegroundBrush { get; }
    public Brush RowSurfaceBrush { get; }
    public Brush RowBorderBrush { get; }
    public Brush RowControlBorderBrush { get; }

    public void RemapId(string newReminderId, string newKey)
    {
        _reminderId = newReminderId;
        _key = newKey;
    }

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
    private bool _inBoundsSync;

    public bool IsClosing => _isClosing;
    public bool IsClosed => _isClosed;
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

        // Pre-handle initial bounds before SourceInitialized sizes the HWND to
        // the exact physical monitor rectangle (rcMonitor).
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        ApplyThemeColours(background, foreground);

        BatchItemsControl.ItemsSource = _items;

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        StateChanged += OnWindowStateChanged;
        Closed += (_, _) =>
        {
            _isClosed = true;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };

        AddOrUpdateItems(initialItems);

        Loaded += (_, _) =>
        {
            ApplyFullScreenBounds(activate: true);

            var fadeAnimation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            RootGrid.BeginAnimation(UIElement.OpacityProperty, fadeAnimation);

            var scaleAnimation = new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            scaleAnimation.Completed += (_, _) =>
            {
                if (!_isClosing)
                {
                    // Detach active animation clocks so text and controls render crisp
                    RootGrid.BeginAnimation(UIElement.OpacityProperty, null);
                    CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    RootGrid.Opacity = 1.0;
                    CardScale.ScaleX = 1.0;
                    CardScale.ScaleY = 1.0;
                }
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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyFullScreenBounds(activate: false);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyFullScreenBounds(activate: false);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsClosingOrClosed)
            {
                ApplyFullScreenBounds(activate: false);
            }
        });
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_inBoundsSync || IsClosingOrClosed)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            _inBoundsSync = true;
            try
            {
                WindowState = WindowState.Normal;
            }
            finally
            {
                _inBoundsSync = false;
            }

            ApplyFullScreenBounds(activate: false);
        }
    }

    /// <summary>
    /// Sizes and positions this layered borderless window to cover 100% of the
    /// active monitor's physical bounds (<c>rcMonitor</c>, edge-to-edge including
    /// the taskbar) under PerMonitorV2 high-DPI scaling, and asserts topmost Z-order.
    /// </summary>
    public void ApplyFullScreenBounds(bool activate = false)
    {
        if (_inBoundsSync || _isClosed)
        {
            return;
        }

        _inBoundsSync = true;
        try
        {
            if (WindowState != WindowState.Normal)
            {
                WindowState = WindowState.Normal;
            }

            var hMonitor = ResolveTargetMonitor();
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (hMonitor == IntPtr.Zero || !GetMonitorInfoW(hMonitor, ref info))
            {
                Left = 0;
                Top = 0;
                Width = SystemParameters.PrimaryScreenWidth;
                Height = SystemParameters.PrimaryScreenHeight;
                return;
            }

            var rc = info.RcMonitor;
            var pixelWidth = Math.Max(1, rc.Right - rc.Left);
            var pixelHeight = Math.Max(1, rc.Bottom - rc.Top);
            var hwnd = new WindowInteropHelper(this).Handle;

            if (hwnd != IntPtr.Zero)
            {
                var flags = activate ? SwpShowWindow : (SwpNoActivate | SwpNoOwnerZOrder);
                SetWindowPos(hwnd, HwndTopmost, rc.Left, rc.Top, pixelWidth, pixelHeight, flags);
            }

            var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeftDip = transform.Transform(new Point(rc.Left, rc.Top));
            var bottomRightDip = transform.Transform(new Point(rc.Right, rc.Bottom));

            Left = topLeftDip.X;
            Top = topLeftDip.Y;
            Width = Math.Max(1, bottomRightDip.X - topLeftDip.X);
            Height = Math.Max(1, bottomRightDip.Y - topLeftDip.Y);

            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, HwndTopmost, rc.Left, rc.Top, pixelWidth, pixelHeight, SwpNoActivate | SwpNoOwnerZOrder);
                if (activate)
                {
                    Activate();
                }
            }
        }
        finally
        {
            _inBoundsSync = false;
        }
    }

    private static IntPtr ResolveTargetMonitor()
    {
        if (Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault() is { IsVisible: true } mainWin)
        {
            var mainHwnd = new WindowInteropHelper(mainWin).Handle;
            if (mainHwnd != IntPtr.Zero)
            {
                var fromMain = MonitorFromWindow(mainHwnd, MonitorDefaultToNearest);
                if (fromMain != IntPtr.Zero)
                {
                    return fromMain;
                }
            }
        }

        if (GetCursorPos(out var cursor))
        {
            var fromCursor = MonitorFromPoint(cursor, MonitorDefaultToPrimary);
            if (fromCursor != IntPtr.Zero)
            {
                return fromCursor;
            }
        }

        return MonitorFromPoint(default, MonitorDefaultToPrimary);
    }

    public void AddOrUpdateItems(IReadOnlyList<DueAlertItem> incoming)
    {
        if (incoming.Count == 0 || IsClosingOrClosed)
        {
            return;
        }

        var wasBatchMode = _isBatchMode;
        var addedAny = false;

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
            addedAny = true;
        }

        if (_items.Count >= 2)
        {
            _isBatchMode = true;
        }

        RefreshModeLayout(promotedToBatch: !wasBatchMode && _isBatchMode && IsLoaded);

        if (addedAny && IsLoaded)
        {
            ApplyFullScreenBounds(activate: false);
        }
    }

    public void RemapReminderId(string oldReminderId, string newReminderId)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        foreach (var row in _items)
        {
            if (string.Equals(row.ReminderId, oldReminderId, StringComparison.OrdinalIgnoreCase))
            {
                row.RemapId(newReminderId, ReminderSnoozeService.OccurrenceKey(newReminderId, row.DueAt));
            }
        }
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

        RefreshModeLayout(promotedToBatch: false);
    }

    private void RefreshModeLayout(bool promotedToBatch = false)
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

            if (promotedToBatch)
            {
                var fadeIn = new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                fadeIn.Completed += (_, _) =>
                {
                    BatchModePanel.BeginAnimation(UIElement.OpacityProperty, null);
                    BatchModePanel.Opacity = 1.0;
                };
                BatchModePanel.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            }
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

    private void AnimateAndClose()
    {
        if (_isClosing) return;
        _isClosing = true;

        var fadeAnimation = new DoubleAnimation(RootGrid.Opacity, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var scaleAnimation = new DoubleAnimation(CardScale.ScaleX, 0.96, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeAnimation.Completed += (_, _) => Close();

        RootGrid.BeginAnimation(UIElement.OpacityProperty, fadeAnimation);
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
    }

    // ── Single-Reminder Actions (execute state updates immediately on click) ──

    private void OnCompleted(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || _isClosing) return;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        _items.Clear();
        if (_onCompleteOne is not null)
        {
            _ = _onCompleteOne(single);
        }

        AnimateAndClose();
    }

    private void OnSnoozeDefault(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || _isClosing) return;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        _items.Clear();
        _onSnoozeOne?.Invoke(single, _selectedSnooze);
        AnimateAndClose();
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
        if (_items.Count == 0 || _isClosing) return;
        _selectedSnooze = duration;
        SnoozeDurationText.Text = label;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        _items.Clear();
        _onSnoozeOne?.Invoke(single, duration);
        AnimateAndClose();
    }

    // ── Multi-Reminder Bulk Actions ──────────────────────────────────────────

    private void OnCompleteAll(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || _isClosing) return;
        CompleteAllButton.IsEnabled = false;
        SnoozeAllButton.IsEnabled = false;
        SnoozeAllDropdownButton.IsEnabled = false;

        var snapshot = _items.Select(i => i.ToDueAlertItem()).ToList();
        _items.Clear();
        if (_onCompleteAll is not null)
        {
            _ = _onCompleteAll(snapshot);
        }

        AnimateAndClose();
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
        if (_items.Count == 0 || _isClosing) return;
        CompleteAllButton.IsEnabled = false;
        SnoozeAllButton.IsEnabled = false;
        SnoozeAllDropdownButton.IsEnabled = false;

        var snapshot = _items.Select(i => i.ToDueAlertItem()).ToList();
        _items.Clear();
        _onSnoozeAll?.Invoke(snapshot, duration);
        AnimateAndClose();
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

        if (_onCompleteOne is not null)
        {
            _ = _onCompleteOne(alert);
        }

        if (_items.Count == 0)
        {
            AnimateAndClose();
            return;
        }

        RefreshModeLayout(promotedToBatch: false);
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
        _onSnoozeOne?.Invoke(alert, duration);

        if (_items.Count == 0)
        {
            AnimateAndClose();
            return;
        }

        RefreshModeLayout(promotedToBatch: false);
    }

    // ── Win32 Monitor & Topmost Full-Screen Bounds ───────────────────────────

    private const uint MonitorDefaultToPrimary = 0x00000001;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly IntPtr HwndTopmost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public Win32Rect RcMonitor;
        public Win32Rect RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Win32Point pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
