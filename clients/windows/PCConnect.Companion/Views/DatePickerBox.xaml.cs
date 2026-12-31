using System.Globalization;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PCConnect.Companion.Views;

public partial class DatePickerBox : UserControl
{
    public static readonly DependencyProperty SelectedDateProperty =
        DependencyProperty.Register(
            nameof(SelectedDate),
            typeof(DateTime?),
            typeof(DatePickerBox),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedDateChanged));

    private DateTime? _date;
    private bool _isUpdatingInternally;
    private bool _isSyncingPopup;
    private TextBox? _lastFocusedField;
    private TextBox[] _orderedSegments = [];
    private string _separator = "/";
    private DateTime _popupClosedAt = DateTime.MinValue;

    internal TextBox DayBox => DayInput;
    internal TextBox MonthBox => MonthInput;
    internal TextBox YearBox => YearInput;

    public DateTime? SelectedDate
    {
        get => (DateTime?)GetValue(SelectedDateProperty);
        set => SetValue(SelectedDateProperty, value);
    }

    public DatePickerBox()
    {
        if (Application.Current is null)
        {
            _ = PackUriHelper.UriSchemePack;
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PCConnect.Companion;component/Resources/Theme.xaml", UriKind.Absolute),
            });
        }

        InitializeComponent();
        ConfigureSegmentOrder();
        UpdateUiFromDate();

        Loaded += (_, _) =>
        {
            _date = SelectedDate?.Date;
            UpdateUiFromDate();
        };
    }

    private void ConfigureSegmentOrder()
    {
        var dtf = CultureInfo.CurrentCulture.DateTimeFormat;
        var sep = dtf.DateSeparator?.Trim();
        _separator = string.IsNullOrEmpty(sep) ? "/" : sep;
        Sep1.Text = _separator;
        Sep2.Text = _separator;

        var pattern = dtf.ShortDatePattern ?? "dd/MM/yyyy";
        var order = new List<TextBox>(3);
        var inQuote = false;

        foreach (var ch in pattern)
        {
            if (ch == '\'')
            {
                inQuote = !inQuote;
                continue;
            }
            if (inQuote) continue;

            TextBox? candidate = ch switch
            {
                'd' => DayInput,
                'M' => MonthInput,
                'y' => YearInput,
                _ => null,
            };

            if (candidate is not null && !order.Contains(candidate))
            {
                order.Add(candidate);
            }
        }

        if (!order.Contains(DayInput)) order.Add(DayInput);
        if (!order.Contains(MonthInput)) order.Add(MonthInput);
        if (!order.Contains(YearInput)) order.Add(YearInput);

        _orderedSegments = [.. order];
        _lastFocusedField = _orderedSegments[0];

        SegmentsPanel.Children.Clear();
        SegmentsPanel.Children.Add(_orderedSegments[0]);
        SegmentsPanel.Children.Add(Sep1);
        SegmentsPanel.Children.Add(_orderedSegments[1]);
        SegmentsPanel.Children.Add(Sep2);
        SegmentsPanel.Children.Add(_orderedSegments[2]);
    }

    private static void OnSelectedDateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DatePickerBox picker && !picker._isUpdatingInternally)
        {
            picker._date = (e.NewValue as DateTime?)?.Date;
            picker.UpdateUiFromDate();
        }
    }

    private void UpdateUiFromDate()
    {
        if (DayInput is null || MonthInput is null || YearInput is null)
        {
            return;
        }

        if (_date is { } d)
        {
            DayInput.Text = d.Day.ToString("00", CultureInfo.InvariantCulture);
            MonthInput.Text = d.Month.ToString("00", CultureInfo.InvariantCulture);
            YearInput.Text = d.Year.ToString("0000", CultureInfo.InvariantCulture);
        }
        else
        {
            DayInput.Text = string.Empty;
            MonthInput.Text = string.Empty;
            YearInput.Text = string.Empty;
        }
    }

    private void PushSelectedDateUpdate()
    {
        _isUpdatingInternally = true;
        try
        {
            SelectedDate = _date?.Date;
        }
        finally
        {
            _isUpdatingInternally = false;
        }
    }

    private DateTime EnsureBaseDate() => _date ?? DateTime.Today;

    private static DateTime SafeCreateDate(int year, int month, int day)
    {
        var y = Math.Clamp(year, 1, 9999);
        var m = Math.Clamp(month, 1, 12);
        var maxDay = DateTime.DaysInMonth(y, m);
        var d = Math.Clamp(day, 1, maxDay);
        return new DateTime(y, m, d);
    }

    private static int ExpandTwoDigitYear(int twoDigit)
    {
        var cal = CultureInfo.CurrentCulture.Calendar;
        return cal.ToFourDigitYear(Math.Clamp(twoDigit, 0, 99));
    }

    private void SyncTypedDay()
    {
        if (DayInput is null || string.IsNullOrWhiteSpace(DayInput.Text))
        {
            return;
        }

        if (int.TryParse(DayInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var dayVal) &&
            dayVal >= 1 && dayVal <= 31)
        {
            var baseDate = EnsureBaseDate();
            _date = SafeCreateDate(baseDate.Year, baseDate.Month, dayVal);
        }
    }

    private void SyncTypedMonth()
    {
        if (MonthInput is null || string.IsNullOrWhiteSpace(MonthInput.Text))
        {
            return;
        }

        if (int.TryParse(MonthInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var monthVal) &&
            monthVal >= 1 && monthVal <= 12)
        {
            var baseDate = EnsureBaseDate();
            _date = SafeCreateDate(baseDate.Year, monthVal, baseDate.Day);
        }
    }

    private void SyncTypedYear(bool expandTwoDigit)
    {
        if (YearInput is null || string.IsNullOrWhiteSpace(YearInput.Text))
        {
            return;
        }

        var raw = YearInput.Text.Trim();
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var yearVal))
        {
            return;
        }

        if (expandTwoDigit && raw.Length <= 2)
        {
            yearVal = ExpandTwoDigitYear(yearVal);
        }

        if (yearVal >= 1 && yearVal <= 9999)
        {
            var baseDate = EnsureBaseDate();
            _date = SafeCreateDate(yearVal, baseDate.Month, baseDate.Day);
        }
    }

    private void IncrementDay(int delta)
    {
        if (_date is null && string.IsNullOrWhiteSpace(DayInput.Text))
        {
            _date = DateTime.Today;
        }
        else
        {
            SyncTypedDay();
        }

        var baseDate = EnsureBaseDate();
        var daysInMonth = DateTime.DaysInMonth(baseDate.Year, baseDate.Month);
        var nextDay = ((baseDate.Day - 1 + delta) % daysInMonth + daysInMonth) % daysInMonth + 1;
        _date = new DateTime(baseDate.Year, baseDate.Month, nextDay);
        UpdateUiFromDate();
        PushSelectedDateUpdate();
        DayInput.SelectAll();
    }

    private void IncrementMonth(int delta)
    {
        if (_date is null && string.IsNullOrWhiteSpace(MonthInput.Text))
        {
            _date = DateTime.Today;
        }
        else
        {
            SyncTypedMonth();
        }

        var baseDate = EnsureBaseDate();
        var nextMonth = ((baseDate.Month - 1 + delta) % 12 + 12) % 12 + 1;
        _date = SafeCreateDate(baseDate.Year, nextMonth, baseDate.Day);
        UpdateUiFromDate();
        PushSelectedDateUpdate();
        MonthInput.SelectAll();
    }

    private void IncrementYear(int delta)
    {
        if (_date is null && string.IsNullOrWhiteSpace(YearInput.Text))
        {
            _date = DateTime.Today;
        }
        else
        {
            SyncTypedYear(expandTwoDigit: true);
        }

        var baseDate = EnsureBaseDate();
        var nextYear = Math.Clamp(baseDate.Year + delta, 1, 9999);
        _date = SafeCreateDate(nextYear, baseDate.Month, baseDate.Day);
        UpdateUiFromDate();
        PushSelectedDateUpdate();
        YearInput.SelectAll();
    }

    public void CommitPendingInput()
    {
        if (CalendarPopup.IsOpen)
        {
            CalendarPopup.IsOpen = false;
        }

        if (DayInput is null || MonthInput is null || YearInput is null)
        {
            return;
        }

        if (_date is null &&
            string.IsNullOrWhiteSpace(DayInput.Text) &&
            string.IsNullOrWhiteSpace(MonthInput.Text) &&
            string.IsNullOrWhiteSpace(YearInput.Text))
        {
            return;
        }

        // Year and month before day so leap-year and month-length clamping uses the updated values.
        SyncTypedYear(expandTwoDigit: true);
        SyncTypedMonth();
        SyncTypedDay();

        if (_date is not null)
        {
            UpdateUiFromDate();
            PushSelectedDateUpdate();
        }
    }

    private void CommitSegment(TextBox segment)
    {
        if (ReferenceEquals(segment, DayInput))
        {
            SyncTypedDay();
        }
        else if (ReferenceEquals(segment, MonthInput))
        {
            SyncTypedMonth();
        }
        else if (ReferenceEquals(segment, YearInput))
        {
            SyncTypedYear(expandTwoDigit: true);
        }

        if (_date is not null)
        {
            UpdateUiFromDate();
            PushSelectedDateUpdate();
        }
    }

    private void MoveSegment(TextBox current, int direction)
    {
        var index = Array.IndexOf(_orderedSegments, current);
        if (index < 0) return;

        var targetIndex = index + direction;
        if (targetIndex < 0 || targetIndex >= _orderedSegments.Length)
        {
            return;
        }

        CommitSegment(current);
        var target = _orderedSegments[targetIndex];
        target.Focus();
        target.SelectAll();
    }

    private void OnRootPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || CalendarPopup.IsOpen)
        {
            return;
        }

        if (e.Key == Key.F4 || (e.Key == Key.System && e.SystemKey == Key.Down && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)))
        {
            OpenCalendarPopup();
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Up or Key.Down))
        {
            return;
        }

        if (DayInput.IsKeyboardFocusWithin || MonthInput.IsKeyboardFocusWithin || YearInput.IsKeyboardFocusWithin)
        {
            return;
        }

        var target = _lastFocusedField ?? _orderedSegments[0];
        var delta = e.Key == Key.Up ? 1 : -1;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        target.Focus();
        if (ReferenceEquals(target, DayInput))
        {
            IncrementDay(shift ? delta * 7 : delta);
        }
        else if (ReferenceEquals(target, MonthInput))
        {
            IncrementMonth(delta);
        }
        else
        {
            IncrementYear(shift ? delta * 10 : delta);
        }

        e.Handled = true;
    }

    private void OnRootBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        var target = _orderedSegments[0];
        if (e.GetPosition(Sep2).X > Sep2.ActualWidth / 2.0)
        {
            target = _orderedSegments[2];
        }
        else if (e.GetPosition(Sep1).X > Sep1.ActualWidth / 2.0)
        {
            target = _orderedSegments[1];
        }

        target.Focus();
        target.SelectAll();
        e.Handled = true;
    }

    private void OnSegmentPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox box && !box.IsKeyboardFocusWithin)
        {
            box.Focus();
            box.SelectAll();
            e.Handled = true;
        }
    }

    private void OnSegmentGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            _lastFocusedField = box;
            box.SelectAll();
        }
    }

    private bool IsSeparatorText(string text) =>
        text is "/" or "-" or "." || string.Equals(text, _separator, StringComparison.Ordinal);

    // --- Day Field Handling ---

    private void OnDayLostFocus(object sender, RoutedEventArgs e) => CommitSegment(DayInput);

    private void OnDayPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsSeparatorText(e.Text))
        {
            MoveSegment(DayInput, 1);
            e.Handled = true;
            return;
        }

        if (e.Text.Length == 0 || !char.IsDigit(e.Text, 0))
        {
            e.Handled = true;
            return;
        }

        var nextText = GetProposedText(DayInput, e.Text);
        if (!int.TryParse(nextText, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
        {
            e.Handled = true;
            return;
        }

        if (val > 31 || (nextText.Length == 2 && val == 0))
        {
            e.Handled = true;
            return;
        }

        if (nextText.Length == 1 && val >= 4)
        {
            var baseDate = EnsureBaseDate();
            _date = SafeCreateDate(baseDate.Year, baseDate.Month, val);
            UpdateUiFromDate();
            PushSelectedDateUpdate();
            MoveSegment(DayInput, 1);
            e.Handled = true;
            return;
        }

        if (nextText.Length == 2)
        {
            DayInput.Text = nextText;
            CommitSegment(DayInput);
            MoveSegment(DayInput, 1);
            e.Handled = true;
        }
    }

    private void OnDayPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                IncrementDay(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 7 : 1);
                e.Handled = true;
                break;
            case Key.Down:
                IncrementDay(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -7 : -1);
                e.Handled = true;
                break;
            case Key.Left:
                MoveSegment(DayInput, -1);
                e.Handled = true;
                break;
            case Key.Right:
                MoveSegment(DayInput, 1);
                e.Handled = true;
                break;
            case Key.Back when string.IsNullOrEmpty(DayInput.Text) || DayInput.SelectionLength == DayInput.Text.Length:
                MoveSegment(DayInput, -1);
                e.Handled = true;
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
                CommitSegment(DayInput);
                e.Handled = true;
                break;
        }
    }

    private void OnDayMouseWheel(object sender, MouseWheelEventArgs e)
    {
        IncrementDay(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // --- Month Field Handling ---

    private void OnMonthLostFocus(object sender, RoutedEventArgs e) => CommitSegment(MonthInput);

    private void OnMonthPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsSeparatorText(e.Text))
        {
            MoveSegment(MonthInput, 1);
            e.Handled = true;
            return;
        }

        if (e.Text.Length == 0 || !char.IsDigit(e.Text, 0))
        {
            e.Handled = true;
            return;
        }

        var nextText = GetProposedText(MonthInput, e.Text);
        if (!int.TryParse(nextText, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
        {
            e.Handled = true;
            return;
        }

        if (val > 12 || (nextText.Length == 2 && val == 0))
        {
            e.Handled = true;
            return;
        }

        if (nextText.Length == 1 && val >= 2)
        {
            var baseDate = EnsureBaseDate();
            _date = SafeCreateDate(baseDate.Year, val, baseDate.Day);
            UpdateUiFromDate();
            PushSelectedDateUpdate();
            MoveSegment(MonthInput, 1);
            e.Handled = true;
            return;
        }

        if (nextText.Length == 2)
        {
            MonthInput.Text = nextText;
            CommitSegment(MonthInput);
            MoveSegment(MonthInput, 1);
            e.Handled = true;
        }
    }

    private void OnMonthPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                IncrementMonth(1);
                e.Handled = true;
                break;
            case Key.Down:
                IncrementMonth(-1);
                e.Handled = true;
                break;
            case Key.Left:
                MoveSegment(MonthInput, -1);
                e.Handled = true;
                break;
            case Key.Right:
                MoveSegment(MonthInput, 1);
                e.Handled = true;
                break;
            case Key.Back when string.IsNullOrEmpty(MonthInput.Text) || MonthInput.SelectionLength == MonthInput.Text.Length:
                MoveSegment(MonthInput, -1);
                e.Handled = true;
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
                CommitSegment(MonthInput);
                e.Handled = true;
                break;
        }
    }

    private void OnMonthMouseWheel(object sender, MouseWheelEventArgs e)
    {
        IncrementMonth(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // --- Year Field Handling ---

    private void OnYearLostFocus(object sender, RoutedEventArgs e) => CommitSegment(YearInput);

    private void OnYearPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (IsSeparatorText(e.Text))
        {
            MoveSegment(YearInput, 1);
            e.Handled = true;
            return;
        }

        if (e.Text.Length == 0 || !char.IsDigit(e.Text, 0))
        {
            e.Handled = true;
            return;
        }

        var nextText = GetProposedText(YearInput, e.Text);
        if (nextText.Length > 4 ||
            !int.TryParse(nextText, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
        {
            e.Handled = true;
            return;
        }

        if (nextText.Length == 4)
        {
            if (val < 1)
            {
                e.Handled = true;
                return;
            }

            YearInput.Text = nextText;
            CommitSegment(YearInput);
            if (Array.IndexOf(_orderedSegments, YearInput) < _orderedSegments.Length - 1)
            {
                MoveSegment(YearInput, 1);
            }
            else
            {
                YearInput.SelectAll();
            }
            e.Handled = true;
        }
    }

    private void OnYearPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                IncrementYear(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1);
                e.Handled = true;
                break;
            case Key.Down:
                IncrementYear(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -10 : -1);
                e.Handled = true;
                break;
            case Key.Left:
                MoveSegment(YearInput, -1);
                e.Handled = true;
                break;
            case Key.Right:
                MoveSegment(YearInput, 1);
                e.Handled = true;
                break;
            case Key.Back when string.IsNullOrEmpty(YearInput.Text) || YearInput.SelectionLength == YearInput.Text.Length:
                MoveSegment(YearInput, -1);
                e.Handled = true;
                break;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
                CommitSegment(YearInput);
                e.Handled = true;
                break;
        }
    }

    private void OnYearMouseWheel(object sender, MouseWheelEventArgs e)
    {
        IncrementYear(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // --- Calendar Popup Handling ---

    private void OnCalendarButtonClick(object sender, RoutedEventArgs e)
    {
        if (CalendarPopup.IsOpen)
        {
            CalendarPopup.IsOpen = false;
            return;
        }

        if ((DateTime.UtcNow - _popupClosedAt).TotalMilliseconds < 180)
        {
            return;
        }

        OpenCalendarPopup();
    }

    private void OpenCalendarPopup()
    {
        _isSyncingPopup = true;
        try
        {
            var display = _date ?? DateTime.Today;
            PopupCalendar.DisplayDate = display;
            PopupCalendar.SelectedDate = _date;
        }
        finally
        {
            _isSyncingPopup = false;
        }

        CalendarPopup.IsOpen = true;
        PopupCalendar.Focus();
    }

    private void OnCalendarPopupClosed(object? sender, EventArgs e)
    {
        _popupClosedAt = DateTime.UtcNow;
    }

    private void OnPopupCalendarSelectedDatesChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingPopup || !CalendarPopup.IsOpen)
        {
            return;
        }

        if (PopupCalendar.SelectedDate is { } picked)
        {
            _date = picked.Date;
            UpdateUiFromDate();
            PushSelectedDateUpdate();
            CalendarPopup.IsOpen = false;
            (_lastFocusedField ?? _orderedSegments[0]).Focus();
            Mouse.Capture(null);
        }
    }

    private void OnPopupCalendarPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CalendarPopup.IsOpen = false;
            (_lastFocusedField ?? _orderedSegments[0]).Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var picked = PopupCalendar.SelectedDate ?? PopupCalendar.DisplayDate;
            _date = picked.Date;
            UpdateUiFromDate();
            PushSelectedDateUpdate();
            CalendarPopup.IsOpen = false;
            (_lastFocusedField ?? _orderedSegments[0]).Focus();
        }
    }

    private static string GetProposedText(TextBox box, string newText)
    {
        var text = box.Text ?? string.Empty;
        var start = Math.Clamp(box.SelectionStart, 0, text.Length);
        var length = Math.Clamp(box.SelectionLength, 0, text.Length - start);
        return text.Remove(start, length).Insert(start, newText);
    }
}
