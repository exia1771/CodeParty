using HarnessHub.Client.ViewModels.Branches;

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

    /// <summary>Click on a branch row: open its conversation and show that branch.</summary>
    public void OpenRailBranch(GroupViewModel group, ConversationBranchItemViewModel item) =>
        _ = WithRailBranchesAsync(group, branches =>
        {
            branches.ViewFromRail(item);
            return Task.CompletedTask;
        });

    /// <summary>Row pop-out button / menu: the branch in its own window (CB-C2).</summary>
    public void OpenRailBranchWindow(GroupViewModel group, ConversationBranchItemViewModel item) => OpenBranchWindow(group, item.BranchId);

    /// <summary>“新建分支” at the end of the conversation row.</summary>
    public void CreateRailBranch(GroupViewModel group) => _ = WithRailBranchesAsync(group, branches => branches.CreateAndViewAsync());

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
            // 会话不再分主次、允许全部删除（2026-11-10）：删正在看的会话前先转到最近活跃的另一个；只剩它时交给服务端（C2 删光后建空会话）。
            if (live.IsViewed && branches.Branches.Where(row => row != live).MaxBy(row => row.LastActiveAt) is { } other) branches.ViewFromRail(other);
            if (branches.RequestDeleteCommand.CanExecute(live)) branches.RequestDeleteCommand.Execute(live);
            return Task.CompletedTask;
        });

    /// <summary>Opens the conversation if needed and runs <paramref name="action"/> once its branch list is read (gives up after ~6 s).</summary>
    internal async Task WithRailBranchesAsync(GroupViewModel group, Func<ConversationBranchesViewModel, Task> action)
    {
        if (!ReferenceEquals(SelectedGroup, group)) OpenConversation(group);
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (!ReferenceEquals(SelectedGroup, group)) return; // the user moved on
            if (group.Branches is { } branches)
            {
                await branches.EnsureListAsync().ConfigureAwait(true);
                if (branches.IsListLoaded)
                {
                    await action(branches).ConfigureAwait(true);
                    group.RaiseRailBranches();
                    return;
                }
            }
            await Task.Delay(50).ConfigureAwait(true);
        }
    }
}
