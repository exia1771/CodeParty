using System.Windows.Controls;

namespace HarnessHub.Client.Views.Shell;

public partial class DeleteConfirmDialog : UserControl
{
    public DeleteConfirmDialog()
    {
        InitializeComponent();
    }

    /// <summary>Cancel, not delete, takes the focus, so a stray Enter cannot delete anything.</summary>
    public void FocusFirst() => CancelButton.Focus();
}
