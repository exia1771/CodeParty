using System.Collections;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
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
            CheckUnifiedExtensionMentions(composer, group, hub);
            CheckBuiltinWebArtifactsMention(composer, group, hub);
            CheckRemoteMentionPicker(composer, group, hub.ProjectId);
            CheckKeyVaultLocalShortcut(view, composer, (ChatFixture)view.DataContext, group, hub, members);
        }
        finally { window.Close(); }
        MentionPickerRefreshChecks.Run();
    }

    private static void CheckUnifiedExtensionMentions(TextBox composer, GroupViewModel group, BranchHub hub)
    {
        group.SupportsUnifiedExtensions = true;
        group.SupportsLocalExtensionMentions = true;
        var mcpId = LocalExtensionIds.ComputeId("mcp", "search-tool");
        var skillId = LocalExtensionIds.ComputeId("skill", "search-skill");
        var digestA = new string('a', 64);
        var digestB = new string('b', 64);
        var digestC = new string('c', 64);
        var references = new[]
        {
            new ExtensionReferenceViewModel("mcp", mcpId, 1, digestA, "search-tool", "合成检索工具", "Synthetic first", "Codex · #aaaaaaaa"),
            new ExtensionReferenceViewModel("mcp", mcpId, 1, digestB, "search-tool", "合成检索工具", "Synthetic second", "Claude · #bbbbbbbb"),
            new ExtensionReferenceViewModel("skill", skillId, 1, digestC, "search-skill", "合成检索工具", "Synthetic Skill", "Codex")
        };
        group.SetAvailableExtensions(references);
        composer.Text = "请使用 @合成检索工具";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Count(item => item.IsExtension) == 3,
            "MCP and Skill candidate discovery");
        var items = PickerItems(composer).Where(item => item.IsExtension).ToArray();
        Assert(items.Count(item => item.StartsMcpGroup) == 1 && items.Count(item => item.StartsSkillGroup) == 1,
            "local installed extension candidates are not independently grouped");
        Assert(items.Where(item => item.IsMcp).All(item => item.DuplicateExtensionName)
            && items.Where(item => item.IsMcp).Select(item => item.Subtitle).Distinct().Count() == 2,
            "same-(kind, extension_id) differing-digest MCP definitions were merged or not disambiguated");

        void Pick(Guid id, string digest)
        {
            var stateProperty = (DependencyProperty)typeof(MentionPicker).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var state = composer.GetValue(stateProperty)!;
            var list = (ListBox)state.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
            list.SelectedItem = PickerItems(composer).Single(item => item.Extension?.Id == id && item.Extension.DefinitionVersion == digest);
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
        }

        Pick(mcpId, digestB);
        Assert(group.ExtensionReferences.Count == 1 && group.ExtensionReferences[0].Id == mcpId && group.ExtensionReferences[0].DefinitionVersion == digestB
            && !composer.Text.Contains('@'), "MCP choice did not become the exact structured chip");
        composer.Text = "请使用 @合成检索工具";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(item => item.Extension?.Id == skillId),
            "Skill candidate rediscovery");
        Pick(skillId, digestC);
        Assert(group.ExtensionReferences.Count == 2 && group.ExtensionReferences.Any(item => item.Id == skillId)
            && !composer.Text.Contains('@'), "Skill choice did not become the exact structured chip");
        var previous = hub.Sends.Count;
        group.Draft = "使用选中的两个合成扩展完成测试。";
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == previous + 1, "structured extension send");
        var sent = hub.Sends.Last();
        Assert(sent.ExtensionMentions is { Count: 2 } && sent.ExtensionMentions.Any(item => item.Id == mcpId && item.Version == 1 && item.DefinitionVersion == digestB)
            && sent.ExtensionMentions.Any(item => item.Id == skillId && item.Kind == "skill" && item.Version == 1 && item.DefinitionVersion == digestC)
            && (sent.Mentions?.Count ?? 0) == 0 && !sent.Body.Contains('@'),
            "extension chips were not sent with exact IDs/digests or accidentally mentioned a friend");
        Assert(group.ExtensionReferences.Count == 0, "sent extension chips were not cleared");

        group.SetAvailableExtensions([references[2]]);
        composer.Text = "@合成检索工具";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(item => item.Extension?.Id == skillId),
            "updated installed extension directory");
        Assert(PickerItems(composer).All(item => !item.IsMcp), "removed MCP still appeared in @ picker");
        Pick(skillId, digestC);
        var retainedDraft = "保留这条尚未发送的消息。";
        group.Draft = retainedDraft;
        var sendsBeforeBlocked = hub.Sends.Count;
        group.SetAvailableExtensions([]);
        Assert(group.ExtensionReferences.Count == 1 && group.ExtensionReferences[0].Id == skillId
            && !string.IsNullOrWhiteSpace(group.Composer.Notice),
            "a removed directory entry silently discarded the selected chip or omitted its notice");
        group.SendCommand.Execute(null);
        Drain();
        Assert(hub.Sends.Count == sendsBeforeBlocked && group.Draft == retainedDraft && group.ExtensionReferences.Count == 1,
            "an invalidated extension chip was sent or its draft was lost");

        var digestD = new string('d', 64);
        var updatedSkill = new ExtensionReferenceViewModel("skill", skillId, 1, digestD,
            "search-skill", references[2].DisplayName, "Synthetic updated Skill", "Codex");
        group.SetAvailableExtensions([updatedSkill]);
        Assert(group.ExtensionReferences[0].DefinitionVersion == digestC && !string.IsNullOrWhiteSpace(group.Composer.Notice),
            "directory refresh silently replaced an explicit digest reference");
        group.RemoveExtensionReference(group.ExtensionReferences[0]);
        composer.Text = "请使用 @合成检索工具";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(item => item.Extension?.DefinitionVersion == digestD),
            "updated Skill candidate");
        Pick(skillId, digestD);
        Assert(group.ExtensionReferences.Count == 1 && group.ExtensionReferences[0].DefinitionVersion == digestD
            && string.IsNullOrWhiteSpace(group.Composer.Notice), "reselecting a new extension digest did not resolve the stale chip");

        group.SupportsLocalExtensionMentions = false;
        group.SupportsUnifiedExtensions = false;
        group.SetAvailableExtensions(references);
        group.Draft = retainedDraft;
        group.SendCommand.Execute(null);
        Drain();
        Assert(group.AvailableExtensions.Count == 0 && group.ExtensionReferences.Count == 1
            && hub.Sends.Count == sendsBeforeBlocked && group.Draft == retainedDraft
            && !string.IsNullOrWhiteSpace(group.Composer.Notice),
            "switching to a legacy Hub exposed extensions or lost/sent an explicitly selected chip");
        group.RemoveExtensionReference(group.ExtensionReferences[0]);
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == sendsBeforeBlocked + 1, "ordinary send after removing unsupported extension chip");
        Assert((hub.Sends.Last().ExtensionMentions?.Count ?? 0) == 0, "an ordinary send contained a legacy-incompatible extension field");
        composer.Clear();
        Drain();
        Console.WriteLine("PASS: real @ picker local MCP/Skill groups, digest disambiguation, exact sends, stale chip recovery and legacy Hub draft preservation");
    }

    private static void CheckBuiltinWebArtifactsMention(TextBox composer, GroupViewModel group, BranchHub hub)
    {
        group.SupportsBuiltinExtensionMentions = true;
        group.SupportsLocalExtensionMentions = false;
        group.SupportsUnifiedExtensions = false;
        group.SetAvailableExtensions([]);
        group.ExtensionReferences.Clear();
        composer.Clear();
        Drain();

        // 1) Built-in capability appears even with zero Receiver MCP/Skill installed and when LocalExtensionMentions is off.
        composer.Text = "@HTML";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).Any(item => item.IsBuiltin && item.Extension!.Id == BuiltinExtensions.WebArtifactsId),
            "built-in web-artifacts candidate discovery with @HTML");
        var builtinItem = PickerItems(composer).Single(item => item.IsBuiltin);
        Assert(builtinItem.StartsBuiltinGroup && builtinItem.Extension!.ExtensionId == BuiltinExtensions.WebArtifactsExtensionId,
            "built-in web-artifacts candidate metadata mismatch");

        void PickMatch(Func<MentionCandidate, bool> predicate)
        {
            var stateProperty = (DependencyProperty)typeof(MentionPicker).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var state = composer.GetValue(stateProperty)!;
            var list = (ListBox)state.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
            list.SelectedItem = PickerItems(composer).Single(predicate);
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
        }

        // 2) Picking built-in web-artifacts with action text sends exact built-in identity and empty mentions.
        composer.Text = "把 ./site 发布为 HTML 文件预览 @web";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(item => item.IsBuiltin),
            "built-in web-artifacts candidate discovery with @web");
        PickMatch(item => item.IsBuiltin);
        Assert(group.ExtensionReferences.Count == 1
            && group.ExtensionReferences[0].IsBuiltin
            && group.ExtensionReferences[0].Id == BuiltinExtensions.WebArtifactsId
            && group.ExtensionReferences[0].ExtensionId == BuiltinExtensions.WebArtifactsExtensionId
            && !composer.Text.Contains('@'),
            "picking built-in web-artifacts did not create structured chip or strip @web");
        var previousSends = hub.Sends.Count;
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == previousSends + 1, "send built-in web-artifacts action");
        var sentAction = hub.Sends.Last();
        Assert(sentAction.Body == "把 ./site 发布为 HTML 文件预览"
            && sentAction.ExtensionMentions is [{ Kind: BuiltinExtensions.Kind, Version: BuiltinExtensions.WebArtifactsVersion }]
            && sentAction.ExtensionMentions[0].Id == BuiltinExtensions.WebArtifactsId
            && sentAction.ExtensionMentions[0].DefinitionVersion == BuiltinExtensions.WebArtifactsDefinitionVersion
            && sentAction.SteerActiveTurn is null
            && (sentAction.Mentions?.Count ?? 0) == 0,
            "built-in action message payload mismatch");

        // 3) Same-name local installed Skill coexists in a separate Skill group and retains its own Skill identity.
        group.SupportsUnifiedExtensions = true;
        group.SupportsLocalExtensionMentions = true;
        var sameNameSkillId = LocalExtensionIds.ComputeId("skill", "custom-html-skill");
        var sameNameSkill = new ExtensionReferenceViewModel("skill", sameNameSkillId, 1, new string('e', 64),
            "custom-html-skill", "HTML 草稿与文件预览", "Local custom skill", "Codex");
        group.SetAvailableExtensions([sameNameSkill]);
        composer.Text = "先看看 @HTML";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).Any(item => item.IsBuiltin)
            && PickerItems(composer).Any(item => item.IsSkill && item.Extension!.Id == sameNameSkillId),
            "coexisting built-in and same-named local Skill");
        var pickerRows = PickerItems(composer);
        Assert(pickerRows.Count(item => item.StartsBuiltinGroup) == 1 && pickerRows.Count(item => item.StartsSkillGroup) == 1,
            "built-in and same-named local Skill did not occupy independent groups");

        // Pick built-in without action text -> sends non-action body + built-in chip cleanly.
        PickMatch(item => item.IsBuiltin);
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == previousSends + 2, "send built-in without action text");
        var sentNoAction = hub.Sends.Last();
        Assert(sentNoAction.Body == "先看看"
            && sentNoAction.ExtensionMentions is [{ Kind: BuiltinExtensions.Kind }]
            && sentNoAction.ExtensionMentions[0].Id == BuiltinExtensions.WebArtifactsId,
            "built-in mention-only message mismatch");

        // Pick same-named local Skill -> preserves local Skill identity, not built-in.
        composer.Text = "用本地技能处理 @HTML";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).Any(item => item.IsSkill && item.Extension!.Id == sameNameSkillId),
            "same-named local Skill rediscovery");
        PickMatch(item => item.IsSkill && item.Extension!.Id == sameNameSkillId);
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == previousSends + 3, "send same-named local Skill");
        var sentLocalSkill = hub.Sends.Last();
        Assert(sentLocalSkill.Body == "用本地技能处理"
            && sentLocalSkill.ExtensionMentions is [{ Kind: "skill", Version: 1 }]
            && sentLocalSkill.ExtensionMentions[0].Id == sameNameSkillId,
            "same-named local Skill did not preserve its own skill identity");

        // 4) Older Hub without builtin_extension_mentions refreshes an already-open picker immediately, hides built-in candidate, blocks sending stale built-in chip, and preserves draft.
        composer.Text = "@HTML";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).Any(item => item.IsBuiltin)
            && PickerItems(composer).Any(item => item.IsSkill && item.Extension!.Id == sameNameSkillId),
            "re-open built-in and same-name local Skill before downgrade");
        group.SupportsBuiltinExtensionMentions = false;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).All(item => !item.IsBuiltin)
            && PickerItems(composer).Any(item => item.IsSkill && item.Extension!.Id == sameNameSkillId),
            "open picker refreshes immediately on capability downgrade while preserving local Skill");
        group.SupportsBuiltinExtensionMentions = true;
        WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Any(item => item.IsBuiltin),
            "open picker restores built-in candidate when capability is restored");
        PickMatch(item => item.IsBuiltin);
        group.Draft = "旧 Hub 保留正文";
        group.SupportsBuiltinExtensionMentions = false;
        var sendsBeforeBlock = hub.Sends.Count;
        Assert(!string.IsNullOrWhiteSpace(group.Composer.Notice), "unsupported built-in chip did not raise warning");
        group.SendCommand.Execute(null);
        Drain();
        Assert(hub.Sends.Count == sendsBeforeBlock && group.Draft == "旧 Hub 保留正文" && group.ExtensionReferences.Count == 1,
            "unsupported built-in chip was sent or lost draft on older Hub");
        composer.Text = "@HTML";
        composer.CaretIndex = composer.Text.Length;
        WaitFor(() => MentionPicker.GetIsOpen(composer)
            && PickerItems(composer).All(item => !item.IsBuiltin)
            && PickerItems(composer).Any(item => item.IsSkill && item.Extension!.Id == sameNameSkillId),
            "older Hub still shows local Skill while hiding built-in capability");
        group.RemoveExtensionReference(group.ExtensionReferences[0]);
        group.Draft = "旧 Hub 纯正文发送";
        group.SendCommand.Execute(null);
        WaitFor(() => hub.Sends.Count == sendsBeforeBlock + 1, "ordinary send after removing unsupported built-in chip");
        Assert((hub.Sends.Last().ExtensionMentions?.Count ?? 0) == 0, "ordinary send retained built-in chip");

        group.SupportsBuiltinExtensionMentions = false;
        group.SupportsLocalExtensionMentions = false;
        group.SupportsUnifiedExtensions = false;
        group.SetAvailableExtensions([]);
        composer.Clear();
        Drain();
        Console.WriteLine("PASS: real @ picker built-in web-artifacts selection, same-name local Skill separation, non-action send and older Hub downgrade");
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

    private static void CheckKeyVaultLocalShortcut(
        ChatView view,
        TextBox composer,
        ChatFixture host,
        GroupViewModel group,
        BranchHub hub,
        CountingMentionMembers members)
    {
        var canOpenWebsite = true;
        var openedCalls = new List<(string? Origin, string? Label)>();
        host.CanOpenWebsiteSettingsOverride = () => canOpenWebsite;
        host.OnOpenWebsiteSettings = (origin, label) => openedCalls.Add((origin, label));

        var remoteFixture = new RemoteMentionFixture();
        var gateway = new ServiceGateway(null!, null!, null!, null!, remoteFixture);
        var workspace = new ConversationWorkspaceViewModel(gateway, hub.ProjectId);
        group.SetWorkspaceSessions(workspace);
        var report = new ReceiverWorkspaceReport
        {
            Generation = 2,
            RequestId = Guid.NewGuid(),
            State = "ready",
            ActualPath = "/srv/keyvault-workspace",
            PathKind = "linux",
            HostName = "synthetic-remote-receiver"
        };
        workspace.ApplyMembers([new MemberView
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Name = "key_friend",
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            Workspace = new ReceiverWorkspaceView
            {
                Generation = report.Generation,
                RequestId = report.RequestId,
                State = "ready",
                HistoryAfterEventSeq = 0,
                Applied = report
            },
            Receiver = new ReceiverStatusView
            {
                ReceiverInstanceId = Guid.NewGuid(),
                Status = "live",
                Session = "ready",
                Activity = "idle",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Capabilities = new Dictionary<string, ReceiverCapability>
                {
                    [ReceiverCapabilityKeys.WorkspaceResources] = new() { State = "supported" }
                }
            }
        }]);
        Drain();

        var attachmentPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"kv-shortcut-{Guid.NewGuid():N}.txt");
        System.IO.File.WriteAllText(attachmentPath, "synthetic attachment");
        try
        {
            var sendButton = (Button)view.FindName("SendButton")!;
            var noticeBlock = (TextBlock)view.FindName("ComposerNotice")!;
            var stateProperty = (DependencyProperty)typeof(MentionPicker)
                .GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

            // Stage one attachment to prove shortcut confirmation & blocked-send retain attachments.
            group.Composer.AddFiles([attachmentPath]);
            WaitFor(() => group.Composer.Items.Count == 1 && group.Composer.IsSendable && group.Composer.HasReady,
                "staged attachment ready");

            // 1) Namespace isolation + mouse click confirmation preserves remaining draft and attachment without remote calls.
            remoteFixture.BrowseCount = 0;
            var sendsBefore = hub.Sends.Count;
            composer.Focus();
            composer.Text = "请查收 @key_vault.GitHub 并确认";
            composer.CaretIndex = "请查收 @key_vault.GitHub".Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer)
                && PickerItems(composer).Count == 1
                && PickerItems(composer)[0].IsKeyVaultShortcut
                && PickerItems(composer)[0].KeyVaultShortcutLabel == "GitHub",
                "@key_vault.GitHub independent local candidate");
            Thread.Sleep(220);
            Drain();
            Assert(remoteFixture.BrowseCount == 0
                && !MentionText.Find(composer.Text, MentionText.NamesOf(members), fallback: false).Any(),
                $"@key_vault shortcut must not query remote resources or highlight as friend mention; browse={remoteFixture.BrowseCount}");

            var pickerState = composer.GetValue(stateProperty)!;
            var pickerList = (ListBox)pickerState.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pickerState)!;
            WaitFor(() => pickerList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem,
                "rendered @key_vault candidate container");
            var listItem = (ListBoxItem)pickerList.ItemContainerGenerator.ContainerFromIndex(0);
            listItem.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseUpEvent,
                Source = listItem
            });
            Drain();

            Assert(!MentionPicker.GetIsOpen(composer)
                && openedCalls.Count == 1 && openedCalls[0] == (null, "GitHub")
                && composer.Text == "请查收 并确认"
                && group.Draft == "请查收 并确认"
                && group.Composer.Items.Count == 1
                && hub.Sends.Count == sendsBefore,
                $"mouse-picking @key_vault.GitHub failed; opened={openedCalls.Count}, draft='{group.Draft}', items={group.Composer.Items.Count}, sends={hub.Sends.Count}");

            // 2) Keyboard confirmation (Enter & Tab) for @key_vault and quoted @"key_vault.Work Account".
            composer.Text = "@key_vault";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Single().KeyVaultShortcutLabel is null,
                "@key_vault without label candidate");
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(!MentionPicker.GetIsOpen(composer) && openedCalls.Count == 2 && openedCalls[1] == (null, null)
                && composer.Text == string.Empty && hub.Sends.Count == sendsBefore,
                $"Enter on @key_vault failed; draft='{composer.Text}'");

            composer.Text = "@\"key_vault.Work Account";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Single().KeyVaultShortcutLabel == "Work Account",
                "quoted @\"key_vault.Work Account candidate");
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(openedCalls.Count == 3 && openedCalls[2] == (null, "Work Account") && composer.Text == string.Empty,
                "Tab confirmation on quoted @key_vault label failed");

            // 3) Unhandled @key_vault command blocks Send, displays notice, retains draft + attachment, and clears once confirmed.
            composer.Text = "附件请看 @key_vault.Portal-Port";
            composer.CaretIndex = 0;
            Drain();
            var sendPeer = UIElementAutomationPeer.CreatePeerForElement(sendButton) ?? new ButtonAutomationPeer(sendButton);
            ((IInvokeProvider)sendPeer.GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(hub.Sends.Count == sendsBefore
                && group.Draft == "附件请看 @key_vault.Portal-Port"
                && group.Composer.Items.Count == 1
                && !string.IsNullOrWhiteSpace(group.Composer.Notice)
                && noticeBlock.Visibility == Visibility.Visible,
                "sending with unhandled @key_vault command must block send, keep draft/attachment, and show ComposerNotice");

            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => MentionPicker.GetIsOpen(composer) && PickerItems(composer).Single().KeyVaultShortcutLabel == "Portal-Port",
                "@key_vault.Portal-Port candidate before Enter confirmation");
            composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(openedCalls.Count == 4 && openedCalls[3] == (null, "Portal-Port")
                && group.Draft == "附件请看 "
                && string.IsNullOrWhiteSpace(group.Composer.Notice)
                && group.Composer.Items.Count == 1,
                $"confirming @key_vault.Portal-Port did not consume token or clear notice; draft='{group.Draft}', notice='{group.Composer.Notice}'");
            Assert(remoteFixture.BrowseCount == 0,
                $"expected zero remote queries throughout @key_vault namespace checks, got {remoteFixture.BrowseCount}");

            // Sending remaining text after consuming @key_vault token succeeds cleanly without @key_vault.
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == sendsBefore + 1, "send remaining draft after shortcut consumption");
            var cleanSent = hub.Sends.Last();
            Assert(cleanSent.Body == "附件请看" && !cleanSent.Body.Contains("key_vault", StringComparison.OrdinalIgnoreCase)
                && (cleanSent.Mentions?.Count ?? 0) == 0,
                $"unexpected message body or mentions after consuming shortcut: '{cleanSent.Body}'");

            // 4) Unsupported capability closes popup without remote lookup AND still blocks sending raw @key_vault text.
            canOpenWebsite = false;
            composer.Text = "@key_vault.A";
            composer.CaretIndex = composer.Text.Length;
            Drain();
            Thread.Sleep(220);
            Drain();
            Assert(!MentionPicker.GetIsOpen(composer) && remoteFixture.BrowseCount == 0,
                "unsupported Key Vault website capability must not open @key_vault popup or fire remote queries");
            group.SendCommand.Execute(null);
            Drain();
            Assert(hub.Sends.Count == sendsBefore + 1 && !string.IsNullOrWhiteSpace(group.Composer.Notice),
                "unhandled @key_vault text must still block send even when Key Vault capability is off");
            composer.Text = "user@key_vault.com 普通邮件说明";
            composer.CaretIndex = composer.Text.Length;
            Drain();
            Assert(string.IsNullOrWhiteSpace(group.Composer.Notice) && !MentionPicker.GetIsOpen(composer),
                "replacing unhandled @key_vault with ordinary email must clear warning and not open picker");
            group.SendCommand.Execute(null);
            WaitFor(() => hub.Sends.Count == sendsBefore + 2, "ordinary email containing @key_vault.com must send");

            // 5) Ordinary @file containing key_vault_ prefix still behaves as a file mention, not blocked shortcut.
            composer.Text = "@key_vault_config";
            composer.CaretIndex = composer.Text.Length;
            WaitFor(() => remoteFixture.BrowseCount > 0,
                "ordinary @key_vault_config file query must still use normal remote lookup");
            composer.Clear();
            Drain();
            Console.WriteLine("PASS: @key_vault local shortcut mouse/keyboard confirmation, token consumption, draft/attachment retention, zero remote lookup and send guard");
        }
        finally
        {
            workspace.CloseRemoteResources();
            try { System.IO.File.Delete(attachmentPath); } catch { }
        }
    }

    private sealed class RemoteMentionFixture : IReceiverResourceService
    {
        public int BrowseCount { get; set; }
        public ReceiverResourceQuery? LastQuery { get; private set; }

        public Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default)
        {
            BrowseCount++;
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
