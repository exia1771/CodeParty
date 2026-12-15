using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Hosts the conversation timeline ("轨迹") as a roll-down shade anchored directly beneath <c>HeaderDivider</c>.
/// The trapezoid pull-tab supports click toggle, downward pull-to-open / upward pull-to-close, width &amp; height
/// resizing with narrow-window clamping, an integrated filter trigger, cross-navigation, and live chat scroll preservation.
/// </summary>
public partial class ChatView
{
    public const double TraceShadeHandleHeight = 28;
    public const double TraceShadeMinWidth = 340;
    public const double TraceShadeMinHeight = 180;
    public const double TraceShadeDefaultHeightRatio = 0.68;
    public const double TraceShadeDragThreshold = 6;
    public const double TraceShadeOpenThreshold = 56;
    public const double TraceShadeCloseThreshold = 84;

    private double? userTraceShadeWidth;
    private double? userTraceShadeHeight;
    private double effectiveTraceShadeWidth;
    private double effectiveTraceShadeHeight;
    private bool handlePointerDown;
    private bool handleDragActive;
    private bool handleDragStartWasOpen;
    private double handleDragStartY;
    private double handleDragStartHeight;
    private bool openingFromDrag;
    private bool keepFilterPopupOnOpen;
    private bool animateNextToggle;
    private bool syncingTraceShadeToggle;
    private bool traceShadeResizing;
    private bool traceShadeResizeCaptured;
    private Point traceShadeResizeOrigin;
    private double traceShadeResizeStartWidth;
    private double traceShadeResizeStartHeight;
    private double traceShadeSyntheticDx;
    private double traceShadeSyntheticDy;

    /// <summary>True while the roll-down trace shade is open (preserves the existing <see cref="IsListMode"/> contract).</summary>
    public static readonly DependencyProperty IsListModeProperty = DependencyProperty.Register(
        nameof(IsListMode), typeof(bool), typeof(ChatView), new PropertyMetadata(false, OnIsListModeChanged));

    public bool IsListMode
    {
        get => (bool)GetValue(IsListModeProperty);
        set => SetValue(IsListModeProperty, value);
    }

    public void SetListMode(bool list) => IsListMode = list;

    /// <summary>User-chosen shade width, or null when following the chat column default.</summary>
    public double? TraceShadeWidth => userTraceShadeWidth;

    /// <summary>User-chosen shade height, or null when following the viewport ratio default.</summary>
    public double? TraceShadeHeight => userTraceShadeHeight;

    /// <summary>Currently applied clamped shade width (DIPs).</summary>
    public double EffectiveTraceShadeWidth => effectiveTraceShadeWidth;

    /// <summary>Currently applied clamped shade height (DIPs).</summary>
    public double EffectiveTraceShadeHeight => effectiveTraceShadeHeight;

    /// <summary>True while the user is actively pulling the trapezoid handle.</summary>
    internal bool IsTraceShadeDragging => handleDragActive;

    /// <summary>Raised when chat requests focusing a stable entity in the trace shade.</summary>
    public event Action<ChatNavigationTarget>? ListNavigationRequested;

    /// <summary>Most recent cross-view target requested from chat to trace (also verifiable in checks).</summary>
    public ChatNavigationTarget? LastListNavigationTarget { get; private set; }

    private static void OnIsListModeChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((ChatView)owner).ApplyListMode();

