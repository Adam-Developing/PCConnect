using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using PCConnect.Core;
using PCConnect.Core.Contracts;
using PCConnect.Core.Domain;
using PCConnect.Infrastructure.Contexts.Reminders;
using PCConnect.Infrastructure.Data;
using PCConnect.Infrastructure.Recurrence;

namespace PCConnect.Infrastructure.Contexts.Integrations;

public sealed record GoogleCalendarCallbackResult(
    string? RedirectUrl,
    int StatusCode,
    string? HtmlBody)
{
    public bool IsRedirect => !string.IsNullOrEmpty(RedirectUrl);

    public static GoogleCalendarCallbackResult Redirect(string url) => new(url, 302, null);

    public static GoogleCalendarCallbackResult Html(int statusCode, string html) => new(null, statusCode, html);
}

public sealed class GoogleCalendarService(
    Db db,
    IEnvelopeEncryptor envelope,
    ICacheStore cache,
    IClock clock,
    IRealtimeNotifier realtime,
    ReminderService reminders,
    IGoogleCalendarGateway gateway,
    RecurrenceExpander recurrence,
    IOptions<GoogleCalendarOptions> options,
    ILogger<GoogleCalendarService> logger)
{
    private const string OAuthScopes =
        "https://www.googleapis.com/auth/calendar.readonly https://www.googleapis.com/auth/userinfo.email";

    private const int StateTtlSeconds = 600;
    private static readonly TimeSpan SyncLookback = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ImmediateDueGrace = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AccessTokenExpiryBuffer = TimeSpan.FromMinutes(2);

    private static string RefreshAssociatedData(long userId) =>
        string.Create(CultureInfo.InvariantCulture, $"pcconnect:gcal:refresh:{userId}");

    private static string AccessAssociatedData(long userId) =>
        string.Create(CultureInfo.InvariantCulture, $"pcconnect:gcal:access:{userId}");

    private static string StateCacheKey(string state) => $"gcal:oauth:{state}";

    // ── public API ───────────────────────────────────────────────────────────

    public async Task<GoogleCalendarStatusResponse> GetStatusAsync(
        CallerIdentity caller, CancellationToken ct = default)
    {
        caller.Require(Scopes.ReminderRead);
        return await LoadStatusAsync(caller.UserId, ct);
    }

    public async Task<GoogleCalendarConnectResponse> BeginConnectAsync(
        CallerIdentity caller,
        GoogleCalendarConnectRequest request,
        string resolvedRedirectUri,
        string resolvedWebAccountUrl,
        CancellationToken ct = default)
    {
        caller.Require(Scopes.AccountManage);
        caller.Require(Scopes.ReminderWrite);

        var opts = options.Value;
        if (!opts.IsConfigured)
        {
            throw new AppException(
                ErrorCodes.GoogleCalendarNotConfigured,
                "Google Calendar integration is not configured on this server.",
                HttpStatusCode.ServiceUnavailable);
        }

        var redirectUri = string.IsNullOrWhiteSpace(opts.RedirectUri) ? resolvedRedirectUri : opts.RedirectUri.Trim();
        var webAccountUrl = string.IsNullOrWhiteSpace(opts.WebAccountUrl) ? resolvedWebAccountUrl : opts.WebAccountUrl.Trim();
        var clientKind = NormalizeClientKind(request.ClientKind);

        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var codeVerifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        var pending = new PendingOAuthState(
            caller.UserId,
            caller.UserPublicId,
            clientKind,
            codeVerifier,
            redirectUri,
            webAccountUrl);

        await cache.SetAsync(
            StateCacheKey(state),
            JsonSerializer.Serialize(pending),
            TimeSpan.FromSeconds(StateTtlSeconds),
            ct);

        var query = new Dictionary<string, string>
        {
            ["client_id"] = opts.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = OAuthScopes,
            ["access_type"] = "offline",
            ["prompt"] = "consent select_account",
            ["include_granted_scopes"] = "true",
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
        };

        var authUrl = "https://accounts.google.com/o/oauth2/v2/auth?" +
            string.Join("&", query.Select(static kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        return new GoogleCalendarConnectResponse(authUrl, StateTtlSeconds);
    }

    public async Task<GoogleCalendarCallbackResult> CompleteCallbackAsync(
        string? code, string? state, string? oauthError, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return RenderCompletionPage(
                StatusCodes_BadRequest,
                "Connection Failed",
                "The Google Calendar sign-in request was missing its state parameter. Please try again from PCConnect.",
                isSuccess: false);
        }

        var key = StateCacheKey(state);
        var rawState = await cache.GetAsync(key, ct);
        await cache.RemoveAsync(key, ct);

        if (string.IsNullOrWhiteSpace(rawState))
        {
            return RenderCompletionPage(
                StatusCodes_BadRequest,
                "Link Expired",
                "This Google Calendar sign-in link has expired. Return to PCConnect and try connecting again.",
                isSuccess: false);
        }

        PendingOAuthState? pending;
        try
        {
            pending = JsonSerializer.Deserialize<PendingOAuthState>(rawState);
        }
        catch (JsonException)
        {
            pending = null;
        }

        if (pending is null)
        {
            return RenderCompletionPage(
                StatusCodes_BadRequest,
                "Connection Failed",
                "The Google Calendar sign-in session could not be verified. Please try again.",
                isSuccess: false);
        }

        GoogleCalendarCallbackResult Fail(string reason, int statusCode = StatusCodes_BadRequest) =>
            pending.ClientKind == "web" && !string.IsNullOrWhiteSpace(pending.WebAccountUrl)
                ? GoogleCalendarCallbackResult.Redirect(
                    AppendQuery(pending.WebAccountUrl, "gcal", "error", "reason", reason))
                : RenderCompletionPage(statusCode, "Could Not Connect Google Calendar", reason, isSuccess: false);

        if (!string.IsNullOrWhiteSpace(oauthError))
        {
            var friendly = string.Equals(oauthError, "access_denied", StringComparison.OrdinalIgnoreCase)
                ? "Google Calendar permission was cancelled."
                : "Google returned an error while connecting your calendar.";
            return Fail(friendly);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return Fail("Google did not return an authorisation code. Please try again.");
        }

        try
        {
            var tokens = await gateway.ExchangeCodeAsync(code, pending.CodeVerifier, pending.RedirectUri, ct);
            var email = await gateway.GetUserEmailAsync(tokens.AccessToken, ct);
            var calendars = await gateway.ListCalendarsAsync(tokens.AccessToken, ct);

            var accessExpiresAt = clock.UtcNow.AddSeconds(tokens.ExpiresInSeconds);

            await db.InTransactionAsync(async (connection, tx) =>
            {
                var dek = await reminders.LoadDataKeyAsync(connection, tx, pending.UserId, create: true, ct)
                    ?? throw new InvalidOperationException("Failed to create user data key.");
                try
                {
                    var existingRefresh = await connection.QuerySingleOrDefaultAsync<byte[]?>(new CommandDefinition(
                        "SELECT refresh_token_ciphertext FROM google_calendar_connections WHERE user_id = @UserId",
                        new { pending.UserId }, tx, cancellationToken: ct));

                    byte[] refreshCiphertext;
                    if (!string.IsNullOrWhiteSpace(tokens.RefreshToken))
                    {
                        refreshCiphertext = envelope.Encrypt(
                            dek, tokens.RefreshToken, RefreshAssociatedData(pending.UserId));
                    }
                    else if (existingRefresh is { Length: >= 29 })
                    {
                        refreshCiphertext = existingRefresh;
                    }
                    else
                    {
                        throw new AppException(
                            ErrorCodes.GoogleCalendarOAuthFailed,
                            "Google did not grant offline access. Remove PCConnect from your Google account permissions and try again.",
                            HttpStatusCode.BadRequest);
                    }

                    var accessCiphertext = envelope.Encrypt(
                        dek, tokens.AccessToken, AccessAssociatedData(pending.UserId));

                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO google_calendar_connections
                            (user_id, google_email, refresh_token_ciphertext, access_token_ciphertext,
                             access_token_expires_at, sync_enabled, last_sync_error, connected_at, updated_at)
                        VALUES
                            (@UserId, @Email, @RefreshCipher, @AccessCipher,
                             @AccessExpires, true, NULL, @Now, @Now)
                        ON CONFLICT (user_id) DO UPDATE SET
                            google_email = EXCLUDED.google_email,
                            refresh_token_ciphertext = EXCLUDED.refresh_token_ciphertext,
                            access_token_ciphertext = EXCLUDED.access_token_ciphertext,
                            access_token_expires_at = EXCLUDED.access_token_expires_at,
                            sync_enabled = true,
                            last_sync_error = NULL,
                            updated_at = EXCLUDED.updated_at
                        """,
                        new
                        {
                            pending.UserId,
                            Email = Truncate(email, 320),
                            RefreshCipher = refreshCiphertext,
                            AccessCipher = accessCiphertext,
                            AccessExpires = accessExpiresAt,
                            Now = clock.UtcNow,
                        }, tx, cancellationToken: ct));

                    await UpsertCalendarSelectionsAsync(connection, tx, pending.UserId, calendars, ct);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(dek);
                }
            }, ct);

            // Run an immediate initial sync so events appear right away.
            await SyncAccountInternalAsync(pending.UserId, pending.UserPublicId, refreshCalendarList: false, ct);

            if (pending.ClientKind == "web" && !string.IsNullOrWhiteSpace(pending.WebAccountUrl))
            {
                return GoogleCalendarCallbackResult.Redirect(
                    AppendQuery(pending.WebAccountUrl, "gcal", "connected"));
            }

            return RenderCompletionPage(
                StatusCodes_OK,
                "Google Calendar Connected",
                $"Connected as {email}. You can close this window and return to PCConnect.",
                isSuccess: true);
        }
        catch (AppException ex)
        {
            return Fail(ex.Message, (int)ex.Status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure during Google Calendar OAuth callback for user {UserId}", pending.UserId);
            return Fail("Could not connect Google Calendar right now. Please try again.", StatusCodes_BadGateway);
        }
    }

    public async Task<GoogleCalendarStatusResponse> UpdateSettingsAsync(
        CallerIdentity caller, UpdateGoogleCalendarRequest request, CancellationToken ct = default)
    {
        caller.Require(Scopes.AccountManage);
        caller.Require(Scopes.ReminderWrite);

        var (syncEnabledNow, deselectedIds) = await db.InTransactionAsync(async (connection, tx) =>
        {
            var conn = await connection.QuerySingleOrDefaultAsync<ConnectionRow>(new CommandDefinition(
                ConnectionSelectSql + " WHERE user_id = @UserId",
                new { caller.UserId }, tx, cancellationToken: ct))
                ?? throw AppException.NotFound(
                    ErrorCodes.GoogleCalendarNotConnected,
                    "Google Calendar is not connected to this account.");

            var nextSyncEnabled = request.SyncEnabled ?? conn.SyncEnabled;
            var removedCalendarIds = new List<string>();

            if (request.SelectedCalendarIds is not null)
            {
                var wanted = request.SelectedCalendarIds
                    .Where(static id => !string.IsNullOrWhiteSpace(id))
                    .Select(static id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToHashSet(StringComparer.Ordinal);

                if (wanted.Count == 0 && nextSyncEnabled)
                {
                    throw AppException.Unprocessable(
                        ErrorCodes.GoogleCalendarNoCalendarsSelected,
                        "Select at least one calendar to sync, or turn automatic sync off.");
                }

                var existing = (await connection.QueryAsync<CalendarSelectionRow>(new CommandDefinition("""
                    SELECT calendar_id AS CalendarId, summary AS Summary, time_zone AS TimeZone,
                           is_primary AS IsPrimary, is_selected AS IsSelected
                      FROM google_calendar_selections
                     WHERE user_id = @UserId
                    """, new { caller.UserId }, tx, cancellationToken: ct))).ToList();

                foreach (var cal in existing)
                {
                    var shouldSelect = wanted.Contains(cal.CalendarId);
                    if (cal.IsSelected && !shouldSelect)
                    {
                        removedCalendarIds.Add(cal.CalendarId);
                    }

                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE google_calendar_selections
                           SET is_selected = @Selected, updated_at = @Now
                         WHERE user_id = @UserId AND calendar_id = @CalendarId
                        """,
                        new { Selected = shouldSelect, Now = clock.UtcNow, caller.UserId, cal.CalendarId },
                        tx, cancellationToken: ct));
                }
            }

            if (request.SyncEnabled.HasValue)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE google_calendar_connections
                       SET sync_enabled = @SyncEnabled, updated_at = @Now
                     WHERE user_id = @UserId
                    """, new { SyncEnabled = nextSyncEnabled, Now = clock.UtcNow, caller.UserId }, tx, cancellationToken: ct));
            }

            return (nextSyncEnabled, removedCalendarIds);
        }, ct);

        if (deselectedIds.Count > 0)
        {
            await RemoveFutureRemindersForCalendarsAsync(caller.UserId, caller.UserPublicId, deselectedIds, ct);
        }

        if (syncEnabledNow)
        {
            await SyncAccountInternalAsync(caller.UserId, caller.UserPublicId, refreshCalendarList: false, ct);
        }

        return await LoadStatusAsync(caller.UserId, ct);
    }

    public async Task<GoogleCalendarSyncResponse> SyncNowAsync(
        CallerIdentity caller, CancellationToken ct = default)
    {
        caller.Require(Scopes.ReminderWrite);

        if (!options.Value.IsConfigured)
        {
            throw new AppException(
                ErrorCodes.GoogleCalendarNotConfigured,
                "Google Calendar integration is not configured on this server.",
                HttpStatusCode.ServiceUnavailable);
        }

        var exists = await db.InTransactionAsync(async (connection, tx) =>
            await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM google_calendar_connections WHERE user_id = @UserId)",
                new { caller.UserId }, tx, cancellationToken: ct)), ct);

        if (!exists)
        {
            throw AppException.NotFound(
                ErrorCodes.GoogleCalendarNotConnected,
                "Google Calendar is not connected to this account.");
        }

        var (created, updated, removed, syncedAt) =
            await SyncAccountInternalAsync(caller.UserId, caller.UserPublicId, refreshCalendarList: true, ct);

        var status = await LoadStatusAsync(caller.UserId, ct);
        return new GoogleCalendarSyncResponse(created, updated, removed, syncedAt, status);
    }

    public async Task DisconnectAsync(
        CallerIdentity caller, bool keepImportedReminders, CancellationToken ct = default)
    {
        caller.Require(Scopes.AccountManage);
        caller.Require(Scopes.ReminderWrite);

        string? tokenToRevoke = null;
        List<Guid> deletedReminderPublicIds = [];

        await db.InTransactionAsync(async (connection, tx) =>
        {
            var conn = await connection.QuerySingleOrDefaultAsync<ConnectionRow>(new CommandDefinition(
                ConnectionSelectSql + " WHERE user_id = @UserId",
                new { caller.UserId }, tx, cancellationToken: ct));

            if (conn is null)
            {
                return;
            }

            var dek = await reminders.LoadDataKeyAsync(connection, tx, caller.UserId, create: false, ct);
            if (dek is not null)
            {
                try
                {
                    tokenToRevoke = TryDecrypt(dek, conn.RefreshTokenCiphertext, RefreshAssociatedData(caller.UserId))
                        ?? (conn.AccessTokenCiphertext is null
                            ? null
                            : TryDecrypt(dek, conn.AccessTokenCiphertext, AccessAssociatedData(caller.UserId)));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(dek);
                }
            }

            if (!keepImportedReminders)
            {
                deletedReminderPublicIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
                    UPDATE reminders r
                       SET deleted_at = @Now, updated_at = @Now
                      FROM google_calendar_synced_events s
                     WHERE s.reminder_id = r.id
                       AND s.user_id = @UserId
                       AND r.deleted_at IS NULL
                       AND r.is_completed = false
                       AND r.notified_at IS NULL
                    RETURNING r.public_id
                    """, new { Now = clock.UtcNow, caller.UserId }, tx, cancellationToken: ct))).ToList();
            }

            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM google_calendar_connections WHERE user_id = @UserId",
                new { caller.UserId }, tx, cancellationToken: ct));
        }, ct);

        if (!string.IsNullOrWhiteSpace(tokenToRevoke))
        {
            await gateway.RevokeTokenAsync(tokenToRevoke, ct);
        }

        foreach (var publicId in deletedReminderPublicIds)
        {
            await realtime.ReminderChangedAsync(
                caller.UserPublicId,
                new ReminderChangedEvent("deleted", null, publicId.ToString()),
                ct);
        }
    }

    // ── background worker entry point ────────────────────────────────────────

    public async Task<int> SyncDueAccountsAsync(int batchSize, TimeSpan minAge, CancellationToken ct = default)
    {
        if (!options.Value.IsConfigured)
        {
            return 0;
        }

        var cutoff = clock.UtcNow.Subtract(minAge);
        List<(long UserId, Guid UserPublicId)> due;

        await using (var connection = await db.OpenAsync(ct))
        {
            due = (await connection.QueryAsync<(long UserId, Guid UserPublicId)>(new CommandDefinition("""
                SELECT c.user_id, u.public_id
                  FROM google_calendar_connections c
                  JOIN users u ON u.id = c.user_id
                 WHERE c.sync_enabled = true
                   AND u.deleted_at IS NULL
                   AND (c.last_synced_at IS NULL OR c.last_synced_at <= @Cutoff)
                 ORDER BY c.last_synced_at ASC NULLS FIRST
                 LIMIT @BatchSize
                """, new { Cutoff = cutoff, BatchSize = batchSize }, cancellationToken: ct))).ToList();
        }

        var syncedCount = 0;
        foreach (var (userId, userPublicId) in due)
        {
            try
            {
                await SyncAccountInternalAsync(userId, userPublicId, refreshCalendarList: true, ct);
                syncedCount++;
            }
            catch (GoogleTokenRevokedException ex)
            {
                logger.LogWarning("Disabling Google Calendar sync for user {UserId}: {Reason}", userId, ex.Message);
                await MarkRevokedAsync(userId, ex.Message, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Google Calendar background sync failed for user {UserId}", userId);
                await RecordSyncErrorAsync(userId, ex.Message, ct);
            }
        }

        return syncedCount;
    }

    // ── core reconciliation ──────────────────────────────────────────────────

    internal async Task<(int Created, int Updated, int Removed, DateTimeOffset SyncedAt)> SyncAccountInternalAsync(
        long userId,
        Guid userPublicId,
        bool refreshCalendarList,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var windowStartUtc = now.Subtract(SyncLookback);
        var horizonDays = Math.Clamp(options.Value.SyncHorizonDays, 1, 90);
        var windowEndUtc = now.AddDays(horizonDays);

        ConnectionRow conn;
        string userTimezone;
        string accessToken;
        List<CalendarSelectionRow> selectedCalendars;

        await using (var connection = await db.OpenAsync(ct))
        {
            conn = await connection.QuerySingleOrDefaultAsync<ConnectionRow>(new CommandDefinition(
                ConnectionSelectSql + " WHERE user_id = @UserId",
                new { UserId = userId }, cancellationToken: ct))
                ?? throw AppException.NotFound(
                    ErrorCodes.GoogleCalendarNotConnected,
                    "Google Calendar is not connected to this account.");

            userTimezone = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT timezone FROM users WHERE id = @UserId",
                new { UserId = userId }, cancellationToken: ct)) ?? "Etc/UTC";

            accessToken = await EnsureValidAccessTokenAsync(connection, conn, ct);
        }

        if (refreshCalendarList)
        {
            var latestCalendars = await gateway.ListCalendarsAsync(accessToken, ct);
            await db.InTransactionAsync(async (connection, tx) =>
            {
                await UpsertCalendarSelectionsAsync(connection, tx, userId, latestCalendars, ct);
            }, ct);
        }

        await using (var connection = await db.OpenAsync(ct))
        {
            selectedCalendars = (await connection.QueryAsync<CalendarSelectionRow>(new CommandDefinition("""
                SELECT calendar_id AS CalendarId, summary AS Summary, time_zone AS TimeZone,
                       is_primary AS IsPrimary, is_selected AS IsSelected, background_color AS BackgroundColor
                  FROM google_calendar_selections
                 WHERE user_id = @UserId AND is_selected = true
                """, new { UserId = userId }, cancellationToken: ct))).ToList();
        }

        // Backfill calendar background colours once for accounts connected before migration 0020.
        if (!refreshCalendarList && selectedCalendars.Any(static c => string.IsNullOrEmpty(c.BackgroundColor)))
        {
            var latestCalendars = await gateway.ListCalendarsAsync(accessToken, ct);
            await db.InTransactionAsync(async (connection, tx) =>
            {
                await UpsertCalendarSelectionsAsync(connection, tx, userId, latestCalendars, ct);
            }, ct);

            await using var connection = await db.OpenAsync(ct);
            selectedCalendars = (await connection.QueryAsync<CalendarSelectionRow>(new CommandDefinition("""
                SELECT calendar_id AS CalendarId, summary AS Summary, time_zone AS TimeZone,
                       is_primary AS IsPrimary, is_selected AS IsSelected, background_color AS BackgroundColor
                  FROM google_calendar_selections
                 WHERE user_id = @UserId AND is_selected = true
                """, new { UserId = userId }, cancellationToken: ct))).ToList();
        }

        var fetchedByCalendar = new Dictionary<string, IReadOnlyList<ResolvedGoogleCalendarTrigger>>(StringComparer.Ordinal);
        foreach (var cal in selectedCalendars)
        {
            var page = await gateway.ListEventsAsync(accessToken, cal.CalendarId, windowStartUtc, windowEndUtc, ct);
            var triggers = GoogleCalendarReminderMapper.ResolveCalendarPageTriggers(
                page,
                cal.TimeZone,
                cal.BackgroundColor,
                userTimezone,
                recurrence,
                windowStartUtc,
                windowEndUtc);

            fetchedByCalendar[cal.CalendarId] = triggers;
        }

        var realtimeEvents = new List<ReminderChangedEvent>();
        var dueEvents = new List<ReminderDueEvent>();
        var created = 0;
        var updated = 0;
        var removed = 0;

        await db.InTransactionAsync(async (connection, tx) =>
        {
            var dek = await reminders.LoadDataKeyAsync(connection, tx, userId, create: true, ct)
                ?? throw new InvalidOperationException("Failed to load user data key.");

            try
            {
                var existingRows = (await connection.QueryAsync<SyncedEventJoinedRow>(new CommandDefinition("""
                    SELECT s.id AS SyncId, s.calendar_id AS CalendarId, s.google_event_id AS GoogleEventId,
                           s.minutes_before AS MinutesBefore, s.event_start_utc AS EventStartUtc,
                           s.event_etag AS EventETag, s.event_html_link AS EventHtmlLink,
                           s.event_color AS EventColor, s.reminder_id AS ReminderId,
                           r.public_id AS ReminderPublicId, r.body_ciphertext AS BodyCiphertext,
                           r.due_at_utc AS DueAtUtc, r.due_local_time AS DueLocalTime,
                           r.timezone AS Timezone, r.rrule AS Rrule, r.recurrence_until AS RecurrenceUntil,
                           r.is_completed AS IsCompleted, r.completed_at AS CompletedAt, r.notified_at AS NotifiedAt,
                           r.created_at AS CreatedAt, r.updated_at AS UpdatedAt, r.deleted_at AS DeletedAt
                      FROM google_calendar_synced_events s
                      JOIN reminders r ON r.id = s.reminder_id
                     WHERE s.user_id = @UserId
                       AND ((s.event_start_utc >= @WindowStart AND s.event_start_utc <= @WindowEnd)
                            OR r.rrule IS NOT NULL)
                    """,
                    new { UserId = userId, WindowStart = windowStartUtc, WindowEnd = windowEndUtc },
                    tx, cancellationToken: ct))).ToList();

                var existingMap = existingRows.ToDictionary(
                    static row => (row.CalendarId, row.GoogleEventId, row.MinutesBefore));

                var seenKeys = new HashSet<(string CalendarId, string GoogleEventId, int MinutesBefore)>();

                foreach (var (calendarId, triggers) in fetchedByCalendar)
                {
                    foreach (var trigger in triggers)
                    {
                        var key = (calendarId, trigger.GoogleEventId, trigger.MinutesBefore);
                        seenKeys.Add(key);

                        if (existingMap.TryGetValue(key, out var existing))
                        {
                            // Respect a user's manual deletion, completion, or ended recurring series.
                            var seriesManuallyEnded = existing.Rrule is not null && existing.IsCompleted &&
                                                      existing.RecurrenceUntil is { } eu && eu <= now;
                            if (existing.DeletedAt is not null || (existing.IsCompleted && existing.Rrule is null) || seriesManuallyEnded)
                            {
                                continue;
                            }

                            var currentBody = TryDecrypt(dek, existing.BodyCiphertext, ReminderService.AssociatedData(userId));
                            var dueChanged = existing.DueAtUtc != trigger.DueAtUtc;
                            var bodyChanged = !string.Equals(currentBody, trigger.Body, StringComparison.Ordinal);
                            var tzChanged = !string.Equals(existing.Timezone, trigger.Timezone, StringComparison.Ordinal);
                            var rruleChanged = !string.Equals(existing.Rrule, trigger.Rrule, StringComparison.Ordinal);
                            var untilChanged = existing.RecurrenceUntil != trigger.RecurrenceUntil;
                            var startChanged = existing.EventStartUtc != trigger.EventStartUtc;
                            var linkChanged = !string.Equals(existing.EventHtmlLink, trigger.HtmlLink, StringComparison.Ordinal);
                            var colorChanged = !string.Equals(existing.EventColor, trigger.ColorHex, StringComparison.Ordinal);

                            var overridesChanged = false;
                            if (trigger.Rrule is not null && trigger.OccurrenceOverrides is { Count: > 0 } && !dueChanged && !rruleChanged)
                            {
                                overridesChanged = await ApplyGoogleOccurrenceOverridesAsync(
                                    connection, tx, dek, userId, existing.ReminderId, trigger.OccurrenceOverrides, ct);
                            }

                            if (!dueChanged && !bodyChanged && !tzChanged && !rruleChanged && !untilChanged &&
                                !startChanged && !linkChanged && !colorChanged && !overridesChanged &&
                                string.Equals(existing.EventETag, trigger.ETag, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            ReminderResponse? changedResponse = null;
                            if (dueChanged || bodyChanged || tzChanged || rruleChanged || untilChanged)
                            {
                                var updatedRow = await connection.QuerySingleAsync<ReminderService.ReminderRow>(
                                    new CommandDefinition($"""
                                        UPDATE reminders
                                           SET body_ciphertext = @Body,
                                               body_dek_id = @DekId,
                                               due_at_utc = @DueAt,
                                               due_local_time = @LocalTime,
                                               timezone = @Timezone,
                                               rrule = @Rrule,
                                               recurrence_until = @Until,
                                               notified_at = CASE WHEN @DueChanged THEN NULL ELSE notified_at END,
                                               updated_at = @Now
                                         WHERE id = @Id
                                        RETURNING {ReminderService.ReturningColumnsSql}
                                        """,
                                        new
                                        {
                                            Id = existing.ReminderId,
                                            Body = envelope.Encrypt(dek, trigger.Body, ReminderService.AssociatedData(userId)),
                                            DekId = envelope.CurrentKekId,
                                            DueAt = trigger.DueAtUtc,
                                            LocalTime = trigger.DueLocalTime,
                                            trigger.Timezone,
                                            trigger.Rrule,
                                            Until = trigger.RecurrenceUntil,
                                            DueChanged = dueChanged,
                                            Now = now,
                                        }, tx, cancellationToken: ct));

                                if (dueChanged || rruleChanged || untilChanged)
                                {
                                    await connection.ExecuteAsync(new CommandDefinition("""
                                        DELETE FROM reminder_occurrences
                                         WHERE reminder_id = @Id AND status = 'pending' AND occurs_at_utc > @Now
                                        """, new { Id = existing.ReminderId, Now = now }, tx, cancellationToken: ct));

                                    if (updatedRow.Rrule is not null)
                                    {
                                        await reminders.MaterialiseOccurrencesAsync(connection, tx, updatedRow, ct);
                                        if (trigger.OccurrenceOverrides is { Count: > 0 })
                                        {
                                            await ApplyGoogleOccurrenceOverridesAsync(
                                                connection, tx, dek, userId, updatedRow.Id, trigger.OccurrenceOverrides, ct);
                                        }
                                    }
                                }

                                changedResponse = ToReminderResponse(updatedRow, trigger.Body, trigger.HtmlLink, trigger.ColorHex, trigger.MinutesBefore);
                            }
                            else if (linkChanged || colorChanged || overridesChanged)
                            {
                                await connection.ExecuteAsync(new CommandDefinition(
                                    "UPDATE reminders SET updated_at = @Now WHERE id = @Id",
                                    new { Now = now, Id = existing.ReminderId }, tx, cancellationToken: ct));

                                var currentRow = new ReminderService.ReminderRow
                                {
                                    Id = existing.ReminderId,
                                    PublicId = existing.ReminderPublicId,
                                    UserId = userId,
                                    DueAtUtc = existing.DueAtUtc,
                                    DueLocalTime = existing.DueLocalTime,
                                    Timezone = existing.Timezone,
                                    Rrule = existing.Rrule,
                                    RecurrenceUntil = existing.RecurrenceUntil,
                                    IsCompleted = existing.IsCompleted,
                                    CompletedAt = existing.CompletedAt,
                                    CreatedAt = existing.CreatedAt,
                                    UpdatedAt = now,
                                };
                                changedResponse = ToReminderResponse(currentRow, currentBody ?? trigger.Body, trigger.HtmlLink, trigger.ColorHex, trigger.MinutesBefore);
                            }

                            if (changedResponse is not null)
                            {
                                realtimeEvents.Add(new ReminderChangedEvent("updated", changedResponse, changedResponse.Id));
                                updated++;
                            }

                            await connection.ExecuteAsync(new CommandDefinition("""
                                UPDATE google_calendar_synced_events
                                   SET event_start_utc = @EventStartUtc,
                                       event_etag = @ETag,
                                       event_html_link = @HtmlLink,
                                       event_color = @ColorHex,
                                       synced_at = @Now
                                 WHERE id = @SyncId
                                """,
                                new
                                {
                                    existing.SyncId,
                                    trigger.EventStartUtc,
                                    ETag = Truncate(trigger.ETag, 255),
                                    HtmlLink = TruncateOrNull(trigger.HtmlLink, 1024),
                                    ColorHex = TruncateOrNull(trigger.ColorHex, 16),
                                    Now = now,
                                }, tx, cancellationToken: ct));
                        }
                        else
                        {
                            // Skip creating brand-new one-off reminders or already-ended series past the grace window.
                            if (trigger.Rrule is null && trigger.DueAtUtc < now.Subtract(ImmediateDueGrace))
                            {
                                continue;
                            }

                            if (trigger.Rrule is not null &&
                                trigger.RecurrenceUntil is { } untilBound &&
                                untilBound < now.Subtract(ImmediateDueGrace))
                            {
                                continue;
                            }

                            var insertedRow = await connection.QuerySingleAsync<ReminderService.ReminderRow>(
                                new CommandDefinition($"""
                                    INSERT INTO reminders
                                        (user_id, body_ciphertext, body_dek_id, due_at_utc, due_local_time, timezone, rrule, recurrence_until)
                                    VALUES
                                        (@UserId, @Body, @DekId, @DueAt, @LocalTime, @Timezone, @Rrule, @Until)
                                    RETURNING {ReminderService.ReturningColumnsSql}
                                    """,
                                    new
                                    {
                                        UserId = userId,
                                        Body = envelope.Encrypt(dek, trigger.Body, ReminderService.AssociatedData(userId)),
                                        DekId = envelope.CurrentKekId,
                                        DueAt = trigger.DueAtUtc,
                                        LocalTime = trigger.DueLocalTime,
                                        trigger.Timezone,
                                        trigger.Rrule,
                                        Until = trigger.RecurrenceUntil,
                                    }, tx, cancellationToken: ct));

                            if (insertedRow.Rrule is not null)
                            {
                                await reminders.MaterialiseOccurrencesAsync(connection, tx, insertedRow, ct);
                                if (trigger.OccurrenceOverrides is { Count: > 0 })
                                {
                                    await ApplyGoogleOccurrenceOverridesAsync(
                                        connection, tx, dek, userId, insertedRow.Id, trigger.OccurrenceOverrides, ct);
                                }
                            }

                            await connection.ExecuteAsync(new CommandDefinition("""
                                INSERT INTO google_calendar_synced_events
                                    (user_id, calendar_id, google_event_id, minutes_before,
                                     event_start_utc, event_etag, event_html_link, event_color, reminder_id, synced_at)
                                VALUES
                                    (@UserId, @CalendarId, @GoogleEventId, @MinutesBefore,
                                     @EventStartUtc, @ETag, @HtmlLink, @ColorHex, @ReminderId, @Now)
                                """,
                                new
                                {
                                    UserId = userId,
                                    CalendarId = Truncate(calendarId, 255),
                                    GoogleEventId = Truncate(trigger.GoogleEventId, 512),
                                    trigger.MinutesBefore,
                                    trigger.EventStartUtc,
                                    ETag = Truncate(trigger.ETag, 255),
                                    HtmlLink = TruncateOrNull(trigger.HtmlLink, 1024),
                                    ColorHex = TruncateOrNull(trigger.ColorHex, 16),
                                    ReminderId = insertedRow.Id,
                                    Now = now,
                                }, tx, cancellationToken: ct));

                            var resp = ToReminderResponse(insertedRow, trigger.Body, trigger.HtmlLink, trigger.ColorHex, trigger.MinutesBefore);
                            realtimeEvents.Add(new ReminderChangedEvent("created", resp, resp.Id));
                            created++;

                            if (trigger.Rrule is null)
                            {
                                // If the one-off reminder trigger is already due (within grace window), deliver immediately.
                                if (trigger.DueAtUtc <= now)
                                {
                                    await connection.ExecuteAsync(new CommandDefinition(
                                        "UPDATE reminders SET notified_at = @Now WHERE id = @Id AND notified_at IS NULL",
                                        new { Now = now, insertedRow.Id }, tx, cancellationToken: ct));

                                    dueEvents.Add(new ReminderDueEvent(
                                        resp.Id, trigger.Body, trigger.DueAtUtc, null,
                                        "google_calendar", trigger.HtmlLink, trigger.ColorHex));
                                }
                            }
                            else
                            {
                                var graceStart = now.Subtract(ImmediateDueGrace);
                                var dueFrom = graceStart > trigger.DueAtUtc ? graceStart : trigger.DueAtUtc;
                                var immediateOccurrences = recurrence.Expand(
                                    trigger.Rrule, trigger.DueAtUtc, trigger.Timezone, dueFrom, now, trigger.RecurrenceUntil);
                                var skippedMinutes = trigger.OccurrenceOverrides?
                                    .Where(static o => o.IsSkipped)
                                    .Select(static o => o.OccursAtUtc.ToUniversalTime().ToUnixTimeSeconds() / 60)
                                    .ToHashSet() ?? [];

                                foreach (var occUtc in immediateOccurrences)
                                {
                                    if (skippedMinutes.Contains(occUtc.ToUniversalTime().ToUnixTimeSeconds() / 60))
                                    {
                                        continue;
                                    }

                                    await connection.ExecuteAsync(new CommandDefinition("""
                                        INSERT INTO reminder_occurrences (reminder_id, occurs_at_utc, status, notified_at)
                                        VALUES (@ReminderId, @OccursAt, 'notified', @Now)
                                        ON CONFLICT (reminder_id, occurs_at_utc) DO UPDATE SET
                                            status = CASE WHEN reminder_occurrences.status = 'pending' THEN 'notified' ELSE reminder_occurrences.status END,
                                            notified_at = COALESCE(reminder_occurrences.notified_at, EXCLUDED.notified_at)
                                        """,
                                        new { ReminderId = insertedRow.Id, OccursAt = occUtc.ToUniversalTime(), Now = now },
                                        tx, cancellationToken: ct));

                                    dueEvents.Add(new ReminderDueEvent(
                                        resp.Id, trigger.Body, occUtc.ToUniversalTime(), null,
                                        "google_calendar", trigger.HtmlLink, trigger.ColorHex));
                                }
                            }
                        }
                    }
                }

                // Soft-delete or end future uncompleted reminders whose Google event or offset disappeared.
                foreach (var existing in existingRows)
                {
                    var key = (existing.CalendarId, existing.GoogleEventId, existing.MinutesBefore);
                    if (seenKeys.Contains(key))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(existing.Rrule))
                    {
                        // Do not drop recurring series whose next occurrence falls outside the current sync window.
                        var expectedInWindow = recurrence.Expand(
                            existing.Rrule, existing.DueAtUtc, existing.Timezone,
                            windowStartUtc, windowEndUtc, existing.RecurrenceUntil);
                        if (expectedInWindow.Count == 0)
                        {
                            continue;
                        }

                        if (existing.DeletedAt is null && !existing.IsCompleted)
                        {
                            if (existing.DueAtUtc < now)
                            {
                                await connection.ExecuteAsync(new CommandDefinition("""
                                    DELETE FROM reminder_occurrences WHERE reminder_id = @Id AND occurs_at_utc >= @Now
                                    """, new { Id = existing.ReminderId, Now = now }, tx, cancellationToken: ct));

                                var endedRow = await connection.QuerySingleAsync<ReminderService.ReminderRow>(
                                    new CommandDefinition($"""
                                        UPDATE reminders
                                           SET recurrence_until = @Now,
                                               is_completed = true,
                                               completed_at = COALESCE(completed_at, @Now),
                                               updated_at = @Now
                                         WHERE id = @Id
                                        RETURNING {ReminderService.ReturningColumnsSql}
                                        """, new { Id = existing.ReminderId, Now = now }, tx, cancellationToken: ct));

                                var body = TryDecrypt(dek, endedRow.BodyCiphertext, ReminderService.AssociatedData(userId)) ?? "(No title)";
                                var resp = ToReminderResponse(endedRow, body, existing.EventHtmlLink, existing.EventColor, existing.MinutesBefore);
                                realtimeEvents.Add(new ReminderChangedEvent("updated", resp, resp.Id));
                                removed++;
                            }
                            else
                            {
                                await connection.ExecuteAsync(new CommandDefinition(
                                    "UPDATE reminders SET deleted_at = @Now, updated_at = @Now WHERE id = @Id",
                                    new { Now = now, Id = existing.ReminderId }, tx, cancellationToken: ct));

                                realtimeEvents.Add(new ReminderChangedEvent("deleted", null, existing.ReminderPublicId.ToString()));
                                removed++;
                            }
                        }

                        await connection.ExecuteAsync(new CommandDefinition(
                            "DELETE FROM google_calendar_synced_events WHERE id = @SyncId",
                            new { existing.SyncId }, tx, cancellationToken: ct));
                        continue;
                    }

                    if (existing.DeletedAt is null && !existing.IsCompleted && existing.NotifiedAt is null)
                    {
                        await connection.ExecuteAsync(new CommandDefinition(
                            "UPDATE reminders SET deleted_at = @Now, updated_at = @Now WHERE id = @Id",
                            new { Now = now, Id = existing.ReminderId }, tx, cancellationToken: ct));

                        realtimeEvents.Add(new ReminderChangedEvent("deleted", null, existing.ReminderPublicId.ToString()));
                        removed++;
                    }

                    await connection.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM google_calendar_synced_events WHERE id = @SyncId",
                        new { existing.SyncId }, tx, cancellationToken: ct));
                }

                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE google_calendar_connections
                       SET last_synced_at = @Now,
                           last_sync_error = NULL,
                           updated_at = @Now
                     WHERE user_id = @UserId
                    """, new { Now = now, UserId = userId }, tx, cancellationToken: ct));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }, ct);

        foreach (var evt in realtimeEvents)
        {
            await realtime.ReminderChangedAsync(userPublicId, evt, ct);
        }

        foreach (var due in dueEvents)
        {
            await realtime.ReminderDueAsync(userPublicId, due, ct);
        }

        return (created, updated, removed, now);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private async Task<string> EnsureValidAccessTokenAsync(
        NpgsqlConnection connection, ConnectionRow conn, CancellationToken ct)
    {
        var dek = await reminders.LoadDataKeyAsync(connection, null, conn.UserId, create: false, ct)
            ?? throw new GoogleTokenRevokedException("User data key is unavailable. Reconnect Google Calendar.");

        try
        {
            if (conn.AccessTokenCiphertext is { Length: >= 29 } &&
                conn.AccessTokenExpiresAt is { } expiresAt &&
                expiresAt > clock.UtcNow.Add(AccessTokenExpiryBuffer))
            {
                var cachedAccess = TryDecrypt(dek, conn.AccessTokenCiphertext, AccessAssociatedData(conn.UserId));
                if (!string.IsNullOrWhiteSpace(cachedAccess))
                {
                    return cachedAccess;
                }
            }

            var refreshToken = TryDecrypt(dek, conn.RefreshTokenCiphertext, RefreshAssociatedData(conn.UserId))
                ?? throw new GoogleTokenRevokedException("Stored Google Calendar credentials could not be decrypted. Reconnect your Google account.");

            var refreshed = await gateway.RefreshAccessTokenAsync(refreshToken, ct);
            var newAccessCipher = envelope.Encrypt(dek, refreshed.AccessToken, AccessAssociatedData(conn.UserId));
            var newAccessExpires = clock.UtcNow.AddSeconds(refreshed.ExpiresInSeconds);
            var newRefreshCipher = !string.IsNullOrWhiteSpace(refreshed.RefreshToken)
                ? envelope.Encrypt(dek, refreshed.RefreshToken, RefreshAssociatedData(conn.UserId))
                : null;

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE google_calendar_connections
                   SET access_token_ciphertext = @AccessCipher,
                       access_token_expires_at = @AccessExpires,
                       refresh_token_ciphertext = COALESCE(@RefreshCipher, refresh_token_ciphertext),
                       updated_at = @Now
                 WHERE user_id = @UserId
                """,
                new
                {
                    AccessCipher = newAccessCipher,
                    AccessExpires = newAccessExpires,
                    RefreshCipher = newRefreshCipher,
                    Now = clock.UtcNow,
                    conn.UserId,
                }, cancellationToken: ct));

            return refreshed.AccessToken;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    private async Task UpsertCalendarSelectionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        long userId,
        IReadOnlyList<GoogleCalendarListItemDto> calendars,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var hasAnyExisting = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM google_calendar_selections WHERE user_id = @UserId)",
            new { UserId = userId }, tx, cancellationToken: ct));

        var liveIds = calendars.Select(static c => Truncate(c.Id, 255)).ToArray();

        foreach (var cal in calendars)
        {
            var defaultSelected = !hasAnyExisting && (cal.IsPrimary || calendars.Count == 1);
            var bgColor = GoogleCalendarReminderMapper.ResolveCalendarColorHex(cal.ColorId, cal.BackgroundColor);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO google_calendar_selections
                    (user_id, calendar_id, summary, time_zone, is_primary, is_selected, background_color, updated_at)
                VALUES
                    (@UserId, @CalendarId, @Summary, @TimeZone, @IsPrimary, @IsSelected, @BackgroundColor, @Now)
                ON CONFLICT (user_id, calendar_id) DO UPDATE SET
                    summary = EXCLUDED.summary,
                    time_zone = EXCLUDED.time_zone,
                    is_primary = EXCLUDED.is_primary,
                    background_color = COALESCE(EXCLUDED.background_color, google_calendar_selections.background_color),
                    updated_at = EXCLUDED.updated_at
                """,
                new
                {
                    UserId = userId,
                    CalendarId = Truncate(cal.Id, 255),
                    Summary = Truncate(cal.Summary, 255),
                    TimeZone = cal.TimeZone is null ? null : Truncate(cal.TimeZone, 64),
                    cal.IsPrimary,
                    IsSelected = defaultSelected,
                    BackgroundColor = bgColor,
                    Now = now,
                }, tx, cancellationToken: ct));
        }

        if (liveIds.Length > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM google_calendar_selections
                 WHERE user_id = @UserId AND NOT (calendar_id = ANY(@LiveIds))
                """, new { UserId = userId, LiveIds = liveIds }, tx, cancellationToken: ct));
        }

        // Ensure at least the primary (or first) calendar is selected if none are currently selected.
        var anySelected = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM google_calendar_selections WHERE user_id = @UserId AND is_selected = true)",
            new { UserId = userId }, tx, cancellationToken: ct));

        if (!anySelected && calendars.Count > 0)
        {
            var fallback = calendars.FirstOrDefault(static c => c.IsPrimary) ?? calendars[0];
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE google_calendar_selections
                   SET is_selected = true, updated_at = @Now
                 WHERE user_id = @UserId AND calendar_id = @CalendarId
                """, new { Now = now, UserId = userId, CalendarId = Truncate(fallback.Id, 255) }, tx, cancellationToken: ct));
        }
    }

    private async Task RemoveFutureRemindersForCalendarsAsync(
        long userId, Guid userPublicId, IReadOnlyList<string> calendarIds, CancellationToken ct)
    {
        var deletedPublicIds = await db.InTransactionAsync(async (connection, tx) =>
        {
            var ids = (await connection.QueryAsync<Guid>(new CommandDefinition("""
                UPDATE reminders r
                   SET deleted_at = @Now, updated_at = @Now
                  FROM google_calendar_synced_events s
                 WHERE s.reminder_id = r.id
                   AND s.user_id = @UserId
                   AND s.calendar_id = ANY(@CalendarIds)
                   AND r.deleted_at IS NULL
                   AND r.is_completed = false
                   AND r.notified_at IS NULL
                RETURNING r.public_id
                """, new { Now = clock.UtcNow, UserId = userId, CalendarIds = calendarIds.ToArray() },
                tx, cancellationToken: ct))).ToList();

            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM google_calendar_synced_events
                 WHERE user_id = @UserId AND calendar_id = ANY(@CalendarIds)
                """, new { UserId = userId, CalendarIds = calendarIds.ToArray() }, tx, cancellationToken: ct));

            return ids;
        }, ct);

        foreach (var publicId in deletedPublicIds)
        {
            await realtime.ReminderChangedAsync(
                userPublicId,
                new ReminderChangedEvent("deleted", null, publicId.ToString()),
                ct);
        }
    }

    private async Task<GoogleCalendarStatusResponse> LoadStatusAsync(long userId, CancellationToken ct)
    {
        var isConfigured = options.Value.IsConfigured;
        await using var connection = await db.OpenAsync(ct);

        var conn = await connection.QuerySingleOrDefaultAsync<ConnectionRow>(new CommandDefinition(
            ConnectionSelectSql + " WHERE user_id = @UserId",
            new { UserId = userId }, cancellationToken: ct));

        if (conn is null)
        {
            return new GoogleCalendarStatusResponse(
                IsConfigured: isConfigured,
                IsConnected: false,
                GoogleEmail: null,
                SyncEnabled: false,
                ConnectedAt: null,
                LastSyncedAt: null,
                LastSyncError: null,
                ImportedReminderCount: 0,
                Calendars: []);
        }

        var calendars = (await connection.QueryAsync<CalendarSelectionRow>(new CommandDefinition("""
            SELECT calendar_id AS CalendarId, summary AS Summary, time_zone AS TimeZone,
                   is_primary AS IsPrimary, is_selected AS IsSelected, background_color AS BackgroundColor
              FROM google_calendar_selections
             WHERE user_id = @UserId
             ORDER BY is_primary DESC, summary ASC
            """, new { UserId = userId }, cancellationToken: ct)))
            .Select(static c => new GoogleCalendarItemResponse(
                c.CalendarId, c.Summary, c.TimeZone, c.IsPrimary, c.IsSelected,
                GoogleCalendarReminderMapper.ResolveCalendarColorHex(null, c.BackgroundColor)))
            .ToList();

        var importedCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
              FROM google_calendar_synced_events s
              JOIN reminders r ON r.id = s.reminder_id
             WHERE s.user_id = @UserId
               AND r.deleted_at IS NULL
               AND r.is_completed = false
            """, new { UserId = userId }, cancellationToken: ct));

        return new GoogleCalendarStatusResponse(
            IsConfigured: isConfigured,
            IsConnected: true,
            GoogleEmail: conn.GoogleEmail,
            SyncEnabled: conn.SyncEnabled,
            ConnectedAt: conn.ConnectedAt,
            LastSyncedAt: conn.LastSyncedAt,
            LastSyncError: conn.LastSyncError,
            ImportedReminderCount: importedCount,
            Calendars: calendars);
    }

    private async Task MarkRevokedAsync(long userId, string error, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE google_calendar_connections
               SET sync_enabled = false,
                   last_sync_error = @Error,
                   updated_at = @Now
             WHERE user_id = @UserId
            """, new { Error = Truncate(error, 500), Now = clock.UtcNow, UserId = userId }, cancellationToken: ct));
    }

    private async Task RecordSyncErrorAsync(long userId, string error, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE google_calendar_connections
               SET last_sync_error = @Error,
                   updated_at = @Now
             WHERE user_id = @UserId
            """, new { Error = Truncate(error, 500), Now = clock.UtcNow, UserId = userId }, cancellationToken: ct));
    }

    private string? TryDecrypt(byte[] dek, byte[] ciphertext, string aad)
    {
        try
        {
            return envelope.Decrypt(dek, ciphertext, aad);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "Could not decrypt Google Calendar field");
            return null;
        }
    }

    private async Task<bool> ApplyGoogleOccurrenceOverridesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        byte[] dek,
        long userId,
        long reminderId,
        IReadOnlyList<GoogleCalendarOccurrenceOverride> overrides,
        CancellationToken ct)
    {
        var changed = false;
        foreach (var ov in overrides)
        {
            var occursAt = ov.OccursAtUtc.ToUniversalTime();
            var existing = await connection.QuerySingleOrDefaultAsync<(string Status, byte[]? CustomBodyCiphertext)?>(
                new CommandDefinition("""
                    SELECT status, custom_body_ciphertext
                      FROM reminder_occurrences
                     WHERE reminder_id = @ReminderId AND occurs_at_utc = @OccursAt
                    """, new { ReminderId = reminderId, OccursAt = occursAt }, tx, cancellationToken: ct));

            // Never overwrite an occurrence the user already completed in PCConnect.
            if (existing is { Status: var st } && string.Equals(st, "completed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ov.IsSkipped)
            {
                if (existing is { Status: var es } && string.Equals(es, "skipped", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO reminder_occurrences (reminder_id, occurs_at_utc, status)
                    VALUES (@ReminderId, @OccursAt, 'skipped')
                    ON CONFLICT (reminder_id, occurs_at_utc)
                    DO UPDATE SET status = 'skipped'
                    WHERE reminder_occurrences.status != 'completed'
                    """, new { ReminderId = reminderId, OccursAt = occursAt }, tx, cancellationToken: ct));
                changed = true;
            }
            else if (!string.IsNullOrWhiteSpace(ov.CustomBody))
            {
                var currentCustom = existing?.CustomBodyCiphertext is { Length: > 0 } bytes
                    ? TryDecrypt(dek, bytes, ReminderService.AssociatedData(userId))
                    : null;
                if (string.Equals(currentCustom, ov.CustomBody, StringComparison.Ordinal))
                {
                    continue;
                }

                var cipher = envelope.Encrypt(dek, ov.CustomBody, ReminderService.AssociatedData(userId));
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO reminder_occurrences (reminder_id, occurs_at_utc, status, custom_body_ciphertext)
                    VALUES (@ReminderId, @OccursAt, 'pending', @Cipher)
                    ON CONFLICT (reminder_id, occurs_at_utc)
                    DO UPDATE SET custom_body_ciphertext = EXCLUDED.custom_body_ciphertext
                    """, new { ReminderId = reminderId, OccursAt = occursAt, Cipher = cipher }, tx, cancellationToken: ct));
                changed = true;
            }
        }

        return changed;
    }

    private static ReminderResponse ToReminderResponse(
        ReminderService.ReminderRow row,
        string body,
        string? htmlLink = null,
        string? colorHex = null,
        int? eventOffsetMinutes = null) =>
        new(
            row.PublicId.ToString(),
            body,
            row.DueAtUtc,
            row.DueLocalTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            row.Timezone,
            row.Rrule,
            row.RecurrenceUntil,
            row.IsCompleted,
            row.CompletedAt,
            row.CreatedAt,
            row.UpdatedAt,
            null,
            "google_calendar",
            htmlLink,
            colorHex ?? GoogleCalendarReminderMapper.DefaultGoogleCalendarColorHex,
            eventOffsetMinutes);

    private static string? TruncateOrNull(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Truncate(value.Trim(), maxLength);

    private static string NormalizeClientKind(string? clientKind) =>
        clientKind?.Trim().ToLowerInvariant() switch
        {
            "mobile" => "mobile",
            "desktop" or "desktop_agent" => "desktop",
            _ => "web",
        };

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Truncate(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= maxLength ? value : value[..maxLength]);

    private static string AppendQuery(string baseUrl, string k1, string v1, string? k2 = null, string? v2 = null)
    {
        var sep = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var url = $"{baseUrl}{sep}{Uri.EscapeDataString(k1)}={Uri.EscapeDataString(v1)}";
        if (k2 is not null && v2 is not null)
        {
            url += $"&{Uri.EscapeDataString(k2)}={Uri.EscapeDataString(v2)}";
        }

        return url;
    }

    private static GoogleCalendarCallbackResult RenderCompletionPage(
        int statusCode, string title, string message, bool isSuccess)
    {
        var accent = isSuccess ? "#15803D" : "#B91C1C";
        var accentBg = isSuccess ? "#DCFCE7" : "#FEE2E2";
        var symbol = isSuccess ? "&#10003;" : "!";

        var safeTitle = WebUtility.HtmlEncode(title);
        var safeMessage = WebUtility.HtmlEncode(message);

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{safeTitle}} - PCConnect</title>
              <style>
                body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif; background: #0B1120; color: #F1F5F9; display: flex; align-items: center; justify-content: center; min-height: 100vh; padding: 20px; box-sizing: border-box; }
                .card { background: #121A2B; border: 1px solid #263449; border-radius: 18px; padding: 32px 28px; max-width: 420px; width: 100%; text-align: center; }
                .badge { width: 52px; height: 52px; border-radius: 999px; background: {{accentBg}}; color: {{accent}}; display: inline-flex; align-items: center; justify-content: center; font-size: 26px; font-weight: 700; margin-bottom: 18px; }
                h1 { margin: 0 0 10px; font-size: 22px; font-weight: 600; }
                p { margin: 0; color: #B4C2D4; font-size: 15px; line-height: 1.5; }
              </style>
            </head>
            <body>
              <div class="card">
                <div class="badge">{{symbol}}</div>
                <h1>{{safeTitle}}</h1>
                <!--email_off--><p>{{safeMessage}}</p><!--/email_off-->
              </div>
            </body>
            </html>
            """;

        return GoogleCalendarCallbackResult.Html(statusCode, html);
    }

    private const int StatusCodes_OK = 200;
    private const int StatusCodes_BadRequest = 400;
    private const int StatusCodes_BadGateway = 502;

    private const string ConnectionSelectSql = """
        SELECT user_id AS UserId,
               google_email AS GoogleEmail,
               refresh_token_ciphertext AS RefreshTokenCiphertext,
               access_token_ciphertext AS AccessTokenCiphertext,
               access_token_expires_at AS AccessTokenExpiresAt,
               sync_enabled AS SyncEnabled,
               last_synced_at AS LastSyncedAt,
               last_sync_error AS LastSyncError,
               connected_at AS ConnectedAt
          FROM google_calendar_connections
        """;

    private sealed record PendingOAuthState(
        long UserId,
        Guid UserPublicId,
        string ClientKind,
        string CodeVerifier,
        string RedirectUri,
        string WebAccountUrl);

    private sealed record ConnectionRow
    {
        public long UserId { get; init; }
        public string GoogleEmail { get; init; } = string.Empty;
        public byte[] RefreshTokenCiphertext { get; init; } = [];
        public byte[]? AccessTokenCiphertext { get; init; }
        public DateTimeOffset? AccessTokenExpiresAt { get; init; }
        public bool SyncEnabled { get; init; }
        public DateTimeOffset? LastSyncedAt { get; init; }
        public string? LastSyncError { get; init; }
        public DateTimeOffset ConnectedAt { get; init; }
    }

    private sealed record CalendarSelectionRow
    {
        public string CalendarId { get; init; } = string.Empty;
        public string Summary { get; init; } = string.Empty;
        public string? TimeZone { get; init; }
        public bool IsPrimary { get; init; }
        public bool IsSelected { get; init; }
        public string? BackgroundColor { get; init; }
    }

    private sealed record SyncedEventJoinedRow
    {
        public long SyncId { get; init; }
        public string CalendarId { get; init; } = string.Empty;
        public string GoogleEventId { get; init; } = string.Empty;
        public int MinutesBefore { get; init; }
        public DateTimeOffset EventStartUtc { get; init; }
        public string? EventETag { get; init; }
        public string? EventHtmlLink { get; init; }
        public string? EventColor { get; init; }
        public long ReminderId { get; init; }
        public Guid ReminderPublicId { get; init; }
        public byte[] BodyCiphertext { get; init; } = [];
        public DateTimeOffset DueAtUtc { get; init; }
        public TimeSpan DueLocalTime { get; init; }
        public string Timezone { get; init; } = "Etc/UTC";
        public string? Rrule { get; init; }
        public DateTimeOffset? RecurrenceUntil { get; init; }
        public bool IsCompleted { get; init; }
        public DateTimeOffset? CompletedAt { get; init; }
        public DateTimeOffset? NotifiedAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public DateTimeOffset? DeletedAt { get; init; }
    }
}
