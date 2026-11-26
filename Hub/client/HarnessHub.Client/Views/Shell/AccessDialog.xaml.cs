using System.Windows.Controls;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class AccessDialog : UserControl
{
    public AccessDialog()
    {
        InitializeComponent();
    }

    public void FocusFirst()
    {
        if (DataContext is MainWindowViewModel { Access.HasToken: true })
        {
            TokenBox.Focus();
            TokenBox.SelectAll();
            return;
        }

        GenerateButton.Focus();
    }
}
