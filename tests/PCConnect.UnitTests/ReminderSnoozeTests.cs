using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class ReminderSnoozeTests : IDisposable
{
    private readonly MockHttpMessageHandler _handler = new();
    private readonly HttpClient _http;
    private readonly PcConnectClient _api;
    private readonly ReminderSnoozeService _snoozeService;
    private readonly RemindersViewModel _vm;
    private Action? _capturedTimerTick;

    public ReminderSnoozeTests()
    {
        _http = new HttpClient(_handler);
        _api = new PcConnectClient(_http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        _snoozeService = new ReminderSnoozeService((_, onTick) =>
        {
            _capturedTimerTick = onTick;
            return new DisposableAction(() => _capturedTimerTick = null);
        });
        _vm = new RemindersViewModel(_api,
            new DevicesViewModel(_api, NullLogger<DevicesViewModel>.Instance),
            NullLogger<RemindersViewModel>.Instance,
            _snoozeService);
        _vm.Initialise();
    }

    [Theory]
    [InlineData(10, "10 mins")]
    [InlineData(30, "30 mins")]
    [InlineData(60, "1 hour")]
    [InlineData(120, "2 hours")]
    [InlineData(1440, "1 day")]
    [InlineData(2880, "2 days")]
    [InlineData(10080, "1 week")]
    [InlineData(20160, "2 weeks")]
    public void ReminderSnoozeInfo_FormatDuration_formats_naturally(int minutes, string expected)
    {
        var duration = TimeSpan.FromMinutes(minutes);
        ReminderSnoozeInfo.FormatDuration(duration).ShouldBe(expected);
    }

    [Fact]
    public void Snooze_sets_active_snooze_and_fires_ReminderSnoozed_event()
    {
        ReminderSnoozeInfo? eventInfo = null;
        _snoozeService.ReminderSnoozed += info => eventInfo = info;

        var due = DateTimeOffset.Now.AddMinutes(-5);
        _snoozeService.Snooze("rem-1", "Doctor appointment", due, TimeSpan.FromMinutes(10));

        _snoozeService.IsSnoozed("rem-1", out var info).ShouldBeTrue();
        _snoozeService.IsOccurrenceSnoozed("rem-1", due, out var occInfo).ShouldBeTrue();
        info.ShouldNotBeNull();
        occInfo.ShouldNotBeNull();
        info.ReminderId.ShouldBe("rem-1");
        info.Body.ShouldBe("Doctor appointment");
        info.Duration.ShouldBe(TimeSpan.FromMinutes(10));
        info.FormattedDuration.ShouldBe("10 mins");

        eventInfo.ShouldNotBeNull();
        eventInfo.ReminderId.ShouldBe("rem-1");
        eventInfo.FormattedDuration.ShouldBe("10 mins");
    }

    [Fact]
    public void Snooze_tracks_recurring_occurrences_independently_by_minute()
    {
        var eightAm = new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);
        var nineAm = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

        _snoozeService.Snooze("rem-hourly", "Stand up", eightAm, TimeSpan.FromMinutes(10));

        _snoozeService.IsOccurrenceSnoozed("rem-hourly", eightAm, out _).ShouldBeTrue();
        _snoozeService.IsOccurrenceSnoozed("rem-hourly", nineAm, out _).ShouldBeFalse();
        _snoozeService.IsSnoozed("rem-hourly", out _).ShouldBeTrue();

        _snoozeService.CancelOccurrenceSnooze("rem-hourly", eightAm);
        _snoozeService.IsOccurrenceSnoozed("rem-hourly", eightAm, out _).ShouldBeFalse();
        _snoozeService.IsSnoozed("rem-hourly", out _).ShouldBeFalse();
    }

    [Fact]
    public void SnoozeBatch_shares_timer_and_fires_ReminderBatchSnoozeExpired_together()
    {
        IReadOnlyList<ReminderSnoozeInfo>? expiredBatch = null;
        var snoozedEvents = new List<ReminderSnoozeInfo>();
        _snoozeService.ReminderSnoozed += info => snoozedEvents.Add(info);
        _snoozeService.ReminderBatchSnoozeExpired += batch => expiredBatch = batch;

        var due1 = new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);
        var due2 = new DateTimeOffset(2026, 12, 24, 10, 30, 0, TimeSpan.Zero);
        var due3 = new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero);

        _snoozeService.SnoozeBatch(
            [
                ("rem-a", "Morning medication", due1),
                ("rem-b", "Submit report", due2),
                ("rem-c", "Call supplier", due3),
            ],
            TimeSpan.FromMinutes(30));

        snoozedEvents.Count.ShouldBe(3);
        _snoozeService.IsOccurrenceSnoozed("rem-a", due1, out _).ShouldBeTrue();
        _snoozeService.IsOccurrenceSnoozed("rem-b", due2, out _).ShouldBeTrue();
        _snoozeService.IsOccurrenceSnoozed("rem-c", due3, out _).ShouldBeTrue();

        // Completing/canceling one item before the batch timer expires leaves the rest intact
        _snoozeService.CancelOccurrenceSnooze("rem-b", due2);
        _snoozeService.IsOccurrenceSnoozed("rem-b", due2, out _).ShouldBeFalse();
        _capturedTimerTick.ShouldNotBeNull();

        _capturedTimerTick();

        expiredBatch.ShouldNotBeNull();
        expiredBatch.Count.ShouldBe(2);
        expiredBatch.Select(x => x.ReminderId).ShouldBe(["rem-a", "rem-c"]);
        _snoozeService.IsSnoozed("rem-a", out _).ShouldBeFalse();
        _snoozeService.IsSnoozed("rem-c", out _).ShouldBeFalse();
    }

    [Fact]
    public void CancelSnooze_clears_active_snooze_and_fires_ReminderUnsnoozed_event()
    {
        string? unsnoozedId = null;
        _snoozeService.ReminderUnsnoozed += id => unsnoozedId = id;

        _snoozeService.Snooze("rem-2", "Buy bread", DateTimeOffset.Now, TimeSpan.FromMinutes(30));
        _snoozeService.IsSnoozed("rem-2", out _).ShouldBeTrue();

        _snoozeService.CancelSnooze("rem-2");
        _snoozeService.IsSnoozed("rem-2", out _).ShouldBeFalse();
        unsnoozedId.ShouldBe("rem-2");
    }

    [Fact]
    public void Snooze_expiration_fires_ReminderSnoozeExpired_and_unsnoozes()
    {
        ReminderSnoozeInfo? expiredInfo = null;
        string? unsnoozedId = null;

        _snoozeService.ReminderSnoozeExpired += info => expiredInfo = info;
        _snoozeService.ReminderUnsnoozed += id => unsnoozedId = id;

        _snoozeService.Snooze("rem-3", "Water plants", DateTimeOffset.Now, TimeSpan.FromMinutes(10));
        _capturedTimerTick.ShouldNotBeNull();

        _capturedTimerTick();

        _snoozeService.IsSnoozed("rem-3", out _).ShouldBeFalse();
        unsnoozedId.ShouldBe("rem-3");
        expiredInfo.ShouldNotBeNull();
        expiredInfo.ReminderId.ShouldBe("rem-3");
        expiredInfo.FormattedDuration.ShouldBe("10 mins");
    }

    [Fact]
    public void ReminderRow_suppresses_legacy_dismissed_badge_even_when_incomplete()
    {
        var row = new ReminderRow(
            Id: "rem-snoozed",
            Time: "22:00",
            DayLabel: "Today",
            Body: "Late task",
            Detail: "all PCs",
            IsCompleted: false,
            IsPast: true,
            IsSnoozed: false,
            SnoozeLabel: null,
            IsDismissed: true);

        row.IsPast.ShouldBeTrue();
        row.IsDismissedBadgeVisible.ShouldBeFalse();
        row.IsOverdue.ShouldBeFalse();
    }

    [Fact]
    public void RebuildRows_renders_snooze_badge_and_label_for_snoozed_reminders()
    {
        var due = new DateTimeOffset(DateTime.SpecifyKind(DateTime.Today, DateTimeKind.Local));
        var item = new ReminderResponse(
            Id: "rem-100",
            Body: "Team meeting",
            DueAt: due,
            DueLocalTime: due.ToLocalTime().ToString("HH:mm"),
            Timezone: "UTC",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: due,
            UpdatedAt: due,
            DeviceIds: null);

        _vm.Items.Add(item);

        _vm.RebuildRows();
        var rowBefore = _vm.Rows.Single(r => r.Id == "rem-100");
        rowBefore.IsSnoozed.ShouldBeFalse();
        rowBefore.SnoozeLabel.ShouldBeNull();

        _snoozeService.Snooze("rem-100", "Team meeting", due, TimeSpan.FromMinutes(10));
        _vm.RebuildRows();

        var rowAfter = _vm.Rows.Single(r => r.Id == "rem-100");
        rowAfter.IsSnoozed.ShouldBeTrue();
        rowAfter.SnoozeLabel.ShouldNotBeNull();
        rowAfter.SnoozeLabel.ShouldStartWith("Snoozed until ");
        rowAfter.SnoozeToolTip.ShouldNotBeNull();
        rowAfter.SnoozeToolTip.ShouldContain("Rings next:");
        rowAfter.SnoozeToolTip.ShouldContain("(for 10 mins)");
        rowAfter.IsOverdue.ShouldBeFalse();
    }

    [Fact]
    public void Snoozed_reminder_remains_visible_in_all_events_even_when_completed_hidden()
    {
        var due = DateTimeOffset.Now.AddDays(-1);
        var item = new ReminderResponse(
            Id: "rem-past-snoozed",
            Body: "Yesterday task",
            DueAt: due,
            DueLocalTime: "10:00",
            Timezone: "UTC",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: due,
            UpdatedAt: due);

        _vm.Items.Add(item);
        _vm.ShowCompletedReminders = false;

        _snoozeService.Snooze("rem-past-snoozed", "Yesterday task", due, TimeSpan.FromMinutes(30));
        _vm.RebuildRows();

        var row = _vm.Rows.FirstOrDefault(r => r.Id == "rem-past-snoozed");
        row.ShouldNotBeNull();
        row.IsSnoozed.ShouldBeTrue();
        row.SnoozeLabel.ShouldNotBeNull();
        row.SnoozeLabel.ShouldStartWith("Snoozed until ");
        row.SnoozeToolTip.ShouldNotBeNull();
        row.SnoozeToolTip.ShouldContain("(for 30 mins)");
    }

    [Fact]
    public async Task CompleteAsync_cancels_active_snooze()
    {
        _handler.PostHandler = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new ReminderResponse(
                "rem-done", "Task", DateTimeOffset.Now, "10:00", "UTC", null, null, true, DateTimeOffset.Now, DateTimeOffset.Now, DateTimeOffset.Now)))
        };
        _handler.GetHandler = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new Page<ReminderResponse>([], null)))
        };

        var row = new ReminderRow("rem-done", "10:00", "Today", "Task", "all PCs", false, false, true, "Snoozed for 10 mins");
        _snoozeService.Snooze("rem-done", "Task", DateTimeOffset.Now, TimeSpan.FromMinutes(10));
        _snoozeService.IsSnoozed("rem-done", out _).ShouldBeTrue();

        await _vm.CompleteCommand.ExecuteAsync(row);

        _snoozeService.IsSnoozed("rem-done", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task DeleteAsync_cancels_active_snooze()
    {
        _handler.DeleteHandler = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        _handler.GetHandler = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new Page<ReminderResponse>([], null)))
        };

        var row = new ReminderRow("rem-delete", "10:00", "Today", "Task", "all PCs", false, false, true, "Snoozed for 10 mins");
        _snoozeService.Snooze("rem-delete", "Task", DateTimeOffset.Now, TimeSpan.FromMinutes(10));
        _snoozeService.IsSnoozed("rem-delete", out _).ShouldBeTrue();

        await _vm.DeleteCommand.ExecuteAsync(row);

        _snoozeService.IsSnoozed("rem-delete", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CompleteManyFromAlertAsync_completes_one_time_and_recurring_items_and_persists_offline_occurrences()
    {
        var tempStoreFile = Path.Combine(Path.GetTempPath(), $"pcconnect_offline_occ_{Guid.NewGuid():N}.bin");
        try
        {
            _handler.PostHandler = _ => throw new HttpRequestException("Offline");
            var store = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, tempStoreFile);
            var vm = new RemindersViewModel(
                _api,
                new DevicesViewModel(_api, NullLogger<DevicesViewModel>.Instance, store),
                NullLogger<RemindersViewModel>.Instance,
                _snoozeService,
                offlineStore: store);

            var eightAm = new DateTimeOffset(DateTime.Today.AddHours(8));
            var tenAm = new DateTimeOffset(DateTime.Today.AddHours(10));

            vm.Items.Add(new ReminderResponse(
                "rem-one", "Pay invoice", eightAm, "08:00", "UTC", null, null, false, null, eightAm, eightAm));
            vm.Items.Add(new ReminderResponse(
                "rem-rec", "Stretch", eightAm, "08:00", "UTC", "FREQ=HOURLY", null, false, null, eightAm, eightAm));

            await vm.CompleteManyFromAlertAsync([
                ("rem-one", eightAm),
                ("rem-rec", tenAm),
            ]);

            vm.Items.Single(r => r.Id == "rem-one").IsCompleted.ShouldBeTrue();
            vm.TryGetOccurrence("rem-rec", tenAm, out var occ).ShouldBeTrue();
            occ.ShouldNotBeNull();
            occ.Status.ShouldBe("completed");

            // Reload a fresh ReminderOfflineStore from disk to verify DPAPI persistence of occurrences
            var reloadedStore = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, tempStoreFile);
            reloadedStore.GetOccurrences().ShouldContain(o =>
                o.ReminderId == "rem-rec" &&
                o.Status == "completed");
        }
        finally
        {
            if (File.Exists(tempStoreFile))
            {
                File.Delete(tempStoreFile);
            }
        }
    }

    [Fact]
    public void SnoozeBatch_of_5_items_triggers_RowsReset_once_while_preserving_per_item_events()
    {
        var snoozedCount = 0;
        var batchSnoozedCount = 0;
        var rowsResetCount = 0;

        _snoozeService.ReminderSnoozed += _ => snoozedCount++;
        _snoozeService.ReminderBatchSnoozed += batch =>
        {
            batchSnoozedCount++;
            batch.Count.ShouldBe(5);
        };
        _vm.RowsReset += () => rowsResetCount++;

        var start = new DateTimeOffset(DateTime.Today.AddHours(8));
        var items = Enumerable.Range(0, 5)
            .Select(i => ($"rem-batch-{i}", $"Task {i}", start.AddHours(i)))
            .ToList();

        _snoozeService.SnoozeBatch(items, TimeSpan.FromMinutes(10));

        snoozedCount.ShouldBe(5);
        batchSnoozedCount.ShouldBe(1);
        rowsResetCount.ShouldBe(1);
        _vm.StatusMessage.ShouldStartWith("5 reminders snoozed until ");
        _vm.StatusMessage.ShouldEndWith(" (10 mins).");
    }

    [Fact]
    public void Snooze_persists_long_durations_across_reload_and_surfaces_expired_startup_snoozes()
    {
        var tempSettingsPath = Path.Combine(Path.GetTempPath(), $"pcconnect_snooze_settings_{Guid.NewGuid():N}.json");
        try
        {
            var capturedTimers = new List<(TimeSpan Interval, Action OnTick)>();
            IDisposable CaptureTimer(TimeSpan interval, Action onTick)
            {
                capturedTimers.Add((interval, onTick));
                return new DisposableAction(() => { });
            }

            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempSettingsPath);
            var service = new ReminderSnoozeService(settings, CaptureTimer);

            var due1 = DateTimeOffset.UtcNow.AddMinutes(-15);
            var due2 = DateTimeOffset.UtcNow.AddMinutes(-10);
            var due3 = DateTimeOffset.UtcNow.AddMinutes(-5);
            var due4 = DateTimeOffset.UtcNow.AddMinutes(-2);

            service.Snooze("rem-day", "Daily follow-up", due1, TimeSpan.FromDays(1));
            service.Snooze("rem-week", "Weekly review", due2, TimeSpan.FromDays(7));
            service.SnoozeBatch(
                [
                    ("rem-b1", "Batch 1", due3),
                    ("rem-b2", "Batch 2", due4),
                ],
                TimeSpan.FromDays(1));
            settings.Flush();

            capturedTimers.Clear();
            var reloadedSettings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempSettingsPath);
            var reloadedService = new ReminderSnoozeService(reloadedSettings, CaptureTimer);

            reloadedService.IsSnoozed("rem-day", out var dayInfo).ShouldBeTrue();
            dayInfo.FormattedDuration.ShouldBe("1 day");
            reloadedService.IsSnoozed("rem-week", out var weekInfo).ShouldBeTrue();
            weekInfo.FormattedDuration.ShouldBe("1 week");
            reloadedService.IsSnoozed("rem-b1", out _).ShouldBeTrue();
            reloadedService.IsSnoozed("rem-b2", out _).ShouldBeTrue();
            // 1 day + 1 week + 1 shared batch timer = 3 timers
            capturedTimers.Count.ShouldBe(3);

            // Simulate a 1-day snooze that expired while the app was closed
            var expiredSnoozedAt = DateTimeOffset.Now.AddDays(-1).AddMinutes(-5);
            reloadedSettings.SaveActiveSnoozes([
                new PersistedSnoozeEntry(
                    "rem-expired",
                    "Overdue snoozed task",
                    DateTimeOffset.UtcNow.AddDays(-2),
                    DurationMinutes: 1440,
                    SnoozedAt: expiredSnoozedAt,
                    SnoozedUntil: expiredSnoozedAt.AddDays(1)),
            ]);
            reloadedSettings.Flush();

            var startupSettings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempSettingsPath);
            var startupService = new ReminderSnoozeService(startupSettings, CaptureTimer);

            startupService.IsSnoozed("rem-expired", out _).ShouldBeFalse();
            startupSettings.ActiveSnoozes.Count.ShouldBe(0);

            var expired = startupService.ConsumeExpiredStartupSnoozes();
            expired.Count.ShouldBe(1);
            expired[0].ReminderId.ShouldBe("rem-expired");
            expired[0].FormattedDuration.ShouldBe("1 day");

            startupService.ConsumeExpiredStartupSnoozes().ShouldBeEmpty();
        }
        finally
        {
            if (File.Exists(tempSettingsPath))
            {
                File.Delete(tempSettingsPath);
            }
        }
    }

    [Fact]
    public void ReminderSnoozeInfo_formats_specific_target_and_origin_times()
    {
        var snoozedAt = new DateTimeOffset(2026, 12, 29, 14, 15, 0, TimeSpan.Zero).ToLocalTime();
        var today = DateOnly.FromDateTime(snoozedAt.Date);
        var info = new ReminderSnoozeInfo("rem-fmt", "Check mail", snoozedAt.AddMinutes(-10), TimeSpan.FromDays(1), snoozedAt);

        info.FormatSnoozedUntilBadge(use24HourClock: true, todayOverride: today)
            .ShouldStartWith("Snoozed until Tomorrow, ");
        info.FormatSnoozedUntilFull(use24HourClock: true, todayOverride: today)
            .ShouldStartWith("Rings next: Tomorrow (");
        info.FormatSnoozedAtSummary(use24HourClock: true, todayOverride: today)
            .ShouldContain("Snoozed today at ");
        info.FormatSnoozedAtSummary(use24HourClock: true, todayOverride: today)
            .ShouldContain("(for 1 day)");
        info.FormatSnoozeToolTip(use24HourClock: true, todayOverride: today)
            .ShouldContain("\n");
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    private sealed class DisposableAction(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? DeleteHandler { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? GetHandler { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? PostHandler { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete && DeleteHandler is not null)
            {
                return Task.FromResult(DeleteHandler(request));
            }

            if (request.Method == HttpMethod.Post && PostHandler is not null)
            {
                return Task.FromResult(PostHandler(request));
            }

            if (request.Method == HttpMethod.Get && GetHandler is not null)
            {
                return Task.FromResult(GetHandler(request));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });
        }
    }
}
