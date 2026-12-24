using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.Services;

public sealed record DueReminderCandidate(
    string ReminderId,
    string Body,
    DateTimeOffset DueAt,
    bool IsRecurring,
    TimeSpan? SnoozedFor = null);

/// <summary>
/// Shows full-screen reminder alerts when reminders come due — whether delivered
/// live over SignalR, triggered locally offline, or caught up after the PC was
/// turned off, asleep, or disconnected.
///
/// Multiple reminders due at once are coalesced into a single batched
/// <see cref="MissedRemindersWindow"/> so the user is never bombarded with
/// stacked popups.
/// </summary>
public sealed class ReminderPresenter(
    PcConnectRealtimeClient realtime,
    RemindersViewModel reminders,
    ShellViewModel shell,
    CompanionSettings settings,
    ReminderSnoozeService snoozeService,
    ILogger<ReminderPresenter> logger)
{
    private readonly HashSet<string> _shownOccurrences = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _shownContentMinutes = new(StringComparer.Ordinal);
    private readonly List<DueReminderCandidate> _pendingBatch = new();

    private DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.UtcNow;
    private bool _wasSignedIn;
    private bool _catchUpPending = true;

    private DispatcherTimer? _localDueTimer;
    private DispatcherTimer? _coalesceTimer;
    private ReminderWindow? _activeSingleWindow;
    private DueReminderCandidate? _activeSingleCandidate;
    private MissedRemindersWindow? _activeBatchWindow;

    public void Start()
    {
        _startedAtUtc = DateTimeOffset.UtcNow;
        _lastTickUtc = _startedAtUtc;
        _wasSignedIn = shell.IsSignedIn;
        _catchUpPending = true;

        snoozeService.ReminderSnoozeExpired += info => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var reminder = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, info.ReminderId, StringComparison.OrdinalIgnoreCase));
            var isRecurring = reminder is not null && !string.IsNullOrEmpty(reminder.Rrule);
            EnqueueCandidate(
                new DueReminderCandidate(info.ReminderId, info.Body, info.DueAt, isRecurring, info.Duration),
                bypassDedupe: true,
                flushImmediately: false);
        });

        realtime.ReminderDue += due => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var reminder = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, due.ReminderId, StringComparison.OrdinalIgnoreCase));
            var isRecurring = reminder is not null && !string.IsNullOrEmpty(reminder.Rrule);
            TryEnqueueDue(due.ReminderId, due.Body, due.DueAt, due.DeviceIds, isRecurring);
        }).Task;

        reminders.ItemsChanged += () =>
        {
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                _ = dispatcher.InvokeAsync(() =>
                {
                    var nowUtc = DateTimeOffset.UtcNow;
                    if (_catchUpPending && shell.IsSignedIn)
                    {
                        CheckMissedReminders(nowUtc);
                    }
                    else
                    {
                        EvaluateLocalDueReminders(nowUtc);
                    }
                });
            }
        };

        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsSignedIn))
            {
                return;
            }

            if (Application.Current?.Dispatcher is not { } dispatcher)
            {
                return;
            }

            _ = dispatcher.InvokeAsync(() =>
            {
                var signedIn = shell.IsSignedIn;
                if (signedIn && !_wasSignedIn)
                {
                    _catchUpPending = true;
                    CheckMissedReminders(DateTimeOffset.UtcNow);
                }
                else if (!signedIn && _wasSignedIn)
                {
                    _catchUpPending = true;
                    _shownOccurrences.Clear();
                    _shownContentMinutes.Clear();
                    _pendingBatch.Clear();
                }

                _wasSignedIn = signedIn;
            });
        };

        if (Application.Current?.Dispatcher is { } uiDispatcher)
        {
            _coalesceTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(250),
                DispatcherPriority.Normal,
                (_, _) =>
                {
                    _coalesceTimer?.Stop();
                    FlushPendingBatch();
                },
                uiDispatcher);

            _localDueTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(2),
                DispatcherPriority.Background,
                (_, _) => OnDueTick(DateTimeOffset.UtcNow),
                uiDispatcher);
            _localDueTimer.Start();
        }

        if (shell.IsSignedIn)
        {
            CheckMissedReminders(DateTimeOffset.UtcNow);
        }
    }

    private void OnDueTick(DateTimeOffset nowUtc)
    {
        var gap = nowUtc - _lastTickUtc;
        _lastTickUtc = nowUtc;

        if (gap > TimeSpan.FromMinutes(2))
        {
            logger.LogInformation("Detected {Minutes:F1} min sleep/offline gap; running missed-reminder catch-up", gap.TotalMinutes);
            _catchUpPending = true;
            if (shell.IsSignedIn)
            {
                _ = reminders.RefreshAsync();
                CheckMissedReminders(nowUtc);
            }
        }
        else
        {
            EvaluateLocalDueReminders(nowUtc);
        }

        settings.RecordLastActiveUtc(nowUtc);
    }

    public void CheckMissedReminders(DateTimeOffset nowUtc)
    {
        if (!shell.IsSignedIn)
        {
            return;
        }

        var missed = CollectMissedReminders(
            reminders.Items,
            nowUtc,
            settings.LastActiveUtc,
            settings.ThisDeviceId,
            id => snoozeService.IsSnoozed(id, out _),
            (id, occ) => reminders.TryGetOccurrence(id, occ, out var cached) ? cached : null);

        if (reminders.Items.Count > 0)
        {
            _catchUpPending = false;
        }

        foreach (var candidate in missed)
        {
            EnqueueCandidate(candidate, bypassDedupe: false, flushImmediately: false);
        }

        _coalesceTimer?.Stop();
        FlushPendingBatch();
    }

    public static IReadOnlyList<DueReminderCandidate> CollectMissedReminders(
        IEnumerable<ReminderResponse> items,
        DateTimeOffset nowUtc,
        DateTimeOffset? lastActiveUtc,
        string? thisDeviceId,
        Func<string, bool> isSnoozed,
        Func<string, DateTimeOffset, ReminderOccurrenceResponse?> getCachedOccurrence)
    {
        var localToday = DateOnly.FromDateTime(nowUtc.ToLocalTime().Date);
        var startOfLocalTodayUtc = new DateTimeOffset(
            DateTime.SpecifyKind(localToday.ToDateTime(TimeOnly.MinValue), DateTimeKind.Local)).ToUniversalTime();
        var earliestAllowedUtc = nowUtc.AddDays(-7);

        var rawStartUtc = lastActiveUtc is { } last && last < startOfLocalTodayUtc
            ? last.ToUniversalTime()
            : startOfLocalTodayUtc;
        var windowStartUtc = rawStartUtc < earliestAllowedUtc ? earliestAllowedUtc : rawStartUtc;
        var firstLocalDate = DateOnly.FromDateTime(windowStartUtc.ToLocalTime().Date);

        var candidates = new List<DueReminderCandidate>();

        foreach (var r in items)
        {
            if (isSnoozed(r.Id) || !IsTargetedToDevice(r.DeviceIds, thisDeviceId))
            {
                continue;
            }

            if (string.IsNullOrEmpty(r.Rrule))
            {
                if (r.IsCompleted || r.DueAt > nowUtc)
                {
                    continue;
                }

                candidates.Add(new DueReminderCandidate(r.Id, r.Body, r.DueAt, IsRecurring: false));
                continue;
            }

            // Skip recurring series that have already ended.
            if (r.RecurrenceUntil is { } until &&
                (until <= nowUtc || DateOnly.FromDateTime(until.ToLocalTime().Date) < localToday))
            {
                continue;
            }

            DateTimeOffset? latestOcc = null;
            var latestBody = r.Body;

            for (var day = firstLocalDate; day <= localToday; day = day.AddDays(1))
            {
                var occurrences = Recurrence.OccurrencesOn(
                    r.Rrule,
                    r.DueAt,
                    day,
                    r.RecurrenceUntil,
                    r.Timezone);

                foreach (var occ in occurrences)
                {
                    var occUtc = occ.ToUniversalTime();
                    if (occUtc < windowStartUtc || occUtc > nowUtc)
                    {
                        continue;
                    }

                    var cachedOcc = getCachedOccurrence(r.Id, occ);
                    if (cachedOcc is not null &&
                        (string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (latestOcc is null || occUtc > latestOcc.Value.ToUniversalTime())
                    {
                        latestOcc = occ;
                        latestBody = !string.IsNullOrWhiteSpace(cachedOcc?.EffectiveBody)
                            ? cachedOcc.EffectiveBody
                            : r.Body;
                    }
                }
            }

            if (latestOcc is { } chosenOcc)
            {
                candidates.Add(new DueReminderCandidate(r.Id, latestBody, chosenOcc, IsRecurring: true));
            }
        }

        candidates.Sort(static (a, b) => a.DueAt.CompareTo(b.DueAt));
        return candidates;
    }

    public void EvaluateLocalDueReminders(DateTimeOffset nowUtc)
    {
        if (!shell.IsSignedIn)
        {
            return;
        }

        var localToday = DateOnly.FromDateTime(nowUtc.ToLocalTime().Date);

        foreach (var r in reminders.Items)
        {
            if (string.IsNullOrEmpty(r.Rrule))
            {
                if (r.IsCompleted || r.DueAt > nowUtc)
                {
                    continue;
                }

                var recentlyCreatedOrUpdated = r.UpdatedAt >= _startedAtUtc.AddSeconds(-10)
                    || r.CreatedAt >= _startedAtUtc.AddSeconds(-10);

                if (r.DueAt >= nowUtc.AddMinutes(-5) || recentlyCreatedOrUpdated)
                {
                    TryEnqueueDue(r.Id, r.Body, r.DueAt, r.DeviceIds, isRecurring: false);
                }
            }
            else if (!RemindersViewModel.HasRecurringSeriesEnded(r))
            {
                var occurrencesToday = Recurrence.OccurrencesOn(
                    r.Rrule,
                    r.DueAt,
                    localToday,
                    r.RecurrenceUntil,
                    r.Timezone);

                foreach (var occ in occurrencesToday)
                {
                    if (occ > nowUtc || occ < nowUtc.AddMinutes(-2))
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

                    TryEnqueueDue(r.Id, effectiveBody, occ, r.DeviceIds, isRecurring: true);
                }
            }
        }
    }

    private void TryEnqueueDue(
        string reminderId,
        string body,
        DateTimeOffset dueAt,
        IReadOnlyList<string>? targetDeviceIds,
        bool isRecurring)
    {
        if (!IsTargetedToDevice(targetDeviceIds, settings.ThisDeviceId))
        {
            logger.LogDebug("Reminder {ReminderId} is not for this PC", reminderId);
            return;
        }

        EnqueueCandidate(
            new DueReminderCandidate(reminderId, body, dueAt, isRecurring),
            bypassDedupe: false,
            flushImmediately: false);
    }

    private void EnqueueCandidate(DueReminderCandidate candidate, bool bypassDedupe, bool flushImmediately)
    {
        if (!bypassDedupe)
        {
            if (snoozeService.IsSnoozed(candidate.ReminderId, out _))
            {
                return;
            }

            var occKey = OccurrenceKey(candidate.ReminderId, candidate.DueAt);
            var contentKey = ContentMinuteKey(candidate.Body, candidate.DueAt);

            if (_shownOccurrences.Contains(occKey) || _shownContentMinutes.Contains(contentKey))
            {
                return;
            }

            _shownOccurrences.Add(occKey);
            _shownContentMinutes.Add(contentKey);
        }
        else
        {
            _shownOccurrences.Add(OccurrenceKey(candidate.ReminderId, candidate.DueAt));
            _shownContentMinutes.Add(ContentMinuteKey(candidate.Body, candidate.DueAt));
        }

        if (_activeBatchWindow is not null)
        {
            _activeBatchWindow.AddItem(candidate);
            return;
        }

        var candidateKey = OccurrenceKey(candidate.ReminderId, candidate.DueAt);
        if (!_pendingBatch.Any(existing => string.Equals(OccurrenceKey(existing.ReminderId, existing.DueAt), candidateKey, StringComparison.OrdinalIgnoreCase)))
        {
            _pendingBatch.Add(candidate);
        }

        if (flushImmediately || _coalesceTimer is null)
        {
            _coalesceTimer?.Stop();
            FlushPendingBatch();
        }
        else
        {
            _coalesceTimer.Stop();
            _coalesceTimer.Start();
        }
    }

    private void FlushPendingBatch()
    {
        if (_pendingBatch.Count == 0)
        {
            return;
        }

        var batch = _pendingBatch.OrderBy(static c => c.DueAt).ToList();
        _pendingBatch.Clear();

        if (_activeBatchWindow is not null)
        {
            foreach (var item in batch)
            {
                _activeBatchWindow.AddItem(item);
            }
            return;
        }

        if (batch.Count == 1 && _activeSingleWindow is null)
        {
            ShowSingle(batch[0]);
            return;
        }

        // Upgrade any open single reminder window into the batched missed-reminders screen.
        if (_activeSingleWindow is not null && _activeSingleCandidate is { } existing)
        {
            var existingWindow = _activeSingleWindow;
            _activeSingleWindow = null;
            _activeSingleCandidate = null;
            existingWindow.CloseSilently();

            var existingKey = OccurrenceKey(existing.ReminderId, existing.DueAt);
            if (!batch.Any(c => string.Equals(OccurrenceKey(c.ReminderId, c.DueAt), existingKey, StringComparison.OrdinalIgnoreCase)))
            {
                batch.Insert(0, existing);
                batch.Sort(static (a, b) => a.DueAt.CompareTo(b.DueAt));
            }
        }

        ShowBatch(batch);
    }

    private static bool IsTargetedToDevice(IReadOnlyList<string>? targets, string? thisDeviceId)
    {
        if (targets is not { Count: > 0 } || thisDeviceId is not { Length: > 0 } here)
        {
            return true;
        }

        return targets.Contains(here, StringComparer.OrdinalIgnoreCase);
    }

    private static string OccurrenceKey(string reminderId, DateTimeOffset dueAt) =>
        $"{reminderId}@{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}";

    private static string ContentMinuteKey(string body, DateTimeOffset dueAt) =>
        $"{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}:{body.Trim()}";

    private void ShowSingle(DueReminderCandidate candidate)
    {
        logger.LogInformation("Showing reminder {ReminderId} (snoozed: {Snoozed})", candidate.ReminderId, candidate.SnoozedFor.HasValue);

        var window = new ReminderWindow(
            candidate.Body,
            candidate.DueAt,
            settings.ReminderBackground,
            settings.ReminderForeground,
            settings.PcName,
            async () =>
            {
                snoozeService.CancelSnooze(candidate.ReminderId);
                await reminders.CompleteFromAlertAsync(candidate.ReminderId, candidate.DueAt);
            },
            duration =>
            {
                logger.LogInformation("Snoozing reminder {ReminderId} for {Minutes} minutes", candidate.ReminderId, duration.TotalMinutes);
                snoozeService.Snooze(candidate.ReminderId, candidate.Body, candidate.DueAt, duration);
            },
            candidate.SnoozedFor,
            use24HourClock: settings.Use24HourClock);

        _activeSingleWindow = window;
        _activeSingleCandidate = candidate;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeSingleWindow, window))
            {
                _activeSingleWindow = null;
                _activeSingleCandidate = null;
            }
        };

        window.Show();
        window.Activate();
    }

    private void ShowBatch(IReadOnlyList<DueReminderCandidate> candidates)
    {
        logger.LogInformation("Showing batched missed-reminders window for {Count} reminders", candidates.Count);

        var window = new MissedRemindersWindow(
            candidates,
            settings.ReminderBackground,
            settings.ReminderForeground,
            settings.PcName,
            settings.Use24HourClock,
            onCompleteAll: async items =>
            {
                foreach (var item in items)
                {
                    snoozeService.CancelSnooze(item.ReminderId);
                    await reminders.CompleteFromAlertAsync(item.ReminderId, item.DueAt);
                }
            },
            onSnoozeAll: (items, duration) =>
            {
                logger.LogInformation("Snoozing {Count} missed reminders for {Minutes} minutes", items.Count, duration.TotalMinutes);
                foreach (var item in items)
                {
                    snoozeService.Snooze(item.ReminderId, item.Body, item.DueAt, duration);
                }
            },
            onCompleteOne: async item =>
            {
                snoozeService.CancelSnooze(item.ReminderId);
                await reminders.CompleteFromAlertAsync(item.ReminderId, item.DueAt);
            },
            onSnoozeOne: (item, duration) =>
            {
                logger.LogInformation("Snoozing reminder {ReminderId} for {Minutes} minutes", item.ReminderId, duration.TotalMinutes);
                snoozeService.Snooze(item.ReminderId, item.Body, item.DueAt, duration);
            });

        _activeBatchWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeBatchWindow, window))
            {
                _activeBatchWindow = null;
            }
        };

        window.Show();
        window.Activate();
    }
}
