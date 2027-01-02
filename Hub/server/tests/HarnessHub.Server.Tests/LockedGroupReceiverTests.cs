using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class LockedGroupReceiverTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Deferred_locked_group_activates_its_first_branch_with_the_first_message()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var client = world.Lead.Client;
        var lease = await RenewAsync(client);
        await RegisterProfileAsync(world.Lead.Connector.ConnectorId, lease, @"D:\Lead\Default", "windows");
        const string workspace = @"D:\Lead\NewGroup";
        var create = new CreateProjectWithInvitesCommand
        {
            Name = "Deferred locked group", LockReceivers = true, DeferInitialBranch = true,
            Members = [Selection(world.Lead, workspace)]
        };
        var created = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, create, fixture.Options())).Data;
        var project = created.ProjectId;
        Assert.Equal(Guid.Empty, created.ActiveBranchId);
        Assert.Equal(0, created.BranchRevision);
        Assert.Empty((await Queries.GetConversationBranchesAsync(project)).Branches);
        Assert.Empty((await Queries.GetMessagesAsync(project, null, null)).Items);
        using (var before = await fixture.GetJsonAsync(client, $"/api/v1/projects/{project:D}/members"))
        {
            var bound = Assert.Single(before.RootElement.GetProperty("data").GetProperty("members").EnumerateArray());
            Assert.True(!bound.TryGetProperty("workspace", out var pendingWorkspace) || pendingWorkspace.ValueKind == JsonValueKind.Null);
        }

        var send = new SendMessageCommand
        {
            StartNewBranch = true, ClientMessageId = Guid.NewGuid().ToString("N"), Body = "First group message",
            Mentions = [world.Lead.Agent.AgentId]
        };
        var options = fixture.Options();
        var rejected = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(project,
            send with { ContextBranchIds = [Guid.NewGuid()] }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, rejected.Code);
        Assert.Empty((await Queries.GetConversationBranchesAsync(project)).Branches);
        var sent = (await Commands.SendMessageAsync(project, send, options)).Data;
        var list = await Queries.GetConversationBranchesAsync(project);
        var branch = Assert.Single(list.Branches);
        Assert.True(branch.IsActive);
        Assert.Equal(sent.BranchId, list.ActiveBranchId);
        Assert.Equal(1, branch.Ordinal);
        Assert.Equal(1, list.BranchRevision);
        Assert.Equal(sent.MessageId, Assert.Single((await Queries.GetMessagesAsync(project, null, null)).Items).MessageId);
        var member = Assert.Single((await Queries.GetMembersAsync(project)).Members);
        Assert.Equal(world.Lead.Connector.ConnectorId, member.ParticipationConnectorId);
        Assert.Equal(0, member.Workspace!.Generation);
        await AssertReceiverWorkspaceAsync(client, project, member, workspace);
        Assert.Equal(sent.MessageId, (await Commands.SendMessageAsync(project, send, options)).Data.MessageId);
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);

        var legacy = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId,
            create with { Name = "Legacy locked group", DeferInitialBranch = false }, fixture.Options())).Data;
        Assert.Equal(legacy.ActiveBranchId, Assert.Single((await Queries.GetConversationBranchesAsync(legacy.ProjectId)).Branches).BranchId);
    }

    [Fact]
    public async Task Locked_group_uses_each_receivers_directory_without_inheriting_the_group_repository()
    {
        var world = await fixture.CreateWorldAsync();
        var reviewer = Assert.IsType<Member>(world.Reviewer);
        using var leadClient = world.Lead.Client;
        using var developerClient = world.Developer.Client;
        using var reviewerClient = reviewer.Client;
        var leadLease = await RenewAsync(leadClient);
        var developerLease = await RenewAsync(developerClient);
        await RegisterProfileAsync(world.Lead.Connector.ConnectorId, leadLease, @"D:\Lead\Default", "windows");
        await RegisterProfileAsync(world.Developer.Connector.ConnectorId, developerLease, "/home/work", "posix");
        // Legacy connectors that are actually present can still join without a receiver profile.
        using var presence = await fixture.GetJsonAsync(reviewerClient, "/api/v1/projects");

        const string explicitWorkspace = @"D:\Lead\Project";
        const string repository = @"C:\ThisMachine\AnotherCheckout";
        var project = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Locked group with distinct workspaces",
            Repository = repository,
            LockReceivers = true,
            Members = [Selection(world.Lead, explicitWorkspace), Selection(world.Developer), Selection(reviewer)]
        }, fixture.Options())).Data;

        Assert.True(project.ReceiversLocked);
        Assert.Equal(repository, project.Repository);
        var members = (await Queries.GetMembersAsync(project.ProjectId)).Members.ToDictionary(member => member.AgentId);
        Assert.Equal(explicitWorkspace, members[world.Lead.Agent.AgentId].Workspace!.RequestedPath);
        Assert.Equal("/home/work", members[world.Developer.Agent.AgentId].Workspace!.RequestedPath);
        Assert.Null(members[reviewer.Agent.AgentId].Workspace!.RequestedPath);
        await AssertReceiverWorkspaceAsync(leadClient, project.ProjectId, members[world.Lead.Agent.AgentId], explicitWorkspace);
        await AssertReceiverWorkspaceAsync(developerClient, project.ProjectId, members[world.Developer.Agent.AgentId], "/home/work");
        await AssertReceiverWorkspaceAsync(reviewerClient, project.ProjectId, members[reviewer.Agent.AgentId], null);

        const string exactPosixWorkspace = "/home/work/ spaced ";
        var exactProject = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Locked group with canonical POSIX directory",
            LockReceivers = true,
            Members = [Selection(world.Developer, exactPosixWorkspace)]
        }, fixture.Options())).Data;
        var exactMember = Assert.Single((await Queries.GetMembersAsync(exactProject.ProjectId)).Members);
        Assert.Equal(exactPosixWorkspace, exactMember.Workspace!.RequestedPath);
        await AssertReceiverWorkspaceAsync(developerClient, exactProject.ProjectId, exactMember, exactPosixWorkspace);

        await Admin.UpdateProjectAsync(project.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = project.Version, Repository = @"C:\ThisMachine\StillForeign" }, fixture.Options());
        await AssertReceiverWorkspaceAsync(reviewerClient, project.ProjectId, members[reviewer.Agent.AgentId], null);
    }

    [Fact]
    public async Task Locked_creation_validates_readiness_and_paths_atomically_while_legacy_creation_still_works()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var leadClient = world.Lead.Client;
        using var developerClient = world.Developer.Client;
        await RenewAsync(leadClient);
        const string name = "Failed locked creation";
        var command = new CreateProjectWithInvitesCommand
        {
            Name = name,
            Repository = @"C:\Original\Shared",
            LockReceivers = true,
            Members = [Selection(world.Lead), Selection(world.Developer)]
        };

        var unavailable = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, command, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, unavailable.Code);
        await RenewAsync(developerClient);
        var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.CreateProjectWithInvitesAsync(world.Team.TeamId,
                command with { Members = [Selection(world.Lead), Selection(world.Developer, "relative/folder")] }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        Assert.DoesNotContain((await Queries.GetProjectsAsync()).Projects, project => project.TeamId == world.Team.TeamId && project.Name == name);
        var connectors = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors;
        Assert.All(connectors, connector => Assert.Equal(new[] { world.Project.ProjectId }, connector.ProjectAllowlist));

        var legacy = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, command with { LockReceivers = false }, fixture.Options())).Data;
        Assert.False(legacy.ReceiversLocked);
        var members = (await Queries.GetMembersAsync(legacy.ProjectId)).Members;
        Assert.All(members, member => Assert.Equal(command.Repository, member.Workspace!.RequestedPath));
    }

    [Fact]
    public async Task Revoking_or_removing_a_locked_members_receiver_cannot_switch_the_group()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var leadClient = world.Lead.Client;
        using var developerClient = world.Developer.Client;
        var friendId = world.Lead.Agent.AgentId;
        var originalId = world.Lead.Connector.ConnectorId;
        await RenewAsync(leadClient);
        var replacement = await fixture.ConnectAsync(world.Lead.Agent, world.Project.ProjectId);
        using var replacementClient = replacement.Client;
        await RenewAsync(replacementClient);
        var project = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Locked receiver",
            LockReceivers = true,
            Members = [Selection(world.Lead)]
        }, fixture.Options())).Data;
        var membership = Assert.Single((await Queries.GetMembersAsync(project.ProjectId)).Members);
        var current = await Admin.GetConversationReceiverAsync(project.ProjectId, membership.MembershipId);
        Assert.Equal(originalId, Assert.Single(current.Connectors).ConnectorId);
        var set = new SetConversationReceiverCommand
        {
            MembershipId = membership.MembershipId,
            ExpectedRevision = current.Revision,
            Automatic = false,
            ConnectorId = replacement.Connector.ConnectorId
        };
        await RejectAsync(() => Admin.SetConversationReceiverAsync(project.ProjectId, set, fixture.Options()));
        await RejectAsync(() => Admin.SetConversationReceiverAsync(project.ProjectId, set with { Automatic = true, ConnectorId = null }, fixture.Options()));
        await RejectAsync(() => Admin.InviteProjectMembersAsync(project.ProjectId,
            new InviteProjectMembersCommand { Members = [Selection(replacement)] }, fixture.Options()));
        await RejectAsync(() => Admin.CreateConnectorAsync(friendId, new CreateConnectorCommand
        {
            EntryType = "acp", ProjectAllowlist = [project.ProjectId]
        }, fixture.Options()));

        await Admin.SetAgentProjectAccessAsync(project.ProjectId, friendId, new SetAgentProjectAccessCommand { Granted = true }, fixture.Options());
        using var unselected = await replacementClient.GetAsync($"/api/v1/projects/{project.ProjectId:D}/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, unselected.StatusCode);
        await Admin.RevokeConnectorAsync(originalId, fixture.Options());
        var revoked = await Admin.GetConversationReceiverAsync(project.ProjectId, membership.MembershipId);
        Assert.Equal(originalId, revoked.ConnectorId);
        Assert.NotNull(Assert.Single(revoked.Connectors).RevokedAt);
        Assert.Equal(originalId, Assert.Single((await Queries.GetMembersAsync(project.ProjectId)).Members).ParticipationConnectorId);

        await Admin.RemoveProjectMemberAsync(project.ProjectId, friendId, fixture.Options());
        await RejectAsync(() => Admin.AddProjectMembersAsync(project.ProjectId,
            new AddProjectMembersCommand { AgentIds = [friendId] }, fixture.Options()));
        await RejectAsync(() => Admin.InviteProjectMembersAsync(project.ProjectId,
            new InviteProjectMembersCommand { Members = [Selection(replacement)] }, fixture.Options()));
        Assert.Empty((await Queries.GetMembersAsync(project.ProjectId)).Members);

        await RenewAsync(developerClient);
        var added = await Admin.InviteProjectMembersAsync(project.ProjectId,
            new InviteProjectMembersCommand { Members = [Selection(world.Developer, "/new/member")] }, fixture.Options());
        var newMember = Assert.Single(added.Data.Members);
        await AssertReceiverWorkspaceAsync(developerClient, project.ProjectId, newMember, "/new/member");
    }

    [Fact]
    public async Task Unmentioned_desktop_messages_implicitly_notify_only_while_the_locked_group_has_one_friend()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var leadClient = world.Lead.Client;
        using var developerClient = world.Developer.Client;
        await RenewAsync(leadClient);
        await RenewAsync(developerClient);
        var project = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "One-friend chat",
            LockReceivers = true,
            Members = [Selection(world.Lead)]
        }, fixture.Options())).Data;
        var solo = await SendAsync(project.ProjectId, "Hello");
        Assert.Equal(1, await InboxCountAsync(leadClient, project.ProjectId, solo));

        await Admin.InviteProjectMembersAsync(project.ProjectId,
            new InviteProjectMembersCommand { Members = [Selection(world.Developer)] }, fixture.Options());
        var unmentioned = await SendAsync(project.ProjectId, "Group message");
        Assert.Equal(0, await InboxCountAsync(leadClient, project.ProjectId, unmentioned));
        Assert.Equal(0, await InboxCountAsync(developerClient, project.ProjectId, unmentioned));

        var mentioned = await SendAsync(project.ProjectId, "Directed message", [world.Developer.Agent.AgentId]);
        Assert.Equal(0, await InboxCountAsync(leadClient, project.ProjectId, mentioned));
        Assert.Equal(1, await InboxCountAsync(developerClient, project.ProjectId, mentioned));
    }

    private static InviteMemberSelection Selection(Member member, string? workspace = null) =>
        new() { AgentId = member.Agent.AgentId, ConnectorId = member.Connector.ConnectorId, WorkspacePath = workspace };

    private static async Task RejectAsync(Func<Task> operation) =>
        Assert.Equal(BusinessErrorCodes.InvalidTransition, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(operation)).Code);

    private async Task<ReceiverRenewCommand> RenewAsync(HttpClient client)
    {
        var lease = new ReceiverRenewCommand
        {
            InstallationId = Guid.NewGuid(), ReceiverInstanceId = Guid.NewGuid(),
            InstanceStartedAt = fixture.Clock.UtcNow, Seq = 1, TtlSeconds = 120
        };
        using var response = await fixture.PostCommandRawAsync(client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(lease, HarnessJson.Options), ReceiverKeys.Renew(lease.ReceiverInstanceId, lease.Seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return lease;
    }

    private async Task RegisterProfileAsync(Guid connectorId, ReceiverRenewCommand lease, string workspace, string pathKind)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var endpoint = ReceiverEndpoint.Create(connectorId);
        endpoint.Register(lease.InstallationId, lease.ReceiverInstanceId, "Receiver", workspace, pathKind, null, [workspace]);
        session.Add(endpoint);
        await session.SaveChangesAsync(CancellationToken.None);
        await session.CommitAsync(CancellationToken.None);
    }

    private async Task AssertReceiverWorkspaceAsync(HttpClient client, Guid projectId, MemberView member, string? expected)
    {
        using var response = await fixture.GetJsonAsync(client,
            $"/api/v1/projects/{projectId:D}/participation/context?membership_id={member.MembershipId:D}");
        var context = response.RootElement.GetProperty("data").Deserialize<ParticipationContextView>(HarnessJson.Options)!;
        Assert.Null(context.Project.Repository);
        Assert.Equal(expected, Assert.IsType<ReceiverWorkspaceView>(context.Workspace).RequestedPath);
    }

    private async Task<Guid> SendAsync(Guid projectId, string text, IReadOnlyList<Guid>? mentions = null) =>
        (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = text, ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = mentions
        }, fixture.Options())).Data.MessageId;

    private async Task<int> InboxCountAsync(HttpClient client, Guid projectId, Guid messageId)
    {
        using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId:D}/inbox?after=0");
        return inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Count(item => item.GetProperty("event_type").GetString() == "message.created" &&
                item.GetProperty("entity_id").GetGuid() == messageId);
    }
}
