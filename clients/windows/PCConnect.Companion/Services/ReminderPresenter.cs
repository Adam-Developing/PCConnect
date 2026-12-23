using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;

namespace PCConnect.Companion.Services;

/// <summary>
/// Shows the full-screen reminder when one comes due — whether delivered live
/// over SignalR from the server OR triggered locally from cached/offline
/// reminders when the PC has no internet connection.
///
/// Both delivery paths share a minute-scoped occurrence deduplication set so an
/// online reminder fires at the exact moment it comes due and never pops up
/// twice.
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
    private DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private DispatcherTimer? _localDueTimer;

    public void Start()
    {
        _startedAtUtc = DateTimeOffset.UtcNow;
        SeedAlreadyPastReminders(_startedAtUtc);

        snoozeService.ReminderSnoozeExpired += info => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            Show(info.ReminderId, info.Body, info.DueAt, snoozedFor: info.Duration);
        });

        realtime.ReminderDue += due => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            TryPresentDue(due.ReminderId, due.Body, due.DueAt, due.DeviceIds);
        }).Task;

        reminders.ItemsChanged += () =>
        {
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                _ = dispatcher.InvokeAsync(() => EvaluateLocalDueReminders(DateTimeOffset.UtcNow));
            }
        };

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

    private void SeedAlreadyPastReminders(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc.AddMinutes(-1);
        foreach (var r in reminders.Items)
        {
            if (string.IsNullOrEmpty(r.Rrule) && r.DueAt < cutoff)
            {
                _shownOccurrences.Add(OccurrenceKey(r.Id, r.DueAt));
                _shownContentMinutes.Add(ContentMinuteKey(r.Body, r.DueAt));
            }
        }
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

                // Trigger if due within the recent 5-minute window, or if just
                // created/edited during this session for an earlier minute today.
                var recentlyCreatedOrUpdated = r.UpdatedAt >= _startedAtUtc.AddSeconds(-10)
                    || r.CreatedAt >= _startedAtUtc.AddSeconds(-10);

                if (r.DueAt >= nowUtc.AddMinutes(-5) || recentlyCreatedOrUpdated)
                {
                    TryPresentDue(r.Id, r.Body, r.DueAt, r.DeviceIds);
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

                    TryPresentDue(r.Id, effectiveBody, occ, r.DeviceIds);
                }
            }
        }
    }

    private void TryPresentDue(
        string reminderId,
        string body,
        DateTimeOffset dueAt,
        IReadOnlyList<string>? targetDeviceIds)
    {
        if (snoozeService.IsSnoozed(reminderId, out _))
        {
            return;
        }

        if (snoozeService.IsDismissed(reminderId))
        {
            return;
        }

        if (!IsTargetedToThisPc(targetDeviceIds))
        {
            logger.LogDebug("Reminder {ReminderId} is not for this PC", reminderId);
            return;
        }

        var occKey = OccurrenceKey(reminderId, dueAt);
        var contentKey = ContentMinuteKey(body, dueAt);

        if (_shownOccurrences.Contains(occKey) || _shownContentMinutes.Contains(contentKey))
        {
            return;
        }

        _shownOccurrences.Add(occKey);
        _shownContentMinutes.Add(contentKey);

        Show(reminderId, body, dueAt, snoozedFor: null);
    }

    private bool IsTargetedToThisPc(IReadOnlyList<string>? targets)
    {
        if (targets is not { Count: > 0 } || settings.ThisDeviceId is not { Length: > 0 } here)
        {
            return true;
        }

        return targets.Contains(here, StringComparer.OrdinalIgnoreCase);
    }

    private static string OccurrenceKey(string reminderId, DateTimeOffset dueAt) =>
        $"{reminderId}@{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}";

    private static string ContentMinuteKey(string body, DateTimeOffset dueAt) =>
        $"{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}:{body.Trim()}";

    private void Show(string reminderId, string body, DateTimeOffset dueAt, TimeSpan? snoozedFor)
    {
        logger.LogInformation("Showing reminder {ReminderId} (snoozed: {Snoozed})", reminderId, snoozedFor.HasValue);

        var window = new ReminderWindow(
            body,
            dueAt,
            settings.ReminderBackground,
            settings.ReminderForeground,
            settings.PcName,
            async () =>
            {
                snoozeService.CancelSnooze(reminderId);
                snoozeService.ClearDismissed(reminderId);
                await reminders.CompleteFromAlertAsync(reminderId, dueAt);
            },
            duration =>
            {
                logger.LogInformation("Snoozing reminder {ReminderId} for {Minutes} minutes", reminderId, duration.TotalMinutes);
                snoozeService.Snooze(reminderId, body, dueAt, duration);
            },
            snoozedFor,
            onDismiss: () =>
            {
                logger.LogInformation("Reminder {ReminderId} dismissed as 'Don't remind me'", reminderId);
                snoozeService.MarkDismissed(reminderId);
            },
            use24HourClock: settings.Use24HourClock);

        window.Show();
        window.Activate();
    }
}
