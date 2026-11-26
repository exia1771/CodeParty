using HarnessHub.Application.Diagnostics;
using HarnessHub.Transports.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class WorkerDiagnosticProtocolTests
{
    private static RequestDiagnosticRecord Request(string operation = "GetMembersAsync") => new()
    {
        RequestId = "req-whitelist",
        Method = "POST",
        Route = "/desktop/v1/rpc/{service}",
        Service = "queries",
        Operation = operation,
        Status = 500,
        ResultCode = "INTERNAL_ERROR",
        ElapsedMs = 750.5,
        OpenMs = 2,
        BeginMs = 3,
        SaveMs = 4,
        CommitMs = 5,
        Busy = 1,
        Locked = 0
    };

    [Fact]
    public void Request_round_trips_with_canonical_service_and_operation()
    {
        var line = WorkerDiagnosticProtocol.Serialize(
            WorkerDiagnosticMessage.FromRequest(Request()));

        Assert.StartsWith(WorkerDiagnosticProtocol.Prefix, line);
        Assert.True(WorkerDiagnosticProtocol.TryParse(line, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("request", parsed!.Kind);
        Assert.Equal("queries", parsed.Service);
        Assert.Equal("GetMembersAsync", parsed.Operation);
        Assert.Equal(750.5, parsed.ElapsedMs);
    }

    [Fact]
    public void Stream_and_busy_round_trip()
    {
        var streamLine = WorkerDiagnosticProtocol.Serialize(WorkerDiagnosticMessage.FromStream(
            new RequestDiagnosticRecord
            {
                RequestId = "req-stream",
                Method = "GET",
                Route = "/desktop/v1/projects/{projectId:guid}/events",
                Status = 200,
                ResultCode = "OK",
                ElapsedMs = 60_000,
                Stream = true,
                Aborted = false
            }));
        Assert.True(WorkerDiagnosticProtocol.TryParse(streamLine, out var stream));
        Assert.NotNull(stream);
        Assert.Equal("stream", stream!.Kind);
        Assert.True(stream.Stream);
        Assert.Null(stream.OpenMs);

        var busyLine = WorkerDiagnosticProtocol.Serialize(WorkerDiagnosticMessage.FromStorageBusy(
            new StorageBusyDiagnosticRecord
            {
                Phase = "begin",
                Code = 5,
                RequestId = "req-busy",
                BusyTotal = 2,
                LockedTotal = 1
            }));
        Assert.True(WorkerDiagnosticProtocol.TryParse(busyLine, out var busy));
        Assert.NotNull(busy);
        Assert.Equal("sqlite_busy", busy!.Kind);
        Assert.Equal(5, busy.Code);
    }

    [Fact]
    public void Invalid_lines_and_control_characters_are_rejected()
    {
        Assert.False(WorkerDiagnosticProtocol.TryParse(string.Empty, out _));
        Assert.False(WorkerDiagnosticProtocol.TryParse("not a diagnostic", out _));
        Assert.False(WorkerDiagnosticProtocol.TryParse(WorkerDiagnosticProtocol.Prefix + "{}", out _));
        Assert.False(WorkerDiagnosticProtocol.TryParse(
            WorkerDiagnosticProtocol.Prefix + new string('x', WorkerDiagnosticProtocol.MaxLineLength), out _));

        var invalid = Request() with { Route = "/api/v1/bad\nroute" };
        var line = WorkerDiagnosticProtocol.Serialize(WorkerDiagnosticMessage.FromRequest(invalid));
        Assert.False(WorkerDiagnosticProtocol.TryParse(line, out _));
    }

    [Fact]
    public void Gateway_logs_allowlisted_fields_only()
    {
        var line = WorkerDiagnosticProtocol.Serialize(WorkerDiagnosticMessage.FromRequest(Request()));
        var withExtraPayload = line[..^1] + ",\"body\":\"PRIVATE_BODY_MARKER\"}";

        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        WorkerDiagnosticLog.Write(withExtraPayload, factory.CreateLogger("test"));

        Assert.Contains(logs.Lines, item => item.Contains("req-whitelist", StringComparison.Ordinal));
        Assert.Contains(logs.Lines, item => item.Contains("GetMembersAsync", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, item => item.Contains("PRIVATE_BODY_MARKER", StringComparison.Ordinal));
    }

    [Fact]
    public void Gateway_logs_stream_duration_outside_the_request_timing_path()
    {
        var line = WorkerDiagnosticProtocol.Serialize(WorkerDiagnosticMessage.FromStream(
            new RequestDiagnosticRecord
            {
                RequestId = "req-stream-log",
                Method = "GET",
                Route = "/desktop/v1/projects/{projectId:guid}/events",
                Status = 200,
                ResultCode = "OK",
                ElapsedMs = 60_000,
                Stream = true,
                Aborted = false
            }));

        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        WorkerDiagnosticLog.Write(line, factory.CreateLogger("test"));

        Assert.Contains(logs.Lines, item => item.Contains("Tenant stream", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, item => item.Contains("Tenant request", StringComparison.Ordinal));
    }

    [Fact]
    public void Worker_sink_writes_one_prefixed_line()
    {
        var writer = new StringWriter();
        var sink = new WorkerConsoleDiagnosticSink(writer);

        sink.WriteRequest(Request());

        var output = writer.ToString();
        Assert.StartsWith(WorkerDiagnosticProtocol.Prefix, output);
        Assert.Single(output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.True(WorkerDiagnosticProtocol.TryParse(output.TrimEnd('\r', '\n'), out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("req-whitelist", parsed!.RequestId);
    }
}
