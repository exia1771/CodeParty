using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Deleting (archiving), restoring, pinning and hiding conversations from the desktop list.</summary>
public sealed class ProjectArchiveTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public ProjectArchiveTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    private ICommandService Commands => fixture.GetService<ICommandService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Archive_and_restore_bump_the_version_and_keep_the_history()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var message = await SendAsUserAsync(projectId, "归档前的一句话");

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ArchiveProjectAsync(
            projectId,
            new ArchiveProjectCommand { ExpectedVersion = world.Project.Version + 5 },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var key = fixture.Options();
        var archived = await Admin.ArchiveProjectAsync(
            projectId,
            new ArchiveProjectCommand { ExpectedVersion = world.Project.Version },
            key);
        Assert.NotNull(archived.Data.ArchivedAt);
        Assert.Equal(world.Project.Version + 1, archived.Data.Version);

        // The same idempotency key replays the stored success although the project is now archived.
        var replay = await Admin.ArchiveProjectAsync(
            projectId,
            new ArchiveProjectCommand { ExpectedVersion = world.Project.Version },
            key);
        Assert.Equal(archived.CommandId, replay.CommandId);
        Assert.Equal(archived.Data.ArchivedAt, replay.Data.ArchivedAt);

        // A new archive request on an archived project is as unknown as any other operation.
        await AssertNotFoundAsync(() => Admin.ArchiveProjectAsync(
            projectId,
            new ArchiveProjectCommand { ExpectedVersion = archived.Data.Version },
            fixture.Options()));

        Assert.DoesNotContain((await Queries.GetProjectsAsync()).Projects, item => item.ProjectId == projectId);
        var archivedList = (await Admin.GetArchivedProjectsAsync(world.Team.TeamId)).Projects;
        var listed = Assert.Single(archivedList, item => item.ProjectId == projectId);
        Assert.Equal(archived.Data.ArchivedAt, listed.ArchivedAt);

        var restored = await Admin.RestoreProjectAsync(projectId, fixture.Options());
        Assert.Null(restored.Data.ArchivedAt);
        Assert.Equal(archived.Data.Version + 1, restored.Data.Version);
        Assert.Contains((await Queries.GetProjectsAsync()).Projects, item => item.ProjectId == projectId);
        Assert.DoesNotContain((await Admin.GetArchivedProjectsAsync(world.Team.TeamId)).Projects, item => item.ProjectId == projectId);

        // Restoring a live conversation changes nothing.
        var again = await Admin.RestoreProjectAsync(projectId, fixture.Options());
        Assert.Equal(restored.Data.Version, again.Data.Version);

        var messages = await Queries.GetMessagesAsync(projectId, null, null);
        Assert.Contains(messages.Items, item => item.MessageId == message.Data.MessageId);
    }

    [Fact]
    public async Task Archived_lists_are_newest_first_and_per_team()
    {
        var world = await fixture.CreateWorldAsync();
        var other = await fixture.CreateWorldAsync();
        var second = await Admin.CreateProjectAsync(
            world.Team.TeamId,
            new CreateProjectCommand { Name = "Second " + Guid.NewGuid().ToString("N")[..6], MemberAgentIds = [] },
            fixture.Options());

        await ArchiveAsync(world.Project);
        await Task.Delay(20);
        await ArchiveAsync(second.Data);
        await ArchiveAsync(other.Project);

        var listed = (await Admin.GetArchivedProjectsAsync(world.Team.TeamId)).Projects;
        Assert.Equal(new[] { second.Data.ProjectId, world.Project.ProjectId }, listed.Select(item => item.ProjectId).ToArray());
    }

    [Fact]
    public async Task Desktop_operations_and_reads_on_an_archived_project_answer_not_found()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var archived = await ArchiveAsync(world.Project);

        await AssertNotFoundAsync(() => Queries.GetMembersAsync(projectId));
        await AssertNotFoundAsync(() => Queries.GetSnapshotAsync(projectId));
        await AssertNotFoundAsync(() => Queries.GetMessagesAsync(projectId, null, null));
        await AssertNotFoundAsync(() => SendAsUserAsync(projectId, "不该写进去"));
        await AssertNotFoundAsync(() => Admin.UpdateProjectAsync(
            projectId,
            new UpdateProjectCommand { ExpectedVersion = archived.Version, Name = "Renamed" },
            fixture.Options()));
        await AssertNotFoundAsync(() => Admin.SetDispatchPausedAsync(
            projectId,
            new SetDispatchPausedCommand { ExpectedVersion = archived.Version, Paused = true },
            fixture.Options()));
        await AssertNotFoundAsync(() => Admin.RemoveProjectMemberAsync(projectId, world.Developer.Agent.AgentId, fixture.Options()));
        await AssertNotFoundAsync(() => Admin.SetProjectPinnedAsync(
            projectId,
            new SetProjectPinnedCommand { Pinned = true },
            fixture.Options()));
        await AssertNotFoundAsync(() => Admin.SetProjectHiddenAsync(
            projectId,
            new SetProjectHiddenCommand { Hidden = true },
            fixture.Options()));
        await AssertNotFoundAsync(async () =>
        {
            await foreach (var _ in fixture.GetService<IEventStreamService>().ReadAsync(projectId, 0))
            {
            }
        });
    }

    [Fact]
    public async Task Connectors_see_an_archived_project_as_unknown_and_get_it_back_on_restore()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await ArchiveAsync(world.Project);

        using (var projects = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/projects"))
        {
            Assert.DoesNotContain(
                projects.RootElement.GetProperty("data").GetProperty("projects").EnumerateArray(),
                item => item.GetProperty("project_id").GetGuid() == projectId);
        }

        foreach (var path in new[] { "snapshot", "messages", "members", "tasks", "inbox?after=0" })
        {
            using var read = await world.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/{path}");
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(BusinessErrorCodes.NotFound, await ErrorCodeAsync(read));
        }

        using var write = await fixture.PostCommandRawAsync(
            world.Lead.Client,
            projectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand { Body = "hidden", ClientMessageId = Guid.NewGuid().ToString("N") },
                HarnessJson.Options));
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
        Assert.Equal(BusinessErrorCodes.NotFound, await ErrorCodeAsync(write));

        using var events = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
        events.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        // The SSE endpoint commits its headers before the stream checks access (as for any unknown
        // project), so the archived project shows up as a stream that closes without a single event.
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await world.Lead.Client.SendAsync(events, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        var body = await stream.Content.ReadAsStringAsync(cancellation.Token);
        Assert.DoesNotContain("data:", body, StringComparison.Ordinal);

        // The allowlist entry stays, so a restore needs no new grant.
        await Admin.RestoreProjectAsync(projectId, fixture.Options());
        using var back = await world.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/snapshot");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
    }

    [Fact]
    public async Task A_group_with_an_active_run_cannot_be_archived()
    {
        var world = await fixture.CreateWorldAsync();
        var task = await fixture.CreateRootTaskViaProposalAsync(
            world.Lead,
            world.Project.ProjectId,
            world.Lead.Agent.AgentId,
            "Running task",
            "keeps a run active");
        _ = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

        var project = (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == world.Project.ProjectId);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ArchiveProjectAsync(
            project.ProjectId,
            new ArchiveProjectCommand { ExpectedVersion = project.Version },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ActiveRunExists, error.Code);
        Assert.Null((await Queries.GetSnapshotAsync(project.ProjectId)).Project.ArchivedAt);
    }

    [Fact]
    public async Task Pinning_keeps_its_time_and_never_changes_the_version()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;

        var pinned = await Admin.SetProjectPinnedAsync(projectId, new SetProjectPinnedCommand { Pinned = true }, fixture.Options());
        Assert.NotNull(pinned.Data.PinnedAt);
        Assert.Equal(world.Project.Version, pinned.Data.Version);

        await Task.Delay(20);
        var repeated = await Admin.SetProjectPinnedAsync(projectId, new SetProjectPinnedCommand { Pinned = true }, fixture.Options());
        Assert.Equal(pinned.Data.PinnedAt, repeated.Data.PinnedAt);
        Assert.Equal(
            pinned.Data.PinnedAt,
            (await Queries.GetProjectsAsync()).Projects.Single(item => item.ProjectId == projectId).PinnedAt);

        var unpinned = await Admin.SetProjectPinnedAsync(projectId, new SetProjectPinnedCommand { Pinned = false }, fixture.Options());
        Assert.Null(unpinned.Data.PinnedAt);
        Assert.Equal(world.Project.Version, unpinned.Data.Version);
    }

    [Fact]
    public async Task Hiding_unpins_pinning_unhides_and_neither_touches_access()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        await Admin.SetProjectPinnedAsync(projectId, new SetProjectPinnedCommand { Pinned = true }, fixture.Options());

        var hidden = await Admin.SetProjectHiddenAsync(projectId, new SetProjectHiddenCommand { Hidden = true }, fixture.Options());
        Assert.NotNull(hidden.Data.HiddenAt);
        Assert.Null(hidden.Data.PinnedAt);
        Assert.Equal(world.Project.Version, hidden.Data.Version);

        // A hidden entry is desktop list state only: the group stays listed, readable and writable.
        Assert.Contains((await Queries.GetProjectsAsync()).Projects, item => item.ProjectId == projectId && item.HiddenAt != null);
        using (var read = await world.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/snapshot"))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        _ = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            projectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "still here", ClientMessageId = Guid.NewGuid().ToString("N") });

        // Hiding again moves the stamp forward, past newer activity.
        await Task.Delay(20);
        var rehidden = await Admin.SetProjectHiddenAsync(projectId, new SetProjectHiddenCommand { Hidden = true }, fixture.Options());
        Assert.True(rehidden.Data.HiddenAt > hidden.Data.HiddenAt);

        var pinned = await Admin.SetProjectPinnedAsync(projectId, new SetProjectPinnedCommand { Pinned = true }, fixture.Options());
        Assert.NotNull(pinned.Data.PinnedAt);
        Assert.Null(pinned.Data.HiddenAt);

        await Admin.SetProjectHiddenAsync(projectId, new SetProjectHiddenCommand { Hidden = true }, fixture.Options());
        var shown = await Admin.SetProjectHiddenAsync(projectId, new SetProjectHiddenCommand { Hidden = false }, fixture.Options());
        Assert.Null(shown.Data.HiddenAt);
        Assert.Null(shown.Data.PinnedAt);
        Assert.Equal(world.Project.Version, shown.Data.Version);
    }

    [Fact]
    public async Task Opening_a_direct_conversation_restores_and_unhides_it_with_its_history()
    {
        var world = await fixture.CreateWorldAsync();
        var friendId = world.Lead.Agent.AgentId;
        var direct = await OpenDirectAsync(friendId, world.Lead.Connector.ConnectorId);
        var message = await SendAsUserAsync(direct.ProjectId, "私聊历史");

        var hidden = await Admin.SetProjectHiddenAsync(direct.ProjectId, new SetProjectHiddenCommand { Hidden = true }, fixture.Options());
        Assert.NotNull(hidden.Data.HiddenAt);
        var unhidden = await OpenDirectAsync(friendId);
        Assert.Equal(direct.ProjectId, unhidden.ProjectId);
        Assert.Null(unhidden.HiddenAt);
        Assert.Equal(direct.Version, unhidden.Version);

        var archived = await ArchiveAsync(unhidden);
        Assert.NotNull(archived.ArchivedAt);
        using (var gone = await world.Lead.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/messages"))
        {
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }

        var reopened = await OpenDirectAsync(friendId);
        Assert.Equal(direct.ProjectId, reopened.ProjectId);
        Assert.Null(reopened.ArchivedAt);
        Assert.Equal(archived.Version + 1, reopened.Version);
        Assert.Single((await Queries.GetProjectsAsync()).Projects, item => item.DirectAgentId == friendId);

        var messages = await Queries.GetMessagesAsync(direct.ProjectId, null, null);
        Assert.Contains(messages.Items, item => item.MessageId == message.Data.MessageId);
        using var back = await world.Lead.Client.GetAsync($"/api/v1/projects/{direct.ProjectId}/messages");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
    }

    [Fact]
    public async Task Deleting_a_friend_archives_its_direct_conversation_which_cannot_be_restored()
    {
        var world = await fixture.CreateWorldAsync();
        var friend = world.Developer;
        var direct = await OpenDirectAsync(friend.Agent.AgentId, friend.Connector.ConnectorId);

        await Admin.UpdateAgentAsync(
            friend.Agent.AgentId,
            new UpdateAgentCommand { ExpectedVersion = friend.Agent.Version, Archived = true },
            fixture.Options());

        Assert.DoesNotContain((await Queries.GetProjectsAsync()).Projects, item => item.ProjectId == direct.ProjectId);
        var archived = Assert.Single(
            (await Admin.GetArchivedProjectsAsync(world.Team.TeamId)).Projects,
            item => item.ProjectId == direct.ProjectId);
        Assert.Equal(direct.Version + 1, archived.Version);

        // The friend's token stops working; its connector itself is not revoked.
        using var read = await friend.Client.GetAsync("/api/v1/projects");
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Equal(BusinessErrorCodes.TokenRevoked, await ErrorCodeAsync(read));
        var connector = (await Admin.GetTeamConnectorsAsync(world.Team.TeamId)).Connectors
            .Single(item => item.ConnectorId == friend.Connector.ConnectorId);
        Assert.Null(connector.RevokedAt);

        var restore = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.RestoreProjectAsync(direct.ProjectId, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, restore.Code);

        // Group member lists keep the deleted friend for history, flagged so the desktop can leave it out.
        var member = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(item => item.AgentId == friend.Agent.AgentId);
        Assert.True(member.Archived);
    }

    private async Task<ProjectView> ArchiveAsync(ProjectView project)
    {
        var current = await CurrentAsync(project.ProjectId);
        var result = await Admin.ArchiveProjectAsync(
            project.ProjectId,
            new ArchiveProjectCommand { ExpectedVersion = current.Version },
            fixture.Options());
        return result.Data;
    }

    private async Task<ProjectView> CurrentAsync(Guid projectId) =>
        (await Queries.GetSnapshotAsync(projectId)).Project;

    private async Task<ProjectView> OpenDirectAsync(Guid agentId, Guid? connectorId = null)
    {
        var result = await Admin.OpenDirectConversationAsync(
            agentId,
            new OpenDirectConversationCommand { ConnectorId = connectorId },
            fixture.Options());
        return result.Data;
    }

    private Task<CommandResult<SendMessageResult>> SendAsUserAsync(Guid projectId, string body)
    {
        return Commands.SendMessageAsync(
            projectId,
            new SendMessageCommand { Body = body, ClientMessageId = "user-" + Guid.NewGuid().ToString("N") },
            fixture.Options());
    }

    private static async Task AssertNotFoundAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(BusinessErrorCodes.NotFound, error.Code);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
