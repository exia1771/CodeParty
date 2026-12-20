using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// The left rail's branch tree (2026-11-10 一期). When the rail expands, every conversation that is not open here reads
/// its branch list once (a few at a time, never on the Dispatcher); the open conversation uses its live list. Row actions
/// (查看 / 新窗口 / fork / 改名 / 删除 / 新建) act through the conversation's <see cref="ConversationBranchesViewModel"/>:
/// a conversation that is not open is opened first, then the action runs once its list is read.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const int RailBranchReadConcurrency = 4;
    private int railBranchSerial;
    private int openRailBranchSerial;
    private long railBranchNavigationSerial;
    private CancellationTokenSource? railBranchTipCts;
    private GroupViewModel? railBranchTipGroup;

    /// <summary>Reads branch lists for conversations that are not open (called when the rail expands or the list changes).</summary>
    public async Task RefreshRailBranchesAsync()
    {
        if (IsRailTransitioning)
        {
            railPendingBranchRefresh = true;
            return;
        }

        if (!IsRailExpanded || isShuttingDown) return;
        var serial = ++railBranchSerial;
        var now = DateTimeOffset.UtcNow;
        var targets = Groups
            .Where(group => group.ProjectId is not null && group.Branches is not { IsListLoaded: true } && group.RailBranchesStale(now))
            .ToArray();
        using var gate = new SemaphoreSlim(RailBranchReadConcurrency);
        await Task.WhenAll(targets.Select(async group =>
        {
            await gate.WaitAsync().ConfigureAwait(true);
            try
            {
                var view = await gateway.QueryAsync((queries, token) => queries.GetConversationBranchesAsync(group.ProjectId!.Value, token), CancellationToken.None)
                    .ConfigureAwait(true);
                if (serial == railBranchSerial || !group.HasRailBranches) group.ApplyRailBranches(view, DateTimeOffset.UtcNow);
            }
            catch
            {
                // A conversation whose list cannot be read just shows no rows; opening it reads again.
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(true);
    }

    internal long RailBranchNavigationSerial => railBranchNavigationSerial;
    internal int OpenRailBranchSerial => openRailBranchSerial;
    internal bool HasDormantConnection(GroupViewModel group) => dormant.ContainsKey(group);

    internal void InvalidateRailBranchNavigation() => railBranchNavigationSerial++;

    /// <summary>Loads the hovered conversation's branches without blocking hover open.</summary>
    public void PrepareRailBranchTip(GroupViewModel group)
    {
        if (!ReferenceEquals(railBranchTipGroup, group)) CancelRailBranchTip();

        if (!gateway.SupportsConversationBranches || group.Branches is { IsSupported: false })
        {
            group.MarkRailBranchTipUnsupported();
            return;
        }

        var isLive = !dormant.ContainsKey(group);
        if (group.ProjectId is not { } projectId || !group.NeedsRailBranchTipRead(DateTimeOffset.UtcNow, isLive))
        {
            return;
        }

        CancelRailBranchTip();
        var cts = new CancellationTokenSource();
        railBranchTipCts = cts;
        railBranchTipGroup = group;
        var version = group.BeginRailBranchTipRead();
        var generation = gateway.Generation;
        _ = ReadRailBranchTipAsync(group, projectId, version, generation, cts);
    }

    /// <summary>Cancels any in-flight hover card branch read when leaving the avatar, switching avatars, or shutting down.</summary>
    public void CancelRailBranchTip(GroupViewModel? group = null)
    {
        if (group is not null && !ReferenceEquals(railBranchTipGroup, group)) return;
        if (railBranchTipCts is { } cts)
        {
            railBranchTipCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        if (railBranchTipGroup is { } activeGroup)
        {
            railBranchTipGroup = null;
            activeGroup.CancelRailBranchTipRead();
        }
    }

    private async Task ReadRailBranchTipAsync(GroupViewModel group, Guid projectId, int version, long generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var view = await gateway.QueryAsync((queries, queryToken) => queries.GetConversationBranchesAsync(projectId, queryToken), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested || generation != gateway.Generation || isShuttingDown)
            {
                group.CancelRailBranchTipRead(version);
                return;
            }
            group.CompleteRailBranchTipRead(view, version, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            group.CancelRailBranchTipRead(version);
        }
        catch (Exception exception) when (IsUnsupportedBranchesException(exception))
        {
            if (token.IsCancellationRequested || generation != gateway.Generation || isShuttingDown)
            {
                group.CancelRailBranchTipRead(version);
                return;
            }
            group.MarkRailBranchTipUnsupported(version);
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested || generation != gateway.Generation || isShuttingDown)
            {
                group.CancelRailBranchTipRead(version);
                return;
            }
            group.FailRailBranchTipRead(version);
        }
        finally
        {
            if (ReferenceEquals(railBranchTipCts, cts))
            {
                railBranchTipCts = null;
                railBranchTipGroup = null;
                cts.Dispose();
            }
        }
    }

    private static bool IsUnsupportedBranchesException(Exception exception) =>
        exception is NotSupportedException
            or HarnessHubBusinessException { Code: BusinessErrorCodes.UnsupportedCapability or BusinessErrorCodes.UnsupportedContractVersion };

    /// <summary>Click on a branch row: open its conversation and show that branch.</summary>
    public void OpenRailBranch(GroupViewModel group, ConversationBranchItemViewModel item)
    {
        if (!gateway.SupportsConversationBranches || group.IsRailTipBranchesUnsupported || group.Branches is { IsSupported: false })
        {
            return;
        }

        var serial = ++openRailBranchSerial;
        _ = WithRailBranchesAsync(group, async (branches, expectedNavigation, expectedGeneration) =>
        {
            // Dormant conversations keep their pre-suspend IsListLoaded cache; refresh if the hover card found a newer branch.
            if (branches.Branches.All(row => row.BranchId != item.BranchId))
            {
                var expectedViewSerial = branches.ViewSelectionSerial;
                await branches.RefreshAsync().ConfigureAwait(true);
                if (!IsRailBranchActionCurrent(group, branches, expectedNavigation, expectedGeneration, serial)
                    || branches.ViewSelectionSerial != expectedViewSerial)
                {
                    return;
                }
            }
            branches.ViewFromRail(item);
        }, serial);
    }

    // Search uses the same selection as a rail click. Wait for cold start / resume before browsing,
    // and yield to a newer rail selection even if its connection completed first.
    internal async Task<GroupViewModel> SelectSearchTargetAsync(GroupViewModel group, Guid? branchId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (group.ProjectId is not { } projectId || !serviceGroups.Contains(group) || !group.IsListed) throw new InvalidOperationException();
        OpenConversation(group);
        var serial = railBranchNavigationSerial;
        var generation = gateway.Generation;
        async Task WaitForChatAsync(GroupViewModel target)
        {
            if (!live.TryGetValue(target, out var entry)) throw new InvalidOperationException();
            await entry.Ready.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (isShuttingDown || serial != railBranchNavigationSerial || generation != gateway.Generation ||
                !ReferenceEquals(SelectedGroup, group) || live.GetValueOrDefault(target) != entry)
                throw new OperationCanceledException();
            if (!entry.Connection.IsLoaded) throw new InvalidOperationException();
        }
        await WaitForChatAsync(group);
        if (branchId is null || branchId == Guid.Empty) return group;
        if (group.Branches is not { IsSupported: true } branches) throw new InvalidOperationException();
        var choice = branches.ViewSelectionSerial;
        if (branches.IsListLoaded && branches.Branches.All(row => row.BranchId != branchId))
            await branches.RefreshAsync();
        else
            await branches.EnsureListAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (branches.ViewSelectionSerial != choice || !IsRailBranchActionCurrent(group, branches, serial, generation, null))
            throw new OperationCanceledException();
        var hit = branches.Branches.FirstOrDefault(row => row.BranchId == branchId) ?? throw new InvalidOperationException();
        var rowId = hit.SideQuestionSourceBranchId ?? hit.BranchId;
        var row = branches.Branches.FirstOrDefault(item => item.BranchId == rowId) ?? throw new InvalidOperationException();
        branches.ViewFromRail(row);
        if (branches.ViewedBranchId != rowId) throw new InvalidOperationException();
        group.RaiseRailBranches();
        if (!hit.IsSideQuestion) return group;

        // Side questions are deliberately absent from the list. Keep the source selected there.
        OpenBranchWindow(group, hit.BranchId);
        var side = branchViews[(projectId, hit.BranchId)];
        await WaitForChatAsync(side);
        if (branches.ViewedBranchId != rowId) throw new OperationCanceledException();
        return side;
    }

    /// <summary>Row pop-out button / menu: the branch in its own window (CB-C2).</summary>
    public void OpenRailBranchWindow(GroupViewModel group, ConversationBranchItemViewModel item) => OpenBranchWindow(group, item.BranchId);

    /// <summary>“新建分支” at the end of the conversation row; true only if a branch was created and shown here.</summary>
    public async Task<bool> CreateRailBranchAsync(GroupViewModel group)
    {
        ConversationBranchItemViewModel? created = null;
        await WithRailBranchesAsync(group, async branches => created = await branches.CreateAndViewAsync());
        return created is not null && ReferenceEquals(SelectedRailEntry?.Conversation, group);
    }

    /// <summary>Right-click “分叉”: a new branch that references the source branch (friends read it as background).</summary>
    public void ForkRailBranch(GroupViewModel group, ConversationBranchItemViewModel item) =>
        _ = WithRailBranchesAsync(group, async branches =>
        {
            if (await branches.ForkAsync(item) is not null) group.AddBranchReference(item.BranchId, item.Title);
        });

    /// <summary>Row trash / menu “删除”: the existing confirm-then-delete path of the branch list.</summary>
    /// <summary>Right-click “重命名…”: the branch row turns into an inline title box (Enter saves, Esc cancels).</summary>
    public void RenameRailBranch(GroupViewModel group, ConversationBranchItemViewModel item) =>
        _ = WithRailBranchesAsync(group, branches =>
        {
            if (branches.Branches.FirstOrDefault(row => row.BranchId == item.BranchId) is { } live && branches.BeginRenameCommand.CanExecute(live))
                branches.BeginRenameCommand.Execute(live);
            return Task.CompletedTask;
        });

    /// <param name="confirm">
    /// The popup confirmation for this window. The branch list only had one while its own window was open, so the rail's trash
    /// did nothing (2026-11-10 Exia：“会话删除按钮无效，点了不会删”); the rail now lends its own when none is set.
    /// </param>
    public void DeleteRailBranch(GroupViewModel group, ConversationBranchItemViewModel item, Func<ConfirmRequest, Task<bool>>? confirm = null) =>
        _ = WithRailBranchesAsync(group, branches =>
        {
            if (branches.Confirm is null && confirm is not null) branches.Confirm = confirm;
            if (branches.Branches.FirstOrDefault(row => row.BranchId == item.BranchId) is not { } live) return Task.CompletedTask;
            // 有其他会话时先切换视图；最后一个会话可以直接删除。
            if (live.IsViewed && branches.OrdinaryBranches.Where(row => row != live).MaxBy(row => row.LastActiveAt) is { } other) branches.ViewFromRail(other);
            if (branches.RequestDeleteCommand.CanExecute(live)) branches.RequestDeleteCommand.Execute(live);
            return Task.CompletedTask;
        });

    /// <summary>Opens the conversation if needed and runs <paramref name="action"/> once its branch list is read (gives up after ~6 s).</summary>
    internal Task WithRailBranchesAsync(GroupViewModel group, Func<ConversationBranchesViewModel, Task> action) =>
        WithRailBranchesAsync(group, (branches, _, _) => action(branches), expectedActionSerial: null);

    private async Task WithRailBranchesAsync(
        GroupViewModel group,
        Func<ConversationBranchesViewModel, long, long, Task> action,
        int? expectedActionSerial)
    {
        if (!gateway.SupportsConversationBranches || group.IsRailTipBranchesUnsupported || group.Branches is { IsSupported: false })
        {
            return;
        }

        InvalidateRailBranchNavigation();
        if (!ReferenceEquals(SelectedGroup, group)) OpenConversation(group);
        var expectedNavigation = railBranchNavigationSerial;
        var expectedGeneration = gateway.Generation;

        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (!IsRailBranchActionCurrent(group, branches: null, expectedNavigation, expectedGeneration, expectedActionSerial))
            {
                return;
            }
            if (group.Branches is { } branches)
            {
                if (!branches.IsSupported) return;
                await branches.EnsureListAsync().ConfigureAwait(true);
                if (!IsRailBranchActionCurrent(group, branches, expectedNavigation, expectedGeneration, expectedActionSerial))
                {
                    return;
                }
                if (branches.IsListLoaded)
                {
                    await action(branches, expectedNavigation, expectedGeneration).ConfigureAwait(true);
                    if (!IsRailBranchActionCurrent(group, branches, expectedNavigation, expectedGeneration, expectedActionSerial))
                    {
                        return;
                    }
                    group.RaiseRailBranches();
                    return;
                }
            }
            await Task.Delay(50).ConfigureAwait(true);
            if (!IsRailBranchActionCurrent(group, branches: null, expectedNavigation, expectedGeneration, expectedActionSerial))
            {
                return;
            }
        }
    }

    private bool IsRailBranchActionCurrent(
        GroupViewModel group,
        ConversationBranchesViewModel? branches,
        long expectedNavigation,
        long expectedGeneration,
        int? expectedActionSerial) =>
        !isShuttingDown
        && gateway.SupportsConversationBranches
        && !group.IsRailTipBranchesUnsupported
        && ReferenceEquals(SelectedGroup, group)
        && railBranchNavigationSerial == expectedNavigation
        && gateway.Generation == expectedGeneration
        && (expectedActionSerial is not { } serial || serial == openRailBranchSerial)
        && (branches is null || (ReferenceEquals(group.Branches, branches) && branches.IsSupported));
}
