using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using PCConnect.DbMigrator;
using PCConnect.Infrastructure.Contexts.Integrations;
using PCConnect.Infrastructure.Jobs;
using PCConnect.Infrastructure.Recurrence;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class GoogleCalendarTests
{
    private static readonly GoogleEventReminderDto[] DefaultTenMin = [new("popup", 10)];

    [Fact]
    public void Migration_0019_is_embedded_non_destructive_and_reversible()
    {
        var migration = Migrator.Load().SingleOrDefault(m => m.Version == "0019");
        migration.ShouldNotBeNull();
        migration.Name.ShouldBe("0019_google_calendar_integration");
        migration.IsDestructive.ShouldBeFalse();
        migration.Up.ShouldContain("CREATE TABLE google_calendar_connections");
        migration.Up.ShouldContain("CREATE TABLE google_calendar_selections");
        migration.Up.ShouldContain("CREATE TABLE google_calendar_synced_events");
        migration.Down.ShouldContain("DROP TABLE IF EXISTS google_calendar_synced_events");
    }

    [Fact]
    public void Explicit_override_triggers_X_minutes_before_event_start()
    {
        var ev = new GoogleCalendarEventDto(
            Id: "evt-1",
            ETag: "etag-1",
            Status: "confirmed",
            Summary: "Standup",
            StartDateTime: "2026-12-27T10:00:00Z",
            StartDate: null,
            StartTimeZone: "Europe/London",
            UseDefaultReminders: false,
            ReminderOverrides: [new("popup", 15)],
            SelfResponseStatus: "accepted");

        var triggers = GoogleCalendarReminderMapper.ResolveTriggers(ev, DefaultTenMin, "Europe/London", "Europe/London");

        triggers.Count.ShouldBe(1);
        triggers[0].MinutesBefore.ShouldBe(15);
        triggers[0].DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T09:45:00Z"));
        triggers[0].EventStartUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T10:00:00Z"));
        triggers[0].Body.ShouldBe("Standup (in 15 min)");
        triggers[0].Timezone.ShouldBe("Europe/London");
    }

    [Fact]
    public void Multiple_overrides_create_separate_triggers_and_deduplicate_same_minute()
    {
        var ev = new GoogleCalendarEventDto(
            Id: "evt-2",
            ETag: "etag-2",
            Status: "confirmed",
            Summary: "Board Meeting",
            StartDateTime: "2026-12-28T15:00:00Z",
            StartDate: null,
            StartTimeZone: "Etc/UTC",
            UseDefaultReminders: false,
            ReminderOverrides:
            [
                new("popup", 30),
                new("email", 30),
                new("popup", 1440),
            ],
            SelfResponseStatus: null);

        var triggers = GoogleCalendarReminderMapper.ResolveTriggers(ev, [], "Etc/UTC", "Etc/UTC");

        triggers.Select(t => t.MinutesBefore).ShouldBe([1440, 30]);
        triggers[0].Body.ShouldBe("Board Meeting (in 1 day)");
        triggers[0].DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T15:00:00Z"));
        triggers[1].Body.ShouldBe("Board Meeting (in 30 min)");
        triggers[1].DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-28T14:30:00Z"));
    }

    [Fact]
    public void Use_default_reminders_uses_calendar_defaults_for_timed_events_and_falls_back_to_start_time_when_empty()
    {
        var ev = new GoogleCalendarEventDto(
            Id: "evt-3",
            ETag: null,
            Status: "confirmed",
            Summary: "Dentist",
            StartDateTime: "2026-12-27T14:00:00Z",
            StartDate: null,
            StartTimeZone: "Europe/London",
            UseDefaultReminders: true,
            ReminderOverrides: [],
            SelfResponseStatus: null);

        var withDefaults = GoogleCalendarReminderMapper.ResolveTriggers(ev, DefaultTenMin, "Europe/London", "Europe/London");
        withDefaults.Single().MinutesBefore.ShouldBe(10);
        withDefaults.Single().DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T13:50:00Z"));
        withDefaults.Single().Body.ShouldBe("Dentist (in 10 min)");

        var withoutDefaults = GoogleCalendarReminderMapper.ResolveTriggers(ev, [], "Europe/London", "Europe/London");
        withoutDefaults.Single().MinutesBefore.ShouldBe(0);
        withoutDefaults.Single().DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T14:00:00Z"));
        withoutDefaults.Single().Body.ShouldBe("Dentist");
    }

    [Fact]
    public void Event_with_no_notification_falls_back_to_zero_minutes_before_start_time()
    {
        var ev = new GoogleCalendarEventDto(
            Id: "evt-4",
            ETag: null,
            Status: "confirmed",
            Summary: "Coffee Chat",
            StartDateTime: "2026-12-27T11:30:00Z",
            StartDate: null,
            StartTimeZone: "Europe/London",
            UseDefaultReminders: false,
            ReminderOverrides: [],
            SelfResponseStatus: null);

        var triggers = GoogleCalendarReminderMapper.ResolveTriggers(ev, DefaultTenMin, "Europe/London", "Europe/London");
        triggers.Count.ShouldBe(1);
        triggers[0].MinutesBefore.ShouldBe(0);
        triggers[0].DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T11:30:00Z"));
        triggers[0].Body.ShouldBe("Coffee Chat");
    }

    [Fact]
    public void All_day_event_falls_back_to_local_midnight_or_applies_override()
    {
        var allDayNoOverride = new GoogleCalendarEventDto(
            Id: "evt-all-day-1",
            ETag: null,
            Status: "confirmed",
            Summary: "Bank Holiday",
            StartDateTime: null,
            StartDate: "2026-12-27",
            StartTimeZone: null,
            UseDefaultReminders: true,
            ReminderOverrides: [],
            SelfResponseStatus: null);

        var midnightTrigger = GoogleCalendarReminderMapper.ResolveTriggers(
            allDayNoOverride, DefaultTenMin, "Europe/London", "Europe/London").Single();
        midnightTrigger.MinutesBefore.ShouldBe(0);
        midnightTrigger.DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-27T00:00:00Z"));
        midnightTrigger.DueLocalTime.ShouldBe(TimeSpan.Zero);
        midnightTrigger.Body.ShouldBe("Bank Holiday");

        var allDayWithOverride = allDayNoOverride with
        {
            Id = "evt-all-day-2",
            UseDefaultReminders = false,
            ReminderOverrides = [new("popup", 90)],
        };
        var overrideTrigger = GoogleCalendarReminderMapper.ResolveTriggers(
            allDayWithOverride, DefaultTenMin, "Europe/London", "Europe/London").Single();
        overrideTrigger.MinutesBefore.ShouldBe(90);
        overrideTrigger.DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-26T22:30:00Z"));
        overrideTrigger.Body.ShouldBe("Bank Holiday (in 1 hr 30 min)");
    }

    [Fact]
    public void Cancelled_and_declined_events_produce_no_triggers()
    {
        var baseEvent = new GoogleCalendarEventDto(
            Id: "evt-skip",
            ETag: null,
            Status: "cancelled",
            Summary: "Cancelled Meeting",
            StartDateTime: "2026-12-27T10:00:00Z",
            StartDate: null,
            StartTimeZone: "Etc/UTC",
            UseDefaultReminders: true,
            ReminderOverrides: [],
            SelfResponseStatus: "accepted");

        GoogleCalendarReminderMapper.ResolveTriggers(baseEvent, DefaultTenMin, "Etc/UTC", "Etc/UTC").ShouldBeEmpty();

        var declined = baseEvent with { Status = "confirmed", SelfResponseStatus = "declined" };
        GoogleCalendarReminderMapper.ResolveTriggers(declined, DefaultTenMin, "Etc/UTC", "Etc/UTC").ShouldBeEmpty();
    }

    [Fact]
    public async Task PcConnectClient_and_SettingsViewModel_round_trip_google_calendar_status_and_sync()
    {
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var status = new GoogleCalendarStatusResponse(
            IsConfigured: true,
            IsConnected: true,
            GoogleEmail: "adam@example.com",
            SyncEnabled: true,
            ConnectedAt: DateTimeOffset.Parse("2026-12-25T10:00:00Z"),
            LastSyncedAt: DateTimeOffset.Parse("2026-12-25T16:00:00Z"),
            LastSyncError: null,
            ImportedReminderCount: 3,
            Calendars:
            [
                new GoogleCalendarItemResponse("primary", "Personal", "Europe/London", true, true),
                new GoogleCalendarItemResponse("work@group.calendar.google.com", "Work", "Europe/London", false, false),
            ]);

        var calls = new List<string>();
        using var http = new HttpClient(new StubHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            object body = (req.Method.Method, req.RequestUri.AbsolutePath) switch
            {
                ("GET", "/v2/integrations/google-calendar") => status,
                ("POST", "/v2/integrations/google-calendar/sync") =>
                    new GoogleCalendarSyncResponse(2, 1, 0, DateTimeOffset.UtcNow, status),
                ("PATCH", "/v2/integrations/google-calendar") => status with { SyncEnabled = false },
                ("DELETE", "/v2/integrations/google-calendar") => new { },
                _ => throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}"),
            };

            return new HttpResponseMessage(
                req.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK)
            {
                Content = req.Method == HttpMethod.Delete
                    ? null
                    : new StringContent(JsonSerializer.Serialize(body, jsonOpts), Encoding.UTF8, "application/json"),
            };
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, Path.Combine(Path.GetTempPath(), $"gcal_test_{Guid.NewGuid():N}.json"));
        var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
        var vm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);

        var refreshCount = 0;
        vm.RemindersRefreshRequested += () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        };

        await vm.LoadGoogleCalendarAsync();
        vm.IsGoogleCalendarConfigured.ShouldBeTrue();
        vm.IsGoogleCalendarConnected.ShouldBeTrue();
        vm.GoogleCalendarEmail.ShouldBe("adam@example.com");
        vm.GoogleCalendars.Count.ShouldBe(2);
        vm.GoogleCalendars[0].DisplayLabel.ShouldBe("Personal (Primary)");

        await vm.SyncGoogleCalendarCommand.ExecuteAsync(null);
        refreshCount.ShouldBe(1);
        vm.GoogleCalendarStatusSummary.ShouldContain("2 added, 1 updated");

        await vm.ToggleGoogleCalendarSyncCommand.ExecuteAsync(null);
        vm.GoogleCalendarSyncEnabled.ShouldBeFalse();

        await vm.DisconnectGoogleCalendarCommand.ExecuteAsync(null);
        vm.IsGoogleCalendarConnected.ShouldBeFalse();
        vm.GoogleCalendars.ShouldBeEmpty();
        refreshCount.ShouldBe(2);

        calls.ShouldBe(
        [
            "GET /v2/integrations/google-calendar",
            "POST /v2/integrations/google-calendar/sync",
            "PATCH /v2/integrations/google-calendar",
            "DELETE /v2/integrations/google-calendar",
        ]);
    }

    [Fact]
    public void Migration_0020_is_embedded_non_destructive_and_reversible()
    {
        var migration = Migrator.Load().SingleOrDefault(m => m.Version == "0020");
        migration.ShouldNotBeNull();
        migration.Name.ShouldBe("0020_google_calendar_event_metadata");
        migration.IsDestructive.ShouldBeFalse();
        migration.Up.ShouldContain("background_color");
        migration.Up.ShouldContain("event_html_link");
        migration.Up.ShouldContain("event_color");
        migration.Down.ShouldContain("DROP COLUMN IF EXISTS event_color");
    }

    [Fact]
    public void Hex_color_and_html_link_sanitization_behave_safely()
    {
        GoogleCalendarReminderMapper.NormalizeHexColor("#abc").ShouldBe("#AABBCC");
        GoogleCalendarReminderMapper.NormalizeHexColor("#1a73e8").ShouldBe("#1A73E8");
        GoogleCalendarReminderMapper.NormalizeHexColor("not-a-color").ShouldBeNull();
        GoogleCalendarReminderMapper.NormalizeHexColor(null).ShouldBeNull();

        GoogleCalendarReminderMapper.ResolveEventColorHex("11", "#000000").ShouldBe("#D50000");
        GoogleCalendarReminderMapper.ResolveEventColorHex(null, "#0b8043").ShouldBe("#0B8043");
        GoogleCalendarReminderMapper.ResolveEventColorHex("999", "invalid").ShouldBe("#4285F4");

        // Classic API calendar hexes map to Modern Google Calendar UI hexes
        GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, "#9fe1e7").ShouldBe("#039BE5");
        GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, "#16a765").ShouldBe("#0B8043");
        GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, "#cca6ac").ShouldBe("#AD1457");
        GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, "#9fc6e7").ShouldBe("#4285F4");
        GoogleCalendarReminderMapper.ResolveEventColorHex(null, "#9fe1e7").ShouldBe("#039BE5");

        // Custom RGB calendar colours pass through unchanged
        GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, "#ff00aa").ShouldBe("#FF00AA");
        // Calendar colorId fallback when backgroundColor is absent
        GoogleCalendarReminderMapper.ResolveCalendarColorHex("14", null).ShouldBe("#039BE5");

        // eventLabelId custom label overrides colorId and calendar background
        var labelColors = new Dictionary<string, string>
        {
            ["label-magenta"] = "#d81b60",
            ["label-classic"] = "#9fe1e7",
        };
        GoogleCalendarReminderMapper.ResolveEventColorHex("7", "#039BE5", "label-magenta", labelColors)
            .ShouldBe("#D81B60");
        GoogleCalendarReminderMapper.ResolveEventColorHex(null, "#4285F4", "label-classic", labelColors)
            .ShouldBe("#039BE5");
        GoogleCalendarReminderMapper.ResolveEventColorHex(null, "#039BE5", "missing-label", labelColors)
            .ShouldBe("#039BE5");

        GoogleCalendarReminderMapper.SanitizeHtmlLink("https://www.google.com/calendar/event?eid=123")
            .ShouldBe("https://www.google.com/calendar/event?eid=123");
        GoogleCalendarReminderMapper.SanitizeHtmlLink("http://example.com/event").ShouldBeNull();
        GoogleCalendarReminderMapper.SanitizeHtmlLink("javascript:alert(1)").ShouldBeNull();
        GoogleCalendarReminderMapper.SanitizeHtmlLink("").ShouldBeNull();
    }

    [Fact]
    public void ResolveCalendarPageTriggers_preserves_recurring_master_and_maps_deleted_renamed_and_moved_exceptions()
    {
        var expander = new RecurrenceExpander(NullLogger<RecurrenceExpander>.Instance);
        var windowStart = DateTimeOffset.Parse("2026-12-07T00:00:00Z"); // Monday
        var windowEnd = DateTimeOffset.Parse("2026-12-20T23:59:59Z");

        var master = new GoogleCalendarEventDto(
            Id: "master-1",
            ETag: "etag-m",
            Status: "confirmed",
            Summary: "Team Sync",
            StartDateTime: "2026-12-07T10:00:00Z",
            StartDate: null,
            StartTimeZone: "Etc/UTC",
            UseDefaultReminders: false,
            ReminderOverrides: [new("popup", 15)],
            SelfResponseStatus: "accepted",
            HtmlLink: "https://calendar.google.com/calendar/event?eid=master",
            ColorId: "7",
            Recurrence: ["RRULE:FREQ=WEEKLY;BYDAY=MO,WE;UNTIL=20261231T235959Z"]);

        // Mon 7 Dec: normal
        var inst1 = new GoogleCalendarEventDto(
            Id: "master-1_20261207T100000Z",
            ETag: "e1",
            Status: "confirmed",
            Summary: "Team Sync",
            StartDateTime: "2026-12-07T10:00:00Z",
            StartDate: null,
            StartTimeZone: "Etc/UTC",
            UseDefaultReminders: false,
            ReminderOverrides: [new("popup", 15)],
            SelfResponseStatus: "accepted",
            RecurringEventId: "master-1",
            OriginalStartDateTime: "2026-12-07T10:00:00Z");

        // Wed 9 Dec: renamed
        var inst2Renamed = inst1 with
        {
            Id = "master-1_20261209T100000Z",
            Summary = "Team Sync (Retro)",
            StartDateTime = "2026-12-09T10:00:00Z",
            OriginalStartDateTime = "2026-12-09T10:00:00Z",
        };

        // Mon 14 Dec: moved to Tue 15 Dec 11:00
        var inst3Moved = inst1 with
        {
            Id = "master-1_20261214T100000Z",
            StartDateTime = "2026-12-15T11:00:00Z",
            OriginalStartDateTime = "2026-12-14T10:00:00Z",
        };

        // Wed 16 Dec: missing from page => deleted single occurrence => skipped override

        var page = new GoogleCalendarEventsPageDto(
            DefaultReminders: [],
            Events: [inst1, inst2Renamed, inst3Moved],
            RecurringMasters: new Dictionary<string, GoogleCalendarEventDto> { ["master-1"] = master });

        var triggers = GoogleCalendarReminderMapper.ResolveCalendarPageTriggers(
            page, "Etc/UTC", "#33B679", "Etc/UTC", expander, windowStart, windowEnd);

        var masterTrigger = triggers.Single(t => t.GoogleEventId == "master-1");
        masterTrigger.Rrule.ShouldBe("FREQ=WEEKLY;BYDAY=MO,WE");
        masterTrigger.RecurrenceUntil.ShouldNotBeNull();
        masterTrigger.ColorHex.ShouldBe("#039BE5");
        masterTrigger.HtmlLink.ShouldBe("https://calendar.google.com/calendar/event?eid=master");
        masterTrigger.DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-07T09:45:00Z"));
        masterTrigger.OccurrenceOverrides.ShouldNotBeNull();

        // Renamed Wed 9 Dec => CustomBody override
        masterTrigger.OccurrenceOverrides.ShouldContain(o =>
            o.OccursAtUtc == DateTimeOffset.Parse("2026-12-09T09:45:00Z") &&
            !o.IsSkipped &&
            o.CustomBody == "Team Sync (Retro) (in 15 min)");

        // Moved Mon 14 Dec => skipped original + standalone exception on Tue 15 Dec
        masterTrigger.OccurrenceOverrides.ShouldContain(o =>
            o.OccursAtUtc == DateTimeOffset.Parse("2026-12-14T09:45:00Z") &&
            o.IsSkipped);

        // Deleted Wed 16 Dec => skipped override
        masterTrigger.OccurrenceOverrides.ShouldContain(o =>
            o.OccursAtUtc == DateTimeOffset.Parse("2026-12-16T09:45:00Z") &&
            o.IsSkipped);

        var movedStandalone = triggers.Single(t => t.GoogleEventId == "master-1_20261214T100000Z");
        movedStandalone.Rrule.ShouldBeNull();
        movedStandalone.DueAtUtc.ShouldBe(DateTimeOffset.Parse("2026-12-15T10:45:00Z"));
        movedStandalone.ColorHex.ShouldBe("#039BE5"); // Inherits master series ColorId "7"

        // Single-occurrence colour override (ColorId "11" Tomato) becomes an exception trigger with Tomato colour
        var inst4Recolored = inst1 with
        {
            Id = "master-1_20261216T100000Z",
            StartDateTime = "2026-12-16T10:00:00Z",
            OriginalStartDateTime = "2026-12-16T10:00:00Z",
            ColorId = "11",
        };
        var pageWithColorOverride = new GoogleCalendarEventsPageDto(
            DefaultReminders: [],
            Events: [inst1, inst2Renamed, inst3Moved, inst4Recolored],
            RecurringMasters: new Dictionary<string, GoogleCalendarEventDto> { ["master-1"] = master });
        var triggersWithColor = GoogleCalendarReminderMapper.ResolveCalendarPageTriggers(
            pageWithColorOverride, "Etc/UTC", "#9FE1E7", "Etc/UTC", expander, windowStart, windowEnd);
        triggersWithColor.Single(t => t.GoogleEventId == "master-1_20261216T100000Z").ColorHex.ShouldBe("#D50000");
        triggersWithColor.Single(t => t.GoogleEventId == "master-1").OccurrenceOverrides!.ShouldContain(o =>
            o.OccursAtUtc == DateTimeOffset.Parse("2026-12-16T09:45:00Z") && o.IsSkipped);
    }

    [Fact]
    public void WorkerOptions_google_calendar_sync_interval_is_under_two_minutes()
    {
        var opts = new WorkerOptions();
        opts.GoogleCalendarSyncSeconds.ShouldBe(30);
        opts.GoogleCalendarSyncSeconds.ShouldBeLessThan(120);
    }

    [Fact]
    public async Task RemindersViewModel_RefreshCommand_syncs_google_calendar_before_loading_reminders_and_ignores_not_connected()
    {
        var calls = new List<string>();
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var returnNotConnected = false;

        using var http = new HttpClient(new StubHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/integrations/google-calendar/sync")
            {
                if (returnNotConnected)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"error":{"code":"google_calendar.not_connected","message":"Not connected"}}""", Encoding.UTF8, "application/json"),
                    };
                }

                var status = new GoogleCalendarStatusResponse(true, true, "adam@example.com", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 1, []);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new GoogleCalendarSyncResponse(0, 0, 0, DateTimeOffset.UtcNow, status), jsonOpts), Encoding.UTF8, "application/json"),
                };
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/reminders")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new Page<ReminderResponse>([], null), jsonOpts), Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);

        await vm.RefreshCommand.ExecuteAsync(null);
        var syncIdx = calls.IndexOf("POST /v2/integrations/google-calendar/sync");
        var remindersIdx = calls.IndexOf("GET /v2/reminders");
        syncIdx.ShouldBeGreaterThanOrEqualTo(0);
        remindersIdx.ShouldBeGreaterThan(syncIdx);

        calls.Clear();
        returnNotConnected = true;
        await vm.RefreshCommand.ExecuteAsync(null);
        var syncIdx2 = calls.IndexOf("POST /v2/integrations/google-calendar/sync");
        var remindersIdx2 = calls.IndexOf("GET /v2/reminders");
        syncIdx2.ShouldBeGreaterThanOrEqualTo(0);
        remindersIdx2.ShouldBeGreaterThan(syncIdx2);
        vm.StatusMessage.ShouldNotContain("not connected", Case.Insensitive);
    }

    [Fact]
    public void ReminderRow_and_EventDetailModal_expose_google_calendar_metadata()
    {
        var due = DateTimeOffset.UtcNow.AddHours(1);
        var gcalReminder = new ReminderResponse(
            Id: "rem-gc",
            Body: "Calendar Sync Event",
            DueAt: due,
            DueLocalTime: "10:00",
            Timezone: "Europe/London",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: due,
            UpdatedAt: due,
            DeviceIds: null,
            Source: "google_calendar",
            ExternalUrl: "https://calendar.google.com/calendar/event?eid=abc",
            ColorHex: "#0B8043");

        using var http = new HttpClient();
        var api = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var devices = new DevicesViewModel(api, NullLogger<DevicesViewModel>.Instance);
        var reminders = new RemindersViewModel(api, devices, NullLogger<RemindersViewModel>.Instance);
        reminders.Items.Add(gcalReminder);
        reminders.RebuildRows();

        var row = reminders.Rows.Single();
        row.IsFromGoogleCalendar.ShouldBeTrue();
        row.GoogleCalendarColorHex.ShouldBe("#0B8043");
        row.GoogleCalendarUrl.ShouldBe("https://calendar.google.com/calendar/event?eid=abc");

        var modal = new EventDetailModalViewModel
        {
            Id = row.Id,
            Title = row.Body,
            IsFromGoogleCalendar = row.IsFromGoogleCalendar,
            GoogleCalendarColorHex = row.GoogleCalendarColorHex ?? "#4285F4",
            GoogleCalendarUrl = row.GoogleCalendarUrl,
        };
        modal.IsFromGoogleCalendar.ShouldBeTrue();
        modal.HasGoogleCalendarUrl.ShouldBeTrue();
        modal.GoogleCalendarUrl.ShouldBe("https://calendar.google.com/calendar/event?eid=abc");
    }

    [Fact]
    public void EventOffsetMinutes_displays_true_event_time_on_recurring_google_calendar_row()
    {
        var alertLocal = new DateTimeOffset(DateTime.SpecifyKind(new DateTime(2026, 12, 31, 3, 0, 0), DateTimeKind.Local));
        var recurringGcal = new ReminderResponse(
            Id: "rem-meeting-330",
            Body: "meeting (in 30 min)",
            DueAt: alertLocal.ToUniversalTime(),
            DueLocalTime: "03:00",
            Timezone: TimeZoneInfo.Local.Id,
            Rrule: "FREQ=DAILY",
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: alertLocal.ToUniversalTime(),
            UpdatedAt: alertLocal.ToUniversalTime(),
            DeviceIds: null,
            Source: "google_calendar",
            ExternalUrl: "https://calendar.google.com/calendar/event?eid=meet",
            ColorHex: "#D81B60",
            EventOffsetMinutes: 30);

        using var http = new HttpClient();
        var api = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var devices = new DevicesViewModel(api, NullLogger<DevicesViewModel>.Instance);
        var reminders = new RemindersViewModel(api, devices, NullLogger<RemindersViewModel>.Instance);
        reminders.Items.Add(recurringGcal);
        reminders.RebuildRows();

        var row = reminders.RecurringRows.Single();
        row.GoogleCalendarOffsetMinutes.ShouldBe(30);
        row.GoogleCalendarColorHex.ShouldBe("#D81B60");
        row.Detail.ShouldContain("3:30");
        row.Detail.ShouldContain("30 min before");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
