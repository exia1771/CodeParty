namespace HarnessHub.Client.Views;

/// <summary>How the main window splits its width this time.</summary>
/// <param name="RailDocked">The expanded conversation list takes its own column.</param>
/// <param name="RailOverlay">The user expanded the list while the window is too narrow: it floats over the chat.</param>
/// <param name="RightDocked">全景 / 资源 sits beside the chat; otherwise it opens as a dialog (or is hidden).</param>
public readonly record struct ShellLayoutPlan(bool RailDocked, bool RailOverlay, double RailWidth, bool RightDocked, double RightWidth, bool IsCompact)
{
    /// <summary>The detail column alone; RailWidth also includes the permanent avatar track.</summary>
    public double RailDetailWidth => RailDocked ? RailWidth - ShellLayout.RailCollapsedWidth : 0;
}

/// <summary>
/// The main window's responsive rules (2026-11-04 user: "允许自由拉伸，至少能够显示中间区域，指定最低宽高，
/// 最小情况不能影响正常会话，右侧可以隐藏"). The chat column never gets narrower than
/// <see cref="ChatMinWidth"/>: when its width budget runs out the detail list floats beside the permanent track; below
/// <see cref="RightPanelCompactWidth"/> the right panel leaves the row (it opens as a dialog), and the user can
/// hide the right panel at any width. Pure, so the thresholds are checked without a window.
/// </summary>
public static class ShellLayout
{
    public const double WindowMinWidth = 560;
    public const double WindowMinHeight = 560;
    public const double ChatMinWidth = 420;
    public const double ChatColumnMinWidth = 320;
    public const double ChatColumnMaxWidth = 1080;
    public const double ComposerMaxWidth = 780;
    public const double ChatColumnGutter = 24;
    public const double ChatColumnRatio = 0.50;
    public const double ActivityBandRatio = 0.55;
    public const double RailCollapsedWidth = 72;
    public const double RailExpandedMinWidth = 260;
    public const double RailExpandedMaxWidth = 480;
    public const double RightMinWidth = 300;
    public static double PreferredColumnWidth(double referenceArea) =>
        double.IsFinite(referenceArea) && referenceArea > 0
            ? Math.Floor(Math.Min(ChatColumnMaxWidth, Math.Max(ChatColumnMinWidth, referenceArea - 2 * ChatColumnGutter)))
            : ChatColumnMinWidth;

    public static double PreferredActivityWidth(double referenceArea) => PreferredWidth(referenceArea, ActivityBandRatio);

    private static double PreferredWidth(double referenceArea, double ratio) =>
        double.IsFinite(referenceArea) && referenceArea > 0
            ? Math.Floor(referenceArea * ratio)
            : ChatColumnMinWidth;

    /// <summary>Reserve chat reading width before docking the expanded rail; small windows keep their usable remainder.</summary>
    public static double ChatWidthBudget(double width, double permanentRailWidth = RailCollapsedWidth)
    {
        var available = Math.Max(ChatMinWidth, width - permanentRailWidth);
        return Math.Min(available, Math.Max(ChatMinWidth, PreferredActivityWidth(available) + 2 * 56));
    }

    public static double RightWidthLimit(double width, double leftWidth, double permanentRailWidth = RailCollapsedWidth) =>
        Math.Max(0, Math.Min(width / 2, width - leftWidth - ChatWidthBudget(width, permanentRailWidth)));

    /// <summary>Conservative width reference for the detail list; Plan checks its actual width budget.</summary>
    public const double RailAutoCollapseWidth = 900;

    /// <summary>Below this the right panel (全景 / 资源) is not docked; it opens as a dialog from the header toggle.</summary>
    public const double RightPanelCompactWidth = 988;

    public static ShellLayoutPlan Plan(double width, bool railExpanded, double railWidth, bool rightPreferred, double rightWidth, bool rightAvailable = true)
    {
        var compact = width < RightPanelCompactWidth;
        // 2026-11-24: The three overview tiles float over the chat area rather than reserving a docked column,
        // so showing or hiding them never changes chat width or the left rail's docking budget.
        var detailBudget = width - RailCollapsedWidth - ChatWidthBudget(width);
        var railDocked = railExpanded && detailBudget >= RailExpandedMinWidth;
        var detail = railDocked
            ? Math.Clamp(railWidth, RailExpandedMinWidth, Math.Min(RailExpandedMaxWidth, detailBudget))
            : 0;
        var rail = RailCollapsedWidth + detail;

        return new ShellLayoutPlan(railDocked, railExpanded && !railDocked, rail, RightDocked: false, RightWidth: 0, compact);
    }
}
