namespace HarnessHub.Client.Controls;

/// <summary>Semantic color swatch role for structured chart tooltip legend items.</summary>
public enum ChartSwatchRole
{
    None,
    Input,
    Output,
    AccentStrong,
    Cost,
    CacheRead,
    Neutral
}

/// <summary>One legend + value row rendered inside a chart hover tooltip card.</summary>
public sealed record ChartTooltipEntry(
    string Label,
    string Value,
    ChartSwatchRole Swatch = ChartSwatchRole.None,
    string? Detail = null,
    bool IsMuted = false,
    bool IsEmphasized = false);

/// <summary>Structured tooltip content (title, optional status badge, legend-keyed values, optional footer).</summary>
public sealed record ChartTooltipModel(
    string Title,
    string? Badge,
    IReadOnlyList<ChartTooltipEntry> Entries,
    string? Footer = null,
    bool IsWarningBadge = false);
