using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Threading;

namespace PCConnect.Companion.Services;

public sealed record ReminderSnoozeInfo(
    string ReminderId,
    string Body,
    DateTimeOffset DueAt,
    TimeSpan Duration,
    DateTimeOffset SnoozedAt)
{
    public DateTimeOffset SnoozedUntil => SnoozedAt + Duration;
    public string FormattedDuration => FormatDuration(Duration);

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalMinutes < 60)
        {
            var mins = (int)Math.Round(duration.TotalMinutes);
            return mins == 1 ? "1 min" : $"{mins} mins";
        }

        var hours = (int)Math.Round(duration.TotalHours);
        return hours == 1 ? "1 hour" : $"{hours} hours";
    }
}

/// <summary>
/// Tracks reminders and individual recurring occurrences snoozed locally on
/// this PC. Supports both per-occurrence snoozing and batch ("Snooze all")
/// timers so missed reminders snoozed together re-open together on one screen.
/// </summary>
public sealed class ReminderSnoozeService
{
    private readonly CompanionSettings? _settings;
    private readonly Func<TimeSpan, Action, IDisposable> _timerFactory;
    private readonly Dictionary<string, (ReminderSnoozeInfo Info, IDisposable Timer)> _snoozes = new(StringComparer.OrdinalIgnoreCase);

    public bool IsBatchUpdating { get; private set; }

    public event Action<ReminderSnoozeInfo>? ReminderSnoozed;
    public event Action<IReadOnlyList<ReminderSnoozeInfo>>? ReminderBatchSnoozed;
    public event Action<string>? ReminderUnsnoozed;
    public event Action? ReminderBatchUnsnoozed;
    public event Action<ReminderSnoozeInfo>? ReminderSnoozeExpired;
    public event Action<IReadOnlyList<ReminderSnoozeInfo>>? ReminderBatchSnoozeExpired;

    public ReminderSnoozeService(Func<TimeSpan, Action, IDisposable>? timerFactory)
        : this(null, timerFactory)
    {
    }

    public ReminderSnoozeService(CompanionSettings? settings = null, Func<TimeSpan, Action, IDisposable>? timerFactory = null)
    {
        _settings = settings;
        _timerFactory = timerFactory ?? DefaultCreateTimer;
    }

    public static string OccurrenceKey(string reminderId, DateTimeOffset dueAt) =>
        $"{reminderId}@{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}";

    public void ClearDismissed(string reminderId) => ClearDismissedBatch([reminderId]);

    public void ClearDismissedBatch(IEnumerable<string> reminderIds)
    {
        if (_settings is null || _settings.DismissedReminders.Count == 0)
        {
            return;
        }

        var idSet = reminderIds as ISet<string> ?? reminderIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (idSet.Count == 0)
        {
            return;
        }

        var remaining = _settings.DismissedReminders
            .Where(id => !idSet.Contains(id))
            .ToList();

        if (remaining.Count != _settings.DismissedReminders.Count)
        {
            _settings.SaveDismissedReminders(remaining);
        }
    }

    public void ClearAlertBatch(IReadOnlyList<(string ReminderId, DateTimeOffset DueAt)> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var removedAny = false;
        IsBatchUpdating = true;
        try
        {
            ClearDismissedBatch(items.Select(static i => i.ReminderId));
            foreach (var (reminderId, dueAt) in items)
            {
                var key = OccurrenceKey(reminderId, dueAt);
                if (_snoozes.Remove(key, out var entry))
                {
                    entry.Timer.Dispose();
                    removedAny = true;
                }
            }
        }
        finally
        {
            IsBatchUpdating = false;
        }

        if (removedAny)
        {
            ReminderBatchUnsnoozed?.Invoke();
        }
    }

    public void Snooze(string reminderId, string body, DateTimeOffset dueAt, TimeSpan duration)
    {
        ClearDismissed(reminderId);
        var key = OccurrenceKey(reminderId, dueAt);
        CancelOccurrenceSnooze(reminderId, dueAt);

        var info = new ReminderSnoozeInfo(reminderId, body, dueAt, duration, DateTimeOffset.Now);

        var timer = _timerFactory(duration, () =>
        {
            if (_snoozes.Remove(key))
            {
                ReminderUnsnoozed?.Invoke(reminderId);
                ReminderSnoozeExpired?.Invoke(info);
            }
        });

        _snoozes[key] = (info, timer);
        ReminderSnoozed?.Invoke(info);
    }

    public void SnoozeBatch(IReadOnlyList<(string ReminderId, string Body, DateTimeOffset DueAt)> items, TimeSpan duration)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (items.Count == 1)
        {
            var single = items[0];
            Snooze(single.ReminderId, single.Body, single.DueAt, duration);
            return;
        }

        var now = DateTimeOffset.Now;
        var batchKeys = new List<string>(items.Count);
        var batchInfos = new List<ReminderSnoozeInfo>(items.Count);

