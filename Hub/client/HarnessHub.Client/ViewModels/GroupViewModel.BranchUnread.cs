namespace HarnessHub.Client.ViewModels;

/// <summary>Per-branch read positions. Project event sequences deduplicate watcher / live replay.</summary>
public sealed partial class GroupViewModel
{
    private readonly Dictionary<Guid, long> branchReadThrough = [];
    private readonly Dictionary<Guid, SortedSet<long>> unreadBranchMessages = [];
    private readonly SortedSet<long> unreadUnbranchedMessages = [];
    private readonly HashSet<Guid> deletedUnreadBranches = [];
    private long? branchReadBaseline;
    private bool branchBaselineEstablished;
    private bool restoredBranchReadState;
    private long branchReplayCursor;
    private bool hasBranchReadState;

    public IReadOnlyDictionary<Guid, long> BranchReadThrough => branchReadThrough;
    public event Action<Guid, long>? BranchReadChanged;
    public event Action<Guid>? BranchReadRemoved;
    public long BranchReplayCursor => Volatile.Read(ref hasBranchReadState) ? Volatile.Read(ref branchReplayCursor) : ReadThroughSeq;

    public void RestoreBranchReadThrough(IReadOnlyDictionary<Guid, long> saved)
    {
        restoredBranchReadState = saved.Count > 0;
        if (ReadThroughSeq > 0 || restoredBranchReadState)
        {
            branchReadBaseline ??= ReadThroughSeq;
            branchBaselineEstablished = true;
        }
        foreach (var (branchId, seq) in saved) branchReadThrough[branchId] = Math.Max(seq, branchReadThrough.GetValueOrDefault(branchId));
        RefreshBranchUnread();
    }

    /// <summary>First snapshot for a conversation never opened on this computer establishes its baseline.</summary>
    public void InitializeBranchReadBaseline(long seq)
    {
        if (seq <= 0 || branchBaselineEstablished) return;
        branchReadBaseline = ReadThroughSeq > 0 ? ReadThroughSeq : seq;
        branchBaselineEstablished = true;
        // The rail may arrive before the first snapshot and register provisional zero cursors. Only first-ever
        // positions migrate here; an explicitly restored zero is an intentional unread replay boundary.
        if (!restoredBranchReadState)
        {
            foreach (var id in branchReadThrough.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToArray())
                MarkBranchRead(id, branchReadBaseline.Value);
        }
    }

    public long ReadThroughForBranch(Guid branchId)
    {
        branchReadBaseline ??= ReadThroughSeq;
        return branchReadThrough.GetValueOrDefault(branchId, branchReadBaseline.Value);
    }

    public void NoteBranchMessage(Guid branchId, long seq, bool isRead = false)
    {
        if (seq <= 0 || deletedUnreadBranches.Contains(branchId)) return;
        if (isRead) { MarkBranchRead(branchId, seq); return; }
        if (seq <= ReadThroughForBranch(branchId)) return;
        // Materialize the inherited legacy threshold before project-level MarkRead advances it.
        if (!branchReadThrough.ContainsKey(branchId)) branchReadThrough[branchId] = ReadThroughForBranch(branchId);
        if (!unreadBranchMessages.TryGetValue(branchId, out var messages)) unreadBranchMessages[branchId] = messages = [];
        if (messages.Add(seq)) RefreshBranchUnread();
    }

    /// <summary>Older services and conversations without branch metadata retain the project-level read cursor.</summary>
    public void NoteUnbranchedMessage(long seq, bool isRead = false)
    {
        if (seq <= 0) return;
        if (isRead) { MarkUnbranchedRead(seq); return; }
        if (seq > ReadThroughSeq && unreadUnbranchedMessages.Add(seq)) RefreshBranchUnread();
    }

    public void MarkUnbranchedRead(long? throughSeq = null)
    {
        var seq = throughSeq ?? (unreadUnbranchedMessages.Count > 0 ? Math.Max(ReadThroughSeq, unreadUnbranchedMessages.Max) : ReadThroughSeq);
        if (AdvanceReadThrough(seq)) OnPropertyChanged(nameof(ReadThroughSeq));
        unreadUnbranchedMessages.RemoveWhere(value => value <= seq);
        RefreshBranchUnread();
    }

    public void MarkBranchRead(Guid branchId, long seq)
    {
        if (deletedUnreadBranches.Contains(branchId)) return;
        var previous = ReadThroughForBranch(branchId);
        var next = Math.Max(previous, seq);
        branchReadThrough[branchId] = next;
        if (unreadBranchMessages.TryGetValue(branchId, out var messages)) messages.RemoveWhere(value => value <= next);
        if (next != previous) BranchReadChanged?.Invoke(branchId, next);
        RefreshBranchUnread();
    }

    public void MarkKnownBranchRead(Guid branchId) => MarkBranchRead(branchId,
        unreadBranchMessages.TryGetValue(branchId, out var messages) && messages.Count > 0 ? messages.Max : ReadThroughForBranch(branchId));

    public void ForgetBranchUnread(Guid branchId)
    {
        deletedUnreadBranches.Add(branchId);
        unreadBranchMessages.Remove(branchId);
        branchReadThrough.Remove(branchId);
        BranchReadRemoved?.Invoke(branchId);
        RefreshBranchUnread();
    }

    internal void RegisterUnreadBranches(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (deletedUnreadBranches.Contains(id)) continue;
            if (branchReadThrough.ContainsKey(id)) continue;
            var seq = ReadThroughForBranch(id);
            branchReadThrough[id] = seq;
            BranchReadChanged?.Invoke(id, seq);
        }
        RefreshBranchUnread();
    }

    internal void RefreshBranchUnread()
    {
        if (branchReadThrough.Count > 0)
        {
            Volatile.Write(ref branchReplayCursor, branchReadThrough.Values.Min());
            Volatile.Write(ref hasBranchReadState, true);
        }
        else Volatile.Write(ref hasBranchReadState, false);
        var counts = unreadBranchMessages.ToDictionary(pair => pair.Key, pair => pair.Value.Count);
        foreach (var row in railRead.Concat(branches?.Branches ?? []).Distinct()) row.SetUnreadCount(counts.GetValueOrDefault(row.BranchId));
        UnreadCount = counts.Values.Sum() + unreadUnbranchedMessages.Count;
        branches?.NotifyUnreadChanged();
    }
}
