using PCConnect.Api.Auth;
using PCConnect.Api.Http;
using PCConnect.Core.Contracts;
using PCConnect.Infrastructure.Contexts.Identity;

namespace PCConnect.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v2/auth").WithTags("Auth");

        group.MapPost("/register", async (
            RegisterRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
            Results.Created("/v2/account/profile", await identity.RegisterAsync(request, http.RequestContext(), ct)))
            .AllowAnonymous()
            .WithName("register")
            .WithSummary("Create an account and return a token pair.");

        group.MapPost("/login", async (
            LoginRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
            Results.Ok(await identity.LoginAsync(request, http.RequestContext(), ct)))
            .AllowAnonymous()
            .WithName("login")
            .WithSummary("Exchange a password for a token pair.")
            .WithDescription(
                "Takes the plaintext password over TLS. `legacyPasswordHash` exists only for the " +
                "installed clients that pre-hash with unsalted SHA-256 and is removed at the sunset date.");

        group.MapPost("/refresh", async (
            RefreshRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
            Results.Ok(await identity.RefreshAsync(request.RefreshToken, http.RequestContext(), ct)))
            .AllowAnonymous()
            .WithName("refresh")
            .WithSummary("Rotate a refresh token. Presenting a revoked token revokes its whole family.");

        group.MapPost("/logout", async (
            LogoutRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            await identity.LogoutAsync(request.RefreshToken, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .AllowAnonymous()
            .WithName("logout");

        group.MapPost("/logout-all", async (IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync(ct);
            caller.Require(Core.Domain.Scopes.AccountManage);
            await identity.LogoutAllAsync(caller.UserId, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .RequireAuthorization()
            .WithName("logoutAll");

        group.MapPost("/password/change", async (
            ChangePasswordRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync(ct);
            caller.Require(Core.Domain.Scopes.AccountManage);
            await identity.ChangePasswordAsync(caller.UserId, request, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .RequireAuthorization()
            .WithName("changePassword")
            .WithSummary("Change the password. Requires the current one and ends every session.");

        group.MapPost("/password/forgot", async (
            ForgotPasswordRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            await identity.ForgotPasswordAsync(request.Email, request.CaptchaToken, http.RequestContext(), ct);
            // Always 202: whether the account exists is not something this
            // endpoint is willing to tell an anonymous caller.
            return Results.Accepted();
        })
            .AllowAnonymous()
            .WithName("forgotPassword");

        group.MapPost("/password/reset", async (
            ResetPasswordRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            await identity.ResetPasswordAsync(request.Token, request.NewPassword, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .AllowAnonymous()
            .WithName("resetPassword");

        group.MapPost("/email/verify", async (
            VerifyEmailRequest request, IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            await identity.VerifyEmailAsync(request.Token, http.RequestContext(), ct);
            return Results.NoContent();
        })
            .AllowAnonymous()
            .WithName("verifyEmail");

        group.MapPost("/email/resend-verification", async (
            IdentityService identity, HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync(ct);
            caller.Require(Core.Domain.Scopes.AccountManage);
            await identity.ResendEmailVerificationAsync(caller.UserId, http.RequestContext(), ct);
            return Results.Accepted();
        })
            .RequireAuthorization()
            .WithName("resendVerificationEmail")
            .WithSummary("Send a fresh email verification link if the account email is not yet verified.");

        MapStepUp(group);

        return app;
    }

    private static void MapStepUp(RouteGroupBuilder group)
    {
        var stepUp = group.MapGroup("/step-up").WithTags("Step-up");

        stepUp.MapPost("/start", async (StepUpService service, HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync(ct);
            return Results.Ok(await service.BeginAsync(caller, ct));
        })
            .RequireAuthorization()
            .WithName("beginStepUp")
            .WithSummary("Start a confirmation challenge for a password-protected command.");

        stepUp.MapPost("/verify", async (
            StepUpVerifyRequest request, StepUpService service, HttpContext http, CancellationToken ct) =>
        {
            var caller = await http.CallerAsync(ct);
            return Results.Ok(await service.VerifyAsync(caller, request, http.RequestContext(), ct));
        })
            .RequireAuthorization()
            .WithName("verifyStepUp")
            .WithSummary("Exchange a password or biometric confirmation for a single-use confirmation token.");
    }
}
