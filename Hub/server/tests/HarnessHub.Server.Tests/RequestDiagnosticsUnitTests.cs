using System.Text.Json;
using HarnessHub.Application.Diagnostics;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class RequestDiagnosticsUnitTests
{
    [Fact]
    public void Fast_success_is_not_written()
    {
        var sink = new CapturingDiagnosticSink();
        var diagnostics = new RequestDiagnostics(sink);

        using (var scope = diagnostics.Begin("req-fast", "GET", "/api/v1/meta"))
        {
            scope.Complete(200, "OK", stream: false, aborted: false);
        }

        Assert.Empty(sink.Requests);
        Assert.Empty(sink.Streams);
    }

    [Fact]
    public async Task Slow_request_keeps_each_storage_phase()
    {
        var sink = new CapturingDiagnosticSink();
        var diagnostics = new RequestDiagnostics(sink);

        using (var scope = diagnostics.Begin("req-slow", "POST", "/api/v1/projects/{projectId:guid}/messages"))
        {
            diagnostics.RecordOpen(1_000);
            diagnostics.RecordBegin(2_000);
            diagnostics.RecordSave(3_000);
            diagnostics.RecordCommit(4_000);
            await Task.Delay(550);
            scope.Complete(200, "OK", stream: false, aborted: false);
        }

        var record = Assert.Single(sink.Requests);
        Assert.True(record.ElapsedMs >= RequestDiagnostics.SlowRequestMilliseconds);
        Assert.Equal(1d, record.OpenMs);
        Assert.Equal(2d, record.BeginMs);
        Assert.Equal(3d, record.SaveMs);
        Assert.Equal(4d, record.CommitMs);
        Assert.Equal(0, record.Busy);
        Assert.Equal(0, record.Locked);
    }

    [Fact]
    public async Task Canonical_operation_is_recorded_only_after_validation()
    {
        var sink = new CapturingDiagnosticSink();
        var diagnostics = new RequestDiagnostics(sink);

        using (var scope = diagnostics.Begin("req-desktop", "POST", "/desktop/v1/rpc/{service}"))
        {
            diagnostics.SetOperation("meta", "GetMeta");
            await Task.Delay(550);
            scope.Complete(200, "OK", stream: false, aborted: false);
        }

        var record = Assert.Single(sink.Requests);
        Assert.Equal("meta", record.Service);
        Assert.Equal("GetMeta", record.Operation);
        Assert.Equal("/desktop/v1/rpc/{service}", record.Route);
    }

    [Fact]
    public async Task Unvalidated_route_value_is_not_recorded_as_service()
    {
        var sink = new CapturingDiagnosticSink();
        var diagnostics = new RequestDiagnostics(sink);

        using (var scope = diagnostics.Begin("req-invalid", "POST", "/desktop/v1/rpc/{service}"))
        {
            await Task.Delay(550);
            scope.Complete(404, "NOT_FOUND", stream: false, aborted: false);
        }

        var record = Assert.Single(sink.Requests);
        Assert.Null(record.Service);
        Assert.Null(record.Operation);
        Assert.DoesNotContain("not-a-service", JsonSerializer.Serialize(record), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stream_connection_is_emitted_on_its_own_channel()
    {
        var sink = new CapturingDiagnosticSink();
        var diagnostics = new RequestDiagnostics(sink);

        using (var scope = diagnostics.Begin("req-stream", "GET", "/desktop/v1/projects/{projectId:guid}/events"))
        {
            await Task.Delay(50);
            scope.Complete(200, "OK", stream: true, aborted: false);
        }

        var stream = Assert.Single(sink.Streams);
        Assert.True(stream.Stream);
        Assert.False(stream.Aborted);
        Assert.Empty(sink.Requests);
    }
}
