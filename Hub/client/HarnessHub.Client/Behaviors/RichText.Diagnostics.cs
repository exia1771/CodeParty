using System.Diagnostics;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    // Test-only opt-in. There is no logging, document text, path, identity or product UI in these diagnostics.
    private static volatile bool renderDiagnosticsEnabled;
    internal static bool RenderDiagnosticsEnabled { get => renderDiagnosticsEnabled; set => renderDiagnosticsEnabled = value; }
    internal enum RenderMetric { Parse, Tokens, InitialChunk, AppendChunk, LongMeasure, LongArrange }
    internal readonly record struct RenderDiagnosticStamp(long Started, int Epoch, int SourceCharacters);
    internal sealed record RenderTimingSnapshot(long Count, double TotalMs, double MaxMs, long MaxStartedTicks, int MaxSourceCharacters);
    internal sealed record RenderDiagnosticsSnapshot(
        RenderTimingSnapshot Parse, RenderTimingSnapshot Tokens, RenderTimingSnapshot InitialChunk,
        RenderTimingSnapshot AppendChunk, RenderTimingSnapshot LongMeasure, RenderTimingSnapshot LongArrange,
        long PendingControls, long PeakPendingControls, long WaitingFirstChunk, long CompletedControls, long CanceledControls, long FailedControls);

    private sealed class RenderMetricCounter
    {
        public long Count, TotalTicks, MaxTicks, MaxStarted;
        public int MaxSourceCharacters;
    }
    private static RenderMetricCounter[] renderMetricCounters = Enumerable.Range(0, 6).Select(_ => new RenderMetricCounter()).ToArray();
    private static int renderDiagnosticEpoch;
    private static long diagnosticPending, diagnosticPeakPending, diagnosticWaitingFirst, diagnosticCompleted, diagnosticCanceled, diagnosticFailed;

    internal static void ResetRenderDiagnostics()
    {
        // A parse that began in an earlier run cannot contaminate the next benchmark's counters.
        Interlocked.Increment(ref renderDiagnosticEpoch);
        renderMetricCounters = Enumerable.Range(0, 6).Select(_ => new RenderMetricCounter()).ToArray();
        Interlocked.Exchange(ref diagnosticPending, 0);
        Interlocked.Exchange(ref diagnosticPeakPending, 0);
        Interlocked.Exchange(ref diagnosticWaitingFirst, 0);
        Interlocked.Exchange(ref diagnosticCompleted, 0);
        Interlocked.Exchange(ref diagnosticCanceled, 0);
        Interlocked.Exchange(ref diagnosticFailed, 0);
    }

    internal static RenderDiagnosticsSnapshot GetRenderDiagnostics()
    {
        var counters = renderMetricCounters;
        RenderTimingSnapshot Snapshot(RenderMetric kind)
        {
            var counter = counters[(int)kind];
            lock (counter)
                return new(Interlocked.Read(ref counter.Count), Interlocked.Read(ref counter.TotalTicks) * 1000d / Stopwatch.Frequency,
                    counter.MaxTicks * 1000d / Stopwatch.Frequency, counter.MaxStarted, counter.MaxSourceCharacters);
        }
        return new(Snapshot(RenderMetric.Parse), Snapshot(RenderMetric.Tokens), Snapshot(RenderMetric.InitialChunk),
            Snapshot(RenderMetric.AppendChunk), Snapshot(RenderMetric.LongMeasure), Snapshot(RenderMetric.LongArrange),
            Interlocked.Read(ref diagnosticPending), Interlocked.Read(ref diagnosticPeakPending), Interlocked.Read(ref diagnosticWaitingFirst),
            Interlocked.Read(ref diagnosticCompleted), Interlocked.Read(ref diagnosticCanceled), Interlocked.Read(ref diagnosticFailed));
    }

    private static RenderDiagnosticStamp BeginRenderDiagnostic(int sourceCharacters) => !renderDiagnosticsEnabled ? default
        : new(Stopwatch.GetTimestamp(), Volatile.Read(ref renderDiagnosticEpoch), sourceCharacters);

    private static void EndRenderDiagnostic(RenderMetric kind, RenderDiagnosticStamp stamp)
    {
        if (stamp.Started == 0) return;
        var counters = renderMetricCounters;
        if (stamp.Epoch != Volatile.Read(ref renderDiagnosticEpoch)) return;
        var elapsed = Stopwatch.GetTimestamp() - stamp.Started;
        var counter = counters[(int)kind];
        Interlocked.Increment(ref counter.Count);
        Interlocked.Add(ref counter.TotalTicks, elapsed);
        if (elapsed <= Interlocked.Read(ref counter.MaxTicks)) return;
        lock (counter)
        {
            if (elapsed <= counter.MaxTicks) return;
            counter.MaxTicks = elapsed;
            counter.MaxStarted = stamp.Started;
            counter.MaxSourceCharacters = stamp.SourceCharacters;
        }
    }

    internal static RenderDiagnosticStamp BeginLongMeasureDiagnostic(SelectableMessage body)
    {
        if (!renderDiagnosticsEnabled) return default;
        var characters = (GetText(body) ?? body.Text)?.Length ?? 0;
        return characters > ProgressiveFirstCharacters ? BeginRenderDiagnostic(characters) : default;
    }
    internal static void EndLongMeasureDiagnostic(RenderDiagnosticStamp stamp) => EndRenderDiagnostic(RenderMetric.LongMeasure, stamp);
    internal static void EndLongArrangeDiagnostic(RenderDiagnosticStamp stamp) => EndRenderDiagnostic(RenderMetric.LongArrange, stamp);

    private static void StartLongRenderDiagnostic(RenderState state)
    {
        if (!renderDiagnosticsEnabled) return;
        state.DiagnosticEpoch = Volatile.Read(ref renderDiagnosticEpoch);
        state.DiagnosticPending = state.DiagnosticWaitingFirst = true;
        var pending = Interlocked.Increment(ref diagnosticPending);
        Interlocked.Increment(ref diagnosticWaitingFirst);
        var peak = Interlocked.Read(ref diagnosticPeakPending);
        while (pending > peak)
        {
            var previous = Interlocked.CompareExchange(ref diagnosticPeakPending, pending, peak);
            if (previous == peak) break;
            peak = previous;
        }
    }
    private static void FirstChunkDiagnostic(RenderState state)
    {
        if (!state.DiagnosticWaitingFirst) return;
        state.DiagnosticWaitingFirst = false;
        if (state.DiagnosticEpoch == Volatile.Read(ref renderDiagnosticEpoch)) Interlocked.Decrement(ref diagnosticWaitingFirst);
    }
    private static void StopLongRenderDiagnostic(RenderState state, bool completed = false, bool failed = false)
    {
        if (!state.DiagnosticPending) return;
        state.DiagnosticPending = false;
        FirstChunkDiagnostic(state);
        if (state.DiagnosticEpoch != Volatile.Read(ref renderDiagnosticEpoch)) return;
        Interlocked.Decrement(ref diagnosticPending);
        if (completed) Interlocked.Increment(ref diagnosticCompleted);
        else if (failed) Interlocked.Increment(ref diagnosticFailed);
        else Interlocked.Increment(ref diagnosticCanceled);
    }
}
