using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class AutomaticParticipationTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public AutomaticParticipationTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Empty_allowlist_connector_can_authenticate_but_sees_no_projects()
    {
        var (_, agent) = await CreateAgentAsync("developer");
        var connector = await CreateConnectorAsync(agent, Array.Empty<Guid>());
        var token = await IssueTokenAsync(connector);
        using var client = fixture.CreateClient(token);
        using var projects = await fixture.GetJsonAsync(client, "/api/v1/projects");

        Assert.Empty(projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray());
        using var project = await client.GetAsync($"/api/v1/projects/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, project.StatusCode);
    }

    [Fact]
    public async Task Create_group_with_invites_is_atomic()
    {
        var (team, owner) = await CreateAgentAsync("lead");
        var (_, worker) = await CreateAgentAsync("developer", team.TeamId);
        var connector = await CreateConnectorAsync(worker, Array.Empty<Guid>());

        var created = await Admin.CreateProjectWithInvitesAsync(
            team.TeamId,
            new CreateProjectWithInvitesCommand
            {
                Name = "Atomic group " + Guid.NewGuid().ToString("N")[..8],
                DefaultBranch = "main",
                Members =
                [
                    new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = connector.ConnectorId }
                ]
            },
            fixture.Options());

        var members = await fixture.GetService<IQueryService>().GetMembersAsync(created.Data.ProjectId);
        var member = Assert.Single(members.Members, item => item.AgentId == worker.AgentId);
        Assert.NotEqual(Guid.Empty, member.MembershipId);
        Assert.Equal(connector.ConnectorId, member.ParticipationConnectorId);

        var connectors = await Admin.GetTeamConnectorsAsync(team.TeamId);
        Assert.Contains(
            created.Data.ProjectId,
            connectors.Connectors.Single(item => item.ConnectorId == connector.ConnectorId).ProjectAllowlist);
    }

    [Fact]
    public async Task Invite_is_atomic_and_selects_a_single_connector()
    {
        var (project, owner) = await CreateWorldAgentAsync();
        var (team, worker) = await CreateAgentAsync("developer", owner.TeamId);
        var connector = await CreateConnectorAsync(worker, Array.Empty<Guid>());
        var token = await IssueTokenAsync(connector);

        var invited = await Admin.InviteProjectMembersAsync(
            project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());

        var member = Assert.Single(invited.Data.Members, item => item.AgentId == worker.AgentId);
        Assert.NotEqual(Guid.Empty, member.MembershipId);
        Assert.Equal(connector.ConnectorId, member.ParticipationConnectorId);

        var connectors = await Admin.GetTeamConnectorsAsync(team.TeamId);
        Assert.Contains(project.ProjectId, connectors.Connectors.Single(item => item.ConnectorId == connector.ConnectorId).ProjectAllowlist);

        using var client = fixture.CreateClient(token);
        using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{project.ProjectId}/inbox?after=0");
        Assert.NotEmpty(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray());

        var again = await Admin.InviteProjectMembersAsync(
            project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        Assert.Single(again.Data.Members, item => item.AgentId == worker.AgentId);

        var other = await CreateConnectorAsync(worker, Array.Empty<Guid>());
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.InviteProjectMembersAsync(
                project.ProjectId,
                new InviteProjectMembersCommand
                {
                    Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = other.ConnectorId }]
                },
                fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, conflict.Code);
    }

    [Fact]
    public async Task Context_receipt_and_result_route_use_the_current_membership()
    {
        var (project, owner) = await CreateWorldAgentAsync();
        var (_, worker) = await CreateAgentAsync("developer", owner.TeamId);
        var connector = await CreateConnectorAsync(worker, Array.Empty<Guid>());
        var token = await IssueTokenAsync(connector);
        var invited = await Admin.InviteProjectMembersAsync(
            project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == worker.AgentId).MembershipId;
        using var client = fixture.CreateClient(token);

        using var context = await fixture.GetJsonAsync(
            client,
            $"/api/v1/projects/{project.ProjectId}/participation/context?membership_id={membershipId}");
        var data = context.RootElement.GetProperty("data");
        Assert.Equal(membershipId, data.GetProperty("membership_id").GetGuid());
        Assert.Equal(connector.ConnectorId, data.GetProperty("connector_id").GetGuid());
        Assert.Equal(project.ProjectId, data.GetProperty("project").GetProperty("project_id").GetGuid());
        var contextVersion = data.GetProperty("context_version").GetString();

        var receipt = await fixture.SendCommandAsync<ParticipationReceiptView>(
            client,
            project.ProjectId,
            CommandOperations.ParticipationReceipt,
            new ParticipationReceiptCommand
            {
                MembershipId = membershipId,
                ContextVersion = contextVersion!,
                State = "loaded"
            });
        Assert.Equal(membershipId, receipt.Data.MembershipId);

        using var members = await fixture.GetJsonAsync(
            client,
            $"/api/v1/projects/{project.ProjectId}/members");
        var member = Assert.Single(
            members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray(),
            item => item.GetProperty("agent_id").GetGuid() == worker.AgentId);
        Assert.Equal("loaded", member.GetProperty("participation_state").GetString());
        Assert.Equal(membershipId, member.GetProperty("membership_id").GetGuid());

        var message = await fixture.SendCommandAsync<SendMessageResult>(
            client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "loaded context",
                ClientMessageId = "auto-" + Guid.NewGuid().ToString("N"),
                MembershipId = membershipId
            });
        Assert.NotEqual(Guid.Empty, message.Data.MessageId);

        using var missingMembership = await fixture.PostCommandRawAsync(
            client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand
                {
                    Body = "missing generation",
                    ClientMessageId = "auto-missing-" + Guid.NewGuid().ToString("N")
                },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Conflict, missingMembership.StatusCode);
        Assert.Equal("PARTICIPATION_STALE", await ErrorCodeAsync(missingMembership));
    }

    [Fact]
    public async Task Reinvite_creates_a_new_generation_and_old_context_is_stale()
    {
        var (project, owner) = await CreateWorldAgentAsync();
        var (_, worker) = await CreateAgentAsync("developer", owner.TeamId);
        var firstConnector = await CreateConnectorAsync(worker, Array.Empty<Guid>());
        var first = await Admin.InviteProjectMembersAsync(
            project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = firstConnector.ConnectorId }]
            },
            fixture.Options());
        var firstMembership = first.Data.Members.Single(item => item.AgentId == worker.AgentId).MembershipId;

        await Admin.RemoveProjectMemberAsync(project.ProjectId, worker.AgentId, fixture.Options());
        var secondConnector = await CreateConnectorAsync(worker, Array.Empty<Guid>());
        var token = await IssueTokenAsync(secondConnector);
        var second = await Admin.InviteProjectMembersAsync(
            project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.AgentId, ConnectorId = secondConnector.ConnectorId }]
            },
            fixture.Options());
        var secondMembership = second.Data.Members.Single(item => item.AgentId == worker.AgentId).MembershipId;
        Assert.NotEqual(firstMembership, secondMembership);

        using var client = fixture.CreateClient(token);
        using var stale = await client.GetAsync(
            $"/api/v1/projects/{project.ProjectId}/participation/context?membership_id={firstMembership}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("PARTICIPATION_STALE", await ErrorCodeAsync(stale));
    }

    private async Task<(ProjectView Project, AgentAdminView Owner)> CreateWorldAgentAsync()
    {
        var team = await Admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Auto team " + Guid.NewGuid().ToString("N")[..8] },
            fixture.Options());
        await fixture.EnsureRoleAsync(team.Data.TeamId, "lead");
        var owner = await Admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand
            {
                Name = "Owner " + Guid.NewGuid().ToString("N")[..8],
                Role = "lead",
                Responsibilities = "owner"
            },
            fixture.Options());
        var project = await Admin.CreateProjectAsync(
            team.Data.TeamId,
            new CreateProjectCommand
            {
                Name = "Auto project " + Guid.NewGuid().ToString("N")[..8],
                DefaultBranch = "main",
                MemberAgentIds = [owner.Data.AgentId]
            },
            fixture.Options());
        return (project.Data, owner.Data);
    }

    private async Task<(TeamView Team, AgentAdminView Agent)> CreateAgentAsync(string role, Guid? teamId = null)
    {
        var team = teamId is null
            ? (await Admin.CreateTeamAsync(
                new CreateTeamCommand { Name = "Auto team " + Guid.NewGuid().ToString("N")[..8] },
                fixture.Options())).Data
            : (await Admin.GetTeamsAsync()).Teams.Single(item => item.TeamId == teamId.Value);
        await fixture.EnsureRoleAsync(team.TeamId, role);
        var agent = await Admin.CreateAgentAsync(
            team.TeamId,
            new CreateAgentCommand
            {
                Name = role + " " + Guid.NewGuid().ToString("N")[..8],
                Role = role,
                Responsibilities = "automatic participation"
            },
            fixture.Options());
        return (team, agent.Data);
    }

    private Task<ConnectorView> CreateConnectorAsync(AgentAdminView agent, IReadOnlyList<Guid> allowlist)
    {
        return Admin.CreateConnectorAsync(
            agent.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                Capabilities = ["http"],
                ProjectAllowlist = allowlist,
                HarnessName = "auto-test",
                HarnessVersion = "1.0"
            },
            fixture.Options()).ContinueWith(task => task.Result.Data);
    }

    private Task<string> IssueTokenAsync(ConnectorView connector)
    {
        return Admin.IssueAccessTokenAsync(
            connector.ConnectorId,
            new IssueAccessTokenCommand(),
            fixture.Options()).ContinueWith(task => task.Result.Data.Token!);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
