namespace HarnessHub.Application.Decisions;

/// <summary>
/// Per-request desktop support for free text and multiple bound friends. In-process callers support both.
/// </summary>
public static class DecisionClientCapabilityContext
{
    private static readonly AsyncLocal<(bool RuleTargets, bool RuleMultiTargets)?> Current = new();

    public static bool SupportsRuleTargets => Current.Value?.RuleTargets ?? true;
    public static bool SupportsRuleMultiTargets => Current.Value?.RuleMultiTargets ?? true;

    public static IDisposable BeginScope(bool supportsRuleTargets, bool supportsRuleMultiTargets = false)
    {
        var previous = Current.Value;
        Current.Value = (supportsRuleTargets, supportsRuleMultiTargets);
        return new Scope(previous);
    }

    private sealed class Scope((bool RuleTargets, bool RuleMultiTargets)? previous) : IDisposable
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
