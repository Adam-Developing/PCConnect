using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;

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
    TimeSpan? SnoozedFor = null);

/// <summary>
/// Shows the full-screen reminder overlay when one or more reminders are due —
/// including missed reminders that fell due while the PC was turned off, asleep,
/// or offline.
///
/// Always maintains a single active <see cref="ReminderWindow"/>:
/// - 1 due item opens in Single-Reminder Mode.
/// - 2+ due/missed items (or a second item arriving while one is already open)
///   are consolidated into one scrollable Multi-Reminder List screen with
///   "Mark all as complete", "Snooze all", and per-item Complete/Snooze controls.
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

    private readonly HashSet<string> _shownOccurrences = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _localDueTimer;
    private ReminderWindow? _activeWindow;

    public void Start()
    {
        snoozeService.ReminderSnoozeExpired += info => RunOnUi(() =>
        {
            var isRecurring = IsRecurringReminder(info.ReminderId);
            var key = OccurrenceKey(info.ReminderId, info.DueAt);
            _shownOccurrences.Add(key);
            PresentItems([new DueAlertItem(key, info.ReminderId, info.Body, info.DueAt, isRecurring, info.Duration)]);
        });

        snoozeService.ReminderBatchSnoozeExpired += batch => RunOnUi(() =>
        {
            var alerts = new List<DueAlertItem>(batch.Count);
            foreach (var info in batch.OrderBy(b => b.DueAt))
            {
                var key = OccurrenceKey(info.ReminderId, info.DueAt);
                _shownOccurrences.Add(key);
                alerts.Add(new DueAlertItem(
                    key,
                    info.ReminderId,
                    info.Body,
                    info.DueAt,
                    IsRecurringReminder(info.ReminderId),
                    info.Duration));
            }

            if (alerts.Count > 0)
            {
                PresentItems(alerts);
            }
        });

        realtime.ReminderDue += due =>
        {
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                return dispatcher.InvokeAsync(() =>
                {
                    TryPresentRealtimeDue(due.ReminderId, due.Body, due.DueAt, due.DeviceIds);
                }).Task;
            }

            return Task.CompletedTask;
        };

        shell.StartupHydrated += () => RunOnUi(() => EvaluateLocalDueReminders(DateTimeOffset.UtcNow));

        reminders.ItemsChanged += () => RunOnUi(() =>
        {
            PruneExternallyResolvedItems();
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow);
        });

        reminders.OccurrencesChanged += () => RunOnUi(() =>
        {
            PruneExternallyResolvedItems();
            EvaluateLocalDueReminders(DateTimeOffset.UtcNow);
        });

        if (Application.Current?.Dispatcher is { } uiDispatcher)
        {
            _localDueTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(2),
                DispatcherPriority.Background,
                (_, _) => EvaluateLocalDueReminders(DateTimeOffset.UtcNow),
                uiDispatcher);
            _localDueTimer.Start();
        }
    }

    private static void RunOnUi(Action action)
    {
        if (Application.Current?.Dispatcher is { } dispatcher)
        {
            _ = dispatcher.InvokeAsync(action);
        }
        else
        {
            action();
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

                dueItems.Add(new DueAlertItem(
                    Key: key,
                    ReminderId: r.Id,
                    Body: r.Body,
                    DueAt: r.DueAt,
                    IsRecurring: false));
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

                        var effectiveBody = r.Body;
                        if (reminders.TryGetOccurrence(r.Id, occ, out var cachedOcc) && cachedOcc is not null)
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

                        var key = OccurrenceKey(r.Id, occ);
                        if (_shownOccurrences.Contains(key) || !seenKeys.Add(key))
                        {
                            continue;
                        }

                        dueItems.Add(new DueAlertItem(
                            Key: key,
                            ReminderId: r.Id,
                            Body: effectiveBody,
                            DueAt: occ,
                            IsRecurring: true));
                    }
                }
            }
        }

        dueItems.Sort((a, b) => a.DueAt.CompareTo(b.DueAt));
        return dueItems;
    }

    public void EvaluateLocalDueReminders(DateTimeOffset nowUtc)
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

        PresentItems(dueItems);
    }

    private void TryPresentRealtimeDue(
        string reminderId,
        string body,
        DateTimeOffset dueAt,
        IReadOnlyList<string>? targetDeviceIds)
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

        var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, reminderId, StringComparison.Ordinal));
        var isRecurring = rem is not null && !string.IsNullOrEmpty(rem.Rrule);
        if (!isRecurring && rem is { IsCompleted: true })
        {
            return;
        }

        if (isRecurring &&
            reminders.TryGetOccurrence(reminderId, dueAt, out var cachedOcc) &&
            cachedOcc is not null &&
            (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var key = OccurrenceKey(reminderId, dueAt);
        if (!_shownOccurrences.Add(key))
        {
            return;
        }

        PresentItems([new DueAlertItem(key, reminderId, body, dueAt, isRecurring)]);
    }

    private void PruneExternallyResolvedItems()
    {
        if (_activeWindow is null)
        {
            return;
        }

        var keysToRemove = new List<string>();
        foreach (var open in _activeWindow.ActiveItems)
        {
            var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, open.ReminderId, StringComparison.Ordinal));
            if (rem is null)
            {
                keysToRemove.Add(open.Key);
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
        var rem = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, reminderId, StringComparison.Ordinal));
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

    private void PresentItems(IReadOnlyList<DueAlertItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (_activeWindow is { IsClosingOrClosed: false } existing)
        {
            logger.LogInformation("Adding {Count} due reminder(s) to existing active overlay", items.Count);
            existing.AddOrUpdateItems(items);
            existing.Activate();
            return;
        }

        logger.LogInformation("Opening reminder overlay with {Count} due reminder(s)", items.Count);

        var window = new ReminderWindow(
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
                foreach (var item in batch)
                {
                    snoozeService.CancelOccurrenceSnooze(item.ReminderId, item.DueAt);
                    snoozeService.ClearDismissed(item.ReminderId);
                }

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
            use24HourClock: settings.Use24HourClock);

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window))
            {
                _activeWindow = null;
            }
        };

        _activeWindow = window;
        window.Show();
        window.Activate();
    }
}
