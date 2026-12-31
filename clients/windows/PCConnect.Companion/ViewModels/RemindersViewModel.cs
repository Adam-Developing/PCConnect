using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.ViewModels;

public enum RowsChangeKind
{
    PreserveScroll,
    ResetToTop,
    ToggleCompleted,
    PrependPast,
}

/// <summary>
/// Reminders: a month to pick from, the list for what is picked, and the form
/// that writes a new one.
/// </summary>
public partial class RemindersViewModel(
    PcConnectClient api,
    DevicesViewModel devices,
    ILogger<RemindersViewModel> logger,
    ReminderSnoozeService? snoozeService = null,
    CompanionSettings? settings = null,
    ReminderOfflineStore? offlineStore = null) : ObservableObject
{
    public bool Use24HourClock
    {
        get => settings?.Use24HourClock ?? true;
        set
        {
            if (settings is not null)
            {
                settings.Use24HourClock = value;
                OnPropertyChanged(nameof(Use24HourClock));
                OnPropertyChanged(nameof(ScheduleSummary));
            }
        }
    }
    private static readonly string[] DayInitials = ["M", "T", "W", "T", "F", "S", "S"];
    private bool _isSnoozeHooked;
    private bool _isSettingsHooked;
    private Task? _loadTask;
    private readonly Dictionary<(string ReminderId, long UtcMinute), ReminderOccurrenceResponse> _occurrences = new();
    private readonly HashSet<(string ReminderId, long UtcMinute)> _inFlightAlertCompletions = new();
    private readonly HashSet<(string ReminderId, long UtcMinute)> _inFlightOccurrenceDeletes = new();
    private readonly HashSet<string> _inFlightFullDeletes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlightCreates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reminderMutationLocks = new(StringComparer.Ordinal);

    private SemaphoreSlim GetReminderMutationLock(string reminderId) =>
        _reminderMutationLocks.GetOrAdd(reminderId, static _ => new SemaphoreSlim(1, 1));

    private async Task<string> ResolveTargetReminderIdAsync(string id)
    {
        if (ReminderOfflineStore.IsLocalId(id) && _inFlightCreates.TryGetValue(id, out var pendingCreate))
        {
            var resolved = await pendingCreate;
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }
        }

        return id;
    }

    private void ReconcileOptimisticCreate(string localId, ReminderResponse created)
    {
        RemapOccurrencesReminderId(localId, created.Id);

        var localIndex = FindItemIndex(localId);
        if (localIndex >= 0)
        {
            Items.RemoveAt(localIndex);
        }

        var existingCreatedIndex = FindItemIndex(created.Id);
        if (existingCreatedIndex >= 0)
        {
            Items.RemoveAt(existingCreatedIndex);
        }

        InsertSorted(created);
        RebuildCalendar();
        RebuildRows();
        OnPropertyChanged(nameof(IsEditingActiveRecurring));
        LocalIdMapped?.Invoke(localId, created);
    }

    public event Action? ItemsChanged;
    public event Action? OccurrencesChanged;
    public event Action<DateTimeOffset, DateTimeOffset>? SelectedRangeChanged;
    public event Action<string, ReminderResponse>? LocalIdMapped;
    public event Action? ManualRefreshRequested;
    public event Action? EditStarted;

    private DateOnly _viewMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private DispatcherTimer? _statusTimer;
    private double _remainingSeconds;
    private double _activeStatusDuration = TotalStatusDuration;
    private const double TotalStatusDuration = 5.0;
    private const double UndoStatusDuration = 7.0;
    private const double TimerIntervalMs = 50.0;
    private bool _isStatusTimerPaused;
    private Func<Task>? _undoAction;

    // ── the form ─────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    private string _newBody = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    [NotifyPropertyChangedFor(nameof(PickedDateLabel))]
    private DateTime _newDate = DateTime.Now.AddHours(1).Date;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    private string _newTime = DateTime.Now.AddHours(1).ToString("HH:00", CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    [NotifyPropertyChangedFor(nameof(IsRepeating))]
    [NotifyPropertyChangedFor(nameof(ShowDayBubbles))]
    [NotifyPropertyChangedFor(nameof(DateLabel))]
    private RepeatKind _repeat = RepeatKind.Once;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    private int _intervalWeeks = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    private DateTime? _until;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    [NotifyPropertyChangedFor(nameof(IsEndOnDate))]
    [NotifyPropertyChangedFor(nameof(IsEndAfterOccurrences))]
    private RepeatEndMode _endMode = RepeatEndMode.Never;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleSummary))]
    [NotifyPropertyChangedFor(nameof(OccurrenceUnitLabel))]
    private int _occurrenceCount = 5;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private double _statusProgress = 1.0;

    [ObservableProperty]
    private bool _canUndo;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormTitle))]
    [NotifyPropertyChangedFor(nameof(SaveButtonText))]
    [NotifyPropertyChangedFor(nameof(IsEditingActiveRecurring))]
    private bool _isEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingActiveRecurring))]
    private string? _editingReminderId;

    public string FormTitle => IsEditing ? "Edit reminder" : "New reminder";
    public string SaveButtonText => IsEditing ? "Save changes" : "Save reminder";

    public bool IsEditingActiveRecurring =>
        IsEditing &&
        !string.IsNullOrEmpty(EditingReminderId) &&
        Items.FirstOrDefault(r => string.Equals(r.Id, EditingReminderId, StringComparison.Ordinal)) is { } edited &&
        !string.IsNullOrWhiteSpace(edited.Rrule) &&
        !HasRecurringSeriesEnded(edited);

    /// <summary>
    /// Whether the server understands a reminder that names its PCs. The picker
    /// only appears when it does: one that the server ignored would be worse
    /// than none at all.
    /// </summary>
    [ObservableProperty]
    private bool _isTargetable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOnChosenPcs))]
    private bool _showOnAllPcs = true;

    // ── the list and the calendar ────────────────────────────────────────────

    public const int PageSize = 20;

    private int _pastLoadedCount = PageSize;
    private int _futureLoadedCount = PageSize;
    private int _firstActiveNonRecurringIndex;
    private int _visibleNonRecurringStartIndex;
    private int _visibleNonRecurringEndExclusive;

    private readonly HashSet<DateOnly> _selectedDays = [];
    private readonly List<ReminderRow> _allRows = [];
    private readonly List<ReminderRow> _allNonRecurringRows = [];
    private readonly List<ReminderRow> _allRecurringRows = [];
    private readonly HashSet<string> _checkedRowKeys = new(StringComparer.Ordinal);
    private string? _checkedAnchorKey;
    private DateOnly? _selectionAnchor;
    private DateOnly? _dragAnchor;
    private DateOnly? _dragEnd;
    private HashSet<DateOnly> _rangeBase = [];

    public event Action? RowsReset;
    public event Action<RowsChangeKind>? BeforeRowsChanged;
    public event Action<RowsChangeKind>? AfterRowsChanged;

    [ObservableProperty]
    private string _listTitle = "All events";

    [ObservableProperty]
    private string _listSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    [NotifyPropertyChangedFor(nameof(EmptyRowsMessage))]
    private string _searchQuery = string.Empty;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public string EmptyRowsMessage => HasSearchQuery
        ? $"No reminders match \"{SearchQuery.Trim()}\"."
        : (HasSelection ? "Nothing on these days." : "No reminders to show.");

    partial void OnSearchQueryChanged(string value)
    {
        _pastLoadedCount = PageSize;
        _futureLoadedCount = PageSize;
        RebuildRows(RowsChangeKind.ResetToTop);
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    public bool ShowCompletedReminders
    {
        get => _showCompletedRemindersField;
        set
        {
            if (_showCompletedRemindersField == value)
            {
                return;
            }

            _showCompletedRemindersField = value;
            NotifyShowCompletedChanged();
        }
    }
    private bool _showCompletedRemindersField;

    private void NotifyShowCompletedChanged()
    {
        _pastLoadedCount = PageSize;
        OnPropertyChanged(nameof(ShowCompletedReminders));
        OnPropertyChanged(nameof(CompletedRemindersButtonText));
        OnPropertyChanged(nameof(ShowPastReminders));
        OnPropertyChanged(nameof(PastRemindersButtonText));
        NotifySelectionToolbarChanged();
        RebuildRows(RowsChangeKind.ToggleCompleted);
    }

    [ObservableProperty]
    private bool _hasCompletedReminders;

    public string CompletedRemindersButtonText => ShowCompletedReminders ? "Hide completed" : "Show completed";

    public bool ShowPastReminders
    {
        get => ShowCompletedReminders;
        set => ShowCompletedReminders = value;
    }

    public bool HasPastReminders => HasCompletedReminders;

    public string PastRemindersButtonText => CompletedRemindersButtonText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDaysView))]
    [NotifyPropertyChangedFor(nameof(IsMonthsView))]
    [NotifyPropertyChangedFor(nameof(IsYearsView))]
    [NotifyPropertyChangedFor(nameof(IsMonthYearPickerOpen))]
    [NotifyPropertyChangedFor(nameof(CalendarHeaderTitle))]
    [NotifyPropertyChangedFor(nameof(CalendarHeaderHasChevron))]
    private CalendarViewMode _viewMode = CalendarViewMode.Days;

    public bool IsDaysView => ViewMode == CalendarViewMode.Days;
    public bool IsMonthsView => ViewMode == CalendarViewMode.Months;
    public bool IsYearsView => ViewMode == CalendarViewMode.Years;

    public bool IsMonthYearPickerOpen
    {
        get => ViewMode != CalendarViewMode.Days;
        set => ViewMode = value ? CalendarViewMode.Months : CalendarViewMode.Days;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalendarHeaderTitle))]
    private int _pickerYear = DateTime.Today.Year;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalendarHeaderTitle))]
    private int _decadeStart = (DateTime.Today.Year / 12) * 12;

    public string CalendarHeaderTitle => ViewMode switch
    {
        CalendarViewMode.Days => MonthTitle,
        CalendarViewMode.Months => PickerYear.ToString(CultureInfo.CurrentCulture),
        CalendarViewMode.Years => $"{DecadeStart} – {DecadeStart + 11}",
        _ => MonthTitle
    };

    public bool CalendarHeaderHasChevron => ViewMode != CalendarViewMode.Years;

    public ObservableCollection<YearOption> YearOptions { get; } = [];

    public ObservableCollection<MonthOption> MonthOptions { get; } = new(
        Enumerable.Range(1, 12).Select(m => new MonthOption
        {
            MonthNumber = m,
            ShortName = new DateTime(2026, m, 1).ToString("MMM", CultureInfo.CurrentCulture),
            FullName = new DateTime(2026, m, 1).ToString("MMMM", CultureInfo.CurrentCulture),
        }));

    public ObservableCollection<ReminderResponse> Items { get; } = [];

    public ObservableCollection<ReminderRow> Rows { get; } = [];

    public ObservableCollection<ReminderRow> NonRecurringRows { get; } = [];

    public ObservableCollection<ReminderRow> RecurringRows { get; } = [];

    public ObservableCollection<DayCell> Days { get; } = [];

    public IReadOnlyList<RepeatOption> RepeatOptions { get; } =
    [
        new(RepeatKind.Once, "Does not repeat"),
        new(RepeatKind.Hourly, "Hourly"),
        new(RepeatKind.Daily, "Daily"),
        new(RepeatKind.Weekly, "Weekly"),
        new(RepeatKind.Monthly, "Monthly"),
        new(RepeatKind.Yearly, "Yearly"),
    ];

    public ObservableCollection<DayToggle> RepeatDays { get; } = [];

    /// <summary>Additional times, each of which becomes its own series.</summary>
    public ObservableCollection<ExtraTimeItem> ExtraTimes { get; } = [];

    public bool HasExtraTimes => ExtraTimes.Count > 0;

    /// <summary>The PCs on the account, each with whether this reminder names it.</summary>
    public ObservableCollection<TargetToggle> Targets { get; } = [];

    public ObservableCollection<IntervalOption> IntervalChoiceItems { get; } = new(
        new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 14, 21, 30 }.Select(v =>
        {
            var opt = new IntervalOption { Value = v };
            opt.RefreshLabel(RepeatKind.Once);
            return opt;
        }));

    public IReadOnlyList<EndModeOption> EndModeOptions { get; } =
    [
        new(RepeatEndMode.Never, "Never"),
        new(RepeatEndMode.OnDate, "On date"),
        new(RepeatEndMode.AfterOccurrences, "After"),
    ];

    public ObservableCollection<int> OccurrenceCountOptions { get; } =
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 15, 20, 25, 30, 50];

    public bool IsEndOnDate => EndMode == RepeatEndMode.OnDate;
    public bool IsEndAfterOccurrences => EndMode == RepeatEndMode.AfterOccurrences;
    public string OccurrenceUnitLabel => OccurrenceCount == 1 ? "time" : "times";

    public bool IsRepeating => Repeat != RepeatKind.Once;
    public bool ShowDayBubbles => Repeat == RepeatKind.Weekly;

    public bool HasSelection => _selectedDays.Count > 0;

    public bool HasMorePastRows => _visibleNonRecurringStartIndex > 0;

    public bool HasMoreRows => _visibleNonRecurringEndExclusive < _allNonRecurringRows.Count;

    public bool IsCurrentMonth => _viewMonth.Year == DateTime.Today.Year && _viewMonth.Month == DateTime.Today.Month;

    public bool NoRows => Rows.Count == 0;

    public int CheckedRowsCount => _checkedRowKeys.Count;

    public bool HasCheckedRows => _checkedRowKeys.Count > 0;

    public bool AllVisibleRowsChecked =>
        _allRows.Count > 0 &&
        _checkedRowKeys.Count >= _allRows.Count &&
        _allRows.All(r => _checkedRowKeys.Contains(r.SelectionKey));

    public bool SomeButNotAllVisibleRowsChecked =>
        _checkedRowKeys.Count > 0 && !AllVisibleRowsChecked;

    public string CheckedSummaryText =>
        _checkedRowKeys.Count == 1 ? "1 selected" : $"{_checkedRowKeys.Count} selected";

    public string SelectAllLabelText =>
        HasCheckedRows ? CheckedSummaryText : "Select all";

    public string BulkDeleteButtonText =>
        $"Delete ({_checkedRowKeys.Count})";

    public string SelectAllToolTip =>
        AllVisibleRowsChecked ? "Clear selection" : "Select all visible reminders";

    [ObservableProperty]
    private bool _hasRecurringReminders;

    [ObservableProperty]
    private bool _hasNonRecurringReminders;

    public bool ShowRecurringSection => RecurringRows.Count > 0;

    public bool ShowNonRecurringHeader => RecurringRows.Count > 0 && NonRecurringRows.Count > 0;

    public string NonRecurringSectionTitle => HasSelection ? "One-time" : "One-time reminders";

    public string RecurringSectionTitle => "Recurring";

    public string NonRecurringCountText => NonRecurringRows.Count == 1 ? "1 reminder" : $"{NonRecurringRows.Count} reminders";

    public string RecurringCountText => RecurringRows.Count == 1 ? "1 active" : $"{RecurringRows.Count} active";

    [ObservableProperty]
    private bool _isSelectionMode;

    partial void OnIsSelectionModeChanged(bool value)
    {
        if (!value)
        {
            ClearCheckedRows();
        }
        NotifySelectionToolbarChanged();
    }

    [RelayCommand]
    public void ToggleSelectionMode() => IsSelectionMode = !IsSelectionMode;

    [RelayCommand]
    public void ExitSelectionMode()
    {
        ClearCheckedRows();
        IsSelectionMode = false;
    }

    private bool _googleCalendarKnownDisconnected;

    public event Action<GoogleCalendarStatusResponse>? GoogleCalendarStatusUpdated;

    public void NotifyGoogleCalendarConnected(bool connected) =>
        _googleCalendarKnownDisconnected = !connected;

    public bool ShowCompletedFilterOption => true;
    public bool HasAnyRows => !NoRows;
    public bool CanToggleSelectionMode => !NoRows || IsSelectionMode;
    public string SelectModeButtonText => IsSelectionMode ? "Done" : "Select";
    public bool ShowSelectButton => !NoRows && !IsSelectionMode && !HasCheckedRows;
    public bool ShowBulkSelectionBar => (IsSelectionMode || HasCheckedRows) && !NoRows;

    private void NotifySelectionToolbarChanged()
    {
        OnPropertyChanged(nameof(ShowCompletedFilterOption));
        OnPropertyChanged(nameof(HasAnyRows));
        OnPropertyChanged(nameof(CanToggleSelectionMode));
        OnPropertyChanged(nameof(SelectModeButtonText));
        OnPropertyChanged(nameof(ShowSelectButton));
        OnPropertyChanged(nameof(ShowBulkSelectionBar));
    }

    public bool ShowOnChosenPcs => !ShowOnAllPcs;

    public string MonthTitle => _viewMonth.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
    public DateOnly ViewMonth => _viewMonth;

    public string DateLabel => Repeat == RepeatKind.Once ? "Date" : "Starts";

    public string PickedDateLabel => Describe(DateOnly.FromDateTime(NewDate));

    /// <summary>The schedule as a sentence, so a rule can be read before it is saved.</summary>
    public string ScheduleSummary => Recurrence.Summarise(
        Repeat,
        RepeatDays.Where(d => d.IsOn).Select(d => d.Day).ToList(),
        IntervalWeeks,
        DateOnly.FromDateTime(NewDate),
        AllTimes(),
        EndMode == RepeatEndMode.OnDate && Until is { } u ? DateOnly.FromDateTime(u) : null,
        DateOnly.FromDateTime(DateTime.Today),
        Use24HourClock,
        EndMode == RepeatEndMode.AfterOccurrences ? OccurrenceCount : null);

    public RemindersViewModel Self => this;

    public void Initialise()
    {
        if (snoozeService is not null && !_isSnoozeHooked)
        {
            _isSnoozeHooked = true;
            snoozeService.ReminderSnoozed += info =>
            {
                if (snoozeService.IsBatchUpdating)
                {
                    return;
                }

                UiDispatcher.Run(() =>
                {
                    ShowStatus($"Snoozed until {ReminderSnoozeInfo.FormatTargetMoment(info.SnoozedUntil, Use24HourClock)} ({info.FormattedDuration}).", false);
                    RebuildRows();
                });
            };
            snoozeService.ReminderBatchSnoozed += batch => UiDispatcher.Run(() =>
            {
                if (batch.Count > 0)
                {
                    ShowStatus($"{batch.Count} reminders snoozed until {ReminderSnoozeInfo.FormatTargetMoment(batch[0].SnoozedUntil, Use24HourClock)} ({batch[0].FormattedDuration}).", false);
                }
                RebuildRows();
            });
            snoozeService.ReminderUnsnoozed += _ =>
            {
                if (snoozeService.IsBatchUpdating)
                {
                    return;
                }

                UiDispatcher.Run(RebuildRows);
            };
            snoozeService.ReminderBatchUnsnoozed += () => UiDispatcher.Run(RebuildRows);
        }

        if (settings is not null && !_isSettingsHooked)
        {
            _isSettingsHooked = true;
            settings.TimeFormatChanged += () => UiDispatcher.Run(() =>
            {
                OnPropertyChanged(nameof(Use24HourClock));
                OnPropertyChanged(nameof(ScheduleSummary));
                if (TimeFormatting.TryParse(NewTime, out var t))
                {
                    NewTime = TimeFormatting.FormatTime(t, Use24HourClock);
                }
                foreach (var extra in ExtraTimes)
                {
                    if (TimeFormatting.TryParse(extra.TimeText, out var et))
                    {
                        extra.TimeText = TimeFormatting.FormatTime(et, Use24HourClock);
                    }
                }
                RebuildRows();
            });
        }

        if (RepeatDays.Count > 0)
        {
            return;
        }

        // Monday first, to match the design's M T W T F S S row.
        for (var i = 0; i < 7; i++)
        {
            RepeatDays.Add(new DayToggle
            {
                Day = (DayOfWeek)(((i + 1) % 7)),
                Initial = DayInitials[i],
            });
        }
    }

    /// <summary>Rebuilds the "Show on" list, keeping whatever was already ticked.</summary>
    public void RefreshTargets()
    {
        var chosen = Targets.Where(t => t.IsChosen).Select(t => t.DeviceId).ToHashSet(StringComparer.Ordinal);

        Targets.Clear();

        var thisPcId = devices.ThisPcId;

        foreach (var device in devices.Items)
        {
            var isThisPc = !string.IsNullOrEmpty(thisPcId) && string.Equals(device.Id, thisPcId, StringComparison.OrdinalIgnoreCase);

            Targets.Add(new TargetToggle
            {
                DeviceId = device.Id,
                Name = device.DisplayName,
                IsOnline = device.IsOnline || isThisPc,
                IsThisPc = isThisPc,
                IsChosen = chosen.Contains(device.Id),
            });
        }
    }

    public void ApplyPresence(DevicePresenceEvent presence)
    {
        var target = Targets.FirstOrDefault(t => t.DeviceId == presence.DeviceId);
        if (target is not null && !target.IsThisPc)
        {
            target.IsOnline = presence.IsOnline;
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy || IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
        try
        {
            ManualRefreshRequested?.Invoke();
            var minDelayTask = Task.Delay(650);
            var devicesTask = devices.LoadAsync();
            await TrySyncGoogleCalendarOnRefreshAsync();
            await Task.WhenAll(devicesTask, LoadAsync(), minDelayTask);
            RefreshTargets();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reminder refresh failed unexpectedly");
            ShowStatus("Could not refresh your reminders.", true);
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    private async Task TrySyncGoogleCalendarOnRefreshAsync()
    {
        if (_googleCalendarKnownDisconnected)
        {
            return;
        }

        try
        {
            var result = await api.SyncGoogleCalendarAsync();
            if (result?.Status is { } status)
            {
                _googleCalendarKnownDisconnected = !status.IsConnected;
                GoogleCalendarStatusUpdated?.Invoke(status);
            }
        }
        catch (PcConnectApiException ex) when (
            ex.Code is PCConnect.Core.ErrorCodes.GoogleCalendarNotConnected or PCConnect.Core.ErrorCodes.GoogleCalendarNotConfigured ||
            ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable)
        {
            _googleCalendarKnownDisconnected = true;
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Google Calendar sync during refresh did not complete");
        }
    }

    public void ShowStatus(string message, bool isError, Func<Task>? undoAction = null)
    {
        _undoAction = isError ? null : undoAction;
        CanUndo = _undoAction is not null;
        StatusMessage = message;
        IsStatusError = isError;
        _activeStatusDuration = CanUndo ? UndoStatusDuration : TotalStatusDuration;
        _remainingSeconds = _activeStatusDuration;
        StatusProgress = 1.0;
        _isStatusTimerPaused = false;

        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (_statusTimer is null)
        {
            _statusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(TimerIntervalMs), DispatcherPriority.Normal, OnStatusTimerTick, dispatcher);
        }
        else
        {
            _statusTimer.Stop();
            _statusTimer.Start();
        }
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (_isStatusTimerPaused)
        {
            return;
        }

        _remainingSeconds -= TimerIntervalMs / 1000.0;
        if (_remainingSeconds <= 0)
        {
            _statusTimer?.Stop();
            _undoAction = null;
            CanUndo = false;
            StatusMessage = string.Empty;
            StatusProgress = 1.0;
        }
        else
        {
            StatusProgress = Math.Clamp(_remainingSeconds / _activeStatusDuration, 0.0, 1.0);
        }
    }

    [RelayCommand]
    public void PauseStatusTimer()
    {
        _isStatusTimerPaused = true;
    }

    [RelayCommand]
    public void ResumeStatusTimer()
    {
        _isStatusTimerPaused = false;
    }

    [RelayCommand]
    public void DismissStatus()
    {
        _statusTimer?.Stop();
        _undoAction = null;
        CanUndo = false;
        StatusMessage = string.Empty;
        StatusProgress = 1.0;
        _isStatusTimerPaused = false;
    }

    [RelayCommand]
    public async Task UndoAsync()
    {
        if (_undoAction is null || IsBusy)
        {
            return;
        }

        var action = _undoAction;
        _undoAction = null;
        CanUndo = false;
        _statusTimer?.Stop();

        IsBusy = true;
        try
        {
            await action();
        }
        catch (PcConnectApiException ex)
        {
            ShowStatus(ex.Message, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ShowStatus("Could not reach the PCConnect server.", true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Undo action failed unexpectedly");
            ShowStatus("Could not undo that change.", true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ToggleTarget(TargetToggle? target)
    {
        if (target is not null)
        {
            target.IsChosen = !target.IsChosen;
        }
    }

    [RelayCommand]
    private void ShowOnAll() => ShowOnAllPcs = true;

    [RelayCommand]
    private void ShowOnChosen() => ShowOnAllPcs = false;

    public Task LoadAsync()
    {
        if (_loadTask is { IsCompleted: false } inflight)
        {
            return inflight;
        }

        _loadTask = LoadCoreAsync();
        return _loadTask;
    }

    public async Task<bool> FlushOfflineAsync(CancellationToken ct = default)
    {
        if (offlineStore is null || !offlineStore.HasPendingMutations)
        {
            return true;
        }

        return await offlineStore.FlushAsync(
            api,
            onLocalIdMapped: (localId, created) => UiDispatcher.Run(() =>
            {
                RemapOccurrencesReminderId(localId, created.Id);
                RemoveItem(localId, keepRemappedOccurrences: true);
                UpsertItem(created);
                LocalIdMapped?.Invoke(localId, created);
            }),
            ct);
    }

    private void RemapOccurrencesReminderId(string oldId, string newId)
    {
        var entries = _occurrences
            .Where(kv => string.Equals(kv.Key.ReminderId, oldId, StringComparison.Ordinal))
            .ToList();
        foreach (var (key, value) in entries)
        {
            _occurrences.Remove(key);
            _occurrences[(newId, key.UtcMinute)] = value with { ReminderId = newId };
        }
    }

    private async Task LoadCoreAsync()
    {
        if (_occurrences.Count == 0 && offlineStore?.GetOccurrences() is { Count: > 0 } cachedOccurrences)
        {
            foreach (var occ in cachedOccurrences)
            {
                _occurrences[(occ.ReminderId, UtcMinuteKey(occ.OccursAt))] = occ;
            }
        }

        if (Items.Count == 0 && offlineStore?.GetReminders() is { Count: > 0 } cached)
        {
            foreach (var reminder in cached)
            {
                Items.Add(reminder);
            }
            RebuildCalendar();
            RebuildRows();
            ItemsChanged?.Invoke();
        }

        try
        {
            if (offlineStore is { HasPendingMutations: true })
            {
                await FlushOfflineAsync();
            }

            var list = await api.ListAllRemindersAsync();
            var effective = offlineStore is not null ? offlineStore.SaveServerReminders(list) : list;

            Items.Clear();
            foreach (var reminder in effective.OrderBy(r => r.DueAt))
            {
                if (string.IsNullOrEmpty(reminder.Rrule) && reminder.IsCompleted)
                {
                    snoozeService?.CancelSnooze(reminder.Id);
                }
                Items.Add(reminder);
            }

            RebuildCalendar();
            RebuildRows();
            OnPropertyChanged(nameof(IsEditingActiveRecurring));
            ItemsChanged?.Invoke();
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            if (offlineStore is null)
            {
                ShowStatus("Could not load your reminders.", true);
            }
            logger.LogWarning(ex, "Reminder list failed");
        }
    }

    /// <summary>
    /// Applies a realtime reminder change in-place without re-fetching the entire
    /// reminder list, skipping duplicate rebuilds when our own HTTP response has
    /// already updated <see cref="Items"/>.
    /// </summary>
    public async Task ApplyReminderChangedAsync(ReminderChangedEvent change)
    {
        if (string.Equals(change.Type, "deleted", StringComparison.OrdinalIgnoreCase))
        {
            if (EditingReminderId == change.ReminderId)
            {
                CancelEdit();
            }

            offlineStore?.RemoveCachedReminder(change.ReminderId);
            RemoveItem(change.ReminderId);
            return;
        }

        if (change.Reminder is { } incoming)
        {
            if (_inFlightFullDeletes.Contains(change.ReminderId))
            {
                // Suppress intermediate "updated" event emitted by the 2-step
                // full delete fallback against an older live server.
                return;
            }

            offlineStore?.UpsertCachedReminder(incoming);
            UpsertItem(incoming);
            return;
        }

        await LoadAsync();
    }

    public void UpsertItem(ReminderResponse reminder) => UpsertItems([reminder]);

    public void UpsertItems(IReadOnlyList<ReminderResponse> reminders)
    {
        var changed = false;

        foreach (var incoming in reminders)
        {
            if (string.IsNullOrEmpty(incoming.Rrule) && incoming.IsCompleted)
            {
                snoozeService?.CancelSnooze(incoming.Id);
            }

            var existingIndex = FindItemIndex(incoming.Id);
            if (existingIndex >= 0)
            {
                if (ReminderEquals(Items[existingIndex], incoming))
                {
                    continue;
                }

                // Ignore pure UpdatedAt bumps (e.g. completing a single recurring occurrence)
                // so they do not trigger redundant full calendar/row/week rebuilds.
                if (ReminderContentEquals(Items[existingIndex], incoming))
                {
                    Items[existingIndex] = incoming;
                    continue;
                }

                Items.RemoveAt(existingIndex);
            }

            InsertSorted(incoming);
            changed = true;
        }

        if (changed)
        {
            RebuildCalendar();
            RebuildRows();
            OnPropertyChanged(nameof(IsEditingActiveRecurring));
            ItemsChanged?.Invoke();
        }
    }

    public bool RemoveItem(string reminderId, bool keepRemappedOccurrences = false)
    {
        var index = FindItemIndex(reminderId);
        if (index < 0)
        {
            return false;
        }

        if (!keepRemappedOccurrences)
        {
            RemoveOccurrencesForReminder(reminderId);
        }
        Items.RemoveAt(index);
        RebuildCalendar();
        RebuildRows();
        OnPropertyChanged(nameof(IsEditingActiveRecurring));
        ItemsChanged?.Invoke();
        return true;
    }

    private static long UtcMinuteKey(DateTimeOffset occursAt) =>
        occursAt.ToUniversalTime().ToUnixTimeSeconds() / 60;

    public bool TryGetOccurrence(string reminderId, DateTimeOffset occursAt, out ReminderOccurrenceResponse? occurrence) =>
        _occurrences.TryGetValue((reminderId, UtcMinuteKey(occursAt)), out occurrence);

    public void SetOccurrences(string reminderId, IEnumerable<ReminderOccurrenceResponse> items)
    {
        var materialized = items as IReadOnlyList<ReminderOccurrenceResponse> ?? items.ToList();
        var accepted = new List<ReminderOccurrenceResponse>(materialized.Count);
        var storageChanged = false;
        var visualChanged = false;
        var skipVisibilityChanged = false;

        foreach (var item in materialized)
        {
            var key = (reminderId, UtcMinuteKey(item.OccursAt));

            // Do not allow an intermediate server refresh to overwrite an
            // optimistic "completed" or "skipped" occurrence back to stale state
            // while its HTTP request is still in flight.
            if (_inFlightAlertCompletions.Contains(key) &&
                !string.Equals(item.Status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_inFlightOccurrenceDeletes.Contains(key) &&
                !string.Equals(item.Status, "skipped", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isTerminal = string.Equals(item.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(item.Status, "skipped", StringComparison.OrdinalIgnoreCase);
            if (isTerminal)
            {
                snoozeService?.CancelOccurrenceSnooze(reminderId, item.OccursAt);
            }

            accepted.Add(item);
            if (!_occurrences.TryGetValue(key, out var existing))
            {
                _occurrences[key] = item;
                storageChanged = true;
                visualChanged = true;
                if (string.Equals(item.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                {
                    skipVisibilityChanged = true;
                }
            }
            else
            {
                if (!OccurrenceVisualEquals(existing, item))
                {
                    visualChanged = true;
                    if (string.Equals(existing.Status, "skipped", StringComparison.OrdinalIgnoreCase) !=
                        string.Equals(item.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                    {
                        skipVisibilityChanged = true;
                    }
                }

                if (!OccurrenceEquals(existing, item) || existing.Id != item.Id)
                {
                    _occurrences[key] = item;
                    storageChanged = true;
                }
            }
        }

        if (storageChanged)
        {
            offlineStore?.UpsertOccurrences(reminderId, accepted);
        }

        if (visualChanged)
        {
            if (skipVisibilityChanged)
            {
                RebuildCalendar();
            }

            RebuildRows();
            OccurrencesChanged?.Invoke();
        }
    }

    public void UpsertOccurrence(ReminderOccurrenceResponse item) =>
        SetOccurrences(item.ReminderId, [item]);

    private void RemoveOccurrencesForReminder(string reminderId)
    {
        offlineStore?.RemoveOccurrencesForReminder(reminderId);
        var keys = _occurrences.Keys.Where(k => string.Equals(k.ReminderId, reminderId, StringComparison.Ordinal)).ToList();
        foreach (var key in keys)
        {
            _occurrences.Remove(key);
        }
    }

    private static bool OccurrenceVisualEquals(ReminderOccurrenceResponse a, ReminderOccurrenceResponse b) =>
        string.Equals(a.Status, b.Status, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.CustomBody, b.CustomBody, StringComparison.Ordinal) &&
        string.Equals(a.EffectiveBody, b.EffectiveBody, StringComparison.Ordinal);

    private static bool OccurrenceEquals(ReminderOccurrenceResponse a, ReminderOccurrenceResponse b) =>
        OccurrenceVisualEquals(a, b) &&
        a.CompletedAt == b.CompletedAt;

    private int FindItemIndex(string id)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    private void InsertSorted(ReminderResponse reminder)
    {
        var index = 0;
        while (index < Items.Count && Items[index].DueAt <= reminder.DueAt)
        {
            index++;
        }

        Items.Insert(index, reminder);
    }

    private static bool ReminderEquals(ReminderResponse a, ReminderResponse b) =>
        a.UpdatedAt == b.UpdatedAt && ReminderContentEquals(a, b);

    private static bool ReminderContentEquals(ReminderResponse a, ReminderResponse b) =>
        a.Id == b.Id &&
        a.Body == b.Body &&
        a.DueAt == b.DueAt &&
        a.DueLocalTime == b.DueLocalTime &&
        a.Timezone == b.Timezone &&
        a.Rrule == b.Rrule &&
        a.RecurrenceUntil == b.RecurrenceUntil &&
        a.IsCompleted == b.IsCompleted &&
        a.CompletedAt == b.CompletedAt &&
        string.Equals(a.Source, b.Source, StringComparison.Ordinal) &&
        string.Equals(a.ExternalUrl, b.ExternalUrl, StringComparison.Ordinal) &&
        string.Equals(a.ColorHex, b.ColorHex, StringComparison.Ordinal) &&
        a.EventOffsetMinutes == b.EventOffsetMinutes &&
        ((a.DeviceIds is null && b.DeviceIds is null) ||
         (a.DeviceIds is not null && b.DeviceIds is not null && a.DeviceIds.SequenceEqual(b.DeviceIds)));

    // ── calendar ─────────────────────────────────────────────────────────────

    public void RebuildCalendar()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var first = _viewMonth;
        var offset = ((int)first.DayOfWeek + 6) % 7;
        var daysInMonth = DateTime.DaysInMonth(first.Year, first.Month);
        var cells = (int)Math.Ceiling((offset + daysInMonth) / 7.0) * 7;
        var gridStart = first.AddDays(-offset);

        var oneOffDays = new HashSet<DateOnly>();
        var recurringSeries = new List<ReminderResponse>();

        foreach (var r in Items)
        {
            if (string.IsNullOrEmpty(r.Rrule))
            {
                oneOffDays.Add(DateOnly.FromDateTime(r.DueAt.ToLocalTime().Date));
            }
            else
            {
                recurringSeries.Add(r);
            }
        }

        var canUpdateInPlace = Days.Count == cells && Days.Count > 0 && Days[0].Date == gridStart;
        if (!canUpdateInPlace)
        {
            Days.Clear();
        }

        for (var i = 0; i < cells; i++)
        {
            var day = gridStart.AddDays(i);
            var hasEvents = oneOffDays.Contains(day);
            if (!hasEvents)
            {
                foreach (var series in recurringSeries)
                {
                    var instants = Recurrence.OccurrencesOn(series.Rrule, series.DueAt, day, series.RecurrenceUntil, series.Timezone);
                    if (instants.Any(occ => !TryGetOccurrence(series.Id, occ, out var cached) ||
                                            !string.Equals(cached?.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasEvents = true;
                        break;
                    }
                }
            }

            var inMonth = day.Month == first.Month && day.Year == first.Year;
            var isToday = day == today;
            var isSelected = _selectedDays.Contains(day);

            if (canUpdateInPlace)
            {
                var cell = Days[i];
                cell.InMonth = inMonth;
                cell.IsToday = isToday;
                cell.HasEvents = hasEvents;
                cell.IsSelected = isSelected;
            }
            else
            {
                Days.Add(new DayCell
                {
                    Date = day,
                    InMonth = inMonth,
                    IsToday = isToday,
                    HasEvents = hasEvents,
                    IsSelected = isSelected,
                });
            }
        }

        OnPropertyChanged(nameof(MonthTitle));
        OnPropertyChanged(nameof(ViewMonth));
        OnPropertyChanged(nameof(IsCurrentMonth));
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
        UpdateMonthOptions();
    }

    [RelayCommand]
    private void HeaderPrevious()
    {
        switch (ViewMode)
        {
            case CalendarViewMode.Days:
                PreviousMonth();
                break;
            case CalendarViewMode.Months:
                PreviousYear();
                break;
            case CalendarViewMode.Years:
                PreviousDecade();
                break;
        }
    }

    [RelayCommand]
    private void HeaderNext()
    {
        switch (ViewMode)
        {
            case CalendarViewMode.Days:
                NextMonth();
                break;
            case CalendarViewMode.Months:
                NextYear();
                break;
            case CalendarViewMode.Years:
                NextDecade();
                break;
        }
    }

    [RelayCommand]
    private void HeaderTitleClick()
    {
        switch (ViewMode)
        {
            case CalendarViewMode.Days:
                ViewMode = CalendarViewMode.Months;
                PickerYear = _viewMonth.Year;
                UpdateMonthOptions();
                break;
            case CalendarViewMode.Months:
                ViewMode = CalendarViewMode.Years;
                DecadeStart = (PickerYear / 12) * 12;
                UpdateYearOptions();
                break;
            case CalendarViewMode.Years:
                ViewMode = CalendarViewMode.Months;
                UpdateMonthOptions();
                break;
        }
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    [RelayCommand]
    private void PreviousMonth()
    {
        _viewMonth = _viewMonth.AddMonths(-1);
        RebuildCalendar();
        if (HasSelection)
        {
            RebuildRows();
        }
    }

    [RelayCommand]
    private void NextMonth()
    {
        _viewMonth = _viewMonth.AddMonths(1);
        RebuildCalendar();
        if (HasSelection)
        {
            RebuildRows();
        }
    }

    [RelayCommand]
    private void GoToToday()
    {
        _viewMonth = new DateOnly(DateTime.Today.Year, DateTime.Today.Month, 1);
        PickerYear = DateTime.Today.Year;
        ViewMode = CalendarViewMode.Days;
        RebuildCalendar();
        ClearSelection();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    [RelayCommand]
    private void ToggleShowCompletedReminders()
    {
        ShowCompletedReminders = !ShowCompletedReminders;
    }

    [RelayCommand]
    private void ToggleShowPastReminders() => ToggleShowCompletedReminders();

    [RelayCommand]
    private void ToggleMonthYearPicker()
    {
        if (ViewMode == CalendarViewMode.Days)
        {
            ViewMode = CalendarViewMode.Months;
            PickerYear = _viewMonth.Year;
            UpdateMonthOptions();
        }
        else
        {
            ViewMode = CalendarViewMode.Days;
        }
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    [RelayCommand]
    private void PreviousYear()
    {
        PickerYear--;
        UpdateMonthOptions();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
    }

    [RelayCommand]
    private void NextYear()
    {
        PickerYear++;
        UpdateMonthOptions();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
    }

    [RelayCommand]
    private void PreviousDecade()
    {
        DecadeStart -= 12;
        UpdateYearOptions();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
    }

    [RelayCommand]
    private void NextDecade()
    {
        DecadeStart += 12;
        UpdateYearOptions();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
    }

    [RelayCommand]
    private void SelectYear(object? param)
    {
        var year = param switch
        {
            int y => y,
            YearOption opt => opt.Year,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => PickerYear
        };

        PickerYear = year;
        ViewMode = CalendarViewMode.Months;
        UpdateMonthOptions();
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    [RelayCommand]
    private void SelectMonth(object? param)
    {
        var monthNumber = param switch
        {
            int n => n,
            MonthOption opt => opt.MonthNumber,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => _viewMonth.Month
        };

        _viewMonth = new DateOnly(PickerYear, monthNumber, 1);
        ViewMode = CalendarViewMode.Days;
        RebuildCalendar();
        if (HasSelection)
        {
            RebuildRows();
        }
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    [RelayCommand]
    private void BackToCalendar()
    {
        ViewMode = CalendarViewMode.Days;
        OnPropertyChanged(nameof(CalendarHeaderTitle));
        OnPropertyChanged(nameof(CalendarHeaderHasChevron));
    }

    private void UpdateYearOptions()
    {
        YearOptions.Clear();
        var todayYear = DateTime.Today.Year;
        for (var y = DecadeStart; y < DecadeStart + 12; y++)
        {
            YearOptions.Add(new YearOption
            {
                Year = y,
                IsSelected = y == PickerYear,
                IsCurrent = y == todayYear,
            });
        }
    }

    private void UpdateMonthOptions()
    {
        var today = DateTime.Today;
        foreach (var opt in MonthOptions)
        {
            opt.IsSelected = opt.MonthNumber == _viewMonth.Month && PickerYear == _viewMonth.Year;
            opt.IsCurrent = opt.MonthNumber == today.Month && PickerYear == today.Year;
        }
    }

    [RelayCommand]
    public void LoadMoreRows()
    {
        if (!HasMoreRows)
        {
            return;
        }

        var nextEnd = Math.Min(_allNonRecurringRows.Count, _visibleNonRecurringEndExclusive + PageSize);
        var insertAt = NonRecurringRows.Count;
        for (var i = _visibleNonRecurringEndExclusive; i < nextEnd; i++)
        {
            var row = _allNonRecurringRows[i];
            NonRecurringRows.Add(row);
            Rows.Insert(insertAt++, row);
        }

        _visibleNonRecurringEndExclusive = nextEnd;
        _futureLoadedCount = Math.Max(_futureLoadedCount, _visibleNonRecurringEndExclusive - _firstActiveNonRecurringIndex);

        UpdateListSummary();
        OnPropertyChanged(nameof(HasMoreRows));
        OnPropertyChanged(nameof(NonRecurringCountText));
    }

    [RelayCommand]
    public void LoadMorePastRows()
    {
        if (!HasMorePastRows)
        {
            return;
        }

        BeforeRowsChanged?.Invoke(RowsChangeKind.PrependPast);

        var newStart = Math.Max(0, _visibleNonRecurringStartIndex - PageSize);
        var insertAt = 0;
        for (var i = newStart; i < _visibleNonRecurringStartIndex; i++)
        {
            var row = _allNonRecurringRows[i];
            NonRecurringRows.Insert(insertAt, row);
            Rows.Insert(insertAt, row);
            insertAt++;
        }

        _visibleNonRecurringStartIndex = newStart;
        _pastLoadedCount = Math.Max(_pastLoadedCount, _firstActiveNonRecurringIndex - _visibleNonRecurringStartIndex);

        UpdateListSummary();
        OnPropertyChanged(nameof(HasMorePastRows));
        OnPropertyChanged(nameof(NonRecurringCountText));
        AfterRowsChanged?.Invoke(RowsChangeKind.PrependPast);
    }

    /// <summary>Starts a click or drag; Shift extends a range and Ctrl toggles a day.</summary>
    public void BeginDaySelection(DateOnly date, bool extend, bool toggle)
    {
        if (extend)
        {
            var anchor = _selectionAnchor ?? date;
            _dragAnchor = anchor;
            _dragEnd = date;
            SetRange(anchor, date);
        }
        else if (toggle)
        {
            if (!_selectedDays.Remove(date))
            {
                _selectedDays.Add(date);
            }
            _rangeBase = new HashSet<DateOnly>(_selectedDays);
            _selectionAnchor = date;
            _dragAnchor = date;
            _dragEnd = date;
        }
        else
        {
            _selectedDays.Clear();
            _selectedDays.Add(date);
            _rangeBase.Clear();
            _selectionAnchor = date;
            _dragAnchor = date;
            _dragEnd = date;
        }

        RefreshSelection();
    }

    public void ExtendDaySelection(DateOnly date)
    {
        if (_dragAnchor is not { } anchor || _dragEnd == date)
        {
            return;
        }

        _dragEnd = date;
        SetRange(anchor, date);
        RefreshSelection();
    }

    public void EndDaySelection()
    {
        _dragAnchor = null;
        _dragEnd = null;
    }

    private void SetRange(DateOnly anchor, DateOnly date)
    {
        _selectedDays.Clear();
        _selectedDays.UnionWith(_rangeBase);
        var start = Math.Min(anchor.DayNumber, date.DayNumber);
        var end = Math.Max(anchor.DayNumber, date.DayNumber);
        for (var number = start; number <= end; number++)
        {
            _selectedDays.Add(DateOnly.FromDayNumber(number));
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        EndDaySelection();
        _selectionAnchor = null;
        _rangeBase.Clear();
        _selectedDays.Clear();
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        foreach (var day in Days)
        {
            day.IsSelected = _selectedDays.Contains(day.Date);
        }

        _pastLoadedCount = PageSize;
        _futureLoadedCount = PageSize;
        OnPropertyChanged(nameof(HasSelection));
        RebuildRows(RowsChangeKind.ResetToTop);

        if (_selectedDays.Count > 0)
        {
            var minDay = _selectedDays.Min();
            var maxDay = _selectedDays.Max();
            var fromLocal = SafeLocalToDateTimeOffset(minDay.ToDateTime(TimeOnly.MinValue));
            var toLocal = SafeLocalToDateTimeOffset(maxDay.ToDateTime(new TimeOnly(23, 59, 59)));
            SelectedRangeChanged?.Invoke(fromLocal.ToUniversalTime(), toLocal.ToUniversalTime());
        }
    }

    private Dictionary<string, ReminderRow>? _reusableRowsByKey;

    public void RebuildRows() => RebuildRows(RowsChangeKind.PreserveScroll);

    public void RebuildRows(RowsChangeKind changeKind)
    {
        BeforeRowsChanged?.Invoke(changeKind);

        var reusable = new Dictionary<string, ReminderRow>(
            _allNonRecurringRows.Count + _allRecurringRows.Count,
            StringComparer.Ordinal);
        foreach (var existing in _allNonRecurringRows)
        {
            reusable[existing.SelectionKey] = existing;
        }
        foreach (var existing in _allRecurringRows)
        {
            reusable[existing.SelectionKey] = existing;
        }

        _reusableRowsByKey = reusable;
        try
        {
            _allRows.Clear();
            _allNonRecurringRows.Clear();
            _allRecurringRows.Clear();

            var today = DateOnly.FromDateTime(DateTime.Today);
            var nowTime = DateTime.Now.TimeOfDay;
            var deviceLookup = BuildDeviceLookup();
            int? firstActiveIdx = null;

            if (HasSelection)
            {
                var days = _selectedDays.Order().ToList();
                var multiDaySelection = days.Count > 1;
                var completedOnSelectionCount = 0;
                var projected = Items
                    .Select(r =>
                    {
                        var local = r.DueAt.ToLocalTime();
                        return (
                            Reminder: r,
                            Local: local,
                            StartDate: DateOnly.FromDateTime(local.Date),
                            UntilDate: r.RecurrenceUntil is { } u ? DateOnly.FromDateTime(u.ToLocalTime().Date) : (DateOnly?)null,
                            IsRecurring: !string.IsNullOrEmpty(r.Rrule));
                    })
                    .OrderBy(x => x.Local.TimeOfDay)
                    .ToList();

                foreach (var day in days)
                {
                    var dayNonRecurring = new List<(TimeSpan SortTime, ReminderRow Row)>();
                    var dayRecurring = new List<(TimeSpan SortTime, ReminderRow Row)>();

                    foreach (var entry in projected)
                    {
                        if (entry.IsRecurring)
                        {
                            var instants = Recurrence.OccurrencesOn(
                                entry.Reminder.Rrule,
                                entry.Reminder.DueAt,
                                day,
                                entry.Reminder.RecurrenceUntil,
                                entry.Reminder.Timezone);

                            foreach (var occLocal in instants)
                            {
                                var bodyOverride = entry.Reminder.Body;
                                var isCompleted = false;

                                if (TryGetOccurrence(entry.Reminder.Id, occLocal, out var cachedOcc) && cachedOcc is not null)
                                {
                                    if (string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }

                                    isCompleted = string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase);
                                    if (!string.IsNullOrWhiteSpace(cachedOcc.EffectiveBody))
                                    {
                                        bodyOverride = cachedOcc.EffectiveBody;
                                    }
                                }

                                if (isCompleted)
                                {
                                    completedOnSelectionCount++;
                                    if (!ShowCompletedReminders && !HasSearchQuery)
                                    {
                                        continue;
                                    }
                                }

                                var (isSnoozed, snoozeInfo, isDismissed) = GetSnoozeState(entry.Reminder.Id, occLocal);
                                var isPastTime = day < today || (day == today && occLocal.TimeOfDay <= nowTime);
                                dayRecurring.Add((
                                    occLocal.TimeOfDay,
                                    CreateReminderRow(
                                        entry.Reminder,
                                        occLocal,
                                        dayLabel: multiDaySelection ? Describe(day) : string.Empty,
                                        recurrenceDesc: Recurrence.Describe(entry.Reminder.Rrule, entry.Local, Use24HourClock),
                                        deviceLookup,
                                        isCompleted,
                                        isPast: !isSnoozed && (isPastTime || isCompleted),
                                        isSnoozed,
                                        snoozeInfo,
                                        isDismissed,
                                        isRecurring: true,
                                        bodyOverride: bodyOverride,
                                        occurrenceAt: occLocal)));
                            }
                        }
                        else if (entry.StartDate == day)
                        {
                            var isCompleted = entry.Reminder.IsCompleted;
                            if (isCompleted)
                            {
                                completedOnSelectionCount++;
                                if (!ShowCompletedReminders && !HasSearchQuery)
                                {
                                    continue;
                                }
                            }

                            var (isSnoozed, snoozeInfo, isDismissed) = GetSnoozeState(entry.Reminder.Id);
                            var isPastTime = day < today || (day == today && entry.Local.TimeOfDay <= nowTime);
                            dayNonRecurring.Add((
                                entry.Local.TimeOfDay,
                                CreateReminderRow(
                                    entry.Reminder,
                                    entry.Local,
                                    dayLabel: multiDaySelection ? Describe(day) : string.Empty,
                                    recurrenceDesc: null,
                                    deviceLookup,
                                    isCompleted,
                                    isPast: !isSnoozed && (isPastTime || isCompleted),
                                    isSnoozed,
                                    snoozeInfo,
                                    isDismissed,
                                    isRecurring: false)));
                        }
                    }

                    dayNonRecurring.Sort((a, b) => a.SortTime.CompareTo(b.SortTime));
                    dayRecurring.Sort((a, b) => a.SortTime.CompareTo(b.SortTime));
                    _allNonRecurringRows.AddRange(dayNonRecurring.Select(static x => x.Row));
                    _allRecurringRows.AddRange(dayRecurring.Select(static x => x.Row));
                }

                ListTitle = !multiDaySelection ? Describe(days[0]) : $"{days.Count} days selected";
                HasCompletedReminders = completedOnSelectionCount > 0;
                OnPropertyChanged(nameof(HasPastReminders));
            }
            else
            {
                ListTitle = "All events";
                var pastCount = 0;

                var oneOffs = new List<(ReminderResponse Reminder, DateTimeOffset Local)>();
                var recurrings = new List<(ReminderResponse Reminder, DateTimeOffset Local)>();
                foreach (var r in Items)
                {
                    var local = r.DueAt.ToLocalTime();
                    if (string.IsNullOrEmpty(r.Rrule))
                    {
                        oneOffs.Add((r, local));
                    }
                    else
                    {
                        recurrings.Add((r, local));
                    }
                }

                oneOffs.Sort((a, b) => a.Local.CompareTo(b.Local));
                recurrings.Sort((a, b) => a.Local.TimeOfDay.CompareTo(b.Local.TimeOfDay));

                // 1. One-time reminders
                foreach (var (reminder, local) in oneOffs)
                {
                    var day = DateOnly.FromDateTime(local.Date);
                    var isCompleted = reminder.IsCompleted;
                    var (isSnoozed, snoozeInfo, isDismissed) = GetSnoozeState(reminder.Id);
                    var isPastTime = day < today || (day == today && local.TimeOfDay <= nowTime);
                    var isFilteredPast = !isSnoozed && (day < today || isCompleted);

                    if (isFilteredPast)
                    {
                        pastCount++;
                        if (!ShowCompletedReminders && !HasSearchQuery)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        firstActiveIdx ??= _allNonRecurringRows.Count;
                    }

                    _allNonRecurringRows.Add(CreateReminderRow(
                        reminder,
                        local,
                        dayLabel: Describe(day),
                        recurrenceDesc: null,
                        deviceLookup,
                        isCompleted,
                        isPast: !isSnoozed && (isPastTime || isCompleted),
                        isSnoozed,
                        snoozeInfo,
                        isDismissed));
                }

                // 2. Recurring reminders (distinct definition for each recurring series)
                foreach (var (reminder, local) in recurrings)
                {
                    var hasHitEndDate = HasRecurringSeriesEnded(reminder);
                    if (hasHitEndDate)
                    {
                        pastCount++;
                        if (!ShowCompletedReminders && !HasSearchQuery)
                        {
                            continue;
                        }
                    }

                    var (isSnoozed, snoozeInfo, isDismissed) = GetSnoozeState(reminder.Id);
                    _allRecurringRows.Add(CreateReminderRow(
                        reminder,
                        local,
                        dayLabel: string.Empty,
                        recurrenceDesc: Recurrence.Describe(reminder.Rrule, local, Use24HourClock),
                        deviceLookup,
                        isCompleted: hasHitEndDate,
                        isPast: false,
                        isSnoozed,
                        snoozeInfo,
                        isDismissed,
                        isRecurring: true));
                }

                HasCompletedReminders = pastCount > 0;
                OnPropertyChanged(nameof(HasPastReminders));
            }

            if (HasSearchQuery)
            {
                var query = SearchQuery;
                _allNonRecurringRows.RemoveAll(r => !MatchesSearch(r, query));
                _allRecurringRows.RemoveAll(r => !MatchesSearch(r, query));
                ListTitle = HasSelection ? $"{ListTitle} · search" : "Search results";
            }

            HasRecurringReminders = _allRecurringRows.Count > 0;
            HasNonRecurringReminders = _allNonRecurringRows.Count > 0;

            if (!HasSelection && !HasSearchQuery && ShowCompletedReminders)
            {
                _firstActiveNonRecurringIndex = Math.Clamp(firstActiveIdx ?? _allNonRecurringRows.Count, 0, _allNonRecurringRows.Count);
                _visibleNonRecurringStartIndex = Math.Max(0, _firstActiveNonRecurringIndex - _pastLoadedCount);
                _visibleNonRecurringEndExclusive = Math.Min(_allNonRecurringRows.Count, _firstActiveNonRecurringIndex + Math.Max(PageSize, _futureLoadedCount));
            }
            else
            {
                _firstActiveNonRecurringIndex = 0;
                _visibleNonRecurringStartIndex = 0;
                _visibleNonRecurringEndExclusive = Math.Min(_allNonRecurringRows.Count, Math.Max(PageSize, _futureLoadedCount));
            }

            var desiredNonRecurring = _allNonRecurringRows.GetRange(
                _visibleNonRecurringStartIndex,
                _visibleNonRecurringEndExclusive - _visibleNonRecurringStartIndex);
            var desiredRecurring = _allRecurringRows.ToList();
            var desiredRows = new List<ReminderRow>(desiredNonRecurring.Count + desiredRecurring.Count);
            desiredRows.AddRange(desiredNonRecurring);
            desiredRows.AddRange(desiredRecurring);

            _allRows.AddRange(_allNonRecurringRows);
            _allRows.AddRange(_allRecurringRows);

            SyncCollectionInPlace(NonRecurringRows, desiredNonRecurring);
            SyncCollectionInPlace(RecurringRows, desiredRecurring);
            SyncCollectionInPlace(Rows, desiredRows);

            UpdateListSummary();
            PruneCheckedRowsToCurrentView();
            if (_allRows.Count == 0 && IsSelectionMode)
            {
                IsSelectionMode = false;
            }
            NotifyCheckedStateChanged();
            OnPropertyChanged(nameof(EmptyRowsMessage));
            OnPropertyChanged(nameof(ShowRecurringSection));
            OnPropertyChanged(nameof(ShowNonRecurringHeader));
            OnPropertyChanged(nameof(NonRecurringSectionTitle));
            OnPropertyChanged(nameof(RecurringSectionTitle));
            OnPropertyChanged(nameof(NonRecurringCountText));
            OnPropertyChanged(nameof(RecurringCountText));
            OnPropertyChanged(nameof(NoRows));
            OnPropertyChanged(nameof(HasMorePastRows));
            OnPropertyChanged(nameof(HasMoreRows));
            NotifySelectionToolbarChanged();
            RowsReset?.Invoke();
            AfterRowsChanged?.Invoke(changeKind);
        }
        finally
        {
            _reusableRowsByKey = null;
        }
    }

    private static void SyncCollectionInPlace(ObservableCollection<ReminderRow> target, IReadOnlyList<ReminderRow> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            if (i < target.Count)
            {
                if (ReferenceEquals(target[i], next))
                {
                    continue;
                }

                if (string.Equals(target[i].SelectionKey, next.SelectionKey, StringComparison.Ordinal))
                {
                    target[i] = next;
                }
                else
                {
                    var movedIndex = -1;
                    for (var j = i + 1; j < target.Count; j++)
                    {
                        if (ReferenceEquals(target[j], next) ||
                            string.Equals(target[j].SelectionKey, next.SelectionKey, StringComparison.Ordinal))
                        {
                            movedIndex = j;
                            break;
                        }
                    }

                    if (movedIndex >= 0)
                    {
                        target.Move(movedIndex, i);
                        if (!ReferenceEquals(target[i], next))
                        {
                            target[i] = next;
                        }
                    }
                    else
                    {
                        target.Insert(i, next);
                    }
                }
            }
            else
            {
                target.Add(next);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    internal static bool MatchesSearch(ReminderRow row, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var tokens = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return true;
        }

        var haystack = string.Concat(
            row.Body, " ",
            row.Detail, " ",
            row.Time, " ",
            row.DayLabel, " ",
            row.IsCompleted ? "done completed " : "active ",
            row.IsRecurring ? "recurring " : string.Empty,
            row.IsSnoozed ? string.Concat("snoozed ", row.SnoozeLabel, " ") : string.Empty,
            row.IsFromGoogleCalendar ? "google calendar " : string.Empty);

        foreach (var token in tokens)
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private (bool IsSnoozed, ReminderSnoozeInfo? Info, bool IsDismissed) GetSnoozeState(
        string reminderId,
        DateTimeOffset? occurrenceAt = null)
    {
        if (snoozeService is null)
        {
            return (false, null, false);
        }

        if (occurrenceAt.HasValue)
        {
            if (TryGetOccurrence(reminderId, occurrenceAt.Value, out var cachedOcc) &&
                cachedOcc is not null &&
                (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
            {
                snoozeService.CancelOccurrenceSnooze(reminderId, occurrenceAt.Value);
                return (false, null, false);
            }

            var occSnoozed = snoozeService.IsOccurrenceSnoozed(reminderId, occurrenceAt.Value, out var occInfo);
            return (occSnoozed, occInfo, false);
        }

        var idx = FindItemIndex(reminderId);
        if (idx >= 0)
        {
            var item = Items[idx];
            if (string.IsNullOrEmpty(item.Rrule) && item.IsCompleted)
            {
                snoozeService.CancelSnooze(reminderId);
                return (false, null, false);
            }
        }

        ReminderSnoozeInfo? earliest = null;
        foreach (var s in snoozeService.GetSnoozesForReminder(reminderId))
        {
            if (TryGetOccurrence(reminderId, s.DueAt, out var occ) &&
                occ is not null &&
                (string.Equals(occ.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(occ.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
            {
                snoozeService.CancelOccurrenceSnooze(reminderId, s.DueAt);
                continue;
            }

            if (earliest is null || s.SnoozedUntil < earliest.SnoozedUntil)
            {
                earliest = s;
            }
        }

        return (earliest is not null, earliest, false);
    }

    internal static string FormatOffsetLabel(int minutes)
    {
        if (minutes <= 0)
        {
            return "0 min";
        }

        if (minutes % 1440 == 0)
        {
            var days = minutes / 1440;
            return days == 1 ? "1 day" : $"{days} days";
        }

        if (minutes >= 60)
        {
            var hours = minutes / 60;
            var rem = minutes % 60;
            var hrText = hours == 1 ? "1 hr" : $"{hours} hrs";
            return rem == 0 ? hrText : $"{hrText} {rem} min";
        }

        return $"{minutes} min";
    }

    private static string FormatEventShort(DateTimeOffset eventStartLocal, DateTimeOffset dueLocal, bool use24Hour)
    {
        var time = TimeFormatting.FormatTime(eventStartLocal.DateTime, use24Hour);
        return eventStartLocal.Date == dueLocal.Date
            ? time
            : $"{eventStartLocal.ToString("ddd d MMM", CultureInfo.CurrentCulture)} {time}";
    }

    private ReminderRow CreateReminderRow(
        ReminderResponse reminder,
        DateTimeOffset local,
        string dayLabel,
        string? recurrenceDesc,
        IReadOnlyDictionary<string, string>? deviceLookup,
        bool isCompleted,
        bool isPast,
        bool isSnoozed,
        ReminderSnoozeInfo? snoozeInfo,
        bool isDismissed,
        bool isRecurring = false,
        string? bodyOverride = null,
        DateTimeOffset? occurrenceAt = null)
    {
        var targetDesc = DescribeTargets(reminder.DeviceIds, deviceLookup);
        var isFromGoogleCalendar = string.Equals(reminder.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
        var googleCalendarUrl = isFromGoogleCalendar ? reminder.ExternalUrl : null;
        var googleCalendarColorHex = isFromGoogleCalendar
            ? (string.IsNullOrWhiteSpace(reminder.ColorHex) ? "#4285F4" : reminder.ColorHex)
            : null;
        var googleCalendarOffsetMinutes = isFromGoogleCalendar && reminder.EventOffsetMinutes is > 0
            ? reminder.EventOffsetMinutes
            : null;

        string? displayRecurrence = recurrenceDesc;
        string? offsetPrefix = null;
        if (googleCalendarOffsetMinutes is { } offsetMins)
        {
            var dueLocal = reminder.DueAt.ToLocalTime();
            var eventStartLocal = reminder.DueAt.AddMinutes(offsetMins).ToLocalTime();
            if (isRecurring && !string.IsNullOrWhiteSpace(reminder.Rrule))
            {
                if (eventStartLocal.Date == dueLocal.Date)
                {
                    displayRecurrence = $"Event: {Recurrence.Describe(reminder.Rrule, eventStartLocal, Use24HourClock)} · Alert {FormatOffsetLabel(offsetMins)} before";
                }
                else
                {
                    displayRecurrence = $"{recurrenceDesc} · Event {TimeFormatting.FormatTime(eventStartLocal.DateTime, Use24HourClock)}";
                }
            }
            else
            {
                offsetPrefix = $"Event {FormatEventShort(eventStartLocal, dueLocal, Use24HourClock)}";
            }
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(offsetPrefix)) parts.Add(offsetPrefix);
        if (!string.IsNullOrEmpty(displayRecurrence)) parts.Add(displayRecurrence);
        if (!string.IsNullOrEmpty(targetDesc)) parts.Add(targetDesc);
        var detail = string.Join(" · ", parts);

        var snoozeLabel = isSnoozed && snoozeInfo is not null
            ? snoozeInfo.FormatSnoozedUntilBadge(Use24HourClock)
            : null;
        var snoozeToolTip = isSnoozed && snoozeInfo is not null
            ? snoozeInfo.FormatSnoozeToolTip(Use24HourClock)
            : null;

        var timeText = TimeFormatting.FormatTime(local, Use24HourClock);
        var bodyText = bodyOverride ?? reminder.Body;

        var selectionKey = isRecurring && occurrenceAt is { } occAt
            ? $"occ:{reminder.Id}:{occAt.ToUniversalTime().ToUnixTimeSeconds() / 60}"
            : $"rem:{reminder.Id}";
        var isChecked = _checkedRowKeys.Contains(selectionKey);

        if (_reusableRowsByKey is not null &&
            _reusableRowsByKey.TryGetValue(selectionKey, out var existing) &&
            RowDisplayEquals(existing, reminder.Id, timeText, dayLabel, bodyText, detail, isCompleted, isPast,
                isSnoozed, snoozeLabel, snoozeToolTip, isDismissed, isRecurring, occurrenceAt,
                isFromGoogleCalendar, googleCalendarUrl, googleCalendarColorHex, googleCalendarOffsetMinutes))
        {
            existing.SetCheckedSilently(isChecked);
            existing.SelectionChanged = OnRowSelectionChanged;
            return existing;
        }

        var row = new ReminderRow(
            Id: reminder.Id,
            Time: timeText,
            DayLabel: dayLabel,
            Body: bodyText,
            Detail: detail,
            IsCompleted: isCompleted,
            IsPast: isPast,
            IsSnoozed: isSnoozed,
            SnoozeLabel: snoozeLabel,
            SnoozeToolTip: snoozeToolTip,
            IsDismissed: isDismissed,
            IsRecurring: isRecurring,
            OccurrenceAt: occurrenceAt,
            IsChecked: isChecked,
            IsFromGoogleCalendar: isFromGoogleCalendar,
            GoogleCalendarUrl: googleCalendarUrl,
            GoogleCalendarColorHex: googleCalendarColorHex,
            GoogleCalendarOffsetMinutes: googleCalendarOffsetMinutes);
        row.SelectionChanged = OnRowSelectionChanged;
        return row;
    }

    private static bool RowDisplayEquals(
        ReminderRow existing,
        string id,
        string time,
        string dayLabel,
        string body,
        string detail,
        bool isCompleted,
        bool isPast,
        bool isSnoozed,
        string? snoozeLabel,
        string? snoozeToolTip,
        bool isDismissed,
        bool isRecurring,
        DateTimeOffset? occurrenceAt,
        bool isFromGoogleCalendar,
        string? googleCalendarUrl,
        string? googleCalendarColorHex,
        int? googleCalendarOffsetMinutes) =>
        string.Equals(existing.Id, id, StringComparison.Ordinal) &&
        string.Equals(existing.Time, time, StringComparison.Ordinal) &&
        string.Equals(existing.DayLabel, dayLabel, StringComparison.Ordinal) &&
        string.Equals(existing.Body, body, StringComparison.Ordinal) &&
        string.Equals(existing.Detail, detail, StringComparison.Ordinal) &&
        existing.IsCompleted == isCompleted &&
        existing.IsPast == isPast &&
        existing.IsSnoozed == isSnoozed &&
        string.Equals(existing.SnoozeLabel, snoozeLabel, StringComparison.Ordinal) &&
        string.Equals(existing.SnoozeToolTip, snoozeToolTip, StringComparison.Ordinal) &&
        existing.IsDismissed == isDismissed &&
        existing.IsRecurring == isRecurring &&
        existing.OccurrenceAt == occurrenceAt &&
        existing.IsFromGoogleCalendar == isFromGoogleCalendar &&
        string.Equals(existing.GoogleCalendarUrl, googleCalendarUrl, StringComparison.Ordinal) &&
        string.Equals(existing.GoogleCalendarColorHex, googleCalendarColorHex, StringComparison.Ordinal) &&
        existing.GoogleCalendarOffsetMinutes == googleCalendarOffsetMinutes;

    private void OnRowSelectionChanged(ReminderRow row, bool isChecked)
    {
        if (isChecked)
        {
            _checkedRowKeys.Add(row.SelectionKey);
        }
        else
        {
            _checkedRowKeys.Remove(row.SelectionKey);
        }

        _checkedAnchorKey = row.SelectionKey;
        NotifyCheckedStateChanged();
    }

    public void ToggleRowSelection(ReminderRow? row, bool extendRange = false)
    {
        if (row is null)
        {
            return;
        }

        var targetState = !row.IsChecked;

        if (extendRange && _checkedAnchorKey is not null)
        {
            var visualRows = ShowRecurringSection
                ? NonRecurringRows.Concat(RecurringRows).ToList()
                : NonRecurringRows.ToList();
            var anchorIndex = visualRows.FindIndex(r => string.Equals(r.SelectionKey, _checkedAnchorKey, StringComparison.Ordinal));
            var targetIndex = visualRows.IndexOf(row);
            if (anchorIndex >= 0 && targetIndex >= 0)
            {
                var start = Math.Min(anchorIndex, targetIndex);
                var end = Math.Max(anchorIndex, targetIndex);
                for (var i = start; i <= end; i++)
                {
                    var item = visualRows[i];
                    item.SetCheckedSilently(targetState);
                    if (targetState)
                    {
                        _checkedRowKeys.Add(item.SelectionKey);
                    }
                    else
                    {
                        _checkedRowKeys.Remove(item.SelectionKey);
                    }
                }

                NotifyCheckedStateChanged();
                return;
            }
        }

        row.IsChecked = targetState;
    }

    [RelayCommand]
    public void ToggleSelectAllVisible()
    {
        if (_allRows.Count == 0)
        {
            return;
        }

        if (AllVisibleRowsChecked)
        {
            ClearCheckedRows();
            return;
        }

        while (HasMorePastRows)
        {
            LoadMorePastRows();
        }

        while (HasMoreRows)
        {
            LoadMoreRows();
        }

        _checkedRowKeys.Clear();
        foreach (var row in _allRows)
        {
            _checkedRowKeys.Add(row.SelectionKey);
            row.SetCheckedSilently(true);
        }

        NotifyCheckedStateChanged();
    }

    [RelayCommand]
    public void ClearCheckedRows()
    {
        if (_checkedRowKeys.Count == 0 && _allRows.All(static r => !r.IsChecked))
        {
            return;
        }

        _checkedRowKeys.Clear();
        _checkedAnchorKey = null;
        foreach (var row in _allNonRecurringRows)
        {
            row.SetCheckedSilently(false);
        }
        foreach (var row in _allRecurringRows)
        {
            row.SetCheckedSilently(false);
        }

        NotifyCheckedStateChanged();
    }

    private void PruneCheckedRowsToCurrentView()
    {
        if (_checkedRowKeys.Count == 0)
        {
            return;
        }

        var validKeys = _allRows.Select(static r => r.SelectionKey).ToHashSet(StringComparer.Ordinal);
        _checkedRowKeys.RemoveWhere(k => !validKeys.Contains(k));
        if (_checkedAnchorKey is not null && !validKeys.Contains(_checkedAnchorKey))
        {
            _checkedAnchorKey = null;
        }
    }

    private void NotifyCheckedStateChanged()
    {
        OnPropertyChanged(nameof(CheckedRowsCount));
        OnPropertyChanged(nameof(HasCheckedRows));
        OnPropertyChanged(nameof(AllVisibleRowsChecked));
        OnPropertyChanged(nameof(SomeButNotAllVisibleRowsChecked));
        OnPropertyChanged(nameof(CheckedSummaryText));
        OnPropertyChanged(nameof(SelectAllLabelText));
        OnPropertyChanged(nameof(BulkDeleteButtonText));
        OnPropertyChanged(nameof(SelectAllToolTip));
        NotifySelectionToolbarChanged();
    }

    private void UpdateListSummary()
    {
        var total = _allNonRecurringRows.Count + _allRecurringRows.Count;
        if (HasSearchQuery)
        {
            ListSummary = total == 1 ? "1 match" : $"{total} matches";
        }
        else
        {
            ListSummary = total == 1 ? "1 reminder" : $"{total} reminders";
        }
    }

    internal Dictionary<string, string>? BuildDeviceLookup()
    {
        if (devices.Items.Count == 0)
        {
            return null;
        }

        var lookup = new Dictionary<string, string>(devices.Items.Count, StringComparer.Ordinal);
        foreach (var device in devices.Items)
        {
            if (!string.IsNullOrEmpty(device.DisplayName))
            {
                lookup[device.Id] = device.DisplayName;
            }
        }

        return lookup;
    }

    /// <summary>"all PCs", or the names of the ones it was aimed at.</summary>
    internal string DescribeTargets(IReadOnlyList<string>? deviceIds, IReadOnlyDictionary<string, string>? lookup = null)
    {
        if (deviceIds is null || deviceIds.Count == 0)
        {
            return "all PCs";
        }

        var names = new List<string>(deviceIds.Count);
        foreach (var id in deviceIds)
        {
            var name = lookup is not null
                ? (lookup.TryGetValue(id, out var found) ? found : null)
                : devices.Items.FirstOrDefault(d => d.Id == id)?.DisplayName;

            if (!string.IsNullOrEmpty(name))
            {
                names.Add(name);
            }
        }

        // A device that has since been revoked is no longer in the list; saying
        // how many are left is better than silently naming fewer PCs than the
        // reminder actually has.
        return names.Count == 0 ? "a PC that has been removed" : Recurrence.JoinNaturally(names);
    }

    internal static string Describe(DateOnly date)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        return date == today ? "Today"
            : date == today.AddDays(1) ? "Tomorrow"
            : date == today.AddDays(-1) ? "Yesterday"
            : date.ToString("ddd d MMM", CultureInfo.CurrentCulture);
    }

    // ── the form ─────────────────────────────────────────────────────────────

    partial void OnRepeatChanged(RepeatKind value)
    {
        foreach (var opt in IntervalChoiceItems)
        {
            opt.RefreshLabel(value);
        }

        if (value == RepeatKind.Once)
        {
            foreach (var day in RepeatDays)
            {
                day.IsOn = false;
            }

            EndMode = RepeatEndMode.Never;
        }
        else if (value == RepeatKind.Weekly && RepeatDays.All(d => !d.IsOn))
        {
            var targetDay = DateOnly.FromDateTime(NewDate).DayOfWeek;
            var match = RepeatDays.FirstOrDefault(d => d.Day == targetDay);
            if (match is not null)
            {
                match.IsOn = true;
            }
        }
    }

    partial void OnIntervalWeeksChanged(int value)
    {
        if (value > 0 && IntervalChoiceItems.All(o => o.Value != value))
        {
            var opt = new IntervalOption { Value = value };
            opt.RefreshLabel(Repeat);
            IntervalChoiceItems.Insert(IntervalChoiceItems.TakeWhile(o => o.Value < value).Count(), opt);
        }
    }

    partial void OnOccurrenceCountChanged(int value)
    {
        if (value > 0 && !OccurrenceCountOptions.Contains(value))
        {
            OccurrenceCountOptions.Insert(OccurrenceCountOptions.TakeWhile(c => c < value).Count(), value);
        }
    }

    partial void OnEndModeChanged(RepeatEndMode value)
    {
        if (value == RepeatEndMode.OnDate)
        {
            Until ??= DefaultUntilFor(Repeat, IntervalWeeks, NewDate);
        }
        else
        {
            Until = null;
        }
    }

    private static DateTime DefaultUntilFor(RepeatKind kind, int interval, DateTime startDate)
    {
        var baseDate = startDate.Date;
        var step = Math.Max(interval, 1);
        return kind switch
        {
            RepeatKind.Hourly or RepeatKind.Daily => baseDate.AddDays(Math.Max(7, step * 5)),
            RepeatKind.Monthly => baseDate.AddMonths(Math.Max(6, step * 3)),
            RepeatKind.Yearly => baseDate.AddYears(step * 3),
            _ => baseDate.AddMonths(Math.Max(1, step)),
        };
    }

    [RelayCommand]
    private void ToggleRepeatDay(DayToggle? day)
    {
        if (day is null)
        {
            return;
        }

        day.IsOn = !day.IsOn;

        if (RepeatDays.Any(d => d.IsOn) && Repeat != RepeatKind.Weekly)
        {
            Repeat = RepeatKind.Weekly;
        }

        OnPropertyChanged(nameof(ScheduleSummary));
    }

    [RelayCommand]
    private void SelectWeekdays() => SetDays(d => d is not (DayOfWeek.Saturday or DayOfWeek.Sunday));

    [RelayCommand]
    private void SelectAllDays() => SetDays(_ => true);

    private void SetDays(Func<DayOfWeek, bool> predicate)
    {
        foreach (var day in RepeatDays)
        {
            day.IsOn = predicate(day.Day);
        }

        Repeat = RepeatKind.Weekly;
        OnPropertyChanged(nameof(ScheduleSummary));
    }

    [RelayCommand]
    private void AddTime()
    {
        var latest = AllTimes().Max();
        var next = latest.AddHours(1);
        var timeStr = TimeFormatting.FormatTime(next, Use24HourClock);
        var item = new ExtraTimeItem { TimeText = timeStr };
        item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ScheduleSummary));
        ExtraTimes.Add(item);
        OnPropertyChanged(nameof(HasExtraTimes));
        OnPropertyChanged(nameof(ScheduleSummary));
    }

    [RelayCommand]
    private void RemoveTime(object? time)
    {
        if (time is ExtraTimeItem item)
        {
            ExtraTimes.Remove(item);
            OnPropertyChanged(nameof(HasExtraTimes));
            OnPropertyChanged(nameof(ScheduleSummary));
        }
    }

    [RelayCommand]
    private void SetTime(string? time)
    {
        if (!string.IsNullOrWhiteSpace(time))
        {
            NewTime = time;
        }
    }

    private List<TimeOnly> AllTimes()
    {
        var times = new List<TimeOnly>();

        if (TimeFormatting.TryParse(NewTime, out var primary))
        {
            times.Add(primary);
        }

        foreach (var extra in ExtraTimes)
        {
            if (TimeFormatting.TryParse(extra.TimeText, out var t))
            {
                times.Add(t);
            }
        }

        return times.Count == 0 ? [new TimeOnly(9, 0)] : times.Distinct().Order().ToList();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(NewBody))
        {
            ShowStatus("Type the reminder first.", true);
            return;
        }

        if (!TimeFormatting.TryParse(NewTime, out _))
        {
            ShowStatus(Use24HourClock ? "That time is not valid. Use HH:mm." : "That time is not valid. Use hh:mm AM/PM.", true);
            return;
        }

        if (Repeat == RepeatKind.Weekly && RepeatDays.All(d => !d.IsOn))
        {
            ShowStatus("Pick at least one day.", true);
            return;
        }

        var date = DateOnly.FromDateTime(NewDate);
        int? effectiveCount = IsRepeating && EndMode == RepeatEndMode.AfterOccurrences
            ? Math.Max(1, OccurrenceCount)
            : null;
        var rrule = Recurrence.ToRrule(
            Repeat,
            RepeatDays.Where(d => d.IsOn).Select(d => d.Day).ToList(),
            IntervalWeeks,
            date,
            effectiveCount);

        var timezone = ResolveLocalIanaTimezone();

        var until = rrule is not null && EndMode == RepeatEndMode.OnDate && Until is { } end
            ? SafeLocalToDateTimeOffset(end.Date.AddDays(1).AddSeconds(-1))
            : (DateTimeOffset?)null;

        // Null means every PC, which is also what a server without the
        // capability does with any reminder it is sent.
        var deviceIds = IsTargetable && !ShowOnAllPcs
            ? Targets.Where(t => t.IsChosen).Select(t => t.DeviceId).ToList()
            : null;

        if (deviceIds is { Count: 0 })
        {
            ShowStatus("Pick at least one PC, or choose All PCs.", true);
            return;
        }

        var bodyText = NewBody.Trim();
        var allTimes = AllTimes();

        if (IsEditing && !string.IsNullOrEmpty(EditingReminderId))
        {
            var editingId = EditingReminderId;
            var previous = Items.FirstOrDefault(r => r.Id == editingId);
            var dueUtc = ToUtcDueAt(date, allTimes[0]);
            var updateReq = new UpdateReminderRequest(
                Body: bodyText,
                DueAt: dueUtc,
                Timezone: timezone,
                Rrule: rrule ?? string.Empty,
                RecurrenceUntil: until,
                DeviceIds: deviceIds,
                ClearDeviceIds: deviceIds is null && previous?.DeviceIds is { Count: > 0 } ? true : null);

            var localUpdated = new ReminderResponse(
                Id: editingId,
                Body: bodyText,
                DueAt: dueUtc,
                DueLocalTime: allTimes[0].ToString("HH:mm", CultureInfo.InvariantCulture),
                Timezone: timezone,
                Rrule: rrule,
                RecurrenceUntil: until,
                IsCompleted: previous?.IsCompleted ?? false,
                CompletedAt: previous?.CompletedAt,
                CreatedAt: previous?.CreatedAt ?? DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                DeviceIds: deviceIds,
                Source: previous?.Source,
                ExternalUrl: previous?.ExternalUrl,
                ColorHex: previous?.ColorHex,
                EventOffsetMinutes: previous?.EventOffsetMinutes);

            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(editingId) && !_inFlightCreates.ContainsKey(editingId))
            {
                offlineStore.EnqueueUpdate(editingId, updateReq, localUpdated);
                CancelEdit();
                UpsertItem(localUpdated);
                ShowStatus("Reminder updated offline · will sync when connected.", false);
                return;
            }

            // Apply optimistic update synchronously before awaiting HTTP so the editor
            // closes and the list/calendar/week update instantaneously.
            CancelEdit();
            offlineStore?.UpsertCachedReminder(localUpdated);
            UpsertItem(localUpdated);

            if (previous is not null)
            {
                ShowStatus("Reminder updated.", false, async () =>
                {
                    var revertTargetId = await ResolveTargetReminderIdAsync(editingId);
                    var revertReq = new UpdateReminderRequest(
                        Body: previous.Body,
                        DueAt: previous.DueAt,
                        Timezone: previous.Timezone,
                        Rrule: previous.Rrule ?? string.Empty,
                        RecurrenceUntil: previous.RecurrenceUntil,
                        DeviceIds: previous.DeviceIds,
                        ClearDeviceIds: previous.DeviceIds is null && localUpdated.DeviceIds is { Count: > 0 } ? true : null);
                    var reverted = await api.UpdateReminderAsync(revertTargetId, revertReq);
                    if (reverted is not null)
                    {
                        offlineStore?.UpsertCachedReminder(reverted);
                        UpsertItem(reverted);
                        ShowStatus("Changes undone.", false);
                    }
                });
            }
            else
            {
                ShowStatus("Reminder updated.", false);
            }

            var mutationLock = GetReminderMutationLock(editingId);
            await mutationLock.WaitAsync();
            try
            {
                var targetId = await ResolveTargetReminderIdAsync(editingId);
                if (offlineStore is not null && ReminderOfflineStore.IsLocalId(targetId))
                {
                    offlineStore.EnqueueUpdate(targetId, updateReq, localUpdated with { Id = targetId });
                    ShowStatus("Reminder updated offline · will sync when connected.", false);
                    return;
                }

                var updated = await api.UpdateReminderAsync(targetId, updateReq);
                if (updated is not null)
                {
                    offlineStore?.UpsertCachedReminder(updated);
                    UpsertItem(updated);
                }
            }
            catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
            {
                var targetId = await ResolveTargetReminderIdAsync(editingId);
                offlineStore.EnqueueUpdate(targetId, updateReq, localUpdated with { Id = targetId });
                ShowStatus("Reminder updated offline · will sync when connected.", false);
            }
            catch (PcConnectApiException ex)
            {
                if (previous is not null)
                {
                    offlineStore?.UpsertCachedReminder(previous);
                    UpsertItem(previous);
                }
                ShowStatus(ex.Message, true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (previous is not null)
                {
                    offlineStore?.UpsertCachedReminder(previous);
                    UpsertItem(previous);
                }
                ShowStatus("Could not reach the PCConnect server.", true);
            }
            catch (Exception ex)
            {
                if (previous is not null)
                {
                    offlineStore?.UpsertCachedReminder(previous);
                    UpsertItem(previous);
                }
                logger.LogWarning(ex, "Reminder update failed unexpectedly");
                ShowStatus("Could not update that reminder.", true);
            }
            finally
            {
                mutationLock.Release();
            }
            return;
        }

        // The local wall time the user typed is converted to a UTC
        // instant here, with the machine's IANA zone travelling
        // alongside it. v1 stored a naive time and fired it at UK time
        // for everybody (S2-07).
        CreateReminderRequest BuildCreateRequest(TimeOnly time) => new(
            bodyText,
            ToUtcDueAt(date, time),
            timezone,
            rrule,
            until,
            deviceIds);

        var nowUtc = DateTimeOffset.UtcNow;
        var entries = allTimes.Select(time =>
        {
            var localId = ReminderOfflineStore.CreateLocalId();
            var req = BuildCreateRequest(time);
            var optimistic = new ReminderResponse(
                Id: localId,
                Body: req.Body,
                DueAt: req.DueAt,
                DueLocalTime: time.ToString("HH:mm", CultureInfo.InvariantCulture),
                Timezone: req.Timezone ?? timezone,
                Rrule: req.Rrule,
                RecurrenceUntil: req.RecurrenceUntil,
                IsCompleted: false,
                CompletedAt: null,
                CreatedAt: nowUtc,
                UpdatedAt: nowUtc,
                DeviceIds: req.DeviceIds);
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightCreates[localId] = tcs.Task;
            return (LocalId: localId, Request: req, Optimistic: optimistic, Tcs: tcs);
        }).ToList();

        // Clear the form and show the new reminder(s) immediately before sending HTTP.
        ResetScheduleFields();
        UpsertItems(entries.Select(static e => e.Optimistic).ToList());
        ShowStatus(entries.Count == 1 ? "Reminder added." : $"{entries.Count} reminders added.", false);

        var createdIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (entries.Count == 1)
            {
                var entry = entries[0];
                var created = await api.CreateReminderAsync(entry.Request);
                if (created is not null)
                {
                    createdIds.Add(entry.LocalId);
                    offlineStore?.UpsertCachedReminder(created);
                    ReconcileOptimisticCreate(entry.LocalId, created);
                    entry.Tcs.TrySetResult(created.Id);
                }
                else
                {
                    entry.Tcs.TrySetResult(null);
                }
            }
            else
            {
                _ = await api.GetAccessTokenAsync();
                var results = await Task.WhenAll(entries.Select(async entry =>
                {
                    var created = await api.CreateReminderAsync(entry.Request);
                    return (Entry: entry, Created: created);
                }));

                foreach (var (entry, created) in results)
                {
                    if (created is not null)
                    {
                        createdIds.Add(entry.LocalId);
                        offlineStore?.UpsertCachedReminder(created);
                        ReconcileOptimisticCreate(entry.LocalId, created);
                        entry.Tcs.TrySetResult(created.Id);
                    }
                    else
                    {
                        entry.Tcs.TrySetResult(null);
                    }
                }
            }
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            foreach (var entry in entries)
            {
                if (!createdIds.Contains(entry.LocalId))
                {
                    offlineStore.EnqueueCreate(entry.Optimistic, entry.Request);
                    entry.Tcs.TrySetResult(null);
                }
            }

            ShowStatus(
                entries.Count == 1
                    ? "Reminder saved offline · will sync when connected."
                    : $"{entries.Count} reminders saved offline · will sync when connected.",
                false);
        }
        catch (PcConnectApiException ex)
        {
            foreach (var entry in entries)
            {
                if (!createdIds.Contains(entry.LocalId))
                {
                    RemoveItem(entry.LocalId);
                    entry.Tcs.TrySetResult(null);
                }
            }
            ShowStatus(ex.Message, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            foreach (var entry in entries)
            {
                if (!createdIds.Contains(entry.LocalId))
                {
                    RemoveItem(entry.LocalId);
                    entry.Tcs.TrySetResult(null);
                }
            }
            ShowStatus("Could not reach the PCConnect server.", true);
        }
        catch (Exception ex)
        {
            foreach (var entry in entries)
            {
                if (!createdIds.Contains(entry.LocalId))
                {
                    RemoveItem(entry.LocalId);
                    entry.Tcs.TrySetResult(null);
                }
            }
            logger.LogWarning(ex, "Reminder creation failed unexpectedly");
            ShowStatus("Could not save that reminder.", true);
        }
        finally
        {
            foreach (var entry in entries)
            {
                _inFlightCreates.TryRemove(entry.LocalId, out _);
                entry.Tcs.TrySetResult(null);
            }
        }
    }

    internal static DateTimeOffset SafeLocalToDateTimeOffset(DateTime localWallTime)
    {
        var unspecified = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        var tz = TimeZoneInfo.Local;
        if (tz.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified));
    }

    private static DateTimeOffset ToUtcDueAt(DateOnly date, TimeOnly time) =>
        SafeLocalToDateTimeOffset(date.ToDateTime(time)).ToUniversalTime();

    private static string ResolveLocalIanaTimezone() =>
        TimeZoneInfo.Local.HasIanaId
            ? TimeZoneInfo.Local.Id
            : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "Etc/UTC";

    [RelayCommand]
    public void StartEdit(ReminderRow? row)
    {
        if (row is null)
        {
            return;
        }

        DismissStatus();

        var reminder = Items.FirstOrDefault(r => r.Id == row.Id);
        if (reminder is null)
        {
            return;
        }

        IsEditing = true;
        EditingReminderId = reminder.Id;
        NewBody = reminder.Body;

        var localDue = reminder.DueAt.ToLocalTime();
        NewDate = localDue.Date;
        NewTime = TimeFormatting.FormatTime(localDue, Use24HourClock);
        ExtraTimes.Clear();
        OnPropertyChanged(nameof(HasExtraTimes));

        var (kind, days, interval) = Recurrence.FromRrule(reminder.Rrule);
        foreach (var dayToggle in RepeatDays)
        {
            dayToggle.IsOn = days.Contains(dayToggle.Day);
        }
        Repeat = kind;
        IntervalWeeks = interval;

        if (Recurrence.ParseCount(reminder.Rrule) is { } count)
        {
            OccurrenceCount = count;
            EndMode = RepeatEndMode.AfterOccurrences;
        }
        else if (reminder.RecurrenceUntil is { } recUntil)
        {
            Until = recUntil.ToLocalTime().DateTime;
            EndMode = RepeatEndMode.OnDate;
        }
        else
        {
            EndMode = RepeatEndMode.Never;
            Until = null;
        }

        ApplyTargetSelection(reminder.DeviceIds);
        NotifyFormScheduleChanged();
        EditStarted?.Invoke();
    }

    public void RefreshUntouchedDefaultScheduleIfPast()
    {
        if (IsEditing ||
            !string.IsNullOrWhiteSpace(NewBody) ||
            ExtraTimes.Count > 0 ||
            Repeat != RepeatKind.Once ||
            !TimeFormatting.TryParse(NewTime, out var parsedTime))
        {
            return;
        }

        if (NewDate.Date.Add(parsedTime.ToTimeSpan()) <= DateTime.Now)
        {
            var next = DateTime.Now.AddHours(1);
            NewDate = next.Date;
            NewTime = TimeFormatting.FormatTime(new TimeOnly(next.Hour, 0), Use24HourClock);
        }
    }

    [RelayCommand]
    public void CancelEdit()
    {
        IsEditing = false;
        EditingReminderId = null;
        ResetScheduleFields();
        ApplyTargetSelection(null);
        DismissStatus();
        NotifyFormScheduleChanged();
    }

    private void ApplyTargetSelection(IReadOnlyList<string>? targetIds)
    {
        var hasTargets = targetIds is { Count: > 0 };
        ShowOnAllPcs = !hasTargets;
        foreach (var target in Targets)
        {
            target.IsChosen = hasTargets && targetIds!.Contains(target.DeviceId, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void NotifyFormScheduleChanged()
    {
        OnPropertyChanged(nameof(ScheduleSummary));
        OnPropertyChanged(nameof(DateLabel));
        OnPropertyChanged(nameof(PickedDateLabel));
    }

    private void ResetScheduleFields()
    {
        NewBody = string.Empty;
        ExtraTimes.Clear();
        OnPropertyChanged(nameof(HasExtraTimes));
        var nextDefault = DateTime.Now.AddHours(1);
        NewDate = nextDefault.Date;
        NewTime = TimeFormatting.FormatTime(nextDefault, Use24HourClock);
        Repeat = RepeatKind.Once;
        IntervalWeeks = 1;
        EndMode = RepeatEndMode.Never;
        OccurrenceCount = 5;
        Until = null;
        foreach (var day in RepeatDays)
        {
            day.IsOn = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task DeleteAsync(object? parameter)
    {
        if (parameter is ReminderRow { IsOccurrenceRow: true, OccurrenceAt: { } occurrenceAt } occurrenceRow)
        {
            await DeleteOccurrenceRowAsync(occurrenceRow, occurrenceAt);
            return;
        }

        var id = parameter switch
        {
            ReminderRow row => row.Id,
            string idString => idString,
            _ => EditingReminderId
        };

        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var snapshot = Items.FirstOrDefault(r => r.Id == id);
        var isRecurring = snapshot is not null && !string.IsNullOrWhiteSpace(snapshot.Rrule);
        var previousSnooze = snoozeService?.GetSnooze(id);

        snoozeService?.CancelSnooze(id);
        snoozeService?.ClearDismissed(id);

        if (EditingReminderId == id)
        {
            CancelEdit();
        }

        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(id) && !_inFlightCreates.ContainsKey(id))
        {
            offlineStore.EnqueueDelete(id, entireSeries: isRecurring);
            RemoveItem(id);
            ShowStatus("Reminder deleted.", false);
            return;
        }

        // Remove optimistically before awaiting HTTP so the UI updates in 0ms.
        offlineStore?.RemoveCachedReminder(id);
        RemoveItem(id);

        var resolvedId = id;
        ShowStatus("Reminder deleted.", false, async () =>
        {
            var undoId = await ResolveTargetReminderIdAsync(resolvedId);
            ReminderResponse? restored;
            try
            {
                restored = await api.RestoreReminderAsync(undoId);
            }
            catch (PcConnectApiException ex) when (
                snapshot is not null &&
                ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
            {
                var recreated = await api.CreateReminderAsync(new CreateReminderRequest(
                    snapshot.Body,
                    snapshot.DueAt,
                    snapshot.Timezone,
                    snapshot.Rrule,
                    snapshot.RecurrenceUntil,
                    snapshot.DeviceIds));
                restored = recreated is not null && snapshot.IsCompleted
                    ? (await api.CompleteReminderAsync(recreated.Id, true) ?? recreated)
                    : recreated;
            }

            if (restored is not null && isRecurring && snapshot is not null &&
                (restored.RecurrenceUntil != snapshot.RecurrenceUntil || restored.IsCompleted != snapshot.IsCompleted))
            {
                try
                {
                    var patched = await api.UpdateReminderAsync(restored.Id, new UpdateReminderRequest(
                        Rrule: snapshot.Rrule,
                        RecurrenceUntil: snapshot.RecurrenceUntil));
                    restored = patched ?? restored;
                    if (!snapshot.IsCompleted)
                    {
                        restored = await api.CompleteReminderAsync(restored.Id, false) ?? restored;
                    }
                }
                catch
                {
                    // Best-effort restore of pre-delete recurrence bounds.
                }
            }

            if (restored is not null)
            {
                if (previousSnooze is not null)
                {
                    var remaining = previousSnooze.SnoozedUntil - DateTimeOffset.Now;
                    if (remaining > TimeSpan.Zero)
                    {
                        snoozeService?.Snooze(restored.Id, restored.Body, restored.DueAt, remaining);
                    }
                }

                offlineStore?.UpsertCachedReminder(restored);
                UpsertItem(restored);
                ShowStatus("Reminder restored.", false);
            }
        });

        _inFlightFullDeletes.Add(id);
        try
        {
            resolvedId = await ResolveTargetReminderIdAsync(id);
            if (!string.Equals(resolvedId, id, StringComparison.Ordinal))
            {
                _inFlightFullDeletes.Add(resolvedId);
            }

            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(resolvedId))
            {
                offlineStore.EnqueueDelete(resolvedId, entireSeries: isRecurring);
                return;
            }

            await api.DeleteReminderAsync(resolvedId, entireSeries: isRecurring);
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueDelete(resolvedId, endedRecurringOptimistic: null, entireSeries: isRecurring);
            ShowStatus("Reminder deleted offline · will sync when connected.", false);
        }
        catch (PcConnectApiException ex)
        {
            if (snapshot is not null)
            {
                offlineStore?.UpsertCachedReminder(snapshot);
                UpsertItem(snapshot);
            }
            ShowStatus(ex.Message, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (snapshot is not null)
            {
                offlineStore?.UpsertCachedReminder(snapshot);
                UpsertItem(snapshot);
            }
            ShowStatus("Could not reach the PCConnect server.", true);
        }
        catch (Exception ex)
        {
            if (snapshot is not null)
            {
                offlineStore?.UpsertCachedReminder(snapshot);
                UpsertItem(snapshot);
            }
            logger.LogWarning(ex, "Reminder deletion failed unexpectedly");
            ShowStatus("Could not delete that reminder.", true);
        }
        finally
        {
            _inFlightFullDeletes.Remove(id);
            _inFlightFullDeletes.Remove(resolvedId);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task CancelFutureOccurrencesAsync(object? parameter)
    {
        var id = parameter switch
        {
            ReminderRow row => row.Id,
            string idString => idString,
            _ => EditingReminderId
        };

        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var snapshot = Items.FirstOrDefault(r => r.Id == id);
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Rrule))
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var isActiveWithPast = snapshot.DueAt <= nowUtc && !HasRecurringSeriesEnded(snapshot);
        var ended = isActiveWithPast
            ? snapshot with
            {
                RecurrenceUntil = nowUtc,
                IsCompleted = true,
                CompletedAt = snapshot.CompletedAt ?? nowUtc,
                UpdatedAt = nowUtc,
            }
            : null;
        var previousSnooze = snoozeService?.GetSnooze(id);

        snoozeService?.CancelSnooze(id);
        snoozeService?.ClearDismissed(id);

        if (EditingReminderId == id)
        {
            CancelEdit();
        }

        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(id) && !_inFlightCreates.ContainsKey(id))
        {
            if (ended is not null)
            {
                offlineStore.EnqueueUpdate(id, new UpdateReminderRequest(
                    Rrule: ended.Rrule,
                    RecurrenceUntil: ended.RecurrenceUntil), ended);
                offlineStore.EnqueueComplete(id, true, null, ended);
                UpsertItem(ended);
            }
            else
            {
                offlineStore.EnqueueDelete(id);
                RemoveItem(id);
            }

            ShowStatus("Future occurrences cancelled.", false);
            return;
        }

        // Apply optimistic cancellation synchronously before awaiting HTTP.
        if (ended is not null)
        {
            offlineStore?.UpsertCachedReminder(ended);
            UpsertItem(ended);
        }
        else
        {
            offlineStore?.RemoveCachedReminder(id);
            RemoveItem(id);
        }

        var resolvedId = id;
        ShowStatus("Future occurrences cancelled.", false, async () =>
        {
            var undoId = await ResolveTargetReminderIdAsync(resolvedId);
            ReminderResponse? restored = null;
            if (isActiveWithPast)
            {
                try
                {
                    restored = await api.UpdateReminderAsync(undoId, new UpdateReminderRequest(
                        Rrule: snapshot.Rrule,
                        RecurrenceUntil: snapshot.RecurrenceUntil));
                    if (restored is not null && !snapshot.IsCompleted)
                    {
                        restored = await api.CompleteReminderAsync(undoId, false) ?? restored;
                    }
                }
                catch
                {
                    // Fallback to restore if update failed.
                }
            }
            else
            {
                try
                {
                    restored = await api.RestoreReminderAsync(undoId);
                }
                catch (PcConnectApiException ex) when (
                    ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                {
                    var recreated = await api.CreateReminderAsync(new CreateReminderRequest(
                        snapshot.Body,
                        snapshot.DueAt,
                        snapshot.Timezone,
                        snapshot.Rrule,
                        snapshot.RecurrenceUntil,
                        snapshot.DeviceIds));
                    restored = recreated is not null && snapshot.IsCompleted
                        ? (await api.CompleteReminderAsync(recreated.Id, true) ?? recreated)
                        : recreated;
                }
            }

            if (restored is not null)
            {
                if (previousSnooze is not null)
                {
                    var remaining = previousSnooze.SnoozedUntil - DateTimeOffset.Now;
                    if (remaining > TimeSpan.Zero)
                    {
                        snoozeService?.Snooze(restored.Id, restored.Body, restored.DueAt, remaining);
                    }
                }

                offlineStore?.UpsertCachedReminder(restored);
                UpsertItem(restored);
                ShowStatus("Future occurrences restored.", false);
            }
        });

        try
        {
            resolvedId = await ResolveTargetReminderIdAsync(id);
            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(resolvedId))
            {
                offlineStore.EnqueueDelete(resolvedId, ended, entireSeries: false);
                ShowStatus("Future occurrences cancelled offline · will sync when connected.", false);
                return;
            }

            await api.DeleteReminderAsync(resolvedId, entireSeries: false);
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueDelete(resolvedId, ended, entireSeries: false);
            ShowStatus("Future occurrences cancelled offline · will sync when connected.", false);
        }
        catch (PcConnectApiException ex)
        {
            offlineStore?.UpsertCachedReminder(snapshot);
            UpsertItem(snapshot);
            ShowStatus(ex.Message, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            offlineStore?.UpsertCachedReminder(snapshot);
            UpsertItem(snapshot);
            ShowStatus("Could not reach the PCConnect server.", true);
        }
        catch (Exception ex)
        {
            offlineStore?.UpsertCachedReminder(snapshot);
            UpsertItem(snapshot);
            logger.LogWarning(ex, "Cancel future occurrences failed unexpectedly");
            ShowStatus("Could not update that recurring reminder.", true);
        }
    }

    private async Task DeleteOccurrenceRowAsync(ReminderRow row, DateTimeOffset occurrenceAt)
    {
        if (string.IsNullOrWhiteSpace(row.Id))
        {
            return;
        }

        TryGetOccurrence(row.Id, occurrenceAt, out var previousOcc);
        var previousStatus = previousOcc?.Status ?? (row.IsCompleted ? "completed" : "pending");
        var previousCompletedAt = previousOcc?.CompletedAt ?? (row.IsCompleted ? DateTimeOffset.UtcNow : null);
        var previousCustomBody = previousOcc?.CustomBody;
        var effectiveBody = previousOcc?.EffectiveBody ?? row.Body;

        snoozeService?.CancelOccurrenceSnooze(row.Id, occurrenceAt);

        var inflightKey = (row.Id, UtcMinuteKey(occurrenceAt));
        _inFlightOccurrenceDeletes.Add(inflightKey);

        UpsertOccurrence(new ReminderOccurrenceResponse(
            Id: previousOcc?.Id ?? 0,
            ReminderId: row.Id,
            OccursAt: occurrenceAt,
            Status: "skipped",
            CompletedAt: null,
            CustomBody: previousCustomBody,
            EffectiveBody: effectiveBody));

        try
        {
            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(row.Id) && !_inFlightCreates.ContainsKey(row.Id))
            {
                offlineStore.EnqueueDeleteOccurrence(row.Id, occurrenceAt);
                ShowStatus("Occurrence deleted offline · will sync when connected.", false);
                return;
            }

            var resolvedId = row.Id;
            ShowStatus("Occurrence deleted.", false, async () =>
            {
                var undoId = await ResolveTargetReminderIdAsync(resolvedId);
                var restoreStatus = string.Equals(previousStatus, "skipped", StringComparison.OrdinalIgnoreCase)
                    ? "pending"
                    : previousStatus;
                var restored = await api.UpdateReminderOccurrenceAsync(
                    undoId,
                    new UpdateReminderOccurrenceRequest(occurrenceAt, Status: restoreStatus));
                if (restored is not null)
                {
                    UpsertOccurrence(restored);
                }
                else
                {
                    UpsertOccurrence(new ReminderOccurrenceResponse(
                        Id: previousOcc?.Id ?? 0,
                        ReminderId: undoId,
                        OccursAt: occurrenceAt,
                        Status: restoreStatus,
                        CompletedAt: string.Equals(restoreStatus, "completed", StringComparison.OrdinalIgnoreCase)
                            ? previousCompletedAt
                            : null,
                        CustomBody: previousCustomBody,
                        EffectiveBody: effectiveBody));
                }
                ShowStatus("Occurrence restored.", false);
            });

            try
            {
                resolvedId = await ResolveTargetReminderIdAsync(row.Id);
                var skipped = await api.DeleteReminderOccurrenceAsync(resolvedId, occurrenceAt);
                if (skipped is not null)
                {
                    UpsertOccurrence(skipped);
                }
            }
            catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
            {
                offlineStore.EnqueueDeleteOccurrence(resolvedId, occurrenceAt);
                ShowStatus("Occurrence deleted offline · will sync when connected.", false);
            }
            catch (PcConnectApiException ex)
            {
                UpsertOccurrence(new ReminderOccurrenceResponse(
                    Id: previousOcc?.Id ?? 0,
                    ReminderId: resolvedId,
                    OccursAt: occurrenceAt,
                    Status: previousStatus,
                    CompletedAt: previousCompletedAt,
                    CustomBody: previousCustomBody,
                    EffectiveBody: effectiveBody));
                ShowStatus(ex.Message, true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                UpsertOccurrence(new ReminderOccurrenceResponse(
                    Id: previousOcc?.Id ?? 0,
                    ReminderId: resolvedId,
                    OccursAt: occurrenceAt,
                    Status: previousStatus,
                    CompletedAt: previousCompletedAt,
                    CustomBody: previousCustomBody,
                    EffectiveBody: effectiveBody));
                ShowStatus("Could not reach the PCConnect server.", true);
            }
            catch (Exception ex)
            {
                UpsertOccurrence(new ReminderOccurrenceResponse(
                    Id: previousOcc?.Id ?? 0,
                    ReminderId: resolvedId,
                    OccursAt: occurrenceAt,
                    Status: previousStatus,
                    CompletedAt: previousCompletedAt,
                    CustomBody: previousCustomBody,
                    EffectiveBody: effectiveBody));
                logger.LogWarning(ex, "Delete occurrence failed unexpectedly");
                ShowStatus("Could not delete that occurrence.", true);
            }
        }
        finally
        {
            _inFlightOccurrenceDeletes.Remove(inflightKey);
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var selectedRows = _allRows
            .Where(r => _checkedRowKeys.Contains(r.SelectionKey))
            .ToList();

        if (selectedRows.Count == 0)
        {
            return;
        }

        if (selectedRows.Count == 1)
        {
            ClearCheckedRows();
            IsSelectionMode = false;
            await DeleteAsync(selectedRows[0]);
            return;
        }

        var wholeReminderIds = selectedRows
            .Where(static r => !r.IsOccurrenceRow)
            .Select(static r => r.Id)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var wholeReminderSet = wholeReminderIds.ToHashSet(StringComparer.Ordinal);

        var occurrenceRows = selectedRows
            .Where(r => r.IsOccurrenceRow && r.OccurrenceAt.HasValue && !wholeReminderSet.Contains(r.Id))
            .GroupBy(static r => r.SelectionKey, StringComparer.Ordinal)
            .Select(static g => g.First())
            .ToList();

        var totalDeleted = wholeReminderIds.Count + occurrenceRows.Count;
        if (totalDeleted == 0)
        {
            ClearCheckedRows();
            IsSelectionMode = false;
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;

        // 1. Capture undo snapshots before mutating local state.
        var occurrenceSnapshots = new List<(
            string ReminderId,
            DateTimeOffset OccursAt,
            long ExistingOccId,
            string PreviousStatus,
            DateTimeOffset? PreviousCompletedAt,
            string? PreviousCustomBody,
            string EffectiveBody,
            (string ReminderId, long UtcMinute) InflightKey)>(occurrenceRows.Count);

        foreach (var occRow in occurrenceRows)
        {
            var occAt = occRow.OccurrenceAt!.Value;
            TryGetOccurrence(occRow.Id, occAt, out var prevOcc);
            var prevStatus = prevOcc?.Status ?? (occRow.IsCompleted ? "completed" : "pending");
            var prevCompletedAt = prevOcc?.CompletedAt ?? (occRow.IsCompleted ? nowUtc : null);
            var inflightKey = (occRow.Id, UtcMinuteKey(occAt));
            _inFlightOccurrenceDeletes.Add(inflightKey);
            snoozeService?.CancelOccurrenceSnooze(occRow.Id, occAt);

            occurrenceSnapshots.Add((
                ReminderId: occRow.Id,
                OccursAt: occAt,
                ExistingOccId: prevOcc?.Id ?? 0,
                PreviousStatus: prevStatus,
                PreviousCompletedAt: prevCompletedAt,
                PreviousCustomBody: prevOcc?.CustomBody,
                EffectiveBody: prevOcc?.EffectiveBody ?? occRow.Body,
                InflightKey: inflightKey));
        }

        var reminderSnapshots = new List<(
            string Id,
            ReminderResponse? Snapshot,
            bool IsRecurring,
            ReminderSnoozeInfo? PreviousSnooze,
            bool IsLocalId)>(wholeReminderIds.Count);

        foreach (var id in wholeReminderIds)
        {
            var snap = Items.FirstOrDefault(r => r.Id == id);
            var isRec = snap is not null && !string.IsNullOrWhiteSpace(snap.Rrule);
            var prevSnooze = snoozeService?.GetSnooze(id);
            snoozeService?.CancelSnooze(id);
            snoozeService?.ClearDismissed(id);

            if (EditingReminderId == id)
            {
                CancelEdit();
            }

            _inFlightFullDeletes.Add(id);

            reminderSnapshots.Add((
                Id: id,
                Snapshot: snap,
                IsRecurring: isRec,
                PreviousSnooze: prevSnooze,
                IsLocalId: offlineStore is not null && ReminderOfflineStore.IsLocalId(id)));
        }

        // 2. Clear selection and apply all optimistic mutations in one pass.
        _checkedRowKeys.Clear();
        _checkedAnchorKey = null;
        IsSelectionMode = false;

        var itemsMutated = false;
        var occurrencesMutated = false;

        foreach (var occ in occurrenceSnapshots)
        {
            var skipped = new ReminderOccurrenceResponse(
                Id: occ.ExistingOccId,
                ReminderId: occ.ReminderId,
                OccursAt: occ.OccursAt,
                Status: "skipped",
                CompletedAt: null,
                CustomBody: occ.PreviousCustomBody,
                EffectiveBody: occ.EffectiveBody);
            _occurrences[occ.InflightKey] = skipped;
            offlineStore?.UpsertOccurrences(occ.ReminderId, [skipped]);
            occurrencesMutated = true;
        }

        foreach (var rem in reminderSnapshots)
        {
            if (rem.IsLocalId)
            {
                offlineStore!.EnqueueDelete(rem.Id, entireSeries: rem.IsRecurring);
            }
            else
            {
                offlineStore?.RemoveCachedReminder(rem.Id);
            }

            var idx = FindItemIndex(rem.Id);
            if (idx >= 0)
            {
                RemoveOccurrencesForReminder(rem.Id);
                Items.RemoveAt(idx);
                itemsMutated = true;
            }
        }

        RebuildCalendar();
        RebuildRows();
        if (itemsMutated)
        {
            OnPropertyChanged(nameof(IsEditingActiveRecurring));
            ItemsChanged?.Invoke();
        }
        if (occurrencesMutated)
        {
            OccurrencesChanged?.Invoke();
        }

        // 3. Synchronise with the server (or enqueue offline on transient drop).
        IsBusy = true;
        var anyQueuedOffline = false;
        var firstError = (string?)null;

        try
        {
            var hasRemoteWork = occurrenceSnapshots.Any(o => offlineStore is null || !ReminderOfflineStore.IsLocalId(o.ReminderId))
                                || reminderSnapshots.Any(static r => !r.IsLocalId);
            if (hasRemoteWork)
            {
                try
                {
                    _ = await api.GetAccessTokenAsync();
                }
                catch
                {
                    // Individual calls below handle offline/auth errors uniformly
                }
            }

            using var throttler = new SemaphoreSlim(6, 6);
            var tasks = new List<Task>(occurrenceSnapshots.Count + reminderSnapshots.Count);

            foreach (var occ in occurrenceSnapshots)
            {
                if (offlineStore is not null && ReminderOfflineStore.IsLocalId(occ.ReminderId))
                {
                    offlineStore.EnqueueDeleteOccurrence(occ.ReminderId, occ.OccursAt);
                    anyQueuedOffline = true;
                    continue;
                }

                tasks.Add(Task.Run(async () =>
                {
                    await throttler.WaitAsync();
                    try
                    {
                        var skipped = await api.DeleteReminderOccurrenceAsync(occ.ReminderId, occ.OccursAt);
                        if (skipped is not null)
                        {
                            UiDispatcher.Run(() => UpsertOccurrence(skipped));
                        }
                    }
                    catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
                    {
                        offlineStore.EnqueueDeleteOccurrence(occ.ReminderId, occ.OccursAt);
                        anyQueuedOffline = true;
                    }
                    catch (PcConnectApiException ex)
                    {
                        Interlocked.CompareExchange(ref firstError, ex.Message, null);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        Interlocked.CompareExchange(ref firstError, "Could not reach the PCConnect server.", null);
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }));
            }

            foreach (var rem in reminderSnapshots)
            {
                if (rem.IsLocalId)
                {
                    anyQueuedOffline = true;
                    continue;
                }

                tasks.Add(Task.Run(async () =>
                {
                    await throttler.WaitAsync();
                    try
                    {
                        await api.DeleteReminderAsync(rem.Id, entireSeries: rem.IsRecurring);
                    }
                    catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
                    {
                        offlineStore.EnqueueDelete(rem.Id, endedRecurringOptimistic: null, entireSeries: rem.IsRecurring);
                        anyQueuedOffline = true;
                    }
                    catch (PcConnectApiException ex)
                    {
                        Interlocked.CompareExchange(ref firstError, ex.Message, null);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        Interlocked.CompareExchange(ref firstError, "Could not reach the PCConnect server.", null);
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }));
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks);
            }

            if (firstError is not null && !anyQueuedOffline)
            {
                ShowStatus(firstError, true);
                return;
            }

            var noun = wholeReminderIds.Count == 0
                ? "occurrences"
                : (occurrenceRows.Count == 0 ? "reminders" : "items");

            if (anyQueuedOffline)
            {
                ShowStatus($"{totalDeleted} {noun} deleted offline · will sync when connected.", false);
                return;
            }

            ShowStatus($"{totalDeleted} {noun} deleted.", false, async () =>
            {
                foreach (var occ in occurrenceSnapshots)
                {
                    var restoreStatus = string.Equals(occ.PreviousStatus, "skipped", StringComparison.OrdinalIgnoreCase)
                        ? "pending"
                        : occ.PreviousStatus;
                    var restoredOcc = await api.UpdateReminderOccurrenceAsync(
                        occ.ReminderId,
                        new UpdateReminderOccurrenceRequest(occ.OccursAt, Status: restoreStatus));
                    if (restoredOcc is not null)
                    {
                        UpsertOccurrence(restoredOcc);
                    }
                    else
                    {
                        UpsertOccurrence(new ReminderOccurrenceResponse(
                            Id: occ.ExistingOccId,
                            ReminderId: occ.ReminderId,
                            OccursAt: occ.OccursAt,
                            Status: restoreStatus,
                            CompletedAt: string.Equals(restoreStatus, "completed", StringComparison.OrdinalIgnoreCase)
                                ? occ.PreviousCompletedAt
                                : null,
                            CustomBody: occ.PreviousCustomBody,
                            EffectiveBody: occ.EffectiveBody));
                    }
                }

                foreach (var rem in reminderSnapshots.Where(static r => !r.IsLocalId))
                {
                    ReminderResponse? restored;
                    try
                    {
                        restored = await api.RestoreReminderAsync(rem.Id);
                    }
                    catch (PcConnectApiException ex) when (
                        rem.Snapshot is { } snap &&
                        ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                    {
                        var recreated = await api.CreateReminderAsync(new CreateReminderRequest(
                            snap.Body,
                            snap.DueAt,
                            snap.Timezone,
                            snap.Rrule,
                            snap.RecurrenceUntil,
                            snap.DeviceIds));
                        restored = recreated is not null && snap.IsCompleted
                            ? (await api.CompleteReminderAsync(recreated.Id, true) ?? recreated)
                            : recreated;
                    }

                    if (restored is not null && rem.IsRecurring && rem.Snapshot is { } recSnap &&
                        (restored.RecurrenceUntil != recSnap.RecurrenceUntil || restored.IsCompleted != recSnap.IsCompleted))
                    {
                        try
                        {
                            var patched = await api.UpdateReminderAsync(restored.Id, new UpdateReminderRequest(
                                Rrule: recSnap.Rrule,
                                RecurrenceUntil: recSnap.RecurrenceUntil));
                            restored = patched ?? restored;
                            if (!recSnap.IsCompleted)
                            {
                                restored = await api.CompleteReminderAsync(restored.Id, false) ?? restored;
                            }
                        }
                        catch
                        {
                            // Best-effort undo for recurring series bounds.
                        }
                    }

                    if (restored is not null)
                    {
                        if (rem.PreviousSnooze is not null)
                        {
                            var remaining = rem.PreviousSnooze.SnoozedUntil - DateTimeOffset.Now;
                            if (remaining > TimeSpan.Zero)
                            {
                                snoozeService?.Snooze(restored.Id, restored.Body, restored.DueAt, remaining);
                            }
                        }

                        offlineStore?.UpsertCachedReminder(restored);
                        UpsertItem(restored);
                    }
                }

                var restoredLabel = wholeReminderIds.Count == 0
                    ? "Occurrences restored."
                    : (occurrenceRows.Count == 0 ? "Reminders restored." : "Items restored.");
                ShowStatus(restoredLabel, false);
            });
        }
        finally
        {
            foreach (var occ in occurrenceSnapshots)
            {
                _inFlightOccurrenceDeletes.Remove(occ.InflightKey);
            }
            foreach (var rem in reminderSnapshots)
            {
                _inFlightFullDeletes.Remove(rem.Id);
            }
            IsBusy = false;
        }
    }

    public Func<ReminderRow, Task<ReopenChoice>>? RequestReopenChoice { get; set; }

    public async Task RescheduleForTodayAsync(string reminderId)
    {
        var previousSnooze = snoozeService?.GetSnooze(reminderId);

        snoozeService?.CancelSnooze(reminderId);
        snoozeService?.ClearDismissed(reminderId);

        var item = Items.FirstOrDefault(r => r.Id == reminderId);
        if (item is null)
        {
            return;
        }

        try
        {
            var now = DateTime.Now;
            var today = DateOnly.FromDateTime(now.Date);
            if (!TimeOnly.TryParse(item.DueLocalTime, CultureInfo.CurrentCulture, out var time))
            {
                time = TimeOnly.FromDateTime(now.AddHours(1));
            }

            var localCandidate = SafeLocalToDateTimeOffset(today.ToDateTime(time)).DateTime;
            if (localCandidate <= now)
            {
                localCandidate = DateTime.SpecifyKind(now.AddHours(1), DateTimeKind.Local);
            }

            var dueUtc = SafeLocalToDateTimeOffset(localCandidate).ToUniversalTime();
            var updateReq = new UpdateReminderRequest(
                Body: item.Body,
                DueAt: dueUtc,
                Timezone: item.Timezone,
                Rrule: item.Rrule ?? string.Empty,
                RecurrenceUntil: item.RecurrenceUntil,
                DeviceIds: item.DeviceIds);

            ReminderResponse BuildOptimisticRescheduled() => item with
            {
                DueAt = dueUtc,
                DueLocalTime = TimeOnly.FromDateTime(localCandidate).ToString("HH:mm", CultureInfo.InvariantCulture),
                IsCompleted = false,
                CompletedAt = null,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            var optimistic = BuildOptimisticRescheduled();
            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.Id) && !_inFlightCreates.ContainsKey(item.Id))
            {
                offlineStore.EnqueueUpdate(item.Id, updateReq, optimistic);
                offlineStore.EnqueueComplete(item.Id, false, null, optimistic);
                UpsertItem(optimistic);
                ShowStatus($"Reminder rescheduled offline for today at {TimeFormatting.FormatTime(localCandidate, Use24HourClock)} · will sync when connected.", false);
                return;
            }

            // Apply optimistic reschedule synchronously before awaiting HTTP.
            offlineStore?.UpsertCachedReminder(optimistic);
            UpsertItem(optimistic);
            var resolvedId = item.Id;
            ShowStatus(
                $"Reminder rescheduled for today at {TimeFormatting.FormatTime(localCandidate, Use24HourClock)}.",
                false,
                async () =>
                {
                    var undoId = await ResolveTargetReminderIdAsync(resolvedId);
                    var revertReq = new UpdateReminderRequest(
                        Body: item.Body,
                        DueAt: item.DueAt,
                        Timezone: item.Timezone,
                        Rrule: item.Rrule ?? string.Empty,
                        RecurrenceUntil: item.RecurrenceUntil,
                        DeviceIds: item.DeviceIds);
                    var reverted = await api.UpdateReminderAsync(undoId, revertReq);
                    if (reverted is not null)
                    {
                        if (item.IsCompleted)
                        {
                            reverted = await api.CompleteReminderAsync(undoId, true) ?? reverted;
                        }

                        if (previousSnooze is not null)
                        {
                            var remaining = previousSnooze.SnoozedUntil - DateTimeOffset.Now;
                            if (remaining > TimeSpan.Zero)
                            {
                                snoozeService?.Snooze(reverted.Id, reverted.Body, reverted.DueAt, remaining);
                            }
                        }

                        offlineStore?.UpsertCachedReminder(reverted);
                        UpsertItem(reverted);
                        ShowStatus("Changes undone.", false);
                    }
                });

            try
            {
                resolvedId = await ResolveTargetReminderIdAsync(item.Id);
                var updated = await api.UpdateReminderAsync(resolvedId, updateReq);
                if (updated is not null)
                {
                    var reopened = item.IsCompleted ? await api.CompleteReminderAsync(resolvedId, false) : null;
                    var finalItem = reopened ?? updated;
                    offlineStore?.UpsertCachedReminder(finalItem);
                    UpsertItem(finalItem);
                }
            }
            catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
            {
                offlineStore.EnqueueUpdate(resolvedId, updateReq, optimistic with { Id = resolvedId });
                offlineStore.EnqueueComplete(resolvedId, false, null, optimistic with { Id = resolvedId });
                ShowStatus($"Reminder rescheduled offline for today at {TimeFormatting.FormatTime(localCandidate, Use24HourClock)} · will sync when connected.", false);
            }
            catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
            {
                offlineStore?.UpsertCachedReminder(item);
                UpsertItem(item);
                ShowStatus("Could not reschedule that reminder.", true);
                logger.LogWarning(ex, "Reschedule failed");
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            ShowStatus("Could not reschedule that reminder.", true);
            logger.LogWarning(ex, "Reschedule failed");
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CompleteAsync(object? parameter)
    {
        if (parameter is ReminderRow { IsOccurrenceRow: true, OccurrenceAt: { } occurrenceAt } occurrenceRow)
        {
            await ToggleOccurrenceRowCompleteAsync(occurrenceRow, occurrenceAt);
            return;
        }

        var row = parameter as ReminderRow;
        var id = row?.Id ?? parameter as string;
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        row ??= Rows.FirstOrDefault(r => r.Id == id);
        var item = Items.FirstOrDefault(r => r.Id == id);
        if (row is null && item is null)
        {
            return;
        }

        var wasCompleted = row?.IsCompleted ?? item!.IsCompleted;
        var isPast = row?.IsPast ?? (item!.DueAt <= DateTimeOffset.UtcNow || item.IsCompleted);

        snoozeService?.CancelSnooze(id);
        snoozeService?.ClearDismissed(id);

        if (wasCompleted && isPast && RequestReopenChoice is not null)
        {
            var promptRow = row ?? new ReminderRow(
                id,
                TimeFormatting.FormatTime(item!.DueAt.ToLocalTime(), Use24HourClock),
                string.Empty,
                item.Body,
                DescribeTargets(item.DeviceIds),
                wasCompleted,
                isPast,
                IsRecurring: !string.IsNullOrEmpty(item.Rrule));

            var choice = await RequestReopenChoice(promptRow);
            if (choice == ReopenChoice.Cancel)
            {
                return;
            }

            if (choice == ReopenChoice.RescheduleForToday)
            {
                await RescheduleForTodayAsync(id);
                return;
            }
        }

        var optimistic = item is not null
            ? item with
            {
                IsCompleted = !wasCompleted,
                CompletedAt = !wasCompleted ? DateTimeOffset.UtcNow : null,
                UpdatedAt = DateTimeOffset.UtcNow,
            }
            : null;

        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(id) && optimistic is not null)
        {
            offlineStore.EnqueueComplete(id, !wasCompleted, null, optimistic);
            UpsertItem(optimistic);
            ShowStatus(wasCompleted ? "Reminder reopened offline · will sync when connected." : "Reminder completed offline · will sync when connected.", false);
            return;
        }

        if (optimistic is not null)
        {
            UpsertItem(optimistic);
            ShowStatus(wasCompleted ? "Reminder reopened." : "Reminder completed.", false);
        }

        try
        {
            var updated = await api.CompleteReminderAsync(id, !wasCompleted);
            if (updated is not null)
            {
                offlineStore?.UpsertCachedReminder(updated);
                UpsertItem(updated);
                if (optimistic is null)
                {
                    ShowStatus(wasCompleted ? "Reminder reopened." : "Reminder completed.", false);
                }
            }
        }
        catch (Exception ex) when (offlineStore is not null && optimistic is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueComplete(id, !wasCompleted, null, optimistic);
            ShowStatus(wasCompleted ? "Reminder reopened offline · will sync when connected." : "Reminder completed offline · will sync when connected.", false);
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            if (item is not null)
            {
                UpsertItem(item);
            }
            ShowStatus("Could not update that reminder.", true);
            logger.LogWarning(ex, "Reminder completion failed");
        }
    }

    private async Task ToggleOccurrenceRowCompleteAsync(ReminderRow row, DateTimeOffset occurrenceAt)
    {
        var nextStatus = row.IsCompleted ? "pending" : "completed";
        TryGetOccurrence(row.Id, occurrenceAt, out var existingOcc);
        snoozeService?.CancelOccurrenceSnooze(row.Id, occurrenceAt);

        UpsertOccurrence(new ReminderOccurrenceResponse(
            Id: existingOcc?.Id ?? 0,
            ReminderId: row.Id,
            OccursAt: occurrenceAt,
            Status: nextStatus,
            CompletedAt: nextStatus == "completed" ? DateTimeOffset.UtcNow : null,
            CustomBody: existingOcc?.CustomBody,
            EffectiveBody: existingOcc?.EffectiveBody ?? row.Body));

        var request = new UpdateReminderOccurrenceRequest(occurrenceAt, Status: nextStatus);
        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(row.Id))
        {
            offlineStore.EnqueueUpdateOccurrence(row.Id, request);
            ShowStatus(row.IsCompleted ? "Occurrence reopened offline · will sync when connected." : "Occurrence completed offline · will sync when connected.", false);
            return;
        }

        try
        {
            var updated = await api.UpdateReminderOccurrenceAsync(row.Id, request);
            if (updated is not null)
            {
                UpsertOccurrence(updated);
            }
            ShowStatus(row.IsCompleted ? "Occurrence reopened." : "Occurrence completed.", false);
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueUpdateOccurrence(row.Id, request);
            ShowStatus(row.IsCompleted ? "Occurrence reopened offline · will sync when connected." : "Occurrence completed offline · will sync when connected.", false);
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            ShowStatus("Could not update that occurrence.", true);
            logger.LogWarning(ex, "Occurrence completion toggle failed");
        }
    }

    /// <summary>
    /// Marks a reminder or recurring occurrence completed from the full-screen
    /// alert popup, succeeding optimistically offline and queuing for sync.
    /// </summary>
    public async Task CompleteFromAlertAsync(string reminderId, DateTimeOffset dueAt)
    {
        var work = ApplyOptimisticAlertCompletionsBatch([(reminderId, dueAt)]);
        if (work.Count > 0)
        {
            await SyncAlertCompletionAsync(work[0].ReminderId, work[0].DueAt, work[0].IsRecurring);
        }
    }

    /// <summary>
    /// Marks multiple reminders or recurring occurrences completed together from
    /// the batch catch-up overlay, applying all local optimistic updates in one
    /// immediate pass before syncing online or through the offline outbox.
    /// </summary>
    public async Task CompleteManyFromAlertAsync(IReadOnlyList<(string ReminderId, DateTimeOffset DueAt)> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var work = ApplyOptimisticAlertCompletionsBatch(items);

        ShowStatus(
            items.Count == 1 ? "Reminder completed." : $"{items.Count} reminders marked as complete.",
            false);

        using var throttler = new SemaphoreSlim(4, 4);
        await Task.WhenAll(work.Select(async w =>
        {
            await throttler.WaitAsync();
            try
            {
                await SyncAlertCompletionAsync(w.ReminderId, w.DueAt, w.IsRecurring);
            }
            finally
            {
                throttler.Release();
            }
        }));
    }

    private List<(string ReminderId, DateTimeOffset DueAt, bool IsRecurring)> ApplyOptimisticAlertCompletionsBatch(
        IReadOnlyList<(string ReminderId, DateTimeOffset DueAt)> items)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var work = new List<(string ReminderId, DateTimeOffset DueAt, bool IsRecurring)>(items.Count);
        var occurrenceUpdates = new List<ReminderOccurrenceResponse>();
        var itemUpdates = new List<ReminderResponse>();
        var itemsMutated = false;
        var occurrencesMutated = false;

        foreach (var (reminderId, dueAt) in items)
        {
            var existingIndex = FindItemIndex(reminderId);
            var item = existingIndex >= 0 ? Items[existingIndex] : null;
            var isRecurring = item is not null && !string.IsNullOrEmpty(item.Rrule);
            var inflightKey = (reminderId, UtcMinuteKey(dueAt));
            _inFlightAlertCompletions.Add(inflightKey);

            if (isRecurring)
            {
                TryGetOccurrence(reminderId, dueAt, out var existingOcc);
                var completedOcc = new ReminderOccurrenceResponse(
                    Id: existingOcc?.Id ?? 0,
                    ReminderId: reminderId,
                    OccursAt: existingOcc?.OccursAt ?? dueAt,
                    Status: "completed",
                    CompletedAt: nowUtc,
                    CustomBody: existingOcc?.CustomBody,
                    EffectiveBody: existingOcc?.EffectiveBody ?? item!.Body);

                if (existingOcc is null || !OccurrenceEquals(existingOcc, completedOcc))
                {
                    _occurrences[inflightKey] = completedOcc;
                    occurrenceUpdates.Add(completedOcc);
                    occurrencesMutated = true;
                }
            }
            else if (item is not null)
            {
                var optimistic = item with
                {
                    IsCompleted = true,
                    CompletedAt = nowUtc,
                    UpdatedAt = nowUtc,
                };
                itemUpdates.Add(optimistic);
                if (!ReminderEquals(item, optimistic))
                {
                    Items[existingIndex] = optimistic;
                    itemsMutated = true;
                }
            }

            work.Add((reminderId, dueAt, isRecurring));
        }

        if (occurrenceUpdates.Count > 0)
        {
            offlineStore?.UpsertOccurrencesBatch(occurrenceUpdates);
        }

        if (itemUpdates.Count > 0)
        {
            offlineStore?.UpsertCachedRemindersBatch(itemUpdates);
        }

        if (itemsMutated || occurrencesMutated)
        {
            RebuildCalendar();
            RebuildRows();
            if (itemsMutated)
            {
                OnPropertyChanged(nameof(IsEditingActiveRecurring));
                ItemsChanged?.Invoke();
            }
            if (occurrencesMutated)
            {
                OccurrencesChanged?.Invoke();
            }
        }

        return work;
    }

    private async Task SyncAlertCompletionAsync(string reminderId, DateTimeOffset dueAt, bool isRecurring)
    {
        var inflightKey = (reminderId, UtcMinuteKey(dueAt));
        try
        {
            if (offlineStore is not null && ReminderOfflineStore.IsLocalId(reminderId))
            {
                offlineStore.EnqueueComplete(reminderId, true, isRecurring ? dueAt : null);
                return;
            }

            try
            {
                var updated = await api.CompleteReminderAsync(reminderId, completed: true, occurrenceAt: dueAt);
                if (updated is not null)
                {
                    offlineStore?.UpsertCachedReminder(updated);
                    UpsertItem(updated);
                }
            }
            catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
            {
                offlineStore.EnqueueComplete(reminderId, true, isRecurring ? dueAt : null);
                logger.LogInformation("Queued offline completion for reminder {ReminderId}", reminderId);
            }
            catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Could not mark reminder {ReminderId} as done", reminderId);
            }
        }
        finally
        {
            _inFlightAlertCompletions.Remove(inflightKey);
        }
    }

    internal static bool HasRecurringSeriesEnded(ReminderResponse? reminder) =>
        ShellViewModel.HasRecurringSeriesEnded(reminder);
}
