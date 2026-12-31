using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PCConnect.Companion.Services;

namespace PCConnect.Companion.Views;

public sealed class AlertReminderRowItem : INotifyPropertyChanged
{
    private string _key;
    private string _reminderId;
    private string _body;
    private TimeSpan? _snoozedFor;
    private DateTimeOffset? _snoozedAt;
    private TimeSpan _selectedSnooze;
    private readonly bool _use24HourClock;

    public AlertReminderRowItem(
        DueAlertItem source,
        bool use24HourClock,
        Brush foregroundBrush,
        Brush surfaceBrush,
        Brush borderBrush,
        Brush controlBorderBrush,
        TimeSpan? defaultSnooze = null)
    {
        _key = source.Key;
        _reminderId = source.ReminderId;
        _body = source.Body;
        _use24HourClock = use24HourClock;
        DueAt = source.DueAt;
        IsRecurring = source.IsRecurring;
        _snoozedFor = source.SnoozedFor;
        _snoozedAt = source.SnoozedAt;
        IsFromGoogleCalendar = source.IsFromGoogleCalendar;
        GoogleCalendarColorHex = source.GoogleCalendarColorHex;
        GoogleCalendarUrl = source.GoogleCalendarUrl;
        GoogleCalendarColorBrush = CreateEventColorBrush(source.GoogleCalendarColorHex);
        _selectedSnooze = source.SnoozedFor ?? defaultSnooze ?? TimeSpan.FromMinutes(10);
        FormattedSchedule = ReminderWindow.FormatDueSchedule(source.DueAt, use24HourClock);
        RowForegroundBrush = foregroundBrush;
        RowSurfaceBrush = surfaceBrush;
        RowBorderBrush = borderBrush;
        RowControlBorderBrush = controlBorderBrush;
    }

    private static Brush CreateEventColorBrush(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
            {
                var brush = new SolidColorBrush(c);
                brush.Freeze();
                return brush;
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // Fallback below.
        }

        var fallback = new SolidColorBrush(Color.FromRgb(0x42, 0x85, 0xF4));
        fallback.Freeze();
        return fallback;
    }

    public string Key => _key;
    public string ReminderId => _reminderId;
    public DateTimeOffset DueAt { get; }
    public bool IsRecurring { get; }
    public bool IsFromGoogleCalendar { get; }
    public string? GoogleCalendarColorHex { get; }
    public string? GoogleCalendarUrl { get; }
    public Brush GoogleCalendarColorBrush { get; }
    public Visibility GoogleCalendarVisibility => IsFromGoogleCalendar ? Visibility.Visible : Visibility.Collapsed;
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

