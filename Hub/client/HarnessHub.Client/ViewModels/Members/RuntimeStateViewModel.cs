using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// One reported runtime snapshot (a run or a sub-agent), formatted for display.
/// Values come from the reporter as-is; nothing here sums, estimates or fills gaps.
/// </summary>
public abstract class RuntimeStateViewModel : ObservableObject
{
    private bool isTokenDetailExpanded;

    protected RuntimeStateViewModel(RuntimeSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public RuntimeSnapshot Snapshot { get; }

    public string ModelName => (Snapshot.Model.DisplayName ?? Snapshot.Model.Id) is { } name
        ? HarnessHub.Client.Presentation.ModelLabel.Of(Snapshot.Model.Provider, name)
        : Loc.T("Usage.0124");

    public string ModelBasisText => MetricText.ModelBasisLabel(Snapshot.Model.Basis);

    public bool IsModelConfiguredOnly => Snapshot.Model.Basis != ModelBasis.Effective;

    public string? ConfiguredModelNote => Snapshot.ConfiguredModelName is { } configured && configured != ModelName
        ? Loc.F("Member.0108", configured)
        : null;

    public string ReasoningText => MetricText.ReasoningText(Snapshot.Reasoning);

    /// <summary>Model name with its basis, so a configured or unconfirmed value never reads as effective.</summary>
    public string ModelLabel => Snapshot.Model.Basis switch
    {
        ModelBasis.Configured => Loc.F("Usage.0028", ModelName),
        ModelBasis.Unknown => Loc.F("Usage.0029", ModelName),
        _ => ModelName
    };

    public string ModelSummary => Snapshot.Reasoning.Basis is ReasoningBasis.Unsupported or ReasoningBasis.NotApplicable
        || Snapshot.Reasoning.EffortRaw is null
        ? Loc.F("Member.0472", ModelLabel, ReasoningText)
        : $"{ModelLabel} · {ReasoningText}";

    public string ActivityText => MetricText.ActivityLabel(Snapshot.Activity.State);

    public string? ActivitySummary => Snapshot.Activity.Summary;

    /// <summary>What it is doing; when the reporter went silent it reads as the last report, not as live.</summary>
    public string ActivityLine
    {
        get
        {
            var line = ActivitySummary is null ? ActivityText : $"{ActivityText} · {ActivitySummary}";
            return Snapshot.IsUnavailable ? Loc.F("Member.0473", line) : line;
        }
    }

    public string ContextText => MetricText.ContextShort(Snapshot.Context);

    public double? ContextRatio => MetricText.ContextRatio(Snapshot.Context);

    public bool HasContextRatio => ContextRatio is not null;

    /// <summary>Bar value; the bar caps at 100% while the text keeps the real numbers.</summary>
    public double ContextRatioValue => Math.Min(1d, ContextRatio ?? 0);

    public string ContextPercentText => MetricText.ContextPercent(Snapshot.Context);

    /// <summary>Value for <see cref="Controls.ContextRing"/>: NaN when the receiver reported no comparable ratio (track only, never a fake 0%).</summary>
    public double ContextRingValue => ContextRatio is { } ratio ? Math.Min(1d, ratio) : double.NaN;

    /// <summary>Text inside a small context ring: percent ("≈" when approximate), or "?" when there is no comparable ratio.</summary>
    public string ContextBadgeText => ContextRatio is { } ratio
        ? (MetricText.IsContextApproximate(Snapshot.Context) ? "≈" : string.Empty) + (ratio is > 0 and < 0.01 ? "<1%" : $"{Math.Round(ratio * 100)}%")
        : "?";

    public string ContextAccessibleText => HasContextRatio ? Loc.F("Member.0474", ContextText, ContextPercentText) : Loc.F("Member.0189", ContextText);

    public bool IsContextOverWindow => Snapshot.Context.UsedTokens.Value is { } used
        && Snapshot.Context.WindowTokens.Value is { } window && used > window;

    public string ContextDetail
    {
        get
        {
            var parts = new List<string>
            {
                Loc.F("Member.0475", MetricText.TokensFull(Snapshot.Context.UsedTokens)),
                Snapshot.Context.WindowTokens.Value is null
                    ? Loc.T("Member.0476")
                    : Loc.F("Member.0477", MetricText.TokensFull(new CounterValue { Value = Snapshot.Context.WindowTokens.Value, Quality = Snapshot.Context.WindowTokens.Quality }))
            };
            if (Snapshot.Context.WindowTokens.Quality == MetricQuality.Configured)
            {
                parts.Add(Loc.T("Member.0478"));
            }
            else if (Snapshot.Context.WindowTokens.Quality == MetricQuality.Estimated ||
                     Snapshot.Context.Basis == ContextBasis.EstimatedWindow && !MetricText.UsesCodexContextBaseline(Snapshot.Context))
            {
                parts.Add(Loc.T("Member.0479"));
            }

            if (MetricText.UsesCodexContextBaseline(Snapshot.Context) && HasContextRatio)
            {
                parts.Add(Loc.T("Member.0480"));
            }

            if (Snapshot.Context.Basis == ContextBasis.Unknown && Snapshot.Context.WindowTokens.Value is not null)
            {
                parts.Add(Loc.T("Member.0481"));
            }

            if (Snapshot.Context.CompactionCount is { } compactions)
            {
                parts.Add(Loc.F("Member.0482", compactions));
            }

            return string.Join(" · ", parts);
        }
    }

    public string? ContextPublicSummary => Snapshot.Context.PublicSummary;

    public string InputText => MetricText.Tokens(Snapshot.Usage.InputTokens);

    public string OutputText => MetricText.Tokens(Snapshot.Usage.OutputTokens);

    public string InputFullText => MetricText.TokensFull(Snapshot.Usage.InputTokens);

    public string OutputFullText => MetricText.TokensFull(Snapshot.Usage.OutputTokens);

    public string CachedInputText => MetricText.TokensFull(Snapshot.Usage.CachedInputTokens);

    public string ReasoningOutputText => MetricText.TokensFull(Snapshot.Usage.ReasoningOutputTokens);

    public string UsageCoverageText => MetricText.CoverageLabel(Snapshot.Usage.Coverage);

    public string UsageLine => Loc.F("Usage.0091", InputText, OutputText);

    public bool IsTokenDetailExpanded
    {
        get => isTokenDetailExpanded;
        set => SetProperty(ref isTokenDetailExpanded, value);
    }

    public string CostText => MetricText.Cost(Snapshot.Cost);

    public string CostQualityText => MetricText.QualityLabel(Snapshot.Cost.Quality);

    public string CostCoverageText => MetricText.CoverageLabel(Snapshot.Cost.Coverage);

    public string? CostBasis => Snapshot.Cost.Basis;

    public string? CostCompletenessText => Snapshot.CostCompleteness switch
    {
        CostCompleteness.Partial => Loc.T("Member.0483"),
        CostCompleteness.Complete => Loc.T("Member.0484"),
        _ => null
    };

    public string SourceText => Snapshot.Source ?? Loc.T("Member.0485");

    public bool IsStale => Snapshot.IsStale;

    public bool IsUnavailable => Snapshot.IsUnavailable;

    public string UpdatedText => Snapshot.ObservedAt is { } observedAt ? MetricText.UpdatedAt(observedAt, Snapshot.IsStale) : Loc.T("Member.0282");
}

public enum CostCompleteness
{
    NotStated,
    Complete,
    Partial
}

/// <summary>Presentation input for one reported snapshot, built from the shared telemetry records.</summary>
public sealed record RuntimeSnapshot
{
    public required RuntimeModel Model { get; init; }

    public string? ConfiguredModelName { get; init; }

    public required RuntimeReasoning Reasoning { get; init; }

    public required RuntimeActivity Activity { get; init; }

    public required RuntimeContext Context { get; init; }

    public required RuntimeUsage Usage { get; init; }

    public required RuntimeCost Cost { get; init; }

    public CostCompleteness CostCompleteness { get; init; }

    public required ChildrenVisibility ChildrenVisibility { get; init; }

    /// <summary>When the reporter observed these values; null when nothing has been reported yet.</summary>
    public DateTimeOffset? ObservedAt { get; init; }

    public bool IsStale { get; init; }

    /// <summary>The reporter stopped answering; the values are the last ones received.</summary>
    public bool IsUnavailable { get; init; }

    public string? Source { get; init; }
}
