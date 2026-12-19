using PCConnect.Api.Auth;
using PCConnect.Api.Http;
using PCConnect.Core.Contracts;
using PCConnect.Infrastructure.Contexts.Site;

namespace PCConnect.Api.Endpoints;

public static class SiteEndpoints
{
    public static IEndpointRouteBuilder MapSiteEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v2/site").WithTags("Site");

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
}
