using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class ReminderCatchUpTests
{
    private static DateTimeOffset LocalTodayAt(int hour, int minute, int dayOffset = 0)
    {
        var date = DateTime.Today.AddDays(dayOffset);
        var local = DateTime.SpecifyKind(new DateTime(date.Year, date.Month, date.Day, hour, minute, 0), DateTimeKind.Local);
        return new DateTimeOffset(local);
    }

    private static ReminderResponse MakeReminder(
        string id,
        string body,
        DateTimeOffset dueAt,
        bool isCompleted = false,
        string? rrule = null,
        DateTimeOffset? recurrenceUntil = null,
        IReadOnlyList<string>? deviceIds = null) =>
        new(
            Id: id,
            Body: body,
            DueAt: dueAt.ToUniversalTime(),
            DueLocalTime: dueAt.ToLocalTime().ToString("HH:mm"),
            Timezone: TimeZoneInfo.Local.Id,
            Rrule: rrule,
            RecurrenceUntil: recurrenceUntil,
            IsCompleted: isCompleted,
            CompletedAt: isCompleted ? dueAt.ToUniversalTime() : null,
            CreatedAt: dueAt.AddHours(-1).ToUniversalTime(),
            UpdatedAt: dueAt.AddHours(-1).ToUniversalTime(),
            DeviceIds: deviceIds);

    [Fact]
    public void One_time_reminder_at_0800_is_caught_up_at_1400()
    {
        var dueAt = LocalTodayAt(8, 0);
        var nowUtc = LocalTodayAt(14, 0).ToUniversalTime();
        var items = new[] { MakeReminder("rem-8am", "Take medication", dueAt) };

        var missed = ReminderPresenter.CollectMissedReminders(
            items,
            nowUtc,
            lastActiveUtc: null,
            thisDeviceId: "dev-1",
            isSnoozed: _ => false,
            getCachedOccurrence: (_, _) => null);

        missed.Count.ShouldBe(1);
        missed[0].ReminderId.ShouldBe("rem-8am");
        missed[0].Body.ShouldBe("Take medication");
        missed[0].IsRecurring.ShouldBeFalse();
        missed[0].DueAt.ToUniversalTime().ShouldBe(dueAt.ToUniversalTime());
    }

    [Fact]
    public void Skips_completed_snoozed_future_and_other_device_reminders()
    {
        var nowUtc = LocalTodayAt(14, 0).ToUniversalTime();
        var items = new[]
        {
            MakeReminder("done", "Already completed", LocalTodayAt(8, 0), isCompleted: true),
            MakeReminder("snoozed", "Currently snoozed", LocalTodayAt(9, 0)),
            MakeReminder("future", "Later today", LocalTodayAt(18, 0)),
            MakeReminder("other-pc", "For another PC", LocalTodayAt(10, 0), deviceIds: ["dev-other"]),
            MakeReminder("this-pc", "For this PC", LocalTodayAt(11, 0), deviceIds: ["dev-1"]),
        };

        var missed = ReminderPresenter.CollectMissedReminders(
            items,
            nowUtc,
            lastActiveUtc: null,
            thisDeviceId: "dev-1",
            isSnoozed: id => id == "snoozed",
            getCachedOccurrence: (_, _) => null);

        missed.Count.ShouldBe(1);
        missed[0].ReminderId.ShouldBe("this-pc");
    }

    [Fact]
    public void Multiple_missed_reminders_are_returned_in_chronological_order()
    {
        var nowUtc = LocalTodayAt(14, 0).ToUniversalTime();
        var items = new[]
        {
            MakeReminder("rem-11", "Late morning", LocalTodayAt(11, 30)),
            MakeReminder("rem-8", "Early morning", LocalTodayAt(8, 0)),
            MakeReminder("rem-13", "Lunch", LocalTodayAt(13, 0)),
        };

        var missed = ReminderPresenter.CollectMissedReminders(
            items,
            nowUtc,
            lastActiveUtc: null,
            thisDeviceId: null,
            isSnoozed: _ => false,
            getCachedOccurrence: (_, _) => null);

        missed.Select(m => m.ReminderId).ShouldBe(["rem-8", "rem-11", "rem-13"]);
    }

    [Fact]
    public void Hourly_recurring_series_collapses_to_single_latest_uncompleted_occurrence()
    {
        var start = LocalTodayAt(8, 0);
        var nowUtc = LocalTodayAt(12, 30).ToUniversalTime();
        var items = new[]
        {
            MakeReminder("rem-hourly", "Stand up and stretch", start, rrule: "FREQ=HOURLY;INTERVAL=1"),
        };

        // Mark 12:00 as completed and 11:00 as skipped; expect 10:00 as the latest missed occurrence.
        var missed = ReminderPresenter.CollectMissedReminders(
            items,
            nowUtc,
            lastActiveUtc: null,
            thisDeviceId: null,
            isSnoozed: _ => false,
            getCachedOccurrence: (_, occ) =>
            {
                var localHour = occ.ToLocalTime().Hour;
                if (localHour == 12)
                {
                    return new ReminderOccurrenceResponse(1, "rem-hourly", occ, "completed", occ, null, "Stand up and stretch");
                }
                if (localHour == 11)
                {
                    return new ReminderOccurrenceResponse(2, "rem-hourly", occ, "skipped", null, null, "Stand up and stretch");
                }
                return null;
            });

        missed.Count.ShouldBe(1);
        missed[0].ReminderId.ShouldBe("rem-hourly");
        missed[0].IsRecurring.ShouldBeTrue();
        missed[0].DueAt.ToLocalTime().Hour.ShouldBe(10);
    }

    [Fact]
    public void Yesterday_missed_daily_recurring_reminder_is_caught_up_when_last_active_precedes_it()
    {
        var start = LocalTodayAt(9, 0, dayOffset: -3);
        var lastActiveUtc = LocalTodayAt(7, 0, dayOffset: -1).ToUniversalTime();
        var nowUtc = LocalTodayAt(8, 0, dayOffset: 0).ToUniversalTime();

        var items = new[]
        {
            MakeReminder("rem-daily", "Daily check-in", start, rrule: "FREQ=DAILY;INTERVAL=1"),
        };

        var missed = ReminderPresenter.CollectMissedReminders(
            items,
            nowUtc,
            lastActiveUtc,
            thisDeviceId: null,
            isSnoozed: _ => false,
            getCachedOccurrence: (_, _) => null);

        missed.Count.ShouldBe(1);
        missed[0].ReminderId.ShouldBe("rem-daily");
        missed[0].IsRecurring.ShouldBeTrue();
        DateOnly.FromDateTime(missed[0].DueAt.ToLocalTime().Date).ShouldBe(DateOnly.FromDateTime(DateTime.Today.AddDays(-1)));
        missed[0].DueAt.ToLocalTime().Hour.ShouldBe(9);
    }

    [Fact]
    public void CompanionSettings_RecordLastActiveUtc_persists_and_reloads()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"pcconnect_lastactive_test_{Guid.NewGuid():N}.json");
        try
        {
            var expected = new DateTimeOffset(2026, 12, 24, 9, 15, 0, TimeSpan.Zero);
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempFile);
            settings.RecordLastActiveUtc(expected, force: true);

            var reloaded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempFile);
            reloaded.LastActiveUtc.ShouldNotBeNull();
            reloaded.LastActiveUtc!.Value.ToUniversalTime().ShouldBe(expected);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