        IsBatchUpdating = true;
        try
        {
            ClearDismissedBatch(items.Select(static i => i.ReminderId));

            foreach (var (reminderId, body, dueAt) in items)
            {
                CancelOccurrenceSnooze(reminderId, dueAt);

                var key = OccurrenceKey(reminderId, dueAt);
                var info = new ReminderSnoozeInfo(reminderId, body, dueAt, duration, now);
                batchKeys.Add(key);
                batchInfos.Add(info);
            }

            var sharedTimer = _timerFactory(duration, () =>
            {
                var expired = new List<ReminderSnoozeInfo>(batchKeys.Count);
                var unsnoozedReminderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var key in batchKeys)
                {
                    if (_snoozes.Remove(key, out var entry))
                    {
                        expired.Add(entry.Info);
                        unsnoozedReminderIds.Add(entry.Info.ReminderId);
                    }
                }

                foreach (var remId in unsnoozedReminderIds)
                {
                    ReminderUnsnoozed?.Invoke(remId);
                }

                if (expired.Count == 1)
                {
                    ReminderSnoozeExpired?.Invoke(expired[0]);
                }
                else if (expired.Count > 1)
                {
                    ReminderBatchSnoozeExpired?.Invoke(expired);
                }
            });

            for (var i = 0; i < batchKeys.Count; i++)
            {
                var handle = new SharedBatchMemberTimer(batchKeys[i], batchKeys, _snoozes, sharedTimer);
                _snoozes[batchKeys[i]] = (batchInfos[i], handle);
            }

            foreach (var info in batchInfos)
            {
                ReminderSnoozed?.Invoke(info);
            }
        }
        finally
        {
            IsBatchUpdating = false;
        }

        ReminderBatchSnoozed?.Invoke(batchInfos);
    }

    public bool IsOccurrenceSnoozed(string reminderId, DateTimeOffset dueAt, [NotNullWhen(true)] out ReminderSnoozeInfo? info)
    {
        var key = OccurrenceKey(reminderId, dueAt);
        if (_snoozes.TryGetValue(key, out var entry))
        {
            info = entry.Info;
            return true;
        }

        info = null;
        return false;
    }

    public bool IsSnoozed(string reminderId, [NotNullWhen(true)] out ReminderSnoozeInfo? info)
    {
        ReminderSnoozeInfo? match = null;
        foreach (var entry in _snoozes.Values)
        {
            if (string.Equals(entry.Info.ReminderId, reminderId, StringComparison.OrdinalIgnoreCase))
            {
                if (match is null || entry.Info.SnoozedUntil < match.SnoozedUntil)
                {
                    match = entry.Info;
                }
            }
        }

        if (match is not null)
        {
            info = match;
            return true;
        }

        info = null;
        return false;
    }

    public ReminderSnoozeInfo? GetSnooze(string reminderId) =>
        IsSnoozed(reminderId, out var info) ? info : null;

    public IReadOnlyList<ReminderSnoozeInfo> GetSnoozesForReminder(string reminderId)
    {
        List<ReminderSnoozeInfo>? matches = null;
        foreach (var entry in _snoozes.Values)
        {
            if (string.Equals(entry.Info.ReminderId, reminderId, StringComparison.OrdinalIgnoreCase))
            {
                matches ??= [];
                matches.Add(entry.Info);
            }
        }

        if (matches is null)
        {
            return [];
        }

        matches.Sort(static (a, b) => a.DueAt.CompareTo(b.DueAt));
        return matches;
    }

    public void CancelOccurrenceSnooze(string reminderId, DateTimeOffset dueAt)
    {
        var key = OccurrenceKey(reminderId, dueAt);
        if (_snoozes.Remove(key, out var entry))
        {
            entry.Timer.Dispose();
            ReminderUnsnoozed?.Invoke(reminderId);
        }
    }

    public void CancelSnooze(string reminderId)
    {
        var keys = _snoozes
            .Where(kv => string.Equals(kv.Value.Info.ReminderId, reminderId, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();

        if (keys.Count == 0)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (_snoozes.Remove(key, out var entry))
            {
                entry.Timer.Dispose();
            }
        }

        ReminderUnsnoozed?.Invoke(reminderId);
    }

    public void TriggerExpiredForTest(string reminderId)
    {
        var keys = _snoozes
            .Where(kv => string.Equals(kv.Value.Info.ReminderId, reminderId, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in keys)
        {
            if (_snoozes.Remove(key, out var entry))
            {
                entry.Timer.Dispose();
                ReminderUnsnoozed?.Invoke(reminderId);
                ReminderSnoozeExpired?.Invoke(entry.Info);
            }
        }
    }

    private static TimerHandle DefaultCreateTimer(TimeSpan interval, Action onTick)
    {
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = interval
        };

        void Handler(object? sender, EventArgs e)
        {
            timer.Stop();
            timer.Tick -= Handler;
            onTick();
        }

        timer.Tick += Handler;
        timer.Start();

        return new TimerHandle(timer, Handler);
    }

    private sealed class SharedBatchMemberTimer(
        string memberKey,
        IReadOnlyList<string> allBatchKeys,
        Dictionary<string, (ReminderSnoozeInfo Info, IDisposable Timer)> activeSnoozes,
        IDisposable sharedTimer) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            var anySiblingRemaining = false;
            foreach (var key in allBatchKeys)
            {
                if (!string.Equals(key, memberKey, StringComparison.OrdinalIgnoreCase) &&
                    activeSnoozes.ContainsKey(key))
                {
                    anySiblingRemaining = true;
                    break;
                }
            }

            if (!anySiblingRemaining)
            {
                sharedTimer.Dispose();
            }
        }
    }

    private sealed class TimerHandle(DispatcherTimer timer, EventHandler handler) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            timer.Stop();
            timer.Tick -= handler;
        }
    }
}
