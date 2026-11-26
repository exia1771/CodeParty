using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Decisions;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;

internal static class DecisionChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckOldHubDegradation();
        CheckProvidersAndPresets(screenshots);
        CheckServerProxy();
        CheckGroupRulesAndImport(screenshots);
        Console.WriteLine("PASS: Decision API secondary nav, old Hub degradation, Provider CRUD/test/single-active, named presets, server proxy, group rules/SSE & import preview");
    }

    private static void CheckOldHubDegradation()
    {
        using var f = new Fixture(supportsDecisionApi: false);
        Assert(!f.Main.SupportsDecisionApi, "old Hub must not report SupportsDecisionApi");

        f.Main.AllSettings.Category = SettingsCategory.DecisionProviders;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        Assert(f.Main.AllSettings.DecisionProviders!.IsUnsupported, "Provider page shows unsupported notice on old Hub");
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
        Drain();
        Assert(f.Main.AllSettings.DecisionPresets!.IsUnsupported, "Preset page shows unsupported notice on old Hub");
        Assert(f.Main.AllSettings.ServerProxy!.IsUnsupported, "Server proxy section shows unsupported notice on old Hub");
        Assert(f.CatalogReads == 0 && f.PresetReads == 0 && f.ProxyReads == 0, "old Hub must not receive Decision admin RPCs");
        window.Close();

        var group = CreateSyntheticGroup(f.Team, isDirect: false);
        f.Main.SelectedGroup = group;
        Assert(!f.Main.ShowsDecisionGroupTool, "old Hub hides group Decision tool");
        var overflow = new ActivityOverflowView { Host = f.Main, Group = group };
        overflow.Measure(new Size(380, 480));
        overflow.Arrange(new Rect(0, 0, 380, 480));
        var button = (Button)overflow.FindName("DecisionRulesButton");
        Assert(button.Visibility == Visibility.Collapsed, "DecisionRulesButton is collapsed on old Hub");
    }

    private static void CheckProvidersAndPresets(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true);
        f.Main.AllSettings.Category = SettingsCategory.Appearance;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();

        // A-style secondary navigation: clicking group header opens Provider and reveals sub-items.
        f.Main.AllSettings.OpenDecisionCommand.Execute(null);
        Until(() => f.CatalogReads >= 1 && !f.Main.AllSettings.DecisionProviders!.IsLoading);
        Assert(f.Main.AllSettings.IsDecisionCategory && f.Main.AllSettings.IsDecisionProvidersCategory, "group button opens Decision → Provider");
        var subItems = (FrameworkElement)window.FindName("DecisionSubItems");
        Assert(subItems.Visibility == Visibility.Visible, "Decision sub-items expand inside Decision category");

        // Create first provider via separate popup window + test draft without saving.
        f.Main.AllSettings.DecisionProviders!.NewCommand.Execute(null);
        var editorWindow = window.OwnedWindows.OfType<DecisionProviderEditWindow>().Single();
        var editor = (DecisionProviderEditorViewModel)editorWindow.DataContext;
        editor.Name = "Google 决策";
        var keyField = editor.Fields.Single(field => field.IsSecret);
        const string fakeSecret = "synthetic-google-key-do-not-display";
        keyField.SecretDraft = fakeSecret;
        editor.TestCommand.Execute(null);
        Until(() => !editor.IsTesting && editor.TestResult is not null);
        Assert(editor.TestSucceeded && f.TestCalls == 1 && f.Providers.Count == 0, "draft test runs once without saving");
        SecondaryWindowsChecks.AssertCaption(editorWindow, editor.Title, "Decision");
        Save(editorWindow, screenshots, "decision-provider-edit.png");

        editor.SaveCommand.Execute(null);
        Until(() => f.Providers.Count == 1 && !editorWindow.IsVisible);
        Assert(f.Providers[0].HasSecrets["api_key"], "saved provider records secret presence only");
        Assert(!f.Providers[0].Values.ContainsKey("api_key"), "plain values never include secret");
        Assert(!f.Main.AllSettings.DecisionProviders.Items.Single().AccessibleName.Contains(fakeSecret, StringComparison.Ordinal),
            "provider list never exposes secret text");

        // Toggle active on and deactivate all.
        var item = f.Main.AllSettings.DecisionProviders.Items.Single();
        item.IsActive = true;
        Until(() => f.Main.AllSettings.DecisionProviders.HasActive && !f.Main.AllSettings.DecisionProviders.IsSwitching);
        Assert(item.IsActive && f.ActiveProviderId == item.ProviderId, "single-active toggle updates from server response");
        SecondaryWindowsChecks.AssertCaption(window, "全部设置", "Settings");
        Save(window, screenshots, "decision-providers.png");

        f.Main.AllSettings.DecisionProviders.DeactivateAllCommand.Execute(null);
        Until(() => !f.Main.AllSettings.DecisionProviders.HasActive && !f.Main.AllSettings.DecisionProviders.IsSwitching);
        Assert(f.ActiveProviderId is null, "DeactivateAll clears active provider");

        // Switch to Presets sub-page, create named preset in popup, expand read-only, then two-step delete.
        f.Main.AllSettings.Category = SettingsCategory.DecisionPresets;
        Until(() => f.PresetReads >= 1 && !f.Main.AllSettings.DecisionPresets!.IsLoading);
        f.Main.AllSettings.DecisionPresets!.NewCommand.Execute(null);
        var presetWindow = window.OwnedWindows.OfType<DecisionRuleSetEditWindow>().Single();
        var presetEditor = (DecisionRuleSetEditorViewModel)presetWindow.DataContext;
        presetEditor.Name = "默认开发分工";
        presetEditor.Rows[0].TaskText = "前端页面与样式调整";
        presetEditor.Rows[0].SelectedAgent = presetEditor.Choices.First(c => c.AgentId == f.AgentA);
        presetEditor.AddRowCommand.Execute(null);
        presetEditor.Rows[1].TaskText = "服务端契约与存储";
        presetEditor.Rows[1].SelectedAgent = presetEditor.Choices.First(c => c.AgentId == f.AgentB);
        SecondaryWindowsChecks.AssertCaption(presetWindow, presetEditor.Title, "List");
        Save(presetWindow, screenshots, "decision-preset-edit.png");
        presetEditor.SaveCommand.Execute(null);
        Until(() => f.Presets.Count == 1 && !presetWindow.IsVisible);

        var presetItem = f.Main.AllSettings.DecisionPresets.Items.Single();
        presetItem.IsExpanded = true;
        Until(() => presetItem.Rules.Count == 2);
        Save(window, screenshots, "decision-presets.png");

        presetItem.DeleteCommand.Execute(null);
        Assert(presetItem.IsConfirmingDelete && f.PresetDeletes == 0, "first delete click asks confirmation");
        presetItem.CancelDeleteCommand.Execute(null);
        Assert(!presetItem.IsConfirmingDelete && f.PresetDeletes == 0, "cancel keeps preset");
        presetItem.DeleteCommand.Execute(null);
        presetItem.DeleteCommand.Execute(null);
        Until(() => f.PresetDeletes == 1 && f.Main.AllSettings.DecisionPresets.Items.Count == 0);

        window.Close();
    }

    private static void CheckServerProxy()
    {
        using var f = new Fixture(supportsDecisionApi: true);
        var vm = f.Main.AllSettings.ServerProxy!;
        Wait(vm.OpenAsync());
        Assert(vm.IsLoaded && vm.IsDirect, "server proxy loads initial direct mode");

        vm.IsHttp = true;
        vm.AddressDraft = "http://proxy.example.test";
        vm.SaveCommand.Execute(null);
        Drain();
        Assert(vm.Error is not null && f.ProxyWrites == 0, "missing port is rejected locally before RPC");

        vm.AddressDraft = "http://127.0.0.1:7890/";
        vm.SaveCommand.Execute(null);
        Until(() => f.ProxyWrites == 1 && vm.Notice is not null);
        Assert(f.ServerProxy.Mode == "http" && f.ServerProxy.Address == "http://127.0.0.1:7890", "normalized server proxy is saved");
    }

    private static void CheckGroupRulesAndImport(string? screenshots)
    {
        using var f = new Fixture(supportsDecisionApi: true);
        f.SeedPresetForImport();

        var direct = CreateSyntheticGroup(f.Team, isDirect: true);
        f.Main.SelectedGroup = direct;
        Assert(!f.Main.ShowsDecisionGroupTool, "direct chat hides Decision tool");

        var group = CreateSyntheticGroup(f.Team, isDirect: false, f.ProjectId, f.BranchId, f.AgentA);
        f.Main.SelectedGroup = group;
        Assert(f.Main.ShowsDecisionGroupTool, "group chat shows Decision tool on Decision-capable Hub");

        var overflow = new ActivityOverflowView { Host = f.Main, Group = group };
        overflow.Measure(new Size(380, 480));
        overflow.Arrange(new Rect(0, 0, 380, 480));
        var button = (Button)overflow.FindName("DecisionRulesButton");
        Assert(button.Visibility == Visibility.Visible, "DecisionRulesButton is visible in group chat");

        // Pop-out ChatWindowViewModel exposes the same Decision tool for group chats.
        var popOutVm = new ChatWindowViewModel(f.Main, group);
        DecisionProjectRulesViewModel? popOutRules = null;
        popOutVm.DecisionRulesRequested += model => popOutRules = model;
        Assert(popOutVm.ShowsDecisionGroupTool, "pop-out group chat window shows Decision tool");
        popOutVm.OpenDecisionRulesCommand.Execute(null);
        Assert(popOutRules is not null, "pop-out OpenDecisionRulesCommand creates group rules VM");

        var rulesWindow = new DecisionProjectRulesWindow(popOutRules!, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        rulesWindow.Show();
        Until(() => f.ProjectRulesReads >= 1 && !popOutRules!.IsLoading);
        Assert(popOutRules!.Rules.Count == 1, "group rules load initial rows");
        SecondaryWindowsChecks.AssertCaption(rulesWindow, popOutRules.Title, "Decision");
        Save(rulesWindow, screenshots, "decision-project-rules.png");

        // SSE version bump triggers refresh.
        var readsBeforeSse = f.ProjectRulesReads;
        group.NotifyDecisionRulesChanged(popOutRules.Version + 1);
        Until(() => f.ProjectRulesReads > readsBeforeSse);

        // Import window: previews unavailable group member + enforces replace confirmation.
        popOutRules.ImportCommand.Execute(null);
        var importWindow = rulesWindow.OwnedWindows.OfType<DecisionImportWindow>().Single();
        var importVm = (DecisionImportViewModel)importWindow.DataContext;
        Until(() => !importVm.IsLoading && importVm.PreviewRules.Count == 2);
        Assert(importVm.PreviewRules.Any(r => r.View.AgentId == f.AgentB && !r.IsAvailable),
            "import preview marks team friend absent from current group as unavailable");
        Assert(importVm.IsMerge && importVm.CanImport, "default merge mode is ready to import");

        importVm.IsReplace = true;
        Assert(!importVm.CanImport, "replace mode stays disabled until explicitly confirmed");
        importVm.IsReplaceConfirmed = true;
        Assert(importVm.CanImport, "confirming replace enables import");
        SecondaryWindowsChecks.AssertCaption(importWindow, importVm.Title, "Copy");
        Save(importWindow, screenshots, "decision-import.png");

        importVm.IsMerge = true;
        importVm.ImportCommand.Execute(null);
        Until(() => importVm.IsDone);
        Assert(importVm.Result?.Contains("已导入 1 条，跳过 1 条", StringComparison.Ordinal) == true, "import reports imported and skipped counts");

        importWindow.Close();
        rulesWindow.Close();
        popOutVm.Detach();
    }

    private static GroupViewModel CreateSyntheticGroup(Guid teamId, bool isDirect, Guid? projectId = null, Guid? branchId = null, Guid? memberAgentId = null)
    {
        IReadOnlyList<MemberViewModel> members = memberAgentId is { } id
            ? [new MemberViewModel("好友甲", "成员", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "空闲", []) { AgentId = id }]
            : [];
        return new GroupViewModel(
            isDirect ? "私聊好友" : "Decision 测试群",
            "合成测试",
            [Colors.CadetBlue, Colors.SteelBlue],
            members,
            new NullChannel())
        {
            ProjectId = projectId ?? Guid.NewGuid(),
            TeamId = teamId,
            PinnedBranchId = branchId,
            IsDirect = isDirect
        };
    }

    private sealed class NullChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }

    private static void Save(Window window, string? folder, string file)
    {
        if (folder is null) return;
        var animation = Stopwatch.StartNew();
        while (animation.ElapsedMilliseconds < 250) { Drain(); Thread.Sleep(1); }
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Max(1, window.ActualWidth), (int)Math.Max(1, window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, file));
        encoder.Save(output);
    }

    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition) { var time = Stopwatch.StartNew(); while (!condition()) { if (time.Elapsed.TotalSeconds > 10) throw new TimeoutException("Decision check timed out."); Drain(); Thread.Sleep(1); } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }

    private sealed class Fixture : IDisposable
    {
        public Guid Team { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();
        public Guid AgentA { get; } = Guid.NewGuid();
        public Guid AgentB { get; } = Guid.NewGuid();

        public int CatalogVersion;
        public Guid? ActiveProviderId;
        public List<DecisionProviderView> Providers { get; } = [];
        public List<DecisionPresetView> Presets { get; } = [];
        public DecisionServerProxyView ServerProxy { get; private set; } = new() { Version = 0, Mode = "direct" };
        public DecisionProjectRulesView ProjectRules { get; private set; }

        public int CatalogReads, PresetReads, ProxyReads, ProxyWrites, TestCalls, PresetDeletes, ProjectRulesReads;
        public MainWindowViewModel Main { get; }

        private readonly DecisionProviderTypeView googleType = new()
        {
            TypeKey = "google_decisions",
            DisplayName = "Google Decisions API",
            Experimental = true,
            Description = "Synthetic Google Decisions provider descriptor.",
            DocumentationUrl = "https://aistudio.google.com/docs/decisions-api",
            DataTermsUrl = "https://aistudio.google.com/docs/terms",
            Capabilities = new DecisionProviderCapabilities
            {
                InputKinds = ["text"],
                QuestionKinds = ["binary", "choice", "score"],
                MaxQuestions = 1000,
                MaxOptions = 255,
                MaxScoreLevels = 255,
                ProvidesConfidence = true,
                ProvidesProbabilities = true
            },
            Fields =
            [
                new DecisionProviderField { Key = "api_key", Label = "API Key", Kind = "secret", Required = true },
                new DecisionProviderField
                {
                    Key = "model",
                    Label = "Model",
                    Kind = "select",
                    Required = true,
                    DefaultValue = JsonSerializer.SerializeToElement("gemini-decision-1"),
                    Options = [new DecisionProviderOption("gemini-decision-1", "Gemini Decision 1 (gemini-decision-1)")]
                }
            ]
        };

        public Fixture(bool supportsDecisionApi)
        {
            ProjectRules = new DecisionProjectRulesView
            {
                ProjectId = ProjectId,
                BranchId = BranchId,
                Version = 1,
                Rules =
                [
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "前端页面与样式调整", AgentId = AgentA, AgentDisplayName = "好友甲", AgentState = "available" }
                ],
                Candidates = [new DecisionAgentOption(AgentA, "好友甲")]
            };

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamsAsync))
                    return Task.FromResult(new TeamsResult { Teams = [new() { TeamId = Team, Name = "合成 Decision 团队", CreatedAt = DateTimeOffset.UtcNow }] });

                if (method.Name == nameof(IAdminService.GetDecisionProviderCatalogAsync))
                {
                    CatalogReads++;
                    return Task.FromResult(Catalog());
                }

                if (method.Name == nameof(IAdminService.TestDecisionProviderAsync))
                {
                    TestCalls++;
                    return Task.FromResult(new DecisionProviderTestResult { Ok = true, ElapsedMs = 42, Usage = new DecisionUsage { InputTokens = 12, OutputTokens = 0, TotalTokens = 12 } });
                }

                if (method.Name == nameof(IAdminService.SaveDecisionProviderAsync))
                {
                    var cmd = (SaveDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    var id = cmd.ProviderId ?? Guid.NewGuid();
                    var existing = Providers.FirstOrDefault(p => p.ProviderId == id);
                    var hasKey = cmd.Draft.Secrets.TryGetValue("api_key", out var edit)
                        ? edit.Action == "replace" || (edit.Action == "keep" && existing?.HasSecrets.GetValueOrDefault("api_key") == true)
                        : existing?.HasSecrets.GetValueOrDefault("api_key") == true;
                    var view = new DecisionProviderView
                    {
                        ProviderId = id,
                        Name = cmd.Draft.Name,
                        TypeKey = cmd.Draft.TypeKey,
                        Enabled = ActiveProviderId == id,
                        Values = new Dictionary<string, JsonElement>(cmd.Draft.Values, StringComparer.Ordinal),
                        HasSecrets = new Dictionary<string, bool>(StringComparer.Ordinal) { ["api_key"] = hasKey },
                        ProxyMode = cmd.Draft.ProxyMode,
                        TimeoutMs = cmd.Draft.TimeoutMs
                    };
                    Providers.RemoveAll(p => p.ProviderId == id);
                    Providers.Add(view);
                    CatalogVersion++;
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.SetActiveDecisionProviderAsync))
                {
                    var cmd = (SetActiveDecisionProviderCommand)args![0]!;
                    if (cmd.ExpectedVersion != CatalogVersion)
                        return Task.FromException<CommandResult<DecisionProviderCatalogView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "conflict"));
                    ActiveProviderId = cmd.ProviderId;
                    CatalogVersion++;
                    return Task.FromResult(CmdResult(Catalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionPresetsAsync))
                {
                    PresetReads++;
                    return Task.FromResult(PresetCatalog());
                }

                if (method.Name == nameof(IAdminService.GetDecisionPresetAsync))
                {
                    var presetId = (Guid)args![1]!;
                    return Task.FromResult(Presets.Single(p => p.PresetId == presetId));
                }

                if (method.Name == nameof(IAdminService.SaveDecisionPresetAsync))
                {
                    var cmd = (SaveDecisionPresetCommand)args![1]!;
                    var id = cmd.PresetId ?? Guid.NewGuid();
                    var existing = Presets.FirstOrDefault(p => p.PresetId == id);
                    var nextVersion = (existing?.Version ?? 0) + 1;
                    var saved = new DecisionPresetView
                    {
                        TeamId = Team,
                        PresetId = id,
                        Name = cmd.Name,
                        Version = nextVersion,
                        Rules = cmd.Rules.Select(r => new DecisionRuleView
                        {
                            Id = r.Id == Guid.Empty ? Guid.NewGuid() : r.Id,
                            TaskText = r.TaskText,
                            AgentId = r.AgentId,
                            AgentDisplayName = r.AgentId == AgentA ? "好友甲" : "好友乙",
                            AgentState = "available"
                        }).ToArray(),
                        Candidates = TeamCandidates()
                    };
                    Presets.RemoveAll(p => p.PresetId == id);
                    Presets.Add(saved);
                    return Task.FromResult(CmdResult(saved));
                }

                if (method.Name == nameof(IAdminService.DeleteDecisionPresetAsync))
                {
                    var presetId = (Guid)args![1]!;
                    Presets.RemoveAll(p => p.PresetId == presetId);
                    PresetDeletes++;
                    return Task.FromResult(CmdResult(PresetCatalog()));
                }

                if (method.Name == nameof(IAdminService.GetDecisionServerProxyAsync))
                {
                    ProxyReads++;
                    return Task.FromResult(ServerProxy);
                }

                if (method.Name == nameof(IAdminService.SetDecisionServerProxyAsync))
                {
                    var cmd = (SetDecisionServerProxyCommand)args![0]!;
                    ServerProxy = new DecisionServerProxyView { Version = ServerProxy.Version + 1, Mode = cmd.Mode, Address = cmd.Address };
                    ProxyWrites++;
                    return Task.FromResult(CmdResult(ServerProxy));
                }

                if (method.Name == nameof(IAdminService.GetDecisionProjectRulesAsync))
                {
                    ProjectRulesReads++;
                    return Task.FromResult(ProjectRules);
                }

                if (method.Name == nameof(IAdminService.ImportDecisionPresetAsync))
                {
                    var cmd = (ImportDecisionPresetCommand)args![1]!;
                    var preset = Presets.Single(p => p.PresetId == cmd.PresetId);
                    var existingKeys = ProjectRules.Rules.Select(r => r.TaskText.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var added = 0;
                    var skipped = 0;
                    var merged = ProjectRules.Rules.ToList();
                    foreach (var rule in preset.Rules)
                    {
                        if (cmd.Mode == "merge" && existingKeys.Contains(rule.TaskText.Trim()))
                        {
                            skipped++;
                            continue;
                        }

                        merged.Add(rule with { Id = Guid.NewGuid(), AgentState = rule.AgentId == AgentA ? "available" : "not_in_project" });
                        added++;
                    }

                    ProjectRules = ProjectRules with { Version = ProjectRules.Version + 1, Rules = merged };
                    return Task.FromResult(CmdResult(new DecisionPresetImportResult
                    {
                        Rules = ProjectRules,
                        ImportedCount = added,
                        SkippedCount = skipped
                    }));
                }

                throw new NotSupportedException(method.Name);
            });

            var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
            var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
            var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
            IReadOnlyList<string>? caps = supportsDecisionApi ? [DecisionContract.Capability] : null;
            Main = new MainWindowViewModel(
                new Info(),
                queries,
                commands,
                admin,
                events,
                new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-decision-ui-" + Guid.NewGuid().ToString("N"))),
                uiCapabilities: caps);
        }

        public void SeedPresetForImport()
        {
            Presets.Add(new DecisionPresetView
            {
                TeamId = Team,
                PresetId = Guid.NewGuid(),
                Name = "默认开发分工",
                Version = 1,
                Rules =
                [
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "前端页面与样式调整", AgentId = AgentA, AgentDisplayName = "好友甲", AgentState = "available" },
                    new DecisionRuleView { Id = Guid.NewGuid(), TaskText = "服务端契约与存储", AgentId = AgentB, AgentDisplayName = "好友乙", AgentState = "available" }
                ],
                Candidates = TeamCandidates()
            });
        }

        private DecisionAgentOption[] TeamCandidates() =>
        [
            new DecisionAgentOption(AgentA, "好友甲"),
            new DecisionAgentOption(AgentB, "好友乙")
        ];

        private DecisionProviderCatalogView Catalog() => new()
        {
            Version = CatalogVersion,
            ActiveProviderId = ActiveProviderId,
            Types = [googleType],
            Providers = Providers.Select(p => p with { Enabled = p.ProviderId == ActiveProviderId }).ToArray()
        };

        private DecisionPresetCatalogView PresetCatalog() => new()
        {
            TeamId = Team,
            Presets = Presets.Select(p => new DecisionPresetSummary
            {
                PresetId = p.PresetId,
                Name = p.Name,
                Version = p.Version,
                RuleCount = p.Rules.Count,
                InvalidRuleCount = p.Rules.Count(r => !DecisionText.IsAvailable(r.AgentState))
            }).ToArray(),
            Candidates = TeamCandidates()
        };

        private static CommandResult<T> CmdResult<T>(T data) => new()
        {
            RequestId = "synthetic",
            CommandId = Guid.NewGuid(),
            Data = data
        };

        public void Dispose()
        {
            Main.AllSettings.DecisionProviders?.Close();
            Main.AllSettings.DecisionPresets?.Close();
            Main.AllSettings.ServerProxy?.Close();
        }
    }
}
