using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PCConnect.Infrastructure.Security;
using Shouldly;

namespace PCConnect.UnitTests;

public class ResendEmailSenderTests
{
    [Fact]
    public async Task Sends_bearer_authenticated_json_payload_with_html_cta_to_resend_api()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        using var handler = new CapturingHttpHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"re_msg_123\"}"),
            };
        });

        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.resend.com/"),
        };

        var sender = new ResendEmailSender(
            http,
            Options.Create(new ResendOptions
            {
                ApiKey = "re_test-only_key",
                From = "PCConnect <pcconnect@adamdeveloping.co.uk>",
                ReplyTo = "pcconnect@adamdeveloping.co.uk",
            }),
            NullLogger<ResendEmailSender>.Instance);

        await sender.SendAsync(
            "user@example.com",
            "Reset your PCConnect password",
            "Use this link within 30 minutes to set a new password:\n\nhttps://pcconnect.adamdeveloping.co.uk/password-reset?token=tok_abc123\n\nIf you did not ask for this, you can ignore this message.");

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://api.resend.com/emails");
        capturedRequest.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        capturedRequest.Headers.Authorization.Parameter.ShouldBe("re_test-only_key");

        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("from").GetString().ShouldBe("PCConnect <pcconnect@adamdeveloping.co.uk>");
        doc.RootElement.GetProperty("to")[0].GetString().ShouldBe("user@example.com");
        doc.RootElement.GetProperty("subject").GetString().ShouldBe("Reset your PCConnect password");
        doc.RootElement.GetProperty("reply_to").GetString().ShouldBe("pcconnect@adamdeveloping.co.uk");

        var html = doc.RootElement.GetProperty("html").GetString()!;
        html.ShouldContain("Reset Password");
        html.ShouldContain("https://pcconnect.adamdeveloping.co.uk/password-reset?token=tok_abc123");
    }

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
