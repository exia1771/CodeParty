using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>"好友怎么称呼你": the team's user call name, project.user_call_name and author_name of user messages.</summary>
public sealed class UserCallNameTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Call_name_is_trimmed_cleared_and_idempotent()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        Assert.Null(await TeamCallNameAsync(teamId));

        var command = new UpdateUserCallNameCommand { CallName = "  Synthetic Ming  " };
        var options = fixture.Options();
        var set = await Admin.UpdateUserCallNameAsync(teamId, command, options);
        Assert.Equal(teamId, set.Data.TeamId);
        Assert.Equal("Synthetic Ming", set.Data.CallName);
        Assert.Equal("Synthetic Ming", await TeamCallNameAsync(teamId));

        var replay = await Admin.UpdateUserCallNameAsync(teamId, command, options);
        Assert.Equal(set.CommandId, replay.CommandId);
        Assert.Equal("Synthetic Ming", replay.Data.CallName);
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = "Other" }, options));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);

        var unchanged = await Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = "Synthetic Ming" }, fixture.Options());
        Assert.Equal("Synthetic Ming", unchanged.Data.CallName);

        var blank = await Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = "   " }, fixture.Options());
        Assert.Null(blank.Data.CallName);
        Assert.Null(await TeamCallNameAsync(teamId));

        await Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = "阿明" }, fixture.Options());
        Assert.Equal("阿明", await TeamCallNameAsync(teamId));
        var cleared = await Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = null }, fixture.Options());
        Assert.Null(cleared.Data.CallName);
        Assert.Null(await TeamCallNameAsync(teamId));

        // Exactly the maximum length after trimming is accepted.
        var longest = new string('x', 24);
        Assert.Equal(longest, (await Admin.UpdateUserCallNameAsync(teamId,
            new UpdateUserCallNameCommand { CallName = " " + longest + " " }, fixture.Options())).Data.CallName);
    }

    [Theory]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("Synthetic@Ming")]
    [InlineData("Synthetic\nMing")]
    [InlineData("Synthetic\rMing")]
    [InlineData("Synthetic\tMing")]
    [InlineData("Synthetic\u0007Ming")]
    [InlineData("Synthetic\u2028Ming")]
    public async Task Invalid_call_names_are_rejected_without_changing_the_stored_name(string value)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        await Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = "Kept" }, fixture.Options());

        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateUserCallNameAsync(teamId, new UpdateUserCallNameCommand { CallName = value }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        Assert.Contains("call_name", error.Message);
        Assert.Equal("Kept", await TeamCallNameAsync(teamId));
    }

    [Fact]
    public async Task Unknown_team_is_not_found_and_connectors_cannot_set_the_name()
    {
        var unknown = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateUserCallNameAsync(Guid.NewGuid(), new UpdateUserCallNameCommand { CallName = "Nobody" }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.NotFound, unknown.Code);

        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = "Forged" }, fixture.Options()));
        }
        Assert.Null(await TeamCallNameAsync(world.Team.TeamId));
    }

    [Fact]
    public async Task Project_views_carry_the_team_call_name()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var other = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        Assert.Null((await ProjectAsync(projectId)).UserCallName);

        await Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = "Synthetic Ming" }, fixture.Options());

        Assert.Equal("Synthetic Ming", (await ProjectAsync(projectId)).UserCallName);
        Assert.Null((await ProjectAsync(other.Project.ProjectId)).UserCallName);
        Assert.Equal("Synthetic Ming", (await Queries.GetSnapshotAsync(projectId)).Project.UserCallName);
        var updated = await Admin.UpdateProjectAsync(projectId, new UpdateProjectCommand
        {
            ExpectedVersion = (await ProjectAsync(projectId)).Version,
            Name = "Synthetic renamed group"
        }, fixture.Options());
        Assert.Equal("Synthetic Ming", updated.Data.UserCallName);

        // Connector discovery over HTTP (what receivers read as project.user_call_name).
        using var projects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects");
        var wire = projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray()
            .Single(item => item.GetProperty("project_id").GetGuid() == projectId);
        Assert.Equal("Synthetic Ming", wire.GetProperty("user_call_name").GetString());
    }

    [Fact]
    public async Task User_messages_are_authored_by_the_call_name_and_friend_messages_keep_the_friend_name()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }]
        }, fixture.Options());

        var before = await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "Synthetic user message before", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        Assert.Null((await Queries.GetMessageAsync(projectId, before.Data.MessageId)).AuthorName);

        await Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = "Synthetic Ming" }, fixture.Options());
        var user = await Commands.SendMessageAsync(projectId, new SendMessageCommand
        { Body = "Synthetic user message", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var membershipId = (await Queries.GetMembersAsync(projectId)).Members.Single(item => item.AgentId == world.Lead.Agent.AgentId).MembershipId;
        var harness = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, projectId, CommandOperations.MessagesSend, new SendMessageCommand
        {
            Body = "Synthetic Harness message", ClientMessageId = Guid.NewGuid().ToString("N"), MembershipId = membershipId
        });
        var userId = user.Data.MessageId;
        var harnessId = harness.Data.MessageId;
        var leadName = world.Lead.Agent.Name;

        // Desktop paths: message list, snapshot, single message, search.
        var page = (await Queries.GetMessagesAsync(projectId, null, null)).Items;
        Assert.Equal("Synthetic Ming", page.Single(item => item.MessageId == userId).AuthorName);
        Assert.Equal("Synthetic Ming", page.Single(item => item.MessageId == before.Data.MessageId).AuthorName);
        Assert.Equal(leadName, page.Single(item => item.MessageId == harnessId).AuthorName);
        var recent = (await Queries.GetSnapshotAsync(projectId)).RecentMessages;
        Assert.Equal("Synthetic Ming", recent.Single(item => item.MessageId == userId).AuthorName);
        Assert.Equal(leadName, recent.Single(item => item.MessageId == harnessId).AuthorName);
        Assert.Equal("Synthetic Ming", (await Queries.GetMessageAsync(projectId, userId)).AuthorName);
        var hits = (await Queries.SearchMessagesAsync(projectId, "Synthetic", null)).Items;
        Assert.Equal("Synthetic Ming", hits.Single(item => item.MessageId == userId).AuthorName);
        Assert.Equal(leadName, hits.Single(item => item.MessageId == harnessId).AuthorName);
        var context = await Queries.GetMessageContextAsync(projectId, userId, false, null);
        Assert.Equal("Synthetic Ming", context.Items.Single(item => item.MessageId == userId).AuthorName);

        // Receiver paths: the connector's message read and participation context.
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var read = await Queries.GetMessageAsync(projectId, userId);
            Assert.Equal("Synthetic Ming", read.AuthorName);
            Assert.Null(read.AuthorAgentId);
            Assert.Equal(leadName, (await Queries.GetMessageAsync(projectId, harnessId)).AuthorName);

            var participation = await Queries.GetParticipationContextAsync(projectId, membershipId);
            Assert.Equal("Synthetic Ming", participation.Project.UserCallName);
            Assert.All(participation.Messages.Where(item => item.AuthorAgentId is null),
                item => Assert.Equal("Synthetic Ming", item.AuthorName));
            Assert.All(participation.Messages.Where(item => item.AuthorAgentId == world.Lead.Agent.AgentId),
                item => Assert.Equal(leadName, item.AuthorName));
        }

        await Admin.UpdateUserCallNameAsync(world.Team.TeamId, new UpdateUserCallNameCommand { CallName = null }, fixture.Options());
        Assert.Null((await Queries.GetMessageAsync(projectId, userId)).AuthorName);
        Assert.Equal(leadName, (await Queries.GetMessageAsync(projectId, harnessId)).AuthorName);
    }

    private async Task<string?> TeamCallNameAsync(Guid teamId) =>
        (await Admin.GetTeamsAsync()).Teams.Single(team => team.TeamId == teamId).UserCallName;

    private async Task<ProjectView> ProjectAsync(Guid projectId) =>
        (await Queries.GetProjectsAsync()).Projects.Single(project => project.ProjectId == projectId);
}
