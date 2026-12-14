using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.ViewModels.Background;

internal static class ConversationSearchChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Pump(CheckViewAsync(output));
        Pump(CheckMenusAsync(output));
        Pump(CheckFencesAndErrorsAsync());
        Pump(CheckJumpAsync());
        Pump(CheckGlobalSearchAsync());
        Pump(CheckDeletedBranchAsync());
        Pump(CheckBackgroundAndBrowseJumpAsync(output));
        Console.WriteLine("PASS: native search UIA, literal highlights, bounded old thread context, independent paging, read-only history and late-result fences");
    }

    /// <summary>
    /// 搜索聊天记录 as an in-window command palette (2026-11-10): Ctrl+F opens it over the chat (no window), typing searches,
    /// Up/Down select, Enter jumps and closes, topics open as an in-palette page, Esc goes back / closes, IME Enter never acts.
    /// </summary>
    private static async Task CheckViewAsync(string? output)
    {
        using var f = new Fixture();
        var group = Group(f.ProjectId);
        var live = new MessageItemViewModel(null, "固定实时正文，搜索卡片不改动此选区。", DateTimeOffset.Now) { MessageId = f.RootId };
        group.Append(live); group.UnreadCount = 3; f.Model.SetConversation(group);
        var host = new SearchHost(group, f.Model, live);
        var chat = new ChatView { DataContext = host };
        var window = new Window { Content = chat, Width = 760, Height = 700, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic search palette" };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            await Until(() => !history.IsPreparing && history.ActiveList is not null);
            var list = history.ActiveList!; var native = Find<SelectableMessage>(list).First(); var document = native.Document;
            native.Selection.Select(document.ContentStart, document.ContentEnd); var selection = native.Selection.Text; var source = group.Items.ToArray();
            var palette = (SearchPalette)chat.FindName("SearchPalette");
            Assert(chat.FindName("SearchButton") is null, "chat header still exposes a duplicate search action");
            Assert(chat.InputBindings.OfType<KeyBinding>().Any(binding => binding.Command == ApplicationCommands.Find && binding.Key == Key.F && binding.Modifiers == ModifierKeys.Control), "source chat has no Ctrl+F gesture");
            Assert(!palette.IsOpen && !palette.IsVisible && Panel.GetZIndex(palette) >= 50 && Grid.GetRow(palette) == 1
                && Grid.GetRowSpan(palette) == ((Grid)palette.Parent).RowDefinitions.Count - 1, "palette must start below the header");
            ApplicationCommands.Find.Execute(null, chat);
            await Until(() => palette.IsOpen && palette.IsVisible);
            Assert(window.OwnedWindows.Count == 0 && f.Model.IsOpen && ReferenceEquals(palette.Model, f.Model), "Find opened a separate window");
            ApplicationCommands.Find.Execute(null, chat); await Layout();
            Assert(palette.IsOpen && ReferenceEquals(palette.Model, f.Model) && window.OwnedWindows.Count == 0, "a second Ctrl+F did not reuse the open palette");
            var keyword = (TextBox)palette.FindName("Keyword"); var results = (ListBox)palette.FindName("ResultList"); var card = (FrameworkElement)palette.FindName("Card");
            Assert(new TextBoxAutomationPeer(keyword).GetName() == "搜索聊天记录" && new ListBoxAutomationPeer(results).GetName() == "搜索结果"
                && AutomationProperties.GetName((RadioButton)palette.FindName("MessagesSection")) == "消息", "palette UIA names changed");
            Assert(card.ActualWidth <= 640.5 && card.ActualWidth > 400 && card.TranslatePoint(default, chat).Y < chat.Header.ActualHeight + 24, "palette card is not a centered <=640px card near the top");

            // Typing searches after a short pause, without Enter; the first result is preselected.
            ((IValueProvider)new TextBoxAutomationPeer(keyword).GetPattern(PatternInterface.Value)!).SetValue("needle");
            await Until(() => f.Model.Results.Count == 2 && !f.Model.IsSearching && results.SelectedIndex == 0);
            Assert(f.SearchCalls.Count == 1 && f.SearchCalls.Single().Query == "needle", "typing pause did not search exactly once");
            await Until(() => Find<Button>(results).Any(button => button.DataContext is MessageSearchHitViewModel));
            var replyHit = f.Model.Results.Single(hit => hit.MessageId == f.ReplyId);
            var container = (ListBoxItem)results.ItemContainerGenerator.ContainerFromItem(replyHit);
            var row = Find<Border>(container).First(border => border.Name == "SearchResultRow");
            var excerpt = Find<TextBlock>(row).Single(text => text.Inlines.OfType<Run>().Any(run => run.Text == "needle"));
            Assert(excerpt.Inlines.OfType<Run>().Select(run => run.Text).SequenceEqual(["<b>", "needle", "</b> 固定正文摘要"]) && excerpt.Inlines.OfType<Run>().Single(run => run.Text == "needle").FontWeight == FontWeights.Bold, "card lost its literal excerpt or match emphasis");
            foreach (var action in Find<Button>(row)) await CheckHoverBoundsAsync(results, action);
            var replyTopicIcon = CardButton(palette, replyHit, "查看话题");
            Assert(replyHit.HasThread && replyHit.ThreadReplyCount == 82 && Equals(replyTopicIcon.ToolTip, "查看话题，共 82 条回复") &&
                Find<TextBlock>(row).Any(text => text.Text == "82") && replyTopicIcon.Content is string glyph && glyph.Length == 1,
                "topic icon lost its exact server reply count, tooltip or compact glyph");
            Save(chat, output, "search-palette-results.png");

            // Down / Up move the selection while the caret stays in the box; "继续加载结果" pages.
            Press(keyword, Key.Down);
            Assert(results.SelectedIndex == 1 && palette.IsOpen, "Down did not move the result selection");
            Press(keyword, Key.Up);
            Assert(results.SelectedIndex == 0, "Up did not move the result selection");
            Invoke(Button(palette, "加载更多搜索结果")); await Until(() => f.Model.Results.Count == 3 && !f.Model.IsSearching);
            var savedResults = f.Model.Results.ToArray();

            // 查看话题 opens an in-palette page (no window); Esc goes back with the results intact.
            var replyMenu = OpenMenu(container, keyboard: true);
            Invoke(MenuItem(replyMenu, "查看话题"));
            replyMenu.IsOpen = false;
            var detail = (FrameworkElement)palette.FindName("DetailView"); var resultsView = (FrameworkElement)palette.FindName("ResultsView");
            await Until(() => detail.IsVisible && detail.DataContext is ConversationSearchViewModel);
            var topicModel = (ConversationSearchViewModel)detail.DataContext;
            await Until(() => topicModel.Root is not null && !topicModel.IsContextLoading);
            Assert(!resultsView.IsVisible && window.OwnedWindows.Count == 0, "topic opened a window or left the results page visible");
            Assert(topicModel.IsThread && topicModel.Root?.MessageId == replyHit.ThreadId && topicModel.ContextItems.Any(item => item.MessageId == replyHit.MessageId && item.IsTarget) && f.ContextCalls.Last().MessageId == replyHit.MessageId && f.ContextCalls.Last().OpenThread, "reply card did not open its own bounded topic context");
            var topicList = (ListBox)palette.FindName("ContextList"); await Until(() => TargetHeaderInViewport(topicList, topicModel), () => DescribeTarget(topicList, topicModel));
            var targetCard = Find<Border>(topicList).First(border => border.DataContext is HistoryMessageViewModel { IsTarget: true } && border.Name == "HistoryMessageRow");
            Assert(!ReferenceEquals(targetCard.BorderBrush, palette.FindResource("Brush.Accent")), "topic target uses a dark accent highlight border");
            var historyRootCard = (ContentControl)palette.FindName("RootMessage");
            var rootText = Find<SelectableMessage>(historyRootCard).Single();
            Assert(topicModel.Root!.IsMine && RichText.GetIsPlainText(rootText)
                && new TextRange(rootText.Document.ContentStart, rootText.Document.ContentEnd).Text.Contains("**literal source**", StringComparison.Ordinal),
                "outgoing history root did not preserve literal Markdown");
            Assert(!RichText.GetIsPlainText(Find<SelectableMessage>(targetCard).Single()), "friend history reply lost rich rendering");
            Save(chat, output, "search-palette-topic.png");
            Press(keyword, Key.Escape);
            await Until(() => resultsView.IsVisible && !detail.IsVisible);
            Assert(palette.IsOpen && !topicModel.IsOpen && f.Model.Query == "needle" && f.Model.Results.SequenceEqual(savedResults), "Esc on the topic page closed the palette or reset the results");
            Invoke(CardButton(palette, replyHit, "查看话题"));
            await Until(() => detail.IsVisible && detail.DataContext is ConversationSearchViewModel { IsContextLoading: false, Root: not null });
            Invoke((Button)palette.FindName("BackButton"));
            await Until(() => resultsView.IsVisible && !detail.IsVisible && palette.IsOpen);

            // IME: Enter or Esc while a composition is open never acts.
            var composing = (DependencyPropertyKey)typeof(ChatInput).GetField("IsComposingPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            keyword.SetValue(composing, true);
            Press(keyword, Key.Enter); Press(keyword, Key.Escape); await Layout();
            Assert(palette.IsOpen && host.Requested is null && !f.Model.IsJumping, "Enter or Esc acted during an IME composition");
            keyword.SetValue(composing, false);

            // Enter jumps to the selected hit: the chat navigates (no context read) and the palette closes.
            var rootHit = f.Model.Results.Single(hit => hit.MessageId == f.RootId);
            results.SelectedItem = rootHit;
            var beforeDirect = f.ContextCalls.Count;
            // Back from the topic page put focus on the selected result; the caret returns to the box (Up/Down/Enter from there).
            Assert(Keyboard.FocusedElement is ListBoxItem { DataContext: MessageSearchHitViewModel }, "back from a topic page did not return focus to the results");
            keyword.Focus();
            Press(keyword, Key.Enter);
            await Until(() => host.Requested == f.RootId && !palette.IsOpen, () => $"requested={host.Requested == f.RootId}, open={palette.IsOpen}, jumping={f.Model.IsJumping}, ok={f.Model.NavigationSucceeded}, error={f.Model.Error}, focus={Keyboard.FocusedElement}, selected={results.SelectedIndex}");
            Assert(f.ContextCalls.Count == beforeDirect && !f.Model.IsOpen && f.Model.CanOpen, "Enter jump read context, kept the palette or disposed the model");
            Assert(ReferenceEquals(history.ActiveList, list) && ReferenceEquals(native.Document, document) && native.Selection.Text == selection && group.Items.SequenceEqual(source) && group.Thread is null && group.UnreadCount == 3 && f.LegacyReads == 0, "search changed live documents, read state or ordinary paging");
            await Until(() => !palette.IsVisible);

            // A jump from a topic page closes the palette too.
            host.Requested = null;
            chat.OpenSearchPalette(); await Until(() => palette.IsOpen && palette.IsVisible);
            Assert(f.Model.Query.Length == 0 && keyword.Text.Length == 0, "reopened palette kept the previous query");
            f.Model.Query = "needle"; await f.Model.SearchAsync(); await f.Model.OpenHitThreadAsync(f.Model.Results.Single(hit => hit.MessageId == f.ReplyId));
            await Until(() => detail.IsVisible && detail.DataContext is ConversationSearchViewModel { IsContextLoading: false, Root: not null });
            var rootCard = (ContentControl)palette.FindName("RootMessage");
            Press(rootCard, Key.Enter, preview: false);
            await Until(() => host.Requested == f.RootId && !palette.IsOpen);

            // Esc and the scrim close and leave the model reusable.
            chat.OpenSearchPalette(); await Until(() => palette.IsOpen);
            Press(keyword, Key.Escape);
            Assert(!palette.IsOpen && !f.Model.IsOpen && f.Model.CanOpen, "Esc did not close the palette");
            chat.OpenSearchPalette(); await Until(() => palette.IsOpen);
            var scrim = (Border)palette.FindName("Scrim");
            scrim.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            Assert(!palette.IsOpen && !f.Model.IsOpen, "clicking the scrim did not close the palette");

            // Reduced motion: shows and hides at once, fully opaque.
            Motion.SetUserReduced(true);
            try
            {
                chat.OpenSearchPalette(); await Layout();
                Assert(palette.IsVisible && palette.Opacity == 1 && card.Opacity == 1, "reduced motion left the palette animating in");
                palette.Close();
                Assert(!palette.IsVisible, "reduced motion did not hide the palette at once");
            }
            finally { Motion.SetUserReduced(false); }

            // Switching conversation or unloading closes it.
            chat.OpenSearchPalette(); await Until(() => palette.IsOpen);
            host.SelectedGroup = Group(Guid.NewGuid()); await Until(() => !palette.IsOpen && !f.Model.IsOpen);
            host.SelectedGroup = group; await Layout();
            chat.OpenSearchPalette(); await Until(() => palette.IsOpen);
            window.Content = null;
            await Until(() => !palette.IsOpen && !f.Model.IsOpen);
        }
        finally { window.Close(); }
    }

    /// <summary>A native key press routed to <paramref name="target"/> (the real modifier state applies).</summary>
    private static void Press(UIElement target, Key key, bool preview = true)
    {
        var source = PresentationSource.FromVisual(target) ?? throw new InvalidOperationException("Key target is not shown");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = preview ? Keyboard.PreviewKeyDownEvent : Keyboard.KeyDownEvent };
        target.RaiseEvent(args);
        if (preview && !args.Handled) target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    private static async Task CheckGlobalSearchAsync()
    {
        using var f = new Fixture();
        var owner = Group(f.ProjectId);
        var pinned = Guid.NewGuid();
        var source = new GroupViewModel("固定旁问", "", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel())
            { ProjectId = f.ProjectId, PinnedBranchId = pinned, BranchViewSource = owner };
        var other = Group(Guid.NewGuid());
        var branch = Guid.NewGuid();
        (GroupViewModel, Guid?, Guid)? opened = null;
        using var model = new ConversationSearchViewModel(f.Gateway, conversations: new[] { owner, other },
            navigateGlobal: (group, id, message) => { opened = (group, id, message); return Task.CompletedTask; });
        f.GlobalSearch = args =>
        {
            Assert((Guid)args[0]! == f.ProjectId && (Guid?)args[1] == pinned &&
                ((IReadOnlyList<Guid>)args[2]!).Single() == other.ProjectId, "wrong pinned search scope");
            return Task.FromResult(new PageResult<MessageSearchHitView>
            {
                Items = [f.Hit(other.ProjectId!.Value, f.ReplyId) with { BranchId = branch, BranchTitle = "目标分支" },
                    f.Hit(Guid.NewGuid(), f.OtherId)]
            });
        };
        model.SetConversation(source);
        model.Open();
        model.Query = "needle";
        await model.SearchAsync();
        var hit = model.Results.Single();
        Assert(hit.BranchText == $"{other.Name} · 目标分支" && model.JumpHitCommand.CanExecute(hit) &&
            !model.SwitchHitBranchCommand.CanExecute(hit), "foreign result identity or pinned action mismatch");
        await model.OpenHitThreadAsync(hit);
        Assert(f.ContextCalls.Single().Project == other.ProjectId && opened is null, "preview navigated or read the source conversation");
        await model.JumpHitAsync(hit);
        Assert(opened == (other, branch, f.ReplyId) && !model.IsOpen, "global jump lost the branch, message or destination");
        f.GlobalSearch = _ => throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "older service");
        model.Open();
        model.Query = "old";
        await model.SearchAsync();
        await model.SearchAsync(append: true);
        Assert(model.Results.Count == 3 && f.SearchCalls.Count == 2 && model.ScopeHint == "当前列表", "legacy service paging failed");
    }

    private static async Task CheckFencesAndErrorsAsync()
    {
        using var f = new Fixture(); f.Model.SetConversation(Group(f.ProjectId)); f.Model.Open();
        foreach (var invalid in new[] { "  ", new string('a', 201), "a\0b", "a\ud800" })
        { f.Model.Query = invalid; await f.Model.SearchAsync(); Assert(f.Model.Error is not null && f.SearchCalls.IsEmpty, "invalid query reached service"); }
        f.Model.Query = " needle "; await f.Model.SearchAsync(); Assert(f.SearchCalls.Last().Query == " needle ", "search trimmed spaces");
        var old = new TaskCompletionSource<PageResult<MessageSearchHitView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Search = (project, query, cursor, token) => query == "old" ? old.Task : Task.FromResult(f.Page(project, cursor));
        f.Model.Query = "old"; var pending = f.Model.SearchAsync(); await Until(() => f.SearchCalls.Any(call => call.Query == "old"));
        f.Model.Query = "new"; await f.Model.SearchAsync(); old.SetResult(new PageResult<MessageSearchHitView> { Items = [], NextCursor = "stale" }); await pending; Assert(f.Model.Results.Count == 2, "late query overwrote results");
        f.Search = (_, _, _, _) => Task.FromException<PageResult<MessageSearchHitView>>(new IOException("fixed failure")); await f.Model.SearchAsync(append: true);
        Assert(f.Model.Error is not null && f.Model.Results.Count == 2 && f.Model.HasMore, "failed page lost retry state");
        f.Search = (project, _, cursor, _) => Task.FromResult(f.Page(project, cursor)); await f.Model.SearchAsync(append: true);
        ConversationSearchViewModel? child = null; f.Model.HistoryRequested += model => child = model;
        var blocked = new TaskCompletionSource<MessageContextView>(TaskCreationOptions.RunContinuationsAsynchronously); f.Context = (_, _, _, _, _) => blocked.Task;
        var viewing = f.Model.OpenHitThreadAsync(f.Model.Results[0]); await Until(() => child is not null && !f.ContextCalls.IsEmpty);
        var oldTopic = child!; f.Model.SetConversation(Group(Guid.NewGuid())); blocked.SetResult(f.ContextPage(f.ProjectId, f.ReplyId, true, null)); await viewing;
        Assert(!oldTopic.IsOpen && oldTopic.ContextItems.Count == 0 && !f.Model.HasContext, "switch accepted late topic context");
        f.Model.Open(); f.Model.Query = "new"; await f.Model.SearchAsync();
        f.Context = (_, _, _, _, _) => Task.FromException<MessageContextView>(new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "must not echo source"));
        await f.Model.OpenHitThreadAsync(f.Model.Results[0]); Assert(child?.ContextError == "消息已不存在，或当前会话不可访问", "topic error leaked source text");
        f.Model.Close(); Assert(child?.IsOpen == false && f.Model.CanOpen, "manual search close left child open or disposed reusable model"); f.Model.Open(); Assert(f.Model.IsOpen, "search could not reopen");
    }

    private static async Task CheckDeletedBranchAsync()
    {
        using var f = new Fixture();
        var active = Guid.NewGuid(); var deleted = Guid.NewGuid(); var unread = Guid.NewGuid();
        var group = Group(f.ProjectId);
        var live = new MessageItemViewModel(null, "固定当前会话正文", DateTimeOffset.Now) { MessageId = f.RootId };
        group.Append(live); group.Draft = "保留草稿";
        var before = group.Items.ToArray();
        f.BranchView = new ConversationBranchesView { ProjectId = f.ProjectId, ActiveBranchId = active, BranchRevision = 1,
            Branches = new[] { active, deleted, unread }.Select((id, index) => new ConversationBranchView { ProjectId = f.ProjectId,
                BranchId = id, Ordinal = index + 1, Title = $"合成会话 {index + 1}", IsActive = id == active, MessageCount = 1,
                CreatedAt = SameMoment, LastActiveAt = SameMoment, Version = 1 }).ToArray() };
        using var branches = new ConversationBranchesViewModel(f.Gateway, f.ProjectId, group);
        group.SetBranches(branches); branches.ApplyProject(active, 1); await branches.RefreshAsync();
        foreach (var seq in new long[] { 11, 12, 13 }) group.NoteBranchMessage(unread, seq);
        group.AddBranchReference(deleted, "合成会话 2");
        f.Search = (project, _, _, _) => Task.FromResult(new PageResult<MessageSearchHitView> {
            Items = [f.Hit(project, f.ReplyId) with { BranchId = deleted }, f.Hit(project, f.RootId) with { BranchId = active }], NextCursor = "more" });
        f.Model.SetConversation(group); f.Model.Open(); f.Model.Query = "needle"; await f.Model.SearchAsync();
        var delayedJump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken jumpToken = default;
        f.Model.JumpRequested += (_, token) => { jumpToken = token; return delayedJump.Task; };
        var jumping = f.Model.JumpHitAsync(f.Model.Results.Single(hit => hit.BranchId == active));
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == deleted));
        Assert(branches.ViewedBranchId == deleted && branches.ActiveBranchId == active && jumpToken.IsCancellationRequested
            && !f.Model.Results.Single(hit => hit.BranchId == deleted).IsOtherBranch
            && f.Model.Results.Single(hit => hit.BranchId == active).IsOtherBranch,
            "local browsing did not refresh search scopes or cancel stale navigation");
        delayedJump.SetResult(); await jumping;
        Assert(!f.Model.NavigationSucceeded, "late navigation completed after browsing another branch");
        // branch-sessions §4.1: sending never references its own branch, so viewing the referenced branch drops that chip.
        Assert(group.BranchReferences.Count == 0 && group.BranchNotice?.Contains("指向它自己的引用已移除", StringComparison.Ordinal) == true,
            "viewing the referenced branch kept a self-reference");
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == active));
        Assert(group.AddBranchReference(deleted, "合成会话 2"), "could not reference the other branch again");
        ConversationSearchViewModel? history = null;
        f.Model.HistoryRequested += model => history = model;
        f.Context = (project, target, thread, cursor, _) => {
            var page = f.ContextPage(project, target, thread, cursor);
            return Task.FromResult(page with { Root = page.Root is { } root ? root with { BranchId = deleted } : null,
                Items = page.Items.Select(message => message with { BranchId = deleted }).ToArray() });
        };
        await f.Model.ViewHitContextAsync(f.Model.Results.Single(hit => hit.BranchId == deleted));
        var loadedHistory = history!;
        Assert(loadedHistory.IsOpen && loadedHistory.ContextItems.Count > 0, "history did not open before deletion");
        var delayedContext = new TaskCompletionSource<MessageContextView>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken contextToken = default, searchToken = default;
        f.Context = (_, _, _, _, token) => { contextToken = token; return delayedContext.Task; };
        var opening = f.Model.ViewHitContextAsync(f.Model.Results.Single(hit => hit.BranchId == deleted));
        await Until(() => history is not null && f.ContextCalls.Count == 2);
        var delayedSearch = new TaskCompletionSource<PageResult<MessageSearchHitView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Search = (_, _, _, token) => { searchToken = token; return delayedSearch.Task; };
        var paging = f.Model.SearchAsync(append: true);
        await Until(() => f.SearchCalls.Count == 2);
        f.BranchView = f.BranchView with { Branches = f.BranchView.Branches.Where(item => item.BranchId != deleted).ToArray() };
        branches.ApplyEvent("conversation.branch_deleted", JsonSerializer.SerializeToElement(new { branch_id = deleted,
            active_branch_id = active, branch_revision = 1 }));
        Assert(searchToken.IsCancellationRequested && contextToken.IsCancellationRequested, "delete did not cancel pending search/history");
        Assert(history is { IsOpen: false, ContextItems.Count: 0 } && !loadedHistory.IsOpen && loadedHistory.ContextItems.Count == 0
            && f.Model.Results.All(hit => hit.BranchId == active), "delete kept history or search hits accessible");
        Assert(group.BranchReferences.Count == 0 && group.BranchNotice?.Contains("已删除", StringComparison.Ordinal) == true
            && !group.AddBranchReference(deleted, "过期候选"), "deleted draft reference survived or could be added again");
        delayedSearch.SetResult(new PageResult<MessageSearchHitView> { Items = [f.Hit(f.ProjectId, f.ReplyId) with { BranchId = deleted }], NextCursor = "stale" });
        delayedContext.SetResult(f.ContextPage(f.ProjectId, f.ReplyId, true, null));
        await Task.WhenAll(opening, paging);
        Assert(f.Model.Results.Count == 1 && f.Model.Results[0].BranchId == active && !f.Model.HasMore && history!.ContextItems.Count == 0,
            "late completion resurrected a deleted branch");
        Assert(group.Items.SequenceEqual(before) && group.UnreadCount == 3 && group.Draft == "保留草稿" && branches.ActiveBranchId == active && f.LegacyReads == 0,
            "deleting history reloaded the current timeline or changed its draft/read state");
    }
    private static async Task CheckMenusAsync(string? output)
    {
        using var f = new Fixture();
        f.Model.SetConversation(Group(f.ProjectId)); f.Model.Open(); f.Model.Query = "needle";
        await f.Model.SearchAsync(); await f.Model.SearchAsync(append: true);
        var panel = new SearchPalette();
        var window = new Window { Content = panel, Width = 420, Height = 620, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic search context menus" };
        window.Show();
        panel.Open(f.Model);
        try
        {
            var list = (ListBox)panel.FindName("ResultList");
            await Until(() => list.ItemContainerGenerator.ContainerFromIndex(2) is ListBoxItem);
            var reply = f.Model.Results.Single(hit => hit.MessageId == f.ReplyId);
            var root = f.Model.Results.Single(hit => hit.MessageId == f.RootId);
            var plain = f.Model.Results.Single(hit => hit.MessageId == f.OtherId);
            var rootRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(root);
            var plainRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(plain);
            Assert(reply.HasThread && root.HasThread && !plain.HasThread && plain.ReplyCountText.Length == 0,
                "reply compatibility or root topic existence projection is incorrect");
            var plainIcon = CardButton(panel, plain, "查看话题");
            Assert(!plainIcon.IsVisible && !f.Model.OpenHitThreadCommand.CanExecute(plain), "root without a topic exposed an action");
            var reads = f.ContextCalls.Count;
            f.Model.OpenHitThreadCommand.Execute(plain); await f.Model.OpenHitThreadAsync(plain);
            Assert(f.ContextCalls.Count == reads, "programmatic no-topic root bypassed the action guard");

            list.SelectedItem = reply;
            var menu = OpenMenu(rootRow);
            var topic = MenuItem(menu, "查看话题"); var jump = MenuItem(menu, "跳转到会话");
            Assert(topic.Visibility == Visibility.Visible && topic.IsEnabled && ReferenceEquals(topic.CommandParameter, root) && ReferenceEquals(jump.CommandParameter, root) && ReferenceEquals(list.SelectedItem, reply),
                "right-clicked non-selected root inherited the selected reply target");
            Assert(new MenuItemAutomationPeer(topic).GetName() == "查看话题" && new MenuItemAutomationPeer(jump).GetName() == "跳转到会话", "menu items lost their accessible names");
            await SaveMenuAsync(menu, output, "conversation-search-context-menu.png");
            menu.IsOpen = false;
            // Reuse the same detached native menu against another row, as recycled UI can do.
            menu.PlacementTarget = plainRow; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true; Drain();
            Assert(MenuItem(menu, "查看话题").Visibility == Visibility.Collapsed && menu.Items.OfType<Separator>().Count() == 0 &&
                ReferenceEquals(MenuItem(menu, "跳转到会话").CommandParameter, plain), "menu reuse retained stale topic visibility or target");
            await SaveMenuAsync(menu, output, "conversation-search-no-topic-menu.png");
            menu.IsOpen = false;
            var keyboardMenu = OpenMenu(rootRow, keyboard: true);
            var oldTopic = MenuItem(keyboardMenu, "查看话题");
            f.Model.Query = "changed";
            Assert(!oldTopic.Command!.CanExecute(oldTopic.CommandParameter), "open old menu stayed actionable after query changed");
            oldTopic.Command.Execute(oldTopic.CommandParameter);
            Assert(f.ContextCalls.Count == reads && !f.Model.HasContext, "stale menu parameter opened a topic for a new query");
            keyboardMenu.IsOpen = false;

            f.Model.Query = "needle"; await f.Model.SearchAsync(); await f.Model.SearchAsync(append: true); await Layout();
            root = f.Model.Results.Single(hit => hit.MessageId == f.RootId);
            rootRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(root);
            Guid? requested = null; f.Model.JumpRequested += (id, _) => { requested = id; return Task.CompletedTask; };
            var rootMenu = OpenMenu(rootRow);
            Invoke(MenuItem(rootMenu, "跳转到会话"));
            await Until(() => requested == root.MessageId && !panel.IsOpen);
            rootMenu.IsOpen = false;
            Assert(!f.Model.IsOpen && f.Model.CanOpen && f.ContextCalls.Count == reads, "menu jump kept the palette open, disposed the model or read preview context");
            var zeroReply = new MessageSearchHitViewModel(f.Hit(f.ProjectId, f.ReplyId) with { HasThread = false, ThreadReplyCount = 0 });
            Assert(zeroReply.HasThread && zeroReply.ReplyCountText.Length == 0 && zeroReply.TopicTip == "查看话题", "legacy reply invented a zero reply count");
            var countOnlyRoot = new MessageSearchHitViewModel(f.Hit(f.ProjectId, f.RootId) with { HasThread = false, ThreadReplyCount = 12345 });
            Assert(countOnlyRoot.HasThread && countOnlyRoot.ReplyCountText == "12345", "exact count did not establish topic presence or was abbreviated");
        }
        finally { panel.Close(restoreFocus: false); window.Close(); }
    }

    /// <summary>
    /// Search covers every branch and the 后台任务 records. Groups browse locally: "跳转到会话" on another branch's hit opens that
    /// branch first (friends stay), then navigates; "查看" on a background hit browses and reveals the task in the header flyout.
    /// A branch window (pinned to one branch, branch-sessions §11) never browses away: a hit elsewhere opens that branch's window.
    /// </summary>
    /// <summary>One timestamp for every synthetic branch: equally recent branches open on the primary one.</summary>
    private static readonly DateTimeOffset SameMoment = DateTimeOffset.UtcNow;

    private static async Task CheckBackgroundAndBrowseJumpAsync(string? output)
    {
        using var f = new Fixture();
        var active = Guid.NewGuid(); var other = Guid.NewGuid();
        var group = Group(f.ProjectId);
        var membership = Guid.NewGuid();
        f.BranchView = new ConversationBranchesView { ProjectId = f.ProjectId, ActiveBranchId = active, BranchRevision = 1,
            Branches = new[] { active, other }.Select((id, index) => new ConversationBranchView { ProjectId = f.ProjectId,
                BranchId = id, Ordinal = index + 1, Title = $"合成会话 {index + 1}", IsActive = id == active, MessageCount = 1,
                CreatedAt = SameMoment, LastActiveAt = SameMoment, Version = 1 }).ToArray() };
        using var branches = new ConversationBranchesViewModel(f.Gateway, f.ProjectId, group);
        group.SetBranches(branches); branches.ApplyProject(active, 1); await branches.RefreshAsync();
        BackgroundTaskSearchHitView BgHit(Guid branch, string id, string status, bool live) => new()
        {
            AgentId = Guid.NewGuid(), AgentName = "合成小岚", MembershipId = membership, BranchId = branch, SessionKey = "s1", TaskId = id,
            Kind = id.StartsWith('c') ? ReceiverBackgroundTaskKinds.Command : ReceiverBackgroundTaskKinds.Subagent, Title = id.StartsWith('c') ? null : "合成帮手：核对 needle",
            Status = status, Live = live, StartedAt = new DateTimeOffset(2026, 1, 2, 10, 30, 0, TimeSpan.Zero), Field = BackgroundTaskSearchFields.Result,
            Excerpt = "<i>needle</i> 合成结果摘要", MatchStart = 3, MatchLength = 6
        };
        f.Search = (project, _, _, _) => Task.FromResult(new PageResult<MessageSearchHitView> {
            Items = [f.Hit(project, f.ReplyId) with { BranchId = other }, f.Hit(project, f.RootId) with { BranchId = active }] });
        f.BackgroundSearch = (_, _, _) => Task.FromResult(new BackgroundTaskSearchResult {
            Items = [BgHit(active, "h1", "running", true), BgHit(other, "c1", "running", false)], Truncated = true });
        f.Model.SetConversation(group); f.Model.Open();
        Assert(f.Model.MessagesTabText == "消息" && f.Model.BackgroundTabText == "后台任务" && f.Model.ScopeHint == "当前列表" && f.Model.ShowsMessages,
            "search scope / sections missing before the first search");
        f.Model.Query = "needle"; await f.Model.SearchAsync();
        await Until(() => !f.Model.IsBackgroundSearching && f.Model.BackgroundResults.Count == 2);
        Assert(f.BackgroundCalls.Single() == (f.ProjectId, "needle") && f.Model.MessagesTabText == "消息 2" && f.Model.BackgroundTabText == "后台任务 2+"
            && f.Model.ShowsMessages && f.Model.Error is null, "background search did not run with the message search or counts are wrong");
        var bgHere = f.Model.BackgroundResults.Single(hit => hit.BranchId == active);
        var bgThere = f.Model.BackgroundResults.Single(hit => hit.BranchId == other);
        Assert(bgHere.OwnerLine == "合成小岚的帮手" && bgHere.StatusText == "运行中" && bgHere.BranchText == "分支「合成会话 1」· 当前会话"
            && bgThere.Title == "后台命令" && bgThere.StatusText == "状态未确认" && bgThere.IsLastKnown && bgThere.BranchText == "分支「合成会话 2」· 其他会话"
            && bgThere.Before == "<i>" && bgThere.Match == "needle" && bgThere.FieldLabel == "结果", "background hit projection is wrong");

        var panel = new SearchPalette();
        var window = new Window { Content = panel, Width = 520, Height = 640, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic background search" };
        window.Show();
        panel.Open(f.Model);
        try
        {
            var messageThere = f.Model.Results.Single(hit => hit.BranchId == other);
            Assert(messageThere.IsOtherBranch && messageThere.CanJumpHere && !messageThere.OffersSwitch && messageThere.BranchText == "分支「合成会话 2」· 其他会话"
                && f.Model.JumpHitCommand.CanExecute(messageThere),
                "local browsing must allow jumping to another branch's hit");
            await Layout();
            Assert(CardButton(panel, messageThere, "跳转到会话").IsVisible, "jump action hidden for a browsable other-branch hit");
            Save((FrameworkElement)window.Content, output, "conversation-search-browse-jump.png");
            ((RadioButton)panel.FindName("BackgroundSection")).IsChecked = true;
            await Layout();
            var list = (ListBox)panel.FindName("BackgroundList");
            Assert(f.Model.ShowsBackground && list.IsVisible && !((ListBox)panel.FindName("ResultList")).IsVisible, "section switch did not show the background results");
            await Until(() => list.ItemContainerGenerator.ContainerFromItem(bgThere) is ListBoxItem);
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(bgThere);
            Assert(new ListBoxItemAutomationPeer(bgThere, new ListBoxAutomationPeer(list)).GetName().Length > 0
                && Find<TextBlock>(row).Any(text => text.Inlines.OfType<Run>().Select(run => run.Text).SequenceEqual(["<i>", "needle", "</i> 合成结果摘要"])),
                "background excerpt is not literal plain text");
            Assert(Find<Button>(row).Single(button => AutomationProperties.GetName(button) == "查看后台任务").IsVisible, "background hit has no 查看 action");
            Save((FrameworkElement)window.Content, output, "conversation-search-background.png");
        }
        finally { window.Close(); }

        // 跳转到会话 on another branch's hit: browse first, the navigation sees the browsed branch.
        Guid? viewedAtJump = null; Guid? requested = null;
        f.Model.JumpRequested += (id, _) => { requested = id; viewedAtJump = branches.ViewedBranchId; return Task.CompletedTask; };
        await f.Model.JumpHitAsync(f.Model.Results.Single(hit => hit.BranchId == other));
        Assert(branches.ViewedBranchId == other && branches.ActiveBranchId == active && requested == f.ReplyId && viewedAtJump == other && f.Model.NavigationSucceeded,
            "jump did not browse to the hit's branch before navigating");
        Assert(f.Model.Results.Single(hit => hit.BranchId == active).IsOtherBranch && !f.Model.Results.Single(hit => hit.BranchId == other).IsOtherBranch
            && f.Model.BackgroundResults.Single(hit => hit.BranchId == active).IsOtherBranch, "hits were not re-projected after browsing");

        // 查看 on a background hit of another branch: browse back, then reveal in the shown header flyout.
        var viewer = new FakeViewer();
        group.Background.Attach(viewer);
        await f.Model.RevealBackgroundHitAsync(f.Model.BackgroundResults.Single(hit => hit.Key.TaskId == "h1"));
        Assert(branches.ViewedBranchId == active && viewer.Opened == 1 && group.Background.HasPendingReveal, "reveal did not browse and open the flyout");
        var task = new BackgroundTaskView { AgentId = Guid.NewGuid(), AgentName = "合成小岚", MembershipId = membership, BranchId = active, SessionKey = "s1",
            ReceivedAt = DateTimeOffset.UtcNow, Live = true, Task = new ReceiverBackgroundTask { Id = "h1", Kind = "subagent", Status = "running",
                StartedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow } };
        group.Background.Apply([task], [BackgroundTaskRow.Create(task, null, DateTimeOffset.UtcNow)]);
        Assert(viewer.Focused?.Key.TaskId == "h1" && !viewer.Focused.IsExpanded && !group.Background.HasPendingReveal, "revealed task was not focused once listed");

        // A failing background search never touches the message results or their error.
        f.BackgroundSearch = (_, _, _) => Task.FromException<BackgroundTaskSearchResult>(new IOException("fixed private error"));
        f.Model.Query = "needle"; await f.Model.SearchAsync();
        await Until(() => !f.Model.IsBackgroundSearching && f.Model.BackgroundError is not null);
        Assert(f.Model.Error is null && f.Model.Results.Count == 2 && f.Model.BackgroundResults.Count == 0 && f.Model.BackgroundError == "暂时无法读取，请重试",
            "background failure leaked into message results or echoed private text");

        group.Background.Detach(viewer);

        // A branch window pinned to "合成会话 1": a hit in another branch offers "在新窗口打开", never a silent jump or browse.
        var pinnedGroup = new GroupViewModel("固定搜索会话", "合成数据", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel())
        { ProjectId = f.ProjectId, PinnedBranchId = active };
        var pinned = new ConversationBranchesViewModel(f.Gateway, f.ProjectId, pinnedGroup, active);
        pinnedGroup.SetBranches(pinned); pinned.ApplyProject(active, 1); await pinned.RefreshAsync();
        Guid? opened = null;
        pinned.OpenWindowRequested += id => opened = id;
        f.BackgroundSearch = (_, _, _) => Task.FromResult(new BackgroundTaskSearchResult { Items = [BgHit(other, "c1", "completed", true)] });
        f.Model.SetConversation(pinnedGroup); f.Model.Open();
        f.Model.Query = "needle"; await f.Model.SearchAsync();
        await Until(() => !f.Model.IsBackgroundSearching && f.Model.BackgroundResults.Count == 1);
        var follow = f.Model.Results.Single(hit => hit.BranchId == other);
        Assert(follow.IsOtherBranch && !follow.CanJumpHere && follow.OffersSwitch && follow.BranchText == "分支「合成会话 2」· 其他会话 · 新窗口打开"
            && !f.Model.JumpHitCommand.CanExecute(follow) && f.Model.BackgroundResults[0].BranchText == "分支「合成会话 2」· 其他会话 · 新窗口打开"
            && f.Model.SwitchHitBranchCommand.CanExecute(follow), "a branch window offered a silent cross-branch jump or no way to open the hit's branch");
        f.Model.SwitchHitBranchCommand.Execute(follow);
        await Until(() => opened == other);
        Assert(pinned.ViewedBranchId == active, "opening another branch's window moved the pinned window");
        pinnedGroup.SetBranches(null);
    }

    private sealed class FakeViewer : IBackgroundTasksViewer
    {
        public int Opened { get; private set; }
        public BackgroundTaskItemViewModel? Focused { get; private set; }
        public bool IsShown => true;
        public int RevealPriority => 1;
        public void OpenForReveal() => Opened++;
        public void FocusTask(BackgroundTaskItemViewModel item) => Focused = item;
    }

    private static GroupViewModel Group(Guid id) => new("固定搜索会话", "合成数据", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { ProjectId = id };
    private sealed class SearchHost(GroupViewModel group, ConversationSearchViewModel search, MessageItemViewModel live) : ObservableObject, IChatHost
    {
        private GroupViewModel selectedGroup = group;
        public Guid? Requested { get; set; }
        public GroupViewModel SelectedGroup
        {
            get => selectedGroup;
            set
            {
                if (ReferenceEquals(selectedGroup, value)) return;
                search.SetConversation(value);
                SetProperty(ref selectedGroup, value);
            }
        }
        public ConversationSearchViewModel Search => search;
        public SettingsViewModel Settings { get; } = new();
        public bool HasGroup => true;
        public bool ShowFirstRun => false;
        public bool IsLoading => false;
        public bool ShowsGroupTools => false;
        public bool CanPopOut => false;
        public bool ShowsDirectSetup => false;
        public bool DirectNeedsAccess => false;
        public string? ServiceErrorText => null;
        public string? DirectSetupText => null;
        public string? DirectError => null;
        public System.Collections.ObjectModel.ObservableCollection<object> DirectConnectors { get; } = [];
        public ICommand OpenTaskCommand { get; } = new RelayCommand(() => { });
        public ICommand OpenGroupSettingsCommand => OpenTaskCommand;
        public ICommand OpenWorkspaceCommand => OpenTaskCommand;
        public ICommand PopOutCommand => OpenTaskCommand;
        public ICommand OpenCreateGroupCommand => OpenTaskCommand;
        public ICommand RetryCommand => OpenTaskCommand;
        public ICommand ChooseDirectConnectorCommand => OpenTaskCommand;
        public ICommand SetUpDirectAccessCommand => OpenTaskCommand;
        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requested = messageId;
            Assert(live.MessageId == messageId && selectedGroup.Items.Contains(live), "native jump fixture requested an unmaterialized target");
            return Task.FromResult(new MessageNavigationTarget(selectedGroup, live, null));
        }
    }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => throw new InvalidOperationException("Read-only check"); }
    private static Button Button(DependencyObject parent, string name) => Find<Button>(parent).Single(button => AutomationProperties.GetName(button) == name);
    private static Button CardButton(DependencyObject parent, MessageSearchHitViewModel hit, string name) =>
        Find<Button>(parent).Single(button => ReferenceEquals(button.DataContext, hit) && AutomationProperties.GetName(button) == name);
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static MenuItem MenuItem(ContextMenu menu, string header) => menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
    private static void Invoke(MenuItem item) => ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static ContextMenu OpenMenu(FrameworkElement target, bool keyboard = false)
    {
        var menu = target.ContextMenu ?? throw new InvalidOperationException("Card context menu missing");
        if (keyboard)
        {
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, Environment.TickCount, Key.Apps) { RoutedEvent = Keyboard.KeyDownEvent });
        }
        else
        {
            menu.PlacementTarget = target; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true;
        }
        Drain();
        Assert(menu.IsOpen && ReferenceEquals(menu.PlacementTarget, target), "native context menu did not open for the exact card");
        return menu;
    }
    private static void Drain()
    {
        var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame);
    }
    private static async Task SaveMenuAsync(ContextMenu menu, string? output, string name)
    {
        if (output is null) return;
        // Popup transitions run outside the card's layout. Wait only in this screenshot check,
        // then sample the menu template itself instead of clipping its animated parent offset.
        await Task.Delay(250);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var root = VisualTreeHelper.GetChildrenCount(menu) > 0 && VisualTreeHelper.GetChild(menu, 0) is FrameworkElement template
            ? template : menu;
        var bounds = new Rect(root.RenderSize);
        bounds.Union(VisualTreeHelper.GetDescendantBounds(root));
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var target = new Rect(0, 0, bounds.Width, bounds.Height);
            context.DrawRectangle(menu.TryFindResource("Brush.Surface.ReadingSolid") as Brush ?? Brushes.White, null, target);
            var brush = new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds, Stretch = Stretch.Fill };
            context.DrawRectangle(brush, null, target);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name)); encoder.Save(stream);
    }
    private static IEnumerable<T> Find<T>(DependencyObject owner) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(owner); index++)
        {
            var child = VisualTreeHelper.GetChild(owner, index);
            if (child is T match) yield return match;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }
    private static void Save(FrameworkElement panel, string? output, string name)
    {
        if (output is null) return;
        panel.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name)); encoder.Save(stream);
    }
    private static async Task Layout() { await Task.Delay(35); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static async Task CheckHoverBoundsAsync(ListBox list, Button button)
    {
        var key = (DependencyPropertyKey?)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
            ?? throw new InvalidOperationException("Native hover state key missing");
        var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(button.DataContext);
        try
        {
            // Inject native WPF pointer-over state without moving the user's OS cursor. The
            // routed event then exercises the actual attached feedback and rendered transforms.
            foreach (var element in new UIElement[] { container, button })
            {
                element.SetValue(key, true);
                element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
            }
            await Task.Delay(Motion.Feedback + TimeSpan.FromMilliseconds(70));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var viewer = Find<ScrollViewer>(list).First();
            foreach (var element in new FrameworkElement[] { container, button }.Concat(Find<TextBlock>(button)))
            {
                var bounds = element.TransformToAncestor(viewer).TransformBounds(new Rect(element.RenderSize));
                Assert(bounds.Left >= -1 && bounds.Right <= viewer.ActualWidth + 1, "hovered search result extends outside its viewport");
                Assert(Math.Abs(element.RenderTransform.Value.M11 - 1) < 0.001 && Math.Abs(element.RenderTransform.Value.M22 - 1) < 0.001,
                    "hover feedback scales search result text");
            }
        }
        finally
        {
            foreach (var element in new UIElement[] { container, button })
            {
                element.SetValue(key, false);
                element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
            }
        }
    }

    private static async Task CheckJumpAsync()
    {
        foreach (var cancel in new[] { "close", "switch", "query" })
        {
            using var f = new Fixture(); f.Model.SetConversation(Group(f.ProjectId)); f.Model.Open(); f.Model.Query = "needle"; await f.Model.SearchAsync();
            var hit = f.Model.Results[0];
            Func<Guid, CancellationToken, Task> fail = (_, _) => Task.FromException(new IOException("fixed private error")); f.Model.JumpRequested += fail;
            await f.Model.JumpHitAsync(hit); Assert(f.Model.IsOpen && f.Model.Results.Contains(hit) && f.Model.Error == "暂时无法读取，请重试" && f.ContextCalls.IsEmpty, "failed direct jump read context, discarded results or exposed error text"); f.Model.JumpRequested -= fail;
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); CancellationToken token = default; Guid requested = default; var calls = 0;
            Func<Guid, CancellationToken, Task> wait = (id, cancellation) => { requested = id; token = cancellation; calls++; return complete.Task; }; f.Model.JumpRequested += wait;
            var pending = f.Model.JumpHitAsync(hit); Assert(f.Model.IsJumping && requested == hit.MessageId && !f.Model.JumpHitCommand.CanExecute(hit), "direct jump did not await host or disable duplicate clicks");
            await f.Model.JumpHitAsync(hit); Assert(calls == 1 && f.ContextCalls.IsEmpty, "direct jump duplicated or queried context");
            if (cancel == "close") f.Model.Close(); else if (cancel == "switch") f.Model.SetConversation(Group(Guid.NewGuid())); else f.Model.Query = "changed";
            Assert(token.IsCancellationRequested && !f.Model.IsJumping, "search lifetime change did not cancel actual jump token"); complete.SetResult(); await pending; Assert(!f.Model.NavigationSucceeded, "late canceled jump marked success");
        }
        using var success = new Fixture(); success.Model.SetConversation(Group(success.ProjectId)); success.Model.Open(); success.Model.Query = "needle"; await success.Model.SearchAsync();
        var saved = success.Model.Results.ToArray(); success.Model.JumpRequested += (_, _) => Task.CompletedTask;
        await success.Model.JumpHitAsync(saved[0]); Assert(success.Model.IsOpen && success.Model.NavigationSucceeded && success.Model.Query == "needle" && success.Model.Results.SequenceEqual(saved) && success.ContextCalls.IsEmpty, "successful direct jump closed search, changed results or read context");
        ConversationSearchViewModel? topic = null; success.Model.HistoryRequested += model => topic = model; await success.Model.OpenHitThreadAsync(saved[0]);
        var child = topic ?? throw new InvalidOperationException("Topic missing"); var items = child.ContextItems; await child.JumpAsync(child.Root!);
        Assert(child.IsOpen && success.Model.IsOpen && ReferenceEquals(items, child.ContextItems) && success.Model.Results.SequenceEqual(saved), "successful topic jump closed or reset preserved windows");
    }
    private static bool TargetHeaderInViewport(ListBox list, ConversationSearchViewModel model)
    {
        if (model.ContextItems.FirstOrDefault(message => message.IsTarget) is not { } message ||
            list.ItemContainerGenerator.ContainerFromItem(message) is not FrameworkElement target ||
            Find<ScrollViewer>(list).FirstOrDefault() is not { } viewer) return false;
        var top = target.TranslatePoint(default, viewer).Y;
        var bottom = top + target.ActualHeight;
        // A realized container can sit outside the viewport. Require both intersection and
        // the author/highlight/header area, allowing for fractional layout at the viewport edge.
        const double edgeTolerance = 0.01;
        return target.IsVisible && bottom > 0 && top >= -1 && top + 64 <= viewer.ViewportHeight + edgeTolerance;
    }
    private static string DescribeTarget(ListBox list, ConversationSearchViewModel model)
    {
        var message = model.ContextItems.FirstOrDefault(item => item.IsTarget);
        if (message is null || list.ItemContainerGenerator.ContainerFromItem(message) is not FrameworkElement target) return "target container missing";
        var viewer = Find<ScrollViewer>(list).First();
        return $"target top={target.TranslatePoint(default, viewer).Y:0.##}, height={target.ActualHeight:0.##}, viewport={viewer.ViewportHeight:0.##}, offset={viewer.VerticalOffset:0.##}";
    }
    private static async Task Until(Func<bool> condition, Func<string>? diagnostic = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(8)) await Task.Delay(10);
        Assert(condition(), "timed out waiting for native search state" + (diagnostic is null ? string.Empty : ": " + diagnostic()));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private sealed class Fixture : IDisposable
    {
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid RootId { get; } = Guid.NewGuid();
        public Guid ReplyId { get; } = Guid.NewGuid();
        public Guid OtherId { get; } = Guid.NewGuid();
        public ConversationSearchViewModel Model { get; }
        public ConversationBranchesView? BranchView { get; set; }
        public Func<object?[], Task<PageResult<MessageSearchHitView>>>? GlobalSearch { get; set; }
        public ServiceGateway Gateway { get; }
        public ConcurrentQueue<(Guid Project, string Query, string? Cursor)> SearchCalls { get; } = new();
        public ConcurrentQueue<(Guid Project, Guid MessageId, bool OpenThread, string? Cursor)> ContextCalls { get; } = new();
        public int LegacyReads;
        public Func<Guid, string, string?, CancellationToken, Task<PageResult<MessageSearchHitView>>> Search { get; set; }
        public Func<Guid, Guid, bool, string?, CancellationToken, Task<MessageContextView>> Context { get; set; }
        public ConcurrentQueue<(Guid Project, string Query)> BackgroundCalls { get; } = new();
        public Func<Guid, string, CancellationToken, Task<BackgroundTaskSearchResult>> BackgroundSearch { get; set; } =
            (_, _, _) => Task.FromResult(new BackgroundTaskSearchResult { Items = [] });
        public Fixture()
        {
            Search = (project, _, cursor, _) => Task.FromResult(Page(project, cursor));
            Context = (project, target, thread, cursor, _) => Task.FromResult(ContextPage(project, target, thread, cursor));
            Gateway = new ServiceGateway(SearchChecksProxy.Make<IQueryService>((method, args) =>
            {
                if (method.Name == nameof(IQueryService.GetConversationBranchesAsync) && BranchView is { } branchView) return Task.FromResult(branchView);
                if (method.Name == nameof(IQueryService.SearchGlobalMessagesAsync)) return GlobalSearch!(args!);
                if (method.Name == nameof(IQueryService.SearchMessagesAsync))
                {
                    SearchCalls.Enqueue(((Guid)args![0]!, (string)args[1]!, (string?)args[2]));
                    return Search((Guid)args[0]!, (string)args[1]!, (string?)args[2], (CancellationToken)args[3]!);
                }
                if (method.Name == nameof(IQueryService.GetMessageContextAsync))
                {
                    ContextCalls.Enqueue(((Guid)args![0]!, (Guid)args[1]!, (bool)args[2]!, (string?)args[3]));
                    return Context((Guid)args[0]!, (Guid)args[1]!, (bool)args[2]!, (string?)args[3], (CancellationToken)args[4]!);
                }
                Interlocked.Increment(ref LegacyReads);
                throw new InvalidOperationException("Search must not use ordinary history or private thought queries");
            }), SearchChecksProxy.Make<ICommandService>((_, _) => throw new InvalidOperationException("Read-only search")),
                SearchChecksProxy.Make<IAdminService>((method, args) =>
                {
                    if (method.Name != nameof(IAdminService.SearchBackgroundTasksAsync)) throw new InvalidOperationException("Read-only search");
                    BackgroundCalls.Enqueue(((Guid)args![0]!, (string)args[1]!));
                    return BackgroundSearch((Guid)args[0]!, (string)args[1]!, (CancellationToken)args[2]!);
                }),
                SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new InvalidOperationException("Search must not subscribe")));
            Model = new ConversationSearchViewModel(Gateway);
        }
        public MessageSearchHitView Hit(Guid project, Guid id) => new()
        {
            ProjectId = project, MessageId = id, ThreadId = id == OtherId ? OtherId : RootId, ParentMessageId = id == ReplyId ? RootId : null,
            HasThread = id == RootId, ThreadReplyCount = id == OtherId ? 0 : 82,
            AuthorName = "固定测试好友", Kind = "text", CreatedAt = new DateTimeOffset(2026, 1, 2, 10, 30, 0, TimeSpan.Zero),
            Excerpt = "<b>needle</b> 固定正文摘要", MatchStart = 3, MatchLength = 6
        };
        public PageResult<MessageSearchHitView> Page(Guid project, string? cursor) => new()
        {
            Items = cursor is null ? [Hit(project, ReplyId), Hit(project, RootId)] : [Hit(project, OtherId)],
            NextCursor = cursor is null ? "search-next" : null
        };
        public MessageContextView ContextPage(Guid project, Guid target, bool thread, string? cursor)
        {
            var isThread = target != RootId || thread;
            var messages = !isThread ? new[] { Message(project, RootId, false) } : cursor is null
                ? Enumerable.Range(0, 20).Select(_ => Message(project, Guid.NewGuid(), true))
                    .Append(Message(project, ReplyId, true))
                    .Concat(Enumerable.Range(0, 20).Select(_ => Message(project, Guid.NewGuid(), true))).ToArray()
                : new[] { Message(project, Guid.NewGuid(), true), Message(project, Guid.NewGuid(), true) };
            return new() { ProjectId = project, TargetMessageId = target, IsThread = isThread,
                Root = isThread ? Message(project, RootId, false) : null, Items = messages,
                OlderCursor = "context-older", NewerCursor = "context-newer" };
        }
        private MessageView Message(Guid project, Guid id, bool reply) => new()
        {
            ProjectId = project, MessageId = id, ThreadId = RootId, ParentMessageId = reply ? RootId : null,
            AuthorPrincipalId = "fixed.synthetic", AuthorAgentId = id == RootId ? null : Guid.NewGuid(), AuthorName = id == RootId ? null : "固定测试好友",
            Kind = id == ReplyId ? "interaction" : "text", InteractionId = id == ReplyId ? Guid.NewGuid() : null,
            Body = id == RootId ? "这是尚未加载的话题原消息。 **literal source**" : id == ReplyId
                ? "<p>这是定位到的较早公开回复，包含 <b>needle</b>。</p>" + string.Concat(Enumerable.Repeat("<p>固定长正文：检查高于视口的历史消息，定位后应能看见作者和正文开头，原聊天继续接收。</p>", 12))
                : "<p>固定相邻公开回复，用于验证有界历史窗口中的真实定位。</p>",
            CreatedAt = new DateTimeOffset(2026, 1, 2, 10, 30, 0, TimeSpan.Zero), Mentions = [], ReplyCount = reply ? 0 : 82,
            Attachments = id == ReplyId ? [new MessageAttachmentView { AttachmentId = Guid.NewGuid(), Kind = "file", Name = "固定附件.txt", MediaType = "text/plain", ByteSize = 32, StorageRef = "attachments/fixed.txt" }] : []
        };
        public void Dispose() => Model.Dispose();
    }
}

public class SearchChecksProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, SearchChecksProxy>();
        ((SearchChecksProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
