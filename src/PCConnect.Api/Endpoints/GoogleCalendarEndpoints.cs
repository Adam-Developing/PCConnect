using Microsoft.AspNetCore.Mvc;
using PCConnect.Api.Auth;
using PCConnect.Core.Contracts;
using PCConnect.Infrastructure.Contexts.Integrations;

namespace PCConnect.Api.Endpoints;

public static class GoogleCalendarEndpoints
{
    public static IEndpointRouteBuilder MapGoogleCalendarEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v2/integrations/google-calendar").WithTags("Integrations");

        group.MapGet("", async (GoogleCalendarService gcal, HttpContext http, CancellationToken ct) =>
            Results.Ok(await gcal.GetStatusAsync(await http.CallerAsync(ct), ct)))
            .RequireAuthorization()
            .WithName("getGoogleCalendarStatus")
            .WithSummary("Returns whether Google Calendar is configured, linked, and which calendars are synced.");

        group.MapPost("/connect", async (
            GoogleCalendarConnectRequest? request,
            GoogleCalendarService gcal,
            HttpContext http,
            CancellationToken ct) =>
        {
            var baseOrigin = $"{http.Request.Scheme}://{http.Request.Host}";
            var fallbackRedirect = $"{baseOrigin}/v2/integrations/google-calendar/callback";
            var fallbackWebAccount = $"{baseOrigin}/account";

            var response = await gcal.BeginConnectAsync(
                await http.CallerAsync(ct),
                request ?? new GoogleCalendarConnectRequest(),
                fallbackRedirect,
                fallbackWebAccount,
                ct);

            return Results.Ok(response);
        })
            .RequireAuthorization()
            .WithName("connectGoogleCalendar")
            .WithSummary("Starts Google OAuth 2.0 linking (PKCE) and returns the authorisation URL.");

        group.MapGet("/callback", async (
            [FromQuery] string? code,
            [FromQuery] string? state,
            [FromQuery] string? error,
            GoogleCalendarService gcal,
            CancellationToken ct) =>
        {
            var result = await gcal.CompleteCallbackAsync(code, state, error, ct);
            if (result.IsRedirect && result.RedirectUrl is not null)
            {
                return Results.Redirect(result.RedirectUrl);
            }

            return Results.Content(
                result.HtmlBody ?? string.Empty,
                "text/html; charset=utf-8",
                statusCode: result.StatusCode);
        })
            .AllowAnonymous()
            .ExcludeFromDescription();

        group.MapPatch("", async (
            UpdateGoogleCalendarRequest request,
            GoogleCalendarService gcal,
            HttpContext http,
            CancellationToken ct) =>
            Results.Ok(await gcal.UpdateSettingsAsync(await http.CallerAsync(ct), request, ct)))
            .RequireAuthorization()
            .WithName("updateGoogleCalendarSettings")
            .WithSummary("Toggles automatic Google Calendar sync or updates which calendars are imported.");

        group.MapPost("/sync", async (
            GoogleCalendarService gcal,
            HttpContext http,
            CancellationToken ct) =>
            Results.Ok(await gcal.SyncNowAsync(await http.CallerAsync(ct), ct)))
            .RequireAuthorization()
            .WithName("syncGoogleCalendar")
            .WithSummary("Immediately imports upcoming events and notification offsets from selected Google calendars.");

        group.MapDelete("", async (
            [FromQuery] bool? keepImportedReminders,
            GoogleCalendarService gcal,
            HttpContext http,
            CancellationToken ct) =>
        {
            await gcal.DisconnectAsync(await http.CallerAsync(ct), keepImportedReminders ?? false, ct);
            return Results.NoContent();
        })
            .RequireAuthorization()
            .WithName("disconnectGoogleCalendar")
            .WithSummary("Disconnects Google Calendar, revokes the OAuth token, and optionally keeps imported reminders.");

        return app;
    }
}
