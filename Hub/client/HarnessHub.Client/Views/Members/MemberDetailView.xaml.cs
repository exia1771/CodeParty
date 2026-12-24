using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;

namespace HarnessHub.Client.Views.Members;

public partial class MemberDetailView : UserControl
{
    private INotifyPropertyChanged? hostNotifier;
    private MemberViewModel? observedMember;
    private GroupViewModel? observedGroup;

    public MemberDetailView()
    {
        InitializeComponent();
        SnapshotPopup = new MetricPopupHost(this);
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachAndRefresh();
        Unloaded += (_, _) => DetachAll();
    }

    public MemberDetailCardViewModel Card { get; } = new();
    internal MetricPopupHost SnapshotPopup { get; }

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
            SnapshotPopup.Close();
            if (observedMember is not null) observedMember.PropertyChanged -= OnMemberPropertyChanged;
            observedMember = nextMember;
            if (observedMember is not null) observedMember.PropertyChanged += OnMemberPropertyChanged;
        }

        if (!ReferenceEquals(observedGroup, nextGroup))
        {
            SnapshotPopup.Close();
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

    private void OnSnapshotClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: MemberDetailTurnViewModel.Section section } anchor) return;
        // Use the chat flyout's read-only content, never its live work subscription or commands.
        var template = section.Icon switch
        {
            "Tasks" => "FlyoutStepContent",
            "Terminal" => "SnapshotCommand",
            _ => null
        };
        if (template is not null)
        {
            var records = new ItemsControl
            {
                Focusable = false, ItemsSource = section.Items, ItemTemplate = (DataTemplate)FindResource(template)
            };
            records.Resources["WorkTimeline.Font.Code"] = 13.5;
            records.Resources["WorkTimeline.Font.Body"] = 14d;
            SnapshotPopup.Open(anchor, args, section.Icon, section.Heading, [], records, history: true);
        }
        else
        {
            var rows = section.Items.Select((item, i) => (section.Icon, (i + 1).ToString(), item.Text)).ToArray();
            SnapshotPopup.Open(anchor, args, section.Icon, section.Heading, rows, history: true);
        }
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
