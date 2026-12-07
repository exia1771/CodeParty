using System.Diagnostics;

namespace HarnessHub.Application.Diagnostics;

/// <summary>
/// A structured diagnostic record for one tenant request. It intentionally contains only routing,
/// status and timing fields; bodies, headers, credentials and exception text are never part of it.
/// </summary>
public sealed record RequestDiagnosticRecord
{
    public required string RequestId { get; init; }

    public required string Method { get; init; }

    public required string Route { get; init; }

    public string? Service { get; init; }

    public string? Operation { get; init; }

    public int Status { get; init; }

    public string? ResultCode { get; init; }

    public double ElapsedMs { get; init; }

    public double OpenMs { get; init; }

    public double BeginMs { get; init; }

    public double SaveMs { get; init; }

    public double CommitMs { get; init; }

    public long Busy { get; init; }

    public long Locked { get; init; }

    public bool Stream { get; init; }

    public bool Aborted { get; init; }
}

/// <summary>A SQLite busy/locked event, emitted separately so background work is still visible.</summary>
public sealed record StorageBusyDiagnosticRecord
{
    public required string Phase { get; init; }

    public int Code { get; init; }

    public string? RequestId { get; init; }

    public long BusyTotal { get; init; }

    public long LockedTotal { get; init; }
}

public interface IRequestDiagnosticSink
{
    void WriteRequest(RequestDiagnosticRecord record);

    void WriteStream(RequestDiagnosticRecord record);

    void WriteStorageBusy(StorageBusyDiagnosticRecord record);
}

/// <summary>
/// Request-scoped timing accumulator with process-wide SQLite busy counters. The request scope uses
/// <see cref="AsyncLocal{T}"/> so storage code can attribute phases without depending on ASP.NET.
/// </summary>
public sealed class RequestDiagnostics(IRequestDiagnosticSink sink)
{
    public const string ResultCodeItem = "harnesshub.result_code";

    /// <summary>Requests at or above this duration are emitted even when the response is successful.</summary>
    public const double SlowRequestMilliseconds = 500;

    private readonly AsyncLocal<State?> current = new();
    private long busyTotal;
    private long lockedTotal;

    public long BusyTotal => Interlocked.Read(ref busyTotal);

    public long LockedTotal => Interlocked.Read(ref lockedTotal);

    public string? CurrentRequestId => current.Value?.RequestId;

    public RequestScope Begin(string requestId, string method, string route)
    {
        var parent = current.Value;
        var state = new State(requestId, method, route, Stopwatch.GetTimestamp());
        current.Value = state;
        return new RequestScope(this, state, parent);
    }

    /// <summary>
    /// Records the canonical desktop service and operation only after the endpoint has validated
    /// both. An unvalidated route value never becomes a logged service name.
    /// </summary>
    public void SetOperation(string service, string operation)
    {
        if (current.Value is { } state)
        {
            state.Service = service;
            state.Operation = operation;
        }
    }

    /// <summary>
    /// Records a fallback canonical service and operation only when an endpoint has not
    /// already recorded one for the current request.
    /// </summary>
    public void SetOperationIfUnset(string service, string operation)
    {
        if (current.Value is { Service: null, Operation: null } state)
        {
            state.Service = service;
            state.Operation = operation;
        }
    }

    /// <summary>Records the business error code for the current request, if a request is active.</summary>
    public void SetResultCode(string? code)
    {
        if (current.Value is { } state)
        {
            state.ResultCode = code;
        }
    }

    public void RecordOpen(long elapsedMicroseconds)
    {
        if (current.Value is { } state) Interlocked.Add(ref state.OpenMicroseconds, elapsedMicroseconds);
    }

    public void RecordBegin(long elapsedMicroseconds)
    {
        if (current.Value is { } state) Interlocked.Add(ref state.BeginMicroseconds, elapsedMicroseconds);
    }

    public void RecordSave(long elapsedMicroseconds)
    {
        if (current.Value is { } state) Interlocked.Add(ref state.SaveMicroseconds, elapsedMicroseconds);
    }

    public void RecordCommit(long elapsedMicroseconds)
    {
        if (current.Value is { } state) Interlocked.Add(ref state.CommitMicroseconds, elapsedMicroseconds);
    }

