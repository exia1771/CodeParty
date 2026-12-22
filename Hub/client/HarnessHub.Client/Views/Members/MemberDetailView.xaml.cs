using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.Views.Members;

public partial class MemberDetailView : UserControl
{
    private INotifyPropertyChanged? hostNotifier;
    private MemberViewModel? observedMember;
    private GroupViewModel? observedGroup;

    public MemberDetailView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachAndRefresh();
        Unloaded += (_, _) => DetachAll();
    }

    public MemberDetailCardViewModel Card { get; } = new();

    public void FocusFirst() => MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsLoaded || DataContext is not null)
        {
            AttachAndRefresh();
        }
        else
        {
            DetachAll();
        }
    }

    private void AttachAndRefresh()
    {
        var nextHost = DataContext as INotifyPropertyChanged;
        if (!ReferenceEquals(hostNotifier, nextHost))
        {
            if (hostNotifier is not null) hostNotifier.PropertyChanged -= OnHostPropertyChanged;
            hostNotifier = nextHost;
            if (hostNotifier is not null) hostNotifier.PropertyChanged += OnHostPropertyChanged;
        }

        var nextMember = ResolveDetailMember(DataContext);
        var nextGroup = ResolveDetailGroup(DataContext);

        if (!ReferenceEquals(observedMember, nextMember))
        {
            if (observedMember is not null) observedMember.PropertyChanged -= OnMemberPropertyChanged;
            observedMember = nextMember;
            if (observedMember is not null) observedMember.PropertyChanged += OnMemberPropertyChanged;
        }

        if (!ReferenceEquals(observedGroup, nextGroup))
        {
            DetachGroupListeners();
            observedGroup = nextGroup;
            AttachGroupListeners();
        }

        Card.Refresh(observedMember, observedGroup, IsLoaded);
    }

    private void DetachAll()
    {
        if (hostNotifier is not null)
        {
            hostNotifier.PropertyChanged -= OnHostPropertyChanged;
            hostNotifier = null;
        }

        if (observedMember is not null)
        {
            observedMember.PropertyChanged -= OnMemberPropertyChanged;
            observedMember = null;
        }

        DetachGroupListeners();
        observedGroup = null;
        Card.Refresh(null, null);
    }

    private void AttachGroupListeners()
    {
        if (observedGroup is null) return;
        observedGroup.Work.Changed += OnWorkChanged;
        observedGroup.ViewedBranchChanged += OnBranchChanged;
        observedGroup.PropertyChanged += OnGroupChanged;
    }

    private void DetachGroupListeners()
    {
        if (observedGroup is not null)
        {
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.ViewedBranchChanged -= OnBranchChanged;
            observedGroup.PropertyChanged -= OnGroupChanged;
        }
    }

    private void OnBranchChanged() => Card.Refresh(observedMember, observedGroup, IsLoaded);

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.Members) or nameof(GroupViewModel.Branches))
            OnBranchChanged();
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or "DetailMember" or "SelectedGroup" or "DetailGroup")
        {
            AttachAndRefresh();
        }
    }

    private void OnMemberPropertyChanged(object? sender, PropertyChangedEventArgs args) =>
        Card.Refresh(observedMember, observedGroup, IsLoaded);

    private void OnWorkChanged(WorkChange _) => Card.Refresh(observedMember, observedGroup, IsLoaded);

    private void OnTurnRowClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MemberDetailTurnViewModel turn } && turn.CanExpand)
        {
            Card.ToggleTurn(turn);
            args.Handled = true;
        }
    }

    private void OnMoreActionsClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        var canRemove = ResolveCanRemove(DataContext);
        var removeCommand = ResolveRemoveCommand(DataContext);
        var member = ResolveDetailMember(DataContext);
        if (!canRemove || removeCommand is null || member is null) return;

        var menu = button.ContextMenu ?? new ContextMenu();
        menu.Items.Clear();

        var removeItem = new MenuItem
        {
            Header = Loc.T("Member.0562"),
            Command = removeCommand,
            CommandParameter = member,
            Icon = new HubIcon { Kind = "Trash", Width = 14, Height = 14 }
        };
        removeItem.SetResourceReference(ForegroundProperty, "Brush.Danger");
        AutomationProperties.SetName(removeItem, Loc.T("Member.0563"));
        menu.Items.Add(removeItem);

        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        args.Handled = true;
    }

    private static MemberViewModel? ResolveDetailMember(object? host) => host switch
    {
        null => null,
        MainWindowViewModel main => main.DetailMember,
        ChatWindowViewModel chat => chat.DetailMember,
        _ => TypeDescriptor.GetProperties(host)["DetailMember"]?.GetValue(host) as MemberViewModel
    };

    private static GroupViewModel? ResolveDetailGroup(object? host) => host switch
    {
        null => null,
        IChatHost chatHost => chatHost.SelectedGroup,
        _ => TypeDescriptor.GetProperties(host)["DetailGroup"]?.GetValue(host) as GroupViewModel
            ?? TypeDescriptor.GetProperties(host)["SelectedGroup"]?.GetValue(host) as GroupViewModel
    };

    private static bool ResolveCanRemove(object? host) => host switch
    {
        null => false,
        MainWindowViewModel main => main.CanRemoveDetailMember,
        ChatWindowViewModel chat => chat.CanRemoveDetailMember,
        _ => TypeDescriptor.GetProperties(host)["CanRemoveDetailMember"]?.GetValue(host) is true
    };

    private static ICommand? ResolveRemoveCommand(object? host) => host switch
    {
        null => null,
        MainWindowViewModel main => main.RemoveFromGroupCommand,
        ChatWindowViewModel chat => chat.RemoveFromGroupCommand,
        _ => TypeDescriptor.GetProperties(host)["RemoveFromGroupCommand"]?.GetValue(host) as ICommand
    };
}
