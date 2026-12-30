using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PCConnect.Core;

namespace PCConnect.Infrastructure.Contexts.Integrations;

public sealed record GoogleOAuthTokenResult(
    string AccessToken,
    string? RefreshToken,
    int ExpiresInSeconds);

public sealed record GoogleCalendarListItemDto(
    string Id,
    string Summary,
    string? TimeZone,
    bool IsPrimary,
    string? BackgroundColor = null,
    string? ColorId = null);

public sealed record GoogleEventReminderDto(
    string Method,
    int Minutes);

public sealed record GoogleCalendarEventDto(
    string Id,
    string? ETag,
    string Status,
    string? Summary,
    string? StartDateTime,
    string? StartDate,
    string? StartTimeZone,
    bool UseDefaultReminders,
    IReadOnlyList<GoogleEventReminderDto> ReminderOverrides,
    string? SelfResponseStatus,
    string? HtmlLink = null,
    string? ColorId = null,
    string? RecurringEventId = null,
    string? OriginalStartDateTime = null,
    string? OriginalStartDate = null,
    string? OriginalStartTimeZone = null,
    IReadOnlyList<string>? Recurrence = null,
    string? EventLabelId = null);

public sealed record GoogleCalendarEventsPageDto(
    IReadOnlyList<GoogleEventReminderDto> DefaultReminders,
    IReadOnlyList<GoogleCalendarEventDto> Events,
    IReadOnlyDictionary<string, GoogleCalendarEventDto>? RecurringMasters = null,
    IReadOnlyDictionary<string, string>? EventLabelColors = null);

public sealed class GoogleTokenRevokedException(string message) : Exception(message);

public interface IGoogleCalendarGateway
{
    Task<GoogleOAuthTokenResult> ExchangeCodeAsync(
        string code, string codeVerifier, string redirectUri, CancellationToken ct = default);

    Task<GoogleOAuthTokenResult> RefreshAccessTokenAsync(
        string refreshToken, CancellationToken ct = default);

    Task RevokeTokenAsync(string token, CancellationToken ct = default);

    Task<string> GetUserEmailAsync(string accessToken, CancellationToken ct = default);

    Task<IReadOnlyList<GoogleCalendarListItemDto>> ListCalendarsAsync(
        string accessToken, CancellationToken ct = default);

    Task<GoogleCalendarEventsPageDto> ListEventsAsync(
        string accessToken,
        string calendarId,
        DateTimeOffset timeMinUtc,
        DateTimeOffset timeMaxUtc,
        CancellationToken ct = default);

    Task<GoogleCalendarEventDto?> GetEventAsync(
        string accessToken,
        string calendarId,
        string eventId,
        CancellationToken ct = default);
}

