using System.Globalization;
using PCConnect.Core.Domain;
using PCConnect.Infrastructure.Contexts.Reminders;
using PCConnect.Infrastructure.Recurrence;

namespace PCConnect.Infrastructure.Contexts.Integrations;

public sealed record GoogleCalendarOccurrenceOverride(
    DateTimeOffset OccursAtUtc,
    bool IsSkipped,
    string? CustomBody);

public sealed record ResolvedGoogleCalendarTrigger(
    string GoogleEventId,
    string? ETag,
    int MinutesBefore,
    DateTimeOffset EventStartUtc,
    DateTimeOffset DueAtUtc,
    TimeSpan DueLocalTime,
    string Timezone,
    string Body,
    string? HtmlLink = null,
    string? ColorHex = null,
    string? Rrule = null,
    DateTimeOffset? RecurrenceUntil = null,
    IReadOnlyList<GoogleCalendarOccurrenceOverride>? OccurrenceOverrides = null);

/// <summary>
/// Maps Google Calendar events and their calendars' default reminders into
/// PCConnect reminder triggers based on each "Remind me X before" offset.
/// Recurring master events are preserved as native PCConnect RRULE series with
/// per-occurrence overrides for deleted, moved, or renamed instances.
/// Events with no notification configured fall back to 0 minutes before
/// (the event's start time).
/// </summary>
public static class GoogleCalendarReminderMapper
{
    public const string DefaultGoogleCalendarColorHex = "#4285F4";

    private static readonly Dictionary<string, string> EventColorPalette = new(StringComparer.Ordinal)
    {
        ["1"] = "#7986CB",  // Lavender
        ["2"] = "#33B679",  // Sage
        ["3"] = "#8E24AA",  // Grape
        ["4"] = "#E67C73",  // Flamingo
        ["5"] = "#F6BF26",  // Banana
        ["6"] = "#F4511E",  // Tangerine
        ["7"] = "#039BE5",  // Peacock
        ["8"] = "#616161",  // Graphite
        ["9"] = "#3F51B5",  // Blueberry
        ["10"] = "#0B8043", // Basil
        ["11"] = "#D50000", // Tomato
    };

    private static readonly Dictionary<string, string> CalendarColorPalette = new(StringComparer.Ordinal)
    {
        ["1"] = "#795548",  // Cocoa
        ["2"] = "#E67C73",  // Flamingo
        ["3"] = "#D50000",  // Tomato
        ["4"] = "#F4511E",  // Tangerine
        ["5"] = "#EF6C00",  // Pumpkin
        ["6"] = "#F09300",  // Mango
        ["7"] = "#009688",  // Eucalyptus
        ["8"] = "#0B8043",  // Basil
        ["9"] = "#7CB342",  // Pistachio
        ["10"] = "#C0CA33", // Avocado
        ["11"] = "#E4C441", // Citron
        ["12"] = "#F6BF26", // Banana
        ["13"] = "#33B679", // Sage
        ["14"] = "#039BE5", // Peacock
        ["15"] = "#4285F4", // Cobalt
        ["16"] = "#3F51B5", // Blueberry
        ["17"] = "#7986CB", // Lavender
        ["18"] = "#B39DDB", // Wisteria
        ["19"] = "#616161", // Graphite
        ["20"] = "#A79B8E", // Birch
        ["21"] = "#AD1457", // Beetroot
        ["22"] = "#D81B60", // Cherry Blossom
        ["23"] = "#8E24AA", // Grape
        ["24"] = "#9E69AF", // Amethyst
    };

