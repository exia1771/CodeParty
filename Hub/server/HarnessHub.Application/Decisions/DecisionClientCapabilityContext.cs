namespace HarnessHub.Application.Decisions;

/// <summary>
/// Per-request capability flag indicating whether the desktop caller understands free-text
/// <c>target_text</c> / <c>unbound</c> Decision rule targets. Direct in-process callers default to true.
/// </summary>
public static class DecisionClientCapabilityContext
{
    private static readonly AsyncLocal<bool?> Current = new();

    public static bool SupportsRuleTargets => Current.Value ?? true;

    public static IDisposable BeginScope(bool supportsRuleTargets)
    {
        var previous = Current.Value;
        Current.Value = supportsRuleTargets;
        return new Scope(previous);
    }

    private sealed class Scope(bool? previous) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Current.Value = previous;
        }
    }
}
