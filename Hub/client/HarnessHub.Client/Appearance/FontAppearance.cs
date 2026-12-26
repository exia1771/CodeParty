using System.Windows;
using System.Windows.Media;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Appearance;

/// <summary>
/// Projects the three font preferences (menu / chat body / timeline body) and their derived
/// reading-hierarchy sizes into <see cref="Application.Resources"/> so every open window,
/// control, and detached popup updates in place without touching the immutable base font keys
/// (<c>Font.Ui</c>, <c>Font.Display</c>, <c>Font.Mention</c>, <c>Font.Icon</c>, <c>Font.Code</c>).
/// </summary>
public static class FontAppearance
{
    public static event EventHandler? Applied;

    public static void Apply(SettingsViewModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Application.Current is not { } app) return;

        var useChatFontForComposer = settings.UseChatFontForComposer;

        var resources = app.Resources;
        var ui = (FontFamily)app.FindResource("Font.Ui");
        var display = (FontFamily)app.FindResource("Font.Display");

        var menuFont = settings.MenuFont.Resolve(ui);
        var menuDisplayFont = settings.MenuFont.Resolve(display);
        var chatFont = settings.ChatFont.Resolve(ui);
        var timelineFont = settings.TimelineFont.Resolve(ui);

        SetFont(resources, "Font.Menu", menuFont);
        SetFont(resources, "Font.MenuDisplay", menuDisplayFont);
        SetFont(resources, "Font.ChatBody", chatFont);
        SetFont(resources, "Font.TimelineBody", timelineFont);

        var m = settings.MenuFont.Size;
        SetDouble(resources, "Size.Menu9", Math.Max(7.0, m - 4.0));
        SetDouble(resources, "Size.MenuMicro", Math.Max(7.5, m - 3.5));
        SetDouble(resources, "Size.MenuBadge", Math.Max(8.0, m - 3.0));
        SetDouble(resources, "Size.MenuTiny", Math.Max(8.0, m - 2.5));
        SetDouble(resources, "Size.MenuSmall", Math.Max(8.5, m - 2.0));
        SetDouble(resources, "Size.MenuCompact", Math.Max(9.0, m - 1.5));
        var menuCaption = Math.Max(10.0, m - 0.5);
        SetDouble(resources, "Size.MenuSub", Math.Max(9.5, m - 1.0));
        SetDouble(resources, "Size.MenuCaption", menuCaption);
        SetDouble(resources, "Line.MenuCaption", Math.Round(menuCaption * 1.52));
        SetDouble(resources, "Size.Menu", m);
        SetDouble(resources, "Line.Menu", Math.Round(m * 1.6));
        SetDouble(resources, "Size.MenuBody", m + 0.5);
        SetDouble(resources, "Size.MenuMedium", m + 1.0);
        SetDouble(resources, "Line.MenuBody", Math.Round((m + 1.0) * 1.5));
        SetDouble(resources, "Size.MenuLead", m + 1.5);
        SetDouble(resources, "Size.MenuSubtitle", m + 2.0);
        SetDouble(resources, "Size.MenuHeading", m + 2.5);
        SetDouble(resources, "Size.MenuLarge", m + 3.0);
        SetDouble(resources, "Size.MenuLargePlus", m + 3.5);
        SetDouble(resources, "Size.MenuTitle", m + 4.0);
        SetDouble(resources, "Size.MenuMetric", m + 5.0);
        SetDouble(resources, "Size.MenuPageTitle", m + 5.5);
        SetDouble(resources, "Size.MenuSectionTitle", m + 7.0);
        SetDouble(resources, "Size.MenuHero", m + 9.0);
        SetDouble(resources, "Size.MenuHeroLarge", m + 10.0);
        SetDouble(resources, "Size.MenuDisplay", m + 11.0);
        SetDouble(resources, "Size.MenuKpi", m + 12.0);
        SetDouble(resources, "Size.MenuKpiLarge", m + 13.0);

        // Shared WorkTimelineTokens default scale follows MenuFont.
        SetDouble(resources, "WorkTimeline.Font.Small", Math.Max(8.0, m - 2.5));
        SetDouble(resources, "WorkTimeline.Font.Caption", Math.Max(8.5, m - 2.0));
        SetDouble(resources, "WorkTimeline.Font.Code", Math.Max(9.0, m - 1.5));
        SetDouble(resources, "WorkTimeline.Font.Body", Math.Max(9.5, m - 1.0));
        SetDouble(resources, "WorkTimeline.Font.Title", Math.Max(10.0, m - 0.5));

        var c = settings.ChatFont.Size;
        SetDouble(resources, "Size.ChatBodySub", Math.Max(9.0, c - 3.5));
        SetDouble(resources, "Size.ChatBodySmall", Math.Max(9.5, c - 2.5));
        SetDouble(resources, "Size.ChatBodyCaption", Math.Max(10.0, c - 2.0));
        SetDouble(resources, "Size.ChatBodyCode", Math.Max(10.0, c - 1.5));
        SetDouble(resources, "Line.ChatBodyCode", Math.Round(Math.Max(10.0, c - 1.5) * 1.46));
        SetDouble(resources, "Size.ChatBodyCompact", Math.Max(10.5, c - 1.0));
        SetDouble(resources, "Size.ChatBodyMedium", Math.Max(11.0, c - 0.5));
        SetDouble(resources, "Size.ChatBody", c);
        SetDouble(resources, "Line.ChatBody", Math.Round(c * 1.6));

        var t = settings.TimelineFont.Size;
        SetDouble(resources, "Size.TimelineBadge", Math.Max(8.0, t - 3.0));
        SetDouble(resources, "Size.TimelineTiny", Math.Max(8.0, t - 2.5));
        SetDouble(resources, "Size.TimelineSmall", Math.Max(8.5, t - 2.0));
        SetDouble(resources, "Size.TimelineCompact", Math.Max(9.0, t - 1.5));
        SetDouble(resources, "Size.TimelineSub", Math.Max(9.5, t - 1.0));
        SetDouble(resources, "Size.TimelineCaption", Math.Max(10.0, t - 0.5));
        SetDouble(resources, "Size.TimelineBody", t);
        SetDouble(resources, "Line.TimelineBody", Math.Round(t * 1.6));
        SetDouble(resources, "Size.TimelineBodyLarge", t + 0.5);
        SetDouble(resources, "Size.TimelineMedium", t + 1.0);
        SetDouble(resources, "Size.TimelineName", t + 2.0);

        var composerSize = useChatFontForComposer ? c : m + 0.5;
        SetFont(resources, "Font.Composer", useChatFontForComposer ? chatFont : menuFont);
        SetDouble(resources, "Size.Composer", composerSize);
        SetDouble(resources, "Line.Composer", Math.Round(composerSize * 1.6));
        SetDouble(resources, "Size.ComposerHint", useChatFontForComposer ? Math.Max(10.0, c - 0.5) : m);

        Applied?.Invoke(null, EventArgs.Empty);
    }

    private static void SetFont(ResourceDictionary resources, string key, FontFamily font)
    {
        if (!ReferenceEquals(resources[key], font))
            resources[key] = font;
    }

    private static void SetDouble(ResourceDictionary resources, string key, double value)
    {
        if (!Equals(resources[key], value))
            resources[key] = value;
    }
}
