using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class FriendCloneTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Preview_uses_role_and_preferences_and_create_is_branch_scoped()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project;
        var branchId = project.ActiveBranchId!.Value;
        var source = world.Developer;
        var ordinaryAgents = (await Admin.GetTeamAgentsAsync(world.Team.TeamId)).Agents
            .Select(agent => agent.AgentId).OrderBy(id => id).ToArray();
        var ordinaryConnectors = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors
            .Select(connector => connector.ConnectorId).OrderBy(id => id).ToArray();
        Assert.Contains(source.Connector.ConnectorId, ordinaryConnectors);
        var sourceMembership = (await Queries.GetMembersAsync(project.ProjectId)).Members
            .Single(member => member.AgentId == source.Agent.AgentId).MembershipId;
        _ = await Admin.UpdateAgentAsync(source.Agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = source.Agent.Version, ShowThoughts = false }, fixture.Options());
        var preview = await Admin.GetFriendClonePreviewAsync(project.ProjectId, new FriendClonePreviewQuery
        {
            SourceMembershipId = sourceMembership,
            BranchId = branchId,
            ExpectedBranchRevision = project.BranchRevision
        });
        Assert.Contains(source.Agent.Name, preview.DefaultName);
        Assert.NotNull(preview.RolePrompt);
        Assert.NotNull(preview.AgentPreferences);
        Assert.False(preview.ShowThoughts);
        Assert.Equal(string.IsNullOrWhiteSpace(preview.RolePrompt)
            ? preview.AgentPreferences
            : preview.RolePrompt + "\n\n" + preview.AgentPreferences, preview.EffectivePrompt);

        var result = await Admin.CreateFriendCloneAsync(project.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = branchId,
            ExpectedBranchRevision = project.BranchRevision,
            Prompt = "Fixed clone prompt",
            Model = new FriendCloneModel { Provider = null, ModelId = "fixed-clone-model", ReasoningEffort = "high" }
        }, fixture.Options());
        Assert.Equal(source.Agent.AgentId, result.Data.SourceAgentId);
        Assert.Equal(branchId, result.Data.ScopeBranchId);
        Assert.Equal(FriendCloneStartStates.Pending, result.Data.StartState);

        var branchMembers = await Queries.GetBranchMembersAsync(project.ProjectId, branchId);
        var clone = Assert.Single(branchMembers.Members, member => member.AgentId == result.Data.AgentId);
        Assert.Equal(branchId, clone.ScopeBranchId);
        Assert.Equal(source.Agent.AgentId, clone.SourceAgentId);
        Assert.Equal("Fixed clone prompt", clone.Responsibilities);
        Assert.Equal(FriendCloneStartStates.Pending, clone.CloneStartState);
        Assert.False(clone.ShowThoughts);
        Assert.Equal(result.Data.ConnectorId, clone.ParticipationConnectorId);

        // Global friend/receiver catalogs (including All Settings > MCP) are not
        // branch membership lists. The pending clone still has its own connector,
        // but neither catalog may enumerate that temporary identity.
        Assert.Equal(ordinaryAgents, (await Admin.GetTeamAgentsAsync(world.Team.TeamId)).Agents
            .Select(agent => agent.AgentId).OrderBy(id => id).ToArray());
        Assert.Equal(ordinaryConnectors, (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors
            .Select(connector => connector.ConnectorId).OrderBy(id => id).ToArray());

        var route = await Admin.GetRouteModelSettingsAsync(project.ProjectId, result.Data.MembershipId, branchId);
        Assert.Equal("fixed-clone-model", route.Effective.ModelId);
        Assert.Equal("high", route.Effective.ReasoningEffort);

        var branchB = await Admin.CreateConversationBranchAsync(project.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = project.BranchRevision,
            ExpectedActiveBranchId = branchId,
            CreateOnly = true,
            Title = "Branch B"
        }, fixture.Options());
        var otherBranch = branchB.Data.Branches.Single(item => item.BranchId != branchId).BranchId;
        Assert.DoesNotContain((await Queries.GetBranchMembersAsync(project.ProjectId, otherBranch)).Members,
            member => member.AgentId == result.Data.AgentId);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetFriendClonePreviewAsync(project.ProjectId,
            new FriendClonePreviewQuery
            {
                SourceMembershipId = result.Data.MembershipId,
                BranchId = otherBranch,
                ExpectedBranchRevision = branchB.Data.BranchRevision
            }));

        // Retired/offline clone connectors remain in the historical database,
        // but must not leak back into the team-level receiver catalog.
        await Admin.RemoveProjectMemberAsync(project.ProjectId, result.Data.AgentId, fixture.Options());
        Assert.Equal(ordinaryAgents, (await Admin.GetTeamAgentsAsync(world.Team.TeamId)).Agents
            .Select(agent => agent.AgentId).OrderBy(id => id).ToArray());
        Assert.Equal(ordinaryConnectors, (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors
            .Select(connector => connector.ConnectorId).OrderBy(id => id).ToArray());
    }

    [Fact]
    public async Task Source_connector_can_list_pending_clone_launches_and_others_cannot()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var branchId = world.Project.ActiveBranchId!.Value;
        var sourceMembership = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var clone = await Admin.CreateFriendCloneAsync(world.Project.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options());

        using var pending = await world.Developer.Client.GetAsync("/api/v1/receiver-launches/pending");
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        using var pendingJson = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
        var intents = pendingJson.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!;
        var intent = Assert.Single(intents, item => item.AgentId == clone.Data.AgentId);
        Assert.Equal(world.Project.ProjectId, intent.ProjectId);
        Assert.Equal(branchId, intent.BranchId);
        Assert.Equal(world.Developer.Agent.AgentId, intent.SourceAgentId);

        using var other = await world.Lead.Client.GetAsync("/api/v1/receiver-launches/pending");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        using var otherJson = JsonDocument.Parse(await other.Content.ReadAsStringAsync());
        var otherIntents = otherJson.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!;
        Assert.DoesNotContain(otherIntents, item => item.AgentId == clone.Data.AgentId);
    }

    [Fact]
    public async Task Explicit_empty_role_clears_the_source_role_and_a_roleless_source_stays_roleless()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var previewQuery = new FriendClonePreviewQuery
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision
        };

        var preview = await Admin.GetFriendClonePreviewAsync(projectId, previewQuery);
        Assert.Equal("developer", preview.Role);
        Assert.NotNull(preview.RoleDisplayName);

        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision,
            Name = "Explicit no-role clone",
            Role = string.Empty
        }, fixture.Options())).Data;
        var cloneMember = Assert.Single((await Queries.GetBranchMembersAsync(projectId, branchId)).Members,
            member => member.AgentId == clone.AgentId);
        Assert.Equal(string.Empty, cloneMember.Role);
        Assert.Null(cloneMember.RoleDisplayName);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.Equal(string.Empty, read.QueryNoTracking<Agent>().Single(agent => agent.Id == clone.AgentId).Role);
        }

        var cleared = (await Admin.UpdateAgentAsync(world.Developer.Agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = world.Developer.Agent.Version, Role = string.Empty },
            fixture.Options())).Data;
        Assert.Equal(string.Empty, cleared.Role);
        var rolelessPreview = await Admin.GetFriendClonePreviewAsync(projectId, previewQuery);
        Assert.Equal(string.Empty, rolelessPreview.Role);
        Assert.Null(rolelessPreview.RoleDisplayName);

        var inherited = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision,
            Name = "Roleless source clone"
        }, fixture.Options())).Data;
        var inheritedMember = Assert.Single((await Queries.GetBranchMembersAsync(projectId, branchId)).Members,
            member => member.AgentId == inherited.AgentId);
        Assert.Equal(string.Empty, inheritedMember.Role);
        Assert.Null(inheritedMember.RoleDisplayName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clone_in_a_non_primary_branch_receives_messages_and_applies_model_settings(bool savedWrongBranch)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var primary = world.Project.ActiveBranchId!.Value;
        var created = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = primary, ExpectedBranchRevision = world.Project.BranchRevision,
            CreateOnly = true, Title = "Clone branch"
        }, fixture.Options())).Data;
        var branch = created.Branches.Single(item => item.BranchId != primary).BranchId;
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId, BranchId = branch, ExpectedBranchRevision = created.BranchRevision
        }, fixture.Options())).Data;

        if (savedWrongBranch)
        {
            await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
            var member = write.Query<ProjectMember>().Single(item => item.MembershipId == clone.MembershipId);
            member.RequestSession(Guid.NewGuid(), path: null, historyAfterEventSeq: 0, branchId: primary);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var initialSessions = await Admin.GetBranchSessionsAsync(projectId);
        var initial = Assert.Single(initialSessions.Items, item => item.MembershipId == clone.MembershipId);
        Assert.True(initial.IsBase);
        Assert.Equal(branch, initial.BranchId);
        Assert.Equal(savedWrongBranch ? "closed" : "open", initial.State);
        Assert.DoesNotContain(clone.MembershipId, initialSessions.UnsupportedMembershipIds);

        var sourceInstance = Guid.NewGuid();
        var cloneInstance = Guid.NewGuid();
        await RenewReceiverAsync(world.Developer.Client, sourceInstance);
        using var claimed = await world.Developer.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            new ReceiverLaunchClaim { AgentId = clone.AgentId, SourceReceiverInstanceId = sourceInstance,
                CloneReceiverInstanceId = cloneInstance }, HarnessJson.Options);
        Assert.True(claimed.IsSuccessStatusCode, await claimed.Content.ReadAsStringAsync());
        using var envelope = JsonDocument.Parse(await claimed.Content.ReadAsStringAsync());
        var credentials = envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        using var cloneClient = fixture.CreateClient(credentials.AccessToken);
        var installation = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;
        await RenewReceiverAsync(cloneClient, cloneInstance, installation, startedAt);

        var commands = fixture.GetService<ICommandService>();
        var sent = await commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            BranchId = branch, Body = "Fixed clone input",
            ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [clone.AgentId]
        }, fixture.Options());
        using var inbox = await fixture.GetJsonAsync(cloneClient, $"/api/v1/projects/{projectId:D}/inbox");
        var delivered = Assert.Single(inbox.RootElement.GetProperty("data").Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items,
            item => item.EntityId == sent.Data.MessageId);
        Assert.Equal(branch, delivered.BranchId);

        using var context = await fixture.GetJsonAsync(cloneClient,
            $"/api/v1/projects/{projectId:D}/participation/context?membership_id={clone.MembershipId:D}");
        var participation = context.RootElement.GetProperty("data").Deserialize<ParticipationContextView>(HarnessJson.Options)!;
        Assert.Equal(branch, participation.Branch!.BranchId);
        var workspace = participation.Workspace!;
        Assert.Equal(branch, workspace.BranchId);
        Assert.Equal(savedWrongBranch ? 2 : 0, workspace.Generation);
        if (savedWrongBranch) Assert.Equal(BranchSessionModes.Fresh, workspace.SessionMode);
        using var intents = await fixture.GetJsonAsync(cloneClient, $"/api/v1/receiver-workspaces?receiver_instance_id={cloneInstance:D}");
        var intent = Assert.Single(intents.RootElement.GetProperty("data")
            .Deserialize<ReceiverWorkspaceIntentsView>(HarnessJson.Options)!.Workspaces).Workspace;
        Assert.Equal(workspace.BranchId, intent.BranchId);
        Assert.Equal(workspace.Generation, intent.Generation);
        Assert.Equal(workspace.RequestId, intent.RequestId);

        var report = new ReceiverReportCommand
        {
            MembershipId = clone.MembershipId, InstallationId = installation, ReceiverInstanceId = cloneInstance,
            InstanceStartedAt = startedAt, Seq = 2, TtlSeconds = 120,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = fixture.Clock.UtcNow,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Capabilities = new Dictionary<string, ReceiverCapability>(),
            Workspace = new ReceiverWorkspaceReport
            {
                BranchId = branch, Generation = workspace.Generation, RequestId = workspace.RequestId,
                NativeHistory = BranchNativeHistories.New, State = "ready", PathKind = "posix",
                ActualPath = "/fixed/clone", HostName = "clone-host"
            }
        };
        using var reported = await fixture.PostCommandRawAsync(cloneClient, projectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(cloneInstance, report.Seq));
        Assert.True(reported.IsSuccessStatusCode, await reported.Content.ReadAsStringAsync());

        var replyKey = $"act:{ReceiverKeys.ActionId(delivered.EventId)}:1";
        var replied = await fixture.SendCommandAsync<SendMessageResult>(cloneClient, projectId, CommandOperations.MessagesSend,
            new SendMessageCommand { MembershipId = clone.MembershipId, Body = "Fixed clone reply", ClientMessageId = replyKey },
            replyKey);
        Assert.Contains((await Queries.GetBranchMessagesAsync(projectId, branch, null, null)).Items,
            item => item.MessageId == replied.Data.MessageId);

        var catalog = new ReceiverModelCatalog
        {
            Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("receiver-model-settings-v1\n1:11:fixed-model1:4:high"))),
            Models = [new ReceiverModelOption { ModelId = "fixed-model", ReasoningEfforts = ["high"] }]
        };
        var sync = new ReceiverModelSettingsSync
        {
            ReceiverInstanceId = cloneInstance, Catalog = catalog, SupportsRouteOverrides = true, SupportsBranchOverrides = true
        };
        using var synced = await cloneClient.PostAsJsonAsync("/api/v1/receiver-model-settings/sync", sync, HarnessJson.Options);
        Assert.True(synced.IsSuccessStatusCode, await synced.Content.ReadAsStringAsync());
        var settings = await Admin.GetRouteModelSettingsAsync(projectId, clone.MembershipId);
        Assert.Equal(branch, settings.BranchId);
        Assert.True(settings is { Online: true, Supported: true, SessionActive: true });
        var requested = (await Admin.RequestRouteModelOverrideAsync(projectId, new RequestRouteModelOverrideCommand
        {
            MembershipId = clone.MembershipId, BranchId = branch, ExpectedConnectorId = credentials.ConnectorId,
            ExpectedCatalogVersion = catalog.Version, ExpectedRouteRevision = settings.RouteRevision,
            ModelId = "fixed-model", ReasoningEffort = "high"
        }, fixture.Options())).Data;
        var modelReceipt = new RouteModelReceipt
        {
            ProjectId = projectId, MembershipId = clone.MembershipId, SessionGeneration = workspace.Generation,
            RouteRevision = requested.RouteRevision, State = "applied", ModelId = "fixed-model", ReasoningEffort = "high"
        };
        using var confirmed = await cloneClient.PostAsJsonAsync("/api/v1/receiver-model-settings/sync",
            sync with { RouteReceipts = [modelReceipt] }, HarnessJson.Options);
        Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
        Assert.Equal("fixed-model", (await Admin.GetRouteModelSettingsAsync(projectId, clone.MembershipId, branch)).AppliedReceipt?.ModelId);

        var switched = await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = primary, ExpectedBranchRevision = created.BranchRevision, Title = "New primary"
        }, fixture.Options());
        Assert.NotEqual(primary, switched.Data.ActiveBranchId);
        var afterSwitch = Assert.Single((await Admin.GetBranchSessionsAsync(projectId)).Items,
            item => item.MembershipId == clone.MembershipId);
        Assert.Equal(branch, afterSwitch.BranchId);
        Assert.Equal(workspace.Generation, afterSwitch.Workspace.Generation);
    }

    [Fact]
    public async Task Clone_cannot_be_mentioned_from_another_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var branchA = world.Project.ActiveBranchId!.Value;
        var sourceMembership = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var clone = await Admin.CreateFriendCloneAsync(world.Project.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = branchA,
            ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options());
        var branchB = await Admin.CreateConversationBranchAsync(world.Project.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = world.Project.BranchRevision,
            ExpectedActiveBranchId = branchA,
            CreateOnly = true,
            Title = "Branch B"
        }, fixture.Options());

        var commands = fixture.GetService<ICommandService>();
        var send = new SendMessageCommand
        {
            Body = "Fixed branch message",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Mentions = [clone.Data.AgentId]
        };
        var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => commands.SendMessageAsync(
            world.Project.ProjectId, send with { BranchId = branchB.Data.Branches.Single(item => item.BranchId != branchA).BranchId }, fixture.Options()));
        Assert.Equal("NOT_FOUND", denied.Code);

        _ = await commands.SendMessageAsync(world.Project.ProjectId, send with { BranchId = branchA }, fixture.Options());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Source_launcher_handles_siblings_descendants_and_reused_names(bool chain)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var launcher = world.Developer.Client;
        var sourceInstance = Guid.NewGuid();
        await RenewReceiverAsync(launcher, sourceInstance);

        async Task<FriendCloneResult> CreateAsync(Guid membershipId, string? name = null) =>
            (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
            {
                SourceMembershipId = membershipId, BranchId = branchId,
                ExpectedBranchRevision = world.Project.BranchRevision, Name = name
            }, fixture.Options())).Data;

        async Task StartAndDeliverAsync(FriendCloneResult clone)
        {
            using var pending = await fixture.GetJsonAsync(launcher, "/api/v1/receiver-launches/pending");
            var intents = pending.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!;
            var intent = Assert.Single(intents);
            Assert.Equal(clone.AgentId, intent.AgentId);
            Assert.Equal(clone.SourceAgentId, intent.SourceAgentId);
            var instance = Guid.NewGuid();
            using var response = await launcher.PostAsJsonAsync("/api/v1/receiver-launches/claim",
                new ReceiverLaunchClaim { AgentId = clone.AgentId, SourceReceiverInstanceId = sourceInstance,
                    CloneReceiverInstanceId = instance }, HarnessJson.Options);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var claim = envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
            Assert.Equal(clone.MembershipId, claim.MembershipId);
            using var client = fixture.CreateClient(claim.AccessToken);
            await RenewReceiverAsync(client, instance);
            using var ready = await client.PostAsJsonAsync("/api/v1/receiver-launches/state",
                new ReceiverLaunchStateReport { AgentId = clone.AgentId, ReceiverInstanceId = instance,
                    State = ReceiverLaunchStates.Ready }, HarnessJson.Options);
            Assert.True(ready.IsSuccessStatusCode);
            var sent = await fixture.GetService<ICommandService>().SendMessageAsync(projectId, new SendMessageCommand
            {
                BranchId = branchId, Body = "Synthetic input", ClientMessageId = Guid.NewGuid().ToString("N"),
                Mentions = [clone.AgentId]
            }, fixture.Options());
            using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId:D}/inbox");
            var item = Assert.Single(inbox.RootElement.GetProperty("data")
                .Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items, x => x.EntityId == sent.Data.MessageId);
            var replyKey = $"act:{ReceiverKeys.ActionId(item.EventId)}:1";
            var reply = await fixture.SendCommandAsync<SendMessageResult>(client, projectId, CommandOperations.MessagesSend,
                new SendMessageCommand { MembershipId = clone.MembershipId, Body = "Synthetic reply", ClientMessageId = replyKey },
                replyKey);
            Assert.Contains((await Queries.GetBranchMessagesAsync(projectId, branchId, null, null)).Items,
                x => x.MessageId == reply.Data.MessageId && x.AuthorAgentId == clone.AgentId);
        }

        var first = await CreateAsync(source.MembershipId);
        await StartAndDeliverAsync(first);
        var second = await CreateAsync(chain ? first.MembershipId : source.MembershipId);
        await StartAndDeliverAsync(second);
        var third = await CreateAsync(chain ? second.MembershipId : source.MembershipId);
        Assert.Equal(chain ? second.AgentId : source.AgentId, third.SourceAgentId);
        await StartAndDeliverAsync(third);
        await Admin.RemoveProjectMemberAsync(projectId, second.AgentId, fixture.Options());
        var replacement = await CreateAsync(chain ? third.MembershipId : source.MembershipId, second.Name);
        Assert.NotEqual(second.AgentId, replacement.AgentId);
        await StartAndDeliverAsync(replacement);
    }

    [Fact]
    public async Task Source_connector_claims_the_clone_and_reports_its_own_ready_state()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var sourceMembership = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var clone = await Admin.CreateFriendCloneAsync(world.Project.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = world.Project.ActiveBranchId!.Value,
            ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options());

        var sourceInstance = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var request = new ReceiverLaunchClaim
        {
            AgentId = clone.Data.AgentId,
            SourceReceiverInstanceId = sourceInstance,
            CloneReceiverInstanceId = instance
        };
        using (var denied = await world.Lead.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            request, HarnessJson.Options))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var noSourceLease = await world.Developer.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            request, HarnessJson.Options))
            Assert.Equal(HttpStatusCode.Conflict, noSourceLease.StatusCode);

        await RenewReceiverAsync(world.Developer.Client, sourceInstance);
        using var claimed = await world.Developer.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            request, HarnessJson.Options);
        var claimText = await claimed.Content.ReadAsStringAsync();
        Assert.True(claimed.IsSuccessStatusCode, claimText);
        using var claimJson = JsonDocument.Parse(claimText);
        var result = claimJson.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        Assert.Equal(clone.Data.MembershipId, result.MembershipId);
        Assert.NotEqual(Guid.Empty, result.ConnectorId);
        Assert.False(string.IsNullOrEmpty(result.AccessToken));

        using var cloneClient = fixture.CreateClient(result.AccessToken);
        using (var starting = await cloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state",
            new ReceiverLaunchStateReport { AgentId = clone.Data.AgentId, ReceiverInstanceId = instance,
                State = ReceiverLaunchStates.Starting }, HarnessJson.Options))
            Assert.True(starting.IsSuccessStatusCode, await starting.Content.ReadAsStringAsync());
        var readyReport = new ReceiverLaunchStateReport { AgentId = clone.Data.AgentId, ReceiverInstanceId = instance,
            State = ReceiverLaunchStates.Ready };
        using (var noCloneLease = await cloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state",
            readyReport, HarnessJson.Options))
            Assert.Equal(HttpStatusCode.Conflict, noCloneLease.StatusCode);
        await RenewReceiverAsync(cloneClient, instance);
        using (var ready = await cloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state",
            readyReport, HarnessJson.Options))
            Assert.True(ready.IsSuccessStatusCode, await ready.Content.ReadAsStringAsync());
        async Task<int> LaunchEventCount()
        {
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            return read.QueryNoTracking<EventRecord>().Count(item =>
                item.EntityId == clone.Data.AgentId && item.Type == "receiver.clone_state_changed");
        }
        var changed = await LaunchEventCount();
        using (var replay = await cloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state",
            readyReport, HarnessJson.Options))
            replay.EnsureSuccessStatusCode();
        Assert.Equal(changed, await LaunchEventCount());

        var member = (await Queries.GetBranchMembersAsync(world.Project.ProjectId, world.Project.ActiveBranchId.Value))
            .Members.Single(item => item.AgentId == clone.Data.AgentId);
        Assert.Equal(ReceiverLaunchStates.Ready, member.CloneStartState);

        await Admin.RemoveProjectMemberAsync(world.Project.ProjectId, clone.Data.AgentId, fixture.Options());
        using var retired = await cloneClient.GetAsync("/api/v1/receiver-launches/pending");
        Assert.Equal(HttpStatusCode.Unauthorized, retired.StatusCode);
        using var reclaimed = await world.Developer.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            request, HarnessJson.Options);
        Assert.False(reclaimed.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoned_claim_requires_manual_retry_and_a_stopped_receiver(bool childStarted)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var sourceMembership = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var clone = await Admin.CreateFriendCloneAsync(world.Project.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = world.Project.ActiveBranchId!.Value,
            ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options());

        var sourceClient = world.Developer.Client;
        var sourceInstance = Guid.NewGuid();
        var oldInstance = Guid.NewGuid();
        var newInstance = Guid.NewGuid();
        Task<HttpResponseMessage> ClaimAsync(Guid instance) => sourceClient.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            new ReceiverLaunchClaim
            {
                AgentId = clone.Data.AgentId,
                SourceReceiverInstanceId = sourceInstance,
                CloneReceiverInstanceId = instance
            }, HarnessJson.Options);

        async Task<bool> IsListedAsync()
        {
            using var response = await sourceClient.GetAsync("/api/v1/receiver-launches/pending");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var intents = envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!;
            return intents.Any(intent => intent.AgentId == clone.Data.AgentId);
        }

        await RenewReceiverAsync(sourceClient, sourceInstance);
        using var firstClaim = await ClaimAsync(oldInstance);
        Assert.Equal(HttpStatusCode.OK, firstClaim.StatusCode);
        using var firstEnvelope = JsonDocument.Parse(await firstClaim.Content.ReadAsStringAsync());
        var first = firstEnvelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        using var oldCloneClient = fixture.CreateClient(first.AccessToken);
        Assert.False(await IsListedAsync());
        using (var earlyClaim = await ClaimAsync(newInstance))
            Assert.Equal(HttpStatusCode.Conflict, earlyClaim.StatusCode);

        var originalOffset = fixture.Clock.Offset;
        try
        {
            if (childStarted)
            {
                fixture.Clock.Offset = originalOffset + TimeSpan.FromMinutes(9.5);
                await RenewReceiverAsync(oldCloneClient, oldInstance);
            }

            fixture.Clock.Offset = originalOffset + TimeSpan.FromMinutes(childStarted ? 10.5 : 2);
            sourceInstance = Guid.NewGuid();
            await RenewReceiverAsync(sourceClient, sourceInstance);
            if (childStarted)
            {
                Assert.False(await IsListedAsync());
                using var leasedClaim = await ClaimAsync(newInstance);
                Assert.Equal(HttpStatusCode.Conflict, leasedClaim.StatusCode);
                fixture.Clock.Offset = originalOffset + TimeSpan.FromMinutes(12);
            }

            Assert.False(await IsListedAsync());
            using (var automatic = await ClaimAsync(newInstance))
                Assert.Equal(HttpStatusCode.Conflict, automatic.StatusCode);
            var projectId = world.Project.ProjectId;
            var branchId = world.Project.ActiveBranchId.Value;
            var workspace = (await Queries.GetBranchMembersAsync(projectId, branchId)).Members
                .Single(item => item.AgentId == clone.Data.AgentId).Workspace!;
            await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
            {
                MembershipId = clone.Data.MembershipId,
                BranchId = branchId,
                ResumeBranchSession = true,
                ExpectedGeneration = workspace.Generation,
                ExpectedRequestId = workspace.RequestId
            }, fixture.Options());
            Assert.True(await IsListedAsync());
            using (var reusedInstance = await ClaimAsync(oldInstance))
                Assert.Equal(HttpStatusCode.Conflict, reusedInstance.StatusCode);
            using var secondClaim = await ClaimAsync(newInstance);
            Assert.Equal(HttpStatusCode.OK, secondClaim.StatusCode);
            using var secondEnvelope = JsonDocument.Parse(await secondClaim.Content.ReadAsStringAsync());
            var second = secondEnvelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
            Assert.Equal(first.ConnectorId, second.ConnectorId);
            Assert.Equal(first.MembershipId, second.MembershipId);
            Assert.False(await IsListedAsync());
            using var revoked = await oldCloneClient.GetAsync("/api/v1/receiver-launches/pending");
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

            using var newCloneClient = fixture.CreateClient(second.AccessToken);
            await RenewReceiverAsync(newCloneClient, newInstance);
            using var ready = await newCloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state",
                new ReceiverLaunchStateReport { AgentId = clone.Data.AgentId, ReceiverInstanceId = newInstance,
                    State = ReceiverLaunchStates.Ready }, HarnessJson.Options);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            await Admin.RemoveProjectMemberAsync(world.Project.ProjectId, clone.Data.AgentId, fixture.Options());
            Assert.False(await IsListedAsync());
        }
        finally
        {
            fixture.Clock.Offset = originalOffset;
        }
    }

    [Theory]
    [InlineData("crash")]
    [InlineData("shutdown")]
    [InlineData("failed")]
    [InlineData("auth-failed")]
    [InlineData("workspace-failed")]
    public async Task Manual_reconnect_keeps_the_clone_and_its_inbox_after_the_source_receiver_restarts(string path)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var source = world.Developer.Client;
        var installation = Guid.NewGuid();
        var sourceInstance = Guid.NewGuid();
        await RenewReceiverAsync(source, sourceInstance, installation);
        var sourceMember = (await Queries.GetMembersAsync(projectId)).Members.Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMember.MembershipId, BranchId = branchId, ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options())).Data;

        Task<HttpResponseMessage> Claim(Guid instance) => source.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            new ReceiverLaunchClaim { AgentId = clone.AgentId, SourceReceiverInstanceId = sourceInstance, CloneReceiverInstanceId = instance }, HarnessJson.Options);
        async Task<ReceiverLaunchClaimResult> ReadClaim(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        }
        async Task<ReceiverLaunchIntent?> Pending()
        {
            using var response = await fixture.GetJsonAsync(source, "/api/v1/receiver-launches/pending");
            return response.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!
                .SingleOrDefault(intent => intent.AgentId == clone.AgentId);
        }
        async Task<bool> IsListed() => await Pending() is not null;
        Task<HttpResponseMessage> Report(HttpClient client, Guid instance, string state, string? detail = null) =>
            client.PostAsJsonAsync("/api/v1/receiver-launches/state", new ReceiverLaunchStateReport
            {
                AgentId = clone.AgentId, ReceiverInstanceId = instance, State = state, Detail = detail
            }, HarnessJson.Options);
        async Task<(long Generation, Guid? RequestId, long Cutoff)> Binding()
        {
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var member = read.QueryNoTracking<ProjectMember>().Single(item => item.MembershipId == clone.MembershipId);
            return (member.SessionGeneration, member.SessionRequestId, member.HistoryAfterEventSeq);
        }
        var previousInstance = Guid.NewGuid();
        using var initial = await Claim(previousInstance);
        var firstClaim = await ReadClaim(initial);
        using var previous = fixture.CreateClient(firstClaim.AccessToken);
        await RenewReceiverAsync(previous, previousInstance);
        using (var ready = await Report(previous, previousInstance, ReceiverLaunchStates.Ready))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.False(await IsListed());

        var workspaceFailed = path == "workspace-failed";
        if (workspaceFailed)
        {
            await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
            var member = write.Query<ProjectMember>().Single(item => item.MembershipId == clone.MembershipId);
            var requestId = Guid.NewGuid();
            member.RequestSession(requestId, null, member.HistoryAfterEventSeq, branchId, BranchSessionModes.Resume);
            member.RecordWorkspace(JsonSerializer.Serialize(new ReceiverWorkspaceReport
            {
                Generation = member.SessionGeneration, RequestId = requestId, BranchId = branchId, State = "failed",
                ErrorCode = "session_start_failed"
            }, HarnessJson.Options));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var savedBinding = await Binding();
        var expectedBinding = savedBinding;
        var input = (await fixture.GetService<ICommandService>().SendMessageAsync(projectId, new SendMessageCommand
        {
            BranchId = branchId, Body = "Synthetic queued message", ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [clone.AgentId]
        }, fixture.Options())).Data;

        var originalOffset = fixture.Clock.Offset;
        try
        {
            fixture.Clock.Offset = originalOffset + TimeSpan.FromMinutes(20);
            if (path != "crash")
            {
                var detail = path switch
                {
                    "shutdown" => "source_receiver_stopped",
                    "auth-failed" => "exit:3",
                    _ => "exit:1"
                };
                using var stopped = await Report(previous, previousInstance, ReceiverLaunchStates.Failed, detail);
                Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
                Assert.False(await IsListed());
                if (path == "shutdown") fixture.Clock.Offset = originalOffset + TimeSpan.FromMinutes(40);
            }

            sourceInstance = Guid.NewGuid();
            await RenewReceiverAsync(source, sourceInstance, installation);
            Assert.False(await IsListed());
            using (var automatic = await Claim(Guid.NewGuid()))
                Assert.Equal(HttpStatusCode.Conflict, automatic.StatusCode);
            var request = new RequestReceiverSessionCommand
            {
                MembershipId = clone.MembershipId, BranchId = branchId, ResumeBranchSession = true,
                ExpectedGeneration = savedBinding.Generation, ExpectedRequestId = savedBinding.RequestId
            };
            var stale = await Assert.ThrowsAsync<BusinessException>(() => Admin.RequestReceiverSessionAsync(projectId,
                request with { ExpectedGeneration = savedBinding.Generation + 1 }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ParticipationStale, stale.Code);
            var options = fixture.Options();
            var retry = await Admin.RequestReceiverSessionAsync(projectId, request, options);
            var replay = await Admin.RequestReceiverSessionAsync(projectId, request, options);
            Assert.Equal(retry.CommandId, replay.CommandId);
            Assert.Equal(savedBinding.Generation + (workspaceFailed ? 1 : 0), retry.Data.Generation);
            Assert.Equal(savedBinding.Cutoff, retry.Data.HistoryAfterEventSeq);
            if (workspaceFailed)
            {
                Assert.NotEqual(savedBinding.RequestId, retry.Data.RequestId);
                Assert.Equal("pending", retry.Data.State);
                Assert.Equal(BranchSessionModes.Resume, retry.Data.SessionMode);
                expectedBinding = (retry.Data.Generation, retry.Data.RequestId, savedBinding.Cutoff);
            }
            Assert.Equal(ReceiverLaunchStates.Pending, (await Queries.GetBranchMembersAsync(projectId, branchId)).Members
                .Single(member => member.AgentId == clone.AgentId).CloneStartState);

            var queued = await Pending();
            Assert.NotNull(queued);
            Assert.True(queued.UserRequested);
            using (var staleClaim = await Claim(previousInstance))
                Assert.Equal(HttpStatusCode.Conflict, staleClaim.StatusCode);
            var newInstance = Guid.NewGuid();
            using var reconnected = await Claim(newInstance);
            var nextClaim = await ReadClaim(reconnected);
            Assert.Equal((firstClaim.AgentId, firstClaim.MembershipId, firstClaim.ConnectorId, firstClaim.BranchId),
                (nextClaim.AgentId, nextClaim.MembershipId, nextClaim.ConnectorId, nextClaim.BranchId));
            Assert.False(await IsListed());
            using (var oldToken = await previous.GetAsync("/api/v1/receiver-launches/pending"))
                Assert.Equal(HttpStatusCode.Unauthorized, oldToken.StatusCode);
            using var next = fixture.CreateClient(nextClaim.AccessToken);
            await RenewReceiverAsync(next, newInstance);
            using (var ready = await Report(next, newInstance, ReceiverLaunchStates.Ready))
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            using var inbox = await fixture.GetJsonAsync(next, $"/api/v1/projects/{projectId:D}/inbox");
            var message = Assert.Single(inbox.RootElement.GetProperty("data").Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items,
                item => item.EntityId == input.MessageId);
            Assert.Equal(branchId, message.BranchId);
            Assert.Equal(expectedBinding, await Binding());
            Assert.False(await IsListed());

            await Admin.RemoveProjectMemberAsync(projectId, clone.AgentId, fixture.Options());
            Assert.False(await IsListed());
        }
        finally { fixture.Clock.Offset = originalOffset; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_retry_with_unreleased_lease_preserves_clone_cutoff_and_allows_reconnect_after_exit_report(bool workspaceFailed)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var source = world.Developer.Client;
        var sourceInstallation = Guid.NewGuid();
        var sourceInstance = Guid.NewGuid();
        var cloneInstallation = Guid.NewGuid();
        var previousInstance = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;
        await RenewReceiverAsync(source, sourceInstance, sourceInstallation, startedAt);
        var sourceMember = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMember.MembershipId, BranchId = branchId, ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options())).Data;

        Task<HttpResponseMessage> Claim(Guid instance) => source.PostAsJsonAsync("/api/v1/receiver-launches/claim",
            new ReceiverLaunchClaim { AgentId = clone.AgentId, SourceReceiverInstanceId = sourceInstance, CloneReceiverInstanceId = instance }, HarnessJson.Options);
        async Task<ReceiverLaunchClaimResult> ReadClaim(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        }
        async Task<ReceiverLaunchIntent?> Pending()
        {
            using var response = await fixture.GetJsonAsync(source, "/api/v1/receiver-launches/pending");
            return response.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!
                .SingleOrDefault(intent => intent.AgentId == clone.AgentId);
        }
        Task<HttpResponseMessage> ReportLaunch(HttpClient client, Guid instance, string state, string? detail = null) =>
            client.PostAsJsonAsync("/api/v1/receiver-launches/state", new ReceiverLaunchStateReport
            {
                AgentId = clone.AgentId, ReceiverInstanceId = instance, State = state, Detail = detail
            }, HarnessJson.Options);
        async Task<(long Generation, Guid? RequestId, long Cutoff)> Binding()
        {
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var member = read.QueryNoTracking<ProjectMember>().Single(item => item.MembershipId == clone.MembershipId);
            return (member.SessionGeneration, member.SessionRequestId, member.HistoryAfterEventSeq);
        }
        async Task ReportRouteAsync(HttpClient client, Guid instance, long seq, ReceiverWorkspaceReport workspace, string sessionState)
        {
            var report = new ReceiverReportCommand
            {
                MembershipId = clone.MembershipId, InstallationId = cloneInstallation, ReceiverInstanceId = instance,
                InstanceStartedAt = startedAt, Seq = seq, TtlSeconds = 120,
                Receiver = new ReceiverIdentity { Implementation = "clone-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                Session = sessionState, Activity = ReceiverActivities.Idle, ActivitySince = startedAt,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Capabilities = new Dictionary<string, ReceiverCapability>
                {
                    [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported }
                },
                Workspace = workspace
            };
            using var response = await fixture.PostCommandRawAsync(client, projectId, CommandOperations.ReceiversReport,
                JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instance, seq));
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        using var initial = await Claim(previousInstance);
        var firstClaim = await ReadClaim(initial);
        using var previous = fixture.CreateClient(firstClaim.AccessToken);
        await RenewReceiverAsync(previous, previousInstance, cloneInstallation, startedAt);
        using (var ready = await ReportLaunch(previous, previousInstance, ReceiverLaunchStates.Ready))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        if (workspaceFailed)
        {
            await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
            var member = write.Query<ProjectMember>().Single(item => item.MembershipId == clone.MembershipId);
            member.RequestSession(Guid.NewGuid(), null, member.HistoryAfterEventSeq, branchId, BranchSessionModes.Resume);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var initialBinding = await Binding();
        await ReportRouteAsync(previous, previousInstance, seq: 2,
            workspaceFailed
                ? new ReceiverWorkspaceReport
                {
                    BranchId = branchId, Generation = initialBinding.Generation, RequestId = initialBinding.RequestId,
                    State = "failed", ErrorCode = "native_start_failed"
                }
                : new ReceiverWorkspaceReport
                {
                    BranchId = branchId, Generation = initialBinding.Generation, RequestId = initialBinding.RequestId,
                    State = "ready", ActualPath = "D:\\fixed-clone-workspace", PathKind = "windows",
                    HostName = "fixed-clone-host", NativeHistory = BranchNativeHistories.New
                },
            workspaceFailed ? ReceiverSessionStates.None : ReceiverSessionStates.Ready);

        var offlineMessage = (await fixture.GetService<ICommandService>().SendMessageAsync(projectId, new SendMessageCommand
        {
            BranchId = branchId, Body = "Synthetic offline message while old lease is still valid",
            ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [clone.AgentId]
        }, fixture.Options())).Data;

        // While the prior lease is still live, retry-resume keeps the live lease check intact
        // and preserves the clone's inbox cutoff instead of advancing past queued messages.
        var retryWhileLeased = (await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
        {
            MembershipId = clone.MembershipId, BranchId = branchId, ResumeBranchSession = true,
            ExpectedGeneration = initialBinding.Generation, ExpectedRequestId = initialBinding.RequestId
        }, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Resume, retryWhileLeased.SessionMode);
        Assert.Equal(initialBinding.Cutoff, retryWhileLeased.HistoryAfterEventSeq);
        Assert.Null(await Pending());
        using (var leasedClaim = await Claim(Guid.NewGuid()))
            Assert.Equal(HttpStatusCode.Conflict, leasedClaim.StatusCode);
        using (var oldInbox = await fixture.GetJsonAsync(previous, $"/api/v1/projects/{projectId:D}/inbox"))
        {
            var delivered = Assert.Single(oldInbox.RootElement.GetProperty("data").Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items,
                item => item.EntityId == offlineMessage.MessageId);
            Assert.True(delivered.EventSeq > retryWhileLeased.HistoryAfterEventSeq);
        }

        // Once the exited process's failed report arrives (still before lease expiry), the lease and
        // token are revoked and the route becomes stopped while staying manual-only (no auto-pending).
        using (var failed = await ReportLaunch(previous, previousInstance, ReceiverLaunchStates.Failed, "exit:1"))
            Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        using (var revoked = await previous.GetAsync("/api/v1/receiver-launches/pending"))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Null(await Pending());
        using (var automaticClaim = await Claim(Guid.NewGuid()))
            Assert.Equal(HttpStatusCode.Conflict, automaticClaim.StatusCode);
        var stoppedMember = (await Queries.GetBranchMembersAsync(projectId, branchId)).Members
            .Single(member => member.AgentId == clone.AgentId);
        Assert.Equal(ReceiverLaunchStates.Failed, stoppedMember.CloneStartState);
        Assert.Equal(ReceiverStatuses.Stopped, stoppedMember.Receiver?.Status);

        // Manual reopen now queues the launch while preserving clone identity, resume generation, and cutoff.
        var reconnect = (await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
        {
            MembershipId = clone.MembershipId, BranchId = branchId, ResumeBranchSession = true,
            ExpectedGeneration = retryWhileLeased.Generation, ExpectedRequestId = retryWhileLeased.RequestId
        }, fixture.Options())).Data;
        Assert.Equal(retryWhileLeased.Generation, reconnect.Generation);
        Assert.Equal(retryWhileLeased.RequestId, reconnect.RequestId);
        Assert.Equal(initialBinding.Cutoff, reconnect.HistoryAfterEventSeq);
        var queuedLaunch = await Pending();
        Assert.NotNull(queuedLaunch);
        Assert.True(queuedLaunch.UserRequested);

        var newInstance = Guid.NewGuid();
        using var reclaimed = await Claim(newInstance);
        var nextClaim = await ReadClaim(reclaimed);
        Assert.Equal((firstClaim.AgentId, firstClaim.MembershipId, firstClaim.ConnectorId, firstClaim.BranchId),
            (nextClaim.AgentId, nextClaim.MembershipId, nextClaim.ConnectorId, nextClaim.BranchId));
        using var next = fixture.CreateClient(nextClaim.AccessToken);
        await RenewReceiverAsync(next, newInstance, cloneInstallation, startedAt);
        await ReportRouteAsync(next, newInstance, seq: 2, new ReceiverWorkspaceReport
        {
            BranchId = branchId, Generation = reconnect.Generation, RequestId = reconnect.RequestId,
            State = "ready", ActualPath = "D:\\fixed-clone-workspace", PathKind = "windows",
            HostName = "fixed-clone-host", NativeHistory = BranchNativeHistories.Resumed
        }, ReceiverSessionStates.Ready);
        using (var ready = await ReportLaunch(next, newInstance, ReceiverLaunchStates.Ready))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        using var inbox = await fixture.GetJsonAsync(next, $"/api/v1/projects/{projectId:D}/inbox");
        var queuedItem = Assert.Single(inbox.RootElement.GetProperty("data").Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items,
            item => item.EntityId == offlineMessage.MessageId);
        Assert.Equal(branchId, queuedItem.BranchId);
        Assert.True(queuedItem.EventSeq > (await Binding()).Cutoff);
        using var reply = await fixture.PostCommandRawAsync(next, projectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand
            {
                MembershipId = clone.MembershipId, Body = "Synthetic reply to offline message after reopen",
                ClientMessageId = $"act:e{queuedItem.EventId:N}:1"
            }, HarnessJson.Options), $"act:e{queuedItem.EventId:N}:1");
        Assert.True(reply.StatusCode == HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Online_clone_fresh_restart_still_advances_cutoff_and_keeps_live_lease()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var source = world.Developer.Client;
        var sourceInstance = Guid.NewGuid();
        var cloneInstance = Guid.NewGuid();
        var cloneInstallation = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;
        await RenewReceiverAsync(source, sourceInstance, Guid.NewGuid(), startedAt);
        var sourceMember = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMember.MembershipId, BranchId = branchId, ExpectedBranchRevision = world.Project.BranchRevision
        }, fixture.Options())).Data;

        using var claimed = await source.PostAsJsonAsync("/api/v1/receiver-launches/claim", new ReceiverLaunchClaim
        {
            AgentId = clone.AgentId, SourceReceiverInstanceId = sourceInstance, CloneReceiverInstanceId = cloneInstance
        }, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
        using var claimDoc = JsonDocument.Parse(await claimed.Content.ReadAsStringAsync());
        var claim = claimDoc.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        using var cloneClient = fixture.CreateClient(claim.AccessToken);
        await RenewReceiverAsync(cloneClient, cloneInstance, cloneInstallation, startedAt);
        using (var ready = await cloneClient.PostAsJsonAsync("/api/v1/receiver-launches/state", new ReceiverLaunchStateReport
        {
            AgentId = clone.AgentId, ReceiverInstanceId = cloneInstance, State = ReceiverLaunchStates.Ready
        }, HarnessJson.Options))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var report = new ReceiverReportCommand
        {
            MembershipId = clone.MembershipId, InstallationId = cloneInstallation, ReceiverInstanceId = cloneInstance,
            InstanceStartedAt = startedAt, Seq = 2, TtlSeconds = 120,
            Receiver = new ReceiverIdentity { Implementation = "clone-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = startedAt,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported }
            },
            Workspace = new ReceiverWorkspaceReport
            {
                BranchId = branchId, Generation = 0, RequestId = null, State = "ready",
                ActualPath = "D:\\fixed-clone-workspace", PathKind = "windows",
                HostName = "fixed-clone-host", NativeHistory = BranchNativeHistories.New
            }
        };
        using (var reported = await fixture.PostCommandRawAsync(cloneClient, projectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(cloneInstance, report.Seq)))
            Assert.True(reported.StatusCode == HttpStatusCode.OK, await reported.Content.ReadAsStringAsync());

        var priorMessage = (await fixture.GetService<ICommandService>().SendMessageAsync(projectId, new SendMessageCommand
        {
            BranchId = branchId, Body = "Synthetic message before online fresh restart",
            ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [clone.AgentId]
        }, fixture.Options())).Data;
        using var inbox = await fixture.GetJsonAsync(cloneClient, $"/api/v1/projects/{projectId:D}/inbox");
        var priorEvent = Assert.Single(inbox.RootElement.GetProperty("data").Deserialize<PageResult<InboxItemView>>(HarnessJson.Options)!.Items,
            item => item.EntityId == priorMessage.MessageId);

        var fresh = (await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
        {
            MembershipId = clone.MembershipId, BranchId = branchId, ExpectedGeneration = 0
        }, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Fresh, fresh.SessionMode);
        Assert.True(fresh.HistoryAfterEventSeq >= priorEvent.EventSeq);
        using var stillValid = await fixture.GetJsonAsync(cloneClient, $"/api/v1/projects/{projectId:D}/inbox");
        Assert.NotNull(stillValid);
        using var pending = await fixture.GetJsonAsync(source, "/api/v1/receiver-launches/pending");
        Assert.DoesNotContain(pending.RootElement.GetProperty("data").Deserialize<ReceiverLaunchIntent[]>(HarnessJson.Options)!,
            item => item.AgentId == clone.AgentId);
    }

    private async Task RenewReceiverAsync(HttpClient client, Guid instanceId, Guid? installationId = null, DateTimeOffset? startedAt = null)
    {
        using var response = await fixture.PostCommandRawAsync(client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = installationId ?? Guid.NewGuid(),
                ReceiverInstanceId = instanceId,
                InstanceStartedAt = startedAt ?? fixture.Clock.UtcNow,
                Seq = 1,
                TtlSeconds = 120
            }, HarnessJson.Options), ReceiverKeys.Renew(instanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Long_chinese_and_emoji_names_keep_the_suffix_within_the_name_limit()
    {
        foreach (var sourceName in new[] { new string('鱼', 80), string.Concat(Enumerable.Repeat("🐟", 40)) })
        {
            var world = await fixture.CreateWorldAsync(includeReviewer: false);
            var renamed = (await Admin.UpdateAgentAsync(world.Developer.Agent.AgentId,
                new UpdateAgentCommand { ExpectedVersion = world.Developer.Agent.Version, Name = sourceName }, fixture.Options())).Data;
            var sourceMembership = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
                .Single(member => member.AgentId == renamed.AgentId).MembershipId;
            var preview = await Admin.GetFriendClonePreviewAsync(world.Project.ProjectId, new FriendClonePreviewQuery
            {
                SourceMembershipId = sourceMembership,
                BranchId = world.Project.ActiveBranchId!.Value,
                ExpectedBranchRevision = world.Project.BranchRevision
            });
            Assert.True(preview.DefaultName.Length <= 80);
            Assert.EndsWith(" - 2", preview.DefaultName);
            Assert.True(preview.NameAvailable);

            var clone = await Admin.CreateFriendCloneAsync(world.Project.ProjectId, new CreateFriendCloneCommand
            {
                SourceMembershipId = sourceMembership,
                BranchId = world.Project.ActiveBranchId.Value,
                ExpectedBranchRevision = world.Project.BranchRevision
            }, fixture.Options());
            Assert.Equal(preview.DefaultName, clone.Data.Name);
            Assert.True(clone.Data.Name.Length <= 80);
        }
    }

    [Fact]
    public async Task Direct_conversation_keeps_the_original_friend_as_default_recipient()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        var sourceMembership = (await Queries.GetMembersAsync(direct.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var clone = await Admin.CreateFriendCloneAsync(direct.ProjectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = direct.ActiveBranchId!.Value,
            ExpectedBranchRevision = direct.BranchRevision
        }, fixture.Options());

        var branchMembers = await Queries.GetBranchMembersAsync(direct.ProjectId, direct.ActiveBranchId.Value);
        Assert.Contains(branchMembers.Members, member => member.AgentId == world.Developer.Agent.AgentId);
        Assert.Contains(branchMembers.Members, member => member.AgentId == clone.Data.AgentId);
        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == direct.ProjectId);
        Assert.Equal(world.Developer.Agent.AgentId, project.DirectAgentId);
        Assert.Equal("direct", project.ConversationKind);
    }

    [Fact]
    public async Task Name_is_unique_in_the_branch_and_revision_is_checked()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project;
        var branchId = project.ActiveBranchId!.Value;
        var sourceMembership = (await Queries.GetMembersAsync(project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var command = new CreateFriendCloneCommand
        {
            SourceMembershipId = sourceMembership,
            BranchId = branchId,
            ExpectedBranchRevision = project.BranchRevision,
            Name = "Fixed clone"
        };
        var first = await Admin.CreateFriendCloneAsync(project.ProjectId, command, fixture.Options());
        Assert.Equal("Fixed clone", first.Data.Name);

        var duplicate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateFriendCloneAsync(project.ProjectId, command, fixture.Options()));
        Assert.Equal("VALIDATION_ERROR", duplicate.Code);

        var stale = command with { ExpectedBranchRevision = project.BranchRevision + 1 };
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateFriendCloneAsync(project.ProjectId, stale, fixture.Options()));
        Assert.Equal("BRANCH_CONFLICT", conflict.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removed_clone_name_can_be_reused_with_new_identity(bool legacyReservation)
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project;
        var branchId = project.ActiveBranchId!.Value;
        var source = (await Queries.GetMembersAsync(project.ProjectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var previewQuery = new FriendClonePreviewQuery
        {
            SourceMembershipId = source.MembershipId, BranchId = branchId, ExpectedBranchRevision = project.BranchRevision
        };
        var create = new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId, BranchId = branchId, ExpectedBranchRevision = project.BranchRevision
        };
        var options = fixture.Options();
        var first = (await Admin.CreateFriendCloneAsync(project.ProjectId, create, options)).Data;
        var sessions = fixture.GetService<IDataSessionFactory>();
        string nameKey;
        await using (var read = await sessions.BeginReadAsync(CancellationToken.None))
            nameKey = read.QueryNoTracking<FriendCloneName>().Single(item => item.AgentId == first.AgentId).NameKey;

        await Admin.RemoveProjectMemberAsync(project.ProjectId, first.AgentId, fixture.Options());
        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            Assert.False(write.QueryNoTracking<FriendCloneName>().Any(item => item.AgentId == first.AgentId));
            if (legacyReservation)
            {
                // Simulate a clone removed by a version that left its reservation behind.
                write.Add(FriendCloneName.Create(project.ProjectId, branchId, nameKey, first.AgentId));
                await write.SaveChangesAsync(CancellationToken.None);
                await write.CommitAsync(CancellationToken.None);
            }
        }

        var preview = await Admin.GetFriendClonePreviewAsync(project.ProjectId, previewQuery);
        Assert.Equal(first.Name, preview.DefaultName);
        Assert.True(preview.NameAvailable);
        var sameName = create with { Name = first.Name };
        var second = (await Admin.CreateFriendCloneAsync(project.ProjectId, sameName, fixture.Options())).Data;
        Assert.Equal(first.Name, second.Name);
        Assert.NotEqual(first.AgentId, second.AgentId);
        Assert.NotEqual(first.MembershipId, second.MembershipId);
        Assert.NotEqual(first.ConnectorId, second.ConnectorId);
        Assert.Equal(first.AgentId, (await Admin.CreateFriendCloneAsync(project.ProjectId, create, options)).Data.AgentId);
        var duplicate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateFriendCloneAsync(project.ProjectId, sameName, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, duplicate.Code);

        await using var final = await sessions.BeginReadAsync(CancellationToken.None);
        Assert.True(final.QueryNoTracking<Agent>().Single(item => item.Id == first.AgentId).Archived);
        Assert.Equal("scope_ended", final.QueryNoTracking<FriendCloneState>().Single(item => item.AgentId == first.AgentId).StartDetail);
        Assert.Equal(second.AgentId, final.QueryNoTracking<FriendCloneName>()
            .Single(item => item.ProjectId == project.ProjectId && item.BranchId == branchId && item.NameKey == nameKey).AgentId);
    }

    [Fact]
    public async Task Branch_permissions_and_token_estimates_isolate_clones_to_their_owning_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchA = world.Project.ActiveBranchId!.Value;
        var created = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = branchA,
            ExpectedBranchRevision = world.Project.BranchRevision,
            CreateOnly = true,
            Title = "Branch B"
        }, fixture.Options())).Data;
        var branchB = created.Branches.Single(item => item.BranchId != branchA).BranchId;
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);

        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchA,
            ExpectedBranchRevision = created.BranchRevision,
            Name = "Clone A"
        }, fixture.Options())).Data;

        // Branch B permission settings exclude Branch A's clone and reject cross-branch override.
        var permsB = await Admin.GetBranchPermissionSettingsAsync(projectId, branchB);
        Assert.DoesNotContain(permsB.Members, member => member.MembershipId == clone.MembershipId);
        Assert.Equal(2, permsB.Members.Count);
        Assert.Equal(2, permsB.FollowerCount);
        var crossOverride = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.SetBranchMemberPermissionOverrideAsync(projectId, new SetBranchMemberPermissionOverrideCommand
            {
                BranchId = branchB,
                MembershipId = clone.MembershipId,
                PermissionMode = ReceiverPermissionModes.FullAccess,
                ExpectedVersion = permsB.Version
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, crossOverride.Code);

        // Owning Branch A keeps the clone in permission settings and allows overriding it.
        var permsA = await Admin.GetBranchPermissionSettingsAsync(projectId, branchA);
        Assert.Contains(permsA.Members, member => member.MembershipId == clone.MembershipId);
        Assert.Equal(3, permsA.Members.Count);
        var updatedA = (await Admin.SetBranchMemberPermissionOverrideAsync(projectId, new SetBranchMemberPermissionOverrideCommand
        {
            BranchId = branchA,
            MembershipId = clone.MembershipId,
            PermissionMode = ReceiverPermissionModes.FullAccess,
            ExpectedVersion = permsA.Version
        }, fixture.Options())).Data;
        Assert.Equal(ReceiverPermissionModes.FullAccess,
            updatedA.Members.Single(member => member.MembershipId == clone.MembershipId).OverridePermissionMode);

        // Branch B token estimates sum only ordinary members (Branch A's clone has no session on Branch B).
        var sessions = fixture.GetService<IDataSessionFactory>();
        static string RuntimeJson(DateTimeOffset at, long input, long output) => JsonSerializer.Serialize(
            new ReceiverRuntime
            {
                ObservedAt = at,
                SessionUsage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = new HarnessHub.Contracts.Telemetry.CounterValue { Value = input, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "fixed.test" },
                    OutputTokens = new HarnessHub.Contracts.Telemetry.CounterValue { Value = output, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "fixed.test" },
                    CachedInputTokens = new HarnessHub.Contracts.Telemetry.CounterValue { Value = 0, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "fixed.test" },
                    ReasoningOutputTokens = new HarnessHub.Contracts.Telemetry.CounterValue { Value = 0, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "fixed.test" }
                }
            }, HarnessJson.Options);

        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            foreach (var (agentId, connectorId, input, output) in new[]
            {
                (world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, 30L, 10L),
                (world.Developer.Agent.AgentId, world.Developer.Connector.ConnectorId, 45L, 15L)
            })
            {
                var member = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == agentId);
                member.SelectParticipationConnector(connectorId);
                var row = BranchSession.Create(projectId, agentId, member.MembershipId, branchB, connectorId, fixture.Clock.UtcNow);
                row.RequestSession(Guid.NewGuid(), null, 0, branchB);
                row.RecordRuntime(RuntimeJson(fixture.Clock.UtcNow, input, output));
                write.Add(row);
            }
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var branches = (await Queries.GetConversationBranchesAsync(projectId)).Branches;
        Assert.Equal(100, branches.Single(item => item.BranchId == branchB).EstimatedTokens);
    }

    [Fact]
    public async Task Team_project_creation_invites_direct_chat_and_role_display_counts_exclude_branch_clones()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var roleBefore = (await Admin.GetTeamRolesAsync(world.Team.TeamId)).Roles.Single(role => role.RoleKey == "developer");
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);

        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision,
            Name = "Clone Hidden From Team"
        }, fixture.Options())).Data;

        // Roles page display counts exclude temporary clones (both GET and UPDATE responses).
        var roleAfter = (await Admin.GetTeamRolesAsync(world.Team.TeamId)).Roles.Single(role => role.RoleKey == "developer");
        Assert.Equal(roleBefore.AgentCount, roleAfter.AgentCount);
        Assert.Equal(roleBefore.HolderCount, roleAfter.HolderCount);
        var updatedRole = (await Admin.UpdateTeamRoleAsync(world.Team.TeamId, "developer", new UpdateTeamRoleCommand
        {
            ExpectedVersion = roleAfter.Version,
            DisplayName = roleAfter.DisplayName,
            Prompt = "Updated developer prompt"
        }, fixture.Options())).Data;
        Assert.Equal(roleBefore.AgentCount, updatedRole.AgentCount);
        Assert.Equal(roleBefore.HolderCount, updatedRole.HolderCount);

        // Default CreateProjectAsync (MemberAgentIds == null) does not add the active branch clone.
        var defaultProject = (await Admin.CreateProjectAsync(world.Team.TeamId, new CreateProjectCommand
        {
            Name = "New group without clones"
        }, fixture.Options())).Data;
        var defaultMembers = (await Queries.GetMembersAsync(defaultProject.ProjectId)).Members;
        Assert.DoesNotContain(defaultMembers, member => member.AgentId == clone.AgentId);
        Assert.Contains(defaultMembers, member => member.AgentId == world.Developer.Agent.AgentId);

        // Explicit project creation, member additions, invites, and direct chat all reject temporary clone IDs.
        var explicitCreate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateProjectAsync(world.Team.TeamId, new CreateProjectCommand
            {
                Name = "Explicit clone group",
                MemberAgentIds = [clone.AgentId]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, explicitCreate.Code);

        var inviteCreate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
            {
                Name = "Invite clone group",
                Members = [new InviteMemberSelection { AgentId = clone.AgentId, ConnectorId = clone.ConnectorId }]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, inviteCreate.Code);

        var addMembers = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.AddProjectMembersAsync(defaultProject.ProjectId, new AddProjectMembersCommand
            {
                AgentIds = [clone.AgentId]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, addMembers.Code);

        var inviteMembers = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.InviteProjectMembersAsync(defaultProject.ProjectId, new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = clone.AgentId, ConnectorId = clone.ConnectorId }]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, inviteMembers.Code);

        var directChat = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.OpenDirectConversationAsync(clone.AgentId, new OpenDirectConversationCommand(), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, directChat.Code);
    }

    [Fact]
    public async Task Cross_branch_message_addressing_and_ambient_recipients_do_not_leak_other_branch_clones()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchA = world.Project.ActiveBranchId!.Value;
        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchA,
            ExpectedBranchRevision = world.Project.BranchRevision,
            Name = "小岚分支专属"
        }, fixture.Options())).Data;

        // In owning Branch A, addressing the clone without payload.mentions is still rejected by MessageAddressing.
        var leadMember = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Lead.Agent.AgentId);
        var branchASendKey = Guid.NewGuid().ToString("N");
        using var branchARaw = await fixture.PostCommandRawAsync(world.Lead.Client, projectId,
            CommandOperations.MessagesSend, JsonSerializer.SerializeToElement(new SendMessageCommand
            {
                MembershipId = leadMember.MembershipId,
                Body = "@小岚分支专属 请看下这里",
                ClientMessageId = branchASendKey
            }, HarnessJson.Options), branchASendKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, branchARaw.StatusCode);
        using var branchAError = JsonDocument.Parse(await branchARaw.Content.ReadAsStringAsync());
        Assert.Equal(BusinessErrorCodes.ValidationError, branchAError.RootElement.GetProperty("error").GetProperty("code").GetString());

        // Create and activate Branch B, enabling optional unmentioned group notifications.
        var branchesBefore = await Queries.GetConversationBranchesAsync(projectId);
        var created = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = branchA,
            ExpectedBranchRevision = branchesBefore.BranchRevision,
            CreateOnly = false,
            Title = "Branch B"
        }, fixture.Options())).Data;
        var branchBView = created.Branches.Single(item => item.BranchId != branchA);
        var branchB = branchBView.BranchId;
        await Admin.UpdateConversationBranchSettingsAsync(projectId, branchB, new UpdateConversationBranchSettingsCommand
        {
            ExpectedVersion = branchBView.Version,
            NotifyUnmentionedMembers = true
        }, fixture.Options());

        // In Branch B, mentioning Branch A's clone name in body without payload.mentions succeeds (does not leak clone ID).
        var branchBSendKey = Guid.NewGuid().ToString("N");
        var branchBSent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, projectId,
            CommandOperations.MessagesSend, new SendMessageCommand
            {
                MembershipId = leadMember.MembershipId,
                Body = "@小岚分支专属 仅在其他分支提及名字",
                ClientMessageId = branchBSendKey
            }, branchBSendKey);
        Assert.NotEqual(Guid.Empty, branchBSent.Data.MessageId);

        // Unmentioned desktop message in Branch B (NotifyUnmentionedMembers=true) must not include Branch A's clone in ambient_recipients.
        var commands = fixture.GetService<ICommandService>();
        var ambientMsg = await commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            BranchId = branchB,
            Body = "Branch B ambient message",
            ClientMessageId = Guid.NewGuid().ToString("N")
        }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var createdEvent = read.QueryNoTracking<EventRecord>()
            .Single(item => item.ProjectId == projectId && item.Type == "message.created" && item.EntityId == ambientMsg.Data.MessageId);
        using var payload = JsonDocument.Parse(createdEvent.PayloadJson);
        var ambientIds = payload.RootElement.GetProperty("ambient_recipients")
            .EnumerateArray()
            .Select(item => item.GetProperty("agent_id").GetGuid())
            .ToArray();
        Assert.DoesNotContain(clone.AgentId, ambientIds);
    }

    [Fact]
    public async Task Cloning_a_friend_after_role_edit_and_delete_preserves_the_copied_role_prompt()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;
        var custom = (await Admin.CreateTeamRoleAsync(
            world.Team.TeamId,
            new CreateTeamRoleCommand { DisplayName = "审查员", Prompt = "原版审查提示词", Permissions = [PermissionNames.MessagesSend, PermissionNames.RunsExecute] },
            fixture.Options())).Data;
        var assigned = (await Admin.UpdateAgentAsync(
            world.Developer.Agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = world.Developer.Agent.Version, Role = custom.RoleKey },
            fixture.Options())).Data;
        Assert.Equal("审查员", assigned.RoleDisplayName);

        // Edit then delete the role template.
        await Admin.UpdateTeamRoleAsync(
            world.Team.TeamId,
            custom.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = 1, DisplayName = "新版审查", Prompt = "修改后的模板提示词" },
            fixture.Options());
        var deleted = await Admin.DeleteTeamRoleAsync(world.Team.TeamId, custom.RoleKey, fixture.Options());
        Assert.True(deleted.Data.Ok);

        var source = (await Queries.GetMembersAsync(projectId)).Members
            .Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var preview = await Admin.GetFriendClonePreviewAsync(projectId, new FriendClonePreviewQuery
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision
        });
        Assert.Equal("审查员", preview.RoleDisplayName);
        Assert.Equal("原版审查提示词", preview.RolePrompt);

        var clone = (await Admin.CreateFriendCloneAsync(projectId, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId,
            BranchId = branchId,
            ExpectedBranchRevision = world.Project.BranchRevision,
            Name = "Deleted Role Clone"
        }, fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(clone.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        using var cloneClient = fixture.CreateClient(token);
        using var context = await fixture.GetJsonAsync(
            cloneClient,
            $"/api/v1/projects/{projectId}/participation/context?membership_id={clone.MembershipId}&branch_id={branchId}");
        var roleJson = context.RootElement.GetProperty("data").GetProperty("role");
        Assert.Equal(custom.RoleKey, roleJson.GetProperty("key").GetString());
        Assert.Equal("审查员", roleJson.GetProperty("display_name").GetString());
        Assert.Equal("原版审查提示词", roleJson.GetProperty("prompt").GetString());
    }
}
