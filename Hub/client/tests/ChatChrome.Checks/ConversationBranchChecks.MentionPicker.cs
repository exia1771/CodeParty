using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    public static void CheckMentionPicker()
    {
        using var hub = new BranchHub();
        var index = hub.Branches.FindIndex(branch => branch.BranchId == hub.B4);
        hub.Branches[index] = hub.Branches[index] with { Title = "接口评审", TitleIsCustom = true };
        var group = new GroupViewModel("合成提及检查", "固定测试", [Colors.Teal], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        Pump(group.Branches!.RefreshAsync());
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = view, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            var composer = (TextBox)view.FindName("Composer");
            composer.Focus();
            composer.Clear();
            composer.Text = "请参考 @接口";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(candidate => candidate.Branch?.BranchId == hub.B4),
                "text-before-caret branch mention discovery");
            composer.CaretIndex = 0;
            WaitFor(() => !MentionPicker.GetIsOpen(composer), "leaving a mention");
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer), "moving back into a closed mention");
            composer.Select(0, 2);
            WaitFor(() => !MentionPicker.GetIsOpen(composer), "selection closes mention candidates");
            composer.Select(composer.Text.Length, 0);
            WaitFor(() => MentionPicker.GetIsOpen(composer), "collapsing selection into an existing mention");
            composer.Text = "plain@example.com";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => !MentionPicker.GetIsOpen(composer), "email does not trigger a mention");

            var members = new CountingMentionMembers(group.Members);
            MentionPicker.SetMembers(composer, members);
            composer.Text = "ordinary composer text";
            composer.CaretIndex = 0;
            Drain();
            members.Enumerations = 0;
            composer.CaretIndex = composer.Text.Length;
            Assert(!MentionPicker.GetIsOpen(composer) && members.Enumerations == 0,
                "ordinary closed-picker caret movement enumerated member candidates");
            composer.Text = "@接口";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer), "opening candidates before composition");
            var composingKey = (DependencyPropertyKey)typeof(ChatInput)
                .GetField("IsComposingPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            composer.SetValue(composingKey, true);
            composer.Text = "@uncommitted-pinyin-with-no-match";
            composer.CaretIndex = composer.Text.Length;
            Drain();
            Assert(MentionPicker.GetIsOpen(composer), "uncommitted composition dismissed the existing mention candidates");
            composer.Text = "@接口";
            composer.CaretIndex = composer.Text.Length;
            composer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, composer, "口"))
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            WaitFor(() => !ChatInput.GetIsComposing(composer) && PickerItems(composer).Any(candidate => candidate.Branch?.BranchId == hub.B4),
                "committed composition refreshes candidates");
            composer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, composer, ""))
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(!MentionPicker.GetIsOpen(composer), "deferred composition matching reopened candidates after Escape");
            composer.Text = "@接口";
            composer.CaretIndex = 0;
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer), "reopening candidates before cancellation");
            composer.SetValue(composingKey, true);
            composer.Text = "@nothing-matches-after-cancellation";
            composer.CaretIndex = composer.Text.Length;
            composer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, composer, ""))
                { RoutedEvent = TextCompositionManager.PreviewTextInputUpdateEvent });
            WaitFor(() => !ChatInput.GetIsComposing(composer) && !MentionPicker.GetIsOpen(composer),
                "empty composition update refreshes candidates after cancellation");
            Console.WriteLine("PASS: mention discovery survives text/caret ordering and closed-state caret moves without ordinary candidate matching");
            Console.WriteLine("PASS: simulated IME composition preserves open mention candidates and refreshes on commit or empty cancellation update");
            CheckRemoteMentionPicker(composer, group, hub.ProjectId);
        }
        finally { window.Close(); }
    }

    private static void CheckRemoteMentionPicker(TextBox composer, GroupViewModel group, Guid projectId)
    {
        var fixture = new RemoteMentionFixture();
        var gateway = new ServiceGateway(null!, null!, null!, null!, fixture);
        var workspace = new ConversationWorkspaceViewModel(gateway, projectId);
        group.SetWorkspaceSessions(workspace);
        var report = new ReceiverWorkspaceReport
        {
            Generation = 2, RequestId = Guid.NewGuid(), State = "ready", ActualPath = "/srv/office-workspace",
            PathKind = "linux", HostName = "synthetic-remote-receiver"
        };
        workspace.ApplyMembers([new MemberView
        {
            AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
            Name = "测试好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false,
            Version = 1, ActiveRunCount = 0,
            Workspace = new ReceiverWorkspaceView { Generation = report.Generation, RequestId = report.RequestId,
                State = "ready", HistoryAfterEventSeq = 0, Applied = report },
            Receiver = new ReceiverStatusView { ReceiverInstanceId = Guid.NewGuid(), Status = "live", Session = "ready",
                Activity = "idle", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Capabilities = new Dictionary<string, ReceiverCapability>
                {
                    [ReceiverCapabilityKeys.WorkspaceResources] = new() { State = "supported" }
                } }
        }]);
        Drain();
        Assert(MentionPicker.GetRemoteSource(composer) == workspace.RemoteResources && workspace.RemoteResources is not null
            && MentionPicker.GetFolder(composer) is null, "the real chat composer did not bind the remote-only workspace");
        composer.Text = "@src/read";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) &&
            PickerItems(composer).Any(item => item.RelativePath == "src/read me.txt"), "remote file mention");
        composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Tab)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Assert(composer.Text == "@\"src/read me.txt\" " && fixture.LastQuery is { Operation: "list", RelativePath: "src" },
            "the composer did not insert a quoted remote relative reference");
        workspace.CloseRemoteResources();
        Console.WriteLine("PASS: real chat composer requests confirmed remote directories and inserts relative file mentions");
    }

    private sealed class RemoteMentionFixture : IReceiverResourceService
    {
        public ReceiverResourceQuery? LastQuery { get; private set; }

        public Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            return Task.FromResult(new ReceiverResourceResult
            {
                RequestId = Guid.NewGuid(), State = "ready",
                Entries = query.RelativePath == "src"
                    ? [new() { Name = "read me.txt", RelativePath = "src/read me.txt", IsDirectory = false, SizeBytes = 0 }]
                    : [new() { Name = "src", RelativePath = "src", IsDirectory = true }]
            });
        }

        public Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CountingMentionMembers(IEnumerable<MemberViewModel> members) : IEnumerable
    {
        public int Enumerations;
        public IEnumerator GetEnumerator()
        {
            Enumerations++;
            return members.GetEnumerator();
        }
    }
}
