using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Localization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Localization;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Decisions;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Per-request Hub localization, Remote language propagation, and opt-in cross-end display metadata compatibility.</summary>
public sealed class LocalizationAndDisplayMetadataTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public void HarnessLanguage_parses_accept_language_with_weights_and_fallbacks()
    {
        Assert.Null(HarnessLanguage.ParseAcceptLanguage(null));
        Assert.Null(HarnessLanguage.ParseAcceptLanguage("   "));
        Assert.Equal(HarnessLanguage.ZhCn, HarnessLanguage.ParseAcceptLanguage("zh-TW, en;q=0.8"));
        Assert.Equal(HarnessLanguage.En, HarnessLanguage.ParseAcceptLanguage("en-US, zh-CN;q=0.7"));
        Assert.Equal(HarnessLanguage.ZhCn, HarnessLanguage.ParseAcceptLanguage("en-US;q=0.5, zh-CN;q=0.9"));
        Assert.Equal(HarnessLanguage.En, HarnessLanguage.ParseAcceptLanguage("fr-CH, zh-CN;q=0.9, en;q=0.8"));
        Assert.Equal(HarnessLanguage.ZhCn, HarnessLanguage.ParseAcceptLanguage("fr-CH;q=0.8, zh-CN;q=0.9"));
        Assert.Equal(HarnessLanguage.En, HarnessLanguage.ParseAcceptLanguage("fr-FR, de;q=0.8"));

        Assert.Equal("zh", HarnessLanguage.Pick(HarnessLanguage.ZhCn, "zh", "en"));
        Assert.Equal("en", HarnessLanguage.Pick(HarnessLanguage.En, "zh", "en"));
        Assert.Equal("base", HarnessLanguage.PickOrBaseline(null, "base", "zh", "en"));
        Assert.Equal("zh", HarnessLanguage.PickOrBaseline(HarnessLanguage.ZhCn, "base", "zh", "en"));
        Assert.Equal("en", HarnessLanguage.PickOrBaseline(HarnessLanguage.En, "base", "zh", "en"));
    }

    [Fact]
    public void GoogleDecisionsProvider_descriptor_localizes_display_text_while_keeping_machine_keys_stable()
    {
        var provider = new GoogleDecisionsProvider(new DummyTransport());

        DecisionProviderTypeView baseline;
        using (RequestLanguageContext.BeginScope(null))
            baseline = provider.Descriptor;

        DecisionProviderTypeView zh;
        DecisionProviderTypeView en;
        using (RequestLanguageContext.BeginScope(HarnessLanguage.ZhCn))
            zh = provider.Descriptor;
        using (RequestLanguageContext.BeginScope(HarnessLanguage.En))
            en = provider.Descriptor;

        Assert.Equal("google_decisions", zh.TypeKey);
        Assert.Equal("google_decisions", en.TypeKey);
        Assert.Equal(baseline.Fields[0].Label, en.Fields[0].Label);
        Assert.Equal("API 密钥", zh.Fields[0].Label);
        Assert.Equal("API Key", en.Fields[0].Label);
        Assert.NotEqual(zh.Description, en.Description);
        Assert.Equal(["api_key", "model"], zh.Fields.Select(field => field.Key));
        Assert.Equal(["api_key", "model"], en.Fields.Select(field => field.Key));
        Assert.NotEqual(zh.Fields[0].Label, en.Fields[0].Label);
        Assert.Equal(zh.Fields[1].DefaultValue?.GetString(), en.Fields[1].DefaultValue?.GetString());
        Assert.Equal(zh.Fields[1].Options.Select(o => o.Value), en.Fields[1].Options.Select(o => o.Value));
    }

    [Fact]
    public async Task Concurrent_http_and_desktop_requests_isolate_accept_language_and_preserve_error_codes()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var missingTeamId = Guid.NewGuid();
        using var client = fixture.App.GetTestClient();

        // Concurrently invoke the same missing-team error and usage dashboard across zh-CN, en, and weighted Accept-Language headers.
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var lang = index % 4 == 0 ? "fr-CH, zh-CN;q=0.9, en;q=0.8"
                : index % 4 == 1 ? "en-US;q=0.4, zh-CN;q=0.9"
                : index % 4 == 2 ? "zh-CN"
                : "en-US, zh-CN;q=0.5";
            var expectZh = index % 4 is 1 or 2;

            using var errorReq = RpcRequest("admin", nameof(IAdminService.GetUsageDashboardAsync), lang,
                missingTeamId, new UsageDashboardQuery());
            using var errorRes = await client.SendAsync(errorReq);
            Assert.Equal(HttpStatusCode.NotFound, errorRes.StatusCode);
            using var errorDoc = JsonDocument.Parse(await errorRes.Content.ReadAsStringAsync());
            var err = errorDoc.RootElement.GetProperty("error");
            Assert.Equal(BusinessErrorCodes.NotFound, err.GetProperty("code").GetString());
            var message = err.GetProperty("message").GetString()!;

            using var dashReq = RpcRequest("admin", nameof(IAdminService.GetUsageDashboardAsync), lang,
                world.Team.TeamId, new UsageDashboardQuery());
            using var dashRes = await client.SendAsync(dashReq);
            dashRes.EnsureSuccessStatusCode();
            var dash = (await dashRes.Content.ReadFromJsonAsync<UsageDashboardView>(HarnessJson.Options))!;

            using var catalogReq = RpcRequest("admin", nameof(IAdminService.GetDecisionProviderCatalogAsync), lang);
            using var catalogRes = await client.SendAsync(catalogReq);
            catalogRes.EnsureSuccessStatusCode();
            var catalog = (await catalogRes.Content.ReadFromJsonAsync<DecisionProviderCatalogView>(HarnessJson.Options))!;

            return (expectZh, message, dash, catalog);
        }));

        foreach (var (expectZh, message, dash, catalog) in results)
        {
            var expectedNote = ServerText.UsageDashboardNotes(0, true, expectZh ? HarnessLanguage.ZhCn : HarnessLanguage.En)[0];
            var expectedBases = ServerText.UsageDashboardBases(expectZh ? HarnessLanguage.ZhCn : HarnessLanguage.En);
            Assert.Contains(expectedNote, dash.Notes);
            Assert.Equal(expectedBases.TokenBasis, dash.TokenBasis);
            Assert.Equal(expectedBases.DateBasis, dash.DateBasis);
            Assert.Equal(expectedBases.CostBasis, dash.CostBasis);

            var google = Assert.Single(catalog.Types, item => item.TypeKey == "google_decisions");
            Assert.Equal("Google Decisions API", google.DisplayName);
            if (expectZh)
            {
                Assert.Contains("不存在", message, StringComparison.Ordinal);
                Assert.Equal("API 密钥", google.Fields[0].Label);
            }
            else
            {
                Assert.Contains("does not exist", message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("API Key", google.Fields[0].Label);
            }
        }
    }

    [Fact]
    public async Task Localization_preserves_persistent_default_names_branch_titles_and_harness_transcripts()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = fixture.App.GetTestClient();

        var initialBranches = await Queries.GetConversationBranchesAsync(world.Project.ProjectId);
        var b1 = initialBranches.ActiveBranchId;
        await RemoteCallAsync<ICommandService, CommandResult<SendMessageResult>>(client, HarnessLanguage.En,
            commands => commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
            {
                ClientMessageId = Guid.NewGuid().ToString("N"),
                Body = "Synthetic message @Developer"
            }, fixture.Options()));

        var createdEn = await RemoteCallAsync<IAdminService, CommandResult<ConversationBranchesView>>(client, HarnessLanguage.En,
            admin => admin.CreateConversationBranchAsync(world.Project.ProjectId, new CreateConversationBranchCommand
            {
                ExpectedBranchRevision = initialBranches.BranchRevision,
                ExpectedActiveBranchId = b1
            }, fixture.Options()));
        Assert.Contains(createdEn.Data.Branches, branch => branch.Title == "会话 2");

        var reference = (await RemoteCallAsync<ICommandService, CommandResult<SendMessageResult>>(client, HarnessLanguage.En,
            commands => commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
            {
                ClientMessageId = Guid.NewGuid().ToString("N"),
                Body = "Reference branch context",
                ContextBranchIds = [b1]
            }, fixture.Options()))).Data.MessageId;

        using var enBranchReq = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/projects/{world.Project.ProjectId}/messages/{reference}/branch-context");
        enBranchReq.Headers.AcceptLanguage.ParseAdd(HarnessLanguage.En);
        using var zhBranchReq = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/projects/{world.Project.ProjectId}/messages/{reference}/branch-context");
        zhBranchReq.Headers.AcceptLanguage.ParseAdd(HarnessLanguage.ZhCn);
        using var enBranchRes = await world.Lead.Client.SendAsync(enBranchReq);
        using var zhBranchRes = await world.Lead.Client.SendAsync(zhBranchReq);
        enBranchRes.EnsureSuccessStatusCode();
        zhBranchRes.EnsureSuccessStatusCode();
        using var enDoc = JsonDocument.Parse(await enBranchRes.Content.ReadAsStringAsync());
        using var zhDoc = JsonDocument.Parse(await zhBranchRes.Content.ReadAsStringAsync());
        var enTranscript = enDoc.RootElement.GetProperty("data").GetProperty("items")[0].GetProperty("transcript").GetString()!;
        var zhTranscript = zhDoc.RootElement.GetProperty("data").GetProperty("items")[0].GetProperty("transcript").GetString()!;
        Assert.Contains("用户: Synthetic message @Developer", enTranscript, StringComparison.Ordinal);
        Assert.Equal(enTranscript, zhTranscript);

        Assert.Equal("Departed friend", ServerText.DepartedFriend(HarnessLanguage.En));
        Assert.Equal("已离开的好友", ServerText.DepartedFriend(HarnessLanguage.ZhCn));
    }

    [Fact]
    public async Task RemoteServiceFactory_and_public_client_propagate_dynamic_language_and_localize_transport_errors()
    {
        var activeLang = HarnessLanguage.ZhCn;
        var testClient = fixture.App.GetTestClient();
        var capturedLanguages = new List<string?>();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken,
            LanguageProvider = () => activeLang
        }, testClient);

        var probe = await remote.ProbeAsync();
        Assert.True(probe.Meta.Entries.ReceiverDisplayMetadata);
        var admin = remote.Create<IAdminService>();

        var enMissing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(async () =>
        {
            activeLang = HarnessLanguage.En;
            await admin.GetUsageDashboardAsync(Guid.NewGuid(), new UsageDashboardQuery());
        });
        var zhMissing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(async () =>
        {
            activeLang = HarnessLanguage.ZhCn;
            await admin.GetUsageDashboardAsync(Guid.NewGuid(), new UsageDashboardQuery());
        });
        capturedLanguages.Add(enMissing.Message);
        capturedLanguages.Add(zhMissing.Message);
        Assert.Contains("does not exist", capturedLanguages[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("不存在", capturedLanguages[1], StringComparison.Ordinal);

        // DesktopTransportException preserves English baseline on null and localizes for zh-CN.
        var nullTransport = new DesktopTransportException(DesktopTransportError.Timeout, false, true);
        var enTransport = new DesktopTransportException(DesktopTransportError.Timeout, false, true, null, HarnessLanguage.En);
        var zhTransport = new DesktopTransportException(DesktopTransportError.Timeout, false, true, null, HarnessLanguage.ZhCn);
        Assert.Equal(enTransport.Message, nullTransport.Message);
        Assert.Contains("超时", zhTransport.Message, StringComparison.Ordinal);
        Assert.Contains("timed out", enTransport.Message, StringComparison.OrdinalIgnoreCase);

        // DesktopPublicHttpClient validates invalid URLs in the configured language and preserves baseline on 2-arg ctor.
        var baseArg = Assert.Throws<ArgumentException>(() => new DesktopPublicHttpClient("https://example.com/bad/path"));
        var enArg = Assert.Throws<ArgumentException>(() => new DesktopPublicHttpClient("https://example.com/bad/path", null, HarnessLanguage.En));
        var zhArg = Assert.Throws<ArgumentException>(() => new DesktopPublicHttpClient("https://example.com/bad/path", null, HarnessLanguage.ZhCn));
        Assert.Equal(enArg.Message, baseArg.Message);
        Assert.Contains("回环地址", zhArg.Message, StringComparison.Ordinal);
        Assert.Contains("HTTPS server address", enArg.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cross_end_display_metadata_is_strictly_opt_in_across_all_endpoints_and_round_trips()
    {
        var route = await SetupRouteAsync();
        var observedAt = fixture.Clock.UtcNow;

        // 1. Meta negotiation across /api/v1/meta, /desktop/v1/connection, /desktop/v1/rpc/meta.
        using (var legacyApiMeta = await fixture.Client.GetAsync("/api/v1/meta"))
        using (var doc = JsonDocument.Parse(await legacyApiMeta.Content.ReadAsStringAsync()))
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_display_metadata", out _));

        using (var optedInApiMeta = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            optedInApiMeta.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optedInApiMeta);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_display_metadata").GetBoolean());
        }

        using (var legacyConnection = DesktopRequest(HttpMethod.Get, "/connection"))
        using (var response = await fixture.Client.SendAsync(legacyConnection))
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
            Assert.False(doc.RootElement.GetProperty("meta").GetProperty("entries").TryGetProperty("receiver_display_metadata", out _));

        using (var optInConnection = DesktopRequest(HttpMethod.Get, "/connection"))
        {
            optInConnection.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optInConnection);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("meta").GetProperty("entries").GetProperty("receiver_display_metadata").GetBoolean());
        }

        var getMetaMethod = typeof(IMetaQuery).GetMethod(nameof(IMetaQuery.GetMeta))!;
        using (var legacyRpcMeta = DesktopRequest(HttpMethod.Post, "/rpc/meta"))
        {
            legacyRpcMeta.Content = JsonContent.Create(new DesktopCall { Method = DesktopProtocol.MethodKey(getMetaMethod), Arguments = [] }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(legacyRpcMeta);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty("receiver_display_metadata", out _));
        }

        // 2. Submit receiver work, background tasks, quota, and tool_approval interaction with full display metadata.
        var workSync = new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId,
            ReceiverInstanceId = route.InstanceId,
            Generation = route.Binding.Generation,
            SessionKey = "session-display-meta",
            Revision = 1,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = observedAt,
                Files = [],
                Plan = [new ReceiverWorkPlanEntry { Id = "0", Text = "Synthetic plan step", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = observedAt }],
                Steps =
                [
                    new ReceiverWorkStep
                    {
                        PlanEntryId = "0",
                        Items =
                        [
                            new ReceiverWorkItem
                            {
                                Id = "live-1",
                                Kind = ReceiverWorkItemKinds.Tool,
                                Title = "生成工具调用 · web_search",
                                SystemLabel = ReceiverWorkSystemLabels.ToolPreparation,
                                SystemDetail = "web_search",
                                Status = ReceiverWorkItemStatuses.Running,
                                StartedAt = observedAt,
                                Paths = []
                            },
                            new ReceiverWorkItem
                            {
                                Id = "live-2",
                                Kind = ReceiverWorkItemKinds.Tool,
                                Title = "Future custom phase",
                                SystemLabel = "future_unknown_key",
                                Status = ReceiverWorkItemStatuses.Completed,
                                StartedAt = observedAt,
                                EndedAt = observedAt.AddSeconds(1),
                                DurationMs = 1000,
                                Paths = []
                            }
                        ]
                    }
                ],
                BackgroundTasks =
                [
                    new ReceiverBackgroundTask
                    {
                        Id = "bg-sub-1",
                        Kind = ReceiverBackgroundTaskKinds.Subagent,
                        Title = "后台子代理",
                        TitleKey = "background_subagent",
                        Status = ReceiverWorkItemStatuses.Running,
                        StartedAt = observedAt,
                        UpdatedAt = observedAt,
                        LatestActivity = "后台子代理正在等待用户审批工具操作",
                        LatestActivityKey = "awaiting_user",
                        Result = "原生后台命令已取消",
                        ResultKey = "native_command_cancelled"
                    }
                ]
            }
        };
        using (var workRes = await route.World.Developer.Client.PostAsync(
            $"/api/v1/projects/{route.ProjectId}/receiver-work/sync",
            new StringContent(JsonSerializer.Serialize(workSync, HarnessJson.Options), Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, workRes.StatusCode);
        }

        var quotaSync = new ReceiverQuotaSync
        {
            ReceiverInstanceId = route.InstanceId,
            Snapshot = new ReceiverQuotaSnapshot
            {
                ObservedAt = observedAt,
                Meters =
                [
                    new ReceiverQuotaMeter
                    {
                        Id = "gemini_weekly",
                        Label = "Gemini · 本周",
                        LabelKey = "group_weekly",
                        LabelSubject = "Gemini",
                        Kind = ReceiverQuotaKinds.Period,
                        Unit = ReceiverQuotaUnits.Percent,
                        Remaining = "80",
                        Quality = ReceiverQuotaQualities.Reported
                    }
                ]
            }
        };
        using (var quotaRes = await route.World.Developer.Client.PostAsync(
            "/api/v1/receiver-quotas/sync",
            new StringContent(JsonSerializer.Serialize(quotaSync, HarnessJson.Options), Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, quotaRes.StatusCode);
        }

        var approvalCmd = new CreateInteractionCommand
        {
            Kind = InteractionKinds.ToolApproval,
            Title = "Codex 工具审批",
            Body = "Custom summary paragraph.",
            NativeRef = "perm-display-meta",
            ExpiresInSeconds = 600,
            MembershipId = route.MembershipId,
            ReceiverContext = new InteractionReceiverContext
            {
                ReceiverInstanceId = route.InstanceId,
                SessionGeneration = route.Binding.Generation,
                SessionRequestId = route.Binding.RequestId,
                NativeSessionRef = "native-thread-1"
            },
            Action = new InteractionAction
            {
                Tool = "command",
                Summary = "echo synthetic",
                SummaryKey = null,
                Fingerprint = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4",
                TitleHarness = "Codex",
                ApprovalBody = new InteractionApprovalBodyMetadata
                {
                    IsBackgroundSubagent = true,
                    ForcePrompt = false,
                    MissingDescription = false,
                    ApprovalMode = "native_session",
                    HarnessName = "Codex"
                }
            },
            ApprovalOptions =
            [
                new InteractionApprovalOption
                {
                    OptionId = "native-session",
                    Label = "Remember in session",
                    Description = "Legacy text",
                    DescriptionKey = "native_session_generic",
                    DescriptionDetail = "Codex",
                    Scope = "native_session",
                    Fingerprint = "b1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4"
                }
            ]
        };
        var approval = (await fixture.SendCommandAsync<InteractionView>(
            route.World.Developer.Client, route.ProjectId, CommandOperations.InteractionsCreate, approvalCmd,
            $"rcv:{route.InstanceId}:approval-1")).Data;

        // Choice cards must NOT carry approval metadata on InteractionOption.
        var choice = (await fixture.SendCommandAsync<InteractionView>(
            route.World.Developer.Client, route.ProjectId, CommandOperations.InteractionsCreate, new CreateInteractionCommand
            {
                Kind = InteractionKinds.SingleChoice,
                Title = "Pick one",
                NativeRef = "choice-1",
                ExpiresInSeconds = 600,
                MembershipId = route.MembershipId,
                Options =
                [
                    new InteractionOption { OptionId = "a", Label = "Option A" },
                    new InteractionOption { OptionId = "b", Label = "Option B" }
                ]
            })).Data;

        // RemoteServiceFactory automatically advertises X-HarnessHub-Receiver-Display-Metadata: 1.
        using (var remoteClient = fixture.App.GetTestClient())
        {
            await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
            {
                ServerUrl = "http://localhost",
                AccessToken = ServerTestFixture.DesktopToken,
                Language = HarnessLanguage.En
            }, remoteClient);
            var remoteAdmin = remote.Create<IAdminService>();
            var remoteWork = await remoteAdmin.GetReceiverWorkAsync(route.ProjectId);
            Assert.Equal(ReceiverWorkSystemLabels.ToolPreparation, remoteWork.Items[0].Snapshot.Steps[0].Items[0].SystemLabel);
            Assert.Equal("future_unknown_key", remoteWork.Items[0].Snapshot.Steps[0].Items[1].SystemLabel);
            var remoteTasks = await remoteAdmin.GetBackgroundTasksAsync(route.ProjectId, null);
            Assert.Equal("background_subagent", remoteTasks.Items[0].Task.TitleKey);
            Assert.Equal("awaiting_user", remoteTasks.Items[0].Task.LatestActivityKey);
            Assert.Equal("native_command_cancelled", remoteTasks.Items[0].Task.ResultKey);
            var remoteAgents = await remoteAdmin.GetTeamAgentsAsync(route.World.Team.TeamId);
            var remoteMeter = remoteAgents.Agents.Single(a => a.AgentId == route.World.Developer.Agent.AgentId)
                .Quota!.Sources.Single().Snapshot.Meters.Single();
            Assert.Equal("group_weekly", remoteMeter.LabelKey);
        }

        var disallow = new JsonSerializerOptions(HarnessJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

        // 3. Verify legacy desktop & HTTP reads omit ALL new display metadata fields while opted-in preserves them.
        using (var legacyWork = RpcRequest("admin", nameof(IAdminService.GetReceiverWorkAsync), null, route.ProjectId))
        using (var response = await fixture.Client.SendAsync(legacyWork))
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("system_label", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("system_detail", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("title_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("latest_activity_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("result_key", raw, StringComparison.Ordinal);
            Assert.NotNull(JsonSerializer.Deserialize<ReceiverWorkListView>(raw, disallow));
        }

        using (var optInWork = RpcRequest("admin", nameof(IAdminService.GetReceiverWorkAsync), null, route.ProjectId))
        {
            optInWork.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optInWork);
            var view = (await response.Content.ReadFromJsonAsync<ReceiverWorkListView>(HarnessJson.Options))!;
            var item = Assert.Single(view.Items);
            Assert.Equal(ReceiverWorkSystemLabels.ToolPreparation, item.Snapshot.Steps[0].Items[0].SystemLabel);
            Assert.Equal("web_search", item.Snapshot.Steps[0].Items[0].SystemDetail);
            Assert.Equal("future_unknown_key", item.Snapshot.Steps[0].Items[1].SystemLabel);
        }

        using (var legacyTasks = RpcRequest("admin", nameof(IAdminService.GetBackgroundTasksAsync), null, route.ProjectId, (Guid?)null))
        using (var response = await fixture.Client.SendAsync(legacyTasks))
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("title_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("latest_activity_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("result_key", raw, StringComparison.Ordinal);
            Assert.NotNull(JsonSerializer.Deserialize<BackgroundTaskListView>(raw, disallow));
        }

        using (var optInTasks = RpcRequest("admin", nameof(IAdminService.GetBackgroundTasksAsync), null, route.ProjectId, (Guid?)null))
        {
            optInTasks.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optInTasks);
            var tasksView = (await response.Content.ReadFromJsonAsync<BackgroundTaskListView>(HarnessJson.Options))!;
            var task = Assert.Single(tasksView.Items).Task;
            Assert.Equal("background_subagent", task.TitleKey);
            Assert.Equal("awaiting_user", task.LatestActivityKey);
            Assert.Equal("native_command_cancelled", task.ResultKey);
        }

        using (var legacyAgents = RpcRequest("admin", nameof(IAdminService.GetTeamAgentsAsync), null, route.World.Team.TeamId))
        using (var response = await fixture.Client.SendAsync(legacyAgents))
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("label_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("label_subject", raw, StringComparison.Ordinal);
            Assert.NotNull(JsonSerializer.Deserialize<AgentsResult>(raw, disallow));
        }

        using (var optInAgents = RpcRequest("admin", nameof(IAdminService.GetTeamAgentsAsync), null, route.World.Team.TeamId))
        {
            optInAgents.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await fixture.Client.SendAsync(optInAgents);
            var agents = (await response.Content.ReadFromJsonAsync<AgentsResult>(HarnessJson.Options))!;
            var meter = agents.Agents.Single(a => a.AgentId == route.World.Developer.Agent.AgentId).Quota!.Sources.Single().Snapshot.Meters.Single();
            Assert.Equal("group_weekly", meter.LabelKey);
            Assert.Equal("Gemini", meter.LabelSubject);
        }

        // Legacy & opted-in HTTP GET interaction and Desktop RPC/HistoryCards.
        using (var legacyHttp = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/interactions/{approval.InteractionId}"))
        {
            var raw = await legacyHttp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("title_harness", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("approval_body", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("description_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("description_detail", raw, StringComparison.Ordinal);
        }

        using (var optInHttpReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{route.ProjectId}/interactions/{approval.InteractionId}"))
        {
            optInHttpReq.Headers.Add(DesktopProtocol.ReceiverDisplayMetadataHeader, DesktopProtocol.Version);
            using var response = await route.World.Developer.Client.SendAsync(optInHttpReq);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data").Deserialize<InteractionView>(HarnessJson.Options)!;
            Assert.Equal("Codex", data.Action!.TitleHarness);
            Assert.True(data.Action.ApprovalBody!.IsBackgroundSubagent);
            Assert.Equal("native_session", data.Action.ApprovalBody.ApprovalMode);
            Assert.Equal("native_session_generic", data.ApprovalOptions![0].DescriptionKey);
            Assert.Equal("Codex", data.ApprovalOptions[0].DescriptionDetail);
        }

        using (var choiceHttp = await route.World.Developer.Client.GetAsync($"/api/v1/projects/{route.ProjectId}/interactions/{choice.InteractionId}"))
        {
            var raw = await choiceHttp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("description_key", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("description_detail", raw, StringComparison.Ordinal);
        }
    }

    private async Task<Route> SetupRouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options());
        var member = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = member.Workspace!;
        var instanceId = Guid.NewGuid();
        var installationId = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;

        using (var renew = await fixture.PostCommandRawAsync(world.Developer.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = installationId,
                ReceiverInstanceId = instanceId,
                InstanceStartedAt = startedAt,
                Seq = 1,
                TtlSeconds = 120
            }, HarnessJson.Options), ReceiverKeys.Renew(instanceId, 1)))
        {
            Assert.Equal(HttpStatusCode.OK, renew.StatusCode);
        }

        var report = new ReceiverReportCommand
        {
            MembershipId = member.MembershipId,
            InstallationId = installationId,
            ReceiverInstanceId = instanceId,
            InstanceStartedAt = startedAt,
            Seq = 2,
            TtlSeconds = 120,
            Receiver = new ReceiverIdentity { Implementation = "synthetic-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }
            },
            Session = "ready",
            Activity = "idle",
            ActivitySince = startedAt,
            WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = binding.Generation,
                RequestId = binding.RequestId,
                State = "ready",
                ActualPath = fixture.DataDirectory,
                HostName = Environment.MachineName,
                PathKind = "windows"
            }
        };
        using (var rep = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instanceId, 2)))
        {
            Assert.Equal(HttpStatusCode.OK, rep.StatusCode);
        }

        return new(world, world.Project.ProjectId, member.MembershipId, binding, installationId, instanceId);
    }

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, ReceiverWorkspaceView Binding, Guid InstallationId, Guid InstanceId);

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path, string? acceptLanguage = null)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        if (acceptLanguage is not null) request.Headers.AcceptLanguage.ParseAdd(acceptLanguage);
        return request;
    }

    private static HttpRequestMessage RpcRequest(string service, string methodName, string? acceptLanguage, params object?[] arguments)
    {
        var request = DesktopRequest(HttpMethod.Post, "/rpc/" + service, acceptLanguage);
        var method = DesktopProtocol.Services[service].GetMethods()
            .Single(candidate => candidate.Name == methodName && candidate.GetParameters().Count(p => p.ParameterType != typeof(CancellationToken)) == arguments.Length);
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(method),
            Arguments = arguments.Select(argument => JsonSerializer.SerializeToElement(argument, HarnessJson.Options)).ToArray()
        }, options: HarnessJson.Options);
        return request;
    }

    private static async Task<T> RemoteCallAsync<TService, T>(HttpClient client, string language, Func<TService, Task<T>> call)
        where TService : class
    {
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken,
            Language = language
        }, client);
        return await call(remote.Create<TService>());
    }

    private sealed class DummyTransport : IDecisionHttpTransport
    {
        public Task<DecisionHttpResponse> SendAsync(DecisionOutboundOptions options, HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
