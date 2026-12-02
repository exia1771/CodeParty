using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Events;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverWorkspaceIntentTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IDataSessionFactory Sessions => fixture.GetService<IDataSessionFactory>();
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Subscription_before_initial_read_keeps_a_commit_between_snapshot_and_first_frame()
    {
        var route = await RouteAsync();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guarded = new ControlMetadataOnly(Sessions, async () => { captured.SetResult(); await release.Task; });
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var notifier = fixture.GetService<IEventNotifier>();
            var service = new ReceiverWorkspaceService(guarded, fixture.GetService<IPrincipalAccessor>(),
                fixture.GetService<IConnectorAuthenticator>(), fixture.Clock, notifier, fixture.GetService<ReceiverInboxNotifier>(),
                fixture.GetService<ReceiverModelCatalogRefresh>());
            await using var iterator = service.ReadAsync(route.InstanceId, false, cancellation.Token).GetAsyncEnumerator(cancellation.Token);
            var first = iterator.MoveNextAsync().AsTask();
            await captured.Task.WaitAsync(cancellation.Token);
            await ChangeAsync(session => Member(session, route).RequestSession(Guid.NewGuid(), "/fixed-workspace", 0));
            notifier.Notify(EventNotifier.ReceiverWorkspaceChannel, 1);
            release.SetResult();
            Assert.True(await first.WaitAsync(cancellation.Token));
            Assert.Equal(0, Assert.Single(Assert.IsType<ReceiverWorkspaceEvent.Intents>(iterator.Current).View.Workspaces).Workspace.Generation);
            Assert.True(await iterator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token));
            Assert.Equal(1, Assert.Single(Assert.IsType<ReceiverWorkspaceEvent.Intents>(iterator.Current).View.Workspaces).Workspace.Generation);
        }
    }

    [Fact]
    public async Task Opted_in_stream_wakes_only_the_selected_recipient_after_inbox_commit()
    {
        var route = await RouteAsync();
        var world = route.World;
        var projectId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }] }, fixture.Options());
        var otherInstance = await RenewAsync(world, world.Lead);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = cancellation.Token;
        using var response = await OpenStreamAsync(route, token, inboxWake: true);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        using var legacyResponse = await OpenStreamAsync(route, token);
        using var legacyReader = new StreamReader(await legacyResponse.Content.ReadAsStreamAsync(token));
        using var otherResponse = await OpenStreamAsync(world.Lead.Client, otherInstance, token, inboxWake: true);
        using var otherReader = new StreamReader(await otherResponse.Content.ReadAsStreamAsync(token));
        Assert.NotNull(await NextFrameAsync(reader, token));
        Assert.NotNull(await NextFrameAsync(legacyReader, token));
        Assert.NotNull(await NextFrameAsync(otherReader, token));

        var wake = NextEventAsync(reader, token);
        var unrelated = NextEventAsync(otherReader, token);
        var legacy = NextEventAsync(legacyReader, token);
        var commands = fixture.GetService<ICommandService>();
        await commands.SendMessageAsync(projectId, new SendMessageCommand
        { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "Fixed untargeted message" }, fixture.Options(), token);
        var message = new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Fixed directed message",
            Mentions = [world.Developer.Agent.AgentId]
        };
        var options = fixture.Options();
        var sent = await commands.SendMessageAsync(projectId, message, options, token);
        var frame = await wake.WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.Equal("inbox_wake", frame?.Name);
        using var payload = JsonDocument.Parse(frame!.Value.Data);
        Assert.Equal(projectId, Assert.Single(payload.RootElement.EnumerateObject()).Value.GetGuid());
        Assert.Equal(projectId, payload.RootElement.GetProperty("project_id").GetGuid());
        using var inbox = await world.Developer.Client.GetAsync($"/api/v1/projects/{projectId:D}/inbox", token);
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
        using var inboxPayload = JsonDocument.Parse(await inbox.Content.ReadAsStringAsync(token));
        var items = inboxPayload.RootElement.GetProperty("data").GetProperty("items");
        Assert.Contains(items.EnumerateArray(), item => item.GetProperty("entity_id").GetGuid() == sent.Data.MessageId);

        var duplicate = NextEventAsync(reader, token);
        await commands.SendMessageAsync(projectId, message, options, token);
        await Task.Delay(150, token);
        Assert.False(duplicate.IsCompleted, "An idempotent replay sent another inbox wake.");
        Assert.False(unrelated.IsCompleted, "The directed message woke an unrelated receiver in the same project.");
        Assert.False(legacy.IsCompleted, "A receiver that did not opt in received an inbox wake.");
        cancellation.Cancel();
    }

    [Fact]
    public async Task Inbox_wake_coalesces_repeated_projects_without_writing_workspace_metadata()
    {
        var route = await RouteAsync();
        var guarded = new ControlMetadataOnly(Sessions);
        var authenticator = fixture.GetService<IConnectorAuthenticator>();
        var accessor = fixture.GetService<IPrincipalAccessor>();
        var inboxNotifier = fixture.GetService<ReceiverInboxNotifier>();
        var service = new ReceiverWorkspaceService(guarded, accessor, authenticator, fixture.Clock,
            fixture.GetService<IEventNotifier>(), inboxNotifier, fixture.GetService<ReceiverModelCatalogRefresh>());
        var principal = await authenticator.AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (accessor.Push(principal))
        {
            await using var iterator = service.ReadAsync(route.InstanceId, true, cancellation.Token).GetAsyncEnumerator(cancellation.Token);
            Assert.True(await iterator.MoveNextAsync());
            Assert.IsType<ReceiverWorkspaceEvent.Intents>(iterator.Current);
            var projectId = route.World.Project.ProjectId;
            for (var repeat = 0; repeat < 300; repeat++)
                inboxNotifier.Notify(route.World.Developer.Connector.ConnectorId, projectId);
            Assert.True(await iterator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token));
            Assert.Equal(projectId, Assert.IsType<ReceiverWorkspaceEvent.InboxWake>(iterator.Current).ProjectId);
            Assert.Equal(1, guarded.WriteTransactions);
            var next = iterator.MoveNextAsync().AsTask();
            Assert.False(next.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        }
    }

    [Fact]
    public async Task Http_stream_sends_current_state_then_control_changes_and_reconnects_without_history()
    {
        var route = await RouteAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await OpenStreamAsync(route, cancellation.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
        var initial = await NextFrameAsync(reader, cancellation.Token);
        Assert.Equal(0, Assert.Single(initial!.Workspaces).Workspace.Generation);
        var next = NextFrameAsync(reader, cancellation.Token);
        await Admin.RequestRouteModelOverrideAsync(route.World.Project.ProjectId, new RequestRouteModelOverrideCommand
        {
            MembershipId = route.MembershipId,
            ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
            ExpectedRouteRevision = 0,
            ExpectedCatalogVersion = string.Empty
        }, fixture.Options());
        var modelChange = await next.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token);
        Assert.NotNull(initial.ModelSettingsVersion);
        Assert.NotEqual(initial.ModelSettingsVersion, modelChange!.ModelSettingsVersion);
        Assert.Equal(0, Assert.Single(modelChange.Workspaces).Workspace.Generation);
        next = NextFrameAsync(reader, cancellation.Token);
        await fixture.GetService<ICommandService>().SendMessageAsync(route.World.Project.ProjectId,
            new SendMessageCommand { ClientMessageId = Guid.NewGuid().ToString("N"), Body = "synthetic ordinary chat, never a control payload" }, fixture.Options());
        await Task.Delay(150, cancellation.Token);
        Assert.False(next.IsCompleted, "Ordinary chat or idle state produced a workspace event.");
        var requested = (await Admin.RequestReceiverSessionAsync(route.World.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        var changed = await next.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token);
        Assert.Equal(requested.RequestId, Assert.Single(changed!.Workspaces).Workspace.RequestId);
        cancellation.Cancel();
        using var reconnectCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reconnect = await OpenStreamAsync(route, reconnectCancellation.Token);
        using var reconnectedReader = new StreamReader(await reconnect.Content.ReadAsStreamAsync(reconnectCancellation.Token));
        Assert.Equal(requested.Generation, Assert.Single((await NextFrameAsync(reconnectedReader, reconnectCancellation.Token))!.Workspaces).Workspace.Generation);
        reconnectCancellation.Cancel();
    }

    [Fact]
    public async Task Http_stream_closes_on_token_revocation_and_lease_replacement()
    {
        var route = await RouteAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await OpenStreamAsync(route, cancellation.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
        Assert.NotNull(await NextFrameAsync(reader, cancellation.Token));
        var next = NextFrameAsync(reader, cancellation.Token);
        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        Assert.Null(await next.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token));

        var second = await RouteAsync();
        using var leaseCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var secondResponse = await OpenStreamAsync(second, leaseCancellation.Token, inboxWake: true);
        using var secondReader = new StreamReader(await secondResponse.Content.ReadAsStreamAsync(leaseCancellation.Token));
        Assert.NotNull(await NextFrameAsync(secondReader, leaseCancellation.Token));
        var last = NextFrameAsync(secondReader, leaseCancellation.Token);
        await ChangeAsync(session => session.Query<ReceiverLease>().Single(row => row.ConnectorId == second.World.Developer.Connector.ConnectorId)
            .Accept(Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow, 1, TimeSpan.FromMinutes(2), fixture.Clock.UtcNow));
        // No control notification: the heartbeat must independently invalidate a replaced lease.
        Assert.Null(await last.WaitAsync(TimeSpan.FromSeconds(18), leaseCancellation.Token));
        leaseCancellation.Cancel();
    }

    private Task<HttpResponseMessage> OpenStreamAsync(Route route, CancellationToken token, bool inboxWake = false) =>
        OpenStreamAsync(route.World.Developer.Client, route.InstanceId, token, inboxWake);

    private static async Task<HttpResponseMessage> OpenStreamAsync(HttpClient client, Guid instanceId, CancellationToken token, bool inboxWake)
    {
        var query = inboxWake ? "&inbox_wake=true" : string.Empty;
        var response = await client.GetAsync(
            $"/api/v1/receiver-workspaces/events?receiver_instance_id={instanceId:D}{query}", HttpCompletionOption.ResponseHeadersRead, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        return response;
    }

    private static async Task<ReceiverWorkspaceIntentsView?> NextFrameAsync(StreamReader reader, CancellationToken token)
    {
        if (await NextEventAsync(reader, token) is not { } frame) return null;
        Assert.Equal("workspace_intents", frame.Name);
        using var json = JsonDocument.Parse(frame.Data);
        Assert.False(json.RootElement.TryGetProperty("data", out _));
        Assert.False(json.RootElement.TryGetProperty("messages", out _));
        return json.RootElement.Deserialize<ReceiverWorkspaceIntentsView>(HarnessJson.Options)!;
    }

    private static async Task<(string? Name, string Data)?> NextEventAsync(StreamReader reader, CancellationToken token)
    {
        string? eventName = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) eventName = line[7..];
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return (eventName, line[6..]);
        }
        return null;
    }

    [Fact]
    public async Task Current_intents_include_failed_and_new_generations_without_reading_history_or_changing_unconfigured_metadata()
    {
        var route = await RouteAsync();
        var initial = Assert.Single((await ReadAsync(route)).Workspaces);
        Assert.Equal(route.MembershipId, initial.MembershipId);
        Assert.Equal(0, initial.Workspace.Generation);
        var requestId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        await ChangeAsync(session =>
        {
            var member = Member(session, route);
            session.Add(ConversationBranch.Create(branchId, route.World.Project.ProjectId, 2, "Fixed branch", "test-admin", fixture.Clock.UtcNow));
            member.RequestSession(requestId, "/fixed-workspace", 17, branchId, "resume");
            member.RecordWorkspace(JsonSerializer.Serialize(new ReceiverWorkspaceReport
            { Generation = 1, RequestId = requestId, State = "failed", ErrorCode = "session_start_failed" }, HarnessJson.Options));
        });
        var failed = Assert.Single((await ReadAsync(route)).Workspaces).Workspace;
        Assert.Equal("failed", failed.State);
        Assert.Equal(requestId, failed.RequestId);
        Assert.Equal(branchId, failed.BranchId);
        Assert.Equal("resume", failed.SessionMode);
        Assert.Equal(17, failed.HistoryAfterEventSeq);
        await ChangeAsync(session => Member(session, route).RequestSession(Guid.NewGuid(), "/fixed-workspace", 19, branchId));

        // Durable permission reconciliation uses a write transaction, but this
        // unconfigured route must remain unchanged and may read only control metadata.
        var before = await ControlMetadataSnapshotAsync(route);
        var guard = new ControlMetadataOnly(Sessions);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var service = new ReceiverWorkspaceService(guard, fixture.GetService<IPrincipalAccessor>(),
                fixture.GetService<IConnectorAuthenticator>(), fixture.Clock, fixture.GetService<IEventNotifier>(),
                fixture.GetService<ReceiverInboxNotifier>(), fixture.GetService<ReceiverModelCatalogRefresh>());
            var latest = await service.GetAsync(route.InstanceId);
            var workspace = Assert.Single(latest.Workspaces).Workspace;
            Assert.Equal(2, workspace.Generation);
            Assert.Equal("pending", workspace.State);
            Assert.Null(workspace.Applied);
            Assert.NotEqual(requestId, workspace.RequestId);
            Assert.Equal(19, workspace.HistoryAfterEventSeq);
            Assert.Equal(0, workspace.PermissionRevision);
            Assert.Null(workspace.PermissionModeExplicit);
            Assert.Equal(route.World.Developer.Connector.ConnectorId, latest.ConnectorId);
            Assert.Equal(route.InstanceId, latest.ReceiverInstanceId);
        }
        Assert.True(guard.WriteTransactions > 0);
        Assert.Equal(before, await ControlMetadataSnapshotAsync(route));
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWorkspaceIntents);
    }

    [Fact]
    public async Task Authentication_current_instance_and_live_lease_are_required()
    {
        var route = await RouteAsync();
        using (var anonymous = await fixture.Client.GetAsync(Url(route.InstanceId))) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var other = await route.World.Lead.Client.GetAsync(Url(route.InstanceId))) Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        using (var wrong = await route.World.Developer.Client.GetAsync(Url(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using (var empty = await route.World.Developer.Client.GetAsync(Url(Guid.Empty))) Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            fixture.GetService<IReceiverWorkspaceService>().GetAsync(route.InstanceId))).Code);
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            using var expired = await route.World.Developer.Client.GetAsync(Url(route.InstanceId));
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        using var revoked = await route.World.Developer.Client.GetAsync(Url(route.InstanceId));
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Selected_connector_membership_replacement_allowlist_and_archival_are_rechecked()
    {
        var route = await RouteAsync();
        await ChangeAsync(session => Member(session, route).SelectParticipationConnector(route.World.Lead.Connector.ConnectorId));
        Assert.Empty((await ReadAsync(route)).Workspaces);
        await ChangeAsync(session => Member(session, route).SelectParticipationConnector(route.World.Developer.Connector.ConnectorId));
        await ChangeAsync(session => session.Remove(Member(session, route)));
        Assert.Empty((await ReadAsync(route)).Workspaces);
        var replacement = ProjectMember.Create(route.World.Project.ProjectId, route.World.Developer.Agent.AgentId, fixture.Clock.UtcNow, "synthetic-test");
        replacement.SelectParticipationConnector(route.World.Developer.Connector.ConnectorId);
        await ChangeAsync(session => session.Add(replacement));
        Assert.Equal(replacement.MembershipId, Assert.Single((await ReadAsync(route)).Workspaces).MembershipId);
        await ChangeAsync(session => session.Query<Connector>().Single(row => row.Id == route.World.Developer.Connector.ConnectorId)
            .RemoveProject(route.World.Project.ProjectId));
        Assert.Empty((await ReadAsync(route)).Workspaces);
        await ChangeAsync(session => session.Query<Connector>().Single(row => row.Id == route.World.Developer.Connector.ConnectorId)
            .AddProject(route.World.Project.ProjectId));
        Assert.Single((await ReadAsync(route)).Workspaces);
        await ChangeAsync(session => session.Query<Project>().Single(row => row.Id == route.World.Project.ProjectId).Archive(fixture.Clock.UtcNow));
        Assert.Empty((await ReadAsync(route)).Workspaces);
    }

    [Fact]
    public async Task A_task_route_requires_a_live_authorized_parent_membership()
    {
        var route = await RouteAsync();
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, route.World.Project.ProjectId, route.World.Developer.Agent.AgentId);
        var scopeId = Guid.NewGuid();
        await ChangeAsync(session =>
        {
            var group = session.Query<Project>().Single(row => row.Id == route.World.Project.ProjectId);
            session.Add(Project.CreateTaskConversation(scopeId, group, root.TaskId, "Synthetic task", "Synthetic description", "/fixed-workspace", fixture.Clock.UtcNow));
            var member = ProjectMember.Create(scopeId, route.World.Developer.Agent.AgentId, fixture.Clock.UtcNow, "synthetic-test");
            member.SelectParticipationConnector(route.World.Developer.Connector.ConnectorId);
            session.Add(member);
            session.Query<Connector>().Single(row => row.Id == route.World.Developer.Connector.ConnectorId).AddProject(scopeId);
        });
        Assert.Equal(2, (await ReadAsync(route)).Workspaces.Count);
        await ChangeAsync(session => session.Remove(Member(session, route)));
        Assert.Empty((await ReadAsync(route)).Workspaces);
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options())).Data.Members;
        var instance = await RenewAsync(world, world.Developer);
        return new Route(world, members.Single(row => row.AgentId == world.Developer.Agent.AgentId).MembershipId, instance);
    }

    private async Task<Guid> RenewAsync(World world, Member member)
    {
        var instance = Guid.NewGuid();
        using var renew = await fixture.PostCommandRawAsync(member.Client, world.Project.ProjectId, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            { InstallationId = Guid.NewGuid(), ReceiverInstanceId = instance, InstanceStartedAt = fixture.Clock.UtcNow, Seq = 1, TtlSeconds = 120 }, HarnessJson.Options),
            ReceiverKeys.Renew(instance, 1));
        Assert.Equal(HttpStatusCode.OK, renew.StatusCode);
        return instance;
    }

    private async Task<ReceiverWorkspaceIntentsView> ReadAsync(Route route)
    {
        using var response = await route.World.Developer.Client.GetAsync(Url(route.InstanceId));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("data").Deserialize<ReceiverWorkspaceIntentsView>(HarnessJson.Options)!;
    }

    private async Task ChangeAsync(Action<IDataSession> change)
    {
        await using var session = await Sessions.BeginWriteAsync(CancellationToken.None);
        change(session);
        await session.SaveChangesAsync(CancellationToken.None);
        await session.CommitAsync(CancellationToken.None);
    }
    private static ProjectMember Member(IDataSession session, Route route) => session.Query<ProjectMember>()
        .Single(row => row.ProjectId == route.World.Project.ProjectId && row.AgentId == route.World.Developer.Agent.AgentId);
    private static string Url(Guid instance) => $"/api/v1/receiver-workspaces?receiver_instance_id={instance:D}";
    private sealed record Route(World World, Guid MembershipId, Guid InstanceId);

    private async Task<string> ControlMetadataSnapshotAsync(Route route)
    {
        await using var session = await Sessions.BeginReadAsync(CancellationToken.None);
        return JsonSerializer.Serialize(new
        {
            Member = Member(session, route),
            Project = session.QueryNoTracking<Project>().Single(item => item.Id == route.World.Project.ProjectId),
            Branches = session.QueryNoTracking<ConversationBranch>().Where(item => item.ProjectId == route.World.Project.ProjectId)
                .OrderBy(item => item.BranchId).ToArray(),
            Routes = session.QueryNoTracking<BranchSession>().Where(item => item.MembershipId == route.MembershipId).OrderBy(item => item.Id).ToArray(),
            Overrides = session.QueryNoTracking<BranchPermissionOverride>().Where(item => item.MembershipId == route.MembershipId)
                .OrderBy(item => item.BranchId).ToArray(),
            Reports = session.QueryNoTracking<ReceiverReport>().Where(item => item.MembershipId == route.MembershipId).ToArray(),
            Lease = session.QueryNoTracking<ReceiverLease>().Single(item => item.ConnectorId == route.World.Developer.Connector.ConnectorId)
        }, HarnessJson.Options);
    }

    private sealed class ControlMetadataOnly(IDataSessionFactory inner, Func<Task>? afterFirstSnapshot = null) : IDataSessionFactory
    {
        private int transactions;
        public int WriteTransactions { get; private set; }
        public async Task<IDataSession> BeginReadAsync(CancellationToken cancellationToken) =>
            Wrap(await inner.BeginReadAsync(cancellationToken));
        public async Task<IDataSession> BeginWriteAsync(CancellationToken cancellationToken)
        {
            WriteTransactions++;
            return Wrap(await inner.BeginWriteAsync(cancellationToken));
        }
        private IDataSession Wrap(IDataSession session) =>
            new ControlSession(session, ++transactions == 1 ? afterFirstSnapshot : null);

        private sealed class ControlSession(IDataSession inner, Func<Task>? afterSnapshot) : IDataSession
        {
            private static void RequireControlType<T>() => Assert.Contains(typeof(T), new[]
            {
                typeof(ProjectMember), typeof(Project), typeof(ReceiverLease), typeof(BranchSession), typeof(ConversationBranch),
                typeof(BranchPermissionOverride), typeof(ReceiverReport), typeof(BranchRouteModelSetting), typeof(ReceiverModelSettings),
                typeof(MemberConnectorWorkspace)
            });
            public IQueryable<T> QueryNoTracking<T>() where T : class
            {
                RequireControlType<T>();
                return inner.QueryNoTracking<T>();
            }
            public IQueryable<T> Query<T>() where T : class
            {
                RequireControlType<T>();
                return inner.Query<T>();
            }
            public void Add<T>(T entity) where T : class => throw new InvalidOperationException();
            public void Remove<T>(T entity) where T : class => throw new InvalidOperationException();
            public Task SaveChangesAsync(CancellationToken cancellationToken) => inner.SaveChangesAsync(cancellationToken);
            public Task CommitAsync(CancellationToken cancellationToken) => inner.CommitAsync(cancellationToken);
            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                if (afterSnapshot is not null) await afterSnapshot();
            }
        }
    }
}
