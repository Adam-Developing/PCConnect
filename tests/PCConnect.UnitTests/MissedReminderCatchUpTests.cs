using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Agent.Execution;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class MissedReminderCatchUpTests : IDisposable
{
    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"pcconnect_catchup_settings_{Guid.NewGuid():N}.json");
    private readonly string _offlinePath = Path.Combine(Path.GetTempPath(), $"pcconnect_catchup_offline_{Guid.NewGuid():N}.bin");
    private readonly StubHttpHandler _handler = new();
    private readonly HttpClient _http;
    private readonly PcConnectClient _api;
    private readonly PcConnectRealtimeClient _realtime;
    private readonly CompanionSettings _settings;
    private readonly ReminderOfflineStore _offlineStore;
    private readonly ReminderSnoozeService _snoozeService;
    private readonly DevicesViewModel _devices;
    private readonly RemindersViewModel _reminders;
    private readonly ShellViewModel _shell;
    private readonly ReminderPresenter _presenter;

    public MissedReminderCatchUpTests()
    {
        var tokenStore = new PreseededTokenStore();
        _http = new HttpClient(_handler);
        var options = new PcConnectClientOptions { BaseAddress = "http://localhost" };
        _api = new PcConnectClient(_http, options, tokenStore);
        _realtime = new PcConnectRealtimeClient(_api, NullLogger<PcConnectRealtimeClient>.Instance);
        _settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, _settingsPath)
        {
            ThisDeviceId = "pc-main",
        };
        _offlineStore = new ReminderOfflineStore(NullLogger<ReminderOfflineStore>.Instance, _offlinePath);
        _snoozeService = new ReminderSnoozeService(_settings, (_, _) => new NoopDisposable());
        _devices = new DevicesViewModel(_api, NullLogger<DevicesViewModel>.Instance, _offlineStore);
        _reminders = new RemindersViewModel(
            _api,
            _devices,
            NullLogger<RemindersViewModel>.Instance,
            _snoozeService,
            _settings,
            _offlineStore);
        var account = new AccountViewModel(_api, NullLogger<AccountViewModel>.Instance, _offlineStore);
        var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
        var settingsVm = new SettingsViewModel(_api, _settings, startup, _devices, NullLogger<SettingsViewModel>.Instance);
        var pipe = new ProvisioningPipeClient(
            NullLogger<ProvisioningPipeClient>.Instance,
            pipeName: $"pcconnect-test-pipe-{Guid.NewGuid():N}",
            connectTimeout: TimeSpan.FromMilliseconds(15));

        _shell = new ShellViewModel(
            _api,
            _realtime,
            _settings,
            pipe,
            _devices,
            _reminders,
            account,
            settingsVm,
            NullLogger<ShellViewModel>.Instance,
            _snoozeService,
            _offlineStore);

        _presenter = new ReminderPresenter(
            _realtime,
            _reminders,
            _shell,
            _settings,
            _snoozeService,
            NullLogger<ReminderPresenter>.Instance);
    }

    [Fact]
    public async Task Turning_PC_on_at_2pm_catches_up_8am_one_time_and_missed_recurring_reminders_for_this_PC()
    {
        var localToday = DateTime.Today;
        var eightAm = new DateTimeOffset(DateTime.SpecifyKind(localToday.AddHours(8), DateTimeKind.Local));
        var tenAm = new DateTimeOffset(DateTime.SpecifyKind(localToday.AddHours(10), DateTimeKind.Local));
        var twelvePm = new DateTimeOffset(DateTime.SpecifyKind(localToday.AddHours(12), DateTimeKind.Local));
        var twoPm = new DateTimeOffset(DateTime.SpecifyKind(localToday.AddHours(14), DateTimeKind.Local));
        var fourPm = new DateTimeOffset(DateTime.SpecifyKind(localToday.AddHours(16), DateTimeKind.Local));
        var tz = TimeZoneInfo.Local.HasIanaId
            ? TimeZoneInfo.Local.Id
            : (TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "Etc/UTC");

        _handler.Reminders =
        [
            // 1. Incomplete 8:00 AM one-time reminder -> MUST catch up at 2:00 PM
            new ReminderResponse("rem-8am", "Take morning call", eightAm.ToUniversalTime(), "08:00", tz, null, null, false, null, eightAm, eightAm, ["pc-main"]),
            // 2. Completed 8:00 AM reminder -> MUST NOT re-alert
            new ReminderResponse("rem-done", "Already finished", eightAm.ToUniversalTime(), "08:00", tz, null, null, true, eightAm, eightAm, eightAm, null),
            // 3. Reminder targeted to a different PC -> MUST NOT alert here
            new ReminderResponse("rem-other-pc", "Laptop task", eightAm.ToUniversalTime(), "08:00", tz, null, null, false, null, eightAm, eightAm, ["pc-laptop"]),
            // 4. Future 4:00 PM reminder -> MUST NOT alert at 2:00 PM
            new ReminderResponse("rem-4pm", "Afternoon review", fourPm.ToUniversalTime(), "16:00", tz, null, null, false, null, eightAm, eightAm, null),
            // 5. Every-2-hours recurring reminder starting 8:00 AM, with 10:00 AM already completed
            new ReminderResponse("rem-2h", "Drink water", eightAm.ToUniversalTime(), "08:00", tz, "FREQ=HOURLY;INTERVAL=2", null, false, null, eightAm, eightAm, null),
        ];

        _handler.OccurrencesByReminder["rem-2h"] =
        [
            new ReminderOccurrenceResponse(1, "rem-2h", tenAm.ToUniversalTime(), "completed", tenAm.ToUniversalTime(), null, "Drink water"),
        ];

        // Before startup hydration finishes, CollectDueReminders waits for full occurrence + device state
        _presenter.CollectDueReminders(twoPm.ToUniversalTime()).ShouldBeEmpty();

        await _shell.InitialiseAsync();
        _shell.IsSignedIn.ShouldBeTrue();
        _shell.IsStartupHydrated.ShouldBeTrue();
        _settings.ThisDeviceId = "pc-main";

        // Snooze the 12:00 PM recurring occurrence to verify snoozed items are excluded until timer expiry
        _snoozeService.Snooze("rem-2h", "Drink water", twelvePm.ToUniversalTime(), TimeSpan.FromMinutes(30));

        var dueAtTwoPm = _presenter.CollectDueReminders(twoPm.ToUniversalTime());

        // Expect:
        // - rem-8am (08:00 one-time)
        // - rem-2h @ 08:00 (pending)
        // - rem-2h @ 14:00 (due right at 2:00 PM)
        // (10:00 was completed on server; 12:00 is snoozed; rem-other-pc is for another device; rem-4pm is future)
        dueAtTwoPm.Count.ShouldBe(3);
        dueAtTwoPm[0].DueAt.ToLocalTime().Hour.ShouldBe(8);
        dueAtTwoPm.ShouldContain(i => i.ReminderId == "rem-8am" && !i.IsRecurring);
        dueAtTwoPm.ShouldContain(i => i.ReminderId == "rem-2h" && i.IsRecurring && i.DueAt.ToLocalTime().Hour == 8);
        dueAtTwoPm.ShouldContain(i => i.ReminderId == "rem-2h" && i.IsRecurring && i.DueAt.ToLocalTime().Hour == 14);
        dueAtTwoPm.ShouldNotContain(i => i.ReminderId == "rem-done");
        dueAtTwoPm.ShouldNotContain(i => i.ReminderId == "rem-other-pc");
        dueAtTwoPm.ShouldNotContain(i => i.ReminderId == "rem-4pm");
        dueAtTwoPm.ShouldNotContain(i => i.ReminderId == "rem-2h" && i.DueAt.ToLocalTime().Hour == 10);
        dueAtTwoPm.ShouldNotContain(i => i.ReminderId == "rem-2h" && i.DueAt.ToLocalTime().Hour == 12);
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
        if (File.Exists(_settingsPath)) File.Delete(_settingsPath);
        if (File.Exists(_offlinePath)) File.Delete(_offlinePath);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class PreseededTokenStore : ITokenStore
    {
        private StoredTokens? _tokens = new("test-refresh-token", null, null);

        public Task<StoredTokens?> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(_tokens);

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

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

        public List<ReminderResponse> Reminders { get; set; } = [];
        public Dictionary<string, List<ReminderOccurrenceResponse>> OccurrencesByReminder { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.Contains("/discovery", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/meta/discovery", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/v2", StringComparison.OrdinalIgnoreCase))
            {
                var discovery = new DiscoveryResponse(
                    ApiVersion: "2.0",
                    RealtimeUrl: "http://localhost/v2/realtime",
                    MinimumSupportedClient: new Dictionary<string, string>(),
                    RecommendedClient: new Dictionary<string, string>(),
                    LegacySunset: new Dictionary<string, DateTimeOffset?>(),
                    Capabilities: ["reminders.targets"],
                    ServerTime: DateTimeOffset.UtcNow);
                return JsonResponse(discovery);
            }

            if (path.EndsWith("/auth/refresh", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = new TokenPairResponse(
                    AccessToken: "access-token",
                    ExpiresInSeconds: 900,
                    RefreshToken: "refresh-token",
                    TokenType: "Bearer",
                    Scopes: ["user"]);
                return JsonResponse(tokens);
            }

            if (path.EndsWith("/devices", StringComparison.OrdinalIgnoreCase))
            {
                var devices = new List<DeviceResponse>
                {
                    new(
                        Id: "pc-main",
                        DisplayName: "OFFICE-PC",
                        Platform: "windows",
                        OsVersion: "Windows 11",
                        AgentVersion: "5.0.0",
                        Status: "active",
                        IsOnline: true,
                        LastSeenAt: DateTimeOffset.UtcNow,
                        PairedAt: DateTimeOffset.UtcNow,
                        AllowedCommands: [],
                        PasswordRequiredCommands: []),
                };
                return JsonResponse(new Page<DeviceResponse>(devices, null));
            }

            if (path.Contains("/commands", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new Page<CommandResponse>([], null));
            }

            if (path.Contains("/occurrences", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (remId, occs) in OccurrencesByReminder)
                {
                    if (path.Contains(remId, StringComparison.Ordinal))
                    {
                        return JsonResponse(occs);
                    }
                }

                return JsonResponse(Array.Empty<ReminderOccurrenceResponse>());
            }

            if (path.EndsWith("/reminders", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new Page<ReminderResponse>(Reminders, null));
            }

            if (path.EndsWith("/sessions", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new Page<SessionResponse>([], null));
            }

            if (path.EndsWith("/profile", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/me", StringComparison.OrdinalIgnoreCase))
            {
                var profile = new ProfileResponse(
                    Id: "user-1",
                    Email: "test@example.com",
                    IsEmailVerified: true,
                    FirstName: "Test",
                    LastName: "User",
                    Timezone: "Europe/London",
                    Locale: "en-GB",
                    Status: "active",
                    MarketingOptIn: false,
                    CreatedAt: DateTimeOffset.UtcNow);
                return JsonResponse(profile);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            });
        }

        private static Task<HttpResponseMessage> JsonResponse<T>(T payload) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts)),
            });
    }
}
