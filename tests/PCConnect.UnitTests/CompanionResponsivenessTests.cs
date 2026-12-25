using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class CompanionResponsivenessTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task AddCommand_create_and_edit_update_UI_synchronously_before_HTTP_completes()
    {
        var postGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var patchGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var getCalls = 0;

        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref getCalls);
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/reminders")
            {
                return postGate.Task;
            }

            if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath == "/v2/reminders/rem-srv-1")
            {
                return patchGate.Task;
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
        vm.Initialise();

        var itemsChangedCount = 0;
        vm.ItemsChanged += () => itemsChangedCount++;

        vm.NewBody = "Water plants";
        vm.NewTime = "14:00";

        // 1. Start create while POST is blocked in flight.
        var addTask = vm.AddCommand.ExecuteAsync(null);

        vm.Items.Count.ShouldBe(1);
        vm.Items[0].Body.ShouldBe("Water plants");
        ReminderOfflineStore.IsLocalId(vm.Items[0].Id).ShouldBeTrue();
        vm.NewBody.ShouldBeEmpty();
        vm.AddCommand.CanExecute(null).ShouldBeTrue();
        vm.StatusMessage.ShouldBe("Reminder added.");
        itemsChangedCount.ShouldBe(1);

        var now = DateTimeOffset.UtcNow;
        var serverCreated = vm.Items[0] with { Id = "rem-srv-1", CreatedAt = now, UpdatedAt = now };
        postGate.SetResult(JsonResponse(HttpStatusCode.Created, serverCreated));
        await addTask;

        vm.Items.Count.ShouldBe(1);
        vm.Items[0].Id.ShouldBe("rem-srv-1");
        itemsChangedCount.ShouldBe(1);
        getCalls.ShouldBe(0);

        // 2. Start edit while PATCH is blocked in flight.
        var row = vm.Rows.First(r => r.Id == "rem-srv-1");
        vm.StartEditCommand.Execute(row);
        vm.IsEditing.ShouldBeTrue();
        vm.NewBody = "Water indoor plants";

        var editTask = vm.AddCommand.ExecuteAsync(null);

        vm.IsEditing.ShouldBeFalse();
        vm.Items[0].Body.ShouldBe("Water indoor plants");
        vm.AddCommand.CanExecute(null).ShouldBeTrue();
        vm.StatusMessage.ShouldBe("Reminder updated.");

        patchGate.SetResult(JsonResponse(HttpStatusCode.OK, serverCreated with { Body = "Water indoor plants", UpdatedAt = now.AddSeconds(1) }));
        await editTask;

        vm.Items[0].Body.ShouldBe("Water indoor plants");
        getCalls.ShouldBe(0);
    }

    [Fact]
    public async Task DeleteCommand_removes_optimistically_and_rolls_back_on_server_error()
    {
        var deleteGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/v2/reminders/rem-del-1")
            {
                return deleteGate.Task;
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
        vm.Initialise();

        var due = DateTimeOffset.UtcNow.AddHours(3);
        var existing = new ReminderResponse("rem-del-1", "Check mail", due, "18:00", "UTC", null, null, false, null, due, due);
        vm.UpsertItem(existing);

        var deleteTask = vm.DeleteCommand.ExecuteAsync("rem-del-1");

        vm.Items.ShouldBeEmpty();
        vm.DeleteCommand.CanExecute("rem-del-1").ShouldBeTrue();
        vm.StatusMessage.ShouldBe("Reminder deleted.");

        deleteGate.SetResult(JsonResponse(HttpStatusCode.InternalServerError, new
        {
            error = new { code = "server.internal_error", message = "Server error.", requestId = "r1" },
        }));
        await deleteTask;

        vm.Items.Count.ShouldBe(1);
        vm.Items[0].Id.ShouldBe("rem-del-1");
        vm.IsStatusError.ShouldBeTrue();
        vm.StatusMessage.ShouldBe("Server error.");
    }

    [Fact]
    public async Task SettingsViewModel_toggles_are_optimistic_coalesced_and_never_reload_devices_or_commands()
    {
        var firstPatchGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var patchBodies = new List<string>();
        var getCalls = 0;

        var thisPc = new DeviceResponse(
            Id: "dev-self",
            DisplayName: "ADAM-PC",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: DateTimeOffset.UtcNow,
            PairedAt: DateTimeOffset.UtcNow,
            AllowedCommands: ["lock", "sleep", "restart", "shutdown"],
            PasswordRequiredCommands: ["shutdown"]);

        using var http = new HttpClient(new StubHandler(async req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref getCalls);
                throw new InvalidOperationException($"Unexpected GET: {req.RequestUri}");
            }

            if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath == "/v2/devices/dev-self")
            {
                var body = await req.Content!.ReadAsStringAsync();
                lock (patchBodies)
                {
                    patchBodies.Add(body);
                }

                if (patchBodies.Count == 1)
                {
                    return await firstPatchGate.Task;
                }

                return JsonResponse(HttpStatusCode.OK, thisPc with
                {
                    AllowedCommands = ["lock", "sleep", "restart", "shutdown"],
                    PasswordRequiredCommands = ["shutdown", "lock", "sleep"],
                });
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        }));

        var settingsPath = Path.Combine(Path.GetTempPath(), $"pcc_settings_resp_{Guid.NewGuid():N}.json");
        try
        {
            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, settingsPath);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
            devices.Items.Add(new DeviceItem(thisPc));

            var vm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            await vm.AttachAsync(devices.Items[0]);

            var lockRow = vm.Commands.Single(c => c.Type == "lock");
            var sleepRow = vm.Commands.Single(c => c.Type == "sleep");

            var t1 = vm.TogglePasswordRequiredCommand.ExecuteAsync(lockRow);
            var t2 = vm.TogglePasswordRequiredCommand.ExecuteAsync(sleepRow);

            // Both flipped immediately and sibling toggles stayed enabled.
            lockRow.AsksForPassword.ShouldBeTrue();
            sleepRow.AsksForPassword.ShouldBeTrue();
            vm.TogglePasswordRequiredCommand.CanExecute(sleepRow).ShouldBeTrue();
            devices.Items[0].PasswordRequiredCommands.ShouldContain("lock");
            devices.Items[0].PasswordRequiredCommands.ShouldContain("sleep");

            firstPatchGate.SetResult(JsonResponse(HttpStatusCode.OK, thisPc with
            {
                PasswordRequiredCommands = ["shutdown", "lock"],
            }));

            await Task.WhenAll(t1, t2);

            getCalls.ShouldBe(0);
            patchBodies.Count.ShouldBe(2);
            patchBodies[1].ShouldContain("sleep");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
        }
    }

    [Fact]
    public async Task DevicesViewModel_SendCommand_does_not_reload_devices_or_commands_on_success()
    {
        var getCalls = 0;
        var postCalls = 0;

        var pc = new DeviceResponse(
            Id: "dev-remote",
            DisplayName: "OFFICE-PC",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: DateTimeOffset.UtcNow,
            PairedAt: DateTimeOffset.UtcNow,
            AllowedCommands: ["lock"],
            PasswordRequiredCommands: []);

        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref getCalls);
                throw new InvalidOperationException($"Unexpected GET: {req.RequestUri}");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/commands")
            {
                Interlocked.Increment(ref postCalls);
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new CommandResponse(
                    Id: "cmd-fast-1",
                    DeviceId: pc.Id,
                    Type: "lock",
                    Status: "issued",
                    RiskTier: "standard",
                    Params: null,
                    IssuedAt: DateTimeOffset.UtcNow,
                    ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(60),
                    DeliveredAt: null,
                    AckedAt: null,
                    ResultCode: null,
                    ResultMessage: null)));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var vm = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        vm.Items.Add(new DeviceItem(pc));
        vm.SelectedDevice = vm.Items[0];

        await vm.SendCommand.ExecuteAsync("lock");

        postCalls.ShouldBe(1);
        getCalls.ShouldBe(0);
        vm.RecentCommands.Count.ShouldBe(1);
        vm.RecentCommands[0].Id.ShouldBe("cmd-fast-1");
        vm.StatusMessage.ShouldBe("Lock sent to OFFICE-PC.");
        vm.ApplyCommandStatus(new CommandStatusEvent("cmd-fast-1", pc.Id, "succeeded")).ShouldBeTrue();
        vm.RecentCommands[0].Status.ShouldBe("succeeded");
    }

    [Fact]
    public void DescribeMoment_prefixes_today_yesterday_and_older_dates_and_respects_clock_format()
    {
        var today = new DateOnly(2026, 12, 25);
        var todayMoment = new DateTimeOffset(2026, 12, 25, 15, 32, 0, DateTimeOffset.Now.Offset);
        var yesterdayMoment = new DateTimeOffset(2026, 12, 24, 23, 10, 0, DateTimeOffset.Now.Offset);
        var olderMoment = new DateTimeOffset(2026, 12, 23, 1, 16, 0, DateTimeOffset.Now.Offset);

        ShellViewModel.DescribeMoment(todayMoment, use24Hour: true, todayOverride: today)
            .ShouldBe("Today 15:32");
        ShellViewModel.DescribeMoment(yesterdayMoment, use24Hour: true, todayOverride: today)
            .ShouldBe("Yesterday 23:10");
        ShellViewModel.DescribeMoment(olderMoment, use24Hour: true, todayOverride: today)
            .ShouldBe(olderMoment.ToLocalTime().ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.CurrentCulture));

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            ShellViewModel.DescribeMoment(todayMoment, use24Hour: false, todayOverride: today)
                .ShouldBe("Today 3:32 PM");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task SettingsViewModel_Activity_updates_automatically_and_preserves_faster_realtime_status()
    {
        var listCommandsGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var issuedAt = DateTimeOffset.UtcNow;

        var thisPc = new DeviceResponse(
            Id: "dev-self",
            DisplayName: "ADAM-PC",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: issuedAt,
            PairedAt: issuedAt,
            AllowedCommands: ["lock"],
            PasswordRequiredCommands: []);

        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/commands")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new CommandResponse(
                    Id: "cmd-local-1",
                    DeviceId: thisPc.Id,
                    Type: "lock",
                    Status: "issued",
                    RiskTier: "standard",
                    Params: null,
                    IssuedAt: issuedAt,
                    ExpiresAt: issuedAt.AddSeconds(60),
                    DeliveredAt: null,
                    AckedAt: null,
                    ResultCode: null,
                    ResultMessage: null)));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/commands")
            {
                return listCommandsGate.Task;
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        }));

        var settingsPath = Path.Combine(Path.GetTempPath(), $"pcc_settings_act_{Guid.NewGuid():N}.json");
        try
        {
            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, settingsPath);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
            devices.Items.Add(new DeviceItem(thisPc, settings.Use24HourClock));
            devices.SelectedDevice = devices.Items[0];

            var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            settingsVm.Load();
            settingsVm.Activity.ShouldBeEmpty();

            // 1. Sending a command automatically populates Settings Activity without manual RebuildActivity().
            await devices.SendCommand.ExecuteAsync("lock");
            settingsVm.Activity.Count.ShouldBe(1);
            settingsVm.Activity[0].Event.ShouldBe("Lock");
            settingsVm.Activity[0].Time.ShouldStartWith("Today ");
            settingsVm.Activity[0].Outcome.ShouldBe("Issued");

            // 2. Status transition on an existing command automatically updates Settings Activity to Done.
            devices.ApplyCommandStatus(new CommandStatusEvent("cmd-local-1", thisPc.Id, "succeeded")).ShouldBeTrue();
            settingsVm.Activity[0].Outcome.ShouldBe("Done");

            // 3. Phone command: "issued" arrives (unknown ID -> starts GET /v2/commands),
            //    then "succeeded" arrives while GET is still in flight returning stale "issued".
            devices.ApplyCommandStatus(new CommandStatusEvent("cmd-phone-1", thisPc.Id, "issued")).ShouldBeFalse();
            var refreshTask = devices.RefreshCommandsQuietlyAsync(queueIfBusy: true);
            devices.ApplyCommandStatus(new CommandStatusEvent("cmd-phone-1", thisPc.Id, "succeeded")).ShouldBeFalse();

            listCommandsGate.SetResult(JsonResponse(HttpStatusCode.OK, new Page<CommandResponse>(
            [
                new("cmd-phone-1", thisPc.Id, "lock", "issued", "standard", null, issuedAt, issuedAt.AddSeconds(60), null, null, null, null),
                new("cmd-local-1", thisPc.Id, "lock", "succeeded", "standard", null, issuedAt.AddMinutes(-1), issuedAt.AddSeconds(60), null, null, null, null),
            ], null)));
            await refreshTask;

            settingsVm.Activity.Count.ShouldBe(2);
            settingsVm.Activity[0].Event.ShouldBe("Lock");
            settingsVm.Activity[0].Time.ShouldStartWith("Today ");
            settingsVm.Activity[0].Outcome.ShouldBe("Done");
            settingsVm.Activity[1].Outcome.ShouldBe("Done");

            // An out-of-order late "issued" event must not downgrade "Done" back to "Issued".
            devices.ApplyCommandStatus(new CommandStatusEvent("cmd-phone-1", thisPc.Id, "issued")).ShouldBeTrue();
            settingsVm.Activity[0].Outcome.ShouldBe("Done");
        }
        finally
        {
            if (File.Exists(settingsPath))
            {
                File.Delete(settingsPath);
            }
        }
    }

    [Fact]
    public async Task Optimistic_reminder_creation_does_not_suppress_due_trigger_and_still_deduplicates_already_shown_offline_reminders()
    {
        var nowLocal = DateTimeOffset.Now;
        var futureLocal = nowLocal.AddMinutes(10);
        futureLocal = new DateTimeOffset(futureLocal.Year, futureLocal.Month, futureLocal.Day, futureLocal.Hour, futureLocal.Minute, 0, futureLocal.Offset);
        var serverIdCounter = 0;

        using var http = new HttpClient(new StubHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/meta/discovery", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new DiscoveryResponse(
                    "2.0", "http://localhost/rt", new Dictionary<string, string>(), new Dictionary<string, string>(),
                    new Dictionary<string, DateTimeOffset?>(), ["reminders.targets"], DateTimeOffset.UtcNow));
            }

            if (path.EndsWith("/auth/refresh", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new TokenPairResponse(
                    "access-token", 900, "refresh-token", "Bearer", ["user"]));
            }

            if (path.EndsWith("/devices", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([
                    new("pc-self", "ADAM-PC", "windows", "Windows 11", "5.0.0", "active", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], []),
                ], null));
            }

            if (path.EndsWith("/commands", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new Page<CommandResponse>([], null));
            }

            if (path.EndsWith("/reminders", StringComparison.OrdinalIgnoreCase) && req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null));
            }

            if (path.EndsWith("/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new Page<SessionResponse>([], null));
            }

            if (path.EndsWith("/profile", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/me", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(HttpStatusCode.OK, new ProfileResponse(
                    "user-1", "test@example.com", true, "Test", "User", "Europe/London", "en-GB", "active", false, DateTimeOffset.UtcNow));
            }

            if (path.EndsWith("/reminders", StringComparison.OrdinalIgnoreCase) && req.Method == HttpMethod.Post)
            {
                var body = JsonSerializer.Deserialize<CreateReminderRequest>(await req.Content!.ReadAsStringAsync(), WebJson)!;
                serverIdCounter++;
                var createdId = serverIdCounter == 1 ? "rem-future-1" : "rem-offline-1";
                var due = body.DueAt;
                return JsonResponse(HttpStatusCode.Created, new ReminderResponse(
                    createdId, body.Body, due, due.ToLocalTime().ToString("HH:mm"), body.Timezone ?? "Etc/UTC",
                    null, null, false, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, body.DeviceIds));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));

        var settingsPath = Path.Combine(Path.GetTempPath(), $"pcc_opt_due_{Guid.NewGuid():N}.json");
        var offlinePath = Path.Combine(Path.GetTempPath(), $"pcc_opt_due_{Guid.NewGuid():N}.bin");
        try
        {
            var tokenStore = new PreseededTokenStore();
            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, tokenStore);
            var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, settingsPath) { ThisDeviceId = "pc-self" };
            var offlineStore = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, offlinePath);
            var snoozeService = new ReminderSnoozeService(settings, (_, _) => new NoopDisposable());
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, offlineStore, settings);
            var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, snoozeService, settings, offlineStore);
            var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance, offlineStore);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            var pipe = new PCConnect.Agent.Execution.ProvisioningPipeClient(
                NullLogger<PCConnect.Agent.Execution.ProvisioningPipeClient>.Instance,
                pipeName: $"pcconnect-test-pipe-{Guid.NewGuid():N}",
                connectTimeout: TimeSpan.FromMilliseconds(15));
            var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance, snoozeService, offlineStore);
            var presenter = new ReminderPresenter(realtime, reminders, shell, settings, snoozeService, NullLogger<ReminderPresenter>.Instance);
            var shownBatches = new List<IReadOnlyList<DueAlertItem>>();
            presenter.ShowOverlayOverride = shownBatches.Add;

            reminders.Initialise();
            await shell.InitialiseAsync();
            presenter.Start();

            // 1. Create a future reminder optimistically; LocalIdMapped swaps local-* -> rem-future-1.
            reminders.NewBody = "Check oven";
            reminders.NewDate = futureLocal.Date;
            reminders.NewTime = futureLocal.ToString("HH:mm");
            await reminders.AddCommand.ExecuteAsync(null);

            reminders.Items.ShouldContain(r => r.Id == "rem-future-1");
            var createdDue = reminders.Items.Single(r => r.Id == "rem-future-1").DueAt;

            // Must NOT fire early, and MUST fire once due (not suppressed by LocalIdMapped!).
            presenter.CollectDueReminders(createdDue.AddMinutes(-1)).ShouldBeEmpty();
            var dueFuture = presenter.CollectDueReminders(createdDue.AddSeconds(1));
            dueFuture.Count.ShouldBe(1);
            dueFuture[0].ReminderId.ShouldBe("rem-future-1");

            // 2. Offline reminder that WAS already shown under local-* before LocalIdMapped must stay deduplicated.
            var pastDue = DateTimeOffset.UtcNow.AddMinutes(-2);
            const string localOfflineId = "local-offline-abc";
            var offlineRem = new ReminderResponse(localOfflineId, "Already popped offline", pastDue, pastDue.ToLocalTime().ToString("HH:mm"), "Etc/UTC", null, null, false, null, pastDue, pastDue, ["pc-self"]);
            offlineStore.EnqueueCreate(offlineRem, new CreateReminderRequest("Already popped offline", pastDue, "Etc/UTC", null, null, ["pc-self"]));
            reminders.UpsertItem(offlineRem);

            // Simulate the alert overlay having already shown localOfflineId (adds key to _shownOccurrences).
            presenter.EvaluateLocalDueReminders(DateTimeOffset.UtcNow);
            shownBatches.Count.ShouldBe(1);
            shownBatches[0][0].ReminderId.ShouldBe(localOfflineId);
            presenter.CollectDueReminders(DateTimeOffset.UtcNow).ShouldBeEmpty();

            var flushed = await reminders.FlushOfflineAsync();
            flushed.ShouldBeTrue();
            reminders.Items.ShouldContain(r => r.Id == "rem-offline-1");

            presenter.CollectDueReminders(DateTimeOffset.UtcNow).ShouldBeEmpty();
        }
        finally
        {
            if (File.Exists(settingsPath)) File.Delete(settingsPath);
            if (File.Exists(offlinePath)) File.Delete(offlinePath);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class PreseededTokenStore : ITokenStore
    {
        private StoredTokens? _tokens = new("test-refresh-token", null, null);

        public Task<StoredTokens?> ReadAsync(CancellationToken ct = default) => Task.FromResult(_tokens);

        public Task WriteAsync(StoredTokens tokens, CancellationToken ct = default)
        {
            _tokens = tokens;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken ct = default)
        {
            _tokens = null;
            return Task.CompletedTask;
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, WebJson), Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
