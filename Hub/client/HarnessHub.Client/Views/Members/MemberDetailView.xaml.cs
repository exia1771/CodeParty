using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;

namespace HarnessHub.Client.Views.Members;

public partial class MemberDetailView : UserControl
{
    private INotifyPropertyChanged? hostNotifier;
    private MemberViewModel? observedMember;
    private GroupViewModel? observedGroup;
    private Guid? branch;
    private BackgroundTaskDetailPopupHost? taskDetail;

    internal event Action? CloseRequested;

    public MemberDetailView()
    {
        InitializeComponent();
        SnapshotPopup = new MetricPopupHost(this);
        LiveRow.UseDetailLayout();
        LiveRow.MemberStatusBar.OpenRoundFlyoutRequested += OnOpenRound;
        LiveRow.MemberStatusBar.OpenSubagentRequested += OnOpenSubagent;
        LiveRow.MemberStatusBar.JumpToMessageRequested += OnJump;
        SizeChanged += (_, _) => FitSummary();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachAndRefresh();
        Unloaded += (_, _) => DetachAll();
    }

    public MemberDetailCardViewModel Card { get; } = new();
    internal MetricPopupHost SnapshotPopup { get; }

    private void OnClose(object sender, RoutedEventArgs args) => CloseRequested?.Invoke();

    private void FitSummary()
    {
        var compact = ActualWidth < 460;
        Body.Margin = compact ? new Thickness(16, 17, 16, 20) : new Thickness(24, 22, 24, 24);
        var below = ActualWidth < 340 || (ActualWidth < 510 && Card.ShowDividerAfterCost);
        Grid.SetRow(SummaryStatsCard, below ? 1 : 0);
        Grid.SetColumn(SummaryStatsCard, below ? 0 : 2);
        Grid.SetColumnSpan(SummaryStatsCard, below ? 3 : 1);
        SummaryStatsCard.Margin = below ? new Thickness(0, 12, 0, 0) : default;
    }

