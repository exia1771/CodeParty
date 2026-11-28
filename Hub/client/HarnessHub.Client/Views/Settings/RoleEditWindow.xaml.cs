using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

/// <summary>
/// "编辑角色 / 新建角色", owned by the "全部设置" window. The view model holds the draft and the save;
/// this window only handles focus, Esc and the close question.
/// </summary>
public partial class RoleEditWindow : Window
{
    private readonly RoleEditorViewModel editor;

    public RoleEditWindow(RoleEditorViewModel editor)
    {
        InitializeComponent();
        this.editor = editor;
        DataContext = editor;

        // Tall enough for the form; on a small or highly scaled screen it fits the work area and stays resizable.
        Height = Math.Min(editor.IsCreate ? 800 : 740, SystemParameters.WorkArea.Height - 48);

        // Esc closes (asking first when something is unsaved). While the IME composes, the key arrives as ImeProcessed.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.CaretIndex = NameBox.Text.Length;
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            editor.CloseRequested -= Close;
            editor.PropertyChanged -= OnEditorChanged;
            editor.Closed();
        };
        editor.CloseRequested += Close;
        editor.PropertyChanged += OnEditorChanged;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!editor.TryClose())
        {
            e.Cancel = true;
            return;
        }
        OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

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
