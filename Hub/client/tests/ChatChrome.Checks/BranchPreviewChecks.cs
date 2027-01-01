using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class ConversationBranchChecks
{
    internal static void CheckBranchPreview()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        hub.Foreground.Add(hub.B1);
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        hub.ReportBranch(hub.B2, ReceiverActivities.Idle, BranchRuntime(200, 2, "2") with
        {
            Model = new RuntimeModel { Id = "preview-model", Basis = ModelBasis.Effective }
        });
        var group = new GroupViewModel("合成预览群", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var model = group.Branches!;
        model.IsWindowOpen = true;
        WaitFor(() => model.PreviewBranch?.BranchId == hub.B1 && model.ViewedSession is { OpenCount: 5 }, "initial branch preview");
        var viewed = Row(model, hub.B1);
        var target = Row(model, hub.B2);
        var actualRows = model.Members.ToArray();
        var pageCount = hub.BranchPageCalls.Count;
        var preferred = group.PreferredBranchId;
        var selection = model.ViewSelectionSerial;
        var changed = 0;
        model.ViewedBranchChanged += () => changed++;
        group.Draft = "保留当前分支草稿";
        var read = group.ReadThroughForBranch(hub.B2);
        model.NoteFriendMessage(hub.B2, read + 1);
        model.Preview(target);
        Drain();
        Assert(target.IsPreviewed && !viewed.IsPreviewed && viewed.IsViewed && !target.IsViewed
            && model.PreviewBranch == target && model.CanDeletePreview && !model.CanDeleteViewed
            && model.PreviewMembers.Single(row => row.Name == "小岚") is { BranchId: var branch, Phase: BranchMemberPhase.Ready, ModelText: "preview-model" }
            && branch == hub.B2 && model.PreviewMembers.Count(row => row.Phase == BranchMemberPhase.Closed) == 4
            && model.PreviewMembers.All(row => row.Activity is null) && model.ProgressText == model.ReadySummary
            && model.MembersHeading.Contains(target.Title), "preview did not use the target branch's own sessions");
        Assert(changed == 0 && model.ViewSelectionSerial == selection && model.ViewedBranch == viewed
            && group.PreferredBranchId == preferred && model.ActiveBranchId == hub.B1 && connection.ShownBranch == hub.B1
            && model.OtherUnreadCount == 1 && target.UnreadCount == 1 && group.ReadThroughForBranch(hub.B2) == read
            && model.Members.SequenceEqual(actualRows) && model.Members.All(row => row.BranchId == hub.B1)
            && group.Draft == "保留当前分支草稿" && Bodies(group).SequenceEqual(hub.Messages[hub.B1].Select(item => item.Body))
            && hub.BranchPageCalls.Count == pageCount && hub.SwitchCalls.Count == 0 && hub.SessionRequests.Count == 0,
            "preview changed chat, sessions, read positions or history");

        hub.FailRow("小岚", hub.B2, "invalid_path");
        Pump(model.RefreshSessionsAsync());
        Pump(model.RefreshAsync());
        Assert(model.PreviewBranch == target && model.ProgressTone == "warn" && model.ProgressText?.Contains("小岚") == true
            && model.Members.All(row => row.Phase == BranchMemberPhase.Ready), "refresh lost the preview or mixed failure state");
        var failed = model.PreviewMembers.Single(row => row.Name == "小岚");
        failed.RetryResumeCommand.Execute(null);
        model.Preview(Row(model, hub.B3));
        Assert(model.PreviewMembers.All(row => row.Phase == BranchMemberPhase.Closed && row.ModelText is null)
            && !model.HasProgress && model.MemberNotice is not null && hub.SessionRequests.Count == 0,
            "empty branch retained another branch's model, operation or failure");
        model.IsWindowOpen = false;
        Assert(model.PreviewBranch == viewed && model.PreviewMembers == model.Members && target.HasUnread,
            "closing the manager left a pending preview or marked it read");
        model.IsWindowOpen = true;
        model.Preview(target);
        model.RequestSwitchCommand.Execute(target);
        WaitFor(() => model.ViewedBranch == target && !target.HasUnread && Bodies(group).SequenceEqual(hub.Messages[hub.B2].Select(item => item.Body)),
            "explicit view request loaded target history");
        Assert(model.PreviewBranch == target && model.PreviewMembers == model.Members && changed == 1
            && group.ReadThroughForBranch(hub.B2) == read + 1, "view request did not commit exactly once");
        model.Preview(Row(model, hub.B4));
        model.ViewFromRail(viewed);
        WaitFor(() => model.ViewedBranch == viewed && model.PreviewBranch == viewed, "external view replaced the preview");
        var create = model.CreateForPreviewAsync("  只作预览  ");
        Pump(create);
        var created = create.Result!;
        Assert(created == model.PreviewBranch && created.Title == "只作预览" && hub.CreateCalls.Single().CreateOnly
            && model.ViewedBranch == viewed && model.ActiveBranchId == hub.B1 && changed == 2, "manager creation changed the view");
        Pump(model.RenameForPreviewAsync(created, "新标题"));
        Assert(created.Title == "新标题" && model.ViewedBranch == viewed, "rename missed the preview target");
        hub.DeleteServerSide(created.BranchId);
        WaitFor(() => !model.Branches.Contains(created), "preview deleted elsewhere");
        model.Preview(created);
        Assert(model.PreviewBranch == viewed && viewed.IsPreviewed && !created.IsPreviewed && changed == 2,
            "deleted or stale preview did not fall back to the actual branch");
        model.IsWindowOpen = false;
        CheckPinnedPreviewRoster();
        Console.WriteLine("PASS: branch preview, unread and history isolation, scoped members, create, rename, delete and pinned requests");
    }

    private static void CheckPinnedPreviewRoster()
    {
        using var hub = new BranchHub();
        var group = new GroupViewModel("固定分支预览", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, PinnedBranchId = hub.B1 };
        using var model = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group, hub.B1);
        group.SetBranches(model);
        model.ApplyProject(hub.B1, hub.Revision);
        WaitFor(() => model.IsListLoaded && model.HasSessionSnapshot, "pinned preview initialized");
        var source = hub.MemberOf("小岚");
        MemberView Clone(Guid scope, string name) => source with
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ScopeBranchId = scope, SourceAgentId = source.AgentId, Name = name
        };
        var local = Clone(hub.B1, "本地克隆");
        var remote = Clone(hub.B2, "目标克隆");
        model.ApplyMembers([source, local], [source, local, remote, Clone(hub.B2, "已归档") with { Archived = true }, Clone(hub.B3, "其他克隆")]);
        Guid? requested = null;
        model.OpenWindowRequested += id => requested = id;
        var target = Row(model, hub.B2);
        model.Preview(target);
        Assert(requested is null && model.PreviewMembers.Count == 2 && model.PreviewMembers.Single(row => row.IsClone).MembershipId == remote.MembershipId
            && model.Members.Single(row => row.IsClone).MembershipId == local.MembershipId && model.ActivityMembers.Count == 2
            && model.ActivityMembers.All(member => member.ScopeBranchId != hub.B2), "preview leaked a clone or opened a pinned window");
        model.ApplyMembers([source, local], [source, local]);
        Assert(model.PreviewMembers.Count == 1 && model.PreviewBranch == target, "removed clone remained in the preview");
        model.RequestSwitchCommand.Execute(target);
        Assert(requested == hub.B2 && model.ViewedBranchId == hub.B1 && model.PinnedBranchId == hub.B1,
            "a pinned view request did not open the target independently");
    }
}