    private void InitializeTraceShade()
    {
        ListFilterPopup.CustomPopupPlacementCallback = PlaceTraceFilterPopup;
        ListSurface.LocateInChatRequested += OnListLocateInChatRequested;
        ListSurface.OpenOffPagePendingRequested += OnListOpenOffPagePendingRequested;
        ReadingArea.SizeChanged += (_, _) => UpdateTraceShadeLayout();
        Loaded += (_, _) =>
        {
            if (ShellLayoutStore.Shared is { } store)
            {
                var saved = store.TraceShadeSize;
                userTraceShadeWidth ??= saved.Width;
                userTraceShadeHeight ??= saved.Height;
            }
            UpdateTraceShadeLayout();
            SyncTraceShadeChrome(open: IsListMode);
        };
        Unloaded += (_, _) => CancelTraceShadeInteraction();
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatView)target).UpdateTraceShadeToolTip());
        SyncTraceShadeChrome(open: IsListMode);
    }

    private void CloseTraceFilterPopup()
    {
        if (ListFilterPopup is not null) ListFilterPopup.IsOpen = false;
    }

    private void CancelTraceShadeInteraction()
    {
        CloseTraceFilterPopup();
        handlePointerDown = false;
        if (handleDragActive)
        {
            handleDragActive = false;
            ApplyListMode();
        }
        traceShadeResizing = false;
        traceShadeResizeCaptured = false;
        CompleteTraceShadeTransition();
    }

    private void CompleteTraceShadeTransition()
    {
        if (TraceShadeSlide is not null)
        {
            TraceShadeSlide.BeginAnimation(TranslateTransform.YProperty, null);
            TraceShadeSlide.Y = 0;
        }
        if (TraceShadeChevronRotate is not null)
        {
            TraceShadeChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            TraceShadeChevronRotate.Angle = IsListMode ? 180 : 0;
        }
    }

    /// <summary>Opens the trace shade and reveals the target by stable identity (never transient display objects).</summary>
    public void NavigateToList(ChatNavigationTarget target)
    {
        LastListNavigationTarget = target;
        SetListMode(true);
        ListNavigationRequested?.Invoke(target);
        if (!target.HasStableIdentity) return;

        var request = new ChatListLocateRequest(
            MessageId: target.MessageId,
            InteractionId: target.InteractionId,
            ActivityId: target.ActivityId,
            SessionTaskId: target.SessionTaskId,
            AgentId: target.AgentId);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsListMode) return;
            _ = ListSurface.NavigateOrLoadAsync(request);
        });
    }

    /// <summary>Closes the trace shade and locates a stable message/card target in the conversation.</summary>
    public async Task NavigateFromListAsync(ChatNavigationTarget target, CancellationToken cancellationToken = default)
    {
        SetListMode(false);
        if (ObservedGroup is not { } group) return;

        var messageId = ResolveListNavigationMessageId(group, target);
        if (messageId is { } resolvedId)
        {
            await JumpToMessageByIdSafeAsync(resolvedId, cancellationToken);
        }
    }

    private Guid? ResolveListNavigationMessageId(GroupViewModel group, ChatNavigationTarget target)
    {
        if (target.MessageId is { } directId && directId != Guid.Empty) return directId;

        if (target.InteractionId is { } interactionId)
        {
            var cardMessageId = group.TimelineItems.OfType<InteractionCardViewModel>()
                .FirstOrDefault(card => card.InteractionId == interactionId)?.MessageId
                ?? group.TimelineItems.OfType<ApprovalRunViewModel>()
                    .SelectMany(run => run.Cards)
                    .FirstOrDefault(card => card.InteractionId == interactionId)?.MessageId;
            if (cardMessageId is { } resolvedCardId && resolvedCardId != Guid.Empty) return resolvedCardId;
        }

        if (!string.IsNullOrWhiteSpace(target.ActivityId)
            && ResolveActivityMessageId(group, target.ActivityId) is { } activityMessageId)
        {
            return activityMessageId;
        }

        if (target.SessionTaskId is { } taskId
            && ResolveSessionTaskMessageId(group, taskId, target.AgentId) is { } taskMessageId)
        {
            return taskMessageId;
        }

        return null;
    }

    private Guid? ResolveActivityMessageId(GroupViewModel group, string activityId)
    {
        if (ListSurface?.Attributions.ForActivity(activityId) is { } stored)
        {
            var id = stored.AnchorMessageId ?? stored.SourceMessageId;
            if (id is { } valid && valid != Guid.Empty) return valid;
        }

        var activity = group.TimelineActivities?.Items
            .FirstOrDefault(item => string.Equals(item.View.ActivityId, activityId, StringComparison.Ordinal));
        if (activity is not null)
        {
            if (activity.UserAnchorMessageId is { } rowAnchor && rowAnchor != Guid.Empty) return rowAnchor;
            if (group.TurnAnchorResolver.ResolveActivityAttribution(group, activity.View) is { } resolved)
            {
                var id = resolved.AnchorRootMessageId ?? resolved.UnloadedAnchorMessageId ?? resolved.SourceMessageId;
                if (id is { } valid && valid != Guid.Empty) return valid;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a trace task (<c>SessionTaskId</c>) to its conversation message without depending on in-chat
    /// activity bubbles in <c>group.ChatItems</c>: first reads <c>group.ChatStream.ActiveBubbles</c> via
    /// <see cref="FriendActivityBubbleViewModel.LocateMessageTargetId"/>, then falls back to the live member
    /// activity source (<c>Work.Plans</c> + <c>Activity.AllRows</c> + <c>TurnAnchorResolver</c>) and confirmed
    /// <c>TimelineActivities</c> / <c>ListSurface.Attributions</c> records for historical tasks.
    /// </summary>
    private Guid? ResolveSessionTaskMessageId(GroupViewModel group, Guid taskId, Guid? preferredAgentId)
    {
        // 1. Migrated active-bubble store retained by ChatStream (even when ChatItems has no activity bubbles).
        var activeBubble = group.ChatStream.ActiveBubbles
            .FirstOrDefault(item => item.Plan?.CurrentTask?.TaskId == taskId);
        var activeTargetId = activeBubble?.LocateMessageTargetId ?? activeBubble?.CurrentMessage?.MessageId;
        if (activeTargetId is { } validActive && validActive != Guid.Empty) return validActive;

        // 2. Live member activity source (Work.Plans + Activity.AllRows + confirmed turn attribution).
        var plan = group.Work.Plans.FirstOrDefault(item => item.CurrentTask?.TaskId == taskId)
            ?? group.Work.Plans.FirstOrDefault(item => item.History.Any(entry => entry.TaskId == taskId));
        var ownerAgentId = plan?.Owner.AgentId ?? preferredAgentId;

        if (plan is not null && plan.CurrentTask?.TaskId == taskId && ownerAgentId is { } liveAgentId && liveAgentId != Guid.Empty)
        {
            var activityRow = group.Activity.AllRows.FirstOrDefault(row => row.Member?.AgentId == liveAgentId);
            var member = activityRow?.Member ?? group.Members.FirstOrDefault(item => item.AgentId == liveAgentId);
            if (member is not null)
            {
                var liveId = ResolveLiveMemberTurnMessageId(group, member, activityRow, plan.MembershipId);
                if (liveId is not null) return liveId;
            }
        }

        // 3. Confirmed timeline activity observations bound to this SessionTaskId (covers both active and finished tasks).
        if (group.TimelineActivities is { Items.Count: > 0 } feed)
        {
            for (var index = feed.Items.Count - 1; index >= 0; index--)
            {
                var item = feed.Items[index];
                if (item.View.SessionTaskId != taskId) continue;
                if (ResolveActivityMessageId(group, item.View.ActivityId) is { } observedId) return observedId;
            }
        }

        return null;
    }

    private Guid? ResolveLiveMemberTurnMessageId(GroupViewModel group, MemberViewModel member, ActivityRowViewModel? activityRow, Guid planMembershipId)
    {
        var friendMessages = group.TimelineItems.OfType<MessageItemViewModel>()
            .Where(message => !message.IsMine && message.Author?.AgentId == member.AgentId)
            .ToArray();
        var pendingInteractions = group.TimelineItems.OfType<InteractionCardViewModel>()
            .Where(card => card.IsPending && (card.RequesterAgentId == member.AgentId || card.Requester?.AgentId == member.AgentId))
            .ToArray();

        var resolved = group.TurnAnchorResolver.ResolveAnchor(group, member, friendMessages, pendingInteractions, activityRow);
        var actionId = !string.IsNullOrWhiteSpace(resolved.ActionId)
            ? resolved.ActionId
            : DefaultFriendTurnAnchorResolver.ActiveActionOf(group, member);
        var membershipId = resolved.MembershipId is { } resolvedMembership && resolvedMembership != Guid.Empty
            ? resolvedMembership
            : (member.MembershipId is { } memberMembership && memberMembership != Guid.Empty ? memberMembership : planMembershipId);

        // If this turn already produced a confirmed public message, prefer jumping to that message.
        if (!string.IsNullOrWhiteSpace(actionId))
        {
            var turnMessage = FindConfirmedTurnMessage(group, member, membershipId, actionId, friendMessages);
            if (turnMessage is { } turnMessageId && turnMessageId != Guid.Empty) return turnMessageId;
        }

        var anchor = resolved.AnchorRootMessageId ?? resolved.UnloadedAnchorMessageId ?? resolved.SourceMessageId;
        if (anchor is { } resolvedAnchor && resolvedAnchor != Guid.Empty) return resolvedAnchor;

        if (!string.IsNullOrWhiteSpace(actionId) && membershipId != Guid.Empty
            && ListSurface?.Attributions.ForTurn(new ActivityTurnRef(membershipId, actionId)) is { } storedTurn)
        {
            var storedId = storedTurn.AnchorMessageId ?? storedTurn.SourceMessageId;
            if (storedId is { } validStored && validStored != Guid.Empty) return validStored;
        }

        return null;
    }

    private Guid? FindConfirmedTurnMessage(GroupViewModel group, MemberViewModel member, Guid membershipId, string actionId,
        IReadOnlyList<MessageItemViewModel> friendMessages)
    {
        for (var index = friendMessages.Count - 1; index >= 0; index--)
        {
            var message = friendMessages[index];
            if (message.MessageId is not { } id || id == Guid.Empty) continue;
            var attr = group.TurnAnchorResolver.ResolveMessageAttribution(group, message);
            if (attr is not null
                && string.Equals(attr.ActionId, actionId, StringComparison.Ordinal)
                && (membershipId == Guid.Empty || attr.MembershipId is null || attr.MembershipId == membershipId))
            {
                return id;
            }
            if (ListSurface?.Attributions.ForMessage(id) is { } stored
                && string.Equals(stored.ActionId, actionId, StringComparison.Ordinal)
                && (membershipId == Guid.Empty || stored.MembershipId == membershipId))
            {
                return id;
            }
        }

        if (ListSurface?.Filter?.LoadedReplies() is { } replies)
        {
            foreach (var reply in replies.Reverse())
            {
                if (reply.IsMine || reply.Author?.AgentId != member.AgentId || reply.MessageId is not { } id || id == Guid.Empty)
                    continue;
                var attr = group.TurnAnchorResolver.ResolveMessageAttribution(group, reply);
                if (attr is not null
                    && string.Equals(attr.ActionId, actionId, StringComparison.Ordinal)
                    && (membershipId == Guid.Empty || attr.MembershipId is null || attr.MembershipId == membershipId))
                {
                    return id;
                }
                if (ListSurface.Attributions.ForMessage(id) is { } stored
                    && string.Equals(stored.ActionId, actionId, StringComparison.Ordinal)
                    && (membershipId == Guid.Empty || stored.MembershipId == membershipId))
                {
                    return id;
                }
            }
        }

        return null;
    }

    private void OnListLocateInChatRequested(ChatListLocateRequest request)
    {
        if (request.IsEmpty) return;
        var target = new ChatNavigationTarget(
            BranchId: ObservedGroup?.Branches?.ViewedBranchId,
            MessageId: request.MessageId,
            InteractionId: request.InteractionId,
            ActivityId: request.ActivityId,
            SessionTaskId: request.SessionTaskId,
            AgentId: request.AgentId);
        _ = NavigateFromListAsync(target);
    }

    private void OnListOpenOffPagePendingRequested(ChatListLocateRequest request) =>
        _ = OpenOffPagePendingAsync(request);

    private async Task OpenOffPagePendingAsync(ChatListLocateRequest request)
    {
        if (ObservedGroup is not { } group) return;

        if (!request.IsEmpty)
        {
            var existing = ListSurface.NavigateTo(request, clearFiltersWhenHidden: false);
            if (existing == ChatListLocateResult.Revealed) return;
            if (existing == ChatListLocateResult.HiddenByFilter
                && ListSurface.NavigateTo(request, clearFiltersWhenHidden: true) == ChatListLocateResult.Revealed)
                return;
        }

        var branchId = group.Branches?.ViewedBranchId;
        ListSurface.SetOffPagePendingOpening(true);
        try
        {
            var loaded = false;
            if (request.MessageId is { } messageId && DataContext is IChatHost owner)
            {
                try
                {
                    await owner.NavigateToMessageAsync(messageId, CancellationToken.None);
                    loaded = true;
                }
                catch (InvalidOperationException) { }
                catch (NotSupportedException) { }
            }

            if (!loaded && ReferenceEquals(ObservedGroup, group) && group.Branches?.ViewedBranchId == branchId)
            {
                var edge = group.TimelineItems.OfType<HistoryEdgeViewModel>().FirstOrDefault(item => item.HasMore);
                if (edge?.LoadCommand.CanExecute(null) == true)
                {
                    edge.LoadCommand.Execute(null);
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (edge.IsLoading && DateTime.UtcNow < deadline && ReferenceEquals(ObservedGroup, group))
                        await Task.Delay(25);
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                }
            }

            if (!ReferenceEquals(ObservedGroup, group) || group.Branches?.ViewedBranchId != branchId) return;

            if (!request.IsEmpty)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                var result = ListSurface.NavigateTo(request, clearFiltersWhenHidden: false);
                if (result == ChatListLocateResult.HiddenByFilter)
                    result = ListSurface.NavigateTo(request, clearFiltersWhenHidden: true);
                if (result == ChatListLocateResult.Revealed)
                {
                    ListSurface.SetOffPagePendingOpening(false);
                    return;
                }
                ListSurface.SetOffPagePendingOpening(false, Loc.T("Chat.List.OffPagePendingLoadFailed"));
                return;
            }

            ListSurface.SetOffPagePendingOpening(false);
        }
        catch (OperationCanceledException)
        {
            ListSurface.SetOffPagePendingOpening(false);
        }
        catch (Exception)
        {
            ListSurface.SetOffPagePendingOpening(false, Loc.T("Chat.List.OffPagePendingLoadFailed"));
        }
    }

    private void ApplyListMode()
    {
        if (TraceShadePanel is null || TraceShadeToggle is null) return;
        var shouldAnimate = animateNextToggle && !openingFromDrag && !keepFilterPopupOnOpen && IsLoaded && !Motion.IsReduced;
        animateNextToggle = false;
        openingFromDrag = false;

        if (!keepFilterPopupOnOpen) ListFilterPopup.IsOpen = false;
        CloseActivityFlyout(restoreFocus: false);
        CompleteTraceShadeTransition();

        if (IsListMode)
        {
            navigation?.Cancel();
            ClearLocateFeedback();
            ConversationLocationHighlight.Clear(this);
            StickyRoot.Visibility = Visibility.Collapsed;

            UpdateTraceShadeLayout();
            ListSurface.Visibility = Visibility.Visible;
            TraceShadePanel.Visibility = Visibility.Visible;
            TraceShadePanel.Height = effectiveTraceShadeHeight;
            SyncTraceShadeChrome(open: true, animateChevron: shouldAnimate);
            ListSurface.Activate();

            if (shouldAnimate && TraceShadeSlide is not null)
            {
                TraceShadeSlide.Y = -Math.Min(effectiveTraceShadeHeight, 44);
                Motion.To(TraceShadeSlide, TranslateTransform.YProperty, 0, Motion.Feedback, Motion.EaseOut);
            }
        }
        else
        {
            TraceShadePanel.Height = 0;
            TraceShadePanel.Visibility = Visibility.Collapsed;
            ListSurface.Visibility = Visibility.Collapsed;
            SyncTraceShadeChrome(open: false, animateChevron: shouldAnimate);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateStickyRoot);
        }
    }

    private void SyncTraceShadeChrome(bool open, bool animateChevron = false)
    {
        if (TraceShadeToggle is null || TraceShadeHandleChrome is null || TraceShadeHandleContainer is null) return;
        syncingTraceShadeToggle = true;
        try { TraceShadeToggle.IsChecked = open; }
        finally { syncingTraceShadeToggle = false; }
        TraceShadeHandleContainer.Margin = open ? new Thickness(0, -1, 0, 0) : new Thickness(0, 0, 0, 0);
        TraceShadeHandleChrome.SetResourceReference(Controls.TrapezoidChrome.BackgroundProperty,
            open ? "Brush.Surface.ReadingSolid" : "Brush.Surface.Card");
        if (TraceShadeHandleShadow is not null)
        {
            TraceShadeHandleShadow.SetResourceReference(Controls.TrapezoidChrome.BackgroundProperty,
                open ? "Brush.Surface.ReadingSolid" : "Brush.Surface.Card");
        }

        if (TraceShadeChevronRotate is not null)
        {
            var angle = open ? 180d : 0d;
            if (animateChevron && !Motion.IsReduced)
                Motion.To(TraceShadeChevronRotate, RotateTransform.AngleProperty, angle, Motion.Feedback, Motion.EaseOut);
            else
            {
                TraceShadeChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                TraceShadeChevronRotate.Angle = angle;
            }
        }
        UpdateTraceShadeToolTip();
    }

    private void UpdateTraceShadeToolTip()
    {
        if (TraceShadeToggle is null) return;
        var tip = Loc.T(IsListMode ? "Chat.TraceShade.CloseTip" : "Chat.TraceShade.OpenTip");
        TraceShadeToggle.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetHelpText(TraceShadeToggle, tip);
    }

    private (double MinWidth, double MaxWidth, double DefaultWidth, double MinHeight, double MaxHeight, double DefaultHeight) ComputeTraceShadeBounds()
    {
        var areaWidth = ReadingArea.ActualWidth > 0 ? ReadingArea.ActualWidth : ActualWidth;
        var areaHeight = ReadingArea.ActualHeight > 0 ? ReadingArea.ActualHeight : Math.Max(0, ActualHeight - HeaderBar.ActualHeight - 120);

        if (!double.IsFinite(areaWidth) || areaWidth <= 0) areaWidth = Math.Max(ChatColumnWidth + 24, 640);
        if (!double.IsFinite(areaHeight) || areaHeight <= 0) areaHeight = 520;

        var sideMargin = areaWidth < 500 ? 4d : 12d;
        var maxWidth = Math.Max(260d, Math.Floor(areaWidth - 2 * sideMargin));
        var minWidth = Math.Min(TraceShadeMinWidth, maxWidth);
        var columnFallback = ChatColumnWidth > 0 ? ChatColumnWidth + 20 : maxWidth;
        var defaultWidth = Math.Clamp(Math.Floor(columnFallback), minWidth, maxWidth);

        var maxHeight = Math.Max(120d, Math.Floor(areaHeight - TraceShadeHandleHeight - 8));
        var minHeight = Math.Min(TraceShadeMinHeight, maxHeight);
        var defaultHeight = Math.Clamp(Math.Round(areaHeight * TraceShadeDefaultHeightRatio), minHeight, maxHeight);

        return (minWidth, maxWidth, defaultWidth, minHeight, maxHeight, defaultHeight);
    }

    private void UpdateTraceShadeLayout()
    {
        if (TraceShadePanel is null || ListSurface is null) return;
        var bounds = ComputeTraceShadeBounds();

        var desiredWidth = userTraceShadeWidth ?? bounds.DefaultWidth;
        effectiveTraceShadeWidth = Math.Clamp(Math.Floor(desiredWidth), bounds.MinWidth, bounds.MaxWidth);

        var desiredHeight = userTraceShadeHeight ?? bounds.DefaultHeight;
        effectiveTraceShadeHeight = Math.Clamp(Math.Floor(desiredHeight), bounds.MinHeight, bounds.MaxHeight);

        TraceShadePanel.Width = effectiveTraceShadeWidth;
        if (IsListMode && !handleDragActive)
        {
            TraceShadePanel.Height = effectiveTraceShadeHeight;
        }
        else if (handleDragActive)
        {
            var current = double.IsFinite(TraceShadePanel.Height) ? TraceShadePanel.Height : 0;
            TraceShadePanel.Height = Math.Clamp(current, 0, bounds.MaxHeight);
        }

        var horizontalPadding = effectiveTraceShadeWidth < 460 ? 4d : 10d;
        if (TraceShadeContentHost is not null)
            TraceShadeContentHost.Margin = new Thickness(horizontalPadding, 0, horizontalPadding, 4);

        var innerColumnWidth = Math.Max(220d, Math.Floor(effectiveTraceShadeWidth - 2 - 2 * horizontalPadding));
        if (Math.Abs(GetColumnWidth(ListSurface) - innerColumnWidth) >= 0.5)
            SetColumnWidth(ListSurface, innerColumnWidth);
    }

    /// <summary>Applies user-chosen shade dimensions, clamped to the current reading area, and persists them.</summary>
    public void ResizeTraceShade(double? width, double? height, bool persist = true)
    {
        var bounds = ComputeTraceShadeBounds();
        if (width is { } w && double.IsFinite(w))
            userTraceShadeWidth = Math.Clamp(Math.Floor(w), bounds.MinWidth, bounds.MaxWidth);
        if (height is { } h && double.IsFinite(h))
            userTraceShadeHeight = Math.Clamp(Math.Floor(h), bounds.MinHeight, bounds.MaxHeight);

        UpdateTraceShadeLayout();
        if (persist) SaveTraceShadeSize();
    }

    /// <summary>Restores the shade to its default reading-column width and viewport-ratio height.</summary>
    public void ResetTraceShadeSize(bool persist = true)
    {
        userTraceShadeWidth = null;
        userTraceShadeHeight = null;
        UpdateTraceShadeLayout();
        if (persist) SaveTraceShadeSize();
    }

    private void SaveTraceShadeSize()
    {
        var width = userTraceShadeWidth;
        var height = userTraceShadeHeight;
        _ = ShellLayoutStore.Shared?.SaveTraceShadeSizeAsync(width, height);
    }

    private void OnTraceShadeToggleChecked(object sender, RoutedEventArgs args)
    {
        if (syncingTraceShadeToggle || IsListMode) return;
        animateNextToggle = true;
        SetListMode(true);
    }

    private void OnTraceShadeToggleUnchecked(object sender, RoutedEventArgs args)
    {
        if (syncingTraceShadeToggle || !IsListMode) return;
        animateNextToggle = true;
        SetListMode(false);
    }

    private bool IsInsideFilterButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, ListFilterButton)) return true;
            source = VisualTreeHelper.GetParent(source) ?? LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void OnTraceShadeHandleMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (IsInsideFilterButton(args.OriginalSource as DependencyObject)) return;
        handlePointerDown = true;
        handleDragActive = false;
        handleDragStartWasOpen = IsListMode;
        handleDragStartY = args.GetPosition(ReadingArea).Y;
        handleDragStartHeight = IsListMode
            ? Math.Max(TraceShadePanel.ActualHeight, double.IsFinite(TraceShadePanel.Height) ? TraceShadePanel.Height : effectiveTraceShadeHeight)
            : 0;
    }

    private void OnTraceShadeHandleMouseMove(object sender, MouseEventArgs args)
    {
        if (!handlePointerDown) return;
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            handlePointerDown = false;
            if (handleDragActive) EndTraceShadeDrag(commit: true);
            return;
        }

        var deltaY = args.GetPosition(ReadingArea).Y - handleDragStartY;
        if (!handleDragActive)
        {
            if (!handleDragStartWasOpen && deltaY < TraceShadeDragThreshold) return;
            if (handleDragStartWasOpen && Math.Abs(deltaY) < TraceShadeDragThreshold) return;
            BeginTraceShadeDrag(handleDragStartWasOpen, handleDragStartHeight);
        }

        UpdateTraceShadeDrag(handleDragStartHeight + deltaY);
    }

    private void OnTraceShadeHandleMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (!handlePointerDown) return;
        handlePointerDown = false;
        if (!handleDragActive) return;

        args.Handled = true;
        if (Mouse.Captured is UIElement captured
            && (ReferenceEquals(captured, TraceShadeToggle) || TraceShadeHandleContainer.IsAncestorOf(captured)))
        {
            Mouse.Capture(null);
        }
        EndTraceShadeDrag(commit: true);
    }

    private void OnTraceShadeHandleLostCapture(object sender, MouseEventArgs args)
    {
        handlePointerDown = false;
        if (handleDragActive) EndTraceShadeDrag(commit: true);
    }

    internal void BeginTraceShadeDrag(bool wasOpen, double startHeight)
    {
        handleDragActive = true;
        handleDragStartWasOpen = wasOpen;
        handleDragStartHeight = startHeight;
        CloseTraceFilterPopup();
        CloseActivityFlyout(restoreFocus: false);
        CompleteTraceShadeTransition();
        UpdateTraceShadeLayout();
        ListSurface.Visibility = Visibility.Visible;
        TraceShadePanel.Visibility = Visibility.Visible;
        TraceShadePanel.Height = Math.Clamp(startHeight, 0, ComputeTraceShadeBounds().MaxHeight);
        SyncTraceShadeChrome(open: true, animateChevron: false);
        if (!wasOpen) ListSurface.Activate();
    }

    internal void UpdateTraceShadeDrag(double targetHeight)
    {
        if (!handleDragActive) return;
        var bounds = ComputeTraceShadeBounds();
        var liveHeight = Math.Clamp(Math.Floor(targetHeight), 0, bounds.MaxHeight);
        TraceShadePanel.Height = liveHeight;
        if (TraceShadeChevronRotate is not null)
        {
            TraceShadeChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            TraceShadeChevronRotate.Angle = 180d * Math.Clamp(liveHeight / TraceShadeOpenThreshold, 0, 1);
        }
    }

    internal void EndTraceShadeDrag(bool commit)
    {
        if (!handleDragActive) return;
        handleDragActive = false;
        var draggedHeight = double.IsFinite(TraceShadePanel.Height) ? TraceShadePanel.Height : 0;
        if (!commit)
        {
            ApplyListMode();
            return;
        }

        var bounds = ComputeTraceShadeBounds();
        if (handleDragStartWasOpen)
        {
            var closeLimit = Math.Min(TraceShadeCloseThreshold, bounds.MinHeight * 0.55);
            if (draggedHeight < closeLimit)
            {
                SetListMode(false);
                return;
            }

            var chosen = Math.Clamp(Math.Floor(draggedHeight), bounds.MinHeight, bounds.MaxHeight);
            userTraceShadeHeight = chosen;
            UpdateTraceShadeLayout();
            TraceShadePanel.Height = effectiveTraceShadeHeight;
            SyncTraceShadeChrome(open: true);
            SaveTraceShadeSize();
            return;
        }

        if (draggedHeight >= TraceShadeOpenThreshold)
        {
            if (draggedHeight >= bounds.MinHeight)
            {
                userTraceShadeHeight = Math.Clamp(Math.Floor(draggedHeight), bounds.MinHeight, bounds.MaxHeight);
                SaveTraceShadeSize();
            }
            openingFromDrag = true;
            if (!IsListMode) SetListMode(true);
            else ApplyListMode();
            return;
        }

        // Did not cross the pull-to-open threshold: roll cleanly back shut.
        if (IsListMode) SetListMode(false);
        else ApplyListMode();
    }

    private void OnTraceShadeResizeStarted(object sender, DragStartedEventArgs args)
    {
        if (!IsListMode || sender is not Thumb thumb) return;
        CloseTraceFilterPopup();
        CompleteTraceShadeTransition();
        traceShadeResizing = true;
        traceShadeResizeCaptured = ReferenceEquals(Mouse.Captured, thumb);
        traceShadeResizeOrigin = Mouse.GetPosition(ReadingArea);
        traceShadeResizeStartWidth = TraceShadePanel.ActualWidth > 0 ? TraceShadePanel.ActualWidth : effectiveTraceShadeWidth;
        traceShadeResizeStartHeight = TraceShadePanel.ActualHeight > 0 ? TraceShadePanel.ActualHeight : effectiveTraceShadeHeight;
        traceShadeSyntheticDx = 0;
        traceShadeSyntheticDy = 0;
    }

    private void OnTraceShadeResizeDelta(object sender, DragDeltaEventArgs args)
    {
        if (!IsListMode || sender is not Thumb { Tag: string edge } thumb) return;
        if (!traceShadeResizing)
        {
            traceShadeResizing = true;
            traceShadeResizeCaptured = ReferenceEquals(Mouse.Captured, thumb);
            traceShadeResizeOrigin = Mouse.GetPosition(ReadingArea);
            traceShadeResizeStartWidth = TraceShadePanel.ActualWidth > 0 ? TraceShadePanel.ActualWidth : effectiveTraceShadeWidth;
            traceShadeResizeStartHeight = TraceShadePanel.ActualHeight > 0 ? TraceShadePanel.ActualHeight : effectiveTraceShadeHeight;
            traceShadeSyntheticDx = 0;
            traceShadeSyntheticDy = 0;
        }

        double dx;
        double dy;
        if (traceShadeResizeCaptured && ReferenceEquals(Mouse.Captured, thumb))
        {
            var current = Mouse.GetPosition(ReadingArea);
            dx = current.X - traceShadeResizeOrigin.X;
            dy = current.Y - traceShadeResizeOrigin.Y;
        }
        else
        {
            traceShadeSyntheticDx += args.HorizontalChange;
            traceShadeSyntheticDy += args.VerticalChange;
            dx = traceShadeSyntheticDx;
            dy = traceShadeSyntheticDy;
        }

        var bounds = ComputeTraceShadeBounds();
        if (edge is "Left" or "BottomLeft")
            userTraceShadeWidth = Math.Clamp(Math.Floor(traceShadeResizeStartWidth - 2 * dx), bounds.MinWidth, bounds.MaxWidth);
        else if (edge is "Right" or "BottomRight")
            userTraceShadeWidth = Math.Clamp(Math.Floor(traceShadeResizeStartWidth + 2 * dx), bounds.MinWidth, bounds.MaxWidth);

        if (edge is "Bottom" or "BottomLeft" or "BottomRight")
            userTraceShadeHeight = Math.Clamp(Math.Floor(traceShadeResizeStartHeight + dy), bounds.MinHeight, bounds.MaxHeight);

        UpdateTraceShadeLayout();
    }

    private void OnTraceShadeResizeCompleted(object sender, DragCompletedEventArgs args)
    {
        if (!traceShadeResizing) return;
        traceShadeResizing = false;
        traceShadeResizeCaptured = false;
        SaveTraceShadeSize();
    }

    private void OnTraceShadeResizeDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (!IsListMode) return;
        ResetTraceShadeSize();
        args.Handled = true;
    }

    private void OnTraceShadeHostKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !IsListMode || ListFilterPopup.IsOpen || SearchPalette.IsOpen) return;
        if (handleDragActive)
        {
            handlePointerDown = false;
            EndTraceShadeDrag(commit: false);
            args.Handled = true;
            return;
        }
        SetListMode(false);
        TraceShadeToggle.Focus();
        args.Handled = true;
    }

    private void OnListFilterClick(object sender, RoutedEventArgs args)
    {
        if (ListFilterButton.IsChecked != true || ListSurface.Filter is null)
        {
            ListFilterPopup.IsOpen = false;
            return;
        }

        if (!IsListMode)
        {
            keepFilterPopupOnOpen = true;
            try { SetListMode(true); }
            finally { keepFilterPopupOnOpen = false; }
            UpdateLayout();
        }
        else
        {
            CompleteTraceShadeTransition();
            UpdateLayout();
        }

        SearchPalette.Close(restoreFocus: false);
        (DataContext as IChatHost)?.HideMembersTile();
        ListFilterPopup.IsOpen = true;
        if (ListFilterPopup.IsOpen && ListFilterButton.IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            ListFilterPanel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnListFilterKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !ListFilterPopup.IsOpen) return;
        args.Handled = true;
        ListFilterButton.IsChecked = false;
        ListFilterPopup.IsOpen = false;
        ListFilterButton.Focus();
    }

    private void OnListFilterPopupClosed(object? sender, EventArgs args) => ListFilterButton.IsChecked = false;

    private CustomPopupPlacement[] PlaceTraceFilterPopup(Size card, Size button, Point _)
    {
        var centeredX = (button.Width - card.Width) / 2;
        if (ActualWidth > 0 && ListFilterButton.IsVisible)
        {
            try
            {
                var buttonOrigin = ListFilterButton.TranslatePoint(default, this);
                var minX = -buttonOrigin.X + 4;
                var maxX = ActualWidth - card.Width - buttonOrigin.X - 4;
                if (minX <= maxX) centeredX = Math.Clamp(centeredX, minX, maxX);
                centeredX = Math.Clamp(centeredX, -card.Width + 4, button.Width - 4);
            }
            catch (InvalidOperationException) { }
        }

        return
        [
            new(new Point(centeredX, button.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(centeredX, -card.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(0, button.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(button.Width - card.Width, button.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(0, -card.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(button.Width - card.Width, -card.Height), PopupPrimaryAxis.Horizontal)
        ];
    }
}
