using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.ViewModels;
using PCConnect.Core;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class StepUpEscalationTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SendCommandAsync_escalates_on_step_up_required_and_retries_command_with_token()
    {
        var staleDevice = new DeviceResponse(
            Id: "01950000-0000-7000-8000-000000000001",
            DisplayName: "ADAM-PC",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: DateTimeOffset.UtcNow,
            PairedAt: DateTimeOffset.UtcNow,
            AllowedCommands: ["lock", "sleep", "restart", "shutdown"],
            PasswordRequiredCommands: []);

        var refreshedDevice = staleDevice with { PasswordRequiredCommands = ["lock"] };
        var calls = new List<string>();
        var commandAttempts = 0;
        var promptCalls = new List<(string Command, string Device, string? Error)>();

        using var http = new HttpClient(new StubHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            calls.Add($"{req.Method} {path}");

            if (req.Method == HttpMethod.Post && path == "/v2/commands")
            {
                commandAttempts++;
                var bodyText = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(bodyText);
                var hasToken = doc.RootElement.TryGetProperty("stepUpToken", out var tok) &&
                               tok.ValueKind == JsonValueKind.String &&
                               !string.IsNullOrEmpty(tok.GetString());

                if (!hasToken)
                {
                    return JsonResponse(HttpStatusCode.Forbidden, new
                    {
                        error = new
                        {
                            code = ErrorCodes.AuthStepUpRequired,
                            message = "This action needs to be confirmed. Start a step-up challenge and try again.",
                            requestId = "req-1",
                        },
                    });
                }

                tok.GetString().ShouldBe("stepup-token-abc");
                return JsonResponse(HttpStatusCode.Created, new CommandResponse(
                    Id: "01950000-0000-7000-8000-000000000099",
                    DeviceId: staleDevice.Id,
                    Type: "lock",
                    Status: "issued",
                    RiskTier: "standard",
                    Params: null,
                    IssuedAt: DateTimeOffset.UtcNow,
                    ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(60),
                    DeliveredAt: null,
                    AckedAt: null,
                    ResultCode: null,
                    ResultMessage: null));
            }

            if (req.Method == HttpMethod.Post && path == "/v2/auth/step-up/start")
            {
                return JsonResponse(HttpStatusCode.OK, new StepUpChallengeResponse("ch-1", ["password"], 300));
            }

            if (req.Method == HttpMethod.Post && path == "/v2/auth/step-up/verify")
            {
                return JsonResponse(HttpStatusCode.OK, new StepUpTokenResponse("stepup-token-abc", 300, "password"));
            }

            if (req.Method == HttpMethod.Get && path == "/v2/devices")
            {
                return JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([refreshedDevice], null));
            }

            if (req.Method == HttpMethod.Get && path == "/v2/commands")
            {
                return JsonResponse(HttpStatusCode.OK, new Page<CommandResponse>([], null));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {path}");
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var vm = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        vm.Items.Add(new DeviceItem(staleDevice));
        vm.SelectedDevice = vm.Items[0];
        vm.RequestStepUpPassword = (cmd, dev, err) =>
        {
            promptCalls.Add((cmd, dev, err));
            return Task.FromResult<string?>("correct-password");
        };

        await vm.SendCommand.ExecuteAsync("lock");

        commandAttempts.ShouldBe(2);
        promptCalls.ShouldBe([("lock", "ADAM-PC", null)]);
        vm.StatusMessage.ShouldBe("Lock sent to ADAM-PC.");
        vm.StatusMessage.ShouldNotContain("step-up challenge");
        calls.ShouldContain("POST /v2/auth/step-up/start");
        calls.ShouldContain("POST /v2/auth/step-up/verify");
    }

    [Fact]
    public async Task SendCommandAsync_reprompts_inline_when_step_up_password_is_invalid()
    {
        var device = new DeviceResponse(
            Id: "01950000-0000-7000-8000-000000000002",
            DisplayName: "ADAM-PC",
            Platform: "windows",
            OsVersion: "Windows 11",
            AgentVersion: "5.0.0",
            Status: "active",
            IsOnline: true,
            LastSeenAt: DateTimeOffset.UtcNow,
            PairedAt: DateTimeOffset.UtcNow,
            AllowedCommands: ["lock"],
            PasswordRequiredCommands: ["lock"]);

        var promptErrors = new List<string?>();
        var verifyAttempt = 0;

        using var http = new HttpClient(new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;

            if (req.Method == HttpMethod.Post && path == "/v2/auth/step-up/start")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new StepUpChallengeResponse("ch-2", ["password"], 300)));
            }

            if (req.Method == HttpMethod.Post && path == "/v2/auth/step-up/verify")
            {
                verifyAttempt++;
                if (verifyAttempt == 1)
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, new
                    {
                        error = new
                        {
                            code = ErrorCodes.AuthStepUpInvalid,
                            message = "That password is not correct.",
                            requestId = "req-2",
                        },
                    }));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new StepUpTokenResponse("stepup-token-ok", 300, "password")));
            }

            if (req.Method == HttpMethod.Post && path == "/v2/commands")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new CommandResponse(
                    Id: "01950000-0000-7000-8000-000000000098",
                    DeviceId: device.Id,
                    Type: "lock",
                    Status: "issued",
                    RiskTier: "standard",
                    Params: null,
                    IssuedAt: DateTimeOffset.UtcNow,
                    ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(60),
                    DeliveredAt: null,
                    AckedAt: null,
                    ResultCode: null,
                    ResultMessage: null)));
            }

            if (req.Method == HttpMethod.Get && path == "/v2/devices")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([device], null)));
            }

            if (req.Method == HttpMethod.Get && path == "/v2/commands")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<CommandResponse>([], null)));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {path}");
        }));

        var client = new PcConnectClient(http, new PcConnectClientOptions(), new InMemoryTokenStore());
        var vm = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        vm.Items.Add(new DeviceItem(device));
        vm.SelectedDevice = vm.Items[0];
        vm.RequestStepUpPassword = (_, _, err) =>
        {
            promptErrors.Add(err);
            return Task.FromResult<string?>(promptErrors.Count == 1 ? "wrong-password" : "right-password");
        };

        await vm.SendCommand.ExecuteAsync("lock");

        verifyAttempt.ShouldBe(2);
        promptErrors.ShouldBe([null, "That password is not correct."]);
        vm.StatusMessage.ShouldBe("Lock sent to ADAM-PC.");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