    public void RecordBusy(int sqliteErrorCode, string phase)
    {
        var locked = sqliteErrorCode == 6;
        var total = locked
            ? Interlocked.Increment(ref lockedTotal)
            : Interlocked.Increment(ref busyTotal);
        if (current.Value is { } state)
        {
            if (locked) Interlocked.Increment(ref state.LockedCount);
            else Interlocked.Increment(ref state.BusyCount);
        }

        try
        {
            sink.WriteStorageBusy(new StorageBusyDiagnosticRecord
            {
                Phase = phase,
                Code = sqliteErrorCode,
                RequestId = current.Value?.RequestId,
                BusyTotal = BusyTotal,
                LockedTotal = LockedTotal
            });
        }
        catch
        {
            // Diagnostics must never fail the request or mask the storage failure.
        }
    }

    public static long Microseconds(long startedAt, long endedAt) =>
        (long)(Stopwatch.GetElapsedTime(startedAt, endedAt).TotalMilliseconds * 1000d);

    /// <summary>
    /// Ordinary fast successes stay in memory only. Slow requests, server failures, disconnects and
    /// SQLite contention are the cases that are worth a cross-process write.
    /// </summary>
    public static bool ShouldEmit(RequestDiagnosticRecord record) =>
        record.Stream ||
        record.ElapsedMs >= SlowRequestMilliseconds ||
        record.Status >= 500 ||
        record.Busy > 0 ||
        record.Locked > 0 ||
        record.Aborted;

    private void WriteRequest(RequestDiagnosticRecord record)
    {
        try
        {
            sink.WriteRequest(record);
        }
        catch
        {
            // Diagnostics must never fail the request.
        }
    }

    private void WriteStream(RequestDiagnosticRecord record)
    {
        try
        {
            sink.WriteStream(record);
        }
        catch
        {
            // Diagnostics must never fail the request.
        }
    }

    public sealed class RequestScope : IDisposable
    {
        private readonly RequestDiagnostics owner;
        private readonly State state;
        private readonly State? parent;
        private bool completed;

        internal RequestScope(RequestDiagnostics owner, State state, State? parent)
        {
            this.owner = owner;
            this.state = state;
            this.parent = parent;
        }

        public void Complete(int status, string? resultCode, bool stream, bool aborted)
        {
            if (completed) return;
            completed = true;
            owner.current.Value = parent;

            var record = new RequestDiagnosticRecord
            {
                RequestId = state.RequestId,
                Method = state.Method,
                Route = state.Route,
                Service = state.Service,
                Operation = state.Operation,
                Status = status,
                ResultCode = state.ResultCode ?? resultCode ?? (status >= 400 ? "HTTP_" + status : "OK"),
                ElapsedMs = Stopwatch.GetElapsedTime(state.StartedAt).TotalMilliseconds,
                OpenMs = state.OpenMicroseconds / 1000d,
                BeginMs = state.BeginMicroseconds / 1000d,
                SaveMs = state.SaveMicroseconds / 1000d,
                CommitMs = state.CommitMicroseconds / 1000d,
                Busy = Interlocked.Read(ref state.BusyCount),
                Locked = Interlocked.Read(ref state.LockedCount),
                Stream = stream,
                Aborted = aborted
            };

            if (record.Stream) owner.WriteStream(record);
            else if (ShouldEmit(record)) owner.WriteRequest(record);
        }

        public void Dispose()
        {
            if (completed) return;
            completed = true;
            owner.current.Value = parent;
        }
    }

    internal sealed class State(string requestId, string method, string route, long startedAt)
    {
        public string RequestId { get; } = requestId;

        public string Method { get; } = method;

        public string Route { get; } = route;

        public string? Service { get; set; }

        public string? Operation { get; set; }

        public long StartedAt { get; } = startedAt;

        public string? ResultCode { get; set; }

        public long OpenMicroseconds = 0;

        public long BeginMicroseconds = 0;

        public long SaveMicroseconds = 0;

        public long CommitMicroseconds = 0;

        public long BusyCount = 0;

        public long LockedCount = 0;
    }
}
