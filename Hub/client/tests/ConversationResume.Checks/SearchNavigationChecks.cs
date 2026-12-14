using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckGlobalSearchNavigationAsync()
    {
        using var fixture = new Fixture();
        var shell = fixture.Shell;
        var target = fixture.Groups[1];
        var data = fixture.Data[1];
        var project = data.Project.ProjectId;
        var primary = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var side = Guid.NewGuid();
        data.Project = data.Project with { ActiveBranchId = primary, BranchRevision = 1 };
        var message = data.Messages[0] = data.Messages[0] with { BranchId = branch };
        var question = data.Messages[1] = data.Messages[1] with { BranchId = side };
        var requested = message;
        Guid? searchedBranch = null;
        fixture.QueryOverride = (method, args) =>
        {
            if (method == "SearchGlobalMessagesAsync")
            {
                searchedBranch = (Guid?)args![1];
                return Task.FromResult(new PageResult<MessageSearchHitView>
                {
                    Items = [new MessageSearchHitView
                    {
                        ProjectId = project, BranchId = requested.BranchId, MessageId = requested.MessageId, ThreadId = requested.ThreadId,
                        Kind = "text", CreatedAt = message.CreatedAt, Excerpt = "synthetic", MatchStart = 0, MatchLength = 9
                    }]
                });
            }
            if (args?.FirstOrDefault() is not Guid id || id != project) return null;
            if (method == "GetConversationBranchesAsync") return Task.FromResult(new ConversationBranchesView
            {
                ProjectId = project, ActiveBranchId = primary, BranchRevision = 1,
                Branches = new[] { primary, branch, side }.Select((key, index) => new ConversationBranchView
                {
                    ProjectId = project, BranchId = key, Ordinal = index + 1, Title = $"Fixed {index}",
                    IsSideQuestion = key == side, SideQuestionSourceBranchId = key == side ? branch : null,
                    SideQuestionSourceMessageId = key == side ? message.MessageId : null,
                    IsActive = key == primary, MessageCount = 1, CreatedAt = message.CreatedAt,
                    LastActiveAt = message.CreatedAt, Version = 1
                }).ToArray()
            });
            if (method == "GetBranchMessagesAsync") return Task.FromResult(new PageResult<MessageView>
                { Items = (Guid)args[1]! == branch ? [message] : (Guid)args[1]! == side ? [question] : [] });
            return null;
        };
        var main = new MainWindow(shell) { ShowActivated = false, ShowInTaskbar = false };
        main.Show();
        try
        {
            await Until(() => !shell.IsLoading && shell.SelectedGroup is not null && fixture.Connection?.IsLoaded == true);
            shell.OpenConversation(fixture.Groups[0]);
            shell.IsRailExpanded = true;
            var chat = (ChatView)main.FindName("ChatView");
            ApplicationCommands.Find.Execute(null, chat);
            Assert(shell.Search.IsOpen, "Find did not open the main search palette");
            shell.Search.Query = "synthetic";
            await shell.Search.SearchAsync();
            var hit = shell.Search.Results.Single();
            Assert(shell.SelectedGroup != target && hit.IsOtherBranch, "search changed the active chat before clicking");
            var palette = (SearchPalette)chat.FindName("SearchPalette");
            var list = (ListBox)palette.FindName("ResultList");
            await Until(() => list.ItemContainerGenerator.ContainerFromItem(hit) is ListBoxItem);
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(hit);
            row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            await Until(() => Located(main));
            Assert(shell.SelectedGroup == target && shell.SelectedRailEntry?.Conversation == target && !shell.Search.IsOpen,
                "global jump did not select the target group and rail entry");
            Assert(target.Branches?.ViewedBranchId == branch && target.Branches.ActiveBranchId == primary &&
                target.RailBranchesShown.Single(item => item.IsViewed).BranchId == branch,
                "global jump did not select the target row locally");
            Assert(Located(main) && target.Items.OfType<MessageItemViewModel>().Any(item => item.MessageId == message.MessageId),
                "global jump selected the group but failed to locate and highlight its message");

            requested = question;
            ApplicationCommands.Find.Execute(null, chat);
            shell.Search.Query = "synthetic";
            await shell.Search.SearchAsync();
            await shell.Search.JumpHitAsync(shell.Search.Results.Single());
            var pop = Application.Current.Windows.OfType<ChatWindow>().Single();
            Assert(searchedBranch == branch, "side search was not scoped to the selected branch");
            Assert(pop.ViewModel.SelectedGroup.PinnedBranchId == side, "wrong side question window");
            Assert(Located(pop), $"side window did not highlight the hit (loaded {pop.IsLoaded}, timeline {pop.ViewModel.SelectedGroup.Items.Count}, actual branch {pop.ViewModel.SelectedGroup.Branches?.ViewedBranchId == side})");
            Assert(target.RailBranchesShown.Single(item => item.IsViewed).BranchId == branch,
                "side search did not keep its source row selected");
            var pinnedChat = (ChatView)pop.FindName("Chat");
            Assert(pinnedChat.FindName("SearchButton") is null, "side question still has a header search button");
            shell.OpenConversation(fixture.Groups[0]);
            requested = message;
            ApplicationCommands.Find.Execute(null, pinnedChat);
            var search = pop.ViewModel.Search;
            search.Query = "synthetic";
            await search.SearchAsync();
            await search.JumpHitAsync(search.Results.Single());
            Assert(searchedBranch == side && !search.IsOpen && Located(main) && shell.SelectedRailEntry?.Conversation == target
                && target.Branches?.ViewedBranchId == branch && pop.ViewModel.SelectedGroup.PinnedBranchId == side,
                "pinned search failed to return to the source message in the main window");
            pop.Close();

            shell.OpenConversation(fixture.Groups[0]);
            shell.PopOutCommand.Execute(fixture.Groups[0]);
            var independent = Application.Current.Windows.OfType<ChatWindow>().Single();
            main.WindowState = WindowState.Minimized;
            ApplicationCommands.Find.Execute(null, (ChatView)independent.FindName("Chat"));
            var independentSearch = independent.ViewModel.Search;
            independentSearch.Query = "synthetic";
            await independentSearch.SearchAsync();
            await independentSearch.JumpHitAsync(independentSearch.Results.Single());
            Assert(main.WindowState != WindowState.Minimized && shell.SelectedRailEntry?.Conversation == target,
                "independent search failed to restore and synchronize the main window");
            Assert(Located(main), "independent search failed to highlight the target");
            Assert(independent.ViewModel.SelectedGroup == fixture.Groups[0] && !independentSearch.IsOpen,
                "independent window changed conversation or left search open");
            independent.Close();
        }
        finally { main.Close(); }

        static bool Located(Window window)
        {
            var properties = window.GetLocalValueEnumerator();
            while (properties.MoveNext())
                if (properties.Current.Property.OwnerType == typeof(ConversationLocationHighlight)) return true;
            return false;
        }
    }

    private static async Task CheckSearchNavigationAsync()
    {
        await CheckGlobalSearchNavigationAsync();
        // Two window requests share the same connection and load each old page once.
        using (var fixture = new Fixture())
        {
            for (var index = 0; index < 7; index++) fixture.AddMessage(0);
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true);
            var connection = fixture.Connection!;
            var edge = group.Items.OfType<HistoryEdgeViewModel>().Single();
            var latest = group.Items.OfType<MessageItemViewModel>().Last();
            group.Draft = "fixed navigation draft";
            var reads = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessagesAsync" && args![1] is not null) Interlocked.Increment(ref reads);
                return null;
            };
            var target = fixture.Data[0].Messages[0].MessageId;
            var firstRequest = connection.EnsureMessageVisibleAsync(target, CancellationToken.None);
            edge.LoadCommand.Execute(null);
            var requests = await Task.WhenAll(firstRequest, connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
            Assert(reads == 4, "concurrent search navigation duplicated old page reads");
            Assert(ReferenceEquals(requests[0].Item, requests[1].Item) && group.Items.Contains(requests[0].Item), "navigation did not return the real root item");
            Assert(group.Items.Contains(latest) && ReferenceEquals(group.Items.OfType<HistoryEdgeViewModel>().Single(), edge)
                && group.Draft == "fixed navigation draft", "navigation rebuilt the conversation");

            var root = fixture.Data[0].Messages[0];
            var replies = Enumerable.Range(0, 5).Select(index => root with
            {
                MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ThreadId = root.MessageId,
                CreatedAt = root.CreatedAt.AddMilliseconds(index + 1), Body = "fixed synthetic reply"
            }).ToArray();
            var replyReads = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessageAsync" && replies.FirstOrDefault(reply => reply.MessageId == (Guid)args![1]!) is { } reply)
                    return Task.FromResult(reply);
                if (method != "GetMessagesAsync" || args![2] is not Guid) return null;
                Interlocked.Increment(ref replyReads);
                var end = args[1] is string cursor ? int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture) : replies.Length;
                var start = Math.Max(0, end - 2);
                return Task.FromResult(new PageResult<MessageView> { Items = replies.Skip(start).Take(end - start).ToArray(), NextCursor = start > 0 ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null });
            };
            var replyTarget = await connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None);
            Assert(replyReads == 3 && replyTarget.Thread == group.Thread && group.Thread!.Replies.Contains(replyTarget.Item), "old reply did not open and page the real thread");
            Assert(!group.Items.Contains(replyTarget.Item), "reply was spliced into the root history");
            var thread = group.Thread!;
            thread.Draft = "fixed thread draft";
            await connection.EnsureMessageVisibleAsync(replies[1].MessageId, CancellationToken.None);
            Assert(ReferenceEquals(thread, group.Thread) && thread.Draft == "fixed thread draft", "repeated reply navigation discarded the thread draft");

            fixture.Shell.IsCompact = true;
            fixture.Shell.IsFriendsSection = true;
            await fixture.Shell.NavigateToMessageAsync(root.MessageId, CancellationToken.None);
            // Threads unfold inline under their timeline root (2026-11-02): nothing floats over the conversation.
            Assert(!fixture.Shell.IsFriendsSection && ReferenceEquals(group.Thread, thread)
                && thread.Draft == "fixed thread draft", "root jump left a thread overlay obscuring the root or discarded its draft");
            Assert(group.Items.Contains(thread.Root) && thread.Root.IsThreadExpanded && ReferenceEquals(thread.Root.InlineThread, thread),
                "navigated thread did not unfold under its timeline root");
            group.ReplyCommand.Execute(thread.Root);
            Assert(ReferenceEquals(group.ReplyTarget, thread.Root) && ReferenceEquals(group.Thread, thread),
                "回复 on the root did not answer into the same retained inline thread");
            await fixture.Shell.NavigateToMessageAsync(root.MessageId, CancellationToken.None);
            await fixture.Shell.NavigateToMessageAsync(replies[1].MessageId, CancellationToken.None);
            Assert(ReferenceEquals(group.Thread, thread) && thread.Root.IsThreadExpanded,
                "reply jump did not keep the thread unfolded inline");

            group.Thread = null;
            var replyFailure = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method == "GetMessageAsync" && replies.FirstOrDefault(reply => reply.MessageId == (Guid)args![1]!) is { } reply)
                    return Task.FromResult(reply);
                if (method != "GetMessagesAsync" || args![2] is not Guid) return null;
                if (args[1] is null)
                    return Task.FromResult(new PageResult<MessageView> { Items = replies.Skip(3).ToArray(), NextCursor = "3" });
                if (replyFailure == 0) throw new IOException("fixed synthetic old reply failure");
                return Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = replyFailure == 1 ? "3" : null });
            };
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
            replyFailure = 1;
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
            replyFailure = 2;
            await ExpectNavigationFailureAsync(connection.EnsureMessageVisibleAsync(replies[0].MessageId, CancellationToken.None));
        }

        using (var fixture = new Fixture())
        {
            fixture.AddApproval(0);
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            var card = fixture.Groups[0].Items.OfType<InteractionCardViewModel>().Single();
            var result = await fixture.Connection!.EnsureMessageVisibleAsync(card.MessageId, CancellationToken.None);
            Assert(ReferenceEquals(result.Item, card) && result.Thread is null, "special-card root navigation returned a duplicate text bubble");
        }

        using (var fixture = new Fixture())
        {
            fixture.Shell.SelectedGroup = fixture.Groups[0];
            await Until(() => fixture.Connection?.IsLoaded == true);
            var target = fixture.Data[0].Messages[0].MessageId;
            fixture.Data[0].FailMessages = true;
            await ExpectNavigationFailureAsync(fixture.Connection!.EnsureMessageVisibleAsync(target, CancellationToken.None));
            fixture.Data[0].FailMessages = false;
            fixture.QueryOverride = (method, args) => method == "GetMessagesAsync" && args![1] is string cursor
                ? Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = cursor }) : null;
            await ExpectNavigationFailureAsync(fixture.Connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
            fixture.QueryOverride = (method, args) => method == "GetMessagesAsync" && args![1] is not null
                ? Task.FromResult(new PageResult<MessageView> { Items = [], NextCursor = null }) : null;
            await ExpectNavigationFailureAsync(fixture.Connection.EnsureMessageVisibleAsync(target, CancellationToken.None));
        }

        // Cancellation and switching away both reject a page that ignores cancellation and arrives late.
        foreach (var switchGroup in new[] { false, true })
        using (var fixture = new Fixture())
        {
            var group = fixture.Groups[0];
            fixture.Shell.SelectedGroup = group;
            await Until(() => fixture.Connection?.IsLoaded == true);
            var connection = fixture.Connection!;
            var before = group.Items.Count;
            var blocked = new TaskCompletionSource<PageResult<MessageView>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = 0;
            fixture.QueryOverride = (method, args) =>
            {
                if (method != "GetMessagesAsync" || args![1] is null) return null;
                Interlocked.Increment(ref entered);
                return blocked.Task;
            };
            using var cancellation = new CancellationTokenSource();
            var navigation = connection.EnsureMessageVisibleAsync(fixture.Data[0].Messages[0].MessageId, cancellation.Token);
            await Until(() => Volatile.Read(ref entered) > 0);
            if (switchGroup) fixture.Shell.SelectedGroup = fixture.Groups[1];
            else cancellation.Cancel();
            blocked.SetResult(new PageResult<MessageView> { Items = [fixture.Data[0].Messages[0]], NextCursor = null });
            try { await navigation; throw new InvalidOperationException("late navigation silently succeeded"); }
            catch (OperationCanceledException) { }
            Assert(group.Items.Count == before, "late history page changed the previous conversation");
        }
    }

    private static async Task ExpectNavigationFailureAsync(Task task)
    {
        try { await task; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { return; }
        throw new InvalidOperationException("missing target or failed page was reported as a successful navigation");
    }
}
