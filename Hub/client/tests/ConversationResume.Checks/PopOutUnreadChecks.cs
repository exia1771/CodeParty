using System.IO;
using System.Text.Json;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckPopOutUnreadAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-popout-unread-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var state = new UiStateStore(directory);
            using var fixture = new Fixture(uiState: state);
            var source = fixture.Groups[0];
            var data = fixture.Data[0];
            var projectId = data.Project.ProjectId;
            var shownBranch = Guid.NewGuid();
            var otherBranch = Guid.NewGuid();
            data.Project = data.Project with { ActiveBranchId = otherBranch, BranchRevision = 1 };
            var list = new ConversationBranchesView
            {
                ProjectId = projectId, ActiveBranchId = otherBranch, BranchRevision = 1,
                Branches = new[] { otherBranch, shownBranch }.Select((id, index) => new ConversationBranchView
                {
                    BranchId = id, ProjectId = projectId, Ordinal = index + 1, Title = $"Fixed branch {index}",
                    IsActive = id == otherBranch, MessageCount = 0, CreatedAt = data.Project.CreatedAt,
                    LastActiveAt = data.Project.CreatedAt, Version = 1
                }).ToArray()
            };
            var initialRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInitial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.QueryOverride = (method, args) => (method, args) switch
            {
                ("GetConversationBranchesAsync", [Guid project, ..]) when project == projectId => Task.FromResult(list),
                ("GetBranchMessagesAsync", [Guid project, Guid branch, _, _, CancellationToken token]) when project == projectId
                    => ReadBranchAsync(branch, token),
                _ => null
            };

            var baseline = data.Events.Count;
            source.InitializeBranchReadBaseline(baseline);
            Invoke(source, "ApplyRailBranches", list, DateTimeOffset.UtcNow);
            Invoke(fixture.Shell, "Watch", source, (long?)baseline, null);
            fixture.Shell.SelectedGroup = fixture.Groups[1];
            var first = AddBranchMessage(shownBranch);
            AddBranchMessage(otherBranch);
            await Until(() => RailUnread(shownBranch) == 1 && RailUnread(otherBranch) == 1);

            ChatWindowViewModel? popOut = null;
            fixture.Shell.PopOutRequested += view => popOut = fixture.Shell.AttachPopOut(view);
            fixture.Shell.OpenBranchWindow(source, shownBranch);
            var window = popOut ?? throw new InvalidOperationException("The branch window was not attached.");
            window.SetOnScreen(true);
            await initialRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(RailUnread(shownBranch) == 1, "showing the window cleared an unread message before its body loaded");
            releaseInitial.TrySetResult();
            await Until(() => HasMessage(first.Id) && RailUnread(shownBranch) == 0);
            Assert(source.UnreadCount == 1 && RailUnread(otherBranch) == 1, "opening the branch cleared unread in another branch");

            var visible = AddBranchMessage(shownBranch);
            await Until(() => HasMessage(visible.Id) && source.ReadThroughForBranch(shownBranch) >= visible.Seq);
            Assert(RailUnread(shownBranch) == 0 && RailUnread(otherBranch) == 1, "a visible pinned window did not acknowledge the matching branch");

            window.SetOnScreen(false);
            var minimized = AddBranchMessage(shownBranch);
            await Until(() => RailUnread(shownBranch) == 1);
            Assert(!HasMessage(minimized.Id) && source.ReadThroughForBranch(shownBranch) < minimized.Seq,
                "the minimized window applied or acknowledged an unread message");
            window.SetOnScreen(true);
            await Until(() => HasMessage(minimized.Id) && RailUnread(shownBranch) == 0);
            Assert(RailUnread(otherBranch) == 1, "restoring the window cleared another branch's badge");

            fixture.Shell.DetachPopOut(window);
            AddBranchMessage(shownBranch);
            await Until(() => RailUnread(shownBranch) == 1);
            await state.DisposeAsync();
            var saved = (await state.LoadAsync()).BranchReadThrough;
            Assert(saved[(projectId, shownBranch)] >= minimized.Seq && saved.GetValueOrDefault((projectId, otherBranch)) == baseline,
                "persisted read state did not retain the shown and unread branches independently");

            int RailUnread(Guid branch) => source.RailBranches.Single(item => item.BranchId == branch).UnreadCount;
            bool HasMessage(Guid id) => window.SelectedGroup.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == id);

            (Guid Id, long Seq) AddBranchMessage(Guid branch)
            {
                lock (data.Sync)
                {
                    var id = Guid.NewGuid();
                    data.Messages.Add(data.Messages[0] with
                    {
                        MessageId = id, ThreadId = id, BranchId = branch, CreatedAt = data.Project.CreatedAt.AddSeconds(data.Messages.Count + 1)
                    });
                    fixture.AddEvent(0, "message.created", id, JsonSerializer.SerializeToElement(new
                    {
                        author_agent_id = data.Member.AgentId, branch_id = branch, message_id = id, thread_id = id
                    }));
                    return (id, data.Events.Count);
                }
            }

            async Task<PageResult<MessageView>> ReadBranchAsync(Guid branch, CancellationToken cancellationToken)
            {
                if (branch == shownBranch)
                {
                    initialRead.TrySetResult();
                    await releaseInitial.Task.WaitAsync(cancellationToken);
                }
                lock (data.Sync)
                    return new PageResult<MessageView> { Items = data.Messages.Where(message => message.BranchId == branch).ToArray() };
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