    private static readonly Dictionary<string, string> ClassicToModernColors = new(StringComparer.OrdinalIgnoreCase)
    {
        // Classic API calendar colors -> Modern Google Calendar UI colors
        ["#AC725E"] = "#795548",
        ["#D06B64"] = "#E67C73",
        ["#F83A22"] = "#D50000",
        ["#FA573C"] = "#F4511E",
        ["#FF7537"] = "#EF6C00",
        ["#FFAD46"] = "#F09300",
        ["#42D692"] = "#009688",
        ["#16A765"] = "#0B8043",
        ["#7BD148"] = "#7CB342",
        ["#B3DC6C"] = "#C0CA33",
        ["#FBE983"] = "#E4C441",
        ["#FAD165"] = "#F6BF26",
        ["#92E1C0"] = "#33B679",
        ["#9FE1E7"] = "#039BE5",
        ["#9FC6E7"] = "#4285F4",
        ["#4986E7"] = "#3F51B5",
        ["#9A9CFF"] = "#7986CB",
        ["#B99AFF"] = "#B39DDB",
        ["#C2C2C2"] = "#616161",
        ["#CABDBF"] = "#A79B8E",
        ["#CCA6AC"] = "#AD1457",
        ["#F691B2"] = "#D81B60",
        ["#CD74E6"] = "#8E24AA",
        ["#A47AE2"] = "#9E69AF",

        // Classic API event colors -> Modern Google Calendar UI colors
        ["#A4BDFC"] = "#7986CB",
        ["#7AE7BF"] = "#33B679",
        ["#DBADFF"] = "#8E24AA",
        ["#FF887C"] = "#E67C73",
        ["#FBD75B"] = "#F6BF26",
        ["#FFB878"] = "#F4511E",
        ["#46D6DB"] = "#039BE5",
        ["#E1E1E1"] = "#616161",
        ["#5484ED"] = "#3F51B5",
        ["#51B749"] = "#0B8043",
        ["#DC2127"] = "#D50000",
    };

    private static readonly string[] WeekdayCodes = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"];

