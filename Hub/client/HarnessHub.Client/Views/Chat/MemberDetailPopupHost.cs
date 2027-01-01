using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>The member list shares the chat avatar surface, with its own group and return anchor.</summary>
public sealed class MemberDetailPopupHost : IDisposable
{
    private static readonly HashSet<MemberDetailPopupHost> ActiveHosts = [];
    private MemberDetailSurface? surface;
    private MemberDetailPopupContext? detailContext;
    private INotifyCollectionChanged? observedMembersCollection;
    private GroupViewModel? ownerGroup;
    private bool wasInGroupMembers;
    private bool restoreAnchor;
    private bool disposed;

    public bool IsOpen => surface?.IsOpen == true;
    public MemberViewModel? Member => detailContext?.DetailMember;
    public MemberDetailView? DetailContent => surface?.Detail;
    public FrameworkElement? ContentElement => surface?.Card;
    public FrameworkElement? AnchorElement { get; private set; }
    public event Action? Closed;

    internal static void CloseFor(GroupViewModel group, Window? hostWindow = null)
    {
        foreach (var host in ActiveHosts.Where(h => h.ownerGroup == group
            && (hostWindow is null || h.surface?.Owner == hostWindow)).ToArray())
            host.Close(restoreFocus: false);
    }

    public bool Open(Window? host, GroupViewModel? group, MemberViewModel targetMember,
        FrameworkElement anchorElement, bool allowToggleClose = true)
    {
        if (disposed || (host ?? Window.GetWindow(anchorElement)) is not { IsLoaded: true } owner) return false;
        var resolved = group?.FindCurrentMember(targetMember) ?? targetMember;
        if (allowToggleClose && IsOpen && AnchorElement == anchorElement && IsSameMember(Member, resolved))
        {
            Close(restoreFocus: true);
            return false;
        }
        Close(restoreFocus: false);
        if (anchorElement.ToolTip is ToolTip tip) tip.IsOpen = false;
        var current = new MemberDetailSurface();
        surface = current;
        ownerGroup = group;
        AnchorElement = anchorElement;
        wasInGroupMembers = group?.Members.Contains(resolved) == true;
        restoreAnchor = true;
        detailContext = new MemberDetailPopupContext(resolved, group, restore =>
        {
            if (surface == current) Close(restore);
        });
        if (group is not null)
        {
            PropertyChangedEventManager.AddHandler(group, OnOwnerGroupPropertyChanged, nameof(GroupViewModel.Members));
            AttachMembersCollection(group.Members as INotifyCollectionChanged);
        }
        current.PreviewMouseLeftButtonDown += OnSecondClick;
        current.Closed += OnClosed;
        ActiveHosts.Add(this);
        current.Open(owner, detailContext);
        return current.IsOpen;
    }

    // The overlay receives the second press before the original avatar can see it.
    private void OnSecondClick(object sender, MouseButtonEventArgs args)
    {
        if (args.ClickCount != 2 || AnchorElement is not { IsVisible: true } anchor
            || !new Rect(anchor.RenderSize).Contains(args.GetPosition(anchor))
            || DoubleClick.GetCommand(anchor) is not { } command) return;
        var parameter = DoubleClick.GetParameter(anchor);
        if (!command.CanExecute(parameter)) return;
        args.Handled = true;
        command.Execute(parameter);
    }

    public void Close(bool restoreFocus)
    {
        restoreAnchor = restoreFocus;
        surface?.Close();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (surface is null) return;
        surface.Closed -= OnClosed;
        surface.PreviewMouseLeftButtonDown -= OnSecondClick;
        surface = null;
        ActiveHosts.Remove(this);
        if (ownerGroup is not null)
            PropertyChangedEventManager.RemoveHandler(ownerGroup, OnOwnerGroupPropertyChanged, nameof(GroupViewModel.Members));
        AttachMembersCollection(null);
        ownerGroup = null;
        detailContext = null;
        var target = AnchorElement;
        AnchorElement = null;
        if (restoreAnchor && target is { IsVisible: true, IsEnabled: true }
            && Window.GetWindow(target)?.IsActive == true) target.Focus();
        Closed?.Invoke();
    }

    public void Dispose()
    {
        disposed = true;
        Close(restoreFocus: false);
    }

    private void OnOwnerGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsOpen || ownerGroup is null) return;
        AttachMembersCollection(ownerGroup.Members as INotifyCollectionChanged);
        CheckCurrentMemberMembership();
    }

    private void OnGroupMembersChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        CheckCurrentMemberMembership();

    private void CheckCurrentMemberMembership()
    {
        if (!IsOpen || ownerGroup is null || Member is null) return;
        if (wasInGroupMembers && ownerGroup.FindCurrentMember(Member) is null)
        {
            Close(restoreFocus: false);
            return;
        }
        detailContext?.RefreshCanRemove();
    }

    private void AttachMembersCollection(INotifyCollectionChanged? next)
    {
        if (ReferenceEquals(observedMembersCollection, next)) return;
        if (observedMembersCollection is not null)
            CollectionChangedEventManager.RemoveHandler(observedMembersCollection, OnGroupMembersChanged);
        observedMembersCollection = next;
        if (observedMembersCollection is not null)
            CollectionChangedEventManager.AddHandler(observedMembersCollection, OnGroupMembersChanged);
    }

    private static bool IsSameMember(MemberViewModel? left, MemberViewModel? right)
    {
        if (ReferenceEquals(left, right)) return left is not null;
        if (left is null || right is null) return false;
        if (left.MembershipId is { } leftMembership && right.MembershipId is { } rightMembership)
            return leftMembership == rightMembership;
        if (left.AgentId is { } leftAgent && right.AgentId is { } rightAgent)
            return leftAgent == rightAgent;
        return false;
    }

    private sealed class MemberDetailPopupContext : ObservableObject
    {
        private readonly GroupViewModel? group;
        private readonly Action<bool> closePopup;
        private string? detailError;
        private bool removing;

        public MemberDetailPopupContext(MemberViewModel detailMember, GroupViewModel? group, Action<bool> closePopup)
        {
            DetailMember = detailMember;
            this.group = group;
            this.closePopup = closePopup;
            RemoveFromGroupCommand = new RelayCommand(
                parameter =>
                {
                    var target = parameter as MemberViewModel ?? DetailMember;
                    if (!CanRemove(target) || removing) return;
                    _ = RemoveMemberAsync(target);
                },
                parameter => !removing && CanRemove(parameter as MemberViewModel ?? DetailMember));
        }

        public MemberViewModel DetailMember { get; }

        public GroupViewModel? DetailGroup => group;

        public ICommand RemoveFromGroupCommand { get; }

        public bool CanRemoveDetailMember => CanRemove(DetailMember);

        public string? DetailError
        {
            get => detailError;
            private set => SetProperty(ref detailError, value);
        }

        public void RefreshCanRemove()
        {
            OnPropertyChanged(nameof(CanRemoveDetailMember));
            CommandManager.InvalidateRequerySuggested();
        }

        private bool CanRemove(MemberViewModel? candidate)
        {
            if (candidate is null || group is null || group.IsBranchView) return false;
            return group.CanRemoveMember(candidate);
        }

        private async Task RemoveMemberAsync(MemberViewModel target)
        {
            if (group is null) return;
            removing = true;
            DetailError = null;
            CommandManager.InvalidateRequerySuggested();
            try
            {
                var error = await group.RemoveMemberAsync(target);
                DetailError = error;
                if (error is null)
                {
                    closePopup(false);
                }
            }
            finally
            {
                removing = false;
                RefreshCanRemove();
            }
        }
    }
}
