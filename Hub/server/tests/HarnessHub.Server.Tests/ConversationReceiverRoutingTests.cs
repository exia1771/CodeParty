using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ConversationReceiverRoutingTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Switching_the_group_receiver_moves_only_its_access_and_preserves_chat_history()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var originalClient = world.Developer.Client;
        var originalConnectorId = world.Developer.Connector.ConnectorId;
        var friendId = world.Developer.Agent.AgentId;
        var groupId = world.Project.ProjectId;
        var groupMember = Assert.Single((await Admin.InviteProjectMembersAsync(groupId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = friendId, ConnectorId = originalConnectorId }]
            }, fixture.Options())).Data.Members, member => member.AgentId == friendId);
        var direct = await OpenDirectAsync(world.Developer);
        var directMember = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);

        const string workspace = @"D:\Office\Repo";
        var branchId = await SetWorkspaceAsync(groupId, workspace);
        var originalLease = await RenewReceiverAsync(originalClient);
        var previousMessage = await SendAsync(groupId, "Fixed input sent before switching", friendId, branchId);
        var previousSeq = await InboxSequenceAsync(originalClient, groupId, previousMessage);
        var previousIntent = await ReadIntentAsync(originalClient, originalLease.ReceiverInstanceId, groupId);
        await ReportReadyAsync(originalClient, originalLease, previousIntent);

        var (replacement, replacementToken) = await AddReceiverAsync(friendId, "Office Windows", workspace);
        using var replacementClient = fixture.CreateClient(replacementToken);
        var replacementLease = await RenewReceiverAsync(replacementClient);
        Assert.Equal("Office Windows", replacement.DisplayName);
        Assert.Equal(workspace, replacement.LocalWorkspaceRoot);

        var initial = await Admin.GetConversationReceiverAsync(groupId, groupMember.MembershipId, branchId);
        Assert.False(initial.Automatic);
        Assert.Equal(originalConnectorId, initial.ConnectorId);
        Assert.Equal(2, initial.Connectors.Count);
        var change = new SetConversationReceiverCommand
        {
            MembershipId = groupMember.MembershipId,
            ExpectedRevision = initial.Revision,
            Automatic = false,
            ConnectorId = replacement.ConnectorId,
            BranchId = branchId
        };
        var wrongFriend = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.SetConversationReceiverAsync(groupId, change with { ConnectorId = world.Lead.Connector.ConnectorId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, wrongFriend.Code);
        var switched = (await Admin.SetConversationReceiverAsync(groupId, change, fixture.Options())).Data;
        Assert.Equal(groupMember.MembershipId, switched.MembershipId);
        Assert.Equal(replacement.ConnectorId, switched.ConnectorId);
        Assert.True(switched.Revision > initial.Revision);

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.SetConversationReceiverAsync(groupId, change with { ConnectorId = originalConnectorId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var currentDirect = await Admin.GetConversationReceiverAsync(direct.ProjectId, directMember.MembershipId);
        Assert.Equal(originalConnectorId, currentDirect.ConnectorId);
        await AssertSnapshotAccessAsync(originalClient, groupId, HttpStatusCode.NotFound);
        await AssertSnapshotAccessAsync(originalClient, direct.ProjectId, HttpStatusCode.OK);
        await AssertSnapshotAccessAsync(replacementClient, groupId, HttpStatusCode.OK);
        await AssertSnapshotAccessAsync(replacementClient, direct.ProjectId, HttpStatusCode.NotFound);
        Assert.Equal("Fixed input sent before switching", (await Queries.GetMessageAsync(groupId, previousMessage)).Body);

        var nextMessage = await SendAsync(groupId, "Fixed input sent after switching", friendId, branchId);
        var nextSeq = await InboxSequenceAsync(replacementClient, groupId, nextMessage);
        var intent = await ReadIntentAsync(replacementClient, replacementLease.ReceiverInstanceId, groupId);
        Assert.Equal(groupMember.MembershipId, intent.MembershipId);
        Assert.Equal(branchId, intent.Workspace.BranchId);
        Assert.Equal(workspace, intent.Workspace.RequestedPath);
        Assert.Equal(BranchSessionModes.Fresh, intent.Workspace.SessionMode);
        Assert.NotEqual(previousIntent.Workspace.RequestId, intent.Workspace.RequestId);
        Assert.InRange(intent.Workspace.HistoryAfterEventSeq, previousSeq, nextSeq - 1);
    }

    [Theory]
    [InlineData(@"C:\Office\Repo", "c:/office/repo/Feature", @"C:\Office\Re")]
    [InlineData(@"\\Office\Share\Repo", @"\\office\share\repo\Feature", @"\\Office\Share\Re")]
    public async Task Automatic_routing_uses_the_viewed_branch_folder_and_a_live_receiver(
        string root, string workspace, string misleadingPrefix)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var originalClient = world.Developer.Client;
        var friendId = world.Developer.Agent.AgentId;
        var direct = await OpenDirectAsync(world.Developer);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        var primary = direct.ActiveBranchId!.Value;
        var prepared = (await Admin.CreateConversationBranchAsync(direct.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = primary, ExpectedBranchRevision = direct.BranchRevision, CreateOnly = true
        }, fixture.Options())).Data;
        var branchId = Assert.Single(prepared.Branches, branch => branch.BranchId != primary).BranchId;
        await SetWorkspaceAsync(direct.ProjectId, workspace, branchId);
        var (matching, token) = await AddReceiverAsync(friendId, "Office Windows", root);
        var (lookalike, lookalikeToken) = await AddReceiverAsync(friendId, "Lookalike", misleadingPrefix);
        using var matchingClient = fixture.CreateClient(token);
        using var lookalikeClient = fixture.CreateClient(lookalikeToken);
        var matchingLease = await RenewReceiverAsync(matchingClient);
        await RenewReceiverAsync(lookalikeClient);

        var selected = await SetAutomaticAsync(direct.ProjectId, member.MembershipId, branchId);
        Assert.True(selected.Automatic);
        Assert.Null(selected.Reason);
        Assert.Equal(matching.ConnectorId, selected.ConnectorId);
        Assert.True(Assert.Single(selected.Connectors, candidate => candidate.ConnectorId == lookalike.ConnectorId).IsReceiverOnline);
        var primarySelection = await Admin.GetConversationReceiverAsync(direct.ProjectId, member.MembershipId, primary);
        Assert.Equal("workspace_required", primarySelection.Reason);
        Assert.Null(primarySelection.ConnectorId);

        var messageId = await SendAsync(direct.ProjectId, "Fixed direct input routed by workspace", null, branchId);
        var seq = await InboxSequenceAsync(matchingClient, direct.ProjectId, messageId);
        var intent = await ReadIntentAsync(matchingClient, matchingLease.ReceiverInstanceId, direct.ProjectId);
        Assert.Equal(branchId, intent.Workspace.BranchId);
        Assert.Equal(workspace, intent.Workspace.RequestedPath);
        Assert.True(intent.Workspace.HistoryAfterEventSeq < seq);
        await AssertSnapshotAccessAsync(originalClient, direct.ProjectId, HttpStatusCode.NotFound);
        await AssertSnapshotAccessAsync(lookalikeClient, direct.ProjectId, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null, true, false, "workspace_required")]
    [InlineData(@"C:\Office\RepoElse\Feature", true, false, "no_match")]
    [InlineData(@"C:\Office\Repo\..\Feature", true, false, "no_match")]
    [InlineData(@"C:\Office\Repo\Feature", false, false, "offline")]
    [InlineData(@"C:\Office\Repo\Feature", true, true, "ambiguous")]
    public async Task Automatic_routing_explains_why_a_directed_message_cannot_start(
        string? workspace, bool online, bool ambiguous, string reason)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var originalClient = world.Developer.Client;
        var friendId = world.Developer.Agent.AgentId;
        var direct = await OpenDirectAsync(world.Developer);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        var branchId = workspace is null ? direct.ActiveBranchId!.Value : await SetWorkspaceAsync(direct.ProjectId, workspace);
        var (candidate, token) = await AddReceiverAsync(friendId, "Office Windows", @"C:\Office\Repo");
        using var candidateClient = fixture.CreateClient(token);
        var lease = await RenewReceiverAsync(candidateClient);
        if (ambiguous)
        {
            var (_, secondToken) = await AddReceiverAsync(friendId, "Second office Windows", @"C:\Office\Repo");
            using var secondClient = fixture.CreateClient(secondToken);
            await RenewReceiverAsync(secondClient);
        }

        var originalOffset = fixture.Clock.Offset;
        if (!online) fixture.Clock.Offset += TimeSpan.FromSeconds(lease.TtlSeconds + 1);
        try
        {
            var selected = await SetAutomaticAsync(direct.ProjectId, member.MembershipId, branchId);
            Assert.Null(selected.ConnectorId);
            Assert.Equal(reason, selected.Reason);
            Assert.Equal(online, Assert.Single(selected.Connectors, item => item.ConnectorId == candidate.ConnectorId).IsReceiverOnline);

            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                SendAsync(direct.ProjectId, "Fixed direct input without a receiver", null, branchId));
            Assert.Equal(BusinessErrorCodes.ParticipationConflict, error.Code);
            Assert.Equal(reason, Assert.IsType<string>(error.Details!["reason"]));
            var branch = Assert.Single((await Queries.GetConversationBranchesAsync(direct.ProjectId)).Branches, item => item.BranchId == branchId);
            Assert.False(branch.WorkspaceFolderLocked);
        }
        finally
        {
            fixture.Clock.Offset = originalOffset;
        }
    }

    [Fact]
    public async Task A_changed_folder_without_a_match_never_reaches_the_former_native_session()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var originalClient = world.Developer.Client;
        var direct = await OpenDirectAsync(world.Developer);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        const string matchingFolder = @"C:\Office\Repo";
        const string privateFolder = @"C:\Office\RepoElse\Private";
        var branchId = await SetWorkspaceAsync(direct.ProjectId, matchingFolder);
        var (candidate, token) = await AddReceiverAsync(member.AgentId, "Office Windows", matchingFolder);
        using var candidateClient = fixture.CreateClient(token);
        var lease = await RenewReceiverAsync(candidateClient);
        var selected = await SetAutomaticAsync(direct.ProjectId, member.MembershipId, branchId);
        Assert.Equal(candidate.ConnectorId, selected.ConnectorId);
        await Admin.ReopenConversationBranchSessionsAsync(direct.ProjectId, branchId, fixture.Options());
        var firstIntent = await ReadIntentAsync(candidateClient, lease.ReceiverInstanceId, direct.ProjectId);
        await ReportReadyAsync(candidateClient, lease, firstIntent);

        await SetWorkspaceAsync(direct.ProjectId, privateFolder, branchId);

        var current = await Admin.GetConversationReceiverAsync(direct.ProjectId, member.MembershipId, branchId);
        Assert.Equal("no_match", current.Reason);
        Assert.Null(current.ConnectorId);
        var remainingIntents = await ReadIntentsAsync(candidateClient, lease.ReceiverInstanceId);
        Assert.DoesNotContain(remainingIntents, item => item.ProjectId == direct.ProjectId);
        using var context = await candidateClient.GetAsync(
            $"/api/v1/projects/{direct.ProjectId:D}/participation/context?membership_id={member.MembershipId:D}&branch_id={branchId:D}");
        Assert.Equal(HttpStatusCode.Conflict, context.StatusCode);
    }

    private async Task<ProjectView> OpenDirectAsync(Member friend) => (await Admin.OpenDirectConversationAsync(friend.Agent.AgentId,
        new OpenDirectConversationCommand { ConnectorId = friend.Connector.ConnectorId }, fixture.Options())).Data;

    private async Task<Guid> SetWorkspaceAsync(Guid projectId, string path, Guid? branchId = null)
    {
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        var branch = Assert.Single(branches.Branches, item => item.BranchId == (branchId ?? branches.ActiveBranchId));
        await Admin.UpdateConversationBranchSettingsAsync(projectId, branch.BranchId,
            new UpdateConversationBranchSettingsCommand { ExpectedVersion = branch.Version, WorkspacePath = path }, fixture.Options());
        return branch.BranchId;
    }

    private async Task<(ConnectorView Connector, string Token)> AddReceiverAsync(Guid agentId, string name, string root)
    {
        var connector = (await Admin.CreateConnectorAsync(agentId,
            new CreateConnectorCommand { EntryType = "acp", ProjectAllowlist = [], DisplayName = name, LocalWorkspaceRoot = root },
            fixture.Options())).Data;
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token;
        return (connector, Assert.IsType<string>(token));
    }

    private async Task<ConversationReceiverView> SetAutomaticAsync(Guid projectId, Guid membershipId, Guid branchId)
    {
        var initial = await Admin.GetConversationReceiverAsync(projectId, membershipId, branchId);
        return (await Admin.SetConversationReceiverAsync(projectId, new SetConversationReceiverCommand
        {
            MembershipId = membershipId, ExpectedRevision = initial.Revision, Automatic = true, BranchId = branchId
        }, fixture.Options())).Data;
    }

    private async Task<Guid> SendAsync(Guid projectId, string body, Guid? friendId, Guid branchId) =>
        (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = body, ClientMessageId = Guid.NewGuid().ToString("N"), BranchId = branchId,
            Mentions = friendId is { } id ? [id] : null
        }, fixture.Options())).Data.MessageId;

    private async Task<ReceiverRenewCommand> RenewReceiverAsync(HttpClient client)
    {
        var lease = new ReceiverRenewCommand
        {
            InstallationId = Guid.NewGuid(), ReceiverInstanceId = Guid.NewGuid(),
            InstanceStartedAt = fixture.Clock.UtcNow, Seq = 1, TtlSeconds = 120
        };
        using var response = await fixture.PostCommandRawAsync(client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(lease, HarnessJson.Options), ReceiverKeys.Renew(lease.ReceiverInstanceId, lease.Seq));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return lease;
    }

    private async Task ReportReadyAsync(HttpClient client, ReceiverRenewCommand lease, ReceiverWorkspaceIntentView intent)
    {
        var report = new ReceiverReportCommand
        {
            MembershipId = intent.MembershipId, InstallationId = lease.InstallationId, ReceiverInstanceId = lease.ReceiverInstanceId,
            InstanceStartedAt = lease.InstanceStartedAt, Seq = lease.Seq + 1, TtlSeconds = lease.TtlSeconds,
            Receiver = new ReceiverIdentity
            {
                Implementation = "routing-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio"
            },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported }
            },
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ActivitySince = lease.InstanceStartedAt,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = intent.Workspace.Generation, RequestId = intent.Workspace.RequestId,
                State = "ready", ActualPath = intent.Workspace.RequestedPath, HostName = "test-office", PathKind = "windows"
            }
        };
        using var response = await fixture.PostCommandRawAsync(client, intent.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(report.ReceiverInstanceId, report.Seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<ReceiverWorkspaceIntentView> ReadIntentAsync(HttpClient client, Guid receiverInstanceId, Guid projectId)
        => Assert.Single(await ReadIntentsAsync(client, receiverInstanceId), item => item.ProjectId == projectId);

    private async Task<IReadOnlyList<ReceiverWorkspaceIntentView>> ReadIntentsAsync(HttpClient client, Guid receiverInstanceId)
    {
        using var json = await fixture.GetJsonAsync(client, $"/api/v1/receiver-workspaces?receiver_instance_id={receiverInstanceId:D}");
        var intents = json.RootElement.GetProperty("data").Deserialize<ReceiverWorkspaceIntentsView>(HarnessJson.Options);
        return intents!.Workspaces;
    }

    private async Task<long> InboxSequenceAsync(HttpClient client, Guid projectId, Guid messageId)
    {
        using var inbox = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId:D}/inbox?after=0");
        var item = Assert.Single(inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("entity_id").GetGuid() == messageId);
        return item.GetProperty("event_seq").GetInt64();
    }

    private static async Task AssertSnapshotAccessAsync(HttpClient client, Guid projectId, HttpStatusCode status)
    {
        using var response = await client.GetAsync($"/api/v1/projects/{projectId:D}/snapshot");
        Assert.Equal(status, response.StatusCode);
    }
}
