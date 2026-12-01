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
        Pump(connection.StartAsync());
        using var layout = new ActivityBarLayout(group.Activity, group);
        var owner = new Window { ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        var present = ConfirmWindow.Present;
        try
        {
            var window = ActivityOverflowWindow.Open(owner, new ChatFixture(group), group, layout);
            var overflow = (ActivityOverflowView)window.FindName("OverflowView");
            var member = group.Members.Single(item => item.Name == "小岚");
            var agentId = member.AgentId ?? throw new InvalidOperationException("the synthetic member needs an agent ID");
            Button? RemoveButton() => Descendants<Button>(overflow).FirstOrDefault(button => button.Name == "OverflowRemoveMember"
                && button.DataContext is ActivityRowViewModel row && ReferenceEquals(row.Member, member));
            WaitFor(() => RemoveButton()?.IsVisible == true, "member removal button");
            var remove = RemoveButton()!;
            Assert(AutomationProperties.GetName(remove) == $"将 {member.Name} 移出群聊", "the button does not name its member");

            group.ApplyReadOnly(true, "固定只读原因");
            WaitFor(() => !remove.IsVisible, "read-only removal hidden");
            group.ApplyReadOnly(false, null);
            WaitFor(() => remove.IsVisible, "editable removal restored");

            ConfirmWindow.Present = dialog =>
            {
                Assert(dialog.Owner == window && dialog.Model.Title == "移出群聊"
                    && dialog.Model.Message.Contains(member.Name, StringComparison.Ordinal)
                    && dialog.Model.Message.Contains(group.Name, StringComparison.Ordinal),
                    "the confirmation lost its window, member or group");
                return false;
            };
            Invoke(remove);
            Drain();
            Assert(group.Members.Contains(member) && hub.MemberRemovalCalls.Count == 0 && hub.MemberAccessCalls.Count == 0,
                "cancelling removed the member or changed access");

            hub.FailNextMemberRemoval = true;
            ConfirmWindow.Present = dialog =>
            {
                dialog.ShowActivated = false;
                dialog.Show();
                try
                {
                    dialog.Model.SubmitCommand.Execute(null);
                    WaitFor(() => !dialog.Model.IsBusy, "failed member removal");
                    Assert(dialog.IsVisible && !string.IsNullOrWhiteSpace(dialog.Model.Error)
                        && group.Members.Contains(member) && hub.MemberAccessCalls.Count == 0,
                        "a failed removal closed the dialog, hid the error or revoked access");
                    dialog.Model.SubmitCommand.Execute(null);
                    WaitFor(() => !dialog.IsVisible, "successful member removal");
                    return null;
                }
                finally
                {
                    if (dialog.IsVisible) dialog.Close();
                }
            };
            Invoke(remove);
            WaitFor(() => !group.Members.Contains(member) && RemoveButton() is null, "member list refreshed after removal");
            Assert(window.IsVisible && layout.AllMemberRows.Count == 4 && overflow.HeadingText == "全部成员（4）"
                && hub.MemberRemovalCalls.SequenceEqual([(hub.ProjectId, agentId), (hub.ProjectId, agentId)])
                && hub.MemberAccessCalls.SequenceEqual([(hub.ProjectId, agentId, false)]),
                "the list closed or the removal affected a different member or group");
        }
        finally
        {
            ConfirmWindow.Present = present;
            owner.Close();
        }
        Console.WriteLine("PASS: all-member window removes the selected group member with confirmation, errors and refresh");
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
