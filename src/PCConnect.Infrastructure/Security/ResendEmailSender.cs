using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PCConnect.Core;

namespace PCConnect.Infrastructure.Security;

public sealed class ResendOptions
{
    public string ApiKey { get; set; } = string.Empty;

    public string From { get; set; } = "PCConnect <pcconnect@adamdeveloping.co.uk>";

    public string? ReplyTo { get; set; } = "pcconnect@adamdeveloping.co.uk";

    public string BaseUrl { get; set; } = "https://api.resend.com/";
}

/// <summary>
/// Transactional account mail via the Resend HTTP API (<c>POST /emails</c>).
///
/// Replaces direct SMTP dependencies with an outbound HTTPS call carrying both
/// the plain-text message and a styled HTML alternative, without ever logging
/// reset or verification tokens to stdout in production.
/// </summary>
public sealed partial class ResendEmailSender(
    HttpClient http,
    IOptions<ResendOptions> options,
    ILogger<ResendEmailSender> logger) : IEmailSender
{
    private readonly ResendOptions _options = options.Value;

    public async Task SendAsync(string toEmail, string subject, string body, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Resend:ApiKey is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "emails");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());

        var payload = new ResendEmailRequest(
            From: _options.From,
            To: [toEmail],
            Subject: subject,
            Text: body,
            Html: BuildHtmlBody(subject, body, _options.From),
            ReplyTo: string.IsNullOrWhiteSpace(_options.ReplyTo) ? null : _options.ReplyTo.Trim());

        request.Content = JsonContent.Create(payload);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                logger.LogError(
                    "Resend API rejected email delivery with HTTP {StatusCode}: {Response}",
                    (int)response.StatusCode,
                    errorBody.Length > 500 ? errorBody[..500] : errorBody);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogError(ex, "Failed to reach Resend API while sending '{Subject}'", subject);
        }
    }

    public static string BuildHtmlBody(string subject, string plainBody, string? fromAddress = null)
    {
        var actionUrl = ExtractFirstHttpsUrl(plainBody);
        var (footerHref, footerLabel) = ResolveFooterSite(actionUrl, fromAddress);
        var paragraphs = new StringBuilder();

        foreach (var rawParagraph in plainBody.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawParagraph.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // If this paragraph is purely the action URL, we render it as a button + fallback block below.
            if (actionUrl is not null && string.Equals(trimmed, actionUrl, StringComparison.Ordinal))
            {
                continue;
            }

            var encoded = WebUtility.HtmlEncode(trimmed).Replace("\n", "<br/>", StringComparison.Ordinal);
            paragraphs.Append("<p style=\"margin:0 0 16px 0;font-size:15px;line-height:1.6;color:#334155;\">")
                .Append(encoded)
                .AppendLine("</p>");
        }

        var encodedSubject = WebUtility.HtmlEncode(subject);
        var buttonBlock = string.Empty;

        if (actionUrl is not null)
        {
            var encodedUrl = WebUtility.HtmlEncode(actionUrl);
            var ctaLabel = subject.Contains("reset", StringComparison.OrdinalIgnoreCase)
                ? "Reset Password"
                : subject.Contains("verify", StringComparison.OrdinalIgnoreCase)
                    ? "Verify Email Address"
                    : "Open Link";

            buttonBlock = $"""
                <div style="margin:24px 0;">
                  <a href="{encodedUrl}" target="_blank" rel="noopener"
                     style="display:inline-block;background-color:#2563EB;color:#FFFFFF;text-decoration:none;font-weight:600;font-size:15px;padding:12px 24px;border-radius:8px;">
                    {ctaLabel}
                  </a>
                </div>
                <p style="margin:0 0 16px 0;font-size:13px;line-height:1.5;color:#64748B;word-break:break-all;">
                  If the button does not open, copy and paste this URL into your browser:<br/>
                  <a href="{encodedUrl}" style="color:#2563EB;text-decoration:underline;">{encodedUrl}</a>
                </p>
                """;
        }

        return $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>{encodedSubject}</title>
            </head>
            <body style="margin:0;padding:24px 16px;background-color:#F1F5F9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;">
              <div style="max-width:560px;margin:0 auto;background-color:#FFFFFF;border:1px solid #E2E8F0;border-radius:12px;overflow:hidden;">
                <div style="background-color:#0F172A;padding:20px 28px;">
                  <span style="font-size:18px;font-weight:700;color:#F8FAFC;letter-spacing:-0.01em;">PCConnect</span>
                </div>
                <div style="padding:28px;">
                  <h1 style="margin:0 0 16px 0;font-size:20px;font-weight:700;color:#0F172A;">{encodedSubject}</h1>
                  {paragraphs}
                  {buttonBlock}
                </div>
                <div style="padding:16px 28px;background-color:#F8FAFC;border-top:1px solid #E2E8F0;font-size:12px;color:#64748B;">
                  PCConnect &middot; <a href="{WebUtility.HtmlEncode(footerHref)}" style="color:#475569;text-decoration:none;">{WebUtility.HtmlEncode(footerLabel)}</a>
                </div>
              </div>
            </body>
            </html>
            """;
    }

    private static (string Href, string Label) ResolveFooterSite(string? actionUrl, string? fromAddress)
    {
        if (actionUrl is not null && Uri.TryCreate(actionUrl, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.Host))
        {
            return ($"{parsed.Scheme}://{parsed.Authority}", parsed.Host);
        }

        if (!string.IsNullOrWhiteSpace(fromAddress))
        {
            var at = fromAddress.LastIndexOf('@');
            if (at >= 0)
            {
                var host = fromAddress[(at + 1)..].Trim().TrimEnd('>');
                if (host.Length > 0)
                {
                    return ($"https://{host}", host);
                }
            }
        }

        return ("#", "PCConnect");
    }

    private static string? ExtractFirstHttpsUrl(string text)
    {
        var match = HttpsUrlRegex().Match(text);
        return match.Success ? match.Value.TrimEnd('.', ',', ')') : null;
    }

    [GeneratedRegex(@"https://[^\s<>""']+")]
    private static partial Regex HttpsUrlRegex();

    private sealed record ResendEmailRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] IReadOnlyList<string> To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("reply_to"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplyTo);
}
