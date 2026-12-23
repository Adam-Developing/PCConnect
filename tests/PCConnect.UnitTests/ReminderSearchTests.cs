using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class ReminderSearchTests : IDisposable
{
    private readonly HttpClient _http = new();
    private readonly PcConnectClient _api;
    private readonly DevicesViewModel _devices;
    private readonly RemindersViewModel _vm;

    public ReminderSearchTests()
    {
        _api = new PcConnectClient(_http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        _devices = new DevicesViewModel(_api, NullLogger<DevicesViewModel>.Instance);
        _vm = new RemindersViewModel(_api, _devices, NullLogger<RemindersViewModel>.Instance);
        _vm.Initialise();
    }

    private void SeedData()
    {
        _devices.Items.Add(new DeviceItem(new DeviceResponse(
            Id: "pc-office",
            DisplayName: "Office Desktop",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: DateTimeOffset.UtcNow,
            PairedAt: DateTimeOffset.UtcNow.AddDays(-5),
            AllowedCommands: [],
            PasswordRequiredCommands: [])));

        var future = DateTimeOffset.UtcNow.AddDays(2);
        var past = DateTimeOffset.UtcNow.AddDays(-2);

        _vm.Items.Add(new ReminderResponse(
            Id: "rem-1",
            Body: "Buy milk and eggs",
            DueAt: future,
            DueLocalTime: "09:00",
            Timezone: "Europe/London",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: future,
            UpdatedAt: future,
            DeviceIds: ["pc-office"]));

        _vm.Items.Add(new ReminderResponse(
            Id: "rem-2",
            Body: "Submit VAT return",
            DueAt: past,
            DueLocalTime: "15:00",
            Timezone: "Europe/London",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: true,
            CompletedAt: past.AddHours(1),
            CreatedAt: past,
            UpdatedAt: past));

        _vm.Items.Add(new ReminderResponse(
            Id: "rem-3",
            Body: "Stand-up sync",
            DueAt: future.AddHours(1),
            DueLocalTime: "10:00",
            Timezone: "Europe/London",
            Rrule: "FREQ=WEEKLY;BYDAY=MO,WE,FR",
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: future,
            UpdatedAt: future));

        _vm.RebuildRows();
    }

    [Fact]
    public void Search_matches_body_and_multi_token_target_queries_case_insensitively()
    {
        SeedData();

        _vm.SearchQuery = "MILK office";

        _vm.HasSearchQuery.ShouldBeTrue();
        _vm.ListTitle.ShouldBe("Search results");
        _vm.ListSummary.ShouldBe("1 match");
        _vm.NonRecurringRows.Select(r => r.Id).ShouldBe(["rem-1"]);
        _vm.RecurringRows.ShouldBeEmpty();
        _vm.NoRows.ShouldBeFalse();
    }

    [Fact]
    public void Search_finds_completed_and_hidden_recurring_reminders()
    {
        SeedData();
        _vm.ShowCompletedReminders = false;
        _vm.HideRecurring = true;
        _vm.RebuildRows();

        // Sanity: without search, completed and recurring are hidden
        _vm.Rows.Select(r => r.Id).ShouldBe(["rem-1"]);

        // Searching finds completed one-time reminder
        _vm.SearchQuery = "vat";
        _vm.Rows.Select(r => r.Id).ShouldBe(["rem-2"]);
        _vm.ListSummary.ShouldBe("1 match");

        // Searching finds recurring reminder even when HideRecurring is true
        _vm.SearchQuery = "stand-up";
        _vm.ShowRecurringSection.ShouldBeTrue();
        _vm.Rows.Select(r => r.Id).ShouldBe(["rem-3"]);
        _vm.ListSummary.ShouldBe("1 match");
    }

    [Fact]
    public void Empty_search_sets_message_and_clear_restores_normal_view()
    {
        SeedData();

        _vm.SearchQuery = "nonexistent-token";
        _vm.NoRows.ShouldBeTrue();
        _vm.ListSummary.ShouldBe("0 matches");
        _vm.EmptyRowsMessage.ShouldContain("nonexistent-token");

        _vm.ClearSearchCommand.Execute(null);
        _vm.HasSearchQuery.ShouldBeFalse();
        _vm.ListTitle.ShouldBe("All events");
        _vm.NoRows.ShouldBeFalse();
        _vm.Rows.Count.ShouldBe(2); // rem-1 + rem-3 (rem-2 completed is hidden again)
    }

    public void Dispose() => _http.Dispose();
}