    private static readonly HashSet<string> SupportedFrequencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HOURLY", "DAILY", "WEEKLY", "MONTHLY", "YEARLY",
    };

    private static readonly HashSet<string> UnsupportedRuleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "BYSETPOS", "BYHOUR", "BYMINUTE", "BYSECOND", "BYYEARDAY", "BYWEEKNO",
    };

    public static string? NormalizeHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('#'))
        {
            return null;
        }

        var hex = trimmed[1..];
        if (hex.Length == 3 && hex.All(IsHexDigit))
        {
            return string.Concat(
                "#",
                char.ToUpperInvariant(hex[0]), char.ToUpperInvariant(hex[0]),
                char.ToUpperInvariant(hex[1]), char.ToUpperInvariant(hex[1]),
                char.ToUpperInvariant(hex[2]), char.ToUpperInvariant(hex[2]));
        }

        if (hex.Length == 6 && hex.All(IsHexDigit))
        {
            return "#" + hex.ToUpperInvariant();
        }

        return null;
    }

    public static string ResolveCalendarColorHex(string? calendarColorId, string? calendarBackgroundColor)
    {
        var normalized = NormalizeHexColor(calendarBackgroundColor);
        if (normalized is not null)
        {
            return ClassicToModernColors.TryGetValue(normalized, out var modern)
                ? modern
                : normalized;
        }

        if (!string.IsNullOrWhiteSpace(calendarColorId) &&
            CalendarColorPalette.TryGetValue(calendarColorId.Trim(), out var mapped))
        {
            return mapped;
        }

        return DefaultGoogleCalendarColorHex;
    }

    public static string ResolveEventColorHex(
        string? eventColorId,
        string? calendarBackgroundColor,
        string? eventLabelId = null,
        IReadOnlyDictionary<string, string>? eventLabelColors = null)
    {
        if (!string.IsNullOrWhiteSpace(eventLabelId) &&
            eventLabelColors is not null &&
            eventLabelColors.TryGetValue(eventLabelId.Trim(), out var labelBg) &&
            !string.IsNullOrWhiteSpace(labelBg))
        {
            return ResolveCalendarColorHex(null, labelBg);
        }

        if (!string.IsNullOrWhiteSpace(eventColorId))
        {
            var id = eventColorId.Trim();
            if (EventColorPalette.TryGetValue(id, out var mapped))
            {
                return mapped;
            }

            if (CalendarColorPalette.TryGetValue(id, out var mappedCal))
            {
                return mappedCal;
            }
        }

        return ResolveCalendarColorHex(null, calendarBackgroundColor);
    }

    public static string? SanitizeHtmlLink(string? htmlLink)
    {
        if (string.IsNullOrWhiteSpace(htmlLink))
        {
            return null;
        }

        return Uri.TryCreate(htmlLink.Trim(), UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : null;
    }

    public static IReadOnlyList<ResolvedGoogleCalendarTrigger> ResolveTriggers(
        GoogleCalendarEventDto ev,
        IReadOnlyList<GoogleEventReminderDto> calendarDefaults,
        string? calendarTimeZone,
        string? userTimeZone,
        string? calendarBackgroundColor = null,
        IReadOnlyDictionary<string, string>? eventLabelColors = null)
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
        var htmlLink = SanitizeHtmlLink(ev.HtmlLink);
        var colorHex = ResolveEventColorHex(ev.ColorId, calendarBackgroundColor, ev.EventLabelId, eventLabelColors);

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
                body,
                htmlLink,
                colorHex));
        }

        return triggers;
    }

    public static IReadOnlyList<ResolvedGoogleCalendarTrigger> ResolveCalendarPageTriggers(
        GoogleCalendarEventsPageDto page,
        string? calendarTimeZone,
        string? calendarBackgroundColor,
        string? userTimeZone,
        RecurrenceExpander expander,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc)
    {
        var results = new List<ResolvedGoogleCalendarTrigger>();
        var groupedByMaster = new Dictionary<string, List<GoogleCalendarEventDto>>(StringComparer.Ordinal);

        foreach (var ev in page.Events)
        {
            if (string.Equals(ev.Status, "cancelled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ev.SelfResponseStatus, "declined", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(ev.RecurringEventId))
            {
                if (!groupedByMaster.TryGetValue(ev.RecurringEventId, out var list))
                {
                    list = [];
                    groupedByMaster[ev.RecurringEventId] = list;
                }
                list.Add(ev);
                continue;
            }

            if (ev.Recurrence is { Count: > 0 } &&
                TryResolveRecurringSeriesTriggerSet(
                    ev, [], page.DefaultReminders, calendarTimeZone, calendarBackgroundColor, userTimeZone,
                    expander, windowStartUtc, windowEndUtc, page.EventLabelColors, out var standaloneSeries))
            {
                results.AddRange(standaloneSeries);
            }
            else
            {
                results.AddRange(ResolveTriggers(ev, page.DefaultReminders, calendarTimeZone, userTimeZone, calendarBackgroundColor, page.EventLabelColors));
            }
        }

        foreach (var (masterId, instances) in groupedByMaster)
        {
            GoogleCalendarEventDto? master = null;
            page.RecurringMasters?.TryGetValue(masterId, out master);

            if (master is not null &&
                !string.Equals(master.Status, "cancelled", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(master.SelfResponseStatus, "declined", StringComparison.OrdinalIgnoreCase) &&
                master.Recurrence is { Count: > 0 } &&
                TryResolveRecurringSeriesTriggerSet(
                    master, instances, page.DefaultReminders, calendarTimeZone, calendarBackgroundColor, userTimeZone,
                    expander, windowStartUtc, windowEndUtc, page.EventLabelColors, out var masterTriggers))
            {
                results.AddRange(masterTriggers);
            }
            else
            {
                // Master definition missing, cancelled, or uses an unsupported exotic rule:
                // fall back to importing active instances individually.
                foreach (var instance in instances)
                {
                    results.AddRange(ResolveTriggers(instance, page.DefaultReminders, calendarTimeZone, userTimeZone, calendarBackgroundColor, page.EventLabelColors));
                }
            }
        }

        return results;
    }

    private static bool TryResolveRecurringSeriesTriggerSet(
        GoogleCalendarEventDto master,
        IReadOnlyList<GoogleCalendarEventDto> instances,
        IReadOnlyList<GoogleEventReminderDto> calendarDefaults,
        string? calendarTimeZone,
        string? calendarBackgroundColor,
        string? userTimeZone,
        RecurrenceExpander expander,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        IReadOnlyDictionary<string, string>? eventLabelColors,
        out List<ResolvedGoogleCalendarTrigger> triggers)
    {
        triggers = [];
        var timezone = ResolveIanaTimeZone(master.StartTimeZone, calendarTimeZone, userTimeZone);
        if (!TryParseStart(master, timezone, out var masterStartUtc, out var isAllDay))
        {
            return false;
        }

        var masterOffsets = ResolveOffsets(master, calendarDefaults, isAllDay);
        var masterTitle = string.IsNullOrWhiteSpace(master.Summary) ? "(No title)" : master.Summary.Trim();
        var masterHtmlLink = SanitizeHtmlLink(master.HtmlLink);
        var effectiveMasterColorId = master.ColorId;
        var effectiveMasterLabelId = master.EventLabelId;

        if (string.IsNullOrWhiteSpace(effectiveMasterColorId) &&
            string.IsNullOrWhiteSpace(effectiveMasterLabelId) &&
            instances.Count > 0)
        {
            var distinctInstanceColors = instances
                .Where(static i => !string.IsNullOrWhiteSpace(i.EventLabelId) || !string.IsNullOrWhiteSpace(i.ColorId))
                .Select(static i => (Label: i.EventLabelId?.Trim(), Color: i.ColorId?.Trim()))
                .Distinct()
                .ToList();

            if (distinctInstanceColors.Count == 1 &&
                instances.All(static i => !string.IsNullOrWhiteSpace(i.EventLabelId) || !string.IsNullOrWhiteSpace(i.ColorId)))
            {
                effectiveMasterLabelId = distinctInstanceColors[0].Label;
                effectiveMasterColorId = distinctInstanceColors[0].Color;
            }
        }

        var masterColorHex = ResolveEventColorHex(
            effectiveMasterColorId, calendarBackgroundColor, effectiveMasterLabelId, eventLabelColors);

        var translatedRules = new Dictionary<int, (string Rrule, DateTimeOffset? UntilUtc, DateTimeOffset DueAtUtc)>();
        foreach (var minutesBefore in masterOffsets)
        {
            var dueAtUtc = masterStartUtc.AddMinutes(-minutesBefore);
            if (!TryTranslateMasterRecurrence(master.Recurrence, masterStartUtc, dueAtUtc, minutesBefore, timezone, expander, out var rrule, out var untilUtc))
            {
                return false;
            }
            translatedRules[minutesBefore] = (rrule, untilUtc, dueAtUtc);
        }

        var exceptionTriggers = new List<ResolvedGoogleCalendarTrigger>();
        var exceptionInstanceIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var minutesBefore in masterOffsets)
        {
            var (rrule, untilUtc, dueAtUtc) = translatedRules[minutesBefore];
            var masterBody = FormatBody(masterTitle, minutesBefore);
            var dueLocalTime = ConvertToLocalTime(dueAtUtc, timezone);

            var overrides = new List<GoogleCalendarOccurrenceOverride>();
            if (instances.Count > 0)
            {
                var expandFrom = windowStartUtc > dueAtUtc ? windowStartUtc : dueAtUtc;
                var expectedDueInstants = expandFrom <= windowEndUtc
                    ? expander.Expand(rrule, dueAtUtc, timezone, expandFrom, windowEndUtc, untilUtc)
                    : [];

                var matchedOriginalMinutes = new HashSet<long>();
                var overrideByMinute = new Dictionary<long, GoogleCalendarOccurrenceOverride>();

                foreach (var inst in instances)
                {
                    var instTz = ResolveIanaTimeZone(inst.StartTimeZone, master.StartTimeZone, calendarTimeZone, userTimeZone);
                    if (!TryParseStart(inst, instTz, out var instStartUtc, out var instAllDay))
                    {
                        continue;
                    }

                    var originalStartUtc = TryParseOriginalStart(inst, instTz, out var origUtc) ? origUtc : instStartUtc;
                    var originalDueUtc = originalStartUtc.AddMinutes(-minutesBefore);
                    var origMinuteKey = ToUtcMinuteKey(originalDueUtc);

                    var instOffsets = ResolveOffsets(inst, calendarDefaults, instAllDay);
                    var movedOrRescheduled = Math.Abs((instStartUtc - originalStartUtc).TotalMinutes) >= 1.0;
                    var customOffsetChanged = !inst.UseDefaultReminders && !instOffsets.SequenceEqual(masterOffsets);
                    var hasInstanceExplicitColor = !string.IsNullOrWhiteSpace(inst.EventLabelId) || !string.IsNullOrWhiteSpace(inst.ColorId);
                    var instColorHex = hasInstanceExplicitColor
                        ? ResolveEventColorHex(inst.ColorId, calendarBackgroundColor, inst.EventLabelId, eventLabelColors)
                        : masterColorHex;
                    var customColorChanged = hasInstanceExplicitColor &&
                                             !string.Equals(instColorHex, masterColorHex, StringComparison.OrdinalIgnoreCase);

                    if (movedOrRescheduled || customOffsetChanged || customColorChanged)
                    {
                        matchedOriginalMinutes.Add(origMinuteKey);
                        overrideByMinute[origMinuteKey] = new GoogleCalendarOccurrenceOverride(originalDueUtc, IsSkipped: true, CustomBody: null);
                        if (exceptionInstanceIds.Add(inst.Id))
                        {
                            var effectiveInst = inst with
                            {
                                ColorId = string.IsNullOrWhiteSpace(inst.ColorId) ? effectiveMasterColorId : inst.ColorId,
                                EventLabelId = string.IsNullOrWhiteSpace(inst.EventLabelId) ? effectiveMasterLabelId : inst.EventLabelId,
                            };
                            exceptionTriggers.AddRange(ResolveTriggers(effectiveInst, calendarDefaults, calendarTimeZone, userTimeZone, calendarBackgroundColor, eventLabelColors));
                        }
                        continue;
                    }

                    matchedOriginalMinutes.Add(origMinuteKey);
                    var instTitle = string.IsNullOrWhiteSpace(inst.Summary) ? "(No title)" : inst.Summary.Trim();
                    var instBody = FormatBody(instTitle, minutesBefore);
                    if (!string.Equals(instBody, masterBody, StringComparison.Ordinal))
                    {
                        overrideByMinute[origMinuteKey] = new GoogleCalendarOccurrenceOverride(originalDueUtc, IsSkipped: false, CustomBody: instBody);
                    }
                }

                // Any expected occurrence in the sync window that is missing from active instances
                // was cancelled or declined in Google Calendar.
                foreach (var expectedDueUtc in expectedDueInstants)
                {
                    var expectedKey = ToUtcMinuteKey(expectedDueUtc);
                    if (!matchedOriginalMinutes.Contains(expectedKey) && !overrideByMinute.ContainsKey(expectedKey))
                    {
                        overrideByMinute[expectedKey] = new GoogleCalendarOccurrenceOverride(expectedDueUtc, IsSkipped: true, CustomBody: null);
                    }
                }

                if (overrideByMinute.Count > 0)
                {
                    overrides.AddRange(overrideByMinute.Values.OrderBy(static o => o.OccursAtUtc));
                }
            }

            triggers.Add(new ResolvedGoogleCalendarTrigger(
                master.Id,
                master.ETag,
                minutesBefore,
                masterStartUtc,
                dueAtUtc,
                dueLocalTime,
                timezone,
                masterBody,
                masterHtmlLink,
                masterColorHex,
                rrule,
                untilUtc,
                overrides.Count > 0 ? overrides : null));
        }

        triggers.AddRange(exceptionTriggers);
        return true;
    }

    public static bool TryTranslateMasterRecurrence(
        IReadOnlyList<string>? recurrenceLines,
        DateTimeOffset eventStartUtc,
        DateTimeOffset dueAtUtc,
        int minutesBefore,
        string timezone,
        RecurrenceExpander expander,
        out string rrule,
        out DateTimeOffset? recurrenceUntil)
    {
        rrule = string.Empty;
        recurrenceUntil = null;

        if (recurrenceLines is null || recurrenceLines.Count == 0)
        {
            return false;
        }

        string? rruleLine = null;
        foreach (var line in recurrenceLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.StartsWith("RDATE", StringComparison.OrdinalIgnoreCase))
            {
                // Arbitrary extra dates cannot be represented as a single RRULE.
                return false;
            }

            if (trimmed.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
            {
                rruleLine = trimmed["RRULE:".Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(rruleLine))
        {
            return false;
        }

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in rruleLine.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0 || eq == segment.Length - 1)
            {
                continue;
            }

            var key = segment[..eq].Trim().ToUpperInvariant();
            var value = segment[(eq + 1)..].Trim();
            if (UnsupportedRuleKeys.Contains(key))
            {
                return false;
            }

            parts[key] = value;
        }

        if (!parts.TryGetValue("FREQ", out var freqRaw) || !SupportedFrequencies.Contains(freqRaw))
        {
            return false;
        }

        var freq = freqRaw.ToUpperInvariant();
        if (parts.TryGetValue("UNTIL", out var untilRaw))
        {
            if (!TryParseRruleUntil(untilRaw, timezone, out var eventUntilUtc))
            {
                return false;
            }

            recurrenceUntil = eventUntilUtc.AddMinutes(-minutesBefore);
            parts.Remove("UNTIL");
        }

        parts.Remove("WKST");

        var tz = FindTimeZoneOrUtc(timezone);
        var eventLocal = TimeZoneInfo.ConvertTime(eventStartUtc, tz);
        var triggerLocal = TimeZoneInfo.ConvertTime(dueAtUtc, tz);
        var dayShift = DateOnly.FromDateTime(triggerLocal.Date).DayNumber - DateOnly.FromDateTime(eventLocal.Date).DayNumber;

        if (dayShift != 0)
        {
            if (freq == "WEEKLY")
            {
                if (parts.TryGetValue("BYDAY", out var byDayRaw))
                {
                    var shiftedCodes = new List<string>();
                    foreach (var token in byDayRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var idx = Array.FindIndex(WeekdayCodes, c => c.Equals(token, StringComparison.OrdinalIgnoreCase));
                        if (idx < 0)
                        {
                            return false;
                        }

                        var shiftedIdx = ((idx + (dayShift % 7)) % 7 + 7) % 7;
                        shiftedCodes.Add(WeekdayCodes[shiftedIdx]);
                    }
                    parts["BYDAY"] = string.Join(",", shiftedCodes);
                }
            }
            else if (freq == "YEARLY")
            {
                // Strip BYMONTH/BYMONTHDAY if they only echoed the event start date,
                // letting the shifted DTSTART drive the trigger date.
                if (parts.TryGetValue("BYMONTH", out var bmRaw))
                {
                    if (!int.TryParse(bmRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bm) || bm != eventLocal.Month)
                    {
                        return false;
                    }
                    parts.Remove("BYMONTH");
                }

                if (parts.TryGetValue("BYMONTHDAY", out var bmdRaw))
                {
                    if (!int.TryParse(bmdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bmd) || bmd != eventLocal.Day)
                    {
                        return false;
                    }
                    parts.Remove("BYMONTHDAY");
                }

                if (parts.ContainsKey("BYDAY"))
                {
                    return false;
                }
            }
            else if (freq == "MONTHLY")
            {
                if (parts.ContainsKey("BYDAY"))
                {
                    return false;
                }

                if (triggerLocal.Month != eventLocal.Month || triggerLocal.Day > 28)
                {
                    return false;
                }

                if (parts.ContainsKey("BYMONTHDAY"))
                {
                    parts["BYMONTHDAY"] = triggerLocal.Day.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        var orderedSegments = new List<string> { $"FREQ={freq}" };
        foreach (var key in new[] { "INTERVAL", "BYDAY", "BYMONTHDAY", "BYMONTH", "COUNT" })
        {
            if (parts.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                orderedSegments.Add($"{key}={val.ToUpperInvariant()}");
            }
        }

        var candidate = string.Join(";", orderedSegments);
        if (candidate.Length > 255)
        {
            return false;
        }

        if (!expander.TryValidate(candidate, dueAtUtc, out _))
        {
            return false;
        }

        rrule = candidate;
        return true;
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
        out bool isAllDay) =>
        TryParseEventTime(ev.StartDateTime, ev.StartDate, timezone, out eventStartUtc, out isAllDay);

    private static bool TryParseOriginalStart(
        GoogleCalendarEventDto ev,
        string timezone,
        out DateTimeOffset originalStartUtc) =>
        TryParseEventTime(ev.OriginalStartDateTime, ev.OriginalStartDate, timezone, out originalStartUtc, out _);

    private static bool TryParseEventTime(
        string? dateTimeStr,
        string? dateStr,
        string timezone,
        out DateTimeOffset instantUtc,
        out bool isAllDay)
    {
        if (!string.IsNullOrWhiteSpace(dateTimeStr) &&
            DateTimeOffset.TryParse(
                dateTimeStr,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var dto))
        {
            instantUtc = dto.ToUniversalTime();
            isAllDay = false;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(dateStr) &&
            DateOnly.TryParseExact(
                dateStr,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            var localMidnight = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var tz = FindTimeZoneOrUtc(timezone);
            var offset = tz.GetUtcOffset(localMidnight);
            instantUtc = new DateTimeOffset(localMidnight, offset).ToUniversalTime();
            isAllDay = true;
            return true;
        }

        instantUtc = default;
        isAllDay = false;
        return false;
    }

    private static bool TryParseRruleUntil(string raw, string timezone, out DateTimeOffset untilUtc)
    {
        if (DateTimeOffset.TryParseExact(
            raw,
            "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var exactUtc))
        {
            untilUtc = exactUtc;
            return true;
        }

        if (DateOnly.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var localEndOfDay = date.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Unspecified);
            var tz = FindTimeZoneOrUtc(timezone);
            var offset = tz.GetUtcOffset(localEndOfDay);
            untilUtc = new DateTimeOffset(localEndOfDay, offset).ToUniversalTime();
            return true;
        }

        untilUtc = default;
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

    private static long ToUtcMinuteKey(DateTimeOffset dt) =>
        dt.ToUniversalTime().ToUnixTimeSeconds() / 60;

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') ||
        (c >= 'a' && c <= 'f') ||
        (c >= 'A' && c <= 'F');
}
