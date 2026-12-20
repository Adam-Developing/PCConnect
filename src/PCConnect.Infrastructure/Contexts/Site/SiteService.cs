using Dapper;
using PCConnect.Core;
using PCConnect.Core.Contracts;
using PCConnect.Core.Domain;
using PCConnect.Infrastructure.Contexts.Identity;
using PCConnect.Infrastructure.Data;
using PCConnect.Infrastructure.Security;

namespace PCConnect.Infrastructure.Contexts.Site;

/// <summary>
/// Public website operations backed by the v2 PostgreSQL schema
/// (<c>0005_site_and_ops.sql</c>): feedback submissions and mailing-list opt-out.
/// </summary>
public sealed class SiteService(Db db, RateLimiter limiter, ICaptchaVerifier captcha)
{
    public async Task SubmitFeedbackAsync(
        SubmitFeedbackRequest request,
        long? userId,
        RequestContext ctx,
        CancellationToken ct = default)
    {
        await limiter.ConsumeAsync(RateBudgets.SiteFormPerIp, ctx.IpAddress ?? "unknown", ct);
        await captcha.VerifyOrThrowAsync(request.CaptchaToken, ctx.IpAddress, ct);

        var firstName = (request.FirstName ?? string.Empty).Trim();
        var lastName = (request.LastName ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim();
        var body = (request.Body ?? string.Empty).Trim();

        if (firstName.Length is 0 or > 128)
        {
            throw AppException.Validation("Please provide your first name (up to 128 characters).",
                new ErrorDetail("firstName", "length"));
        }

        if (lastName.Length is 0 or > 128)
        {
            throw AppException.Validation("Please provide your last name (up to 128 characters).",
                new ErrorDetail("lastName", "length"));
        }

        if (email.Length == 0 || email.Length > 320 || !Normalise.LooksLikeEmail(email))
        {
            throw AppException.Validation("Please provide a valid email address.",
                new ErrorDetail("email", "format"));
        }

        if (body.Length is < 3 or > 4000)
        {
            throw AppException.Validation("Feedback must be between 3 and 4,000 characters.",
                new ErrorDetail("body", "length"));
        }

        if (request.Rating is not null and (< 1 or > 5))
        {
            throw AppException.Validation("Rating must be between 1 and 5.",
                new ErrorDetail("rating", "range"));
        }

        await using var connection = await db.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO feedback (user_id, first_name, last_name, email, body, rating, submitted_ip)
            VALUES (@UserId, @FirstName, @LastName, @Email, @Body, @Rating, @Ip::inet)
            """,
            new
            {
                UserId = userId,
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Body = body,
                Rating = (short?)request.Rating,
                Ip = ctx.IpAddress,
            }, cancellationToken: ct));
    }

    /// <summary>
    /// Marks a recipient unsubscribed by token or email address. Always succeeds
    /// quietly so the endpoint cannot be used to enumerate subscriber addresses.
    /// </summary>
    public async Task UnsubscribeAsync(
        UnsubscribeRequest request,
        RequestContext ctx,
        CancellationToken ct = default)
    {
        await limiter.ConsumeAsync(RateBudgets.SiteFormPerIp, ctx.IpAddress ?? "unknown", ct);

        var rawToken = (request.Token ?? string.Empty).Trim();
        var rawEmail = (request.Email ?? string.Empty).Trim();

        if (rawToken.Length == 0 && rawEmail.Length == 0)
        {
            throw AppException.Validation("Provide either an unsubscribe token or an email address.",
                new ErrorDetail("email", "required"));
        }

        // One-click unsubscribe links carry a 32-byte cryptographic token; manual
        // email form submissions require hCaptcha when configured.
        if (rawToken.Length == 0)
        {
            await captcha.VerifyOrThrowAsync(request.CaptchaToken, ctx.IpAddress, ct);
        }

        await using var connection = await db.OpenAsync(ct);

        if (rawToken.Length > 0 && TryDecodeToken(rawToken, out var tokenBytes))
        {
            var matchedEmail = await connection.ExecuteScalarAsync<string?>(new CommandDefinition("""
                UPDATE mailing_list
                   SET unsubscribed_at = COALESCE(unsubscribed_at, now())
                 WHERE unsubscribe_token = @Token
                RETURNING email_normalised
                """, new { Token = tokenBytes }, cancellationToken: ct));

            if (!string.IsNullOrEmpty(matchedEmail))
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE users
                       SET is_marketing_opt_in = false, updated_at = now()
                     WHERE email_normalised = @Email AND is_marketing_opt_in = true
                    """, new { Email = matchedEmail }, cancellationToken: ct));
            }
        }

        if (rawEmail.Length > 0 && Normalise.LooksLikeEmail(rawEmail))
        {
            var normalised = Normalise.Email(rawEmail);

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE mailing_list
                   SET unsubscribed_at = COALESCE(unsubscribed_at, now())
                 WHERE email_normalised = @Email
                """, new { Email = normalised }, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE users
                   SET is_marketing_opt_in = false, updated_at = now()
                 WHERE email_normalised = @Email AND is_marketing_opt_in = true
                """, new { Email = normalised }, cancellationToken: ct));
        }
    }

    private static bool TryDecodeToken(string token, out byte[] bytes)
    {
        bytes = [];

        if (token.Length == 64)
        {
            try
            {
                bytes = Convert.FromHexString(token);
                return bytes.Length == 32;
            }
            catch (FormatException)
            {
                // Fall through to base64url check.
            }
        }

        try
        {
            var padded = token.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }

            var candidate = Convert.FromBase64String(padded);
            if (candidate.Length == 32)
            {
                bytes = candidate;
                return true;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        return false;
    }
}
