using System.ComponentModel;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

public partial class RoleEditWindow : SettingsEditorPopup
{
    private readonly RoleEditorViewModel editor;

    public RoleEditWindow(RoleEditorViewModel editor)
    {
        InitializeComponent();
        this.editor = editor;
        DataContext = editor;

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.CaretIndex = NameBox.Text.Length;
        };
        Closing += (_, args) => args.Cancel = editor.IsBusy || !editor.TryClose();
        Closed += (_, _) =>
        {
            editor.CloseRequested -= Close;
            editor.PropertyChanged -= OnEditorChanged;
            editor.Closed();
        };
        editor.CloseRequested += Close;
        editor.PropertyChanged += OnEditorChanged;
    }

    /// <summary>The close question takes the focus to "继续编辑"; answering it puts the focus back in the form.</summary>
    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RoleEditorViewModel.IsConfirmingDiscard))
        {
            return;
        }

        if (editor.IsConfirmingDiscard)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => KeepEditingButton.Focus());
        }
        else if (KeepEditingButton.IsKeyboardFocused)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => NameBox.Focus());
        }
    }
}
