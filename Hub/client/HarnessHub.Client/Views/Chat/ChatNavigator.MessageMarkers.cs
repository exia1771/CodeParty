using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatNavigator
{
    private const double MarkerPitch = 14;
    private const double MarkerWidth = 24;
    private const int MaxMarkerReadAttempts = 3;
    private readonly HashSet<Guid> markerRoots = [];
    private readonly HashSet<Guid> pendingMarkerRoots = [];
    private readonly Dictionary<Guid, MessageMarkerView[]> rootMarkers = [];
    private readonly List<MarkerBucket> markerBuckets = [];
    private GroupViewModel? markerGroup;
    private CancellationTokenSource? markerRead;
    private bool markerRetriesPaused;

    private sealed record MarkerTarget(Guid? Id, int Index, bool IsMine, string Description, object? LocalItem);
    private sealed record MarkerBucket(Button Button, Border Shape, MarkerTarget[] Targets, bool IsMine);

    private void AttachMarkerGroup()
    {
        if (markerGroup is not null || Group is not { } group) return;
        markerGroup = group;
        markerGroup.MessageMarkersInvalidated += InvalidateMessageMarkers;
        markerGroup.ChatStream.DisplayParentsChanged += OnDisplayParentsChanged;
        PropertyChangedEventManager.AddHandler(group, OnCallNameChanged, nameof(GroupViewModel.UserCallName));
        InvalidateMessageMarkers(null);
    }

    private void DetachMarkerGroup()
    {
        if (markerGroup is { } group)
        {
            group.MessageMarkersInvalidated -= InvalidateMessageMarkers;
            group.ChatStream.DisplayParentsChanged -= OnDisplayParentsChanged;
            PropertyChangedEventManager.RemoveHandler(group, OnCallNameChanged, nameof(GroupViewModel.UserCallName));
        }
        markerGroup = null;
        ResetMarkerQueries();
    }

    private void OnDisplayParentsChanged()
    {
        markersDirty = true;
        Schedule();
    }

    private void OnCallNameChanged(object? sender, PropertyChangedEventArgs args) => InvalidateMessageMarkers(null);

    private void InvalidateMessageMarkers(Guid? rootId)
    {
        if (rootId is { } root)
        {
            if (markerRoots.Contains(root))
            {
                pendingMarkerRoots.Add(root);
                markerRetriesPaused = false;
            }
        }
        else
        {
            ResetMarkerQueries();
            markersDirty = true;
        }
        Schedule();
    }

    private void ResetMarkerQueries()
    {
        markerRead?.Cancel();
        markerRead = null;
        markerRetriesPaused = false;
        markerRoots.Clear();
        pendingMarkerRoots.Clear();
        rootMarkers.Clear();
    }

    private async void RefreshMarkerData()
    {
        if (markerRead is not null || markerRetriesPaused || pendingMarkerRoots.Count == 0
            || markerGroup?.ReadMessageMarkers is not { } read) return;
        using var source = new CancellationTokenSource();
        markerRead = source;
        try
        {
            var failures = 0;
            while (!source.IsCancellationRequested && pendingMarkerRoots.Count > 0)
            {
                var batch = pendingMarkerRoots.Take(MessageMarkerPage.MaxRoots).ToArray();
                pendingMarkerRoots.ExceptWith(batch);
                ILookup<Guid, MessageMarkerView> data;
                try
                {
                    data = (await read(batch, source.Token)).ToLookup(mark => mark.RootId);
                }
                catch (Exception)
                {
                    if (source.IsCancellationRequested) return;
                    pendingMarkerRoots.UnionWith(batch.Where(markerRoots.Contains));
                    if (++failures >= MaxMarkerReadAttempts)
                    {
                        // Keep the pending roots for a later history change or a visible view.
                        markerRetriesPaused = true;
                        return;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * failures), source.Token);
                    continue;
                }
                if (source.IsCancellationRequested) return;
                failures = 0;
                foreach (var root in batch)
                {
                    if (markerRoots.Contains(root)) rootMarkers[root] = data[root].ToArray();
                }
                markersDirty = true;
                Schedule();
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(markerRead, source)) markerRead = null;
        }
    }

    private void RebuildMarkers(ListBox list, int count)
    {
        markersDirty = false;
        Markers.Children.Clear();
        markerBuckets.Clear();
        var rootPositions = new Dictionary<Guid, int>();
        var targets = new List<MarkerTarget>();
        var seen = new HashSet<Guid>();
        void AddMessage(MessageItemViewModel message, int index, bool visible)
        {
            if (message.MessageId is { } id) rootPositions.TryAdd(id, index);
            if (!message.IsMine && !MentionText.MentionsSelf(message.Body, markerGroup?.UserCallName)) return;
            if (message.MessageId is { } stored && !seen.Add(stored)) return;
            var preview = message.BodyLine;
            if (preview.Length > 60) preview = preview[..60] + "\u2026";
            targets.Add(new MarkerTarget(message.MessageId, index, message.IsMine, preview, visible ? message : null));
        }

        int? ParentIndex(Guid id)
        {
            while (markerGroup?.ChatStream.DisplayParent(id)?.MessageId is { } parent)
            {
                if (rootPositions.TryGetValue(parent, out var position)) return position;
                id = parent;
            }
            return null;
        }

        for (var index = 0; index < count; index++)
        {
            var item = list.Items[index];
            if (item is ApprovalRunViewModel run)
            {
                foreach (var card in run.Cards) rootPositions.TryAdd(card.MessageId, index);
            }
            else if (item is FriendActivityBubbleViewModel bubble)
            {
                foreach (var entry in bubble.HistoryEntries)
                    if (entry.Card is { } card) rootPositions.TryAdd(card.MessageId, index);
                foreach (var pending in bubble.PendingInteractions) rootPositions.TryAdd(pending.MessageId, index);
            }
            else if (item is InteractionCardViewModel interaction) rootPositions.TryAdd(interaction.MessageId, index);
            else if (item is DecisionCardViewModel decision) rootPositions.TryAdd(decision.MessageId, index);
            else if (item is MessageItemViewModel { IsReply: false } message)
                AddMessage(message, index, visible: true);
        }

        // Only a message actually hosted by this activity borrows its marker
        // position. A restored ordinary row always owns its own marker.
        if (markerGroup is { } group)
        {
            for (var index = 0; index < count; index++)
                if (list.Items[index] is FriendActivityBubbleViewModel bubble)
                    foreach (var entry in bubble.HistoryEntries)
                        if (entry.Message is { IsReply: false, MessageId: { } id } message
                            && group.ChatStream.MessageHost(id) == bubble && !rootPositions.ContainsKey(id))
                            AddMessage(message, index, visible: false);
        }

        foreach (var removed in markerRoots.Where(root => !rootPositions.ContainsKey(root)).ToArray())
        {
            markerRoots.Remove(removed);
            pendingMarkerRoots.Remove(removed);
            rootMarkers.Remove(removed);
        }
        foreach (var (root, index) in rootPositions)
        {
            if (markerRoots.Add(root)) pendingMarkerRoots.Add(root);
            if (!rootMarkers.TryGetValue(root, out var marks)) continue;
            foreach (var mark in marks)
            {
                if (seen.Add(mark.MessageId))
                    targets.Add(new MarkerTarget(mark.MessageId, ParentIndex(mark.MessageId) ?? index, mark.AuthorAgentId is null, DescribeMarker(mark), null));
            }
        }
        if (targets.Count == 0) return;

        var indices = targets.Select(target => target.Index).Distinct().Order().ToArray();
        var pitch = indices.Length > 1 ? Math.Min(MarkerPitch, TrackHeight / (indices.Length - 1)) : MarkerPitch;
        var start = (ActualHeight - pitch * (indices.Length - 1)) / 2;
        var buckets = targets.OrderBy(target => target.Index).GroupBy(target => (target.IsMine,
            Slot: (int)Math.Round(Array.BinarySearch(indices, target.Index) * pitch / MarkerPitch)));
        foreach (var grouping in buckets)
        {
            var bucket = CreateMarker(grouping.Key.IsMine, grouping.ToArray());
            markerBuckets.Add(bucket);
            Markers.Children.Add(bucket.Button);
            var center = bucket.IsMine ? 13 : RailWidth - 13;
            Canvas.SetLeft(bucket.Button, center - MarkerWidth / 2);
            Canvas.SetTop(bucket.Button, start + grouping.Key.Slot * MarkerPitch - MarkerPitch / 2);
        }
    }

    private string DescribeMarker(MessageMarkerView mark)
    {
        var author = mark.AuthorAgentId is { } id
            ? markerGroup?.MentionMembers.FirstOrDefault(member => member.AgentId == id)?.Name ?? Loc.T("Ui.0046")
            : Loc.T("Shell.0003");
        var where = mark.MessageId == mark.RootId ? Loc.T("Chat.0563") : Loc.T("Chat.0564");
        var relation = mark.MentionsSelf && mark.RepliesToSelf ? Loc.T("Chat.0565")
            : mark.MentionsSelf ? Loc.T("Chat.0566") : mark.RepliesToSelf ? Loc.T("Chat.0567") : "";
        return $"{author} · {where}{relation} · {mark.CreatedAt.ToLocalTime():MM-dd HH:mm:ss}";
    }

    private MarkerBucket CreateMarker(bool isMine, MarkerTarget[] targets)
    {
        var shape = new Border
        {
            Width = isMine ? 15 : 7,
            Height = isMine ? 3 : 7,
            CornerRadius = new CornerRadius(4),
            Opacity = 0.55
        };
        shape.SetResourceReference(Border.BackgroundProperty, isMine ? "Brush.AccentStrong" : "Brush.Warning");
        var button = new Button
        {
            Width = MarkerWidth,
            Height = MarkerPitch,
            Style = (Style)FindResource("MessageMarkerButton"),
            Content = shape
        };
        var category = isMine ? Loc.T("Chat.0568") : Loc.T("Chat.0569");
        var title = targets.Length == 1 ? category + targets[0].Description : Loc.F("Chat.0570", category, targets.Length, targets[0].Description);
        AutomationProperties.SetName(button, title);
        button.ToolTip = title;
        if (targets.Length == 1)
        {
            button.Click += (_, _) => JumpToMarker(targets[0]);
        }
        else
        {
            button.Click += (_, _) =>
            {
                if (button.ContextMenu is null)
                {
                    var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Left, MaxHeight = 360 };
                    foreach (var target in targets)
                    {
                        var option = new MenuItem { Header = target.Description };
                        option.Click += (_, _) => JumpToMarker(target);
                        menu.Items.Add(option);
                    }
                    button.ContextMenu = menu;
                }
                button.ContextMenu.IsOpen = true;
            };
        }
        return new MarkerBucket(button, shape, targets, isMine);
    }

    private async void JumpToMarker(MarkerTarget target)
    {
        if (target.LocalItem is { } item)
        {
            JumpTo(item);
        }
        else if (target.Id is { } id && FindAncestor<ChatView>(this) is { } view)
        {
            StopGlide();
            try { await view.NavigateReplyCueAsync(id); }
            catch (OperationCanceledException) { }
            catch (Exception) { /* The marker remains available for a retry. */ }
        }
    }

    private void HighlightMarkers(int first, int last)
    {
        foreach (var bucket in markerBuckets)
        {
            var current = first >= 0 && bucket.Targets.Any(target => target.Index >= first && target.Index <= last);
            bucket.Shape.Opacity = current ? 1 : 0.55;
            bucket.Shape.Width = bucket.IsMine ? current ? 22 : 15 : current ? 9 : 7;
            bucket.Shape.Height = bucket.IsMine ? 3 : bucket.Shape.Width;
            AutomationProperties.SetItemStatus(bucket.Button, current ? Loc.T("Chat.0571") : "");
        }
    }
}
