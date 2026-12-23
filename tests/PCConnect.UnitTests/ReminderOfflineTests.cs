using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class ReminderOfflineTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), $"pcconnect-offline-{Guid.NewGuid():N}.bin");

    [Fact]
    public void Offline_local_create_coalesces_edit_and_cancels_cleanly_on_delete()
    {
        var store = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, _tempPath);
        var due = new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        var localId = ReminderOfflineStore.CreateLocalId();
        var optimistic = new ReminderResponse(
            Id: localId,
            Body: "First draft",
            DueAt: due,
            DueLocalTime: "15:00",
            Timezone: "Europe/London",
            Rrule: null,
            RecurrenceUntil: null,
            IsCompleted: false,
            CompletedAt: null,
            CreatedAt: due,
            UpdatedAt: due);

        store.EnqueueCreate(optimistic, new CreateReminderRequest("First draft", due, "Europe/London"));
        store.PendingMutationCount.ShouldBe(1);

        var updatedDue = due.AddHours(2);
        var edited = optimistic with { Body = "Final offline note", DueAt = updatedDue, DueLocalTime = "17:00" };
        store.EnqueueUpdate(localId, new UpdateReminderRequest(Body: "Final offline note", DueAt: updatedDue, Timezone: "Europe/London"), edited);

        // Coalesced into the single pending create rather than stacking an update on an unknown ID
        store.PendingMutationCount.ShouldBe(1);

        // Reloading from DPAPI-encrypted file preserves the coalesced reminder and outbox
        var reloaded = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, _tempPath);
        reloaded.PendingMutationCount.ShouldBe(1);
        reloaded.GetReminders().Single().Body.ShouldBe("Final offline note");

        // Deleting a local-only reminder before sync cancels the pending create entirely
        reloaded.EnqueueDelete(localId);
        reloaded.HasPendingMutations.ShouldBeFalse();
        reloaded.GetReminders().ShouldBeEmpty();
    }

    [Fact]
    public async Task ViewModel_saves_and_edits_reminders_offline_then_flushes_and_remaps_ids_on_reconnect()
    {
        var isOffline = true;
        var requests = new List<(HttpMethod Method, string Path, string Body)>();

        using var handler = new DelegateHandler(async (req, ct) =>
        {
            if (isOffline)
            {
                throw new HttpRequestException("Simulated offline disconnect");
            }

            var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            requests.Add((req.Method, req.RequestUri!.AbsolutePath, body));

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/reminders")
            {
                var create = JsonSerializer.Deserialize<CreateReminderRequest>(body, WebJson)!;
                var created = new ReminderResponse(
                    Id: "server-rem-001",
                    Body: create.Body,
                    DueAt: create.DueAt,
                    DueLocalTime: "14:00",
                    Timezone: create.Timezone ?? "UTC",
                    Rrule: create.Rrule,
                    RecurrenceUntil: create.RecurrenceUntil,
                    IsCompleted: false,
                    CompletedAt: null,
                    CreatedAt: create.DueAt,
                    UpdatedAt: create.DueAt,
                    DeviceIds: create.DeviceIds);
                return JsonOk(created, HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/reminders/server-rem-001/complete")
            {
                var complete = JsonSerializer.Deserialize<CompleteReminderRequest>(body, WebJson)!;
                var completed = new ReminderResponse(
                    Id: "server-rem-001",
                    Body: "Call pharmacy",
                    DueAt: DateTimeOffset.UtcNow.AddHours(1),
                    DueLocalTime: "14:00",
                    Timezone: "UTC",
                    Rrule: null,
                    RecurrenceUntil: null,
                    IsCompleted: complete.Completed,
                    CompletedAt: complete.Completed ? DateTimeOffset.UtcNow : null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow);
                return JsonOk(completed);
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v2/reminders/server-rem-001/occurrences")
            {
                var occReq = JsonSerializer.Deserialize<UpdateReminderOccurrenceRequest>(body, WebJson)!;
                var occResp = new ReminderOccurrenceResponse(
                    Id: 1,
                    ReminderId: "server-rem-001",
                    OccursAt: occReq.OccursAt,
                    Status: occReq.Status ?? "pending",
                    CompletedAt: null,
                    CustomBody: occReq.CustomBody,
                    EffectiveBody: occReq.CustomBody ?? "Call pharmacy");
                return JsonOk(occResp);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v2/reminders")
            {
                var page = new Page<ReminderResponse>([], null);
                return JsonOk(page);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var tokenStore = new InMemoryTokenStore();
        await tokenStore.WriteAsync(new StoredTokens("test-refresh-token", null, null));
        var api = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, tokenStore);
        (await api.HasStoredSessionAsync()).ShouldBeTrue();

        var offlineStore = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, _tempPath);
        var devicesVm = new DevicesViewModel(api, NullLogger<DevicesViewModel>.Instance, offlineStore);
        var vm = new RemindersViewModel(api, devicesVm, NullLogger<RemindersViewModel>.Instance, offlineStore: offlineStore);
        vm.Initialise();

        // 1. Add reminder while offline
        vm.NewBody = "Pick up prescription";
        vm.NewDate = DateTime.Today.AddDays(1);
        vm.NewTime = "14:00";
        await vm.AddCommand.ExecuteAsync(null);

        vm.IsStatusError.ShouldBeFalse();
        vm.Items.Count.ShouldBe(1);
        var localId = vm.Items[0].Id;
        ReminderOfflineStore.IsLocalId(localId).ShouldBeTrue();

        // 2. Edit that offline reminder while still offline
        var row = vm.Rows.Single(r => r.Id == localId);
        vm.StartEditCommand.Execute(row);
        vm.NewBody = "Call pharmacy";
        await vm.AddCommand.ExecuteAsync(null);

        vm.Items.Single().Body.ShouldBe("Call pharmacy");
        offlineStore.PendingMutationCount.ShouldBe(1); // Coalesced onto create

        // 3. Mark completed while still offline (coalesces AlsoCompleted onto Create!)
        //    plus queue an occurrence override referencing localId to verify cross-mutation ID remapping
        await vm.CompleteCommand.ExecuteAsync(localId);
        vm.Items.Single().IsCompleted.ShouldBeTrue();
        offlineStore.PendingMutationCount.ShouldBe(1);

        var occInstant = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);
        offlineStore.EnqueueUpdateOccurrence(localId, new UpdateReminderOccurrenceRequest(occInstant, CustomBody: "Bring ID"));
        offlineStore.PendingMutationCount.ShouldBe(2);

        // 4. Reconnect and flush outbox: Create runs first (+ Complete for AlsoCompleted), remaps localId -> "server-rem-001",
        //    then UpdateOccurrence runs against "/v2/reminders/server-rem-001/occurrences"
        isOffline = false;
        var flushed = await vm.FlushOfflineAsync();
        flushed.ShouldBeTrue();
        offlineStore.HasPendingMutations.ShouldBeFalse();

        var reminderRequests = requests.Where(r => r.Path.StartsWith("/v2/reminders", StringComparison.Ordinal)).ToList();
        reminderRequests.Count.ShouldBe(3);
        reminderRequests[0].Path.ShouldBe("/v2/reminders");
        reminderRequests[0].Body.ShouldContain("Call pharmacy");
        reminderRequests[1].Path.ShouldBe("/v2/reminders/server-rem-001/complete");
        reminderRequests[2].Path.ShouldBe("/v2/reminders/server-rem-001/occurrences");
        reminderRequests[2].Body.ShouldContain("Bring ID");

        vm.Items.Single().Id.ShouldBe("server-rem-001");
        vm.Items.Single().IsCompleted.ShouldBeTrue();
    }

    private static HttpResponseMessage JsonOk<T>(T value, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(value, WebJson)),
        };

    public void Dispose()
    {
        if (File.Exists(_tempPath))
        {
            File.Delete(_tempPath);
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
