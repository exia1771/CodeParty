using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Views.Shell;

namespace HarnessHub.Client.Views.Settings;

/// <summary>Shared in-window host for settings editors and the group rule editor.</summary>
public class SettingsEditorPopup : PopupSurface
{
    public SettingsEditorPopup()
    {
        Resources.MergedDictionaries.Add(new SettingsEditorCardResources());
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (_, args) =>
        {
            args.Handled = true;
            Close();
        }));
        SetResourceReference(BackgroundProperty, "Brush.Scrim");
        SetResourceReference(ForegroundProperty, "Brush.Text");
        SetResourceReference(FontFamilyProperty, "Font.Menu");
        UseLayoutRounding = true;
    }

    public void Show(Window owner)
    {
        if (!IsOpen && Content is SettingsEditorCard card)
            Motion.AttachDialog(this, card);
        ShowSurface(owner);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        // Let the dropdown's own window finish handling its key before dismissing this form.
        if (e.OriginalSource is Visual source && PresentationSource.FromVisual(source) != PresentationSource.FromVisual(this))
            return;
        e.Handled = true;
        if (e.IsRepeat) return;

        // The editable suggestion field has a TextBox inside its ComboBox.
        for (var current = Keyboard.FocusedElement as Visual; current is not null && current != this;
             current = VisualTreeHelper.GetParent(current) as Visual)
        {
            if (current is ComboBox { IsDropDownOpen: true } combo)
            {
                combo.IsDropDownOpen = false;
                return;
            }
        }
        Close();
    }
}