    public DateTimeOffset? SnoozedAt
    {
        get => _snoozedAt;
        set
        {
            if (_snoozedAt == value) return;
            _snoozedAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SnoozedLabel));
        }
    }

    public Visibility RecurringVisibility => IsRecurring ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SnoozedVisibility => _snoozedFor.HasValue ? Visibility.Visible : Visibility.Collapsed;

    public string SnoozedLabel => _snoozedFor is { } d
        ? (_snoozedAt is { } sa
            ? $"Snoozed {ReminderSnoozeInfo.FormatTargetMoment(sa, _use24HourClock)} ({ReminderSnoozeInfo.FormatDuration(d)})"
            : $"Snoozed for {ReminderSnoozeInfo.FormatDuration(d)}")
        : string.Empty;

    public string SelectedSnoozeShortLabel =>
        $"Snooze {ReminderSnoozeInfo.FormatDuration(_selectedSnooze)}";

    public DueAlertItem ToDueAlertItem() =>
        new(Key, ReminderId, Body, DueAt, IsRecurring, SnoozedFor, SnoozedAt, IsFromGoogleCalendar, GoogleCalendarColorHex, GoogleCalendarUrl);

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
    private readonly Action<TimeSpan>? _onDefaultSnoozeChanged;
    private readonly Action? _onBeforeHide;
    private readonly string _pcName;
    private readonly bool _use24HourClock;

    private Brush _foregroundBrush = CreateFrozenBrush((Color)ColorConverter.ConvertFromString("#F8FAFC"));
    private Brush _rowSurfaceBrush = CreateFrozenBrush(Color.FromArgb(0x16, 0xF8, 0xFA, 0xFC));
    private Brush _rowBorderBrush = CreateFrozenBrush(Color.FromArgb(0x2E, 0xF8, 0xFA, 0xFC));
    private Brush _rowControlBorderBrush = CreateFrozenBrush(Color.FromArgb(0x52, 0xF8, 0xFA, 0xFC));

    private TimeSpan _defaultSnooze = TimeSpan.FromMinutes(10);
    private TimeSpan _selectedSnooze = TimeSpan.FromMinutes(10);
    private TimeSpan _selectedBatchSnooze = TimeSpan.FromMinutes(10);
    private bool _isBatchMode;
    private bool _isClosing;
    private bool _isClosed;
    private bool _inBoundsSync;
    private Win32Rect? _appliedMonitorRect;
    private ScrollViewer? _batchScrollViewer;
    private ScrollViewer? _smoothScrollViewer;
    private double _smoothCurrentOffset;
    private double _smoothTargetOffset;
    private double _smoothLastAppliedOffset;
    private bool _isSmoothScrollHooked;
    private long _lastRenderTimestamp;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(string hex) =>
        CreateFrozenBrush((Color)ColorConverter.ConvertFromString(hex));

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
        bool use24HourClock = true,
        Action? onBeforeHide = null,
        TimeSpan? defaultSnooze = null,
        Action<TimeSpan>? onDefaultSnoozeChanged = null)
    {
        InitializeComponent();

        _pcName = pcName;
        _use24HourClock = use24HourClock;
        _onCompleteOne = onCompleteOne;
        _onCompleteAll = onCompleteAll;
        _onSnoozeOne = onSnoozeOne;
        _onSnoozeAll = onSnoozeAll;
        _onBeforeHide = onBeforeHide;
        _onDefaultSnoozeChanged = onDefaultSnoozeChanged;

        if (defaultSnooze is { TotalMinutes: >= 1 } configuredSnooze)
        {
            _defaultSnooze = configuredSnooze;
        }
        _selectedSnooze = _defaultSnooze;
        _selectedBatchSnooze = _defaultSnooze;
        var initialSnoozeLabel = ReminderSnoozeInfo.FormatDuration(_defaultSnooze);
        SnoozeDurationText.Text = initialSnoozeLabel;
        SnoozeAllDurationText.Text = initialSnoozeLabel;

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
            UnhookSmoothScroll();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };

        AddOrUpdateItems(initialItems);

        Loaded += (_, _) => ApplyFullScreenBounds(activate: true);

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

            var boundsChanged = _appliedMonitorRect is not { } applied ||
                applied.Left != rc.Left ||
                applied.Top != rc.Top ||
                applied.Right != rc.Right ||
                applied.Bottom != rc.Bottom;

            if (!boundsChanged)
            {
                if (hwnd != IntPtr.Zero)
                {
                    var flags = SwpNoMove | SwpNoSize | (activate ? SwpShowWindow : (SwpNoActivate | SwpNoOwnerZOrder));
                    SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, flags);
                    if (activate)
                    {
                        Activate();
                    }
                }
                return;
            }

            var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeftDip = transform.Transform(new Point(rc.Left, rc.Top));
            var bottomRightDip = transform.Transform(new Point(rc.Right, rc.Bottom));

            Left = topLeftDip.X;
            Top = topLeftDip.Y;
            Width = Math.Max(1, bottomRightDip.X - topLeftDip.X);
            Height = Math.Max(1, bottomRightDip.Y - topLeftDip.Y);
            _appliedMonitorRect = rc;

            if (hwnd != IntPtr.Zero)
            {
                var flags = activate ? SwpShowWindow : (SwpNoActivate | SwpNoOwnerZOrder);
                SetWindowPos(hwnd, HwndTopmost, rc.Left, rc.Top, pixelWidth, pixelHeight, flags);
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
                existing.SnoozedAt = item.SnoozedAt;
                continue;
            }

            var row = new AlertReminderRowItem(
                item,
                _use24HourClock,
                _foregroundBrush,
                _rowSurfaceBrush,
                _rowBorderBrush,
                _rowControlBorderBrush,
                _defaultSnooze);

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
            DismissAndClose();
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

            if (single.IsFromGoogleCalendar)
            {
                GoogleCalendarBadge.Visibility = Visibility.Visible;
                GoogleCalendarColorDot.Fill = single.GoogleCalendarColorBrush;
                SingleEventColorStripe.Background = single.GoogleCalendarColorBrush;
                SingleEventColorStripe.Visibility = Visibility.Visible;
                if (single.GoogleCalendarColorBrush is SolidColorBrush scb)
                {
                    GoogleCalendarBadge.BorderBrush = CreateFrozenBrush(Color.FromArgb(0x99, scb.Color.R, scb.Color.G, scb.Color.B));
                }
            }
            else
            {
                GoogleCalendarBadge.Visibility = Visibility.Collapsed;
                SingleEventColorStripe.Visibility = Visibility.Collapsed;
            }

            if (single.SnoozedFor is { } duration)
            {
                var formatted = ReminderSnoozeInfo.FormatDuration(duration);
                SnoozedBadge.Visibility = Visibility.Visible;
                if (single.SnoozedAt is { } sa)
                {
                    var snoozedWhen = ReminderSnoozeInfo.FormatTargetMoment(sa, _use24HourClock);
                    SnoozedBadgeText.Text = $"Snoozed {snoozedWhen} ({formatted})";
                    TimeText.Text = $"Due {single.FormattedSchedule} · Snoozed {snoozedWhen} for {formatted}";
                }
                else
                {
                    SnoozedBadgeText.Text = $"Snoozed for {formatted}";
                    TimeText.Text = $"{single.FormattedSchedule} · Snoozed for {formatted}";
                }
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
            GoogleCalendarBadge.Visibility = Visibility.Collapsed;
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
        TryApplyColor(background, color =>
        {
            var bg = CreateFrozenBrush(color);
            Card.Background = bg;
            CardShadow.Background = bg;
        });
        TryApplyColor(foreground, color =>
        {
            var fg = CreateFrozenBrush(color);
            _foregroundBrush = fg;
            _rowSurfaceBrush = CreateFrozenBrush(Color.FromArgb(0x14, color.R, color.G, color.B));
            _rowBorderBrush = CreateFrozenBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));
            _rowControlBorderBrush = CreateFrozenBrush(Color.FromArgb(0x52, color.R, color.G, color.B));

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
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // Keep the default rather than failing to show the reminder at all.
        }
    }

    private ScrollViewer? GetBatchScrollViewer()
    {
        if (_batchScrollViewer is not null)
        {
            return _batchScrollViewer;
        }

        _batchScrollViewer = FindVisualDescendant<ScrollViewer>(BatchItemsControl);
        return _batchScrollViewer;
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0)
        {
            return;
        }

        var activeScroller = _isBatchMode ? GetBatchScrollViewer() : BodyScrollViewer;
        if (activeScroller is null || activeScroller.Visibility != Visibility.Visible || activeScroller.ScrollableHeight <= 0.5)
        {
            return;
        }

        var notches = (double)e.Delta / Mouse.MouseWheelDeltaForOneLine;
        var step = 64.0 * notches;

        if (!ReferenceEquals(_smoothScrollViewer, activeScroller) || !_isSmoothScrollHooked)
        {
            _smoothScrollViewer = activeScroller;
            _smoothCurrentOffset = activeScroller.VerticalOffset;
            _smoothTargetOffset = activeScroller.VerticalOffset;
            _smoothLastAppliedOffset = activeScroller.VerticalOffset;
        }

        _smoothTargetOffset = Math.Clamp(_smoothTargetOffset - step, 0.0, activeScroller.ScrollableHeight);

        if (!_isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = true;
            _lastRenderTimestamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnSmoothScrollFrame;
        }

        e.Handled = true;
    }

    private void OnSmoothScrollFrame(object? sender, EventArgs e)
    {
        var sv = _smoothScrollViewer;
        if (sv is null || _isClosingOrClosedCheck() || !sv.IsVisible || Math.Abs(sv.VerticalOffset - _smoothLastAppliedOffset) > 1.5)
        {
            UnhookSmoothScroll();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _lastRenderTimestamp) / (double)Stopwatch.Frequency;
        _lastRenderTimestamp = now;

        var dt = Math.Clamp(elapsed, 0.001, 0.05);
        var alpha = 1.0 - Math.Exp(-18.0 * dt);

        _smoothTargetOffset = Math.Clamp(_smoothTargetOffset, 0.0, sv.ScrollableHeight);
        _smoothCurrentOffset += (_smoothTargetOffset - _smoothCurrentOffset) * alpha;

        if (Math.Abs(_smoothTargetOffset - _smoothCurrentOffset) < 0.35)
        {
            _smoothLastAppliedOffset = _smoothTargetOffset;
            sv.ScrollToVerticalOffset(_smoothTargetOffset);
            UnhookSmoothScroll();
            return;
        }

        _smoothLastAppliedOffset = _smoothCurrentOffset;
        sv.ScrollToVerticalOffset(_smoothCurrentOffset);
    }

    private bool _isClosingOrClosedCheck() => _isClosing || _isClosed;

    private void UnhookSmoothScroll()
    {
        _smoothScrollViewer = null;
        if (_isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = false;
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
        }
    }

    private void DismissAndClose(Action? postCloseAction = null)
    {
        if (_isClosing) return;
        _isClosing = true;

        _onBeforeHide?.Invoke();
        Hide();
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosed)
            {
                Close();
            }

            postCloseAction?.Invoke();
        }, DispatcherPriority.Background);
    }

    private static void FireAndForget(Func<Task>? action)
    {
        if (action is null)
        {
            return;
        }

        var task = action();
        if (!task.IsCompletedSuccessfully)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    // ── Single-Reminder Actions (hide overlay immediately before running work) ──

    private void OnCompleted(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || _isClosing) return;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        _items.Clear();
        DismissAndClose(() => FireAndForget(() => _onCompleteOne?.Invoke(single) ?? Task.CompletedTask));
    }

    private void OnSnoozeDefault(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0 || _isClosing) return;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        var duration = _selectedSnooze;
        _items.Clear();
        DismissAndClose(() => _onSnoozeOne?.Invoke(single, duration));
    }

    private string FormatSnoozeOptionLabel(string durationLabel, TimeSpan duration) =>
        $"{durationLabel}  ({ReminderSnoozeInfo.FormatTargetMoment(DateTimeOffset.Now + duration, _use24HourClock)})";

    private void RefreshContextMenuHeaders(ContextMenu menu)
    {
        var specs = new (string Label, TimeSpan Duration)[]
        {
            ("10 mins", TimeSpan.FromMinutes(10)),
            ("30 mins", TimeSpan.FromMinutes(30)),
            ("1 hour", TimeSpan.FromHours(1)),
            ("1 day", TimeSpan.FromDays(1)),
            ("1 week", TimeSpan.FromDays(7)),
        };

        for (var i = 0; i < menu.Items.Count && i < specs.Length; i++)
        {
            if (menu.Items[i] is MenuItem mi)
            {
                mi.Header = FormatSnoozeOptionLabel(specs[i].Label, specs[i].Duration);
            }
        }
    }

    private void OnSnoozeDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeContextMenu != null)
        {
            RefreshContextMenuHeaders(SnoozeContextMenu);
            SnoozeContextMenu.PlacementTarget = SnoozeDropdownButton;
            SnoozeContextMenu.Placement = PlacementMode.Bottom;
            SnoozeContextMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnSnooze10m(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromMinutes(10), "10 mins");
    private void OnSnooze30m(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromMinutes(30), "30 mins");
    private void OnSnooze1h(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromHours(1), "1 hour");
    private void OnSnooze1d(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromDays(1), "1 day");
    private void OnSnooze1w(object sender, RoutedEventArgs e) => SnoozeSingle(TimeSpan.FromDays(7), "1 week");

    private void SnoozeSingle(TimeSpan duration, string label)
    {
        if (_items.Count == 0 || _isClosing) return;
        _selectedSnooze = duration;
        _defaultSnooze = duration;
        _onDefaultSnoozeChanged?.Invoke(duration);
        SnoozeDurationText.Text = label;
        CompletedButton.IsEnabled = false;
        SnoozeButton.IsEnabled = false;
        SnoozeDropdownButton.IsEnabled = false;

        var single = _items[0].ToDueAlertItem();
        _items.Clear();
        DismissAndClose(() => _onSnoozeOne?.Invoke(single, duration));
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
        DismissAndClose(() => FireAndForget(() => _onCompleteAll?.Invoke(snapshot) ?? Task.CompletedTask));
    }

    private void OnSnoozeAllDefault(object sender, RoutedEventArgs e) =>
        SnoozeAllWith(_selectedBatchSnooze);

    private void OnSnoozeAllDropdownClick(object sender, RoutedEventArgs e)
    {
        if (SnoozeAllContextMenu != null)
        {
            RefreshContextMenuHeaders(SnoozeAllContextMenu);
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

    private void OnSnoozeAll1d(object sender, RoutedEventArgs e)
    {
        _selectedBatchSnooze = TimeSpan.FromDays(1);
        SnoozeAllDurationText.Text = "1 day";
        SnoozeAllWith(_selectedBatchSnooze);
    }

    private void OnSnoozeAll1w(object sender, RoutedEventArgs e)
    {
        _selectedBatchSnooze = TimeSpan.FromDays(7);
        SnoozeAllDurationText.Text = "1 week";
        SnoozeAllWith(_selectedBatchSnooze);
    }

    private void SnoozeAllWith(TimeSpan duration)
    {
        if (_items.Count == 0 || _isClosing) return;
        _defaultSnooze = duration;
        _onDefaultSnoozeChanged?.Invoke(duration);
        CompleteAllButton.IsEnabled = false;
        SnoozeAllButton.IsEnabled = false;
        SnoozeAllDropdownButton.IsEnabled = false;

        var snapshot = _items.Select(i => i.ToDueAlertItem()).ToList();
        _items.Clear();
        DismissAndClose(() => _onSnoozeAll?.Invoke(snapshot, duration));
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
            DismissAndClose(() => FireAndForget(() => _onCompleteOne?.Invoke(alert) ?? Task.CompletedTask));
            return;
        }

        RefreshModeLayout(promotedToBatch: false);
        _ = Dispatcher.InvokeAsync(
            () => FireAndForget(() => _onCompleteOne?.Invoke(alert) ?? Task.CompletedTask),
            DispatcherPriority.Background);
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
            Background = CreateFrozenBrush("#1E293B"),
            Foreground = CreateFrozenBrush("#F8FAFC"),
            BorderBrush = CreateFrozenBrush("#334155"),
            BorderThickness = new Thickness(1)
        };

        var itemStyle = TryFindResource("AlertSnoozeMenuItemStyle") as Style;
        void AddOption(string label, TimeSpan duration)
        {
            var mi = new MenuItem { Header = FormatSnoozeOptionLabel(label, duration), Style = itemStyle };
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
        AddOption("1 day", TimeSpan.FromDays(1));
        AddOption("1 week", TimeSpan.FromDays(7));

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void SnoozeRowItem(AlertReminderRowItem row, TimeSpan duration)
    {
        _defaultSnooze = duration;
        _onDefaultSnoozeChanged?.Invoke(duration);
        var alert = row.ToDueAlertItem();
        _items.Remove(row);

        if (_items.Count == 0)
        {
            DismissAndClose(() => _onSnoozeOne?.Invoke(alert, duration));
            return;
        }

        RefreshModeLayout(promotedToBatch: false);
        _ = Dispatcher.InvokeAsync(
            () => _onSnoozeOne?.Invoke(alert, duration),
            DispatcherPriority.Background);
    }

    // ── Win32 Monitor & Topmost Full-Screen Bounds ───────────────────────────

    private const uint MonitorDefaultToPrimary = 0x00000001;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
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
