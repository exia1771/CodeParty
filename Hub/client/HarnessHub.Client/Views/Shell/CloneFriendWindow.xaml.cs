using System.ComponentModel;
using System.Windows;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;

namespace HarnessHub.Client.Views.Shell;

public partial class CloneFriendWindow : Window
{
    public CloneFriendWindow(CloneFriendViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.Cloned += OnCloned;
        Loaded += (_, _) => _ = viewModel.LoadAsync();
        Closed += (_, _) => viewModel.Cloned -= OnCloned;
    }

    public static CloneFriendWindow? Open(Window? owner, GroupViewModel group, MemberViewModel member)
    {
        if (group.CreateCloneFriendViewModel(member) is not { } model) return null;
        var window = new CloneFriendWindow(model);
        if (owner is not null && owner.IsLoaded)
        {
            window.Owner = owner;
            window.ShowActivated = owner.ShowActivated;
        }
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
        return window;
    }

    private void OnCloned(FriendCloneResult _) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