    // The first tab stop may be Remove from group. Start on the card itself.
    public void FocusFirst() => Focus();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsLoaded)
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
            ClosePopups();
            DetailScroll.ScrollToTop();
            if (observedMember is not null) observedMember.PropertyChanged -= OnMemberPropertyChanged;
            observedMember = nextMember;
            if (observedMember is not null) observedMember.PropertyChanged += OnMemberPropertyChanged;
        }

        if (!ReferenceEquals(observedGroup, nextGroup))
        {
            ClosePopups();
            DetachGroupListeners();
            observedGroup = nextGroup;
            LiveRow.DataContext = null;
            Card.HasLivePanel = false;
            ActivityCard.Visibility = Visibility.Collapsed;
            AttachGroupListeners();
        }

        RefreshCard();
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

        ClosePopups();
        DetachGroupListeners();
        observedGroup = null;
        LiveRow.DataContext = null;
        Card.HasLivePanel = false;
        Card.Refresh(null, null);
    }

    private void AttachGroupListeners()
    {
        if (observedGroup is null) return;
        _ = observedGroup.ChatStream;
        observedGroup.Activity.PropertyChanged += OnActivityChanged;
        observedGroup.Work.Changed += OnWorkChanged;
        observedGroup.ViewedBranchChanged += OnBranchChanged;
        observedGroup.PropertyChanged += OnGroupChanged;
    }

    private void DetachGroupListeners()
    {
        if (observedGroup is not null)
        {
            observedGroup.Activity.PropertyChanged -= OnActivityChanged;
            observedGroup.Activity.SetShown(this, false);
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.ViewedBranchChanged -= OnBranchChanged;
            observedGroup.PropertyChanged -= OnGroupChanged;
        }
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        // The activity bar raises HasRows after reconciling the entire roster.
        if (args.PropertyName == nameof(ActivityBarViewModel.HasRows) && SyncActivity()) RefreshCard();
    }

    private void OnBranchChanged() => RefreshCard();

    private void RefreshCard()
    {
        if (branch != observedGroup?.Branches?.ViewedBranchId)
        {
            branch = observedGroup?.Branches?.ViewedBranchId;
            ClosePopups();
        }
        SyncActivity();
        Card.Refresh(observedMember, observedGroup, IsLoaded);
        FitSummary();
    }

    private ActivityRowViewModel? ActiveRow()
    {
        if (observedGroup is not { } group || observedMember is not { } member) return null;
        var current = group.FindCurrentMember(member) ?? (member == group.DirectFriend ? member : null);
        if (current is null || current.MembershipId != member.MembershipId || current.AgentId != member.AgentId) return null;
        return group.Activity.AllRows.FirstOrDefault(row => row.Member == current && row.ShowsActiveTaskRows);
    }

    private bool SyncActivity()
    {
        var row = ActiveRow();
        if (ReferenceEquals(LiveRow.DataContext, row)) return false;
        if (SnapshotPopup.Current?.Child is ActivityFlyoutView { DataContext: ActivityFlyoutViewModel { IsTurnSnapshot: false } })
            SnapshotPopup.Close();
        taskDetail?.Close(restoreFocus: false);
        observedGroup?.Activity.SetShown(this, row is not null);
        LiveRow.DataContext = row;
        Card.HasLivePanel = row is not null;
        ActivityCard.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        return true;
    }

    private void OnStepClick(object sender, RoutedEventArgs args) =>
        ShowLiveFlyout((FrameworkElement)sender, args, ActivityFlyoutMode.Plan);

    private void OnActivityClick(object sender, RoutedEventArgs args) =>
        ShowLiveFlyout((FrameworkElement)sender, args, ActivityFlyoutMode.Activity, locate: true);

    private void OnOpenRound(object? sender, RoundFlyoutRoutedEventArgs args) =>
        ShowLiveFlyout(args.Anchor, args, args.Mode);

    private void ShowLiveFlyout(FrameworkElement anchor, RoutedEventArgs args, ActivityFlyoutMode mode, bool locate = false)
    {
        if (observedGroup is not { } group || ActiveRow() is not { Member: { } member } row || row != LiveRow.DataContext) return;
        taskDetail?.Close(restoreFocus: false);
        SnapshotPopup.OpenFlyout(anchor, anchor, args, () =>
        {
            var model = new ActivityFlyoutViewModel(group, member, mode, row.LiveActivity ?? row.StatusBar);
            if (locate && row.ActivityTarget is { } target) model.ShowActivityItem(target);
            return new ActivityFlyoutView(model, ActualWidth);
        });
    }

    private ChatView? HostChat => Window.GetWindow(this) switch
    {
        MainWindow main => main.ChatView,
        ChatWindow chat => chat.Chat,
        _ => null
    };

    private void OnOpenSubagent(object? sender, BackgroundTaskRoutedEventArgs args)
    {
        if (observedGroup is not { } group || args.Anchor is not { } anchor) return;
        args.Handled = true;
        SnapshotPopup.Close();
        taskDetail ??= new BackgroundTaskDetailPopupHost();
        taskDetail.Open(Window.GetWindow(this), group.Background, args.Task, anchor, HostChat is { } chat
            ? (id, token) => chat.JumpToMessageAsync(group, id, token) : null);
    }

    private void OnJump(object? sender, MessageIdRoutedEventArgs args)
    {
        if (observedGroup is not { } group || HostChat is not { } chat) return;
        args.Handled = true;
        CloseRequested?.Invoke();
        _ = chat.JumpToMessageAsync(group, args.MessageId);
    }

    private void ClosePopups()
    {
        SnapshotPopup.Close();
        taskDetail?.Close(restoreFocus: false);
    }

    internal bool DismissChild()
    {
        if (taskDetail?.IsOpen == true)
        {
            taskDetail.Close(restoreFocus: true);
            return true;
        }
        return SnapshotPopup.DismissAndFocus() || LiveRow.MemberStatusBar.DismissMetric();
    }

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
        RefreshCard();

    private void OnWorkChanged(WorkChange _) => RefreshCard();

    private void OnSnapshotClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: MemberDetailTurnViewModel.Section section } anchor ||
            observedMember is not { } member || observedGroup is not { } group) return;
        SnapshotPopup.OpenFlyout(anchor, anchor.Tag as FrameworkElement ?? anchor, args, () => new ActivityFlyoutView(
            new ActivityFlyoutViewModel(group, member, section), ActualWidth));
    }

    private void OnTurnRowClick(object sender, RoutedEventArgs args)
    {
        SnapshotPopup.Close();
        if (sender is FrameworkElement { DataContext: MemberDetailTurnViewModel turn } && turn.CanExpand)
        {
            Card.ToggleTurn(turn);
            args.Handled = true;
        }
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
}
