using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class LocalizationChecks
{
    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex PlaceholderIndexRegex = new(@"\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}", RegexOptions.Compiled);

    public static void Run(string? screenshots = null)
    {
        var originalChoice = AppLocalization.Current.Choice;
        try
        {
            CheckCatalogIntegrity();
            CheckSystemDefaultDetection();
            CheckWeakSubscriptionReclamation();
            CheckCachedSingletonsAndFiltersSwitchLive();
            CheckCrossEndMismatchedLanguage();
            CheckPersistenceAcrossRestart();
            CheckLiveSwitchingAndLayout(screenshots);
        }
        finally
        {
            AppLocalization.Current.SetSystemCultureForTesting(null);
            AppLocalization.Current.Apply(originalChoice);
        }
    }

    private static void CheckCatalogIntegrity()
    {
        var zh = AppLocalization.ZhCatalog;
        var en = AppLocalization.EnCatalog;
        Assert(zh.Count >= 3900, $"expected >= 3900 zh catalog entries, got {zh.Count}");
        Assert(zh.Count == en.Count, $"zh/en catalog count mismatch: zh={zh.Count}, en={en.Count}");
        foreach (var (key, zhVal) in zh)
        {
            Assert(en.TryGetValue(key, out var enVal), $"missing en key: {key}");
            Assert(!string.IsNullOrEmpty(zhVal) && !string.IsNullOrEmpty(enVal), $"empty value for key: {key}");
            if (key != "Language.ZhCn")
            {
                Assert(!CjkRegex.IsMatch(enVal!), $"unexpected CJK character in en-US value for {key}: {enVal}");
            }

            var zhIndices = PlaceholderIndexRegex.Matches(zhVal).Select(m => m.Groups[1].Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var enIndices = PlaceholderIndexRegex.Matches(enVal!).Select(m => m.Groups[1].Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert(zhIndices.SequenceEqual(enIndices),
                $"placeholder index mismatch for {key}: zh=[{string.Join(",", zhIndices)}] en=[{string.Join(",", enIndices)}]");
        }
    }

    private static void CheckSystemDefaultDetection()
    {
        foreach (var zhCulture in new[] { "zh-CN", "zh-Hans", "zh-TW", "zh-HK" })
        {
            AppLocalization.Current.SetSystemCultureForTesting(CultureInfo.GetCultureInfo(zhCulture));
            AppLocalization.Current.Apply(LanguageChoice.System);
            Assert(!AppLocalization.Current.IsEnglish && AppLocalization.Current.Culture.Name == "zh-CN",
                $"system culture {zhCulture} should resolve to zh-CN");
        }

        foreach (var nonZh in new[] { "en-US", "en-GB", "ja-JP", "fr-FR", "de-DE" })
        {
            var osCulture = CultureInfo.GetCultureInfo(nonZh);
            AppLocalization.Current.SetSystemCultureForTesting(osCulture);
            // Simulate a non-zh/non-en OS thread where Apply(System) is called when choice & effective already match.
            Thread.CurrentThread.CurrentUICulture = osCulture;
            CultureInfo.DefaultThreadCurrentUICulture = osCulture;
            Thread.CurrentThread.CurrentCulture = osCulture;
            CultureInfo.DefaultThreadCurrentCulture = osCulture;
            AppLocalization.Current.Apply(LanguageChoice.System);
            Assert(AppLocalization.Current.IsEnglish && AppLocalization.Current.Culture.Name == "en-US",
                $"system culture {nonZh} should resolve to en-US");
            Assert(Thread.CurrentThread.CurrentUICulture.Name == "en-US"
                && CultureInfo.DefaultThreadCurrentUICulture?.Name == "en-US"
                && Thread.CurrentThread.CurrentCulture.Name == "en-US"
                && CultureInfo.DefaultThreadCurrentCulture?.Name == "en-US",
                $"Apply(System) on {nonZh} left thread/default culture unsynchronized: UI={Thread.CurrentThread.CurrentUICulture.Name}, Cur={Thread.CurrentThread.CurrentCulture.Name}");
        }

        AppLocalization.Current.SetSystemCultureForTesting(null);
    }

    private static void CheckWeakSubscriptionReclamation()
    {
        var baseline = AppLocalization.Current.WeakSubscriberCount;
        var refs = CreateEphemeralLanguageSubscribers();
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert(refs.All(r => !r.IsAlive),
            $"language subscribers leaked via AppLocalization weak table (alive={refs.Count(r => r.IsAlive)}/{refs.Length})");

        // Switching language prunes dead entries cleanly without throwing.
        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        Assert(AppLocalization.Current.WeakSubscriberCount <= baseline,
            $"dead weak subscribers were not pruned (before={baseline}, after={AppLocalization.Current.WeakSubscriberCount})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateEphemeralLanguageSubscribers()
    {
        var settings = new SettingsViewModel();
        var member = new MemberViewModel("Temp", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-i18n-gc-" + Guid.NewGuid().ToString("N"));
        var vm = CreateSyntheticModel(tempDir);
        var nav = vm.AllSettings.Nav;
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        return [new WeakReference(settings), new WeakReference(member), new WeakReference(nav)];
    }

    private static void CheckCrossEndMismatchedLanguage()
    {
        var now = DateTimeOffset.UtcNow;

        // Direction 1: Hub = English, Receiver wire payload = Chinese
        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        var zhLiveWaiting = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "live-0123456789abcdef0123456789abcdef01234567",
            Kind = ReceiverWorkItemKinds.Tool,
            Title = "等待模型输出",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(zhLiveWaiting.Title == "Waiting for model output", $"expected English LiveActivity waiting title, got '{zhLiveWaiting.Title}'");

        var zhLiveThought = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "live-fedcba9876543210fedcba9876543210fedcba98",
            Kind = ReceiverWorkItemKinds.Thought,
            Title = "模型思考",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(zhLiveThought.Title == "Model thinking", $"expected English LiveActivity thought title, got '{zhLiveThought.Title}'");

        var customWorkTitle = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "live-1111111111111111111111111111111111111111",
            Kind = ReceiverWorkItemKinds.Tool,
            Title = "运行自定义构建脚本",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(customWorkTitle.Title == "运行自定义构建脚本", "custom harness work title must stay verbatim");

        var zhOpOpt = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "operation",
            Scope = "operation",
            Label = "批准本次操作",
            Description = "允许接收端在处理本条请求时批准后续命令；处理结束、取消、撤销或授权到期即失效，不跨消息或会话。每个命令仍由 Hub 检查授权。",
            Fingerprint = new string('a', 64)
        }, () => { }, () => true);
        Assert(zhOpOpt.OptionId == "operation" && zhOpOpt.Label == "Approve for this turn" && zhOpOpt.Description.Contains("never spans messages or sessions", StringComparison.Ordinal),
            $"Hub EN + Receiver ZH operation option mismatch: label='{zhOpOpt.Label}', desc='{zhOpOpt.Description}'");

        var zhSessionDefault = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "本会话内记住批准",
            Description = "仅此原生会话缓存的同类请求，由 Codex 判断匹配范围；不是允许所有操作。新开会话或接收端重启会重置原生上下文，聊天历史保留。",
            Fingerprint = new string('b', 64)
        }, () => { }, () => true);
        Assert(zhSessionDefault.OptionId == "native-session" && zhSessionDefault.Label == "Remember in this session"
            && zhSessionDefault.Description.Contains("Codex determines the match scope", StringComparison.Ordinal),
            $"Hub EN + Receiver ZH native_session default mismatch: label='{zhSessionDefault.Label}', desc='{zhSessionDefault.Description}'");

        var customSessionScope = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "本会话内记住批准",
            Description = "Allow git status in D:\\repo",
            Fingerprint = new string('c', 64)
        }, () => { }, () => true);
        Assert(customSessionScope.Label == "Remember in this session" && customSessionScope.Description == "Allow git status in D:\\repo",
            "custom harness sessionScope rule must be preserved verbatim");

        var projectId = Guid.NewGuid();
        var defaultBranch = new ConversationBranchItemViewModel(new ConversationBranchView
        {
            BranchId = Guid.NewGuid(),
            ProjectId = projectId,
            Ordinal = 2,
            Title = "会话 2",
            TitleIsCustom = false,
            IsActive = false,
            MessageCount = 0,
            CreatedAt = now,
            LastActiveAt = now,
            Version = 1
        });
        var customBranch = new ConversationBranchItemViewModel(new ConversationBranchView
        {
            BranchId = Guid.NewGuid(),
            ProjectId = projectId,
            Ordinal = 3,
            Title = "设计评审",
            TitleIsCustom = true,
            IsActive = false,
            MessageCount = 0,
            CreatedAt = now,
            LastActiveAt = now,
            Version = 1
        });
        var autoTitleBranch = new ConversationBranchItemViewModel(new ConversationBranchView
        {
            BranchId = Guid.NewGuid(),
            ProjectId = projectId,
            Ordinal = 4,
            Title = "修复构建问题",
            TitleIsCustom = false,
            IsActive = false,
            MessageCount = 2,
            CreatedAt = now,
            LastActiveAt = now,
            Version = 2
        });
        Assert(defaultBranch.Title == "Chat 2" && customBranch.Title == "设计评审" && autoTitleBranch.Title == "修复构建问题",
            $"English branch title rendering mismatch: default='{defaultBranch.Title}', custom='{customBranch.Title}', auto='{autoTitleBranch.Title}'");

        // Direction 2: Hub = Chinese, Receiver wire payload = English (and verify live switch on existing objects!)
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        Assert(zhLiveWaiting.Title == "等待模型输出" && zhOpOpt.Label == "批准本次操作" && defaultBranch.Title == "会话 2" && autoTitleBranch.Title == "修复构建问题",
            "switching Hub back to Chinese did not live-update cross-end models");

        var enLivePrep = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "live-2222222222222222222222222222222222222222",
            Kind = ReceiverWorkItemKinds.Tool,
            Title = "Preparing tool call",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(enLivePrep.Title == "生成工具调用", $"expected Chinese LiveActivity tool_preparation title, got '{enLivePrep.Title}'");

        var enOpOpt = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "operation",
            Scope = "operation",
            Label = "Approve for this turn",
            Description = "Allow the receiver to approve subsequent commands while handling this request; ends when done, cancelled, revoked, or expired, and never spans messages or sessions. Hub still authorizes each command.",
            Fingerprint = new string('d', 64)
        }, () => { }, () => true);
        Assert(enOpOpt.OptionId == "operation" && enOpOpt.Label == "批准本次操作" && enOpOpt.Description.Contains("不跨消息或会话", StringComparison.Ordinal),
            $"Hub ZH + Receiver EN operation option mismatch: label='{enOpOpt.Label}', desc='{enOpOpt.Description}'");

        var enSessionDefault = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "Remember in this session",
            Description = "Cached only for matching requests in this native session (Claude Code determines the match scope; does not allow all actions). Starting a new session or restarting the receiver resets native context while preserving chat history.",
            Fingerprint = new string('e', 64)
        }, () => { }, () => true);
        Assert(enSessionDefault.Label == "本会话内记住批准" && enSessionDefault.Description.Contains("由 Claude Code 判断匹配范围", StringComparison.Ordinal),
            $"Hub ZH + Receiver EN native_session default mismatch: label='{enSessionDefault.Label}', desc='{enSessionDefault.Description}'");

        // Phase 2 structured metadata + dynamic LanguageProvider + live switch checks
        CheckPhase2StructuredMetadataAndLanguageProvider(now, projectId);
    }

    private static void CheckPhase2StructuredMetadataAndLanguageProvider(DateTimeOffset now, Guid projectId)
    {
        // 1. Dynamic LanguageProvider on ServerConnection.Options tracks live language switches with zero reconnect
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        var endpoint = new HarnessHub.Client.Data.Connection.ServerEndpoint("http://127.0.0.1:5617", "hh_desktop_token");
        var options = HarnessHub.Client.Data.Connection.ServerConnection.Options(endpoint, Guid.NewGuid());
        Assert(options.Language == "zh-CN" && options.LanguageProvider is not null && options.LanguageProvider() == "zh-CN",
            $"ServerConnection.Options expected zh-CN provider, got lang='{options.Language}', provider='{options.LanguageProvider?.Invoke()}'");
        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        Assert(options.LanguageProvider!() == "en-US",
            $"ServerConnection.Options dynamic LanguageProvider did not track live switch to en-US: '{options.LanguageProvider()}'");

        // 2. ReceiverWorkItem structured SystemLabel + SystemDetail + unknown forward-compat fallback
        var structuredWork = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "work-structured-1",
            Kind = ReceiverWorkItemKinds.Tool,
            Title = "等待模型输出",
            SystemLabel = ReceiverWorkSystemLabels.ToolPreparation,
            SystemDetail = "2",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(structuredWork.Title == "Preparing tool call · 2",
            $"expected structured SystemLabel English title, got '{structuredWork.Title}'");
        var unknownSystemWork = new WorkItemViewModel(new ReceiverWorkItem
        {
            Id = "work-structured-unknown",
            Kind = ReceiverWorkItemKinds.Tool,
            Title = "Custom Future Step",
            SystemLabel = "future_unknown_key",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now
        }, now, true, now);
        Assert(unknownSystemWork.Title == "Custom Future Step",
            $"unknown SystemLabel must preserve wire title, got '{unknownSystemWork.Title}'");

        // 3. InteractionCardViewModel: TitleHarness + ApprovalBody + custom description preservation + DangerText stability
        var cardId = Guid.NewGuid();
        var msgId = Guid.NewGuid();
        var approvalCard = new InteractionCardViewModel(cardId, msgId, null, "fallback", now, (_, _) => Task.CompletedTask);
        approvalCard.Apply(new InteractionView
        {
            InteractionId = cardId,
            ProjectId = projectId,
            MessageId = msgId,
            RequesterAgentId = Guid.NewGuid(),
            RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.ToolApproval,
            Title = "Codex 工具审批",
            Body = "后台子代理正在请求工具审批。此请求按当前原生会话处理，不继承主回合的操作授权。\n\nRun cleanup script\n\n仅批准这次原生操作；原生端未提供已验证的会话范围选项。",
            Options = [],
            AllowText = false,
            Action = new InteractionAction
            {
                Tool = "command",
                Summary = "rm -rf ./tmp-build",
                Scope = "workspace",
                Fingerprint = new string('f', 64),
                TitleHarness = "Codex",
                ApprovalBody = new InteractionApprovalBodyMetadata
                {
                    IsBackgroundSubagent = true,
                    ForcePrompt = false,
                    MissingDescription = false,
                    ApprovalMode = "once_only",
                    HarnessName = "Codex"
                }
            },
            ApprovalOptions =
            [
                new InteractionApprovalOption
                {
                    OptionId = "native-session",
                    Scope = "native_session",
                    Label = "本会话内记住批准",
                    Description = "旧版占位说明",
                    DescriptionKey = "claude_exact_bash",
                    DescriptionDetail = "git status",
                    Fingerprint = new string('a', 64)
                }
            ],
            State = InteractionStates.Answered,
            Version = 2,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10),
            Response = new InteractionResponseView
            {
                Decision = InteractionDecisions.Approve,
                ApprovalOptionId = "native-session",
                OptionIds = [],
                AnsweredBy = "local_user",
                AnsweredAt = now
            },
            DeliveryState = InteractionDeliveryStates.Applied
        });
        Assert(approvalCard.Title == "Codex tool approval", $"expected English tool approval title, got '{approvalCard.Title}'");
        Assert(approvalCard.Body is not null
            && approvalCard.Body.Contains("A background subagent requested tool approval.", StringComparison.Ordinal)
            && approvalCard.Body.Contains("Run cleanup script", StringComparison.Ordinal)
            && approvalCard.Body.Contains("Approve this native operation once", StringComparison.Ordinal),
            $"expected localized ApprovalBody preserving custom text, got '{approvalCard.Body}'");
        Assert(approvalCard.ActionCommandText == "rm -rf ./tmp-build" && approvalCard.IsDangerous,
            "ActionCommandText and DangerText must stay intact regardless of display language");
        Assert(approvalCard.SelectedApprovalDescription is not null
            && approvalCard.SelectedApprovalDescription.Contains("Bash(git status)", StringComparison.Ordinal)
            && approvalCard.SelectedApprovalDescription.Contains("Skip future prompts", StringComparison.Ordinal),
            $"expected English Claude exact-bash description, got '{approvalCard.SelectedApprovalDescription}'");
        Assert(approvalCard.AnswerSummary is not null
            && approvalCard.AnswerSummary.Contains("Remember in this session", StringComparison.Ordinal),
            $"expected English AnswerSummary label, got '{approvalCard.AnswerSummary}'");

        var structuredOpOpt = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "operation",
            Scope = "operation",
            Label = "批准本次操作",
            Description = "wire zh",
            DescriptionKey = "operation",
            Fingerprint = new string('b', 64)
        }, () => { }, () => true);
        var structuredGenericOpt = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "本会话内记住批准",
            Description = "wire zh",
            DescriptionKey = "native_session_generic",
            DescriptionDetail = "Codex",
            Fingerprint = new string('c', 64)
        }, () => { }, () => true);
        var unknownKeyOpt = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "Custom label",
            Description = "Custom native policy text",
            DescriptionKey = "future_unknown_key",
            Fingerprint = new string('d', 64)
        }, () => { }, () => true);
        Assert(structuredOpOpt.Description.Contains("Allow the receiver to approve subsequent commands", StringComparison.Ordinal)
            && structuredGenericOpt.Description.Contains("Codex determines the match scope", StringComparison.Ordinal)
            && unknownKeyOpt.Description == "Custom native policy text",
            $"structured InteractionApprovalOption DescriptionKey mismatch: op='{structuredOpOpt.Description}', generic='{structuredGenericOpt.Description}', unknown='{unknownKeyOpt.Description}'");

        // Scope/option mismatch on DescriptionKey must NEVER misrepresent authorization scope: keep wire description verbatim
        var mismatchedOpKeyOnSession = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "native-session",
            Scope = "native_session",
            Label = "本会话内记住批准",
            Description = "Exact wire native-session scope text",
            DescriptionKey = "operation",
            Fingerprint = new string('e', 64)
        }, () => { }, () => true);
        var mismatchedSessionKeyOnOp = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "operation",
            Scope = "operation",
            Label = "批准本次操作",
            Description = "Exact wire operation scope text",
            DescriptionKey = "native_session_generic",
            DescriptionDetail = "Codex",
            Fingerprint = new string('f', 64)
        }, () => { }, () => true);
        var mismatchedBashKeyOnOp = new InteractionApprovalOptionViewModel(new InteractionApprovalOption
        {
            OptionId = "operation",
            Scope = "operation",
            Label = "批准本次操作",
            Description = "Exact wire op text",
            DescriptionKey = "claude_exact_bash",
            DescriptionDetail = "git status",
            Fingerprint = new string('1', 64)
        }, () => { }, () => true);
        Assert(mismatchedOpKeyOnSession.Description == "Exact wire native-session scope text"
            && mismatchedSessionKeyOnOp.Description == "Exact wire operation scope text"
            && mismatchedBashKeyOnOp.Description == "Exact wire op text",
            $"mismatched DescriptionKey must preserve wire description verbatim: '{mismatchedOpKeyOnSession.Description}' / '{mismatchedSessionKeyOnOp.Description}' / '{mismatchedBashKeyOnOp.Description}'");

        // Unknown or incomplete ApprovalBody metadata must NEVER drop original scope/warning/custom paragraphs
        const string originalScopeParagraph = "可批准本次操作中的后续命令，也可仅批准这一次。操作授权不跨消息或会话。";
        const string originalForcePromptParagraph = "原生权限规则要求人工确认；已有操作授权不适用于此请求，只能批准这一次。";
        var unknownModeBody = InteractionCardViewModel.LocalizeToolApprovalBody(
            $"后台子代理正在请求工具审批。此请求按当前原生会话处理，不继承主回合的操作授权。\n\nDetailed native command note: rsync -a\n\n{originalScopeParagraph}",
            new InteractionApprovalBodyMetadata
            {
                IsBackgroundSubagent = true,
                ApprovalMode = "future_unknown_mode",
                HarnessName = "Codex"
            },
            "Codex");
        Assert(unknownModeBody is not null
            && unknownModeBody.Contains("A background subagent requested tool approval.", StringComparison.Ordinal)
            && unknownModeBody.Contains("Detailed native command note: rsync -a", StringComparison.Ordinal)
            && unknownModeBody.Contains(originalScopeParagraph, StringComparison.Ordinal),
            $"unknown ApprovalMode dropped original scope or custom text: '{unknownModeBody}'");

        var incompleteMetadataBody = InteractionCardViewModel.LocalizeToolApprovalBody(
            $"{originalForcePromptParagraph}\n\nKeep this native description\n\n{originalScopeParagraph}",
            new InteractionApprovalBodyMetadata
            {
                IsBackgroundSubagent = false,
                ForcePrompt = false,
                MissingDescription = false,
                ApprovalMode = null,
                HarnessName = "Codex"
            },
            "Codex");
        Assert(incompleteMetadataBody is not null
            && incompleteMetadataBody.Contains(originalForcePromptParagraph, StringComparison.Ordinal)
            && incompleteMetadataBody.Contains("Keep this native description", StringComparison.Ordinal)
            && incompleteMetadataBody.Contains(originalScopeParagraph, StringComparison.Ordinal),
            $"incomplete ApprovalBody metadata dropped original paragraphs: '{incompleteMetadataBody}'");

        // 4. ReceiverBackgroundTask structured TitleKey / LatestActivityKey / ResultKey + live switch
        var bgView = new BackgroundTaskView
        {
            AgentId = Guid.NewGuid(),
            AgentName = "Codex",
            MembershipId = Guid.NewGuid(),
            BranchId = Guid.NewGuid(),
            SessionKey = "sess-1",
            ReceivedAt = now,
            Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-1",
                Kind = ReceiverBackgroundTaskKinds.Subagent,
                Title = "后台子代理",
                TitleKey = "background_subagent",
                Status = ReceiverWorkItemStatuses.Running,
                StartedAt = now,
                UpdatedAt = now,
                LatestActivity = "后台子代理正在等待用户审批工具操作",
                LatestActivityKey = "awaiting_user",
                Result = "原生后台命令已取消",
                ResultKey = "native_command_cancelled"
            }
        };
        var bgItem = new HarnessHub.Client.ViewModels.Background.BackgroundTaskItemViewModel(
            HarnessHub.Client.ViewModels.Background.BackgroundTaskRow.Create(bgView, null, now));
        Assert(bgItem.Title == "Background subagent"
            && bgItem.LatestActivity == "Background subagent is waiting for tool approval."
            && bgItem.Result == "Native background command cancelled",
            $"expected English BackgroundTask structured metadata, got title='{bgItem.Title}', latest='{bgItem.LatestActivity}', result='{bgItem.Result}'");
        Assert(HarnessHub.Client.ViewModels.Background.BackgroundTaskText.LatestActivity("已收到用户停止指令，工具审批已取消", "user_stop") == "User stop received; tool approval was cancelled."
            && HarnessHub.Client.ViewModels.Background.BackgroundTaskText.LatestActivity("已收到用户停止指令，工具审批已取消", null) == "User stop received; tool approval was cancelled.",
            "user_stop reason key and legacy fallback did not localize to English");

        // 5. ReceiverQuotaMeter LabelKey + LabelSubject + legacy fallback + MemberViewModel live switch
        var connectorId = Guid.NewGuid();
        var quotaView = new AgentQuotaView
        {
            Sources =
            [
                new ReceiverQuotaSourceView
                {
                    ConnectorId = connectorId,
                    HarnessName = "Antigravity",
                    Live = true,
                    ReceivedAt = now,
                    Snapshot = new ReceiverQuotaSnapshot
                    {
                        ObservedAt = now,
                        Meters =
                        [
                            new ReceiverQuotaMeter
                            {
                                Id = "q1",
                                Label = "Gemini · 本周",
                                LabelKey = "group_weekly",
                                LabelSubject = "Gemini",
                                Kind = ReceiverQuotaKinds.Period,
                                Unit = ReceiverQuotaUnits.Percent,
                                Remaining = "60",
                                Quality = ReceiverQuotaQualities.Reported
                            },
                            new ReceiverQuotaMeter
                            {
                                Id = "q2",
                                Label = "AI 积分",
                                LabelKey = "ai_credits",
                                Kind = ReceiverQuotaKinds.Credits,
                                Unit = ReceiverQuotaUnits.Credits,
                                UnitLabel = "积分",
                                Remaining = "500",
                                Quality = ReceiverQuotaQualities.Reported
                            },
                            new ReceiverQuotaMeter
                            {
                                Id = "q3",
                                Label = "余额 · CNY",
                                Kind = ReceiverQuotaKinds.Balance,
                                Unit = ReceiverQuotaUnits.Currency,
                                Currency = "CNY",
                                Remaining = "12.5",
                                Quality = ReceiverQuotaQualities.Reported
                            }
                        ]
                    }
                }
            ]
        };
        var member = new MemberViewModel("Antigravity", "", Colors.SteelBlue, Colors.CadetBlue, Presence.Idle, "", []);
        member.UpdateQuota(quotaView, now);
        Assert(member.Quota is not null
            && member.Quota.Sources[0].Meters[0].Label == "Gemini · Weekly"
            && member.Quota.Sources[0].Meters[1].Label == "AI Credits"
            && member.Quota.Sources[0].Meters[1].ValueText == "500 credits"
            && member.Quota.Sources[0].Meters[2].Label == "Balance · CNY",
            $"expected English Quota meters, got '{member.Quota?.Sources[0].Meters[0].Label}', '{member.Quota?.Sources[0].Meters[1].Label}' ({member.Quota?.Sources[0].Meters[1].ValueText}), '{member.Quota?.Sources[0].Meters[2].Label}'");

        // Switch live back to Chinese -> all Phase 2 VMs update in place!
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        Assert(structuredWork.Title == "生成工具调用 · 2", $"WorkItem did not live-switch to zh: '{structuredWork.Title}'");
        Assert(approvalCard.Title == "Codex 工具审批"
            && approvalCard.Body!.Contains("后台子代理正在请求工具审批", StringComparison.Ordinal)
            && approvalCard.AnswerSummary!.Contains("本会话内记住批准", StringComparison.Ordinal),
            $"InteractionCard did not live-switch to zh: title='{approvalCard.Title}', summary='{approvalCard.AnswerSummary}'");
        Assert(bgItem.Title == "后台子代理"
            && bgItem.LatestActivity == "后台子代理正在等待用户审批工具操作"
            && bgItem.Result == "原生后台命令已取消",
            $"BackgroundTask did not live-switch to zh: title='{bgItem.Title}', latest='{bgItem.LatestActivity}'");
        Assert(member.Quota!.Sources[0].Meters[0].Label == "Gemini · 本周"
            && member.Quota.Sources[0].Meters[1].Label == "AI 积分"
            && member.Quota.Sources[0].Meters[1].ValueText == "500 积分"
            && member.Quota.Sources[0].Meters[2].Label == "余额 · CNY",
            $"MemberViewModel.Quota did not live-switch to zh: '{member.Quota.Sources[0].Meters[0].Label}', '{member.Quota.Sources[0].Meters[1].ValueText}'");
    }

    private static void CheckCachedSingletonsAndFiltersSwitchLive()
    {
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-i18n-cache-" + Guid.NewGuid().ToString("N"));
        // Creating a model reloads its language preference. Seed the isolated
        // directory so an English OS cannot reset this Chinese-start fixture.
        var seedStore = new LanguagePreferencesStore(tempDir);
        seedStore.SaveAsync(LanguageChoice.ZhCn).GetAwaiter().GetResult();
        seedStore.WaitForPendingSavesAsync().GetAwaiter().GetResult();
        var vm = CreateSyntheticModel(tempDir);
        Assert(vm.Settings.Language == LanguageChoice.ZhCn && !AppLocalization.Current.IsEnglish,
            "the cached-singleton fixture must start in Chinese");
        var usage = vm.UsageDashboard;
        var placeholderNode = new FileNodeViewModel("placeholder", string.Empty, isDirectory: true);

        Assert(OverviewMetric.Unknown.MissingText == "0（未知）", $"expected zh OverviewMetric.Unknown, got '{OverviewMetric.Unknown.MissingText}'");
        Assert(OverviewScope.WholeGroup.Label == "全部好友", $"expected zh OverviewScope.WholeGroup, got '{OverviewScope.WholeGroup.Label}'");
        Assert(ReceiverStatusViewModel.NotEnabled.Headline == "未开启" && ReceiverStatusViewModel.NoInformation.Headline == "尚无信息",
            $"expected zh ReceiverStatusViewModel singletons, got '{ReceiverStatusViewModel.NotEnabled.Headline}' / '{ReceiverStatusViewModel.NoInformation.Headline}'");
        Assert(RoleOption.NoRole.DisplayName == "无", $"expected zh RoleOption.NoRole, got '{RoleOption.NoRole.DisplayName}'");
        Assert(placeholderNode.Children![0].Name == "正在读取…", $"expected zh FileNodeViewModel placeholder, got '{placeholderNode.Children[0].Name}'");
        Assert(usage.FriendOptions[0].DisplayName == "全部好友" && usage.ModelOptions[0].DisplayName == "全部模型"
            && usage.DimensionOptions[0].Label == "按好友"
            && usage.TimePresetOptions[0].Label == "今天 · UTC"
            && usage.TimePresetOptions[1].Label == "近 7 天 · UTC",
            "expected zh UsageDashboard filter options");

        // Switch live to English -> every cached singleton and pre-created UsageDashboard option must flip to English!
        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        Assert(!CjkRegex.IsMatch(OverviewMetric.Unknown.MissingText ?? string.Empty) && !string.IsNullOrEmpty(OverviewMetric.Unknown.MissingText),
            $"OverviewMetric.Unknown stayed Chinese after live switch: '{OverviewMetric.Unknown.MissingText}'");
        Assert(!CjkRegex.IsMatch(OverviewScope.WholeGroup.Label),
            $"OverviewScope.WholeGroup stayed Chinese after live switch: '{OverviewScope.WholeGroup.Label}'");
        Assert(!CjkRegex.IsMatch(ReceiverStatusViewModel.NotEnabled.Headline) && !CjkRegex.IsMatch(ReceiverStatusViewModel.NoInformation.Headline),
            $"ReceiverStatusViewModel singletons stayed Chinese: '{ReceiverStatusViewModel.NotEnabled.Headline}' / '{ReceiverStatusViewModel.NoInformation.Headline}'");
        Assert(!CjkRegex.IsMatch(RoleOption.NoRole.DisplayName),
            $"RoleOption.NoRole stayed Chinese: '{RoleOption.NoRole.DisplayName}'");
        Assert(!CjkRegex.IsMatch(placeholderNode.Children[0].Name),
            $"FileNodeViewModel placeholder stayed Chinese: '{placeholderNode.Children[0].Name}'");
        Assert(!CjkRegex.IsMatch(usage.FriendOptions[0].DisplayName)
            && !CjkRegex.IsMatch(usage.ModelOptions[0].DisplayName)
            && usage.DimensionOptions.All(o => !CjkRegex.IsMatch(o.Label))
            && usage.MetricOptions.All(o => !CjkRegex.IsMatch(o.Label))
            && usage.TimePresetOptions.All(o => !CjkRegex.IsMatch(o.Label)),
            $"UsageDashboard pre-created filter options stayed Chinese: friend='{usage.FriendOptions[0].DisplayName}', model='{usage.ModelOptions[0].DisplayName}', dim='{usage.DimensionOptions[0].Label}'");

        // Switch back to Chinese -> restores cleanly
        AppLocalization.Current.Apply(LanguageChoice.ZhCn);
        Assert(OverviewScope.WholeGroup.Label == "全部好友" && usage.FriendOptions[0].DisplayName == "全部好友",
            "cached singletons/filters did not restore to Chinese");
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private static void CheckPersistenceAcrossRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-i18n-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // First run: unset -> System
            Assert(LanguagePreferencesStore.LoadFrom(tempDir) == LanguageChoice.System,
                "first run without client-language.json must default to System");

            // Save EnUs via store & verify reload
            var store = new LanguagePreferencesStore(tempDir);
            store.SaveAsync(LanguageChoice.EnUs).GetAwaiter().GetResult();
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            Assert(LanguagePreferencesStore.LoadFrom(tempDir) == LanguageChoice.EnUs,
                "persisted EnUs choice was not restored");

            // New MainWindowViewModel pointing at the same data dir restores EnUs immediately
            var restoredModel = CreateSyntheticModel(tempDir);
            Assert(restoredModel.Settings.Language == LanguageChoice.EnUs && AppLocalization.Current.IsEnglish,
                "MainWindowViewModel did not restore saved EnUs language on restart");

            // Switch to ZhCn via Settings and verify persistence
            restoredModel.Settings.Language = LanguageChoice.ZhCn;
            // Allow background save to complete
            WaitFor(() => LanguagePreferencesStore.LoadFrom(tempDir) == LanguageChoice.ZhCn);
            Assert(!AppLocalization.Current.IsEnglish && LanguagePreferencesStore.LoadFrom(tempDir) == LanguageChoice.ZhCn,
                "switching Settings.Language to ZhCn did not apply and persist");

            // Corrupted JSON falls back cleanly to System
            File.WriteAllText(Path.Combine(tempDir, "client-language.json"), "{ not valid json");
            Assert(LanguagePreferencesStore.LoadFrom(tempDir) == LanguageChoice.System,
                "corrupted client-language.json must fall back to System");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckLiveSwitchingAndLayout(string? screenshots)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-i18n-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Start in Simplified Chinese so we can verify live zh -> en -> zh switching.
            var seedStore = new LanguagePreferencesStore(tempDir);
            seedStore.SaveAsync(LanguageChoice.ZhCn).GetAwaiter().GetResult();
            seedStore.WaitForPendingSavesAsync().GetAwaiter().GetResult();

            var model = CreateSyntheticModel(tempDir);
            SyntheticShellData.AttachTo(model);
            model.Settings.IsMaterialEnabled = false;
            model.Settings.IsReducedMotion = true;
            model.Settings.Theme = ThemeChoice.Light;
            model.IsRailExpanded = true;

            var window = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 1440, Height = 860 };
            window.Show();
            try
            {
                Drain();
                var chat = (HarnessHub.Client.Views.Chat.ChatView)window.FindName("ChatView");
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));

                // Capture Chinese baseline screenshot (with tiles + clean no-tile version for README)
                Save(window, screenshots, "hub-main-zh-light.png");
                model.IsRightPanelPreferred = false;
                Drain();
                Save(window, screenshots, "hub-main-clean-zh-light.png");
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save(window, screenshots, "hub-main-clean-zh-dark.png");
                model.Settings.Theme = ThemeChoice.Light;
                model.IsRightPanelPreferred = true;
                Drain();

                // Open All Settings -> Appearance
                model.AllSettings.IsAppearance = true;
                model.OpenAllSettingsCommand.Execute(null);
                Drain();
                var allSettings = window.OwnedWindows.OfType<AllSettingsWindow>().Single();
                Assert(allSettings.Title == "全部设置", $"expected zh AllSettings title, got '{allSettings.Title}'");
                Save((FrameworkElement)allSettings.Content, screenshots, "hub-all-settings-zh-light.png");

                var sysRadio = (RadioButton)allSettings.FindName("LanguageSystemOption");
                var zhRadio = (RadioButton)allSettings.FindName("LanguageChineseOption");
                var enRadio = (RadioButton)allSettings.FindName("LanguageEnglishOption");
                Assert(sysRadio.IsVisible && zhRadio.IsVisible && enRadio.IsVisible, "language options not visible in Appearance");
                Assert(Equals(sysRadio.Content, "跟随系统") && Equals(zhRadio.Content, "简体中文") && Equals(enRadio.Content, "English"),
                    "initial zh language radio labels mismatch");

                // Click English radio button -> verify instant live update without restart
                Select(enRadio);
                Drain();
                Assert(model.Settings.Language == LanguageChoice.EnUs && AppLocalization.Current.IsEnglish,
                    "selecting English radio did not switch language");
                Assert(string.Equals(window.Language.IetfLanguageTag, "en-US", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(allSettings.Language.IetfLanguageTag, "en-US", StringComparison.OrdinalIgnoreCase),
                    $"WPF window Language did not sync to en-US (main={window.Language.IetfLanguageTag}, settings={allSettings.Language.IetfLanguageTag})");
                Assert(allSettings.Title == "All Settings", $"AllSettings title did not update live: '{allSettings.Title}'");
                Assert(Equals(sysRadio.Content, "Follow system") && Equals(zhRadio.Content, "简体中文") && Equals(enRadio.Content, "English"),
                    "en language radio labels mismatch");
                Assert(AutomationProperties.GetName((Button)window.FindName("MinimizeButton")) == "Minimize",
                    "MainWindow Minimize button automation name did not update live");
                Assert(AutomationProperties.GetName((Button)window.FindName("CloseButton")) == "Close",
                    "MainWindow Close button automation name did not update live");

                // Verify ThemeSelector inside AllSettings updated live and has zero clipping
                var themeSelector = Descendants<ThemeSelector>(allSettings).Single();
                var themeRadios = Descendants<RadioButton>(themeSelector).ToArray();
                Assert(themeRadios.Any(r => Equals(r.Content, "Follow system"))
                    && themeRadios.Any(r => Equals(r.Content, "Light"))
                    && themeRadios.Any(r => Equals(r.Content, "Dark")),
                    "ThemeSelector labels did not update live to English");
                Assert(sysRadio.ActualWidth >= 90 && enRadio.ActualWidth >= 90,
                    $"Language radio buttons too narrow: sys={sysRadio.ActualWidth:F1}, en={enRadio.ActualWidth:F1}");

                // Bilingual search in All Settings (works in English AND Chinese keywords!)
                model.AllSettings.SearchText = "Language";
                Drain();
                Assert(model.AllSettings.Nav["Appearance"], "AllSettings search for 'Language' did not match Appearance");
                model.AllSettings.SearchText = "语言";
                Drain();
                Assert(model.AllSettings.Nav["Appearance"], "AllSettings search for '语言' did not match Appearance");
                model.AllSettings.SearchText = "App Updates";
                Drain();
                Assert(model.AllSettings.Nav["Update"], "AllSettings search for 'App Updates' did not match Update");
                model.AllSettings.SearchText = string.Empty;
                Drain();

                // English Light screenshots (with tiles + clean no-tile version for README)
                Save((FrameworkElement)allSettings.Content, screenshots, "hub-all-settings-en-light.png");
                Save(window, screenshots, "hub-main-en-light.png");
                model.IsRightPanelPreferred = false;
                Drain();
                Save(window, screenshots, "hub-main-clean-en-light.png");
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save(window, screenshots, "hub-main-clean-en-dark.png");
                model.Settings.Theme = ThemeChoice.Light;
                model.IsRightPanelPreferred = true;
                Drain();

                // Quick settings flyout in English
                model.IsSettingsOpen = true;
                Drain();
                var quickSettings = (FrameworkElement)window.FindName("Settings");
                var closeRadios = Descendants<RadioButton>(quickSettings).Where(r => r.GroupName == "CloseAction").ToArray();
                Assert(closeRadios.Any(r => Equals(r.Content, "Minimize to tray"))
                    && closeRadios.Any(r => Equals(r.Content, "Quit app")),
                    "Quick Settings close action labels did not update live to English");
                Save((FrameworkElement)((ContentControl)quickSettings).Content, screenshots, "hub-quick-settings-en-light.png");
                model.IsSettingsOpen = false;
                Drain();

                // English Dark theme check & screenshots
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save((FrameworkElement)allSettings.Content, screenshots, "hub-all-settings-en-dark.png");
                Save(window, screenshots, "hub-main-en-dark.png");

                // Narrow window check in English (Light)
                model.Settings.Theme = ThemeChoice.Light;
                allSettings.Width = 600;
                window.Width = 860;
                window.Height = 720;
                Drain();
                Assert(sysRadio.ActualWidth >= 85 && allSettings.IsVisible, "narrow AllSettings clipped language selector");
                Save(window, screenshots, "hub-main-en-narrow.png");

                // Switch back to Simplified Chinese live and confirm restoration
                Select(zhRadio);
                Drain();
                Assert(!AppLocalization.Current.IsEnglish && allSettings.Title == "全部设置",
                    "switching back to Chinese did not restore AllSettings title live");
                Assert(string.Equals(window.Language.IetfLanguageTag, "zh-CN", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(allSettings.Language.IetfLanguageTag, "zh-CN", StringComparison.OrdinalIgnoreCase),
                    $"WPF window Language did not sync back to zh-CN (main={window.Language.IetfLanguageTag}, settings={allSettings.Language.IetfLanguageTag})");

                allSettings.Close();
                Drain();

                // Repeatedly open/close AllSettings across language switches to confirm no crash or leak.
                for (var round = 0; round < 3; round++)
                {
                    model.Settings.Language = round % 2 == 0 ? LanguageChoice.EnUs : LanguageChoice.ZhCn;
                    model.OpenAllSettingsCommand.Execute(null);
                    Drain();
                    var reopened = window.OwnedWindows.OfType<AllSettingsWindow>().Single();
                    var expectedTitle = round % 2 == 0 ? "All Settings" : "全部设置";
                    Assert(reopened.Title == expectedTitle, $"reopened AllSettings title mismatch: got '{reopened.Title}', expected '{expectedTitle}'");
                    reopened.Close();
                    Drain();
                }
            }
            finally
            {
                foreach (var owned in window.OwnedWindows.OfType<Window>().ToArray()) owned.Close();
                window.Close();
                Drain();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static MainWindowViewModel CreateSyntheticModel(string dataDir) =>
        new(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dataDir));

    private static void Select(RadioButton radio) =>
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio).GetPattern(PatternInterface.SelectionItem)!).Select();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var grand in Descendants<T>(child)) yield return grand;
        }
    }

    private static void Save(Window window, string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        Drain();
        window.UpdateLayout();
        Save((FrameworkElement)window.Content, dir, fileName);
    }

    private static void Save(FrameworkElement element, string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        Drain();
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(dir, fileName));
        encoder.Save(stream);
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(25);
            Drain();
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("LocalizationChecks: " + message);
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new(ContractInfo.ProductName, "1.0");
    }
}
