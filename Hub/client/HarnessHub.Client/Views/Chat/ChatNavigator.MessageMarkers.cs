using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatNavigator
{
    private const int MaxMarkerReadAttempts = 3;
    private readonly HashSet<Guid> markerRoots = [];
    private readonly HashSet<Guid> pendingMarkerRoots = [];
    private readonly Dictionary<Guid, MessageMarkerView[]> rootMarkers = [];
    private readonly List<MarkerBucket> markerBuckets = [];
    private GroupViewModel? markerGroup;
    private CancellationTokenSource? markerRead;
    private bool markerRetriesPaused;

    private enum MarkerKind { Mine, Mention, Reply }

    private sealed record MarkerTarget(Guid? Id, Guid? RootId, int Index, MarkerKind Kind, string Description, MessageItemViewModel? LocalItem,
        string? RemoteAuthor = null, string? RemoteTime = null, string? RemoteBody = null);

    private sealed class MarkerBucket(MarkerTarget first)
    {
        public List<MarkerTarget> Targets { get; } = [first];
        public int Position { get; set; }
        public MarkerTarget Current => Targets[Position];
        public bool HasMore => Targets.Count > 1;
        public bool IsMine => first.Kind == MarkerKind.Mine;
        public string Icon => first.Kind == MarkerKind.Reply ? "Reply" : "AtSign";
        public string CountText => Targets.Count > 99 ? "99+" : Targets.Count.ToString();
        public string BrushKey => first.Kind switch
        {
            MarkerKind.Mine => "Brush.AccentStrong",
            MarkerKind.Mention => "Brush.Warning",
            _ => "Brush.Info",
        };
    }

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
        var rootPositions = new Dictionary<Guid, int>();
        var loaded = new Dictionary<Guid, (MessageItemViewModel Message, int Index)>();
        for (var index = 0; index < count; index++)
        {
            switch (list.Items[index])
            {
                case ApprovalRunViewModel run:
                    foreach (var card in run.Cards) rootPositions.TryAdd(card.MessageId, index);
                    break;
                case InteractionCardViewModel interaction:
                    rootPositions.TryAdd(interaction.MessageId, index);
                    break;
                case DecisionCardViewModel decision:
                    rootPositions.TryAdd(decision.MessageId, index);
                    break;
                case MessageItemViewModel { MessageId: { } id } message:
                    loaded.TryAdd(id, (message, index));
                    if (!message.IsReply) rootPositions.TryAdd(id, index);
                    break;
            }
        }

        var targets = new List<MarkerTarget>();
        var seen = new HashSet<Guid>();
        for (var index = 0; index < count; index++)
        {
            if (list.Items[index] is not MessageItemViewModel message) continue;
            var kind = message.IsMine ? MarkerKind.Mine
                : MentionText.MentionsSelf(message.Body, markerGroup?.UserCallName) ? MarkerKind.Mention
                : message.ReplyToMessageId is { } replyTo && loaded.TryGetValue(replyTo, out var parent) && parent.Message.IsMine
                    ? MarkerKind.Reply : (MarkerKind?)null;
            if (kind is null || message.MessageId is { } id && !seen.Add(id)) continue;
            targets.Add(LocalTarget(message, index, kind.Value));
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
                if (!seen.Add(mark.MessageId)) continue;
                var kind = mark.AuthorAgentId is null ? MarkerKind.Mine
                    : mark.MentionsSelf ? MarkerKind.Mention : MarkerKind.Reply;
                // A flat reply has its own row. Only off-page replies use their thread as a position estimate.
                targets.Add(loaded.TryGetValue(mark.MessageId, out var row)
                    ? LocalTarget(row.Message, row.Index, kind)
                    : RemoteTarget(mark, root, index, kind));
            }
        }

        var anchor = SelectedTarget;
        markerBuckets.Clear();
        canGroup = false;
        foreach (var target in targets.OrderBy(target => target.Index))
        {
            var previous = markerBuckets.LastOrDefault();
            if (target.RootId is { } root && previous?.Current.RootId == root && previous.Current.Kind == target.Kind)
            {
                canGroup = true;
                if (grouped)
                {
                    previous.Targets.Add(target);
                    continue;
                }
            }
            markerBuckets.Add(new MarkerBucket(target));
        }
        RestoreSelection(anchor);
        ResetPageLayout();
    }

    private static MarkerTarget LocalTarget(MessageItemViewModel message, int index, MarkerKind kind)
    {
        var line = message.ListPreviewLine;
        if (line.Length > 60) line = line[..60] + "\u2026";
        var preview = message.IsMine ? $"{message.TimeText}  {line}" : $"{message.AuthorName} · {message.TimeText}  {line}";
        return new(message.MessageId, message.ParentMessageId ?? message.MessageId, index, kind, preview, message);
    }

    private MarkerTarget RemoteTarget(MessageMarkerView mark, Guid root, int index, MarkerKind kind)
    {
        var author = mark.AuthorAgentId is { } id
            ? markerGroup?.MentionMembers.FirstOrDefault(member => member.AgentId == id)?.Name ?? Loc.T("Ui.0046")
            : Loc.T("Shell.0003");
        var where = mark.MessageId == mark.RootId ? Loc.T("Chat.0563") : Loc.T("Chat.0564");
        var relation = mark.MentionsSelf && mark.RepliesToSelf ? Loc.T("Chat.0565")
            : mark.MentionsSelf ? Loc.T("Chat.0566") : mark.RepliesToSelf ? Loc.T("Chat.0567") : "";
        var time = mark.CreatedAt.ToLocalTime();
        var description = $"{author} · {where}{relation} · {time:MM-dd HH:mm:ss}";
        return new(mark.MessageId, root, index, kind, description, null,
            RemoteAuthor: mark.AuthorAgentId is not null ? author : null,
            RemoteTime: time.ToString("HH:mm"),
            RemoteBody: $"{where}{relation}");
    }

}
