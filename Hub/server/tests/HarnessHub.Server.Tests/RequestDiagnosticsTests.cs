using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class RequestDiagnosticsTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Fast_success_is_not_emitted_but_slow_request_keeps_phase_timings()
    {
        fixture.Diagnostics.Clear();

        var fast = await fixture.Client.GetAsync("/test/fast");
        Assert.Equal(HttpStatusCode.OK, fast.StatusCode);
        Assert.Empty(fixture.Diagnostics.Requests);

        var slow = await fixture.Client.GetAsync("/test/slow?ms=650");
        Assert.Equal(HttpStatusCode.OK, slow.StatusCode);
        var record = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.Route == "/test/slow"));

        Assert.True(record.ElapsedMs >= RequestDiagnostics.SlowRequestMilliseconds);
        Assert.Equal(200, record.Status);
        Assert.Equal("OK", record.ResultCode);
        Assert.False(record.Stream);
        Assert.True(record.OpenMs >= 0);
        Assert.True(record.BeginMs >= 0);
        Assert.True(record.SaveMs >= 0);
        Assert.True(record.CommitMs >= 0);
    }

    [Fact]
    public async Task Server_error_is_emitted_with_a_result_code()
    {
        fixture.Diagnostics.Clear();

        var response = await fixture.Client.GetAsync("/test/fail");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var record = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.Route == "/test/fail"));
        Assert.Equal(500, record.Status);
        Assert.Equal("HTTP_500", record.ResultCode);
        Assert.False(record.Stream);
    }

    [Fact]
    public async Task Stream_connection_is_emitted_separately_from_slow_requests()
    {
        fixture.Diagnostics.Clear();

        using var response = await fixture.Client.GetAsync("/test/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await response.Content.ReadAsStringAsync();

        var stream = await WaitForAsync(() =>
            fixture.Diagnostics.Streams.SingleOrDefault(item => item.Route == "/test/stream"));
        Assert.True(stream.Stream);
        Assert.True(stream.ElapsedMs >= RequestDiagnostics.SlowRequestMilliseconds);
        Assert.False(stream.Aborted);
        Assert.DoesNotContain(fixture.Diagnostics.Requests, item => item.Route == "/test/stream");
    }

    [Fact]
    public async Task Desktop_rpc_records_canonical_service_and_operation()
    {
        fixture.Diagnostics.Clear();
        using var client = fixture.CreateClient(ServerTestFixture.DesktopToken);
        client.DefaultRequestHeaders.Add("X-HarnessHub-Desktop-Version", "1");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/meta");
        request.Headers.Add("X-Test-Delay", "1");
        request.Content = new StringContent(
            "{\"method\":\"GetMeta()\",\"arguments\":[]}", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var record = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.Route == "/desktop/v1/rpc/{service}"));
        Assert.Equal("meta", record.Service);
        Assert.Equal("GetMeta", record.Operation);
    }

    [Fact]
    public async Task Invalid_desktop_service_keeps_route_template_only()
    {
        fixture.Diagnostics.Clear();
        using var client = fixture.CreateClient(ServerTestFixture.DesktopToken);
        client.DefaultRequestHeaders.Add("X-HarnessHub-Desktop-Version", "1");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/not-a-service");
        request.Headers.Add("X-Test-Delay", "1");
        request.Content = new StringContent(
            "{\"method\":\"GetMeta()\",\"arguments\":[]}", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var record = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.Route == "/desktop/v1/rpc/{service}"));
        Assert.Null(record.Service);
        Assert.Null(record.Operation);
        Assert.Equal("/desktop/v1/rpc/{service}", record.Route);
        Assert.DoesNotContain("not-a-service", JsonSerializer.Serialize(record), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostic_record_does_not_contain_query_payload()
    {
        const string marker = "PRIVATE_QUERY_MARKER_2f4c";
        fixture.Diagnostics.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/slow?ms=600");
        request.Headers.Add("X-Test-Secret", marker);

        var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.Route == "/test/slow"));

        Assert.DoesNotContain(marker, JsonSerializer.Serialize(record), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Command_request_id_and_operation_correlate_across_http_desktop_mcp_and_replay()
    {
        var world = await fixture.CreateWorldAsync();
        fixture.Diagnostics.Clear();

        var bodyMarker = "PRIVATE_CMD_BODY_" + Guid.NewGuid().ToString("N");
        var httpKey = "diag-http-" + Guid.NewGuid().ToString("N");
        var httpCommand = new CommandEnvelope
        {
            ContractVersion = ContractInfo.Version,
            Operation = CommandOperations.MessagesSend,
            Payload = JsonSerializer.SerializeToElement(
                new SendMessageCommand
                {
                    Body = bodyMarker,
                    ClientMessageId = httpKey
                },
                HarnessJson.Options)
        };

        async Task<(string RequestId, CommandResult<SendMessageResult> Result)> PostHttpAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/v1/projects/{world.Project.ProjectId}/commands")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(httpCommand, HarnessJson.Options),
                    Encoding.UTF8,
                    "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            request.Headers.Add("Idempotency-Key", httpKey);
            request.Headers.Add("X-Test-Delay", "1");

            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var headerRequestId = response.Headers.GetValues("X-Request-Id").Single();
            var parsed = JsonSerializer.Deserialize<CommandResult<SendMessageResult>>(
                await response.Content.ReadAsStringAsync(),
                HarnessJson.Options)!;
            return (headerRequestId, parsed);
        }

        // Connector HTTP commit + idempotency replay should preserve business result while binding current RequestId.
        var (httpReqId1, httpResult1) = await PostHttpAsync();
        Assert.Equal(httpReqId1, httpResult1.RequestId);
        Assert.True(httpResult1.EventCursor > 0);
        var httpDiag1 = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.RequestId == httpReqId1));
        Assert.Equal("/api/v1/projects/{projectId:guid}/commands", httpDiag1.Route);
        Assert.Equal("commands", httpDiag1.Service);
        Assert.Equal(CommandOperations.MessagesSend, httpDiag1.Operation);
        Assert.Equal(200, httpDiag1.Status);
        Assert.Equal("OK", httpDiag1.ResultCode);

        // Replay preserves the stored CommandResult verbatim (including its original RequestId)
        // while the transport still records canonical diagnostics for the second HTTP attempt.
        var (httpReqId2, httpResult2) = await PostHttpAsync();
        Assert.Equal(httpResult1, httpResult2);
        Assert.Equal(httpReqId1, httpReqId2);
        var httpDiag2 = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item =>
                item.Route == "/api/v1/projects/{projectId:guid}/commands" &&
                item.Operation == CommandOperations.MessagesSend &&
                item.RequestId != httpReqId1));
        Assert.Equal("commands", httpDiag2.Service);
        Assert.Equal(CommandOperations.MessagesSend, httpDiag2.Operation);

        // Desktop RPC should bind the same RequestId without overwriting the canonical RPC operation name.
        using var desktopHandler = new DelayCaptureHandler(fixture.App.GetTestServer().CreateHandler());
        using var desktopHttp = new HttpClient(desktopHandler) { BaseAddress = new Uri("http://localhost") };
        using var remote = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken },
            desktopHttp);
        var desktopKey = "diag-desktop-" + Guid.NewGuid().ToString("N");
        var desktopResult = await remote.Create<ICommandService>().SendMessageAsync(
            world.Project.ProjectId,
            new SendMessageCommand { Body = bodyMarker, ClientMessageId = desktopKey },
            new CommandOptions { IdempotencyKey = desktopKey });
        var desktopReqId = Assert.IsType<string>(desktopHandler.LastPostRequestId);
        Assert.Equal(desktopReqId, desktopResult.RequestId);
        var desktopDiag = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.RequestId == desktopReqId));
        Assert.Equal("/desktop/v1/rpc/{service}", desktopDiag.Route);
        Assert.Equal("commands", desktopDiag.Service);
        Assert.Equal("SendMessageAsync", desktopDiag.Operation);

        // MCP tool call should bind the HTTP response X-Request-Id, JSON RequestId, and diagnostic RequestId.
        using var mcpHandler = new DelayCaptureHandler(fixture.App.GetTestServer().CreateHandler());
        using var mcpHttp = new HttpClient(mcpHandler) { BaseAddress = new Uri("http://localhost") };
        mcpHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            mcpHttp,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);
        await using var mcpClient = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var mcpKey = "diag-mcp-" + Guid.NewGuid().ToString("N");
        var mcpCall = await mcpClient.CallToolAsync(
            "messages_send",
            new Dictionary<string, object?>
            {
                ["project_id"] = world.Project.ProjectId,
                ["idempotency_key"] = mcpKey,
                ["payload"] = new { body = bodyMarker, client_message_id = mcpKey }
            });
        Assert.NotEqual(true, mcpCall.IsError);
        var mcpReqId = Assert.IsType<string>(mcpHandler.LastPostRequestId);
        var mcpText = mcpCall.Content.OfType<TextContentBlock>().First().Text;
        var mcpResult = JsonSerializer.Deserialize<CommandResult<SendMessageResult>>(mcpText, HarnessJson.Options)!;
        Assert.Equal(mcpReqId, mcpResult.RequestId);
        var mcpDiag = await WaitForAsync(() =>
            fixture.Diagnostics.Streams.SingleOrDefault(item => item.RequestId == mcpReqId));
        Assert.Equal("/mcp/", mcpDiag.Route);
        Assert.Equal("commands", mcpDiag.Service);
        Assert.Equal(CommandOperations.MessagesSend, mcpDiag.Operation);
        Assert.True(mcpDiag.Stream);

        // Rejected unknown command operation must preserve RequestId alignment without logging raw operation names.
        var invalidOperation = "invalid.unknown." + Guid.NewGuid().ToString("N");
        using var invalidReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/projects/{world.Project.ProjectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(
                    new CommandEnvelope
                    {
                        ContractVersion = ContractInfo.Version,
                        Operation = invalidOperation,
                        Payload = JsonSerializer.SerializeToElement(new { }, HarnessJson.Options)
                    },
                    HarnessJson.Options),
                Encoding.UTF8,
                "application/json")
        };
        invalidReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        invalidReq.Headers.Add("Idempotency-Key", "diag-invalid-" + Guid.NewGuid().ToString("N"));
        invalidReq.Headers.Add("X-Test-Delay", "1");

        using var invalidResp = await fixture.Client.SendAsync(invalidReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidResp.StatusCode);
        var invalidReqId = invalidResp.Headers.GetValues("X-Request-Id").Single();
        var errorPayload = JsonSerializer.Deserialize<CommandErrorResponse>(
            await invalidResp.Content.ReadAsStringAsync(),
            HarnessJson.Options)!;
        Assert.Equal(invalidReqId, errorPayload.RequestId);
        Assert.Equal(BusinessErrorCodes.ValidationError, errorPayload.Error.Code);

        var invalidDiag = await WaitForAsync(() =>
            fixture.Diagnostics.Requests.SingleOrDefault(item => item.RequestId == invalidReqId));
        Assert.Null(invalidDiag.Service);
        Assert.Null(invalidDiag.Operation);
        Assert.Equal(BusinessErrorCodes.ValidationError, invalidDiag.ResultCode);

        var serializedDiagnostics = JsonSerializer.Serialize(fixture.Diagnostics.Records);
        Assert.DoesNotContain(bodyMarker, serializedDiagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(invalidOperation, serializedDiagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(bodyMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(invalidOperation, StringComparison.Ordinal));
    }

    private sealed class DelayCaptureHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public string? LastPostRequestId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.Headers.TryAddWithoutValidation("X-Test-Delay", "1");
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Post
                && response.Headers.TryGetValues("X-Request-Id", out var values))
            {
                LastPostRequestId = values.FirstOrDefault();
            }

            return response;
        }
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> read) where T : class
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (read() is { } value) return value;
            await Task.Delay(20);
        }

        throw new Xunit.Sdk.XunitException("The expected diagnostic record was not written.");
    }
}
