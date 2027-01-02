using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class ConversationBranchChecks
{
    // The in-window card uses the same opaque surface and selection as Friends and Discovery,
    // including when the outer window uses a translucent backdrop.
    public static void CheckSurfaceModes(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckRailActions(screenshots);
        CheckDraftModelScope();
        using var hub = new BranchHub();
        hub.ScopeClone("木木", hub.Agent("阿澈"), hub.B1);
        var group = new GroupViewModel("Synthetic branch surfaces", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 1250, Height = 790, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        ContextMenu? menu = null;
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch surface rows");
                Drain();
                var row = Descendants<Border>(branchWindow).First(item => item.Name == "Row"
                    && item.DataContext is ConversationBranchItemViewModel { IsViewed: true });
                CheckSolid();
                Save(branchWindow, screenshots, $"branch-solid-{theme}.png");

                // 2026-11-10 Exia: the scrollbar sat on top of the rows' rename / delete buttons. It now has its own column.
                var height = window.Height;
                window.Height = 420;
                Drain();
                var list = (ListBox)branchWindow.FindName("BranchList");
                var bar = Descendants<ScrollBar>(list).First(item => item.Orientation == Orientation.Vertical);
                var barLeft = bar.TranslatePoint(new Point(), list).X;
                Assert(bar.IsVisible && Descendants<Border>(list).Where(item => item.Name == "Row" && item.IsVisible)
                        .All(item => item.TranslatePoint(new Point(item.ActualWidth, 0), list).X <= barLeft + .5),
                    "the branch list scrollbar overlaps the rows");
                Save(branchWindow, screenshots, $"branch-scroll-{theme}.png");
                window.Height = height;
                Drain();

                menu = chat.BuildBranchMenu(branches);
                menu.PlacementTarget = (FrameworkElement)chat.FindName("ConversationHeading");
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
                Drain();
                Assert(menu.Background is SolidColorBrush { Color.A: 255 }
                    && Descendants<Border>(menu).Any(border => Equals(border.Background, menu.Background)),
                    "branch quick list does not paint its opaque ordinary surface");
                SaveElement(menu, screenshots, $"branch-menu-{theme}.png");
                menu.IsOpen = false;

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                Drain();
                CheckSolid();

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                Drain();
                CheckSolid();
                Assert(Descendants<Border>(branchWindow).Contains(row), "appearance changes rebuilt the branch row");
                branchWindow.Close();

                branchWindow = chat.OpenBranches()!;
                Drain();
                Assert(window.IsAncestorOf(branchWindow) && branchWindow.Card.IsVisible, "reopening detached the popup from the chat");
                branchWindow.Close();

                void CheckSolid()
                {
                    Assert(Descendants<Border>(branchWindow.Card).Any(border => border.CornerRadius.TopLeft == 22
                        && border.Background is SolidColorBrush { Color.A: 255 }),
                        "the card needs an opaque surface over the dimmed conversation");
                    Assert(row.Background is SolidColorBrush fill &&
                        fill.Color == ((SolidColorBrush)row.FindResource("Brush.AccentSoft")).Color,
                        "selected branch did not use the shared selection color");
                }
            }
            appearance.Apply(ThemeChoice.Light, materialRequested: false);
            Drain();
            CheckManagerRows(chat.OpenBranches()!, hub, screenshots);
            CheckManagerActivity(chat.OpenBranches()!, group, hub, appearance, screenshots);
            Console.WriteLine("PASS: branch rows, keyboard, selection, wide and compact member lists, light/dark and backdrop changes");
        }
        finally
        {
            if (menu is not null) menu.IsOpen = false;
            window.Close();
        }
    }

    private static void CheckDraftModelScope()
    {
        foreach (var supported in new[] { false, true })
        {
            using var hub = new BranchHub(entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, ConversationBranches = true,
                NewBranchStart = true, NewBranchModels = supported
            });
            hub.Active = Guid.Empty;
            hub.Branches.Clear();
            var member = new HarnessHub.Client.ViewModels.Members.MemberViewModel("小岚", "", default, default, default, "", [])
                { AgentId = hub.Agent("小岚"), MembershipId = hub.Membership("小岚") };
            var group = new GroupViewModel("空列表", "", [], [member], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
                { ProjectId = hub.ProjectId };
            using var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group);
            group.SetBranches(branches);
            branches.ApplyProject(Guid.Empty, hub.Revision);
            WaitFor(() => branches.IsListLoaded, "empty branch list");
            group.BeginNewConversation(branches);
            Assert(group.IsNewConversation && group.CanEditComposer && group.HasModelPicker == supported,
                "draft model capability depended on an existing branch or bypassed negotiation");
            if (!supported)
            {
                Assert(group.GetRouteModelPickers().Count == 0, "legacy Hub exposed a draft picker");
                continue;
            }

            var catalog = new ReceiverModelCatalog
            {
                Version = "initial", Models = [new ReceiverModelOption { ModelId = "local", ReasoningEfforts = ["high"] }]
            };
            var membership = member.MembershipId!.Value;
            hub.SetRouteModelCatalog(membership, catalog);
            group.ComposerText = "保留正文";
            foreach (var remove in new[] { false, true })
            {
                var picker = group.GetRouteModelPickers().Single().Picker;
                WaitFor(() => picker.CanPick, "empty-list model catalog");
                Pump(picker.SelectAsync("local", "high"));
                Assert(picker.NewBranchModel is not null, "draft choice missing");
                if (remove) group.Members = [];
                else
                {
                    hub.SetRouteModelCatalog(membership, catalog with { Version = "updated" });
                    Pump(picker.RefreshAsync());
                }
                group.SendCommand.Execute(null);
                Assert(group.ActiveComposer.HasNotice && group.ComposerText == "保留正文" && hub.Sends.Count == 0
                    && hub.RouteModelRequests.Count == 0, "stale selection sent after catalog or member change");
            }
            group.CancelReplyCommand.Execute(null);
        }
    }

    private static void CheckRailActions(string? screenshots)
    {
        using var hub = new BranchHub();
        hub.ScopeClone("木木", hub.Agent("阿澈"), hub.B1);
        var sourceTurn = new ReceiverActiveTurn
        {
            ExecutionId = Guid.NewGuid(), ActionId = "running-in-source", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-5)
        };
        hub.ReportBranch(hub.B1, ReceiverActivities.Responding, BranchRuntime(160, 1, "1"), sourceTurn);
        var directory = System.IO.Directory.CreateTempSubdirectory("branch-rail-");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = false;
        async Task<CommandResult<SendMessageResult>> Send(SendMessageCommand command, CommandOptions options)
        {
            if (command.Body == "后台首发")
            {
                held = true;
                await release.Task;
            }
            return await hub.Commands.SendMessageAsync(hub.ProjectId, command, options);
        }
        var commands = SearchChecksProxy.Make<ICommandService>((method, args) =>
            method.Name == nameof(ICommandService.SendMessageAsync) ? Send((SendMessageCommand)args![1]!, (CommandOptions)args[2]!)
                : throw new NotSupportedException(method.Name));
        var shell = new MainWindowViewModel(new WindowInfo(), WrapBranchQueries(hub, "会话列表检查", 0),
            commands, hub.Admin, hub.Events, new AvatarStore(directory.FullName));
        var main = new MainWindow(shell) { Width = 1180, Height = 740, ShowInTaskbar = false };
        var present = ConfirmWindow.Present;
        try
        {
            ConfirmWindow.Present = _ => throw new InvalidOperationException("rail opened a separate confirmation window");
            main.Show();
            main.Activate();
            shell.IsRailExpanded = true;
            var rail = (GroupRailDetails)main.FindName("RailDetails");
            Grid? Target() => Descendants<Grid>(rail).FirstOrDefault(g => g.Name == "BranchRow" && g.IsVisible
                && g.DataContext is ConversationBranchItemViewModel item && item.BranchId == hub.B2);
            WaitFor(() => shell.SelectedGroup?.Branches?.IsListLoaded == true && Target() != null, "rail branch to delete");
            var branches = shell.SelectedGroup!.Branches!;
            var candidate = Row(branches, hub.B2);
            var menu = Target()!.ContextMenu!;
            menu.PlacementTarget = Target();
            menu.IsOpen = true;
            Drain();
            menu.Items.OfType<MenuItem>().Single(item => item.Icon is HubIcon { Kind: "Trash" })
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            BranchForm Form()
            {
                WaitFor(() => PopupSurface.Find<BranchForm>(main) is { IsVisible: true } form
                    && form.CancelButton.IsKeyboardFocused, "rail delete confirmation with safe initial focus");
                return PopupSurface.Find<BranchForm>(main)!;
            }
            var form = Form();
            Assert(form.SubmitIcon.Kind == "Trash" && !form.SubmitButton.IsDefault && !form.TitleEditor.IsVisible
                && form.Description.Text.Contains($"「{candidate.Title}」")
                && form.Description.Text.Contains($"{candidate.MessageCount} 条聊天记录")
                && PopupSurface.Find<ConversationBranchesWindow>(main) is null && hub.DeleteCalls.Count == 0,
                "single delete should use the manager's form without opening the manager or deleting early");
            PopupMotionChecks.WaitForRest(form, form.Card);
            Save(main, screenshots, "rail-delete.png");
            form.CancelButton.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(form)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            WaitFor(() => !form.IsOpen, "cancel rail delete");
            Assert(hub.DeleteCalls.Count == 0 && branches.Branches.Contains(candidate), "Escape deleted the branch");

            Invoke(Descendants<Button>(Target()!).Single(button => button.Content is HubIcon { Kind: "Trash" }));
            form = Form();
            hub.DeleteFailure = new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "busy");
            Invoke(form.SubmitButton);
            WaitFor(() => form.Validation.IsVisible && form.SubmitButton.IsEnabled, "inline delete error");
            Assert(hub.DeleteCalls.Count == 0 && !string.IsNullOrEmpty(form.Validation.Text), "failed deletion lost its error");
            hub.DeleteFailure = null;
            Invoke(form.SubmitButton);
            WaitFor(() => !form.IsOpen && !branches.Branches.Contains(candidate), "retry rail delete");
            Assert(hub.DeleteCalls.Count == 1 && branches.Confirm is null, "duplicate delete or stale confirmation host");
            Console.WriteLine("PASS: rail menu and trash share branch confirmation, Escape cancels, failure and retry stay in place");

            var list = rail.BranchItems;
            var create = rail.CreateBranchButton;
            var listTookFocus = false;
            list.GotKeyboardFocus += (_, args) => listTookFocus |= args.NewFocus == list;
            var group = shell.SelectedGroup!;
            var chat = main.ChatView;
            var composer = chat.Composer;
            var before = list.Items.Count;
            var original = branches.ViewedBranchId;
            var originalMessages = hub.Messages[original!.Value].Count;
            var memberPanel = chat.MemberPanel!;
            var memberToggle = (Button)chat.FindName("MembersAndTasksButton");
            if (!memberPanel.IsVisible) Invoke(memberToggle);
            var draftMembers = (ItemsControl)memberPanel.FindName("DraftMemberItems");
            var activeMembers = (ItemsControl)memberPanel.FindName("OverflowItems");
            WaitFor(() => memberPanel.IsVisible && activeMembers.IsVisible
                && activeMembers.Items.OfType<ActivityRowViewModel>().Any(row => row.Member?.IsClone == true)
                && activeMembers.Items.OfType<ActivityRowViewModel>().Any(row => row.Name == "小岚" && row.IsWorking),
                "source branch member panel with a running turn and a temporary friend");
            void AssertDraftMembers()
            {
                var expected = new[] { "小岚", "阿澈", "老周", "青禾" };
                var names = draftMembers.Items.OfType<MemberViewModel>().Select(member => member.Name);
                Assert(draftMembers.IsVisible && !activeMembers.IsVisible && memberPanel.MemberRows is null
                    && names.ToHashSet().SetEquals(expected) && draftMembers.Items.Count == expected.Length
                    && memberPanel.HeadingText == Loc.F("Chat.0068", expected.Length)
                    && !((FrameworkElement)memberPanel.FindName("OverflowSessionBanner")).IsVisible,
                    "draft member panel inherited a temporary friend, runtime row or banner from the source branch");
            }
            group.Draft = "原会话的草稿";
            Assert(create.Focus(), "new conversation button did not take focus");
            Invoke(create);
            WaitFor(() => group.IsNewConversation && composer.IsKeyboardFocused, "local draft focused");
            Assert(!chat.ReadingArea.IsVisible && chat.NewConversationHint.IsVisible && composer.Text.Length == 0
                && !chat.SendButton.IsEnabled && !listTookFocus && list.Items.Count == before, "draft exposed previous chat or empty row");
            AssertDraftMembers();
            hub.ReportBranch(hub.B1, ReceiverActivities.Responding, BranchRuntime(300, 2, "2"), sourceTurn);
            Pump(branches.RefreshSessionsAsync());
            AssertDraftMembers();
            Save(main, screenshots, "rail-new-draft-members.png");
            Invoke(create);
            Drain();
            Assert(hub.CreateCalls.Count == 0 && hub.Sends.Count == 0 && branches.ViewedBranchId == original,
                "clicking + twice created an empty conversation");
            var membership = hub.Membership("小岚");
            hub.SetRouteModelCatalog(membership, new ReceiverModelCatalog
            {
                Version = "draft-catalog",
                Models = [new ReceiverModelOption { Provider = "openai", ModelId = "draft-model", ReasoningEfforts = ["low", "high"] }]
            }, "low");
            ModelPickerPopupViewModel OpenDraftModels()
            {
                Invoke(chat.ModelButton);
                WaitFor(() => chat.IsModelPickerOpen, "draft model popup");
                var popup = chat.ModelPickerPopupModel!;
                popup.SelectedMember = popup.Members.Single(item => item.Picker.MembershipId == membership);
                WaitFor(() => popup.ActivePicker?.CanPick == true && popup.HasEfforts, "draft catalog");
                Assert(popup.ActivePicker is { IsNewBranch: true, BranchId: null, SessionInactive: true }
                    && popup.Members.All(item => !item.Member.IsClone), "draft reused an existing branch or included a clone");
                return popup;
            }
            var models = OpenDraftModels();
            models.EffortSteps.Single(step => step.Value == "high").SelectCommand.Execute(null);
            Assert(models.HasDraft, "draft effort was not editable");
            Save(chat.ModelPickerView!, screenshots, "rail-new-draft-models.png");
            chat.CloseModelPickerPopup(false);
            Assert(hub.RouteModelRequests.Count == 0 && hub.Sends.Count == 0 && list.Items.Count == before,
                "choosing a model wrote to the source or created a conversation");
            Save(main, screenshots, "rail-new-draft.png");
            Button BranchButton(Guid id) => Descendants<Button>(rail).Single(b => b.Name == "BranchMain"
                && b.DataContext is ConversationBranchItemViewModel entry && entry.BranchId == id);
            bool ShowsMessage(Guid id) => chat.ReadingArea.IsVisible && !chat.MessageHistory.IsPreparing
                && chat.MessageHistory.ActiveList is { IsVisible: true } history
                && history.Items.OfType<MessageItemViewModel>().Any(message => message.MessageId == id);
            void PressComposerEscape()
            {
                Assert(composer.Focus(), "Escape test did not focus the composer");
                var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent };
                composer.RaiseEvent(key);
                Assert(key.Handled, "composer did not handle Escape");
            }
            composer.Text = "继续编辑";
            Invoke(BranchButton(original.Value));
            WaitFor(() => !group.IsNewConversation && composer.Text == "原会话的草稿", "return to existing draft");
            Assert(!draftMembers.IsVisible && activeMembers.IsVisible
                && activeMembers.Items.OfType<ActivityRowViewModel>().Any(row => row.Member?.IsClone == true),
                "returning to the source branch did not restore its member list");
            group.Draft = "";
            Invoke(create);
            WaitFor(() => composer.Text == "继续编辑", "resume unsent new chat");
            AssertDraftMembers();
            Assert(chat.FindName("CancelNewConversation") is null && chat.ModelButton.IsVisible
                && !chat.SessionPermissionsButton.IsVisible, "wrong actions on the draft page");
            Assert(OpenDraftModels().ActivePicker?.NewBranchModel?.ReasoningEffort == "high", "switch lost the saved choice");
            chat.CloseModelPickerPopup(false);
            composer.Text = "";
            var attachment = System.IO.Path.Combine(directory.FullName, "first.txt");
            System.IO.File.WriteAllText(attachment, "Synthetic attachment");
            var draftAttachments = group.ActiveComposer;
            draftAttachments.AddFiles([attachment]);
            WaitFor(() => draftAttachments.HasReady && chat.SendButton.IsEnabled, "attachment-only first message");
            var source = branches.ReferenceCandidates.Single(entry => entry.BranchId == original);
            Assert(group.AddBranchReference(source.BranchId, source.Title)
                && group.AddExtensionReference(ExtensionReferenceViewModel.BuiltinCandidates().First()),
                "new conversation could not reference the source or an extension");
            composer.Text = "@小岚 检查第一条消息";
            PressComposerEscape();
            var originalMessage = hub.Messages[original.Value].Last(message => message.ParentMessageId is null).MessageId;
            WaitFor(() => !group.IsNewConversation && ShowsMessage(originalMessage), "Escape returns to the original conversation history");
            Assert(branches.ViewedBranchId == original && composer.Text.Length == 0 && !group.ActiveComposer.HasItems
                && list.Items.Count == before && hub.CreateCalls.Count == 0 && hub.Sends.Count == 0,
                "Escape changed the viewed branch, mixed drafts, or created a conversation before sending");
            Invoke(create);
            WaitFor(() => group.IsNewConversation && composer.Text == "@小岚 检查第一条消息", "reopen the draft after Escape");
            Assert(ReferenceEquals(group.ActiveComposer, draftAttachments) && draftAttachments.HasReady
                && group.BranchReferences.Single().BranchId == original && group.HasExtensionReferences,
                "Escape lost the draft attachments or references");
            models = OpenDraftModels();
            Assert(models.ActivePicker?.NewBranchModel?.ReasoningEffort == "high", "Escape lost the draft model choice");
            models.ProviderGroups.SelectMany(item => item.Models).Single().SelectCommand.Execute(null);
            models.EffortSteps.Single(step => step.Value == "high").SelectCommand.Execute(null);
            chat.CloseModelPickerPopup(false);
            hub.NextSendFailure = new HarnessHubBusinessException(BusinessErrorCodes.StorageBusy, "busy");
            Invoke(chat.SendButton);
            WaitFor(() => group.ActiveComposer.HasNotice && chat.SendButton.IsEnabled, "first send rejected");
            Assert(group.IsNewConversation && group.ActiveComposer.HasReady && composer.Text.Contains("第一条")
                && hub.CreateCalls.Count == 0 && list.Items.Count == before, "rejection leaked a branch or lost draft");
            Invoke(chat.SendButton);
            WaitFor(() => !group.IsNewConversation && branches.ViewedBranchId == hub.Created && !group.IsHistoryLoading
                && list.Items.Count == before + 1 && group.Items.OfType<MessageItemViewModel>().Any(m => m.Body.Contains("第一条")),
                "first accepted message opens the new conversation");
            Assert(hub.RouteModelRequests.Count == 0 && hub.Sends.All(command => command.NewBranchModels is
                [{ ModelId: "draft-model", ReasoningEffort: "high", Provider: "openai", BranchId: null,
                    ExpectedRouteRevision: 0, ExpectedCatalogVersion: "draft-catalog" } selected] && selected.MembershipId == membership),
                "first send or retry did not carry only the chosen draft model");
            Assert(hub.Sends.Count == 2 && hub.SendKeys[0] == hub.SendKeys[1] && hub.Sends[1] is
                { StartNewBranch: true, Attachments.Count: 1, Mentions.Count: 1, ExtensionMentions.Count: 1,
                    ContextBranchIds: [var context] } && context == original && !group.HasExtensionReferences
                && !group.HasBranchReferences && hub.Messages[original.Value].Count == originalMessages
                && hub.CreateCalls.Count == 0 && !listTookFocus, "wrong first message identity, attachments or target");
            Assert(PopupSurface.Find<ConversationBranchesWindow>(main) is null && chat.ReadingArea.IsVisible
                && !chat.NewConversationHint.IsVisible && composer.Text.Length == 0, "first send should open only the new chat");
            WaitFor(() => activeMembers.IsVisible && !draftMembers.IsVisible && activeMembers.Items.OfType<ActivityRowViewModel>().Count() == 4,
                "new branch member panel replaces the draft roster after first send");
            Assert(activeMembers.Items.OfType<ActivityRowViewModel>().All(row => row.Member?.IsClone == false
                && row.Member.Receiver.ActiveTurn?.ExecutionId != sourceTurn.ExecutionId),
                "the new branch showed members or activity from the original branch");
            Save(main, screenshots, "rail-after-create.png");
            Assert(rail.DetailScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)),
                "no keyboard target in the conversation list");
            Drain();
            Assert(Keyboard.FocusedElement is Button { Name: "BranchMain", FocusVisualStyle: null } && !listTookFocus && !list.Focusable
                && !list.IsTabStop && list.FocusVisualStyle is null,
                "keyboard navigation should reach a conversation without outlining its list");
            Save(main, screenshots, "rail-after-create-keyboard.png");
            Invoke(create);
            WaitFor(() => group.IsNewConversation, "start another draft");
            composer.Text = "后台首发";
            Invoke(chat.SendButton);
            WaitFor(() => held && !chat.SendButton.IsEnabled, "first send in flight");
            Assert(list.Items.Count == before + 1 && !chat.ModelButton.IsEnabled,
                "pending send published an empty row or left the model editable");
            var previousBranch = hub.Created;
            var previousMessage = hub.Messages[previousBranch].Single(message => message.Body.Contains("第一条")).MessageId;
            PressComposerEscape();
            WaitFor(() => branches.ViewedBranchId == previousBranch && !group.IsNewConversation && ShowsMessage(previousMessage),
                "Escape during first send restores the previous conversation history");
            release.SetResult();
            WaitFor(() => list.Items.Count == before + 2, "background receipt published");
            Assert(branches.ViewedBranchId == previousBranch && hub.Sends.Count == 3, "late receipt stole selection");
            Assert(hub.Sends.Last().NewBranchModels is null, "a new draft inherited the previous selection");
            var backgroundBranch = hub.Created;
            var backgroundMessage = hub.Messages[backgroundBranch].Single(message => message.Body == "后台首发").MessageId;
            Invoke(BranchButton(backgroundBranch));
            WaitFor(() => branches.ViewedBranchId == backgroundBranch && ShowsMessage(backgroundMessage),
                "the conversation completed after Escape contains its first message");
            Console.WriteLine("PASS: draft, Escape preservation, history restore, first send, retry, late receipt and keyboard focus");
        }
        finally
        {
            ConfirmWindow.Present = present;
            main.Close();
            directory.Delete(recursive: true);
        }
    }

    private static void CheckManagerActivity(ConversationBranchesWindow dialog, GroupViewModel group, BranchHub hub,
        AppearanceManager appearance, string? screenshots)
    {
        var model = dialog.Model;
        var start = DateTimeOffset.UtcNow.AddSeconds(-61);
        var first = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "activity-b1",
            StartedAt = start, NativeProgressAt = start.AddSeconds(1) };
        var second = first with { ExecutionId = Guid.NewGuid(), ActionId = "activity-b2", NativeProgressAt = null };
        hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, null);
        static CounterValue C(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };
        var runtime = BranchRuntime(100, 1, "1") with
        {
            Context = new() { UsedTokens = C(184_000), WindowTokens = new() { Value = 1_000_000,
                Quality = MetricQuality.Reported }, Basis = ContextBasis.ExactWindow },
            SessionUsage = new() { Coverage = "self", InputTokens = C(100_000), CachedInputTokens = C(98_000),
                OutputTokens = C(1200), ReasoningOutputTokens = C(0) },
            OutputThroughput = new() { SampleId = "synthetic", TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn, TokenBasis = ReceiverTokenBases.MainLoopOutput,
                OutputTokens = C(835), ElapsedMs = C(10_000) }
        };
        hub.ReportBranch(hub.B1, ReceiverActivities.Responding, runtime, first);
        hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 3, "2"), second);
        var member = group.Members.Single(m => m.Name == "小岚");
        ReceiverWorkView Work(Guid id, string task, string command) => new()
        {
            AgentId = member.AgentId!.Value, AgentName = member.Name, MembershipId = member.MembershipId!.Value,
            BranchId = id, SessionKey = "synthetic-" + id.ToString("N"), Revision = 1, ReceivedAt = start, Current = true,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = start, Files = [],
                Plan = [new() { Id = "check", Text = task, Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = start },
                        new() { Id = "end", Text = "核对结果", Status = ReceiverWorkPlanStatuses.Pending }],
                Steps = [new() { PlanEntryId = "check", Items = [
                    new() { Id = "read", Kind = ReceiverWorkItemKinds.Read, Title = "检查布局",
                        Status = ReceiverWorkItemStatuses.Completed, StartedAt = start, EndedAt = start.AddSeconds(2) },
                    new() { Id = "edit", Kind = ReceiverWorkItemKinds.Edit, Title = "更新会话窗口",
                        Status = ReceiverWorkItemStatuses.Completed, StartedAt = start.AddSeconds(3), EndedAt = start.AddSeconds(9) },
                    new() { Id = "run", Kind = ReceiverWorkItemKinds.Command,
                    Command = command, Status = ReceiverWorkItemStatuses.Running, StartedAt = start.AddSeconds(40) }] }]
            }
        };
        hub.WorkItems.Add(Work(hub.B1, "检查会话分支布局", "dotnet build"));
        hub.WorkItems.Add(Work(hub.B2, "运行界面检查", "dotnet test"));
        Pump(model.RefreshSessionsAsync());
        static bool Shows(ConversationBranchesWindow window, string text) =>
            Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text == text);
        static int Summaries(ConversationBranchesWindow window) =>
            Descendants<MemberActivityView>(window.MemberList).Count(view => view.IsVisible);
        void Switch(Guid id)
        {
            Invoke(Descendants<Button>(dialog).Single(b => b.Name == "BranchAction" && b.DataContext == Row(model, id)));
            WaitFor(() => model.PreviewBranch?.BranchId == id && dialog.SwitchButton.IsVisible, "branch preview");
            Assert(model.ViewedBranchId != id, "preview changed the actual conversation");
            Invoke(dialog.SwitchButton);
            WaitFor(() => model.ViewedBranchId == id, "branch change");
        }
        WaitFor(() => Summaries(dialog) == 1 && Shows(dialog, "dotnet build") && Shows(dialog, "1/2"), "confirmed B1 activity");
        Assert(!Descendants<Button>(dialog.MemberList).Any(b => b.IsVisible && b.IsEnabled) &&
            !Shows(dialog, "dotnet test"), "activity leaked another branch or offered state changes");
        var shared = Descendants<MemberActivityView>(dialog.MemberList).Single(view => view.IsVisible);
        var metrics = shared.MemberStatusBar.RoundMetrics;
        Assert(!shared.OverflowName.IsVisible && shared.StepButton.IsVisible && shared.CurrentSummary.IsVisible
            && shared.MemberStatusBar.ToolsCountButton.IsVisible && Shows(dialog, "98.0%") &&
            Descendants<TextBlock>(metrics).Any(t => t.IsVisible && t.Text.Contains("83.5")), "missing command/read/edit, cache or throughput");
        appearance.Apply(ThemeChoice.Light, materialRequested: false, seeThroughRequested: false);
        Drain();
        Save(dialog, screenshots, "branch-active-light.png");
        appearance.Apply(ThemeChoice.Dark, materialRequested: false, seeThroughRequested: false);
        Drain();
        Save(dialog, screenshots, "branch-active-dark.png");
        var pinned = new GroupViewModel("合成分支群", "", [Colors.Teal], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId, PinnedBranchId = hub.B2 };
        using var connection = new ProjectConnection(hub.Gateway, pinned, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var pinnedOwner = new Window { Width = 1020, Height = 740, ShowActivated = false, ShowInTaskbar = false };
        pinnedOwner.Show();
        var other = ConversationBranchesWindow.Open(pinned.Branches!, pinned.Name, pinnedOwner);
        try
        {
            Pump(other.Model.RefreshSessionsAsync());
            WaitFor(() => other.Model.Members.Any(m => m.Name == "小岚" && m.BranchId == hub.B2), "pinned branch");
            Assert(Summaries(other) == 0 && !Shows(other, "dotnet build"), "unconfirmed pinned turn borrowed activity");
            hub.ReportBranch(hub.B2, ReceiverActivities.Responding, BranchRuntime(200, 3, "2"),
                second with { NativeProgressAt = start.AddSeconds(1) });
            Pump(other.Model.RefreshSessionsAsync());
            Pump(model.RefreshSessionsAsync());
            Drain();
            Assert(dialog.IsVisible && dialog.Owner!.IsAncestorOf(dialog) && other.IsVisible && pinnedOwner.IsAncestorOf(other),
                "a palette change detached a manager from its host");
            WaitFor(() => Shows(other, "dotnet test") && Shows(dialog, "dotnet build"), "independent branch activities");
            Assert(!Shows(other, "dotnet build") && !Shows(dialog, "dotnet test"), "independent windows mixed work");
            static double Context(ConversationBranchesWindow window) =>
                Descendants<ContextRing>(window).Single(ring => ring.IsVisible).Value;
            Assert(Math.Abs(Context(other) - .75) < .001 && Math.Abs(Context(dialog) - .184) < .001,
                "the member context rings did not follow their respective branch reports");
            Save(other, screenshots, "branch-active-pinned.png");
            Switch(hub.B2);
            WaitFor(() => Shows(dialog, "dotnet test") && !Shows(dialog, "dotnet build"), "selected B2 activity");
            Assert(Context(dialog) == Context(other) && !Shows(dialog, "98.0%"), "switch left prior session metrics on screen");
            Switch(hub.B1);
            WaitFor(() => Shows(dialog, "dotnet build") && !Shows(dialog, "dotnet test"), "restored B1 activity");
            dialog.Owner!.Width = 410;
            Drain();
            if (dialog.BranchList.IsVisible)
            {
                Invoke(Descendants<Button>(dialog).Single(b => b.Name == "BranchAction" && b.DataContext == Row(model, hub.B1)));
                Drain();
            }
            var compact = Descendants<MemberActivityView>(dialog.MemberList).Single(view => view.IsVisible);
            Assert(compact.MemberStatusBar.RoundMetrics.ActualHeight > compact.MemberStatusBar.ToolsCountButton.ActualHeight + 5,
                "narrow metrics did not wrap");
            Save(dialog, screenshots, "branch-active-narrow.png");
            hub.ReportBranch(hub.B1, ReceiverActivities.Idle, BranchRuntime(100, 1, "1"));
            Pump(model.RefreshSessionsAsync());
            WaitFor(() => Summaries(dialog) == 0 && Shows(other, "dotnet test"), "ended activity isolation");
        }
        finally { other.Close(); pinnedOwner.Close(); dialog.Close(); }
    }

    private static void CheckManagerRows(ConversationBranchesWindow dialog, BranchHub hub, string? screenshots)
    {
        var model = dialog.Model;
        var owner = dialog.Owner!;
        owner.Activate();
        Drain();
        Button Action(string name, Guid id) => Descendants<Button>(dialog).Single(b => b.Name == name &&
            b.DataContext is ConversationBranchItemViewModel row && row.BranchId == id);
        void KeyDown(UIElement element, Key key, RoutedEvent routed)
        {
            element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!,
                Environment.TickCount, key) { RoutedEvent = routed });
            Drain();
        }
        var list = (ListBox)dialog.FindName("BranchList");
        var memberScroll = (ScrollViewer)dialog.FindName("MemberScroll");
        var members = (ItemsControl)dialog.FindName("MemberList");
        var heading = (TextBlock)dialog.FindName("BranchTitle");
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(dialog).TransformBounds(new Rect(element.RenderSize));
        Assert(Bounds(list).Right < Bounds(memberScroll).Left && Bounds(memberScroll).Top < Bounds(list).Bottom &&
            Descendants<Avatar>(members).Count() == model.Members.Count,
            "default branch manager did not place members beside the branch list");
        void CheckProgressLayout(bool wide)
        {
            var status = dialog.ProgressText;
            const string pending = "启动中（2/3），等待接入端确认";
            status.DataContext = new { HasProgress = true, ProgressText = pending, ProgressTone = "pending", ReadySummary = "" };
            try
            {
                dialog.UpdateLayout();
                var sample = new TextBlock { Text = pending, FontFamily = status.FontFamily, FontSize = status.FontSize };
                sample.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert(status.Text == pending && Equals(status.ToolTip, pending) && status.ActualWidth > 0
                    && status.TextWrapping == TextWrapping.NoWrap && status.TextTrimming == TextTrimming.CharacterEllipsis
                    && status.ActualHeight <= sample.DesiredSize.Height + 1
                    && (!wide || status.ActualWidth >= sample.DesiredSize.Width - 1)
                    && Bounds(dialog.MembersHeading).Right < Bounds(status).Left
                    && (!dialog.CloneButton.IsVisible || Bounds(status).Right < Bounds(dialog.CloneButton).Left),
                    $"branch progress must use the free header space on one line ({status.RenderSize}, text {sample.DesiredSize})");
            }
            finally { status.ClearValue(FrameworkElement.DataContextProperty); }
        }
        CheckProgressLayout(wide: true);
        var viewed = model.ViewedBranchId;
        TextBlock Status() => Descendants<TextBlock>(members).First(text => text.Name == "MemberStatus");
        var initialStatus = Status().Text;
        var previewTitle = Row(model, hub.B2).Title;
        Invoke(dialog.CreateButton);
        WaitFor(() => dialog.FormLayer.Content is BranchForm, "new branch form");
        var createForm = (BranchForm)dialog.FormLayer.Content!;
        Assert(createForm.TitleEditor.MaxLength == ConversationBranchLimits.TitleMaxLength &&
            createForm.TitleEditor.Style == dialog.FindResource("Friends.Field"), "create field lost shared style or length limit");
        Save(dialog, screenshots, "branch-new.png");
        Invoke(createForm.CancelButton);
        WaitFor(() => dialog.FormLayer.Content is null, "cancel creation");
        Assert(hub.CreateCalls.Count == 0 && model.ViewedBranchId == viewed, "cancelled form created a branch");
        var initialTitle = model.ActiveTitle;
        var unread = model.OtherUnreadCount;
        // A closed session should fit its full status in the free space alongside the name.
        foreach (var name in new[] { "小岚", "阿澈", "老周" })
        {
            hub.OpenRow(name, hub.B2, BranchNativeHistories.Resumed, null);
            hub.CloseRow(name, hub.B2, "hub_restart");
        }
        Pump(model.RefreshSessionsAsync());
        foreach (var member in model.Group.Members)
            member.UpdateHarness(member.Name switch { "阿澈" => "Antigravity", "老周" => "DeepSeek", _ => "Codex" }, null);
        Invoke(Action("BranchAction", hub.B2));
        WaitFor(() => model.PreviewBranch?.BranchId == hub.B2 && heading.Text.Contains(Row(model, hub.B2).Title, StringComparison.Ordinal)
            && Status().Text != initialStatus && Status().DataContext is BranchMemberStatusViewModel { Phase: BranchMemberPhase.Closed },
            "the member list was not updated in preview");
        Assert(model.ViewedBranchId == viewed && model.ActiveTitle == initialTitle && model.OtherUnreadCount == unread
            && dialog.SwitchButton.IsVisible && !dialog.CloneButton.IsVisible, "preview changed chat identity or exposed a live clone action");
        Save(dialog, screenshots, "branch-preview.png");
        var longStatus = Descendants<TextBlock>(members).Single(t => t.Name == "MemberStatus"
            && t.DataContext is BranchMemberStatusViewModel { Name: "老周" });
        var hovered = Descendants<Border>(members).Single(row => row.Name == "MemberRow" && row.DataContext == longStatus.DataContext);
        var highlight = Descendants<Border>(hovered).Single(b => b.Name == "MemberHighlight");
        var hoverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var previousHover = hovered.IsMouseOver;
        var initialBounds = Bounds(longStatus);
        try
        {
            hovered.SetValue(hoverKey, true);
            Drain();
            var fill = Bounds(highlight);
            var avatar = Bounds(Descendants<Avatar>(hovered).Single());
            Assert(highlight.Background == highlight.FindResource("Brush.Surface.SelectedRow") && highlight.CornerRadius.TopLeft > 0
                && fill.Top > Bounds(hovered).Top && fill.Bottom < Bounds(hovered).Bottom && fill.Left < avatar.Left
                && fill.Right > Bounds(longStatus).Right && !highlight.IsHitTestVisible && Bounds(longStatus) == initialBounds,
                "hover fill crowds the avatar or status, or changes the row layout");
            Assert(longStatus.Text == HarnessHub.Client.Localization.Loc.T("Branch.0046") && longStatus.ActualWidth > 140
                && longStatus.ActualHeight < longStatus.FontSize * 1.8 && longStatus.TextAlignment == TextAlignment.Right,
                $"long status needlessly wrapped: {longStatus.Text}, {longStatus.RenderSize}");
            Save(dialog, screenshots, "branch-hover-status.png");
        }
        finally { hovered.SetValue(hoverKey, previousHover); }

        Invoke(dialog.RenameButton);
        WaitFor(() => dialog.FormLayer.Content is BranchForm, "rename preview");
        var renameForm = (BranchForm)dialog.FormLayer.Content!;
        Assert(renameForm.ResetButton.IsVisible, "custom title must support restoring an automatic title");
        Save(dialog, screenshots, "branch-rename.png");
        renameForm.TitleEditor.Text = "分支资料检查";
        Invoke(renameForm.SubmitButton);
        WaitFor(() => dialog.FormLayer.Content is null && Row(model, hub.B2).Title == "分支资料检查", "rename preview without switching");
        Assert(model.ViewedBranchId == viewed && model.ActiveTitle == initialTitle, "rename switched the actual branch");
        Invoke(dialog.RenameButton);
        WaitFor(() => dialog.FormLayer.Content is BranchForm, "restore preview name");
        renameForm = (BranchForm)dialog.FormLayer.Content!;
        renameForm.TitleEditor.Text = previewTitle;
        Invoke(renameForm.SubmitButton);
        WaitFor(() => dialog.FormLayer.Content is null && Row(model, hub.B2).Title == previewTitle, "restore preview title");
        Invoke(dialog.SwitchButton);
        WaitFor(() => model.ViewedBranchId == hub.B2 && !dialog.SwitchButton.IsVisible, "explicit switch");
        Save(dialog, screenshots, "branch-split-viewed.png");
        Invoke(Action("BranchAction", hub.B1));
        WaitFor(() => model.PreviewBranch?.BranchId == hub.B1 && Status().Text == initialStatus, "preview initial branch");
        Invoke(dialog.SwitchButton);
        WaitFor(() => model.ViewedBranchId == hub.B1 && heading.Text == Row(model, hub.B1).Title, "return to the first branch");
        Invoke(dialog.SearchButton);
        WaitFor(() => dialog.SearchField.IsVisible, "open search");
        dialog.SearchText.Text = Row(model, hub.B2).Title;
        Drain();
        Assert(list.Items.Contains(Row(model, hub.B2)) && list.Items.Count < model.Branches.Count, "search did not filter the list");
        Save(dialog, screenshots, "branch-search.png");
        KeyDown(dialog.SearchText, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(!dialog.SearchField.IsVisible && model.ViewedBranchId == hub.B1, "Escape should only close search");
        Assert(Bounds(list).Right < Bounds(memberScroll).Left && list.ActualWidth > dialog.Card.ActualWidth * .30,
            "wide manager lost its navigation pane");
        var friend = Descendants<Border>(members).Single(b => b.Name == "MemberRow"
            && b.DataContext is BranchMemberStatusViewModel { IsClone: true });
        Assert(!Descendants<Button>(members).Any(button => button.Name == "RemoveCloneButton"
            || button.Content is HubIcon { Kind: "Trash" }), "branch row exposed a remove action");
        var menu = friend.ContextMenu!;
        menu.PlacementTarget = friend;
        menu.IsOpen = true;
        Drain();
        Assert(menu.IsOpen && menu.Items.Count > 0, "branch member context menu did not resolve its member");
        Assert(!menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header,
            HarnessHub.Client.Localization.Loc.T("Chat.MenuRemoveFromGroup"))), "branch menu exposed member removal");
        menu.IsOpen = false;
        var wide = owner.Width;
        var tall = owner.Height;
        owner.Width = 410;
        owner.Height = 428;
        Drain();
        if (list.IsVisible) Invoke(Action("BranchAction", hub.B1));
        WaitFor(() => !list.IsVisible && memberScroll.IsVisible, "narrow detail page");
        Assert(memberScroll.ViewportHeight > 0 && Bounds(memberScroll).Bottom <= dialog.ActualHeight && memberScroll.ScrollableHeight > 0,
            "narrow member list was not reachable");
        CheckProgressLayout(wide: false);
        memberScroll.ScrollToBottom();
        Drain();
        Assert(memberScroll.VerticalOffset > 0 && Bounds(Descendants<Border>(members).Last(b => b.Name == "MemberRow")).Bottom
            <= Bounds(memberScroll).Bottom + 1, "narrow member list could not scroll to the last friend");
        Save(dialog, screenshots, "branch-minimum-last-member.png");
        memberScroll.ScrollToTop();
        Invoke(dialog.BackButton);
        owner.Height = 592;
        Drain();
        var second = Action("BranchAction", hub.B2);
        var container = Descendants<Border>(dialog).Single(b => b.Name == "Row" && b.DataContext == second.DataContext);
        Assert(container.InputHitTest(new Point(20, 18)) is DependencyObject titleHit && second.IsAncestorOf(titleHit) &&
            container.InputHitTest(new Point(container.ActualWidth - 14, container.ActualHeight - 9)) is DependencyObject blankHit &&
            second.IsAncestorOf(blankHit), "title or trailing whitespace did not hit the view action");
        Assert(second.Focus(), "branch row was not focusable");
        Drain();
        KeyDown(second, Key.Enter, Keyboard.KeyDownEvent);
        WaitFor(() => model.PreviewBranch?.BranchId == hub.B2 && !list.IsVisible, "Enter previews a branch");
        Assert(model.ViewedBranchId == hub.B1, "Enter on the branch row changed the chat");
        var compactStatus = Status();
        var compactName = Descendants<TextBlock>(members).First(t => t.Name == "FriendName");
        Assert(compactStatus.Text == HarnessHub.Client.Localization.Loc.T("Branch.0046")
            && Bounds(compactStatus).Top >= Bounds(compactName).Bottom && Bounds(compactStatus).Right <= Bounds(members).Right,
            "compact status should flow beneath the name without clipping");
        Save(dialog, screenshots, "branch-compact-status.png");
        var rename = dialog.RenameButton;
        var popOut = dialog.WindowButton;
        Assert(!Descendants<Button>(list).Any(b => b.Name is "RenameButton" or "WindowButton" or "DeleteButton")
            && popOut.IsVisible && popOut.Focus() && popOut.CommandParameter == Row(model, hub.B2),
            "actions were left on rows or targeted a different branch");
        Assert(rename.Focus(), "rename is not keyboard reachable");
        Invoke(rename);
        WaitFor(() => dialog.FormLayer.Content is BranchForm, "rename form");
        var form = (BranchForm)dialog.FormLayer.Content!;
        Assert(form.TitleEditor.Text == Row(model, hub.B2).Title && form.SubmitButton.IsDefault
            && form.SubmitButton.Style == dialog.FindResource("Friends.PrimaryIcon"), "rename form layout or target mismatch");
        form.TitleEditor.Text = " ";
        Assert(!form.SubmitButton.IsEnabled, "empty name can be saved");
        KeyDown(form.TitleEditor, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(dialog.FormLayer.Content is null && dialog.IsVisible && model.ViewedBranchId == hub.B1, "Escape did not cancel rename");
        Invoke(dialog.BackButton);
        Drain();
        Invoke((Button)dialog.FindName("SelectButton"));
        WaitFor(() => model.IsSelecting, "multi-select");
        Assert(!((Button)dialog.FindName("CreateButton")).IsVisible && !Action("BranchAction", hub.B2).IsVisible &&
            Descendants<CheckBox>(dialog).Any(b => b.Name == "SelectBox" && b.IsVisible && !b.IsEnabled),
            "multi-select still offers switching or lost the current-branch fence");
        Invoke((Button)dialog.FindName("SelectAllButton"));
        WaitFor(() => model.SelectedCount == 4, "select all except current");
        owner.Width = wide;
        owner.Height = tall;
        Drain();
        Assert(Bounds(list).Right < Bounds(memberScroll).Left && model.ViewedBranchId == hub.B1 &&
            Descendants<CheckBox>(dialog).Count(box => box.Name == "SelectBox" && box.IsChecked == true) == 4,
            "returning to split view lost selected branches or switched the viewed branch");
        owner.Width = 410;
        Drain();
        Invoke(dialog.DeleteSelectedButton);
        WaitFor(() => dialog.FormLayer.Content is BranchForm, "batch confirmation");
        var deletion = (BranchForm)dialog.FormLayer.Content!;
        Assert(!deletion.TitleEditor.IsVisible && !deletion.SubmitButton.IsDefault && deletion.Description.IsVisible,
            "destructive confirmation must retain the affected sessions and must not submit on Enter");
        Invoke(deletion.CancelButton);
        WaitFor(() => dialog.FormLayer.Content is null && !model.IsBusy, "cancel batch removal");
        Assert(model.SelectedCount == 4 && hub.DeleteCalls.Count == 0, "cancelling the popup lost selection or deleted rows");
        var palette = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try
        {
            Drain();
            Save(dialog, screenshots, "branch-narrow-select-highcontrast.png");
        }
        finally { Application.Current.Resources.MergedDictionaries.Remove(palette); }
        Invoke((Button)dialog.FindName("DoneButton"));
        WaitFor(() => !model.IsSelecting && model.SelectedCount == 0, "finish multi-select");
        Assert(Action("BranchAction", hub.B2).Focus(), "branch was not reachable after multi-select");
        Drain();
        Save(dialog, screenshots, "branch-narrow-keyboard.png");
        Invoke(Action("BranchAction", hub.B2));
        hub.Unsupported.Add(hub.Membership("老周"));
        Pump(model.RefreshSessionsAsync());
        Assert(((FrameworkElement)dialog.FindName("UnsupportedBanner")).IsVisible &&
            Descendants<Button>(dialog).Any(control => control.Name == "MakePrimaryButton" && control.IsVisible) &&
            model.Branches.Any(item => item.IsActive),
            "unsupported receivers lost their warning or primary-branch actions");
        Save(dialog, screenshots, "branch-narrow-warning.png");
        hub.Unsupported.Clear();
        Pump(model.RefreshSessionsAsync());
        KeyDown(dialog, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(list.IsVisible && model.ViewedBranchId == hub.B1, "Escape did not return to the compact list");
        KeyDown(dialog, Key.Escape, Keyboard.PreviewKeyDownEvent);
        Assert(!dialog.IsOpen, "Escape did not close branch manager");
        owner.Width = wide;
        owner.Height = tall;
        Drain();
    }

    /// <summary>See-through branch window preview over a synthetic desktop (RenderTargetBitmap cannot capture DWM acrylic).</summary>
    public static void LiquidPreviewRun(string directory)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("Synthetic branch preview", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                window.Height = 820;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch preview rows");
                Drain();
                LiquidPreview.Save(branchWindow, directory, $"branches-{theme.ToString().ToLowerInvariant()}.png", theme == ThemeChoice.Dark);
                branchWindow.Close();
            }
        }
        finally
        {
            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            window.Close();
        }
    }
}
