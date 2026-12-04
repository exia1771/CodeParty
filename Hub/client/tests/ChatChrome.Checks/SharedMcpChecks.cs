using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Checks Hub read-only MCP/Skill inventory visibility, Receiver-scoped local @ extension resolution,
/// same-(kind, extension_id) differing-digest disambiguation, and legacy Hub compatibility gating.
/// </summary>
internal static class SharedMcpChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckReadOnlyInventoryAndLegacyFiltering(screenshots);
        CheckConversationInstalledExtensionDisambiguation();
        CheckLegacyHubBlocksLocalExtensionMentions();
        Console.WriteLine("PASS: read-only MCP/Skill Receiver inventory, local @ digest disambiguation, branch/member scoping, and legacy Hub downgrade");
    }

    private static void CheckReadOnlyInventoryAndLegacyFiltering(string? screenshots)
    {
        var teamId = Guid.NewGuid();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var connA = Guid.NewGuid();
        var connB = Guid.NewGuid();
        var sharedCalls = 0;

        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamsAsync))
                return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }] });
            if (method.Name is nameof(IAdminService.GetSharedMcpsAsync) or nameof(IAdminService.GetSharedSkillsAsync) or nameof(IAdminService.GetReceiverSkillRequestsAsync))
            {
                sharedCalls++;
                throw new InvalidOperationException("Read-only ExtensionCatalogViewModel must not query retired shared catalog endpoints.");
            }
            if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                return Task.FromResult(new AgentsResult
                {
                    Agents =
                    [
                        new AgentAdminView { AgentId = agentA, TeamId = teamId, Name = "Codex", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1 },
                        new AgentAdminView { AgentId = agentB, TeamId = teamId, Name = "Claude", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1 }
                    ]
                });
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult
                {
                    Connectors =
                    [
                        new ConnectorView { ConnectorId = connA, AgentId = agentA, AgentName = "Codex", HarnessName = "codex-app-server", EntryType = "receiver", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 },
                        new ConnectorView { ConnectorId = connB, AgentId = agentB, AgentName = "Claude", HarnessName = "claude-code", EntryType = "receiver", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 }
                    ]
                });
            if (method.Name == nameof(IAdminService.GetReceiverExtensionsAsync))
            {
                var id = (Guid)args![0]!;
                if (id == connA)
                {
                    return Task.FromResult(new ReceiverExtensionsView
                    {
                        ConnectorId = connA,
                        ReceiverInstanceId = Guid.NewGuid(),
                        Online = true,
                        Catalog = new ReceiverExtensionCatalog
                        {
                            Version = new string('1', 64),
                            ExclusiveSelection = true,
                            Entries =
                            [
                                new ReceiverExtensionOption { ExtensionId = "context7", Kind = "mcp", DefinitionVersion = new string('a', 64), DisplayName = "Context7", Description = "Docs lookup" },
                                new ReceiverExtensionOption { ExtensionId = "shared-mcp-11111111111111111111111111111111-v1", Kind = "mcp", DefinitionVersion = new string('9', 64), DisplayName = "Legacy Shared", Description = "Should be filtered out" },
                                new ReceiverExtensionOption { ExtensionId = "code-review", Kind = "skill", DefinitionVersion = new string('b', 64), DisplayName = "Code Review", Description = "Local skill" }
                            ]
                        }
                    });
                }
                return Task.FromResult(new ReceiverExtensionsView
                {
                    ConnectorId = connB,
                    ReceiverInstanceId = Guid.NewGuid(),
                    Online = false,
                    Catalog = new ReceiverExtensionCatalog
                    {
                        Version = new string('2', 64),
                        ExclusiveSelection = false,
                        Entries =
                        [
                            new ReceiverExtensionOption { ExtensionId = "github", Kind = "mcp", DefinitionVersion = new string('c', 64), DisplayName = "GitHub", Description = "Repo tools" }
                        ]
                    }
                });
            }
            throw new NotSupportedException(method.Name);
        });

        var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
        var main = new MainWindowViewModel(new Info(), queries, commands, admin, events,
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-ro-ext-" + Guid.NewGuid().ToString("N"))));

        main.AllSettings.Category = SettingsCategory.Extensions;
        var window = new AllSettingsWindow(main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            Until(() => main.AllSettings.Extensions.Sources.Count == 2 && !main.AllSettings.Extensions.IsLoading);
            Assert(sharedCalls == 0, "ExtensionCatalogViewModel queried retired shared endpoints");
            Assert(main.AllSettings.Extensions.McpCount == 2 && main.AllSettings.Extensions.SkillCount == 1,
                $"unexpected installed counts: mcp={main.AllSettings.Extensions.McpCount}, skill={main.AllSettings.Extensions.SkillCount}");
            Assert(main.AllSettings.Extensions.Sources[0].McpEntries.Single().Id == "context7"
                && main.AllSettings.Extensions.Sources[0].SkillEntries.Single().Id == "code-review",
                "legacy shared-mcp-* was not filtered from read-only Receiver entries");
            Assert(main.AllSettings.Extensions.Sources[1].IsOffline && main.AllSettings.Extensions.Sources[1].McpCount == 1,
                "offline Receiver did not retain its last reported MCP metadata");
            Save(window, screenshots, "readonly-extensions-mcp-light.png");

            main.AllSettings.Category = SettingsCategory.Skills;
            Drain();
            Save(window, screenshots, "readonly-extensions-skill-light.png");

            window.Width = 560;
            Drain();
            Save(window, screenshots, "readonly-extensions-narrow.png");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckConversationInstalledExtensionDisambiguation()
    {
        var projectId = Guid.NewGuid();
        var teamId = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var connCodex = Guid.NewGuid();
        var connClaude = Guid.NewGuid();
        var connOtherBranch = Guid.NewGuid();
        var digest1 = new string('a', 64);
        var digest2 = new string('b', 64);
        var skillDigest = new string('c', 64);
        var otherDigest = new string('d', 64);

        var queries = SearchChecksProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name == nameof(IQueryService.GetMembersAsync))
            {
                return Task.FromResult(new MembersResult
                {
                    Members =
                    [
                        new MemberView { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = connCodex, Name = "Codex", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0 },
                        new MemberView { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = connClaude, Name = "Claude", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0 },
                        new MemberView { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = connOtherBranch, ScopeBranchId = branchB, Name = "BranchBClone", Role = "", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0 }
                    ]
                });
            }
            throw new NotSupportedException(method.Name);
        });

        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.GetReceiverExtensionsAsync))
            {
                var id = (Guid)args![0]!;
                if (id == connCodex)
                {
                    return Task.FromResult(new ReceiverExtensionsView
                    {
                        ConnectorId = connCodex,
                        Online = true,
                        Catalog = new ReceiverExtensionCatalog
                        {
                            Version = new string('1', 64),
                            Entries =
                            [
                                new ReceiverExtensionOption { ExtensionId = "github", Kind = "mcp", DefinitionVersion = digest1, DisplayName = "GitHub", Description = "v1" },
                                new ReceiverExtensionOption { ExtensionId = "lint", Kind = "skill", DefinitionVersion = skillDigest, DisplayName = "Lint", Description = "Shared same digest" }
                            ]
                        }
                    });
                }
                if (id == connClaude)
                {
                    return Task.FromResult(new ReceiverExtensionsView
                    {
                        ConnectorId = connClaude,
                        Online = true,
                        Catalog = new ReceiverExtensionCatalog
                        {
                            Version = new string('2', 64),
                            Entries =
                            [
                                new ReceiverExtensionOption { ExtensionId = "github", Kind = "mcp", DefinitionVersion = digest2, DisplayName = "GitHub", Description = "v2" },
                                new ReceiverExtensionOption { ExtensionId = "lint", Kind = "skill", DefinitionVersion = skillDigest, DisplayName = "Lint", Description = "Shared same digest" }
                            ]
                        }
                    });
                }
                return Task.FromResult(new ReceiverExtensionsView
                {
                    ConnectorId = connOtherBranch,
                    Online = true,
                    Catalog = new ReceiverExtensionCatalog
                    {
                        Version = new string('3', 64),
                        Entries = [new ReceiverExtensionOption { ExtensionId = "branch-b-only", Kind = "mcp", DefinitionVersion = otherDigest, DisplayName = "Branch B MCP" }]
                    }
                });
            }
            throw new NotSupportedException(method.Name);
        });

        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
        var main = new MainWindowViewModel(new Info(), queries, commands, admin, events,
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-local-mention-" + Guid.NewGuid().ToString("N"))));
        var group = new GroupViewModel("合成群", "", [Colors.Teal], [], new NullChannel())
        {
            ProjectId = projectId,
            TeamId = teamId,
            PinnedBranchId = branchA,
            SupportsUnifiedExtensions = true,
            SupportsLocalExtensionMentions = true
        };

        var items = Wait(main.FetchInstalledExtensionsAsync(group));
        var expectedGithubId = LocalExtensionIds.ComputeId("mcp", "github");
        var githubItems = items.Where(item => item.ExtensionId == "github").ToArray();
        Assert(githubItems.Length == 2
            && githubItems.All(item => item.Id == expectedGithubId && item.Version == LocalExtensionIds.DefaultVersion)
            && githubItems.Select(item => item.DefinitionVersion).Order().SequenceEqual([digest1, digest2])
            && githubItems.All(item => item.SourceLabel is { Length: > 0 } && item.SourceLabel.Contains('#')),
            "same (kind, extension_id) with different digests must stay two distinct disambiguated candidates");

        var lintItems = items.Where(item => item.ExtensionId == "lint").ToArray();
        Assert(lintItems.Length == 1 && lintItems[0].SourceLabel == "Codex / Claude" || lintItems[0].SourceLabel == "Claude / Codex",
            $"identical (kind, extension_id, digest) across two Receivers should merge with combined Receiver label: {lintItems.FirstOrDefault()?.SourceLabel}");

        Assert(items.All(item => item.ExtensionId != "branch-b-only"),
            "branch-scoped member from another branch leaked into current branch inventory");
    }

    private static void CheckLegacyHubBlocksLocalExtensionMentions()
    {
        var projectId = Guid.NewGuid();
        var sendCalled = false;
        var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException());
        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => { sendCalled = true; throw new InvalidOperationException("must not send local @ to legacy Hub"); });
        var admin = SearchChecksProxy.Make<IAdminService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());

        // Legacy Hub: receiver_shared_mcp=true, message_extension_mentions=true.
        var legacyEntries = new MetaEntriesView
        {
            Http = true,
            Mcp = true,
            A2a = false,
            EventStream = true,
            ReceiverExtensions = true,
            ReceiverSharedMcp = true,
            UnifiedExtensions = true,
            MessageExtensionMentions = true,
            BuiltinExtensionMentions = true
        };
        var legacyGateway = new ServiceGateway(queries, commands, admin, events, entries: legacyEntries);
        Assert(!legacyGateway.SupportsLocalExtensionMentions,
            "legacy Hub advertising receiver_shared_mcp=true must disable SupportsLocalExtensionMentions");

        var channel = new ProjectMessageChannel(legacyGateway, projectId);
        var localExt = ExtensionReferenceViewModel.FromInstalled(
            new ReceiverExtensionOption { ExtensionId = "context7", Kind = "mcp", DefinitionVersion = new string('a', 64), DisplayName = "Context7" },
            "Codex");
        var message = new MessageItemViewModel(null, "请使用扩展", DateTimeOffset.UtcNow, SendState.Pending)
        {
            ExtensionReferences = [localExt]
        };
        var outcome = Wait(channel.SendAsync(message));
        Assert(!sendCalled && outcome.State == SendState.Failed && outcome.RestoreDraft && !string.IsNullOrWhiteSpace(outcome.Error),
            "new Desktop must refuse sending local-semantic @ extensions to a legacy Hub while preserving draft");
    }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }
    private sealed class NullChannel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid())); }

    private static T Wait<T>(Task<T> task) { Until(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition) { var watch = Stopwatch.StartNew(); while (!condition()) { if (watch.Elapsed.TotalSeconds > 10) throw new TimeoutException("Read-only extension check timed out."); Drain(); Thread.Sleep(1); } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        var animation = Stopwatch.StartNew(); while (animation.ElapsedMilliseconds < 250) { Drain(); Thread.Sleep(1); }
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(Path.Combine(folder, name)); png.Save(stream);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
