using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using PCConnect.Core;
using PCConnect.Core.Contracts;
using PCConnect.Infrastructure.Contexts.Integrations;
using PCConnect.Infrastructure.Contexts.Reminders;
using PCConnect.Infrastructure.Data;
using Shouldly;

namespace PCConnect.IntegrationTests;

[Collection(ApiCollection.Name)]
public class ReminderTests(ApiFixture fixture)
{
    [Fact]
    public async Task Reminder_text_is_encrypted_at_rest_and_readable_only_through_the_api()
    {
        var user = await fixture.RegisterUserAsync();
        const string body = "Cardiology appointment, 3pm";

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest(body, DateTimeOffset.UtcNow.AddDays(1), "Europe/London")))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var stored = await connection.QuerySingleAsync<(byte[] Ciphertext, string DekId)>(
            "SELECT body_ciphertext, body_dek_id FROM reminders WHERE public_id = @Id",
            new { Id = Guid.Parse(created!.Id) });

        // A database dump yields no plaintext, because the KEK is not in the
        // database (03 §4.1, mitigates T5).
        System.Text.Encoding.UTF8.GetString(stored.Ciphertext).ShouldNotContain("Cardiology");
        stored.Ciphertext.Length.ShouldBeGreaterThan(28);   // 12B nonce + 16B tag + content
        stored.DekId.ShouldNotBeNullOrEmpty();

        var readBack = await user.Client.GetFromJsonAsync<ReminderResponse>($"/v2/reminders/{created.Id}");
        readBack!.Body.ShouldBe(body);
    }

    [Fact]
    public async Task Each_user_gets_their_own_data_key()
    {
        var first = await fixture.RegisterUserAsync();
        var second = await fixture.RegisterUserAsync();

        await first.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("first", DateTimeOffset.UtcNow.AddDays(1)));
        await second.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("second", DateTimeOffset.UtcNow.AddDays(1)));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var keys = (await connection.QueryAsync<byte[]>("""
            SELECT dek_wrapped FROM users
             WHERE email_normalised IN (@First, @Second) AND dek_wrapped IS NOT NULL
            """,
            new { First = first.Email.ToLowerInvariant(), Second = second.Email.ToLowerInvariant() })).ToList();

        keys.Count.ShouldBe(2);
        // One compromised DEK exposes one user, not everybody (ADR-0004).
        Convert.ToBase64String(keys[0]).ShouldNotBe(Convert.ToBase64String(keys[1]));
    }

    [Fact]
    public async Task A_reminder_keeps_the_local_time_and_the_zone_it_was_written_in()
    {
        var user = await fixture.RegisterUserAsync();

        // 09:00 in Kolkata is 03:30 UTC. v1 stored a naive wall clock and fired
        // it at UK time for everybody (S2-07).
        var kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var local = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Unspecified);
        var instant = new DateTimeOffset(local, kolkata.GetUtcOffset(local)).ToUniversalTime();

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Morning tablets", instant, "Asia/Kolkata")))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        created!.Timezone.ShouldBe("Asia/Kolkata");
        created.DueLocalTime.ShouldBe("09:00");
        created.DueAt.UtcDateTime.Hour.ShouldBe(3);
        created.DueAt.UtcDateTime.Minute.ShouldBe(30);
    }

    [Fact]
    public async Task A_recurring_reminder_materialises_a_horizon_of_occurrences()
    {
        var user = await fixture.RegisterUserAsync();

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Weekly standup", DateTimeOffset.UtcNow.AddDays(1),
                "Europe/London", "FREQ=WEEKLY;BYDAY=MO")))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var occurrences = await connection.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM reminder_occurrences o
              JOIN reminders r ON r.id = o.reminder_id
             WHERE r.public_id = @Id
            """, new { Id = Guid.Parse(created!.Id) });

        // Expanding an RRULE on every scheduler tick does not scale; a rolling
        // horizon does (02 §3).
        occurrences.ShouldBeGreaterThan(5);
    }

    [Fact]
    public async Task Completing_one_occurrence_leaves_the_series_running()
    {
        var user = await fixture.RegisterUserAsync();
        var start = DateTimeOffset.UtcNow.AddDays(1);

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Daily walk", start, "Europe/London", "FREQ=DAILY")))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        var updated = await (await user.Client.PostAsJsonAsync($"/v2/reminders/{created!.Id}/complete",
            new CompleteReminderRequest(true, start)))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        updated!.IsCompleted.ShouldBeFalse();

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var completed = await connection.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM reminder_occurrences o
              JOIN reminders r ON r.id = o.reminder_id
             WHERE r.public_id = @Id AND o.status = 'completed'
            """, new { Id = Guid.Parse(created.Id) });

        completed.ShouldBe(1);
    }

    [Fact]
    public async Task The_scheduler_delivers_a_due_reminder_once()
    {
        var user = await fixture.RegisterUserAsync();

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Take the bins out", DateTimeOffset.UtcNow.AddSeconds(5))))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        using var scope = fixture.Services.CreateScope();
        var reminders = scope.ServiceProvider.GetRequiredService<ReminderService>();

        var due = await reminders.ClaimDueAsync(TimeSpan.FromMinutes(1));
        due.ShouldContain(d => d.PublicId == Guid.Parse(created!.Id) && d.Body == "Take the bins out");

        // Claimed and marked, so a worker restart does not notify twice.
        var again = await reminders.ClaimDueAsync(TimeSpan.FromMinutes(1));
        again.ShouldNotContain(d => d.PublicId == Guid.Parse(created!.Id));
    }

    /// <summary>
    /// One account whose data key cannot be unwrapped must not stop the sweep
    /// for every other account.
    ///
    /// Letting the exception out rolled the transaction back, which undid the
    /// notified marking for the whole batch — so nobody was reminded of
    /// anything, and the next tick tried the same thing thirty seconds later,
    /// for ever. It is not a hypothetical: it is what a KEK rotation done in
    /// the wrong order leaves behind (09 §2.11), and what a restore that mixes
    /// key eras produces.
    /// </summary>
    [Fact]
    public async Task An_unreadable_data_key_does_not_stop_the_sweep_for_everybody_else()
    {
        var broken = await fixture.RegisterUserAsync();
        var fine = await fixture.RegisterUserAsync();

        var lost = await DueSoonAsync(broken, "Written before the key changed");
        var delivered = await DueSoonAsync(fine, "Feed the cat");

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();

            var wrapped = (await connection.ExecuteScalarAsync<byte[]>(
                "SELECT dek_wrapped FROM users WHERE email_normalised = @Email",
                new { Email = broken.Email.ToLowerInvariant() }))!;

            // A wrapped key of exactly the right shape that this KEK cannot
            // open — the tag fails, which is the real failure, rather than a
            // null the code already handles.
            wrapped[^1] ^= 0xFF;

            await connection.ExecuteAsync("UPDATE users SET dek_wrapped = @Wrapped WHERE email_normalised = @Email",
                new { Wrapped = wrapped, Email = broken.Email.ToLowerInvariant() });
        }

        using var scope = fixture.Services.CreateScope();
        var reminders = scope.ServiceProvider.GetRequiredService<ReminderService>();

        var due = await reminders.ClaimDueAsync(TimeSpan.FromMinutes(1));

        // The account that is fine is reminded, which is the whole point.
        due.ShouldContain(d => d.PublicId == Guid.Parse(delivered) && d.Body == "Feed the cat");

        // And the broken one still fires, saying what it can. The schedule is
        // not encrypted; only the body is lost, and silence would be the worst
        // possible answer from a reminder.
        due.ShouldContain(d => d.PublicId == Guid.Parse(lost) && d.Body == "(this reminder could not be read)");

        // Claimed, not retried for ever.
        var again = await reminders.ClaimDueAsync(TimeSpan.FromMinutes(1));
        again.ShouldNotContain(d => d.PublicId == Guid.Parse(lost));
    }

    private static async Task<string> DueSoonAsync(TestUser user, string body)
    {
        var response = await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest(body, DateTimeOffset.UtcNow.AddSeconds(5)));

        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<ReminderResponse>())!.Id;
    }

    [Fact]
    public async Task A_reminder_body_is_bounded()
    {
        var user = await fixture.RegisterUserAsync();

        var response = await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest(new string('x', 2001), DateTimeOffset.UtcNow.AddDays(1)));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.ErrorCodeAsync(response)).ShouldBe(ErrorCodes.ReminderBodyTooLong);
    }

    [Fact]
    public async Task A_deleted_reminder_can_be_restored_with_its_targets_and_occurrences_intact()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Restore-PC");
        var start = DateTimeOffset.UtcNow.AddDays(1);

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Weekly backup", start, "Europe/London", "FREQ=WEEKLY", null, [device.DeviceId])))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        (await user.Client.DeleteAsync($"/v2/reminders/{created!.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await user.Client.GetAsync($"/v2/reminders/{created.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var restoreRes = await user.Client.PostAsync($"/v2/reminders/{created.Id}/restore", null);
        restoreRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var restored = await restoreRes.Content.ReadFromJsonAsync<ReminderResponse>();

        restored!.Id.ShouldBe(created.Id);
        restored.Body.ShouldBe("Weekly backup");
        restored.Rrule.ShouldBe("FREQ=WEEKLY");
        restored.DeviceIds.ShouldBe([device.DeviceId]);

        var readBack = await user.Client.GetFromJsonAsync<ReminderResponse>($"/v2/reminders/{created.Id}");
        readBack!.Id.ShouldBe(created.Id);
    }

    [Fact]
    public async Task Deleting_recurring_reminder_removes_future_occurrences_and_keeps_past_occurrences()
    {
        var user = await fixture.RegisterUserAsync();
        var start = DateTimeOffset.UtcNow.AddDays(-3);

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Daily exercise", start, "Europe/London", "FREQ=DAILY")))
            .Content.ReadFromJsonAsync<ReminderResponse>();

        var deleteRes = await user.Client.DeleteAsync($"/v2/reminders/{created!.Id}");
        deleteRes.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Reminder series is ended rather than wiped: past occurrences are retained
        var readBack = await user.Client.GetFromJsonAsync<ReminderResponse>($"/v2/reminders/{created.Id}");
        readBack.ShouldNotBeNull();
        readBack.Id.ShouldBe(created.Id);
        readBack.IsCompleted.ShouldBeTrue();
        readBack.RecurrenceUntil.ShouldNotBeNull();
        readBack.RecurrenceUntil.Value.ShouldBeLessThan(DateTimeOffset.UtcNow);

        // Occurrences check: past occurrences exist, future occurrences are gone
        var fromParam = Uri.EscapeDataString(start.ToString("O"));
        var toParam = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(7).ToString("O"));
        var occurrences = await user.Client.GetFromJsonAsync<List<ReminderOccurrenceResponse>>(
            $"/v2/reminders/{created.Id}/occurrences?from={fromParam}&to={toParam}");
        occurrences.ShouldNotBeNull();
        occurrences.ShouldNotBeEmpty();
        occurrences.All(o => o.OccursAt <= DateTimeOffset.UtcNow).ShouldBeTrue();

        // Deleting the ended series from history soft-deletes it completely
        (await user.Client.DeleteAsync($"/v2/reminders/{created.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await user.Client.GetAsync($"/v2/reminders/{created.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Updating_a_reminder_with_clearDeviceIds_reverts_targeting_to_all_devices()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Scoped-PC");

        var created = await (await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Targeted note", DateTimeOffset.UtcNow.AddDays(1), "Europe/London", null, null, [device.DeviceId])))
            .Content.ReadFromJsonAsync<ReminderResponse>();
        created!.DeviceIds.ShouldBe([device.DeviceId]);

        var cleared = await (await user.Client.PatchAsJsonAsync($"/v2/reminders/{created.Id}",
            new UpdateReminderRequest(ClearDeviceIds: true)))
            .Content.ReadFromJsonAsync<ReminderResponse>();
        cleared!.DeviceIds.ShouldBeNull();
    }
}

[Collection(ApiCollection.Name)]
public class AccountLifecycleTests(ApiFixture fixture)
{
    [Fact]
    public async Task An_export_contains_everything_the_account_holds()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Export-PC");

        await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Exported reminder", DateTimeOffset.UtcNow.AddDays(1)));
        await user.Client.PostAsJsonAsync("/v2/commands",
            new IssueCommandRequest(Guid.CreateVersion7().ToString(), device.DeviceId, "lock"));

        var export = await user.Client.GetFromJsonAsync<AccountExport>("/v2/account/export");

        export!.Profile.Email.ShouldBe(user.Email);
        export.Devices.ShouldContain(d => d.DisplayName == "Export-PC");
        export.Reminders.ShouldContain(r => r.Body == "Exported reminder");
        export.Commands.ShouldNotBeEmpty();
        export.Sessions.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Deleting_an_account_ends_every_session_and_revokes_every_device()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Deleted-PC");

        (await user.Client.DeleteAsync("/v2/account")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Soft delete now, hard delete after 30 days — but the account is
        // unusable from this moment (03 §8).
        (await user.Client.GetAsync("/v2/devices")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await device.Client.GetAsync("/v2/commands/pending")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var client = fixture.CreateClient(ApiFixture.FreshIp());
        (await client.PostAsJsonAsync("/v2/auth/login",
            new LoginRequest(user.Email, user.Password, null, "mobile", "test")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_hard_delete_leaves_nothing_behind()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Purged-PC");

        await user.Client.PostAsJsonAsync("/v2/reminders",
            new CreateReminderRequest("Will be purged", DateTimeOffset.UtcNow.AddDays(1)));
        await user.Client.PostAsJsonAsync("/v2/commands",
            new IssueCommandRequest(Guid.CreateVersion7().ToString(), device.DeviceId, "lock"));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var userId = await connection.ExecuteScalarAsync<long>(
            "SELECT id FROM users WHERE email_normalised = @Email",
            new { Email = user.Email.ToLowerInvariant() });

        await user.Client.DeleteAsync("/v2/account");

        // The retention job's hard delete, run directly rather than waited for.
        await connection.ExecuteAsync("DELETE FROM users WHERE id = @Id", new { Id = userId });

        // GDPR erasure has to be complete, and 03 §8 says it is asserted by a
        // test rather than assumed from the cascade declarations.
        foreach (var table in new[] { "devices", "reminders", "refresh_tokens", "user_credentials", "idempotency_keys", "google_calendar_connections" })
        {
            var remaining = await connection.ExecuteScalarAsync<long>(
                $"SELECT count(*) FROM {table} WHERE user_id = @Id", new { Id = userId });
            remaining.ShouldBe(0, $"{table} still holds rows for the deleted account");
        }

        var commands = await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM commands WHERE issued_by_user_id = @Id", new { Id = userId });
        commands.ShouldBe(0);

        // security_events keeps its row with a null user id: the audit trail of
        // "an account was deleted" must survive the account.
        var events = await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM security_events WHERE user_id = @Id", new { Id = userId });
        events.ShouldBe(0);
    }
}

/// <summary>
/// The contract is generated from the same records the handlers return, and the
/// document is what every non-.NET client is generated from (C-5, 04 §1).
/// </summary>
[Collection(ApiCollection.Name)]
public class ContractTests(ApiFixture fixture)
{
    [Fact]
    public async Task The_openapi_document_is_served_and_describes_the_v2_surface()
    {
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");

        foreach (var path in new[]
        {
            "/v2/auth/login", "/v2/auth/refresh", "/v2/auth/step-up/verify",
            "/v2/devices", "/v2/devices/provision", "/v2/devices/provision/complete", "/v2/devices/token",
            "/v2/commands", "/v2/commands/pending", "/v2/reminders", "/v2/integrations/google-calendar", "/v2/account/profile",
            "/v2/meta/discovery",
        })
        {
            paths.TryGetProperty(path, out _).ShouldBeTrue($"{path} is missing from the OpenAPI document");
        }
    }

    [Fact]
    public async Task The_legacy_shim_is_not_part_of_the_documented_contract()
    {
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        using var document = JsonDocument.Parse(
            await (await client.GetAsync("/openapi/v1.json")).Content.ReadAsStringAsync());

        // The shim is a compatibility surface with an expiry date, not an API
        // anyone should generate a new client from (04 §5).
        foreach (var property in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            property.Name.ShouldNotStartWith("/api/");
            property.Name.ShouldNotStartWith("/legacy/");
        }
    }

    [Fact]
    public async Task Every_error_carries_the_one_envelope()
    {
        var user = await fixture.RegisterUserAsync();
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        var responses = new[]
        {
            await client.GetAsync("/v2/devices"),                                   // 401
            await user.Client.GetAsync($"/v2/devices/{Guid.CreateVersion7()}"),      // 404
            await user.Client.PostAsJsonAsync("/v2/commands",
                new IssueCommandRequest("not-a-uuid", Guid.CreateVersion7().ToString(), "lock")), // 400
        };

        foreach (var response in responses)
        {
            var envelope = await response.Content.ReadFromJsonAsync<ErrorEnvelope>();

            envelope.ShouldNotBeNull();
            envelope.Error.Code.ShouldNotBeNullOrWhiteSpace();
            envelope.Error.Message.ShouldNotBeNullOrWhiteSpace();
            envelope.Error.RequestId.ShouldNotBeNullOrWhiteSpace();

            // The id in the body is the id in the header, so a user quoting one
            // is enough to find the request (01 §6.5).
            response.Headers.GetValues("X-Request-Id").First().ShouldBe(envelope.Error.RequestId);
        }
    }

    [Fact]
    public async Task Responses_carry_the_security_headers()
    {
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        var response = await client.GetAsync("/v2/meta/discovery");

        response.Headers.GetValues("X-Content-Type-Options").First().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").First().ShouldBe("no-referrer");
        response.Headers.GetValues("Content-Security-Policy").First().ShouldContain("default-src 'none'");
    }

    [Fact]
    public async Task An_unknown_field_in_a_request_body_is_refused_rather_than_ignored()
    {
        var user = await fixture.RegisterUserAsync();

        var response = await user.Client.PostAsync("/v2/reminders", new StringContent(
            """{"body":"test","dueAt":"2026-12-01T09:00:00Z","tyop":"typo"}""",
            System.Text.Encoding.UTF8, "application/json"));

        // A typo in a field name is a 400, not a silently discarded value.
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Discovery_tells_a_client_whether_it_is_still_supported()
    {
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        var discovery = await client.GetFromJsonAsync<DiscoveryResponse>("/v2/meta/discovery");

        discovery!.MinimumSupportedClient.ShouldContainKey("desktop");
        discovery.MinimumSupportedClient.ShouldContainKey("mobile");
        discovery.RecommendedClient.ShouldContainKey("desktop");
        discovery.RecommendedClient.ShouldContainKey("mobile");
        discovery.ClientDownloadUrls.ShouldNotBeNull();
        discovery.ClientDownloadUrls!.ShouldContainKey("desktop");
        discovery.ClientDownloadUrls.ShouldContainKey("mobile");
        discovery.Capabilities.ShouldContain("commands.ttl");
        discovery.Capabilities.ShouldContain("commands.stepup");
        discovery.RealtimeUrl.ShouldNotBeNullOrWhiteSpace();

        // This is the lever that ends the legacy era (04 §2).
        PCConnect.Client.PcConnectClient.IsBelowMinimum(discovery, "desktop", "4.5.0").ShouldBeTrue();
        PCConnect.Client.PcConnectClient.IsBelowMinimum(discovery, "desktop", "5.0.0").ShouldBeFalse();
        PCConnect.Client.PcConnectClient.IsUpdateAvailable(discovery, "desktop", "5.0.0").ShouldBeFalse();
    }

    [Fact]
    public async Task Readyz_reports_what_it_actually_checked()
    {
        var client = fixture.CreateClient(ApiFixture.FreshIp());

        var health = await client.GetFromJsonAsync<HealthResponse>("/readyz");

        health!.Status.ShouldBe("ok");
        health.Checks["database"].ShouldBe("ok");
        health.Checks["cache"].ShouldBe("ok");
    }

    [Fact]
    public async Task Metrics_are_exposed_for_prometheus()
    {
        var user = await fixture.RegisterUserAsync();
        var device = await fixture.PairDeviceAsync(user, "Metrics-PC");
        await user.Client.PostAsJsonAsync("/v2/commands",
            new IssueCommandRequest(Guid.CreateVersion7().ToString(), device.DeviceId, "lock"));

        var client = fixture.CreateClient(ApiFixture.FreshIp());
        var body = await (await client.GetAsync("/metrics")).Content.ReadAsStringAsync();

        // The counters the alerts in 08 are written against.
        body.ShouldContain("pcconnect_commands_issued_total");
    }
}

[Collection(ApiCollection.Name)]
public class GoogleCalendarIntegrationTests(ApiFixture fixture)
{
    [Fact]
    public async Task Full_oauth_import_update_cancel_and_disconnect_flow_works_end_to_end()
    {
        var user = await fixture.RegisterUserAsync();
        var fakeGateway = new FakeGoogleCalendarGateway();
        var eventStart = DateTimeOffset.UtcNow.AddDays(2).Date.AddHours(14);
        var startUtc = new DateTimeOffset(eventStart, TimeSpan.Zero);

        fakeGateway.Events =
        [
            new GoogleCalendarEventDto(
                Id: "gcal-evt-1",
                ETag: "v1",
                Status: "confirmed",
                Summary: "Architecture Review",
                StartDateTime: startUtc.ToString("O"),
                StartDate: null,
                StartTimeZone: "Europe/London",
                UseDefaultReminders: false,
                ReminderOverrides: [new("popup", 15)],
                SelfResponseStatus: "accepted"),
            new GoogleCalendarEventDto(
                Id: "gcal-evt-2",
                ETag: "v1",
                Status: "confirmed",
                Summary: "No Alert Event",
                StartDateTime: startUtc.AddHours(2).ToString("O"),
                StartDate: null,
                StartTimeZone: "Europe/London",
                UseDefaultReminders: false,
                ReminderOverrides: [],
                SelfResponseStatus: null),
        ];

        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<Db>();
        var envelope = sp.GetRequiredService<IEnvelopeEncryptor>();
        var cache = sp.GetRequiredService<ICacheStore>();
        var clock = sp.GetRequiredService<IClock>();
        var realtime = sp.GetRequiredService<IRealtimeNotifier>();
        var reminderSvc = sp.GetRequiredService<ReminderService>();
        var recurrence = sp.GetRequiredService<PCConnect.Infrastructure.Recurrence.RecurrenceExpander>();

        var opts = Options.Create(new GoogleCalendarOptions
        {
            ClientId = "test-google-client-id",
            ClientSecret = "test-only-placeholder",
            RedirectUri = "https://pcconnect.test/v2/integrations/google-calendar/callback",
            WebAccountUrl = "https://pcconnect.test/account",
            SyncHorizonDays = 30,
        });

        var gcal = new GoogleCalendarService(
            db, envelope, cache, clock, realtime, reminderSvc, fakeGateway, recurrence, opts,
            NullLogger<GoogleCalendarService>.Instance);

        await using var conn = await db.OpenAsync();
        var userId = await conn.ExecuteScalarAsync<long>(
            "SELECT id FROM users WHERE email_normalised = @Email",
            new { Email = user.Email.ToLowerInvariant() });
        var userPublicId = await conn.ExecuteScalarAsync<Guid>(
            "SELECT public_id FROM users WHERE id = @Id", new { Id = userId });

        var caller = new CallerIdentity
        {
            UserId = userId,
            UserPublicId = userPublicId,
            ClientKind = PCConnect.Core.Domain.ClientKinds.Web,
            Scopes = PCConnect.Core.Domain.Scopes.UserSession,
            TokenId = Guid.CreateVersion7().ToString("N"),
        };

        // 1. Begin OAuth & complete callback
        var connect = await gcal.BeginConnectAsync(
            caller,
            new GoogleCalendarConnectRequest("web"),
            opts.Value.RedirectUri,
            opts.Value.WebAccountUrl);

        var state = System.Web.HttpUtility.ParseQueryString(new Uri(connect.AuthorizationUrl).Query)["state"];
        state.ShouldNotBeNullOrWhiteSpace();

        var callback = await gcal.CompleteCallbackAsync("fake-code", state, null);
        callback.IsRedirect.ShouldBeTrue();
        callback.RedirectUrl.ShouldBe("https://pcconnect.test/account?gcal=connected");

        // 2. Verify refresh token is encrypted at rest
        var storedRefresh = await conn.ExecuteScalarAsync<byte[]>(
            "SELECT refresh_token_ciphertext FROM google_calendar_connections WHERE user_id = @Id",
            new { Id = userId });
        System.Text.Encoding.UTF8.GetString(storedRefresh!).ShouldNotContain("fake-refresh-token");

        // 3. Verify imported reminders match "Remind me X before" and start-time fallback
        var reminders = (await user.Client.GetFromJsonAsync<Page<ReminderResponse>>("/v2/reminders"))!.Items;
        reminders.ShouldContain(r =>
            r.Body == "Architecture Review (in 15 min)" &&
            r.DueAt == startUtc.AddMinutes(-15));
        reminders.ShouldContain(r =>
            r.Body == "No Alert Event" &&
            r.DueAt == startUtc.AddHours(2));

        // 4. Reschedule first event and cancel second, then sync again
        fakeGateway.Events =
        [
            new GoogleCalendarEventDto(
                Id: "gcal-evt-1",
                ETag: "v2",
                Status: "confirmed",
                Summary: "Architecture Review Updated",
                StartDateTime: startUtc.AddHours(1).ToString("O"),
                StartDate: null,
                StartTimeZone: "Europe/London",
                UseDefaultReminders: false,
                ReminderOverrides: [new("popup", 15)],
                SelfResponseStatus: "accepted"),
        ];

        var sync = await gcal.SyncNowAsync(caller);
        sync.Updated.ShouldBe(1);
        sync.Removed.ShouldBe(1);

        var afterSync = (await user.Client.GetFromJsonAsync<Page<ReminderResponse>>("/v2/reminders"))!.Items;
        afterSync.Count.ShouldBe(1);
        afterSync[0].Body.ShouldBe("Architecture Review Updated (in 15 min)");
        afterSync[0].DueAt.ShouldBe(startUtc.AddMinutes(45));

        // 5. Disconnect removes imported uncompleted reminders & revokes token
        await gcal.DisconnectAsync(caller, keepImportedReminders: false);
        fakeGateway.RevokedToken.ShouldBe("fake-refresh-token");

        var statusAfter = await gcal.GetStatusAsync(caller);
        statusAfter.IsConnected.ShouldBeFalse();
        var afterDisconnect = (await user.Client.GetFromJsonAsync<Page<ReminderResponse>>("/v2/reminders"))!.Items;
        afterDisconnect.ShouldBeEmpty();
    }

    private sealed class FakeGoogleCalendarGateway : IGoogleCalendarGateway
    {
        public IReadOnlyList<GoogleCalendarEventDto> Events { get; set; } = [];
        public string? RevokedToken { get; private set; }

        public Task<GoogleOAuthTokenResult> ExchangeCodeAsync(
            string code, string codeVerifier, string redirectUri, CancellationToken ct = default) =>
            Task.FromResult(new GoogleOAuthTokenResult("fake-access-token", "fake-refresh-token", 3600));

        public Task<GoogleOAuthTokenResult> RefreshAccessTokenAsync(
            string refreshToken, CancellationToken ct = default) =>
            Task.FromResult(new GoogleOAuthTokenResult("fake-access-token-2", null, 3600));

        public Task RevokeTokenAsync(string token, CancellationToken ct = default)
        {
            RevokedToken = token;
            return Task.CompletedTask;
        }

        public Task<string> GetUserEmailAsync(string accessToken, CancellationToken ct = default) =>
            Task.FromResult("gcal-user@example.com");

        public Task<IReadOnlyList<GoogleCalendarListItemDto>> ListCalendarsAsync(
            string accessToken, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GoogleCalendarListItemDto>>(
                [new("primary", "Personal", "Europe/London", true)]);

        public Task<GoogleCalendarEventsPageDto> ListEventsAsync(
            string accessToken, string calendarId, DateTimeOffset timeMinUtc, DateTimeOffset timeMaxUtc, CancellationToken ct = default) =>
            Task.FromResult(new GoogleCalendarEventsPageDto([new("popup", 10)], Events));

        public Task<GoogleCalendarEventDto?> GetEventAsync(
            string accessToken, string calendarId, string eventId, CancellationToken ct = default) =>
            Task.FromResult(Events.FirstOrDefault(e => e.Id == eventId));
    }
}