public sealed class GoogleCalendarHttpGateway(
    HttpClient http,
    IOptions<GoogleCalendarOptions> options,
    ILogger<GoogleCalendarHttpGateway> logger) : IGoogleCalendarGateway
{
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    private const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";
    private const string CalendarListEndpoint = "https://www.googleapis.com/calendar/v3/users/me/calendarList?minAccessRole=reader&maxResults=250";
    private const int MaxEventPages = 4;
    private const int MaxMasterLookups = 25;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public async Task<GoogleOAuthTokenResult> ExchangeCodeAsync(
        string code, string codeVerifier, string redirectUri, CancellationToken ct = default)
    {
        var opts = options.Value;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = opts.ClientId,
            ["client_secret"] = opts.ClientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier,
        });

        using var response = await http.PostAsync(TokenEndpoint, content, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Google OAuth code exchange failed with HTTP {Status}", (int)response.StatusCode);
            throw new AppException(
                ErrorCodes.GoogleCalendarOAuthFailed,
                "Could not complete Google sign-in. Please try connecting again.",
                HttpStatusCode.BadGateway);
        }

        var parsed = JsonSerializer.Deserialize<TokenWireResponse>(raw, JsonOptions)
            ?? throw new AppException(
                ErrorCodes.GoogleCalendarOAuthFailed,
                "Google returned an empty token response.",
                HttpStatusCode.BadGateway);

        if (string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new AppException(
                ErrorCodes.GoogleCalendarOAuthFailed,
                "Google did not return an access token.",
                HttpStatusCode.BadGateway);
        }

        return new GoogleOAuthTokenResult(
            parsed.AccessToken,
            string.IsNullOrWhiteSpace(parsed.RefreshToken) ? null : parsed.RefreshToken,
            parsed.ExpiresIn > 0 ? parsed.ExpiresIn : 3600);
    }

    public async Task<GoogleOAuthTokenResult> RefreshAccessTokenAsync(
        string refreshToken, CancellationToken ct = default)
    {
        var opts = options.Value;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = opts.ClientId,
            ["client_secret"] = opts.ClientSecret,
            ["grant_type"] = "refresh_token",
        });

        using var response = await http.PostAsync(TokenEndpoint, content, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.BadRequest &&
                raw.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                throw new GoogleTokenRevokedException(
                    "Google Calendar access expired or was revoked. Reconnect your Google account.");
            }

            logger.LogWarning("Google OAuth token refresh failed with HTTP {Status}", (int)response.StatusCode);
            throw new AppException(
                ErrorCodes.GoogleCalendarUpstreamFailed,
                "Could not refresh Google Calendar access right now.",
                HttpStatusCode.BadGateway);
        }

        var parsed = JsonSerializer.Deserialize<TokenWireResponse>(raw, JsonOptions);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new AppException(
                ErrorCodes.GoogleCalendarUpstreamFailed,
                "Google returned an invalid token refresh response.",
                HttpStatusCode.BadGateway);
        }

        return new GoogleOAuthTokenResult(
            parsed.AccessToken,
            string.IsNullOrWhiteSpace(parsed.RefreshToken) ? null : parsed.RefreshToken,
            parsed.ExpiresIn > 0 ? parsed.ExpiresIn : 3600);
    }

    public async Task RevokeTokenAsync(string token, CancellationToken ct = default)
    {
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = token,
            });
            using var response = await http.PostAsync(RevokeEndpoint, content, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Best-effort Google token revocation failed");
        }
    }

    public async Task<string> GetUserEmailAsync(string accessToken, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Google userinfo lookup failed with HTTP {Status}", (int)response.StatusCode);
            throw new AppException(
                ErrorCodes.GoogleCalendarOAuthFailed,
                "Could not read your Google account email address.",
                HttpStatusCode.BadGateway);
        }

        var userInfo = await response.Content.ReadFromJsonAsync<UserInfoWireResponse>(JsonOptions, ct);
        if (userInfo is null || string.IsNullOrWhiteSpace(userInfo.Email))
        {
            throw new AppException(
                ErrorCodes.GoogleCalendarOAuthFailed,
                "Google did not return an email address for your account.",
                HttpStatusCode.BadGateway);
        }

        return userInfo.Email.Trim();
    }

    public async Task<IReadOnlyList<GoogleCalendarListItemDto>> ListCalendarsAsync(
        string accessToken, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CalendarListEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new GoogleTokenRevokedException("Google Calendar access token was rejected.");
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Google calendar list failed with HTTP {Status}", (int)response.StatusCode);
            throw new AppException(
                ErrorCodes.GoogleCalendarUpstreamFailed,
                "Could not load your Google calendars right now.",
                HttpStatusCode.BadGateway);
        }

        var list = await response.Content.ReadFromJsonAsync<CalendarListWireResponse>(JsonOptions, ct);
        if (list?.Items is null)
        {
            return [];
        }

        return list.Items
            .Where(static c => !string.IsNullOrWhiteSpace(c.Id))
            .Select(static c => new GoogleCalendarListItemDto(
                c.Id!,
                string.IsNullOrWhiteSpace(c.SummaryOverride)
                    ? (string.IsNullOrWhiteSpace(c.Summary) ? c.Id! : c.Summary!)
                    : c.SummaryOverride!,
                string.IsNullOrWhiteSpace(c.TimeZone) ? null : c.TimeZone,
                c.Primary == true,
                string.IsNullOrWhiteSpace(c.BackgroundColor) ? null : c.BackgroundColor,
                string.IsNullOrWhiteSpace(c.ColorId) ? null : c.ColorId))
            .ToList();
    }

    public async Task<GoogleCalendarEventsPageDto> ListEventsAsync(
        string accessToken,
        string calendarId,
        DateTimeOffset timeMinUtc,
        DateTimeOffset timeMaxUtc,
        CancellationToken ct = default)
    {
        var allEvents = new List<GoogleCalendarEventDto>();
        IReadOnlyList<GoogleEventReminderDto> defaultReminders = [];
        string? pageToken = null;
        var minParam = Uri.EscapeDataString(timeMinUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
        var maxParam = Uri.EscapeDataString(timeMaxUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
        var encodedCalendarId = Uri.EscapeDataString(calendarId);

        for (var page = 0; page < MaxEventPages; page++)
        {
            var url =
                $"https://www.googleapis.com/calendar/v3/calendars/{encodedCalendarId}/events" +
                $"?singleEvents=true&orderBy=startTime&showDeleted=false&maxResults=250" +
                $"&timeMin={minParam}&timeMax={maxParam}";

            if (!string.IsNullOrWhiteSpace(pageToken))
            {
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new GoogleTokenRevokedException("Google Calendar access token was rejected.");
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Google events list failed for a calendar with HTTP {Status}",
                    (int)response.StatusCode);
                throw new AppException(
                    ErrorCodes.GoogleCalendarUpstreamFailed,
                    "Could not fetch events from Google Calendar right now.",
                    HttpStatusCode.BadGateway);
            }

            var payload = await response.Content.ReadFromJsonAsync<EventsListWireResponse>(JsonOptions, ct);
            if (payload is null)
            {
                break;
            }

            if (page == 0 && payload.DefaultReminders is { Count: > 0 })
            {
                defaultReminders = payload.DefaultReminders
                    .Where(static r => r.Method is not null)
                    .Select(static r => new GoogleEventReminderDto(r.Method!, r.Minutes))
                    .ToList();
            }

            if (payload.Items is not null)
            {
                foreach (var item in payload.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Id))
                    {
                        continue;
                    }

                    var selfStatus = item.Attendees?.FirstOrDefault(static a => a.Self == true)?.ResponseStatus;
                    var overrides = item.Reminders?.Overrides?
                        .Where(static r => r.Method is not null)
                        .Select(static r => new GoogleEventReminderDto(r.Method!, r.Minutes))
                        .ToList() ?? [];

                    allEvents.Add(MapEventWire(item));
                }
            }

            if (string.IsNullOrWhiteSpace(payload.NextPageToken))
            {
                break;
            }

            pageToken = payload.NextPageToken;
        }

        IReadOnlyDictionary<string, GoogleCalendarEventDto>? recurringMasters = null;
        var masterIds = allEvents
            .Select(static e => e.RecurringEventId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxMasterLookups)
            .ToList();

        if (masterIds.Count > 0)
        {
            var masters = new System.Collections.Concurrent.ConcurrentDictionary<string, GoogleCalendarEventDto>(StringComparer.Ordinal);
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = masterIds.Select(async masterId =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var master = await GetEventAsync(accessToken, calendarId, masterId, ct);
                    if (master is not null)
                    {
                        masters[masterId] = master;
                    }
                }
                catch (GoogleTokenRevokedException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not fetch recurring Google Calendar master event {EventId}", masterId);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
            if (!masters.IsEmpty)
            {
                recurringMasters = masters;
            }
        }

        IReadOnlyDictionary<string, string>? eventLabelColors = null;
        var hasEventLabels = allEvents.Any(static e => !string.IsNullOrWhiteSpace(e.EventLabelId)) ||
                             (recurringMasters?.Values.Any(static m => !string.IsNullOrWhiteSpace(m.EventLabelId)) ?? false);
        if (hasEventLabels)
        {
            eventLabelColors = await GetEventLabelColorsAsync(accessToken, calendarId, ct);
        }

        return new GoogleCalendarEventsPageDto(defaultReminders, allEvents, recurringMasters, eventLabelColors);
    }

    private async Task<IReadOnlyDictionary<string, string>?> GetEventLabelColorsAsync(
        string accessToken,
        string calendarId,
        CancellationToken ct)
    {
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calendarId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new GoogleTokenRevokedException("Google Calendar access token was rejected.");
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Google calendar metadata fetch for event labels failed with HTTP {Status}",
                    (int)response.StatusCode);
                return null;
            }

            var meta = await response.Content.ReadFromJsonAsync<CalendarMetaWire>(JsonOptions, ct);
            var labels = meta?.LabelProperties?.EventLabels;
            if (labels is null || labels.Count == 0)
            {
                return null;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var label in labels)
            {
                if (!string.IsNullOrWhiteSpace(label.Id) && !string.IsNullOrWhiteSpace(label.BackgroundColor))
                {
                    map[label.Id.Trim()] = label.BackgroundColor.Trim();
                }
            }

            return map.Count > 0 ? map : null;
        }
        catch (GoogleTokenRevokedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not fetch Google Calendar event label colors");
            return null;
        }
    }

    public async Task<GoogleCalendarEventDto?> GetEventAsync(
        string accessToken,
        string calendarId,
        string eventId,
        CancellationToken ct = default)
    {
        var url =
            $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calendarId)}" +
            $"/events/{Uri.EscapeDataString(eventId)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new GoogleTokenRevokedException("Google Calendar access token was rejected.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Google event fetch failed with HTTP {Status}",
                (int)response.StatusCode);
            throw new AppException(
                ErrorCodes.GoogleCalendarUpstreamFailed,
                "Could not fetch event details from Google Calendar right now.",
                HttpStatusCode.BadGateway);
        }

        var item = await response.Content.ReadFromJsonAsync<EventWire>(JsonOptions, ct);
        return item is null || string.IsNullOrWhiteSpace(item.Id) ? null : MapEventWire(item);
    }

    private static GoogleCalendarEventDto MapEventWire(EventWire item)
    {
        var selfStatus = item.Attendees?.FirstOrDefault(static a => a.Self == true)?.ResponseStatus;
        var overrides = item.Reminders?.Overrides?
            .Where(static r => r.Method is not null)
            .Select(static r => new GoogleEventReminderDto(r.Method!, r.Minutes))
            .ToList() ?? [];

        return new GoogleCalendarEventDto(
            item.Id!,
            item.Etag,
            item.Status ?? "confirmed",
            item.Summary,
            item.Start?.DateTime,
            item.Start?.Date,
            item.Start?.TimeZone,
            item.Reminders?.UseDefault ?? true,
            overrides,
            selfStatus,
            item.HtmlLink,
            item.ColorId,
            item.RecurringEventId,
            item.OriginalStartTime?.DateTime,
            item.OriginalStartTime?.Date,
            item.OriginalStartTime?.TimeZone,
            item.Recurrence,
            string.IsNullOrWhiteSpace(item.EventLabelId) ? null : item.EventLabelId.Trim());
    }

    private sealed class TokenWireResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; init; }
    }

    private sealed class UserInfoWireResponse
    {
        [JsonPropertyName("email")]
        public string? Email { get; init; }
    }

    private sealed class CalendarListWireResponse
    {
        [JsonPropertyName("items")]
        public List<CalendarListEntryWire>? Items { get; init; }
    }

    private sealed class CalendarListEntryWire
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("summaryOverride")]
        public string? SummaryOverride { get; init; }

        [JsonPropertyName("timeZone")]
        public string? TimeZone { get; init; }

        [JsonPropertyName("primary")]
        public bool? Primary { get; init; }

        [JsonPropertyName("backgroundColor")]
        public string? BackgroundColor { get; init; }

        [JsonPropertyName("colorId")]
        public string? ColorId { get; init; }
    }

    private sealed class EventsListWireResponse
    {
        [JsonPropertyName("defaultReminders")]
        public List<ReminderWire>? DefaultReminders { get; init; }

        [JsonPropertyName("items")]
        public List<EventWire>? Items { get; init; }

        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; init; }
    }

    private sealed class EventWire
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("etag")]
        public string? Etag { get; init; }

        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("start")]
        public EventTimeWire? Start { get; init; }

        [JsonPropertyName("reminders")]
        public EventRemindersWire? Reminders { get; init; }

        [JsonPropertyName("attendees")]
        public List<AttendeeWire>? Attendees { get; init; }

        [JsonPropertyName("htmlLink")]
        public string? HtmlLink { get; init; }

        [JsonPropertyName("colorId")]
        public string? ColorId { get; init; }

        [JsonPropertyName("recurringEventId")]
        public string? RecurringEventId { get; init; }

        [JsonPropertyName("originalStartTime")]
        public EventTimeWire? OriginalStartTime { get; init; }

        [JsonPropertyName("recurrence")]
        public List<string>? Recurrence { get; init; }

        [JsonPropertyName("eventLabelId")]
        public string? EventLabelId { get; init; }
    }

    private sealed class CalendarMetaWire
    {
        [JsonPropertyName("labelProperties")]
        public LabelPropertiesWire? LabelProperties { get; init; }
    }

    private sealed class LabelPropertiesWire
    {
        [JsonPropertyName("eventLabels")]
        public List<EventLabelWire>? EventLabels { get; init; }
    }

    private sealed class EventLabelWire
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("backgroundColor")]
        public string? BackgroundColor { get; init; }
    }

    private sealed class EventTimeWire
    {
        [JsonPropertyName("dateTime")]
        public string? DateTime { get; init; }

        [JsonPropertyName("date")]
        public string? Date { get; init; }

        [JsonPropertyName("timeZone")]
        public string? TimeZone { get; init; }
    }

    private sealed class EventRemindersWire
    {
        [JsonPropertyName("useDefault")]
        public bool? UseDefault { get; init; }

        [JsonPropertyName("overrides")]
        public List<ReminderWire>? Overrides { get; init; }
    }

    private sealed class ReminderWire
    {
        [JsonPropertyName("method")]
        public string? Method { get; init; }

        [JsonPropertyName("minutes")]
        public int Minutes { get; init; }
    }

    private sealed class AttendeeWire
    {
        [JsonPropertyName("self")]
        public bool? Self { get; init; }

        [JsonPropertyName("responseStatus")]
        public string? ResponseStatus { get; init; }
    }
}
