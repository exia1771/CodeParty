using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    private static void CheckPermissionSelection(string? screenshots)
    {
        const string write = ReceiverPermissionModes.WorkspaceWrite, full = ReceiverPermissionModes.FullAccess;
        using var hub = new BranchHub(entries: LegacyPermissionEntries());
        hub.Foreground.Add(hub.B1);
        foreach (var name in new[] { "小岚", "阿澈" })
        {
            hub.SetLivePermission(name, write, write, "applied", 4, readBack: write);
            hub.SetSessionPermissionCapability(name);
        }
        var group = new GroupViewModel("合成权限高亮群", "固定测试", [Colors.CadetBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = group.Branches!;
        var model = branches.PermissionSettings;
        Pump(model.RefreshAsync());
        var anchor = new Button { Content = "会话权限", Width = 100, Height = 32 };
        var window = new Window { Content = anchor, Width = 440, Height = 180, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        var menu = PermissionMenu.BuildSessionMenu(model);
        menu.PlacementTarget = anchor;
        menu.IsOpen = true; Drain();
        try
        {
            CheckSelectedPermission(menu, write, "已应用");
            Click(PermissionChoice(menu, "完全权限"));
            WaitFor(() => hub.NativePermissionCalls.Count == 2 && !model.IsSubmitting && model.SelectedMode == full, "saved full-access permission selection");
            CheckSelectedPermission(menu, full, "等待应用");
            Assert(hub.BaseWorkspace("小岚").Applied!.PermissionMode == write,
                "saved full-access setting was confused with the actual native mode");
            foreach (var (state, label, actual, error) in new[]
            {
                ("pending", "等待应用", write, (string?)null),
                ("applying", "应用中", write, (string?)null),
                ("deferred", "下一轮生效", write, (string?)null),
                ("failed", "应用失败", write, "native_rejected"),
                ("applied", "已应用", full, (string?)null)
            })
            {
                foreach (var name in new[] { "小岚", "阿澈" }) hub.ReportPermissionApplication(name, state, actual, error);
                Pump(model.RefreshAsync());
                CheckSelectedPermission(menu, full, label);
                var selected = PermissionChoice(menu, "完全权限");
                Pump(model.RefreshAsync());
                Assert(ReferenceEquals(selected, PermissionChoice(menu, "完全权限")), "identical permission polling rebuilt the selected choice");
                CheckSelectedPermission(menu, full, label);
                if (state == "deferred") SaveElement(menu, screenshots, "permission-selection-deferred.png");
                if (state == "failed")
                    Assert(model.ProblemFor(full)?.Contains("小岚", StringComparison.Ordinal) == true
                        && model.ProblemFor(write)?.Contains("小岚", StringComparison.Ordinal) != true,
                        "native failure was lost or attached to the wrong saved mode");
            }
            foreach (var name in new[] { "小岚", "阿澈" }) hub.SetPermissionSession(name, closed: true, confirmed: false, clearApplied: true);
            Pump(model.RefreshAsync());
            CheckSelectedPermission(menu, full, "下次开启生效");

            hub.SetLivePermission("小岚", write, write, "applied", 7, readBack: write);
            Pump(model.RefreshAsync());
            Assert(model.SelectedMode is null && menu.Items.OfType<MenuItem>().All(item => !item.IsChecked && item.InputGestureText == "部分好友")
                && model.SelectionHint.Contains("当前好友设置不同", StringComparison.Ordinal)
                && model.SelectionHint.Contains("小岚：工作区可写", StringComparison.Ordinal)
                && model.SelectionHint.Contains("阿澈：完全权限", StringComparison.Ordinal),
                "mixed saved modes were shown as a unified selection or left unexplained");

            // The temporary save label belongs to its captured branch only.
            var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.HoldNativePermission = hold;
            var saving = model.CaptureSelection(full, "fixed-saving-permission")();
            WaitFor(() => model.IsSubmitting, "held permission save");
            Assert(model.ChoiceStateFor(full) == "保存中", "pending save did not identify the attempted mode");
            branches.RequestSwitchCommand.Execute(Row(branches, hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && !group.IsHistoryLoading, "branch switch during permission save");
            Assert(model.ChoiceStateFor(full) != "保存中", "old branch's temporary selection leaked into the new branch");
            hold.SetResult(true); hub.HoldNativePermission = null; Pump(saving);
            Assert(hub.NativePermissionCalls.All(call => call.Command.BranchId == hub.B1) && hub.SessionRequests.Count == 0,
                "highlight updates retargeted a native request or reopened a session");
        }
        finally { menu.IsOpen = false; window.Close(); Drain(); }
        Console.WriteLine("PASS: saved permission highlight survives click/pending/applying/deferred/failed/polling; native state, mixed settings and branch-scoped save label stay distinct");
    }

    private static void CheckSelectedPermission(ItemsControl menu, string mode, string state)
    {
        var selected = PermissionChoice(menu, mode == ReceiverPermissionModes.FullAccess ? "完全权限" : "工作区可写");
        Assert(selected.IsChecked && selected.FontWeight == FontWeights.SemiBold
            && Equals(selected.Foreground, selected.FindResource("Brush.AccentStrong"))
            && selected.InputGestureText == state && AutomationProperties.GetName(selected).Contains("当前设置", StringComparison.Ordinal),
            "saved permission lost its check/highlight or reported the wrong application state: " + state);
        Assert(menu.Items.OfType<MenuItem>().Count(item => item.IsChecked) == 1, "permission menu highlighted multiple common settings");
    }

    internal sealed partial class BranchHub
    {
        public TaskCompletionSource<bool>? HoldNativePermission;

        public void ReportPermissionApplication(string name, string state, string actual, string? error)
        {
            Update(name, member => member with
            {
                Workspace = member.Workspace! with
                {
                    PermissionChange = new ReceiverPermissionChange
                    { Revision = member.Workspace.PermissionRevision, State = state, PermissionMode = actual, ErrorCode = error },
                    Applied = member.Workspace.Applied! with { PermissionMode = actual }
                }
            });
            SetPermissionSession(name, closed: false, confirmed: true);
        }
    }
}
