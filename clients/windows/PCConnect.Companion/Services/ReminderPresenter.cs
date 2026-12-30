using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.Services;

/// <summary>
/// One due or missed reminder occurrence ready to be shown on the full-screen
/// reminder overlay.
/// </summary>
public sealed record DueAlertItem(
    string Key,
    string ReminderId,
    string Body,
    DateTimeOffset DueAt,
    bool IsRecurring,
    TimeSpan? SnoozedFor = null,
    DateTimeOffset? SnoozedAt = null,
    bool IsFromGoogleCalendar = false,
    string? GoogleCalendarColorHex = null,
    string? GoogleCalendarUrl = null);

/// <summary>
/// Shows the full-screen reminder overlay when one or more reminders are due —
/// including missed reminders that fell due while the PC was turned off, asleep,
/// or offline.
///
/// Enforces a strict single-window invariant so multiple overlays never stack
/// or overlap:
/// - 1 due item opens in Single-Reminder Mode.
/// - 2+ simultaneous/missed items open directly in Multi-Reminder List Mode.
/// - If another reminder comes due while an overlay is already open, it is
///   added straight onto the open overlay's reminder list in-place.
/// - If an alert arrives during the 140ms close animation, it waits for the
///   closing overlay to finish closing before opening cleanly.
/// </summary>
public sealed class ReminderPresenter(
    PcConnectRealtimeClient realtime,
    RemindersViewModel reminders,
    ShellViewModel shell,
    CompanionSettings settings,
    ReminderSnoozeService snoozeService,
    ILogger<ReminderPresenter> logger)
{
    private static readonly TimeSpan RecurringCatchUpWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan BurstCoalesceWindow = TimeSpan.FromMilliseconds(90);

    private readonly HashSet<string> _shownOccurrences = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownReminderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DueAlertItem> _pendingAlerts = new(StringComparer.OrdinalIgnoreCase);

    private DispatcherTimer? _localDueTimer;
    private DispatcherTimer? _coalesceTimer;
    private ReminderWindow? _activeWindow;
    private IntPtr _previousForegroundHwnd;
    private bool _isStarted;
    private bool _localEvalPending;

    /// <summary>
    /// Fired once the active reminder overlay has completely closed (and no
    /// buffered alerts are immediately replacing it).
    /// </summary>
    public event Action? AlertOverlayClosed;

    public Action<IReadOnlyList<DueAlertItem>>? ShowOverlayOverride { get; set; }

    public bool HasActiveOverlay =>
        _activeWindow is { IsClosed: false } || _pendingAlerts.Count > 0;

    public void NotifyConsoleShownBehindOverlay(Window consoleWindow)
    {
        var hwnd = new WindowInteropHelper(consoleWindow).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _previousForegroundHwnd = hwnd;
        }
    }

    public static IntPtr ResolvePostAlertFocusTarget(
        IntPtr preAlertForegroundHwnd,
        IntPtr overlayHwnd,
        IntPtr mainConsoleHwnd,
        bool isMainConsoleVisibleAndUnminimized,
        Func<IntPtr, bool> isEligibleWindow,
        Func<IntPtr> findNextExternalVisibleWindow)
    {
        if (preAlertForegroundHwnd != IntPtr.Zero &&
            preAlertForegroundHwnd != overlayHwnd)
        {
            if (preAlertForegroundHwnd == mainConsoleHwnd)
            {
                return isMainConsoleVisibleAndUnminimized && isEligibleWindow(mainConsoleHwnd)
                    ? mainConsoleHwnd
                    : findNextExternalVisibleWindow();
            }

            if (isEligibleWindow(preAlertForegroundHwnd))
            {
                return preAlertForegroundHwnd;
            }
        }

        return findNextExternalVisibleWindow();
    }

    public void BringOverlayToFront()
    {
        if (_activeWindow is { IsClosingOrClosed: false } open)
        {
            open.ApplyFullScreenBounds(activate: true);
        }
    }

    public void Start()
    {
        if (_isStarted)
        {
            return;
        }

        _isStarted = true;
        RecordKnownReminderIds();

        snoozeService.ReminderSnoozeExpired += info => RunOnUi(() =>
        {
            var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, info.ReminderId, StringComparison.OrdinalIgnoreCase));
            var isRecurring = rem is not null && !string.IsNullOrEmpty(rem.Rrule);
            var isGcal = string.Equals(rem?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
            var key = OccurrenceKey(info.ReminderId, info.DueAt);
            _shownOccurrences.Add(key);
            EnqueueAlerts([new DueAlertItem(
                key,
                info.ReminderId,
                info.Body,
                info.DueAt,
                isRecurring,
                info.Duration,
                info.SnoozedAt,
                isGcal,
                isGcal ? (string.IsNullOrWhiteSpace(rem?.ColorHex) ? "#4285F4" : rem.ColorHex) : null,
                isGcal ? rem?.ExternalUrl : null)], immediate: false);
        });

        snoozeService.ReminderBatchSnoozeExpired += batch => RunOnUi(() =>
        {
            var alerts = new List<DueAlertItem>(batch.Count);
            foreach (var info in batch.OrderBy(b => b.DueAt))
            {
                var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, info.ReminderId, StringComparison.OrdinalIgnoreCase));
                var isGcal = string.Equals(rem?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
                var key = OccurrenceKey(info.ReminderId, info.DueAt);
                _shownOccurrences.Add(key);
                alerts.Add(new DueAlertItem(
                    key,
                    info.ReminderId,
                    info.Body,
                    info.DueAt,
                    rem is not null && !string.IsNullOrEmpty(rem.Rrule),
                    info.Duration,
                    info.SnoozedAt,
                    isGcal,
                    isGcal ? (string.IsNullOrWhiteSpace(rem?.ColorHex) ? "#4285F4" : rem.ColorHex) : null,
                    isGcal ? rem?.ExternalUrl : null));
            }

            if (alerts.Count > 0)
            {
                EnqueueAlerts(alerts, immediate: true);
            }
        });

        realtime.ReminderDue += due =>
        {
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                return dispatcher.InvokeAsync(() =>
                {
                    TryPresentRealtimeDue(due.ReminderId, due.Body, due.DueAt, due.DeviceIds, due.Source, due.ExternalUrl, due.ColorHex);
                }).Task;
            }

            return Task.CompletedTask;
        };

        reminders.LocalIdMapped += (localId, created) => RunOnUi(() => RemapLocalReminderId(localId, created));

        shell.StartupHydrated += () => RunOnUi(() =>
        {
            RecordKnownReminderIds();
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: true);
        });

        reminders.ItemsChanged += () => RunOnUi(() =>
        {
            PruneExternallyResolvedItems();
            RecordKnownReminderIds();
            ScheduleEvaluateLocalDueReminders();
        });

        reminders.OccurrencesChanged += () => RunOnUi(() =>
        {
            PruneExternallyResolvedItems();
            ScheduleEvaluateLocalDueReminders();
        });

        if (Application.Current?.Dispatcher is { } uiDispatcher)
        {
            _localDueTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(2),
                DispatcherPriority.Background,
                (_, _) => EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: false),
                uiDispatcher);
            _localDueTimer.Start();
        }

        // If Start() is called after ShellViewModel.InitialiseAsync() has already
        // hydrated the session, evaluate startup/missed reminders immediately on
        // top of the open console.
        if (shell.IsSignedIn && shell.IsStartupHydrated)
        {
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: true);
        }
    }

    private void RemapLocalReminderId(string localId, ReminderResponse created)
    {
        _knownReminderIds.Remove(localId);
        _knownReminderIds.Add(created.Id);

        var prefix = localId + "@";
        var matchingShown = _shownOccurrences
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var oldKey in matchingShown)
        {
            _shownOccurrences.Remove(oldKey);
            _shownOccurrences.Add(created.Id + oldKey[localId.Length..]);
        }

        var matchingPending = _pendingAlerts
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value)
            .ToList();
        foreach (var pending in matchingPending)
        {
            _pendingAlerts.Remove(pending.Key);
            var newKey = OccurrenceKey(created.Id, pending.DueAt);
            _pendingAlerts[newKey] = pending with { Key = newKey, ReminderId = created.Id };
        }

        _activeWindow?.RemapReminderId(localId, created.Id);
    }

    private void RecordKnownReminderIds()
    {
        foreach (var r in reminders.Items)
        {
            _knownReminderIds.Add(r.Id);
        }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.InvokeAsync(action);
        }
    }

    /// <summary>
    /// Evaluates all incomplete one-time reminders and recent recurring
    /// occurrences targeted to this PC that are due at or before <paramref name="nowUtc"/>,
    /// deterministic and testable without instantiating a WPF window.
    /// </summary>
    public IReadOnlyList<DueAlertItem> CollectDueReminders(DateTimeOffset nowUtc)
    {
        if (!shell.IsSignedIn || !shell.IsStartupHydrated)
        {
            return [];
        }

        var dueItems = new List<DueAlertItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var expired in snoozeService.ConsumeExpiredStartupSnoozes())
        {
            var rem = reminders.Items.FirstOrDefault(r =>
                string.Equals(r.Id, expired.ReminderId, StringComparison.OrdinalIgnoreCase));
            if (rem is null || !IsTargetedToThisPc(rem.DeviceIds))
            {
                continue;
            }

            var isRecurring = !string.IsNullOrEmpty(rem.Rrule);
            var effectiveBody = string.IsNullOrWhiteSpace(expired.Body) ? rem.Body : expired.Body;
            if (!isRecurring)
            {
                if (rem.IsCompleted)
                {
                    continue;
                }
            }
            else if (reminders.TryGetOccurrence(rem.Id, expired.DueAt, out var cachedOcc) && cachedOcc is not null)
            {
                if (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(cachedOcc.EffectiveBody))
                {
                    effectiveBody = cachedOcc.EffectiveBody;
                }
            }

            var key = OccurrenceKey(expired.ReminderId, expired.DueAt);
            if (_shownOccurrences.Contains(key) || !seenKeys.Add(key))
            {
                continue;
            }

            var isGcalExpired = string.Equals(rem.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
            dueItems.Add(new DueAlertItem(
                Key: key,
                ReminderId: expired.ReminderId,
                Body: effectiveBody,
                DueAt: expired.DueAt,
                IsRecurring: isRecurring,
                SnoozedFor: expired.Duration,
                SnoozedAt: expired.SnoozedAt,
                IsFromGoogleCalendar: isGcalExpired,
                GoogleCalendarColorHex: isGcalExpired ? (string.IsNullOrWhiteSpace(rem.ColorHex) ? "#4285F4" : rem.ColorHex) : null,
                GoogleCalendarUrl: isGcalExpired ? rem.ExternalUrl : null));
        }

        var localNow = nowUtc.ToLocalTime();
        var localToday = DateOnly.FromDateTime(localNow.Date);
        var localYesterday = localToday.AddDays(-1);
        var recurringFloorUtc = nowUtc - RecurringCatchUpWindow;

        foreach (var r in reminders.Items)
        {
            if (!IsTargetedToThisPc(r.DeviceIds))
            {
                continue;
            }

            if (string.IsNullOrEmpty(r.Rrule))
            {
                if (r.IsCompleted || r.DueAt > nowUtc)
                {
                    continue;
                }

                if (snoozeService.IsOccurrenceSnoozed(r.Id, r.DueAt, out _) ||
                    snoozeService.IsSnoozed(r.Id, out _))
                {
                    continue;
                }

                var key = OccurrenceKey(r.Id, r.DueAt);
                if (_shownOccurrences.Contains(key) || !seenKeys.Add(key))
                {
                    continue;
                }

                var isGcalOneOff = string.Equals(r.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
                dueItems.Add(new DueAlertItem(
                    Key: key,
                    ReminderId: r.Id,
                    Body: r.Body,
                    DueAt: r.DueAt,
                    IsRecurring: false,
                    IsFromGoogleCalendar: isGcalOneOff,
                    GoogleCalendarColorHex: isGcalOneOff ? (string.IsNullOrWhiteSpace(r.ColorHex) ? "#4285F4" : r.ColorHex) : null,
                    GoogleCalendarUrl: isGcalOneOff ? r.ExternalUrl : null));
            }
            else if (!RemindersViewModel.HasRecurringSeriesEnded(r))
            {
                var candidateDays = new[] { localYesterday, localToday };
                foreach (var day in candidateDays)
                {
                    var instants = Recurrence.OccurrencesOn(
                        r.Rrule,
                        r.DueAt,
                        day,
                        r.RecurrenceUntil,
                        r.Timezone);

                    foreach (var occ in instants)
                    {
                        if (occ > nowUtc || occ < r.DueAt || occ < recurringFloorUtc)
                        {
                            continue;
                        }

                        if (snoozeService.IsOccurrenceSnoozed(r.Id, occ, out _))
                        {
                            continue;
                        }

                        var effectiveDueAt = occ;
                        var effectiveBody = r.Body;
                        if (reminders.TryGetOccurrence(r.Id, occ, out var cachedOcc) && cachedOcc is not null)
                        {
                            if (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            effectiveDueAt = cachedOcc.OccursAt;
                            if (!string.IsNullOrWhiteSpace(cachedOcc.EffectiveBody))
                            {
                                effectiveBody = cachedOcc.EffectiveBody;
                            }
                        }

                        var key = OccurrenceKey(r.Id, effectiveDueAt);
                        if (_shownOccurrences.Contains(key) || !seenKeys.Add(key))
                        {
                            continue;
                        }

                        var isGcalRec = string.Equals(r.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
                        dueItems.Add(new DueAlertItem(
                            Key: key,
                            ReminderId: r.Id,
                            Body: effectiveBody,
                            DueAt: effectiveDueAt,
                            IsRecurring: true,
                            IsFromGoogleCalendar: isGcalRec,
                            GoogleCalendarColorHex: isGcalRec ? (string.IsNullOrWhiteSpace(r.ColorHex) ? "#4285F4" : r.ColorHex) : null,
                            GoogleCalendarUrl: isGcalRec ? r.ExternalUrl : null));
                    }
                }
            }
        }

        dueItems.Sort((a, b) => a.DueAt.CompareTo(b.DueAt));
        return dueItems;
    }

    public void EvaluateLocalDueReminders(DateTimeOffset nowUtc) =>
        EvaluateLocalDueReminders(nowUtc, immediate: false);

    private void ScheduleEvaluateLocalDueReminders()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: false);
            return;
        }

        if (_localEvalPending)
        {
            return;
        }

        _localEvalPending = true;
        _ = dispatcher.InvokeAsync(() =>
        {
            _localEvalPending = false;
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: false);
        }, DispatcherPriority.Background);
    }

    private void EvaluateLocalDueReminders(DateTimeOffset nowUtc, bool immediate)
    {
        var dueItems = CollectDueReminders(nowUtc);
        if (dueItems.Count == 0)
        {
            return;
        }

        foreach (var item in dueItems)
        {
            _shownOccurrences.Add(item.Key);
        }

        EnqueueAlerts(dueItems, immediate: immediate || dueItems.Count >= 2);
    }

    private void TryPresentRealtimeDue(
        string reminderId,
        string body,
        DateTimeOffset dueAt,
        IReadOnlyList<string>? targetDeviceIds,
        string? source = null,
        string? externalUrl = null,
        string? colorHex = null)
    {
        if (!IsTargetedToThisPc(targetDeviceIds))
        {
            logger.LogDebug("Reminder {ReminderId} is not for this PC", reminderId);
            return;
        }

        if (snoozeService.IsOccurrenceSnoozed(reminderId, dueAt, out _))
        {
            return;
        }

        var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, reminderId, StringComparison.OrdinalIgnoreCase));
        var isRecurring = rem is not null && !string.IsNullOrEmpty(rem.Rrule);
        if (!isRecurring && rem is { IsCompleted: true })
        {
            return;
        }

        if (isRecurring)
        {
            // When an edited recurring series dispatches its series-start anchor
            // older than the 24-hour catch-up window, evaluate concrete due
            // occurrences instead of popping a stale anchor date.
            if (dueAt < DateTimeOffset.UtcNow - RecurringCatchUpWindow)
            {
                EvaluateLocalDueReminders(DateTimeOffset.UtcNow, immediate: false);
                return;
            }

            if (reminders.TryGetOccurrence(reminderId, dueAt, out var cachedOcc) &&
                cachedOcc is not null &&
                (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
        }

        var key = OccurrenceKey(reminderId, dueAt);
        if (!_shownOccurrences.Add(key))
        {
            return;
        }

        var isGcalRt = string.Equals(source ?? rem?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
        var effectiveColorRt = isGcalRt
            ? (!string.IsNullOrWhiteSpace(colorHex) ? colorHex
                : !string.IsNullOrWhiteSpace(rem?.ColorHex) ? rem.ColorHex
                : "#4285F4")
            : null;
        var effectiveUrlRt = isGcalRt ? (externalUrl ?? rem?.ExternalUrl) : null;

        EnqueueAlerts([new DueAlertItem(
            key, reminderId, body, dueAt, isRecurring,
            IsFromGoogleCalendar: isGcalRt,
            GoogleCalendarColorHex: effectiveColorRt,
            GoogleCalendarUrl: effectiveUrlRt)], immediate: false);
    }

    private void PruneExternallyResolvedItems()
    {
        if (_activeWindow is null || _activeWindow.IsClosingOrClosed)
        {
            return;
        }

        var keysToRemove = new List<string>();
        foreach (var open in _activeWindow.ActiveItems)
        {
            var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, open.ReminderId, StringComparison.OrdinalIgnoreCase));
            if (rem is null)
            {
                // Only prune if we previously saw this reminder in Items and it
                // was subsequently deleted — never prune a fresh realtime alert
                // whose ReminderChanged event hasn't arrived yet.
                if (_knownReminderIds.Contains(open.ReminderId))
                {
                    keysToRemove.Add(open.Key);
                }
                continue;
            }

            if (string.IsNullOrEmpty(rem.Rrule))
            {
                if (rem.IsCompleted)
                {
                    keysToRemove.Add(open.Key);
                }
            }
            else if (reminders.TryGetOccurrence(open.ReminderId, open.DueAt, out var occ) &&
                     occ is not null &&
                     (string.Equals(occ.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(occ.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
            {
                keysToRemove.Add(open.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _activeWindow.RemoveItemExternally(key);
        }
    }

    private bool IsRecurringReminder(string reminderId)
    {
        var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, reminderId, StringComparison.OrdinalIgnoreCase));
        return rem is not null && !string.IsNullOrEmpty(rem.Rrule);
    }

    private bool IsTargetedToThisPc(IReadOnlyList<string>? targets)
    {
        if (targets is not { Count: > 0 } || settings.ThisDeviceId is not { Length: > 0 } here)
        {
            return true;
        }

        return targets.Contains(here, StringComparer.OrdinalIgnoreCase);
    }

    public static string OccurrenceKey(string reminderId, DateTimeOffset dueAt) =>
        ReminderSnoozeService.OccurrenceKey(reminderId, dueAt);

    private ReminderWindow? ResolveOpenOverlay()
    {
        if (_activeWindow is { IsClosed: false } tracked)
        {
            return tracked;
        }

        // Extra defense-in-depth: inspect Application.Current.Windows so two
        // ReminderWindow instances can never coexist in the same process.
        if (Application.Current?.Windows.OfType<ReminderWindow>().FirstOrDefault(w => !w.IsClosed) is { } existing)
        {
            _activeWindow = existing;
            return existing;
        }

        return null;
    }

    private void EnqueueAlerts(IReadOnlyList<DueAlertItem> items, bool immediate)
    {
        if (items.Count == 0)
        {
            return;
        }

        // 1. If an overlay is already open and NOT closing, add the incoming
        //    reminder(s) directly to its live list right away (promoting Single
        //    Mode to Multi-Reminder List Mode if a 2nd item arrives).
        var current = ResolveOpenOverlay();
        if (current is { IsClosingOrClosed: false })
        {
            logger.LogInformation("Merging {Count} due reminder(s) into active reminder overlay", items.Count);
            current.AddOrUpdateItems(items);
            return;
        }

        // 2. Buffer incoming alerts.
        foreach (var item in items)
        {
            _pendingAlerts[item.Key] = item;
        }

        // 3. If an overlay is currently mid-close (140ms fade-out), wait for its
        //    Closed event to flush _pendingAlerts so two windows never overlap.
        if (current is { IsClosing: true, IsClosed: false })
        {
            return;
        }

        // 4. Otherwise flush immediately (for startup/batch catch-up) or after a
        //    90ms burst-coalesce window (so multiple simultaneous SignalR events
        //    open straight into Multi-Reminder List Mode on frame 1).
        if (immediate || _pendingAlerts.Count >= 2 || Application.Current?.Dispatcher is not { } dispatcher)
        {
            _coalesceTimer?.Stop();
            FlushPendingAlerts();
            return;
        }

        if (_coalesceTimer is null)
        {
            _coalesceTimer = new DispatcherTimer(
                BurstCoalesceWindow,
                DispatcherPriority.Normal,
                (_, _) =>
                {
                    _coalesceTimer?.Stop();
                    FlushPendingAlerts();
                },
                dispatcher);
        }

        if (!_coalesceTimer.IsEnabled)
        {
            _coalesceTimer.Start();
        }
    }

    private void FlushPendingAlerts()
    {
        if (_pendingAlerts.Count == 0)
        {
            return;
        }

        var current = ResolveOpenOverlay();
        if (current is { IsClosing: true, IsClosed: false })
        {
            // Still finishing close animation; window.Closed will flush.
            return;
        }

        var batch = _pendingAlerts.Values
            .OrderBy(i => i.DueAt)
            .ToList();
        _pendingAlerts.Clear();

        if (current is { IsClosingOrClosed: false })
        {
            current.AddOrUpdateItems(batch);
            return;
        }

        OpenOverlayWindow(batch);
    }

    private void OpenOverlayWindow(IReadOnlyList<DueAlertItem> items)
    {
        if (ShowOverlayOverride is { } showOverride)
        {
            showOverride(items);
            return;
        }

        logger.LogInformation("Opening full-screen reminder overlay with {Count} due reminder(s)", items.Count);

        if (_previousForegroundHwnd == IntPtr.Zero)
        {
            var fg = NativeFocusMethods.GetForegroundWindow();
            if (fg != IntPtr.Zero && !IsOverlayHwnd(fg))
            {
                _previousForegroundHwnd = fg;
            }
        }

        ReminderWindow? window = null;
        window = new ReminderWindow(
            items,
            settings.ReminderBackground,
            settings.ReminderForeground,
            settings.PcName,
            onCompleteOne: async item =>
            {
                snoozeService.CancelOccurrenceSnooze(item.ReminderId, item.DueAt);
                snoozeService.ClearDismissed(item.ReminderId);
                await reminders.CompleteFromAlertAsync(item.ReminderId, item.DueAt);
            },
            onCompleteAll: async batch =>
            {
                snoozeService.ClearAlertBatch(batch.Select(static i => (i.ReminderId, i.DueAt)).ToList());

                await reminders.CompleteManyFromAlertAsync(
                    batch.Select(i => (i.ReminderId, i.DueAt)).ToList());
            },
            onSnoozeOne: (item, duration) =>
            {
                logger.LogInformation("Snoozing reminder {ReminderId} ({DueAt}) for {Minutes} minutes",
                    item.ReminderId, item.DueAt, duration.TotalMinutes);
                snoozeService.Snooze(item.ReminderId, item.Body, item.DueAt, duration);
            },
            onSnoozeAll: (batch, duration) =>
            {
                logger.LogInformation("Snoozing batch of {Count} reminder(s) for {Minutes} minutes",
                    batch.Count, duration.TotalMinutes);
                snoozeService.SnoozeBatch(
                    batch.Select(i => (i.ReminderId, i.Body, i.DueAt)).ToList(),
                    duration);
            },
            use24HourClock: settings.Use24HourClock,
            onBeforeHide: () =>
            {
                if (window is not null)
                {
                    RestorePreviousForegroundBeforeHide(window);
                }
            },
            defaultSnooze: TimeSpan.FromMinutes(settings.DefaultSnoozeMinutes),
            onDefaultSnoozeChanged: d =>
                settings.DefaultSnoozeMinutes = Math.Max(1, (int)Math.Round(d.TotalMinutes)));

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window))
            {
                _activeWindow = null;
            }

            if (_pendingAlerts.Count > 0)
            {
                FlushPendingAlerts();
            }
            else
            {
                _previousForegroundHwnd = IntPtr.Zero;
                AlertOverlayClosed?.Invoke();
            }
        };

        _activeWindow = window;
        window.Show();
        window.ApplyFullScreenBounds(activate: true);
    }

    private static bool IsOverlayHwnd(IntPtr hwnd) =>
        Application.Current?.Windows.OfType<ReminderWindow>()
            .Any(w => new WindowInteropHelper(w).Handle == hwnd) == true;

    private void RestorePreviousForegroundBeforeHide(ReminderWindow closingWindow)
    {
        if (_pendingAlerts.Count > 0)
        {
            return;
        }

        var preAlert = _previousForegroundHwnd;
        _previousForegroundHwnd = IntPtr.Zero;

        var overlayHwnd = new WindowInteropHelper(closingWindow).Handle;
        var mainWin = Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
        var mainHwnd = mainWin is not null ? new WindowInteropHelper(mainWin).Handle : IntPtr.Zero;
        var isMainVisibleAndUnminimized = mainWin is { IsVisible: true } && mainWin.WindowState != WindowState.Minimized;

        var target = ResolvePostAlertFocusTarget(
            preAlert,
            overlayHwnd,
            mainHwnd,
            isMainVisibleAndUnminimized,
            NativeFocusMethods.IsEligibleTargetWindow,
            () => NativeFocusMethods.FindNextExternalVisibleWindow(Environment.ProcessId));

        if (target != IntPtr.Zero)
        {
            NativeFocusMethods.SetForegroundWindow(target);
        }
    }

    private static class NativeFocusMethods
    {
        private const uint GwHwndNext = 2;
        private const int GwlExStyle = -20;
        private const long WsExNoActivate = 0x08000000L;
        private const int DwmwaCloaked = 14;
        private const int MaxWalkSteps = 256;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        private static long GetExStyle(IntPtr hWnd) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GwlExStyle).ToInt64() : GetWindowLong32(hWnd, GwlExStyle);

        private static bool IsCloaked(IntPtr hWnd) =>
            DwmGetWindowAttribute(hWnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

        public static bool IsEligibleTargetWindow(IntPtr hWnd) =>
            hWnd != IntPtr.Zero &&
            IsWindow(hWnd) &&
            IsWindowVisible(hWnd) &&
            !IsIconic(hWnd) &&
            !IsCloaked(hWnd);

        public static IntPtr FindNextExternalVisibleWindow(int currentProcessId)
        {
            var hwnd = GetTopWindow(IntPtr.Zero);
            for (var step = 0; step < MaxWalkSteps && hwnd != IntPtr.Zero; step++)
            {
                _ = GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != (uint)currentProcessId &&
                    IsEligibleTargetWindow(hwnd) &&
                    (GetExStyle(hwnd) & WsExNoActivate) == 0 &&
                    GetWindowRect(hwnd, out var rect) &&
                    rect.Right > rect.Left &&
                    rect.Bottom > rect.Top)
                {
                    return hwnd;
                }

                hwnd = GetWindow(hwnd, GwHwndNext);
            }

            return GetShellWindow();
        }
    }
}
