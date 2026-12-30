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

    public string FormatSnoozedUntilBadge(bool use24HourClock, DateOnly? todayOverride = null) =>
        $"Snoozed until {FormatTargetMoment(SnoozedUntil, use24HourClock, todayOverride)}";

    public string FormatSnoozedUntilFull(bool use24HourClock, DateOnly? todayOverride = null)
    {
        var local = SnoozedUntil.ToLocalTime();
        var day = DateOnly.FromDateTime(local.Date);
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var time = TimeFormatting.FormatTime(local, use24HourClock);

        var datePart = day == today ? $"Today ({local.ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture)})"
            : day == today.AddDays(1) ? $"Tomorrow ({local.ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture)})"
            : local.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.CurrentCulture);

        return $"Rings next: {datePart} · {time}";
    }

    public string FormatSnoozedAtSummary(bool use24HourClock, DateOnly? todayOverride = null)
    {
        var local = SnoozedAt.ToLocalTime();
        var day = DateOnly.FromDateTime(local.Date);
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var time = TimeFormatting.FormatTime(local, use24HourClock);

        var dayLabel = day == today ? "today"
            : day == today.AddDays(-1) ? "yesterday"
            : local.ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture);

        return $"Snoozed {dayLabel} at {time} (for {FormattedDuration})";
    }

    public string FormatSnoozeToolTip(bool use24HourClock, DateOnly? todayOverride = null) =>
        $"{FormatSnoozedUntilFull(use24HourClock, todayOverride)}\n{FormatSnoozedAtSummary(use24HourClock, todayOverride)}";

    public static string FormatTargetMoment(DateTimeOffset target, bool use24HourClock, DateOnly? todayOverride = null)
    {
        var local = target.ToLocalTime();
        var day = DateOnly.FromDateTime(local.Date);
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var time = TimeFormatting.FormatTime(local, use24HourClock);

        return day == today ? time
            : day == today.AddDays(1) ? $"Tomorrow, {time}"
            : $"{local.ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture)}, {time}";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 7 && Math.Abs(duration.TotalDays % 7) < 0.01)
        {
            var weeks = (int)Math.Round(duration.TotalDays / 7);
            return weeks == 1 ? "1 week" : $"{weeks} weeks";
        }

        if (duration.TotalHours >= 24)
        {
            var days = (int)Math.Round(duration.TotalDays);
            return days == 1 ? "1 day" : $"{days} days";
        }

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
    private static readonly TimeSpan MaxTimerHop = TimeSpan.FromHours(12);
    private static readonly TimeSpan TimerTolerance = TimeSpan.FromMilliseconds(150);

    private readonly CompanionSettings? _settings;
    private readonly Func<TimeSpan, Action, IDisposable> _timerFactory;
    private readonly Dictionary<string, (ReminderSnoozeInfo Info, IDisposable Timer, string? BatchId)> _snoozes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ReminderSnoozeInfo> _expiredOnStartup = [];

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
        RestorePersistedSnoozes();
    }

    public static string OccurrenceKey(string reminderId, DateTimeOffset dueAt) =>
        $"{reminderId}@{dueAt.ToUniversalTime().ToUnixTimeSeconds() / 60}";

    public IReadOnlyList<ReminderSnoozeInfo> ConsumeExpiredStartupSnoozes()
    {
        if (_expiredOnStartup.Count == 0)
        {
            return [];
        }

        var snapshot = _expiredOnStartup.ToList();
        _expiredOnStartup.Clear();
        return snapshot;
    }

    private void RestorePersistedSnoozes()
    {
        if (_settings is null || _settings.ActiveSnoozes.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var activeSingle = new List<(string Key, ReminderSnoozeInfo Info)>();
        var activeBatches = new Dictionary<string, List<(string Key, ReminderSnoozeInfo Info)>>(StringComparer.OrdinalIgnoreCase);
        var prunedAny = false;

        foreach (var saved in _settings.ActiveSnoozes)
        {
            if (string.IsNullOrWhiteSpace(saved.ReminderId) || saved.DurationMinutes <= 0)
            {
                prunedAny = true;
                continue;
            }

            var duration = TimeSpan.FromMinutes(saved.DurationMinutes);
            var info = new ReminderSnoozeInfo(saved.ReminderId, saved.Body, saved.DueAt, duration, saved.SnoozedAt);

            if (saved.SnoozedUntil <= now)
            {
                _expiredOnStartup.Add(info);
                prunedAny = true;
                continue;
            }

            var key = OccurrenceKey(saved.ReminderId, saved.DueAt);
            if (!string.IsNullOrWhiteSpace(saved.BatchId))
            {
                if (!activeBatches.TryGetValue(saved.BatchId, out var list))
                {
                    list = [];
                    activeBatches[saved.BatchId] = list;
                }
                list.Add((key, info));
            }
            else
            {
                activeSingle.Add((key, info));
            }
        }

        foreach (var (key, info) in activeSingle)
        {
            var remaining = info.SnoozedUntil - now;
            if (remaining <= TimeSpan.Zero)
            {
                _expiredOnStartup.Add(info);
                prunedAny = true;
                continue;
            }

            var capturedKey = key;
            var capturedInfo = info;
            var timer = _timerFactory(remaining, () =>
            {
                if (_snoozes.Remove(capturedKey))
                {
                    PersistActiveSnoozes();
                    ReminderUnsnoozed?.Invoke(capturedInfo.ReminderId);
                    ReminderSnoozeExpired?.Invoke(capturedInfo);
                }
            });
            _snoozes[capturedKey] = (capturedInfo, timer, null);
        }

        foreach (var (batchId, entries) in activeBatches)
        {
            var remaining = entries.Max(e => e.Info.SnoozedUntil) - now;
            if (remaining <= TimeSpan.Zero)
            {
                foreach (var entry in entries)
                {
                    _expiredOnStartup.Add(entry.Info);
                }
                prunedAny = true;
                continue;
            }

            var batchKeys = entries.Select(static e => e.Key).ToList();
            var sharedTimer = _timerFactory(remaining, () => OnBatchTimerExpired(batchKeys));
            foreach (var (key, info) in entries)
            {
                var handle = new SharedBatchMemberTimer(key, batchKeys, _snoozes, sharedTimer);
                _snoozes[key] = (info, handle, batchId);
            }
        }

        if (prunedAny)
        {
            PersistActiveSnoozes();
        }
    }

    private void PersistActiveSnoozes()
    {
        if (_settings is null)
        {
            return;
        }

        var entries = _snoozes.Values
            .Select(static v => new PersistedSnoozeEntry(
                v.Info.ReminderId,
                v.Info.Body,
                v.Info.DueAt,
                v.Info.Duration.TotalMinutes,
                v.Info.SnoozedAt,
                v.Info.SnoozedUntil,
                v.BatchId))
            .ToArray();

        _settings.SaveActiveSnoozes(entries);
    }

    private void OnBatchTimerExpired(List<string> batchKeys)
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

        if (expired.Count > 0)
        {
            PersistActiveSnoozes();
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
    }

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

            if (removedAny)
            {
                PersistActiveSnoozes();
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
        CancelOccurrenceSnooze(reminderId, dueAt, persist: false);

        var info = new ReminderSnoozeInfo(reminderId, body, dueAt, duration, DateTimeOffset.Now);

        var timer = _timerFactory(duration, () =>
        {
            if (_snoozes.Remove(key))
            {
                PersistActiveSnoozes();
                ReminderUnsnoozed?.Invoke(reminderId);
                ReminderSnoozeExpired?.Invoke(info);
            }
        });

        _snoozes[key] = (info, timer, null);
        PersistActiveSnoozes();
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
        var batchId = Guid.NewGuid().ToString("N");
        var batchKeys = new List<string>(items.Count);
        var batchInfos = new List<ReminderSnoozeInfo>(items.Count);

        IsBatchUpdating = true;
        try
        {
            ClearDismissedBatch(items.Select(static i => i.ReminderId));

            foreach (var (reminderId, body, dueAt) in items)
            {
                CancelOccurrenceSnooze(reminderId, dueAt, persist: false);

                var key = OccurrenceKey(reminderId, dueAt);
                var info = new ReminderSnoozeInfo(reminderId, body, dueAt, duration, now);
                batchKeys.Add(key);
                batchInfos.Add(info);
            }

            var sharedTimer = _timerFactory(duration, () => OnBatchTimerExpired(batchKeys));

            for (var i = 0; i < batchKeys.Count; i++)
            {
                var handle = new SharedBatchMemberTimer(batchKeys[i], batchKeys, _snoozes, sharedTimer);
                _snoozes[batchKeys[i]] = (batchInfos[i], handle, batchId);
            }

            PersistActiveSnoozes();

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

    public void CancelOccurrenceSnooze(string reminderId, DateTimeOffset dueAt) =>
        CancelOccurrenceSnooze(reminderId, dueAt, persist: true);

    private void CancelOccurrenceSnooze(string reminderId, DateTimeOffset dueAt, bool persist)
    {
        var key = OccurrenceKey(reminderId, dueAt);
        if (_snoozes.Remove(key, out var entry))
        {
            entry.Timer.Dispose();
            if (persist)
            {
                PersistActiveSnoozes();
            }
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

        PersistActiveSnoozes();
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
                PersistActiveSnoozes();
                ReminderUnsnoozed?.Invoke(reminderId);
                ReminderSnoozeExpired?.Invoke(entry.Info);
            }
        }
    }

    private static MultiHopTimerHandle DefaultCreateTimer(TimeSpan interval, Action onTick)
    {
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        return new MultiHopTimerHandle(dispatcher, DateTimeOffset.Now + interval, onTick);
    }

    private sealed class MultiHopTimerHandle : IDisposable
    {
        private readonly DateTimeOffset _targetUntil;
        private readonly Action _onTick;
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        public MultiHopTimerHandle(Dispatcher dispatcher, DateTimeOffset targetUntil, Action onTick)
        {
            _targetUntil = targetUntil;
            _onTick = onTick;
            _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
            _timer.Tick += OnTimerTick;
            ScheduleNextHop();
        }

        private void ScheduleNextHop()
        {
            if (_disposed) return;

            var remaining = _targetUntil - DateTimeOffset.Now;
            var hop = remaining <= TimeSpan.FromMilliseconds(1)
                ? TimeSpan.FromMilliseconds(1)
                : remaining > MaxTimerHop
                    ? MaxTimerHop
                    : remaining;

            _timer.Interval = hop;
            _timer.Start();
        }

        private void OnTimerTick(object? sender, EventArgs e)
        {
            _timer.Stop();
            if (_disposed) return;

            if (DateTimeOffset.Now < _targetUntil - TimerTolerance)
            {
                ScheduleNextHop();
                return;
            }

            Dispose();
            _onTick();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }
    }

    private sealed class SharedBatchMemberTimer(
        string memberKey,
        IReadOnlyList<string> allBatchKeys,
        Dictionary<string, (ReminderSnoozeInfo Info, IDisposable Timer, string? BatchId)> activeSnoozes,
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
}
