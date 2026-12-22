using Microsoft.Extensions.Options;
using PCConnect.Api.Auth;
using PCConnect.Api.Http;
using PCConnect.Core.Contracts;
using PCConnect.Infrastructure.Contexts.Identity;
using PCConnect.Infrastructure.Contexts.Site;

namespace PCConnect.Api.Endpoints;

public static class SiteEndpoints
{
    public static IEndpointRouteBuilder MapSiteEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v2/site").WithTags("Site");

        group.MapGet("/sign-up", (IOptions<IdentityOptions> identityOptions) =>
            Results.Redirect(ResolveWebsiteUrl(identityOptions.Value.EmailVerifyUrlTemplate, "/sign-up")))
            .AllowAnonymous()
            .ExcludeFromDescription();

        group.MapGet("/password-reset", (IOptions<IdentityOptions> identityOptions) =>
            Results.Redirect(ResolveWebsiteUrl(identityOptions.Value.PasswordResetUrlTemplate, "/password-reset")))
            .AllowAnonymous()
            .ExcludeFromDescription();

        group.MapGet("/download", (IOptions<IdentityOptions> identityOptions) =>
            Results.Redirect(ResolveWebsiteUrl(identityOptions.Value.EmailVerifyUrlTemplate, "/download")))
            .AllowAnonymous()
            .ExcludeFromDescription();

        group.MapGet("/account", (IOptions<IdentityOptions> identityOptions) =>
            Results.Redirect(ResolveWebsiteUrl(identityOptions.Value.EmailVerifyUrlTemplate, "/account")))
            .AllowAnonymous()
            .ExcludeFromDescription();

        group.MapPost("/feedback", async (
            SubmitFeedbackRequest request,
            SiteService site,
            HttpContext http,
            CancellationToken ct) =>
        {
            long? userId = null;
            if (http.User.Identity?.IsAuthenticated == true)
            {
                try
                {
                    userId = (await http.CallerAsync(ct)).UserId;
                }
                catch
                {
                    // Anonymous feedback remains accepted even if a stale header was attached.
                }
            }

            await site.SubmitFeedbackAsync(request, userId, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .AllowAnonymous()
            .WithName("submitFeedback")
            .WithSummary("Submit product feedback or a feature request from the website.");

        group.MapPost("/unsubscribe", async (
            UnsubscribeRequest request,
            SiteService site,
            HttpContext http,
            CancellationToken ct) =>
        {
            await site.UnsubscribeAsync(request, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .AllowAnonymous()
            .WithName("unsubscribeMailingList")
            .WithSummary("Opt out of marketing emails by unsubscribe token or email address.");

        return app;
    }

    public static string ResolveWebsiteUrl(string urlTemplate, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(urlTemplate))
        {
            return relativePath;
        }

        var queryIndex = urlTemplate.IndexOf('?', StringComparison.Ordinal);
        var withoutQuery = queryIndex >= 0 ? urlTemplate[..queryIndex] : urlTemplate;

        var schemeEnd = withoutQuery.IndexOf("://", StringComparison.Ordinal);
        var minSlash = schemeEnd >= 0 ? schemeEnd + 3 : 0;
        var lastSlash = withoutQuery.LastIndexOf('/');

        return lastSlash > minSlash
            ? withoutQuery[..lastSlash] + relativePath
            : relativePath;
    }
}
