using System.Globalization;
using PCConnect.Core.Domain;
using PCConnect.Infrastructure.Contexts.Reminders;

namespace PCConnect.Infrastructure.Contexts.Integrations;

public sealed record ResolvedGoogleCalendarTrigger(
    string GoogleEventId,
    string? ETag,
    int MinutesBefore,
    DateTimeOffset EventStartUtc,
    DateTimeOffset DueAtUtc,
    TimeSpan DueLocalTime,
    string Timezone,
    string Body);

/// <summary>
/// Maps a Google Calendar event and its calendar's default reminders into one
/// or more PCConnect reminder triggers based on each "Remind me X before"
/// offset. Events with no notification configured fall back to 0 minutes
/// before (the event's start time).
/// </summary>
public static class GoogleCalendarReminderMapper
{
    public static IReadOnlyList<ResolvedGoogleCalendarTrigger> ResolveTriggers(
        GoogleCalendarEventDto ev,
        IReadOnlyList<GoogleEventReminderDto> calendarDefaults,
        string? calendarTimeZone,
        string? userTimeZone)
    {
        if (string.Equals(ev.Status, "cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ev.SelfResponseStatus, "declined", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var timezone = ResolveIanaTimeZone(ev.StartTimeZone, calendarTimeZone, userTimeZone);
        if (!TryParseStart(ev, timezone, out var eventStartUtc, out var isAllDay))
        {
            return [];
        }

        var offsets = ResolveOffsets(ev, calendarDefaults, isAllDay);
        var title = string.IsNullOrWhiteSpace(ev.Summary) ? "(No title)" : ev.Summary.Trim();

        var triggers = new List<ResolvedGoogleCalendarTrigger>(offsets.Count);
        foreach (var minutesBefore in offsets)
        {
            var dueAtUtc = eventStartUtc.AddMinutes(-minutesBefore);
            var body = FormatBody(title, minutesBefore);
            var dueLocalTime = ConvertToLocalTime(dueAtUtc, timezone);

            triggers.Add(new ResolvedGoogleCalendarTrigger(
                ev.Id,
                ev.ETag,
                minutesBefore,
                eventStartUtc,
                dueAtUtc,
                dueLocalTime,
                timezone,
                body));
        }

        return triggers;
    }

    public static string FormatBody(string title, int minutesBefore)
    {
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? "(No title)" : title.Trim();
        var formatted = minutesBefore switch
        {
            0 => cleanTitle,
            > 0 => $"{cleanTitle} (in {FormatLeadTime(minutesBefore)})",
            _ => $"{cleanTitle} (after start)",
        };

        return formatted.Length <= ReminderService.MaxBodyLength
            ? formatted
            : formatted[..ReminderService.MaxBodyLength];
    }

    public static string FormatLeadTime(int minutes)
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

        var hours = minutes / 60;
        var remMinutes = minutes % 60;

        if (hours > 0 && remMinutes == 0)
        {
            return hours == 1 ? "1 hr" : $"{hours} hrs";
        }

        if (hours > 0)
        {
            var hrLabel = hours == 1 ? "1 hr" : $"{hours} hrs";
            return $"{hrLabel} {remMinutes} min";
        }

        return $"{minutes} min";
    }

    private static List<int> ResolveOffsets(
        GoogleCalendarEventDto ev,
        IReadOnlyList<GoogleEventReminderDto> calendarDefaults,
        bool isAllDay)
    {
        IEnumerable<GoogleEventReminderDto> source;
        if (ev.UseDefaultReminders)
        {
            if (!isAllDay)
            {
                source = calendarDefaults;
            }
            else
            {
                source = ev.ReminderOverrides.Count > 0 ? ev.ReminderOverrides : [];
            }
        }
        else
        {
            source = ev.ReminderOverrides;
        }

        var distinct = source
            .Select(static r => r.Minutes)
            .Distinct()
            .OrderByDescending(static m => m)
            .ToList();

        // Fallback when no notification ("None") is set on the event or calendar defaults.
        if (distinct.Count == 0)
        {
            distinct.Add(0);
        }

        return distinct;
    }

    private static bool TryParseStart(
        GoogleCalendarEventDto ev,
        string timezone,
        out DateTimeOffset eventStartUtc,
        out bool isAllDay)
    {
        if (!string.IsNullOrWhiteSpace(ev.StartDateTime) &&
            DateTimeOffset.TryParse(
                ev.StartDateTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var dto))
        {
            eventStartUtc = dto.ToUniversalTime();
            isAllDay = false;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(ev.StartDate) &&
            DateOnly.TryParseExact(
                ev.StartDate,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            var localMidnight = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var tz = FindTimeZoneOrUtc(timezone);
            var offset = tz.GetUtcOffset(localMidnight);
            eventStartUtc = new DateTimeOffset(localMidnight, offset).ToUniversalTime();
            isAllDay = true;
            return true;
        }

        eventStartUtc = default;
        isAllDay = false;
        return false;
    }

    internal static string ResolveIanaTimeZone(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var trimmed = candidate.Trim();
            if (string.Equals(trimmed, "UTC", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "GMT", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Etc/GMT", StringComparison.OrdinalIgnoreCase))
            {
                return "Etc/UTC";
            }

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(trimmed, out var ianaFromWindows) &&
                !string.IsNullOrWhiteSpace(ianaFromWindows))
            {
                trimmed = ianaFromWindows;
            }

            var verified = Normalise.IanaTimeZoneOrDefault(trimmed, " ");
            if (verified != " " &&
                (verified.Contains('/', StringComparison.Ordinal) ||
                 string.Equals(verified, "Etc/UTC", StringComparison.Ordinal)))
            {
                return verified;
            }
        }

        return "Etc/UTC";
    }

    private static TimeZoneInfo FindTimeZoneOrUtc(string timezone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private static TimeSpan ConvertToLocalTime(DateTimeOffset instantUtc, string timezone)
    {
        var tz = FindTimeZoneOrUtc(timezone);
        return TimeZoneInfo.ConvertTime(instantUtc, tz).TimeOfDay;
    }
}
