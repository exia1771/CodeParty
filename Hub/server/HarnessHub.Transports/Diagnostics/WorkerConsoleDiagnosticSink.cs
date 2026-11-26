using HarnessHub.Application.Diagnostics;

namespace HarnessHub.Transports.Diagnostics;

/// <summary>
/// Writes the allowlisted diagnostic envelope to the tenant worker's stdout. The gateway reads
/// only lines with the protocol prefix, so ordinary framework output remains discarded.
/// </summary>
public sealed class WorkerConsoleDiagnosticSink : IRequestDiagnosticSink
{
    private readonly TextWriter output;
    private readonly object gate = new();

    public WorkerConsoleDiagnosticSink()
        : this(Console.Out)
    {
    }

    public WorkerConsoleDiagnosticSink(TextWriter output)
    {
        this.output = output;
    }

    public void WriteRequest(RequestDiagnosticRecord record) =>
        Write(WorkerDiagnosticMessage.FromRequest(record));

    public void WriteStream(RequestDiagnosticRecord record) =>
        Write(WorkerDiagnosticMessage.FromStream(record));

    public void WriteStorageBusy(StorageBusyDiagnosticRecord record) =>
        Write(WorkerDiagnosticMessage.FromStorageBusy(record));

    private void Write(WorkerDiagnosticMessage message)
    {
        try
        {
            var line = WorkerDiagnosticProtocol.Serialize(message);
            lock (gate)
            {
                output.WriteLine(line);
                output.Flush();
            }
        }
        catch
        {
            // Diagnostics must never fail the request or stop the worker.
        }
    }
}
