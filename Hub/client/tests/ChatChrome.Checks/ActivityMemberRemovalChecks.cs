using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;

internal static partial class ConversationBranchChecks
{
    public static void RunMemberRemoval()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("合成群聊", "固定测试", [Colors.CadetBlue], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        hub.SetBaseActiveTurn("小岚", DateTimeOffset.UtcNow.AddSeconds(-4));
        Pump(connection.StartAsync());
        using var layout = new ActivityBarLayout(group.Activity, group);
        var owner = new Window { ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        try
        {
            var window = ActivityOverflowWindow.Open(owner, new ChatFixture(group), group, layout);
            var overflow = (ActivityOverflowView)window.FindName("OverflowView");
            var member = group.Members.Single(item => item.Name == "小岚");
            var agentId = member.AgentId ?? throw new InvalidOperationException("the synthetic member needs an agent ID");
            _ = group.ChatItems;
            var row = group.Activity.AllRows.Single(r => r.Member == member);
            WaitFor(() => row.LiveActivity is not null && Descendants<Button>(overflow).Any(b => b.Name == "OverflowWho"),
                "running member");
            Assert(!Descendants<Button>(overflow).Any(button => button.Name == "OverflowRemoveMember"),
                "obsolete removal button remained in the member list");
            group.ApplyReadOnly(true, "固定只读原因");
            Assert(!group.CanRemoveMember(member), "read-only member removal enabled");
            group.ApplyReadOnly(false, null);
            hub.FailNextMemberRemoval = true;
            Pump(group.RemoveMemberAsync(member));
            Assert(group.Members.Contains(member) && hub.MemberAccessCalls.Count == 0, "failed removal revoked access");
            Pump(group.RemoveMemberAsync(member));
            WaitFor(() => !group.Members.Contains(member) && row.LiveActivity is null, "removed member kept live activity");
            Assert(window.IsVisible && layout.AllMemberRows.Count == 4 && overflow.HeadingText == "全部成员（4）"
                && hub.MemberRemovalCalls.SequenceEqual([(hub.ProjectId, agentId), (hub.ProjectId, agentId)])
                && hub.MemberAccessCalls.SequenceEqual([(hub.ProjectId, agentId, false)]),
                "the list closed or the removal affected a different member or group");
        }
        finally
        {
            owner.Close();
        }
        Console.WriteLine("PASS: removal entry absent, removal error, retry and live row cleanup");
    }

    internal sealed partial class BranchHub
    {
        public readonly List<(Guid Project, Guid Agent)> MemberRemovalCalls = [];
        public readonly List<(Guid Project, Guid Agent, bool Granted)> MemberAccessCalls = [];
        public bool FailNextMemberRemoval;

        private Task<CommandResult<OkResult>> RemoveActivityMember(Guid projectId, Guid agentId)
        {
            MemberRemovalCalls.Add((projectId, agentId));
            if (FailNextMemberRemoval)
            {
                FailNextMemberRemoval = false;
                return Task.FromException<CommandResult<OkResult>>(new InvalidOperationException("Synthetic removal failure"));
            }
            lock (members) members.RemoveAll(member => member.AgentId == agentId);
            return Task.FromResult(MemberChangeResult());
        }

        private Task<CommandResult<OkResult>> SetActivityMemberAccess(Guid projectId, Guid agentId, SetAgentProjectAccessCommand command)
        {
            MemberAccessCalls.Add((projectId, agentId, command.Granted));
            return Task.FromResult(MemberChangeResult());
        }

        private static CommandResult<OkResult> MemberChangeResult() =>
            new() { RequestId = "member-removal", CommandId = Guid.NewGuid(), Data = new OkResult { Ok = true } };
    }
}
