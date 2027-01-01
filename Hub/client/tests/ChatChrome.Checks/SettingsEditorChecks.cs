using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;

internal static class SettingsEditorChecks
{
    internal static T Require<T>(Window owner, string icon) where T : SettingsEditorPopup
    {
        Phase1MainWindowFixture.Drain();
        owner.UpdateLayout();
        if (PopupSurface.Find<T>(owner) is not { IsVisible: true, Content: SettingsEditorCard card } editor
            || Window.GetWindow(editor) != owner || owner.OwnedWindows.Count != 0
            || KeyboardNavigation.GetTabNavigation(editor) != KeyboardNavigationMode.Cycle)
            throw new InvalidOperationException($"{typeof(T).Name} must open inside the owner with a keyboard focus cycle");

        var title = AutomationProperties.GetName(editor);
        var end = card.TranslatePoint(new Point(card.ActualWidth, card.ActualHeight), editor);
        if (string.IsNullOrWhiteSpace(title)
            || card.Template.FindName("Heading", card) is not TextBlock { IsVisible: true } heading || heading.Text != title
            || card.Template.FindName("TitleIcon", card) is not HubIcon { IsVisible: true } glyph || glyph.Kind != icon
            || end.X > editor.ActualWidth + 1 || end.Y > editor.ActualHeight + 1)
            throw new InvalidOperationException($"{typeof(T).Name} caption or in-window bounds are incorrect");

        var save = ActionButton(editor, "SaveButton");
        var close = ActionButton(editor, "CloseButton");
        if (save.Content is not HubIcon { Kind: "Check" } || close.Content is not HubIcon { Kind: "Close" }
            || save.TranslatePoint(new Point(save.ActualWidth, 0), close).X >= 0)
            throw new InvalidOperationException($"{typeof(T).Name} must have separate save and close actions");
        return editor;
    }

    internal static Button ActionButton(SettingsEditorPopup editor, string name)
    {
        var card = (SettingsEditorCard)editor.Content;
        if (card.Template.FindName(name, card) is not Button { IsVisible: true, Command: not null, Focusable: true } button
            || string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)) || button.ToolTip is null)
            throw new InvalidOperationException($"{name} missing an accessible action in {editor.GetType().Name}");
        return button;
    }
}
