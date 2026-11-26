using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Diagnostics;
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
