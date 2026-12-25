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

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
