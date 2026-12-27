using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/team-roles.md: no built-in seeds, 无角色, explicit permissions and synchronization.</summary>
public sealed class TeamRoleTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public TeamRoleTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task A_new_team_has_no_roles()
    {
        var team = await NewTeamAsync();

        var roles = (await Admin.GetTeamRolesAsync(team.TeamId)).Roles;

        Assert.Empty(roles);

        var unknown = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetTeamRolesAsync(Guid.NewGuid()));
        Assert.Equal(BusinessErrorCodes.NotFound, unknown.Code);
    }

    [Fact]
    public async Task A_friend_without_a_role_gets_the_base_permissions_and_an_empty_key()
    {
        var team = await NewTeamAsync();

        var empty = await CreateAgentAsync(team.TeamId, string.Empty);
        var missing = await CreateAgentAsync(team.TeamId, null);

        foreach (var agent in new[] { empty, missing })
        {
            Assert.Equal(string.Empty, agent.Role);
            Assert.Null(agent.RoleDisplayName);
            Assert.Equal(
                PermissionNames.BaseRolePermissions.OrderBy(item => item, StringComparer.Ordinal),
                agent.Permissions);
            Assert.Contains(PermissionNames.MessagesSend, agent.Permissions);
            Assert.Contains(PermissionNames.RunsExecute, agent.Permissions);
            Assert.DoesNotContain(PermissionNames.TasksCreate, agent.Permissions);
            Assert.DoesNotContain(PermissionNames.ReviewsSubmit, agent.Permissions);
        }

        var agents = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents;
        Assert.Equal(2, agents.Count);
        Assert.All(agents, agent => Assert.Null(agent.RoleDisplayName));
        Assert.Empty((await Admin.GetTeamRolesAsync(team.TeamId)).Roles);
    }

    [Fact]
    public async Task A_custom_role_carries_its_explicit_permissions_and_preserves_its_text()
    {
        var team = await NewTeamAsync();
        var custom = await CreateRoleAsync(team.TeamId, "  观察员  ", "只看不做", PermissionNames.MessagesSend);

        Assert.Matches("^custom-[0-9a-f]{8}$", custom.RoleKey);
        Assert.Equal("观察员", custom.DisplayName);
        Assert.Equal("只看不做", custom.Prompt);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, custom.Permissions);
        Assert.Equal(0, custom.AgentCount);
        Assert.Equal(1, custom.Version);

        var watcher = await CreateAgentAsync(team.TeamId, custom.RoleKey);
        Assert.Equal(custom.RoleKey, watcher.Role);
        Assert.Equal("观察员", watcher.RoleDisplayName);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, watcher.Permissions);

        var executor = await CreateRoleAsync(
            team.TeamId,
            "执行者",
            string.Empty,
            PermissionNames.MessagesSend,
            PermissionNames.RunsExecute);
        Assert.Equal(
            new[] { PermissionNames.MessagesSend, PermissionNames.RunsExecute },
            executor.Permissions);

        var roles = (await Admin.GetTeamRolesAsync(team.TeamId)).Roles;
        Assert.Equal(2, roles.Count);
        Assert.Equal("观察员", roles.Single(role => role.RoleKey == custom.RoleKey).DisplayName);
    }

    [Fact]
    public async Task Empty_role_clears_a_friend_and_returns_the_base_permissions()
    {
        var team = await NewTeamAsync();
        var custom = await CreateRoleAsync(team.TeamId, "观察员", string.Empty, PermissionNames.MessagesSend);
        var agent = await CreateAgentAsync(team.TeamId, custom.RoleKey);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, agent.Permissions);

        var cleared = (await Admin.UpdateAgentAsync(
            agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = agent.Version, Role = string.Empty },
            fixture.Options())).Data;
        Assert.Equal(string.Empty, cleared.Role);
        Assert.Null(cleared.RoleDisplayName);
        Assert.Equal(PermissionNames.BaseRolePermissions.OrderBy(item => item, StringComparer.Ordinal), cleared.Permissions);
        Assert.True(cleared.Version > agent.Version);

        // Omitting role keeps the no-role state while another field changes.
        var kept = (await Admin.UpdateAgentAsync(
            cleared.AgentId,
            new UpdateAgentCommand { ExpectedVersion = cleared.Version, Name = "Renamed" },
            fixture.Options())).Data;
        Assert.Equal(string.Empty, kept.Role);
        Assert.Equal(cleared.Permissions, kept.Permissions);

        var back = (await Admin.UpdateAgentAsync(
            kept.AgentId,
            new UpdateAgentCommand { ExpectedVersion = kept.Version, Role = custom.RoleKey },
            fixture.Options())).Data;
        Assert.Equal(custom.RoleKey, back.Role);
        Assert.Equal(new[] { PermissionNames.MessagesSend }, back.Permissions);
    }

    [Fact]
    public async Task A_role_the_team_does_not_define_is_rejected_but_empty_is_accepted()
    {
        var team = await NewTeamAsync();
        var other = await NewTeamAsync();
        var foreign = await CreateRoleAsync(other.TeamId, "外队", string.Empty, PermissionNames.MessagesSend);

        foreach (var role in new[] { "custom-00000000", foreign.RoleKey, "Lead", "admin" })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateAgentAsync(
                team.TeamId,
                new CreateAgentCommand { Name = "Nobody", Role = role, Responsibilities = string.Empty },
                fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.Equal("role", error.Details?["field"]);
        }

        var agent = await CreateAgentAsync(team.TeamId, string.Empty);
        var update = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateAgentAsync(
            agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = agent.Version, Role = foreign.RoleKey },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, update.Code);
        Assert.Equal("role", update.Details?["field"]);

        var stillNoRole = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents.Single(item => item.AgentId == agent.AgentId);
        Assert.Equal(string.Empty, stillNoRole.Role);
    }

    [Fact]
    public async Task Role_permissions_are_validated_against_the_active_set()
    {
        var team = await NewTeamAsync();

        async Task<string?> FieldAsync(params string[] permissions)
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateTeamRoleAsync(
                team.TeamId,
                new CreateTeamRoleCommand { DisplayName = "校验 " + Guid.NewGuid().ToString("N")[..6], Prompt = string.Empty, Permissions = permissions },
                fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            return error.Details?["field"] as string;
        }

        Assert.Equal("permissions", await FieldAsync(PermissionNames.TasksCreate));
        Assert.Equal("permissions", await FieldAsync(PermissionNames.ReviewsSubmit));
        Assert.Equal("permissions", await FieldAsync("not.a.permission"));
        Assert.Equal("permissions", await FieldAsync([null!]));
        Assert.Equal("permissions", await FieldAsync([null!, "not.a.permission"]));
        Assert.Equal("permissions", await FieldAsync(PermissionNames.MessagesSend, PermissionNames.MessagesSend));

        // An empty list is a valid role that grants nothing.
        var none = await CreateRoleAsync(team.TeamId, "无权限", string.Empty);
        Assert.Empty(none.Permissions);

        var holder = await CreateAgentAsync(team.TeamId, none.RoleKey);
        Assert.Empty(holder.Permissions);

        var rejectedUpdate = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateTeamRoleAsync(
            team.TeamId,
            none.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = none.Version, Permissions = [PermissionNames.TasksCreate] },
            fixture.Options()));
        Assert.Equal("permissions", rejectedUpdate.Details?["field"]);
    }

    [Fact]
    public async Task Role_permission_update_synchronizes_current_holders_including_archived_and_bumps_versions()
    {
        var team = await NewTeamAsync();
        var role = await CreateRoleAsync(team.TeamId, "观察员", string.Empty, PermissionNames.MessagesSend);
        var active = await CreateAgentAsync(team.TeamId, role.RoleKey);
        var archived = await CreateAgentAsync(team.TeamId, role.RoleKey);
        archived = (await Admin.UpdateAgentAsync(
            archived.AgentId,
            new UpdateAgentCommand { ExpectedVersion = archived.Version, Archived = true },
            fixture.Options())).Data;

        var updated = (await Admin.UpdateTeamRoleAsync(
            team.TeamId,
            role.RoleKey,
            new UpdateTeamRoleCommand
            {
                ExpectedVersion = role.Version,
                Permissions = [PermissionNames.MessagesSend, PermissionNames.RunsExecute]
            },
            fixture.Options())).Data;

        Assert.Equal(2, updated.Version);
        Assert.Equal(1, updated.AgentCount);
        Assert.Equal(2, updated.HolderCount);
        Assert.Equal(
            new[] { PermissionNames.MessagesSend, PermissionNames.RunsExecute },
            updated.Permissions);

        var agents = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents.ToDictionary(item => item.AgentId);
        Assert.Equal(updated.Permissions, agents[active.AgentId].Permissions);
        Assert.True(agents[active.AgentId].Version > active.Version);
        Assert.Equal(updated.Permissions, agents[archived.AgentId].Permissions);
        Assert.True(agents[archived.AgentId].Version > archived.Version);
        Assert.True(agents[archived.AgentId].Archived);

        // Renaming only never touches holders or their versions.
        var activeVersion = agents[active.AgentId].Version;
        var renamed = (await Admin.UpdateTeamRoleAsync(
            team.TeamId,
            role.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = updated.Version, DisplayName = "工匠" },
            fixture.Options())).Data;
        Assert.Equal(3, renamed.Version);
        Assert.Equal(updated.Permissions, renamed.Permissions);
        var afterRename = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents.ToDictionary(item => item.AgentId);
        Assert.Equal(activeVersion, afterRename[active.AgentId].Version);

        // Supplying the same list is a no-op for the role and its holders.
        var same = (await Admin.UpdateTeamRoleAsync(
            team.TeamId,
            role.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = renamed.Version, Permissions = updated.Permissions },
            fixture.Options())).Data;
        Assert.Equal(renamed.Version, same.Version);
        var afterSame = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents.ToDictionary(item => item.AgentId);
        Assert.Equal(activeVersion, afterSame[active.AgentId].Version);

        // Supplying the same list still repairs a holder whose explicit permissions drifted.
        var drifted = await CreateAgentAsync(team.TeamId, role.RoleKey);
        drifted = (await Admin.UpdateAgentAsync(
            drifted.AgentId,
            new UpdateAgentCommand { ExpectedVersion = drifted.Version, Permissions = [PermissionNames.MessagesSend] },
            fixture.Options())).Data;
        var resynced = (await Admin.UpdateTeamRoleAsync(
            team.TeamId,
            role.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = same.Version, Permissions = updated.Permissions },
            fixture.Options())).Data;
        Assert.Equal(same.Version, resynced.Version);
        var afterResync = (await Admin.GetTeamAgentsAsync(team.TeamId)).Agents.ToDictionary(item => item.AgentId);
        Assert.Equal(updated.Permissions, afterResync[drifted.AgentId].Permissions);
        Assert.True(afterResync[drifted.AgentId].Version > drifted.Version);

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateTeamRoleAsync(
            team.TeamId,
            role.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = 1, Prompt = "lost" },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);
    }

    [Fact]
    public async Task Role_names_and_prompts_are_validated()
    {
        var team = await NewTeamAsync();

        async Task<string?> FieldAsync(string name, string prompt, params string[] permissions)
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateTeamRoleAsync(
                team.TeamId,
                new CreateTeamRoleCommand { DisplayName = name, Prompt = prompt, Permissions = permissions },
                fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            return error.Details?["field"] as string;
        }

        Assert.Equal("display_name", await FieldAsync("   ", string.Empty, PermissionNames.MessagesSend));
        Assert.Equal("display_name", await FieldAsync(new string('名', 17), string.Empty, PermissionNames.MessagesSend));
        Assert.Equal("display_name", await FieldAsync("a\u0007b", string.Empty, PermissionNames.MessagesSend));
        Assert.Equal("prompt", await FieldAsync("长提示", new string('x', 4001), PermissionNames.MessagesSend));
        Assert.Equal("prompt", await FieldAsync("响铃", "ding\u0007", PermissionNames.MessagesSend));

        var longest = (await Admin.CreateTeamRoleAsync(
            team.TeamId,
            new CreateTeamRoleCommand
            {
                DisplayName = new string('名', 16),
                Prompt = "第一行\r\n\t第二行" + new string('x', 3991),
                Permissions = [PermissionNames.MessagesSend, PermissionNames.RunsExecute]
            },
            fixture.Options())).Data;
        Assert.Equal(16, longest.DisplayName.Length);
        Assert.Equal(4000, longest.Prompt.Length);

        Assert.Equal("display_name", await FieldAsync(new string('名', 16), string.Empty, PermissionNames.MessagesSend));

        // Names are unique per team only.
        var other = await NewTeamAsync();
        await CreateRoleAsync(other.TeamId, new string('名', 16), string.Empty, PermissionNames.MessagesSend);
    }

    [Fact]
    public async Task Roles_can_be_deleted_directly_while_assigned_friends_keep_their_copied_prompt()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        var role = await CreateRoleAsync(teamId, "临时工", "先看清单再动手", PermissionNames.MessagesSend, PermissionNames.RunsExecute);
        var active = (await Admin.CreateAgentAsync(
            teamId,
            new CreateAgentCommand { Name = "Active " + Guid.NewGuid().ToString("N")[..6], Role = role.RoleKey, Responsibilities = "补充说明" },
            fixture.Options())).Data;
        var archived = await CreateAgentAsync(teamId, role.RoleKey);
        archived = (await Admin.UpdateAgentAsync(
            archived.AgentId,
            new UpdateAgentCommand { ExpectedVersion = archived.Version, Archived = true },
            fixture.Options())).Data;
        var connector = (await Admin.CreateConnectorAsync(
            active.AgentId,
            new CreateConnectorCommand { EntryType = "http", Capabilities = ["http"], ProjectAllowlist = [], HarnessName = "roles", HarnessVersion = "1.0" },
            fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        var invited = await Admin.InviteProjectMembersAsync(
            world.Project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = active.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == active.AgentId).MembershipId;
        using var client = fixture.CreateClient(token);
        var path = $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={membershipId}";

        // Deleting a role succeeds immediately even while active and archived friends hold it.
        var deleted = await Admin.DeleteTeamRoleAsync(teamId, role.RoleKey, fixture.Options());
        Assert.True(deleted.Data.Ok);
        Assert.DoesNotContain((await Admin.GetTeamRolesAsync(teamId)).Roles, item => item.RoleKey == role.RoleKey);

        // Both active and archived friends keep their copied display name and prompt.
        var agents = (await Admin.GetTeamAgentsAsync(teamId)).Agents.ToDictionary(agent => agent.AgentId);
        Assert.Equal(role.RoleKey, agents[active.AgentId].Role);
        Assert.Equal("临时工", agents[active.AgentId].RoleDisplayName);
        Assert.Equal(role.RoleKey, agents[archived.AgentId].Role);
        Assert.Equal("临时工", agents[archived.AgentId].RoleDisplayName);

        using (var context = await fixture.GetJsonAsync(client, path))
        {
            var roleJson = context.RootElement.GetProperty("data").GetProperty("role");
            Assert.Equal(role.RoleKey, roleJson.GetProperty("key").GetString());
            Assert.Equal("临时工", roleJson.GetProperty("display_name").GetString());
            Assert.Equal("先看清单再动手", roleJson.GetProperty("prompt").GetString());
            Assert.Equal(1, roleJson.GetProperty("version").GetInt32());
        }

        // Editing the friend's name after the role template is deleted keeps the copied prompt intact.
        var renamed = (await Admin.UpdateAgentAsync(
            active.AgentId,
            new UpdateAgentCommand { ExpectedVersion = active.Version, Name = "Active Renamed" },
            fixture.Options())).Data;
        Assert.Equal("临时工", renamed.RoleDisplayName);
        using (var context = await fixture.GetJsonAsync(client, path))
        {
            Assert.Equal("先看清单再动手", context.RootElement.GetProperty("data").GetProperty("role").GetProperty("prompt").GetString());
        }

        // Clearing the friend's role clears the copied snapshot.
        var cleared = (await Admin.UpdateAgentAsync(
            renamed.AgentId,
            new UpdateAgentCommand { ExpectedVersion = renamed.Version, Role = string.Empty },
            fixture.Options())).Data;
        Assert.Equal(string.Empty, cleared.Role);
        Assert.Null(cleared.RoleDisplayName);
        using (var context = await fixture.GetJsonAsync(client, path))
        {
            Assert.Equal(System.Text.Json.JsonValueKind.Null, context.RootElement.GetProperty("data").GetProperty("role").ValueKind);
        }

        var again = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.DeleteTeamRoleAsync(teamId, role.RoleKey, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, again.Code);
    }

    [Fact]
    public async Task Creating_a_role_replays_with_the_same_idempotency_key()
    {
        var team = await NewTeamAsync();
        var options = fixture.Options();
        var command = new CreateTeamRoleCommand
        {
            DisplayName = "复读机",
            Prompt = "p",
            Permissions = [PermissionNames.MessagesSend, PermissionNames.RunsExecute]
        };

        var first = await Admin.CreateTeamRoleAsync(team.TeamId, command, options);
        var replay = await Admin.CreateTeamRoleAsync(team.TeamId, command, options);

        Assert.Equal(first.Data.RoleKey, replay.Data.RoleKey);
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Single((await Admin.GetTeamRolesAsync(team.TeamId)).Roles);

        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateTeamRoleAsync(
            team.TeamId,
            command with { DisplayName = "另一个" },
            options));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);
    }

    [Fact]
    public async Task The_participation_context_over_http_carries_the_role_before_the_extra_prompt()
    {
        var world = await fixture.CreateWorldAsync();
        var teamId = world.Team.TeamId;
        var custom = await CreateRoleAsync(
            teamId,
            "测绘师",
            "画出地图",
            PermissionNames.MessagesSend,
            PermissionNames.RunsExecute);
        var friend = (await Admin.CreateAgentAsync(
            teamId,
            new CreateAgentCommand { Name = "Mapper " + Guid.NewGuid().ToString("N")[..6], Role = custom.RoleKey, Responsibilities = "只画北边" },
            fixture.Options())).Data;
        var connector = (await Admin.CreateConnectorAsync(
            friend.AgentId,
            new CreateConnectorCommand { EntryType = "http", Capabilities = ["http"], ProjectAllowlist = [], HarnessName = "roles", HarnessVersion = "1.0" },
            fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        var invited = await Admin.InviteProjectMembersAsync(
            world.Project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = friend.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == friend.AgentId).MembershipId;
        Assert.Equal("测绘师", invited.Data.Members.Single(item => item.AgentId == friend.AgentId).RoleDisplayName);
        using var client = fixture.CreateClient(token);
        var path = $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={membershipId}";

        using (var context = await fixture.GetJsonAsync(client, path))
        {
            var data = context.RootElement.GetProperty("data");
            var role = data.GetProperty("role");
            Assert.Equal(custom.RoleKey, role.GetProperty("key").GetString());
            Assert.Equal("测绘师", role.GetProperty("display_name").GetString());
            Assert.Equal("画出地图", role.GetProperty("prompt").GetString());
            Assert.Equal(1, role.GetProperty("version").GetInt32());
            Assert.Equal("只画北边", data.GetProperty("agent_preferences").GetString());

            var names = data.EnumerateObject().Select(property => property.Name).ToList();
            Assert.True(names.IndexOf("role") < names.IndexOf("agent_preferences"));
        }

        await Admin.UpdateTeamRoleAsync(
            teamId,
            custom.RoleKey,
            new UpdateTeamRoleCommand { ExpectedVersion = 1, DisplayName = "总测绘师", Prompt = "画出整张地图" },
            fixture.Options());

        // Editing the role does not overwrite the copy captured when the friend was assigned.
        using (var context = await fixture.GetJsonAsync(client, path))
        {
            var role = context.RootElement.GetProperty("data").GetProperty("role");
            Assert.Equal("测绘师", role.GetProperty("display_name").GetString());
            Assert.Equal("画出地图", role.GetProperty("prompt").GetString());
            Assert.Equal(1, role.GetProperty("version").GetInt32());
        }

        // A friend assigned after the edit copies the updated role prompt, and deleting the role keeps both copies usable.
        var lateFriend = (await Admin.CreateAgentAsync(
            teamId,
            new CreateAgentCommand { Name = "LateMapper " + Guid.NewGuid().ToString("N")[..6], Role = custom.RoleKey, Responsibilities = string.Empty },
            fixture.Options())).Data;
        var lateConnector = (await Admin.CreateConnectorAsync(
            lateFriend.AgentId,
            new CreateConnectorCommand { EntryType = "http", Capabilities = ["http"], ProjectAllowlist = [], HarnessName = "roles", HarnessVersion = "1.0" },
            fixture.Options())).Data;
        var lateToken = (await Admin.IssueAccessTokenAsync(lateConnector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token!;
        var lateInvited = await Admin.InviteProjectMembersAsync(
            world.Project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = lateFriend.AgentId, ConnectorId = lateConnector.ConnectorId }]
            },
            fixture.Options());
        var lateMembershipId = lateInvited.Data.Members.Single(item => item.AgentId == lateFriend.AgentId).MembershipId;
        using var lateClient = fixture.CreateClient(lateToken);
        var latePath = $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={lateMembershipId}";

        var deleted = await Admin.DeleteTeamRoleAsync(teamId, custom.RoleKey, fixture.Options());
        Assert.True(deleted.Data.Ok);

        using (var context = await fixture.GetJsonAsync(client, path))
        {
            var role = context.RootElement.GetProperty("data").GetProperty("role");
            Assert.Equal("测绘师", role.GetProperty("display_name").GetString());
            Assert.Equal("画出地图", role.GetProperty("prompt").GetString());
            Assert.Equal(1, role.GetProperty("version").GetInt32());
        }

        using (var lateContext = await fixture.GetJsonAsync(lateClient, latePath))
        {
            var role = lateContext.RootElement.GetProperty("data").GetProperty("role");
            Assert.Equal("总测绘师", role.GetProperty("display_name").GetString());
            Assert.Equal("画出整张地图", role.GetProperty("prompt").GetString());
            Assert.Equal(2, role.GetProperty("version").GetInt32());
        }
    }

    private async Task<TeamView> NewTeamAsync()
    {
        var team = await Admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Roles " + Guid.NewGuid().ToString("N")[..8] },
            fixture.Options());
        return team.Data;
    }

    private async Task<TeamRoleView> CreateRoleAsync(
        Guid teamId,
        string displayName,
        string prompt,
        params string[] permissions)
    {
        var role = await Admin.CreateTeamRoleAsync(
            teamId,
            new CreateTeamRoleCommand { DisplayName = displayName, Prompt = prompt, Permissions = permissions },
            fixture.Options());
        return role.Data;
    }

    private async Task<AgentAdminView> CreateAgentAsync(Guid teamId, string? role)
    {
        var agent = await Admin.CreateAgentAsync(
            teamId,
            new CreateAgentCommand
            {
                Name = "Friend " + Guid.NewGuid().ToString("N")[..8],
                Role = role,
                Responsibilities = string.Empty
            },
            fixture.Options());
        return agent.Data;
    }
}
