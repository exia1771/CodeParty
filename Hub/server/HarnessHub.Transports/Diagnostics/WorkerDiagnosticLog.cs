using HarnessHub.Application.Diagnostics;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Transports.Diagnostics;

/// <summary>
/// Re-emits an allowlisted worker diagnostic line through the gateway logger. Invalid lines and
/// ordinary worker output are ignored, so payloads and exception text never reach gateway logs.
/// </summary>
public static class WorkerDiagnosticLog
{
    public static void Write(string line, ILogger logger)
    {
        if (!WorkerDiagnosticProtocol.TryParse(line, out var message)) return;
        switch (message.Kind)
        {
            case "request":
                WriteRequest(message, logger);
                break;
            case "stream":
                WriteStream(message, logger);
                break;
            case "sqlite_busy":
                WriteBusy(message, logger);
                break;
        }
    }

    private static void WriteRequest(WorkerDiagnosticMessage message, ILogger logger)
    {
        var status = message.Status ?? 0;
        var elapsed = message.ElapsedMs ?? 0;
        var busy = message.Busy ?? 0;
        var locked = message.Locked ?? 0;
        var level = status >= 500 || busy > 0 || locked > 0 ||
            elapsed >= RequestDiagnostics.SlowRequestMilliseconds
                ? LogLevel.Warning
                : LogLevel.Information;

        logger.Log(
            level,
            "Tenant request {RequestId} {Method} {Route} {Service} {Operation} -> {Status} {ResultCode} " +
            "elapsed_ms={ElapsedMs} open_ms={OpenMs} begin_ms={BeginMs} save_ms={SaveMs} commit_ms={CommitMs} " +
            "sqlite_busy={Busy} sqlite_locked={Locked} stream={Stream} aborted={Aborted}",
            message.RequestId,
            message.Method,
            message.Route,
            message.Service,
            message.Operation,
            status,
            message.ResultCode ?? "-",
            elapsed,
            message.OpenMs ?? 0,
            message.BeginMs ?? 0,
            message.SaveMs ?? 0,
            message.CommitMs ?? 0,
            busy,
            locked,
            message.Stream ?? false,
            message.Aborted ?? false);
    }

    private static void WriteStream(WorkerDiagnosticMessage message, ILogger logger)
    {
        var status = message.Status ?? 0;
        var aborted = message.Aborted ?? false;
        logger.Log(
            aborted || status >= 500 ? LogLevel.Warning : LogLevel.Information,
            "Tenant stream {RequestId} {Route} {Service} {Operation} -> {Status} {ResultCode} elapsed_ms={ElapsedMs} aborted={Aborted}",
            message.RequestId,
            message.Route,
            message.Service,
            message.Operation,
            status,
            message.ResultCode ?? "-",
            message.ElapsedMs ?? 0,
            aborted);
    }

    private static void WriteBusy(WorkerDiagnosticMessage message, ILogger logger) =>
        logger.LogWarning(
            "Tenant sqlite busy {RequestId} phase={Phase} code={Code} busy_total={BusyTotal} locked_total={LockedTotal}",
            message.RequestId,
            message.Phase,
            message.Code,
            message.BusyTotal ?? 0,
            message.LockedTotal ?? 0);
}
