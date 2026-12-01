using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    private static MetaEntriesView LegacyPermissionEntries(bool live = true) => new()
    {
        Http = true, Mcp = true, A2a = false, EventStream = true,
        LivePermissionModes = live, SessionPermissionModes = true, BranchSessions = true
    };

    private static void CheckLegacyPermissionMenu(string? screenshots)
    {
        const string write = ReceiverPermissionModes.WorkspaceWrite, full = ReceiverPermissionModes.FullAccess;
        using var hub = new BranchHub(entries: LegacyPermissionEntries());
        hub.Foreground.Add(hub.B1);
        hub.SetLivePermission("小岚", write, write, "applied", 4, readBack: write);
        hub.SetLivePermission("阿澈", write, write, "applied", 7, readBack: write);
        hub.SetLivePermission("木木", write, write, "applied", 2, readBack: write);
        hub.SetSessionPermissionCapability("木木");
        hub.SetPermissionSession("木木", closed: true, confirmed: false, clearApplied: true);
        hub.SetLivePermissionCapability("老周", ReceiverCapabilityStates.Unsupported);
        var group = new GroupViewModel("合成旧服务权限群", "固定测试", [Colors.CadetBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        var model = branches.PermissionSettings;
        Pump(branches.RefreshSessionsAsync());
        Pump(model.RefreshAsync());
        Assert(hub.PermissionSessionReads < 25, "legacy permission refresh continuously rescheduled session queries");
        Assert(!hub.Gateway.SupportsBranchPermissionSettings && model.Settings is null && model.CanEdit,
            "legacy live-capable Hub disabled all common permission choices or invented a durable policy");
        hub.FailNextPermissionSessionRead = true;
        Pump(model.RefreshAsync());
        Assert(model.ProblemFor(full)?.Contains("暂时读不到", StringComparison.Ordinal) == true,
            "legacy session read failure was silently presented as a fresh snapshot");
        Pump(model.RefreshAsync());
        var menu = PermissionMenu.BuildSessionMenu(model);
        CheckTwoPermissionModes(menu, enabled: true);
        foreach (var mode in new[] { write, full })
        {
            var problem = model.ProblemFor(mode);
            Assert(problem?.Contains("老周", StringComparison.Ordinal) == true && problem.Contains("不支持", StringComparison.Ordinal)
                && problem.Contains("青禾", StringComparison.Ordinal), "legacy menu did not name unavailable friends before selection");
        }
        if (screenshots is not null)
        {
            var anchor = new Button { Content = "会话权限", Width = 100, Height = 32 };
            var preview = new Window { Content = anchor, Width = 440, Height = 160, ShowActivated = false, ShowInTaskbar = false };
            preview.Show(); menu.PlacementTarget = anchor; menu.IsOpen = true; Drain();
            SaveElement(menu, screenshots, "legacy-permission-menu.png");
            var tip = new ToolTip { Content = PermissionChoice(menu, "完全权限").ToolTip, PlacementTarget = anchor, IsOpen = true };
            Drain(); SaveElement(tip, screenshots, "legacy-permission-reasons.png"); tip.IsOpen = false;
            menu.IsOpen = false; preview.Close(); Drain();
        }
        var original = hub.BaseWorkspace("小岚");
        var stale = PermissionChoice(menu, "完全权限");
        // A failed first request must not prevent another supported receiver, including a closed next-open preference.
        hub.NativePermissionFailures[hub.Membership("小岚")] = new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Fixed receiver busy");
        Click(stale);
        WaitFor(() => hub.NativePermissionCalls.Count == 3 && !model.IsSubmitting, "partial legacy permission request");
        Assert(hub.NativePermissionCalls.All(call => call.Command.MembershipId != hub.Membership("老周") && call.Command.MembershipId != hub.Membership("青禾")),
            "legacy common selection sent a request to an unsupported receiver");
        Assert(hub.BaseWorkspace("阿澈").PermissionMode == full && hub.BaseWorkspace("木木").PermissionMode == full
            && hub.PermissionSessionState("木木") == "closed", "a receiver failure blocked eligible peers or opened a closed session");
        Assert(hub.BaseWorkspace("小岚").Generation == original.Generation && hub.BaseWorkspace("小岚").RequestId == original.RequestId
            && hub.BaseWorkspace("小岚").HistoryAfterEventSeq == original.HistoryAfterEventSeq && hub.SessionRequests.Count == 0,
            "permission selection changed session identity/history or reopened a session");
        Assert(model.ProblemFor(full)?.Contains("小岚", StringComparison.Ordinal) == true,
            "legacy partial failure did not identify the receiver");
        Assert(hub.DefaultPolicyWrites.Count == 0 && hub.MemberPolicyWrites.Count == 0,
            "legacy fallback invoked unavailable policy APIs");

        var calls = hub.NativePermissionCalls.Count;
        Click(stale); Drain();
        Assert(hub.NativePermissionCalls.Count == calls, "an old menu reused obsolete receiver permission revisions");
        hub.NativePermissionFailures.Clear();
        Pump(model.RefreshAsync());
        var next = PermissionChoice(PermissionMenu.BuildSessionMenu(model), "完全权限");
        group.ApplyReadOnly(true, "固定只读检查");
        Click(next); Drain();
        Assert(hub.NativePermissionCalls.Count == calls, "read-only legacy conversation sent permission commands");
        group.ApplyReadOnly(false, null);

        // A lost native reply can only be retried with the original per-receiver key and captured CAS command.
        hub.LoseNativePermissionReplyFor = hub.Membership("小岚");
        var retry = model.CaptureSelection(full, "fixed-legacy-unknown");
        Pump(retry());
        var unknown = hub.NativePermissionCalls.Last(call => call.Command.MembershipId == hub.Membership("小岚"));
        Assert(model.ProblemFor(full)?.Contains("未确认", StringComparison.Ordinal) == true,
            "lost per-receiver reply was presented as a confirmed save");
        Pump(model.CaptureSelection(full, "fixed-legacy-unknown-reopened")());
        var replay = hub.NativePermissionCalls.Last(call => call.Command.MembershipId == hub.Membership("小岚"));
        Assert(unknown.Key == replay.Key && unknown.Command == replay.Command,
            "unknown legacy retry replaced its key or captured CAS fences");
        Assert(hub.SessionRequests.Count == 0, "legacy retry reopened a native session");

        calls = hub.NativePermissionCalls.Count;
        var branchChoice = model.CaptureSelection(write, "fixed-legacy-old-branch");
        branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
        WaitFor(() => branches.ViewedBranchId == hub.B2 && !group.IsHistoryLoading, "legacy branch switch");
        Pump(branchChoice());
        Assert(hub.NativePermissionCalls.Count == calls, "legacy old-branch selector sent commands after navigation");
        branches.RequestSwitchCommand.Execute(Row(branches, hub.B1));
        WaitFor(() => branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading, "legacy branch return");
        Pump(model.RefreshAsync());
        var currentScope = true;
        var scopedChoice = model.CaptureSelection(write, "fixed-legacy-old-scope", () => currentScope);
        currentScope = false;
        Pump(scopedChoice());
        Assert(hub.NativePermissionCalls.Count == calls, "a dismissed legacy selector retained authority over its former group");

        foreach (var name in new[] { "小岚", "阿澈", "木木" }) hub.SetLivePermissionCapability(name, ReceiverCapabilityStates.Unsupported);
        branches.ApplyMembers(hub.PermissionMembers());
        Pump(branches.RefreshSessionsAsync()); Pump(model.RefreshAsync());
        CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(model), enabled: false);
        Assert(model.ProblemFor(write)?.Contains("不支持", StringComparison.Ordinal) == true,
            "all-unsupported legacy menu omitted its disable reason");
        using var ancient = new BranchHub(entries: LegacyPermissionEntries(live: false));
        var ancientGroup = new GroupViewModel("无权限接口合成群", "固定测试", [Colors.Teal], [], new ProjectMessageChannel(ancient.Gateway, ancient.ProjectId))
            { ProjectId = ancient.ProjectId };
        using var ancientBranches = new ConversationBranchesViewModel(ancient.Gateway, ancient.ProjectId, ancientGroup);
        ancientBranches.ApplyProject(ancient.B1, 0);
        Pump(ancientBranches.PermissionSettings.RefreshAsync());
        CheckTwoPermissionModes(PermissionMenu.BuildSessionMenu(ancientBranches.PermissionSettings), enabled: false);
        Assert(ancientBranches.PermissionSettings.ProblemFor(full)?.Contains("升级服务", StringComparison.Ordinal) == true
            && ancient.NativePermissionCalls.Count == 0, "a service without either permission API was treated as supported");
        Console.WriteLine("PASS: legacy Hub missing common-policy meta still switches supported peers; unsupported names, partial errors, closed preference, CAS, unknown-key replay and no reopen");
    }

    internal sealed partial class BranchHub
    {
        public readonly List<(RequestReceiverPermissionModeCommand Command, string Key)> NativePermissionCalls = [];
        public readonly Dictionary<Guid, Exception> NativePermissionFailures = [];
        public Guid? LoseNativePermissionReplyFor;
        private readonly Dictionary<string, CommandResult<ReceiverWorkspaceView>> nativePermissionReplays = [];

        public IReadOnlyList<HarnessHub.Contracts.Queries.MemberView> PermissionMembers() => Snapshot().Members;

        public void SetLivePermissionCapability(string name, string state) => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Capabilities = new Dictionary<string, ReceiverCapability>(member.Receiver!.Capabilities!)
                { [ReceiverCapabilityKeys.LivePermissionModes] = new() { State = state } }
            }
        });

        public void SetSessionPermissionCapability(string name) => Update(name, member => member with
        {
            Receiver = member.Receiver! with
            {
                Capabilities = new Dictionary<string, ReceiverCapability>(member.Receiver!.Capabilities!)
                { [ReceiverCapabilityKeys.SessionPermissionModes] = new() { State = ReceiverCapabilityStates.Supported } }
            }
        });

        private async Task<CommandResult<ReceiverWorkspaceView>> WriteNativePermission(RequestReceiverPermissionModeCommand command, CommandOptions options)
        {
            if (HoldNativePermission is { } hold) await hold.Task;
            return await Run(() =>
            {
            NativePermissionCalls.Add((command, options.IdempotencyKey));
            if (nativePermissionReplays.TryGetValue(options.IdempotencyKey, out var replay)) return replay;
            if (NativePermissionFailures.TryGetValue(command.MembershipId, out var failure)) throw failure;
            var result = Permission(command);
            nativePermissionReplays[options.IdempotencyKey] = result;
            if (LoseNativePermissionReplyFor == command.MembershipId)
            {
                LoseNativePermissionReplyFor = null;
                throw new IOException("Fixed lost permission response");
            }
            return result;
            });
        }
    }
}
