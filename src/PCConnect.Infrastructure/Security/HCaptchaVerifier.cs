using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PCConnect.Core;

namespace PCConnect.Infrastructure.Security;

public sealed class HCaptchaOptions
{
    public string SiteKey { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public string VerifyUrl { get; set; } = "https://api.hcaptcha.com/siteverify";
}

public sealed class HCaptchaVerifier(
    HttpClient http,
    IOptions<HCaptchaOptions> options,
    ILogger<HCaptchaVerifier> logger) : ICaptchaVerifier
{
    private readonly HCaptchaOptions _options = options.Value;

    public async Task VerifyOrThrowAsync(string? token, string? remoteIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw AppException.Validation("Please complete the hCaptcha verification.",
                new ErrorDetail("captchaToken", "required"));
        }

        var fields = new List<KeyValuePair<string, string>>
        {
            new("secret", _options.SecretKey),
            new("response", token.Trim()),
        };

        if (!string.IsNullOrWhiteSpace(_options.SiteKey))
        {
            fields.Add(new("sitekey", _options.SiteKey));
        }

        if (!string.IsNullOrWhiteSpace(remoteIp))
        {
            fields.Add(new("remoteip", remoteIp));
        }

        try
        {
            using var content = new FormUrlEncodedContent(fields);
            using var response = await http.PostAsync(_options.VerifyUrl, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("hCaptcha siteverify returned HTTP {Status}", (int)response.StatusCode);
                throw AppException.Forbidden(ErrorCodes.AuthCaptchaFailed,
                    "Captcha verification could not be completed. Please try again.");
            }

            var result = await response.Content.ReadFromJsonAsync<SiteVerifyResponse>(cancellationToken: ct);
            if (result?.Success != true)
            {
                logger.LogInformation("hCaptcha verification rejected: {Codes}",
                    result?.ErrorCodes is { Count: > 0 } codes ? string.Join(",", codes) : "none");
                throw AppException.Forbidden(ErrorCodes.AuthCaptchaFailed,
                    "Captcha verification failed. Please complete the challenge again.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "hCaptcha verification request timed out or failed");
            throw AppException.Forbidden(ErrorCodes.AuthCaptchaFailed,
                "Captcha verification could not be reached. Please try again.");
        }
    }

    private sealed record SiteVerifyResponse(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("error-codes")] IReadOnlyList<string>? ErrorCodes = null);
}
