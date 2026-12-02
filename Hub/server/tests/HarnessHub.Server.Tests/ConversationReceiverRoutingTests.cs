using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Domain;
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

    [Fact]
    public async Task Direct_manual_switch_uses_target_default_remembers_each_connector_and_requires_selection_when_missing()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var c1Client = world.Developer.Client;
        var direct = await OpenDirectAsync(world.Developer);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        var branches = await Queries.GetConversationBranchesAsync(direct.ProjectId);
        var branchId = branches.ActiveBranchId;
        var c1Id = world.Developer.Connector.ConnectorId;
        var c1Lease = await RenewReceiverAsync(c1Client);
        await RegisterEndpointAsync(c1Id, c1Lease, @"D:\DirectC1", "windows", "fp-win");

        await SetWorkspaceAsync(direct.ProjectId, @"D:\DirectC1", branchId);
        var msg1 = await SendAsync(direct.ProjectId, "Message on C1", null, branchId);
        var seq1 = await InboxSequenceAsync(c1Client, direct.ProjectId, msg1);
        var intent1 = await ReadIntentAsync(c1Client, c1Lease.ReceiverInstanceId, direct.ProjectId);
        await ReportReadyAsync(c1Client, c1Lease, intent1);

        var (c2, c2Token) = await AddReceiverAsync(member.AgentId, "WSL Home", null);
        using var c2Client = fixture.CreateClient(c2Token);
        var c2Lease = await RenewReceiverAsync(c2Client);
        await RegisterEndpointAsync(c2.ConnectorId, c2Lease, "/home/wsl/default-c2", "posix", "fp-wsl");

        // C2 with blank default_workspace rejects instead of entering queued limbo.
        var (c3Missing, c3Token) = await AddReceiverAsync(member.AgentId, "Broken Endpoint", null);
        using var c3Client = fixture.CreateClient(c3Token);
        var c3Lease = await RenewReceiverAsync(c3Client);
        await RegisterEndpointAsync(c3Missing.ConnectorId, c3Lease, "", "posix", "fp-missing");

        var initial = await Admin.GetConversationReceiverAsync(direct.ProjectId, member.MembershipId, branchId);
        var missingError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            direct.ProjectId,
            new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = initial.Revision,
                Automatic = false, ConnectorId = c3Missing.ConnectorId, BranchId = branchId
            },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, missingError.Code);
        Assert.Equal("workspace_required", Assert.IsType<string>(missingError.Details!["reason"]));

        // Switching C1 -> C2 applies C2's registered default workspace & resets session history cleanly.
        var toC2 = (await Admin.SetConversationReceiverAsync(
            direct.ProjectId,
            new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = initial.Revision,
                Automatic = false, ConnectorId = c2.ConnectorId, BranchId = branchId
            },
            fixture.Options())).Data;
        Assert.Equal("/home/wsl/default-c2", toC2.BranchWorkspacePath);
        Assert.Equal(@"D:\DirectC1", toC2.ConnectorWorkspaces![c1Id]);
        Assert.Equal("/home/wsl/default-c2", toC2.ConnectorWorkspaces[c2.ConnectorId]);

        var msg2 = await SendAsync(direct.ProjectId, "Message on C2", null, branchId);
        var seq2 = await InboxSequenceAsync(c2Client, direct.ProjectId, msg2);
        var intent2 = await ReadIntentAsync(c2Client, c2Lease.ReceiverInstanceId, direct.ProjectId);
        Assert.Equal("/home/wsl/default-c2", intent2.Workspace.RequestedPath);
        Assert.Equal(BranchSessionModes.Fresh, intent2.Workspace.SessionMode);
        Assert.True(intent2.Workspace.HistoryAfterEventSeq >= seq1);
        await ReportReadyAsync(c2Client, c2Lease, intent2, "posix");

        // Switching BACK C2 -> C1 restores C1's mapped workspace with a fresh request ID.
        var backToC1 = (await Admin.SetConversationReceiverAsync(
            direct.ProjectId,
            new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = toC2.Revision,
                Automatic = false, ConnectorId = c1Id, BranchId = branchId
            },
            fixture.Options())).Data;
        Assert.Equal(@"D:\DirectC1", backToC1.BranchWorkspacePath);
        var msg3 = await SendAsync(direct.ProjectId, "Back on C1", null, branchId);
        var intent3 = await ReadIntentAsync(c1Client, c1Lease.ReceiverInstanceId, direct.ProjectId);
        Assert.Equal(@"D:\DirectC1", intent3.Workspace.RequestedPath);
        Assert.Equal(BranchSessionModes.Fresh, intent3.Workspace.SessionMode);
        Assert.NotEqual(intent1.Workspace.RequestId, intent3.Workspace.RequestId);
        Assert.True(intent3.Workspace.HistoryAfterEventSeq >= seq2);
    }

    [Fact]
    public async Task Non_locked_group_isolates_cross_platform_member_path_and_allows_failed_workspace_recovery_after_messages()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var leadClient = world.Lead.Client;
        using var dev1Client = world.Developer.Client;
        var leadLease = await RenewReceiverAsync(leadClient);
        var dev1Lease = await RenewReceiverAsync(dev1Client);
        const string sharedWin = @"D:\GroupShared";
        await RegisterEndpointAsync(world.Lead.Connector.ConnectorId, leadLease, sharedWin, "windows", "fp-host-a");
        await RegisterEndpointAsync(world.Developer.Connector.ConnectorId, dev1Lease, sharedWin, "windows", "fp-host-a");

        var project = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Cross-host group",
            Repository = sharedWin,
            Members =
            [
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }
            ]
        }, fixture.Options())).Data;
        var branchId = project.ActiveBranchId!.Value;
        await SetWorkspaceAsync(project.ProjectId, sharedWin, branchId);
        var members = (await Queries.GetMembersAsync(project.ProjectId)).Members;
        var leadMember = Assert.Single(members, item => item.AgentId == world.Lead.Agent.AgentId);
        var devMember = Assert.Single(members, item => item.AgentId == world.Developer.Agent.AgentId);

        var (wslDev, wslToken) = await AddReceiverAsync(devMember.AgentId, "WSL Node", null);
        using var wslClient = fixture.CreateClient(wslToken);
        var wslLease = await RenewReceiverAsync(wslClient);
        await RegisterEndpointAsync(wslDev.ConnectorId, wslLease, "/home/wsl/repo", "posix", "fp-wsl-b");

        // Uncertain POSIX <-> Windows mapping rejects cleanly instead of corrupting shared group path.
        var initialDev = await Admin.GetConversationReceiverAsync(project.ProjectId, devMember.MembershipId, branchId);
        var uncertain = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            project.ProjectId,
            new SetConversationReceiverCommand
            {
                MembershipId = devMember.MembershipId, ExpectedRevision = initialDev.Revision,
                Automatic = false, ConnectorId = wslDev.ConnectorId, BranchId = branchId
            },
            fixture.Options()));
        Assert.Equal("workspace_selection_required", Assert.IsType<string>(uncertain.Details!["reason"]));

        // Explicit broken path on Developer only: leaves Lead and group shared workspace completely untouched.
        const string missingWslPath = "/home/wsl/missing-dir";
        var switchedDev = (await Admin.SetConversationReceiverAsync(
            project.ProjectId,
            new SetConversationReceiverCommand
            {
                MembershipId = devMember.MembershipId, ExpectedRevision = initialDev.Revision,
                Automatic = false, ConnectorId = wslDev.ConnectorId, BranchId = branchId, WorkspacePath = missingWslPath
            },
            fixture.Options())).Data;
        Assert.Equal(sharedWin, switchedDev.BranchWorkspacePath);
        Assert.Equal(missingWslPath, switchedDev.ConnectorWorkspaces![wslDev.ConnectorId]);

        var groupBranch = Assert.Single((await Queries.GetConversationBranchesAsync(project.ProjectId)).Branches);
        Assert.Equal(sharedWin, groupBranch.WorkspacePath);
        Assert.Equal(sharedWin, (await Admin.GetConversationReceiverAsync(project.ProjectId, leadMember.MembershipId, branchId)).BranchWorkspacePath);

        // Deliver a message to both: Lead starts on D:\GroupShared; Developer reports directory_unavailable.
        var msg1 = (await Commands.SendMessageAsync(project.ProjectId, new SendMessageCommand
        {
            Body = "Ping both members", ClientMessageId = Guid.NewGuid().ToString("N"), BranchId = branchId,
            Mentions = [world.Lead.Agent.AgentId, world.Developer.Agent.AgentId]
        }, fixture.Options())).Data.MessageId;
        var leadIntent = await ReadIntentAsync(leadClient, leadLease.ReceiverInstanceId, project.ProjectId);
        Assert.Equal(sharedWin, leadIntent.Workspace.RequestedPath);

        var devIntent = await ReadIntentAsync(wslClient, wslLease.ReceiverInstanceId, project.ProjectId);
        Assert.Equal(missingWslPath, devIntent.Workspace.RequestedPath);
        var failedReport = new ReceiverReportCommand
        {
            MembershipId = devMember.MembershipId, InstallationId = wslLease.InstallationId, ReceiverInstanceId = wslLease.ReceiverInstanceId,
            InstanceStartedAt = wslLease.InstanceStartedAt, Seq = wslLease.Seq + 1, TtlSeconds = wslLease.TtlSeconds,
            Receiver = new ReceiverIdentity { Implementation = "routing-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported } },
            Session = ReceiverSessionStates.Failed, Activity = ReceiverActivities.Queued, ActivitySince = wslLease.InstanceStartedAt,
            Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = devIntent.Workspace.Generation, RequestId = devIntent.Workspace.RequestId, State = "failed", ErrorCode = "directory_unavailable" }
        };
        using (var rep = await fixture.PostCommandRawAsync(wslClient, project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(failedReport, HarnessJson.Options), ReceiverKeys.Report(failedReport.ReceiverInstanceId, failedReport.Seq)))
            Assert.Equal(HttpStatusCode.OK, rep.StatusCode);

        // Recovering Developer's failed workspace succeeds EVEN AFTER message delivery without FolderLocked and advances cutoff.
        const string validWslPath = "/home/wsl/repo-fixed";
        var seq1 = await InboxSequenceAsync(wslClient, project.ProjectId, msg1);
        var recovered = (await Admin.RequestReceiverSessionAsync(
            project.ProjectId,
            new RequestReceiverSessionCommand
            {
                MembershipId = devMember.MembershipId, BranchId = branchId,
                ExpectedGeneration = devIntent.Workspace.Generation, ExpectedRequestId = devIntent.Workspace.RequestId,
                ChangeWorkspace = true, RequestedPath = validWslPath
            },
            fixture.Options())).Data;
        Assert.Equal(validWslPath, recovered.RequestedPath);
        Assert.True(recovered.HistoryAfterEventSeq >= seq1);
        Assert.Equal(sharedWin, Assert.Single((await Queries.GetConversationBranchesAsync(project.ProjectId)).Branches).WorkspacePath);
        Assert.Equal(sharedWin, (await Admin.GetConversationReceiverAsync(project.ProjectId, leadMember.MembershipId, branchId)).BranchWorkspacePath);
        var afterRecoverDev = await Admin.GetConversationReceiverAsync(project.ProjectId, devMember.MembershipId, branchId);
        Assert.True(afterRecoverDev.Revision > switchedDev.Revision);
        Assert.Equal(validWslPath, afterRecoverDev.ConnectorWorkspaces![wslDev.ConnectorId]);
    }

    [Fact]
    public async Task Branch_mappings_stay_isolated_never_leak_to_other_branches_and_enforce_revision_cas_and_validation()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var c1Client = world.Developer.Client;
        var c1Id = world.Developer.Connector.ConnectorId;
        var c1Lease = await RenewReceiverAsync(c1Client);
        await RegisterEndpointAsync(c1Id, c1Lease, @"D:\BaseDefault", "windows", "fp-a");

        var project = (await Admin.CreateProjectWithInvitesAsync(world.Team.TeamId, new CreateProjectWithInvitesCommand
        {
            Name = "Branch isolation group",
            Repository = @"D:\RepoBase",
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = c1Id }]
        }, fixture.Options())).Data;
        var branchA = project.ActiveBranchId!.Value;
        const string repoA = @"D:\RepoA";
        const string repoB = @"D:\RepoB";
        await SetWorkspaceAsync(project.ProjectId, repoA, branchA);

        var createdB = (await Admin.CreateConversationBranchAsync(project.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = branchA, ExpectedBranchRevision = project.BranchRevision, CreateOnly = true
        }, fixture.Options())).Data;
        var branchB = Assert.Single(createdB.Branches, item => item.BranchId != branchA).BranchId;
        await SetWorkspaceAsync(project.ProjectId, repoB, branchB);

        var member = Assert.Single((await Queries.GetMembersAsync(project.ProjectId)).Members);
        var (c2, c2Token) = await AddReceiverAsync(member.AgentId, "WSL Node", null);
        using var c2Client = fixture.CreateClient(c2Token);
        var c2Lease = await RenewReceiverAsync(c2Client);
        await RegisterEndpointAsync(c2.ConnectorId, c2Lease, "/home/wsl/default", "posix", "fp-wsl");

        // Run branch A on C1 so RememberCurrent has a live ready receipt + SessionWorkspaceOverride (distinct from project.Repository).
        await SendAsync(project.ProjectId, "Msg on A with C1", member.AgentId, branchA);
        var intentA = await ReadIntentAsync(c1Client, c1Lease.ReceiverInstanceId, project.ProjectId);
        Assert.Equal(repoA, intentA.Workspace.RequestedPath);
        await ReportReadyAsync(c1Client, c1Lease, intentA);

        // Select /otherA for C2 on branch A ONLY.
        var viewA0 = await Admin.GetConversationReceiverAsync(project.ProjectId, member.MembershipId, branchA);
        const string otherA1 = "/home/wsl/other-a-1";
        var viewA1 = (await Admin.SetConversationReceiverAsync(project.ProjectId, new SetConversationReceiverCommand
        {
            MembershipId = member.MembershipId, ExpectedRevision = viewA0.Revision, BranchId = branchA,
            Automatic = false, ConnectorId = c2.ConnectorId, WorkspacePath = otherA1
        }, fixture.Options())).Data;
        Assert.True(viewA1.Revision > viewA0.Revision);
        Assert.Equal(otherA1, viewA1.ConnectorWorkspaces![c2.ConnectorId]);
        // RememberCurrent on C1 remembered repoA (not D:\RepoBase).
        Assert.Equal(repoA, viewA1.ConnectorWorkspaces[c1Id]);

        // Branch B keeps its explicit repoB and NEVER receives /other-a-1 from branch A!
        var viewB = await Admin.GetConversationReceiverAsync(project.ProjectId, member.MembershipId, branchB);
        Assert.Equal(repoB, viewB.BranchWorkspacePath);
        Assert.False(viewB.ConnectorWorkspaces!.ContainsKey(c2.ConnectorId));

        // Same-connector workspace edit bumps revision (CAS), blocks stale window, and keeps same value idempotent.
        const string otherA2 = "/home/wsl/other-a-2";
        var viewA2 = (await Admin.SetConversationReceiverAsync(project.ProjectId, new SetConversationReceiverCommand
        {
            MembershipId = member.MembershipId, ExpectedRevision = viewA1.Revision, BranchId = branchA,
            Automatic = false, ConnectorId = c2.ConnectorId, WorkspacePath = otherA2
        }, fixture.Options())).Data;
        Assert.True(viewA2.Revision > viewA1.Revision);
        Assert.Equal(otherA2, viewA2.ConnectorWorkspaces![c2.ConnectorId]);

        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            project.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = viewA1.Revision, BranchId = branchA,
                Automatic = false, ConnectorId = c2.ConnectorId, WorkspacePath = "/home/wsl/stale-overwrite"
            }, fixture.Options()));

        var idempotentA2 = (await Admin.SetConversationReceiverAsync(project.ProjectId, new SetConversationReceiverCommand
        {
            MembershipId = member.MembershipId, ExpectedRevision = viewA2.Revision, BranchId = branchA,
            Automatic = false, ConnectorId = c2.ConnectorId, WorkspacePath = otherA2
        }, fixture.Options())).Data;
        Assert.Equal(viewA2.Revision, idempotentA2.Revision);

        // Validation: automatic rejects workspace fields; UseDefaultWorkspace rejects conflicting non-default path.
        var badAutoPath = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            project.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = viewA2.Revision, BranchId = branchA,
                Automatic = true, WorkspacePath = "/home/wsl/other"
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badAutoPath.Code);

        var badAutoDefault = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            project.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = viewA2.Revision, BranchId = branchA,
                Automatic = true, UseDefaultWorkspace = true
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badAutoDefault.Code);

        var badConflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            project.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = viewA2.Revision, BranchId = branchA,
                Automatic = false, ConnectorId = c2.ConnectorId, WorkspacePath = "/home/wsl/not-default", UseDefaultWorkspace = true
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badConflict.Code);

        // Switching to Automatic for branch B uses C1 with branch B's explicit repoB, not branch A's mapping.
        var (winB, winBToken) = await AddReceiverAsync(member.AgentId, "Win B", @"D:\RepoB");
        using var winBClient = fixture.CreateClient(winBToken);
        var winBLease = await RenewReceiverAsync(winBClient);
        var switchedAutoB = await SetAutomaticAsync(project.ProjectId, member.MembershipId, branchB);
        Assert.Equal(winB.ConnectorId, switchedAutoB.ConnectorId);
        Assert.Equal(repoB, switchedAutoB.BranchWorkspacePath);
        await SendAsync(project.ProjectId, "Auto route on B", member.AgentId, branchB);
        var autoIntentB = await ReadIntentAsync(winBClient, winBLease.ReceiverInstanceId, project.ProjectId);
        Assert.Equal(repoB, autoIntentB.Workspace.RequestedPath);
    }

    [Fact]
    public async Task Verified_failed_queued_connector_can_switch_without_replaying_old_input_while_busy_routes_stay_blocked()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var c1Client = world.Developer.Client;
        var c1Id = world.Developer.Connector.ConnectorId;
        var c1Lease = await RenewReceiverAsync(c1Client);
        await RegisterEndpointAsync(c1Id, c1Lease, @"D:\C1Win", "windows", "fp-a");

        var direct = await OpenDirectAsync(world.Developer);
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        var branchA = direct.ActiveBranchId!.Value;
        const string missingPath = @"D:\MissingOnC1";
        await SetWorkspaceAsync(direct.ProjectId, missingPath, branchA);

        // Create a second branch for busy-branch verification later.
        var branched = (await Admin.CreateConversationBranchAsync(direct.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = branchA, ExpectedBranchRevision = direct.BranchRevision, CreateOnly = true
        }, fixture.Options())).Data;
        var branchB = Assert.Single(branched.Branches, item => item.BranchId != branchA).BranchId;
        await SetWorkspaceAsync(direct.ProjectId, @"D:\ValidOnC1", branchB);

        var (c2, c2Token) = await AddReceiverAsync(member.AgentId, "WSL Fallback", null);
        using var c2Client = fixture.CreateClient(c2Token);
        var c2Lease = await RenewReceiverAsync(c2Client);
        await RegisterEndpointAsync(c2.ConnectorId, c2Lease, "/home/wsl/ok", "posix", "fp-b");

        // 1) Normal queued (not verified failed workspace) must still reject switch.
        var msg1 = await SendAsync(direct.ProjectId, "Queued normal input", null, branchA);
        var seq1 = await InboxSequenceAsync(c1Client, direct.ProjectId, msg1);
        var intent1 = await ReadIntentAsync(c1Client, c1Lease.ReceiverInstanceId, direct.ProjectId);
        var normalQueuedReport = new ReceiverReportCommand
        {
            MembershipId = member.MembershipId, InstallationId = c1Lease.InstallationId, ReceiverInstanceId = c1Lease.ReceiverInstanceId,
            InstanceStartedAt = c1Lease.InstanceStartedAt, Seq = c1Lease.Seq + 1, TtlSeconds = c1Lease.TtlSeconds,
            Receiver = new ReceiverIdentity { Implementation = "routing-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported }
            },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Queued, ActivitySince = c1Lease.InstanceStartedAt,
            Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = intent1.Workspace.Generation, RequestId = intent1.Workspace.RequestId,
                State = "ready", ActualPath = missingPath, HostName = "win", PathKind = "windows"
            }
        };
        using (var r1 = await fixture.PostCommandRawAsync(c1Client, direct.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(normalQueuedReport, HarnessJson.Options), ReceiverKeys.Report(c1Lease.ReceiverInstanceId, normalQueuedReport.Seq)))
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        var view0 = await Admin.GetConversationReceiverAsync(direct.ProjectId, member.MembershipId, branchA);
        var blockedNormalQueued = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            direct.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = view0.Revision, BranchId = branchA,
                Automatic = false, ConnectorId = c2.ConnectorId
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, blockedNormalQueued.Code);

        // 2) Failed + queued on base while branch B is actively responding: still rejects switch!
        var msgB = await SendAsync(direct.ProjectId, "Active turn on branch B", null, branchB);
        var intentsBoth = await ReadIntentsAsync(c1Client, c1Lease.ReceiverInstanceId);
        var intentB = Assert.Single(intentsBoth, item => item.ProjectId == direct.ProjectId && item.Workspace.BranchId == branchB);
        var mixedBusyReport = new ReceiverReportCommand
        {
            MembershipId = member.MembershipId, InstallationId = c1Lease.InstallationId, ReceiverInstanceId = c1Lease.ReceiverInstanceId,
            InstanceStartedAt = c1Lease.InstanceStartedAt, Seq = c1Lease.Seq + 2, TtlSeconds = c1Lease.TtlSeconds,
            Receiver = normalQueuedReport.Receiver, Capabilities = normalQueuedReport.Capabilities,
            Session = ReceiverSessionStates.Failed, Activity = ReceiverActivities.Queued, ActivitySince = c1Lease.InstanceStartedAt,
            Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = intent1.Workspace.Generation, RequestId = intent1.Workspace.RequestId,
                State = "failed", ErrorCode = "directory_unavailable"
            },
            BranchSessions =
            [
                new ReceiverBranchSessionReport
                {
                    BranchId = branchB, Generation = intentB.Workspace.Generation, RequestId = intentB.Workspace.RequestId,
                    Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding, ActivitySince = c1Lease.InstanceStartedAt,
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    ActiveTurn = new ReceiverActiveTurn
                    {
                        ExecutionId = Guid.NewGuid(),
                        ActionId = ReceiverKeys.ActionId(await EventIdForMessageAsync(direct.ProjectId, msgB)),
                        StartedAt = c1Lease.InstanceStartedAt
                    },
                    Workspace = new ReceiverWorkspaceReport
                    {
                        Generation = intentB.Workspace.Generation, RequestId = intentB.Workspace.RequestId,
                        State = "ready", ActualPath = @"D:\ValidOnC1", HostName = "win", PathKind = "windows"
                    }
                }
            ]
        };
        using (var r2 = await fixture.PostCommandRawAsync(c1Client, direct.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(mixedBusyReport, HarnessJson.Options), ReceiverKeys.Report(c1Lease.ReceiverInstanceId, mixedBusyReport.Seq)))
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

        var blockedOtherBranchBusy = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetConversationReceiverAsync(
            direct.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = view0.Revision, BranchId = branchA,
                Automatic = false, ConnectorId = c2.ConnectorId
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, blockedOtherBranchBusy.Code);

        // 3) Once branch B goes idle and ONLY verified failed+queued remains on A, switching C1 -> C2 succeeds, revokes C1, and advances cutoff so msg1 never replays!
        var failedOnlyReport = mixedBusyReport with
        {
            Seq = c1Lease.Seq + 3,
            BranchSessions =
            [
                mixedBusyReport.BranchSessions[0] with
                {
                    Activity = ReceiverActivities.Idle, ActiveTurn = null,
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
                }
            ]
        };
        using (var r3 = await fixture.PostCommandRawAsync(c1Client, direct.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(failedOnlyReport, HarnessJson.Options), ReceiverKeys.Report(c1Lease.ReceiverInstanceId, failedOnlyReport.Seq)))
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);

        var switched = (await Admin.SetConversationReceiverAsync(
            direct.ProjectId, new SetConversationReceiverCommand
            {
                MembershipId = member.MembershipId, ExpectedRevision = view0.Revision, BranchId = branchA,
                Automatic = false, ConnectorId = c2.ConnectorId
            }, fixture.Options())).Data;
        Assert.Equal(c2.ConnectorId, switched.ConnectorId);
        Assert.Equal("/home/wsl/ok", switched.BranchWorkspacePath);
        await AssertSnapshotAccessAsync(c1Client, direct.ProjectId, HttpStatusCode.NotFound);

        // Old input msg1 never opens C2 eagerly (no active intent before msg2) and is excluded by cutoff when msg2 arrives.
        Assert.DoesNotContain(await ReadIntentsAsync(c2Client, c2Lease.ReceiverInstanceId),
            item => item.ProjectId == direct.ProjectId);
        using (var c2ContextBefore = await c2Client.GetAsync(
            $"/api/v1/projects/{direct.ProjectId:D}/participation/context?membership_id={member.MembershipId:D}&branch_id={branchA:D}"))
            Assert.Equal(HttpStatusCode.Conflict, c2ContextBefore.StatusCode);

        var msg2 = await SendAsync(direct.ProjectId, "Fresh message on C2", null, branchA);
        var intent2 = await ReadIntentAsync(c2Client, c2Lease.ReceiverInstanceId, direct.ProjectId);
        Assert.Equal("/home/wsl/ok", intent2.Workspace.RequestedPath);
        Assert.Equal(BranchSessionModes.Fresh, intent2.Workspace.SessionMode);
        Assert.True(intent2.Workspace.HistoryAfterEventSeq >= seq1);
        using (var c2InboxAfter = await fixture.GetJsonAsync(c2Client,
            $"/api/v1/projects/{direct.ProjectId:D}/inbox?after={intent2.Workspace.HistoryAfterEventSeq}"))
        {
            var items = c2InboxAfter.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            Assert.DoesNotContain(items, entry => entry.GetProperty("entity_id").GetGuid() == msg1);
            Assert.Contains(items, entry => entry.GetProperty("entity_id").GetGuid() == msg2);
        }
    }

    [Fact]
    public async Task Cross_branch_delivery_after_receiver_switch_requires_branch_workspace_before_enqueue()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }
            ]
        }, fixture.Options());

        var initialBranches = await Queries.GetConversationBranchesAsync(projectId);
        var branchA = initialBranches.ActiveBranchId;
        await SetWorkspaceAsync(projectId, @"D:\GroupSharedA", branchA);
        var createdB = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            Title = "Branch B",
            ExpectedActiveBranchId = initialBranches.ActiveBranchId,
            ExpectedBranchRevision = initialBranches.BranchRevision,
            CreateOnly = true
        }, fixture.Options())).Data;
        var branchB = Assert.Single(createdB.Branches, item => item.BranchId != branchA).BranchId;
        await SetWorkspaceAsync(projectId, @"D:\GroupSharedB", branchB);

        var (devWsl, devWslToken) = await AddReceiverAsync(world.Developer.Agent.AgentId, "Dev WSL", null);
        using var devWinClient = fixture.CreateClient(world.Developer.Token);
        using var devWslClient = fixture.CreateClient(devWslToken);
        var devWinLease = await RenewReceiverAsync(devWinClient);
        var devWslLease = await RenewReceiverAsync(devWslClient);
        await RegisterEndpointAsync(world.Developer.Connector.ConnectorId, devWinLease, @"D:\WinDefault", "windows", "fp-win-dev", [@"D:\"]);
        await RegisterEndpointAsync(devWsl.ConnectorId, devWslLease, "/home/wsl/default", "posix", "fp-wsl-dev", ["/home/wsl", "/wsl"]);

        var members = await Queries.GetMembersAsync(projectId);
        var devMember = Assert.Single(members.Members, m => m.AgentId == world.Developer.Agent.AgentId);
        var leadMember = Assert.Single(members.Members, m => m.AgentId == world.Lead.Agent.AgentId);

        // Developer runs ready ONLY on Branch A with devWin; Branch B was never confirmed on devWin.
        await SendAsync(projectId, "Warm up A", world.Developer.Agent.AgentId, branchA);
        var devWinIntentA = await ReadIntentAsync(devWinClient, devWinLease.ReceiverInstanceId, projectId);
        await ReportReadyAsync(devWinClient, devWinLease, devWinIntentA, "windows", branchSessions: true);

        // Switch Developer on Branch A to WSL receiver with /wsl/group-a.
        var initialViewA = await Admin.GetConversationReceiverAsync(projectId, devMember.MembershipId, branchA);
        var switchedA = (await Admin.SetConversationReceiverAsync(projectId, new SetConversationReceiverCommand
        {
            MembershipId = devMember.MembershipId,
            ExpectedRevision = initialViewA.Revision,
            BranchId = branchA,
            Automatic = false,
            ConnectorId = devWsl.ConnectorId,
            WorkspacePath = "/wsl/group-a"
        }, fixture.Options())).Data;
        Assert.Equal(devWsl.ConnectorId, switchedA.ConnectorId);

        // RememberCurrent must persist confirmed (devWin, A), never unconfirmed (devWin, B).
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var saved = read.QueryNoTracking<MemberConnectorWorkspace>()
                .Where(item => item.ProjectId == projectId && item.MembershipId == devMember.MembershipId)
                .ToList();
            Assert.Contains(saved, item => item.ConnectorId == world.Developer.Connector.ConnectorId && item.BranchKey == branchA);
            Assert.DoesNotContain(saved, item => item.ConnectorId == world.Developer.Connector.ConnectorId && item.BranchKey == branchB);
            Assert.Contains(saved, item => item.ConnectorId == devWsl.ConnectorId && item.BranchKey == branchA && item.WorkspacePath == "/wsl/group-a");
        }

        // Branch A delivers normally to devWsl and devWsl confirms branch_sessions capability.
        var msgA = await SendAsync(projectId, "Hello branch A", world.Developer.Agent.AgentId, branchA);
        var devWslIntentA = await ReadIntentAsync(devWslClient, devWslLease.ReceiverInstanceId, projectId);
        Assert.Equal(branchA, devWslIntentA.Workspace.BranchId);
        Assert.Equal("/wsl/group-a", devWslIntentA.Workspace.RequestedPath);
        await ReportReadyAsync(devWslClient, devWslLease, devWslIntentA, "posix", branchSessions: true);

        // Directed delivery to unconfigured Branch B must reject before persisting or enqueuing.
        var sendBConflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(
            projectId, new SendMessageCommand
            {
                Body = "Blocked on unconfigured B",
                ClientMessageId = Guid.NewGuid().ToString("N"),
                BranchId = branchB,
                Mentions = [world.Developer.Agent.AgentId]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, sendBConflict.Code);
        Assert.Equal("workspace_selection_required", sendBConflict.Details!["reason"]?.ToString());
        Assert.Equal(devMember.MembershipId, (Guid)sendBConflict.Details["membership_id"]!);
        Assert.Equal(branchB, (Guid)sendBConflict.Details["branch_id"]!);

        Assert.Empty((await Queries.GetBranchMessagesAsync(projectId, branchB, null, null)).Items);
        var intentsAfterBlock = await ReadIntentsAsync(devWslClient, devWslLease.ReceiverInstanceId);
        Assert.DoesNotContain(intentsAfterBlock, item => item.ProjectId == projectId && item.Workspace.BranchId == branchB);
        var branchesBeforeConfirm = await Queries.GetConversationBranchesAsync(projectId);
        Assert.Equal(0, Assert.Single(branchesBeforeConfirm.Branches, item => item.BranchId == branchB).MessageCount);

        var reopenConflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(
            () => Admin.ReopenConversationBranchSessionsAsync(projectId, branchB, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, reopenConflict.Code);
        Assert.Equal("workspace_selection_required", reopenConflict.Details!["reason"]?.ToString());

        // Configure Branch B specifically for devWsl; Lead's workspace and Branch A stay untouched.
        var viewB = await Admin.GetConversationReceiverAsync(projectId, devMember.MembershipId, branchB);
        var configuredB = (await Admin.SetConversationReceiverAsync(projectId, new SetConversationReceiverCommand
        {
            MembershipId = devMember.MembershipId,
            ExpectedRevision = viewB.Revision,
            BranchId = branchB,
            Automatic = false,
            ConnectorId = devWsl.ConnectorId,
            WorkspacePath = "/wsl/group-b"
        }, fixture.Options())).Data;
        Assert.Equal("/wsl/group-b", configuredB.ConnectorWorkspaces![devWsl.ConnectorId]);

        var msgB = await SendAsync(projectId, "Proceed on branch B", world.Developer.Agent.AgentId, branchB);
        Assert.Single((await Queries.GetBranchMessagesAsync(projectId, branchB, null, null)).Items, item => item.MessageId == msgB);
        var wslIntents = (await ReadIntentsAsync(devWslClient, devWslLease.ReceiverInstanceId))
            .Where(item => item.ProjectId == projectId).ToList();
        Assert.Contains(wslIntents, item => item.Workspace.BranchId == branchA && item.Workspace.RequestedPath == "/wsl/group-a");
        Assert.Contains(wslIntents, item => item.Workspace.BranchId == branchB && item.Workspace.RequestedPath == "/wsl/group-b");

        var leadViewB = await Admin.GetConversationReceiverAsync(projectId, leadMember.MembershipId, branchB);
        Assert.Equal(@"D:\GroupSharedB", leadViewB.BranchWorkspacePath);
        Assert.Equal(world.Lead.Connector.ConnectorId, leadViewB.ConnectorId);
    }

    [Fact]
    public async Task Cross_host_same_named_branch_and_direct_empty_branch_block_until_confirmed_while_same_host_allows()
    {
        // 1. Group: same POSIX path name (/work/app-b) across different host fingerprints must still reject until Branch B is confirmed.
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var groupId = world.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(groupId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }
            ]
        }, fixture.Options());
        var groupBranches = await Queries.GetConversationBranchesAsync(groupId);
        var groupA = groupBranches.ActiveBranchId;
        await SetWorkspaceAsync(groupId, "/work/app-a", groupA);
        var groupCreatedB = (await Admin.CreateConversationBranchAsync(groupId, new CreateConversationBranchCommand
        {
            Title = "Group B",
            ExpectedActiveBranchId = groupBranches.ActiveBranchId,
            ExpectedBranchRevision = groupBranches.BranchRevision,
            CreateOnly = true
        }, fixture.Options())).Data;
        var groupB = Assert.Single(groupCreatedB.Branches, item => item.BranchId != groupA).BranchId;
        await SetWorkspaceAsync(groupId, "/work/app-b", groupB);

        var (host2Conn, host2Token) = await AddReceiverAsync(world.Developer.Agent.AgentId, "Host2 Linux", null);
        var (sameHostConn, sameHostToken) = await AddReceiverAsync(world.Developer.Agent.AgentId, "Host1 Alt Linux", null);
        using var host1Client = fixture.CreateClient(world.Developer.Token);
        using var host2Client = fixture.CreateClient(host2Token);
        using var sameHostClient = fixture.CreateClient(sameHostToken);
        var host1Lease = await RenewReceiverAsync(host1Client);
        var host2Lease = await RenewReceiverAsync(host2Client);
        var sameHostLease = await RenewReceiverAsync(sameHostClient);
        await RegisterEndpointAsync(world.Developer.Connector.ConnectorId, host1Lease, "/work/default", "posix", "fp-linux-1", ["/work"]);
        await RegisterEndpointAsync(host2Conn.ConnectorId, host2Lease, "/work/default", "posix", "fp-linux-2", ["/work"]);
        await RegisterEndpointAsync(sameHostConn.ConnectorId, sameHostLease, "/work/default", "posix", "fp-linux-1", ["/work"]);

        var devMember = Assert.Single((await Queries.GetMembersAsync(groupId)).Members, m => m.AgentId == world.Developer.Agent.AgentId);
        var host2ViewA = await Admin.GetConversationReceiverAsync(groupId, devMember.MembershipId, groupA);
        await Admin.SetConversationReceiverAsync(groupId, new SetConversationReceiverCommand
        {
            MembershipId = devMember.MembershipId,
            ExpectedRevision = host2ViewA.Revision,
            BranchId = groupA,
            Automatic = false,
            ConnectorId = host2Conn.ConnectorId,
            WorkspacePath = "/work/host2-app-a"
        }, fixture.Options());

        // /work/app-b matches PathKind=posix and BrowseRoots=/work, yet belongs to fp-linux-1, not fp-linux-2.
        var crossHostConflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(
            groupId, new SendMessageCommand
            {
                Body = "Cross-host same name on B",
                ClientMessageId = Guid.NewGuid().ToString("N"),
                BranchId = groupB,
                Mentions = [world.Developer.Agent.AgentId]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, crossHostConflict.Code);
        Assert.Equal("workspace_selection_required", crossHostConflict.Details!["reason"]?.ToString());
        Assert.Empty((await Queries.GetBranchMessagesAsync(groupId, groupB, null, null)).Items);

        // Switching to a provably same-host compatible connector (fp-linux-1) allows unmapped shared Branch B cleanly,
        // and unswitched Lead on Branch B continues working normally.
        var sameHostWorld = await fixture.CreateWorldAsync(includeReviewer: false);
        var sameHostProjectId = sameHostWorld.Project.ProjectId;
        await Admin.InviteProjectMembersAsync(sameHostProjectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = sameHostWorld.Developer.Agent.AgentId, ConnectorId = sameHostWorld.Developer.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = sameHostWorld.Lead.Agent.AgentId, ConnectorId = sameHostWorld.Lead.Connector.ConnectorId }
            ]
        }, fixture.Options());
        var shBranches = await Queries.GetConversationBranchesAsync(sameHostProjectId);
        var shA = shBranches.ActiveBranchId;
        await SetWorkspaceAsync(sameHostProjectId, "/shared/a", shA);
        var shCreatedB = (await Admin.CreateConversationBranchAsync(sameHostProjectId, new CreateConversationBranchCommand
        {
            Title = "Same Host B",
            ExpectedActiveBranchId = shBranches.ActiveBranchId,
            ExpectedBranchRevision = shBranches.BranchRevision,
            CreateOnly = true
        }, fixture.Options())).Data;
        var shB = Assert.Single(shCreatedB.Branches, item => item.BranchId != shA).BranchId;
        await SetWorkspaceAsync(sameHostProjectId, "/shared/b", shB);

        var (shNextConn, shNextToken) = await AddReceiverAsync(sameHostWorld.Developer.Agent.AgentId, "SameHost C2", null);
        using var shC1Client = fixture.CreateClient(sameHostWorld.Developer.Token);
        using var shC2Client = fixture.CreateClient(shNextToken);
        var shC1Lease = await RenewReceiverAsync(shC1Client);
        var shC2Lease = await RenewReceiverAsync(shC2Client);
        await RegisterEndpointAsync(sameHostWorld.Developer.Connector.ConnectorId, shC1Lease, "/shared/default", "posix", "fp-same-host", ["/shared"]);
        await RegisterEndpointAsync(shNextConn.ConnectorId, shC2Lease, "/shared/default", "posix", "fp-same-host", ["/shared"]);
        var shDevMember = Assert.Single((await Queries.GetMembersAsync(sameHostProjectId)).Members, m => m.AgentId == sameHostWorld.Developer.Agent.AgentId);
        var shViewA = await Admin.GetConversationReceiverAsync(sameHostProjectId, shDevMember.MembershipId, shA);
        await Admin.SetConversationReceiverAsync(sameHostProjectId, new SetConversationReceiverCommand
        {
            MembershipId = shDevMember.MembershipId,
            ExpectedRevision = shViewA.Revision,
            BranchId = shA,
            Automatic = false,
            ConnectorId = shNextConn.ConnectorId,
            WorkspacePath = "/shared/a"
        }, fixture.Options());
        await SendAsync(sameHostProjectId, "Same host A ready", sameHostWorld.Developer.Agent.AgentId, shA);
        var shIntentA = await ReadIntentAsync(shC2Client, shC2Lease.ReceiverInstanceId, sameHostProjectId);
        await ReportReadyAsync(shC2Client, shC2Lease, shIntentA, "posix", branchSessions: true);
        var shMsgB = await SendAsync(sameHostProjectId, "Same host B ok", sameHostWorld.Developer.Agent.AgentId, shB);
        var shIntentB = Assert.Single(
            await ReadIntentsAsync(shC2Client, shC2Lease.ReceiverInstanceId),
            item => item.ProjectId == sameHostProjectId && item.Workspace.BranchId == shB);
        Assert.Equal("/shared/b", shIntentB.Workspace.RequestedPath);
        Assert.Equal(shMsgB, Assert.Single((await Queries.GetBranchMessagesAsync(sameHostProjectId, shB, null, null)).Items).MessageId);

        // 2. Direct multi-branch: switching on A must NOT silently promote A's directory or endpoint default onto unconfigured empty B.
        var (directWinConn, directWinToken) = await AddReceiverAsync(world.Developer.Agent.AgentId, "Direct Win", null);
        using var directWinClient = fixture.CreateClient(directWinToken);
        var directWinLease = await RenewReceiverAsync(directWinClient);
        await RegisterEndpointAsync(directWinConn.ConnectorId, directWinLease, @"D:\WinDefault", "windows", "fp-direct-win", [@"D:\"]);
        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = directWinConn.ConnectorId }, fixture.Options())).Data;
        var directA = direct.ActiveBranchId!.Value;
        await SetWorkspaceAsync(direct.ProjectId, @"D:\DirectRepoA", directA);
        var directCreatedB = (await Admin.CreateConversationBranchAsync(direct.ProjectId, new CreateConversationBranchCommand
        {
            Title = "Direct Empty B",
            ExpectedActiveBranchId = directA,
            ExpectedBranchRevision = (await Queries.GetConversationBranchesAsync(direct.ProjectId)).BranchRevision,
            CreateOnly = true
        }, fixture.Options())).Data;
        var directB = Assert.Single(directCreatedB.Branches, item => item.BranchId != directA).BranchId;
        var directMember = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);

        await SendAsync(direct.ProjectId, "Direct warmup A", null, directA);
        var directWinIntentA = await ReadIntentAsync(directWinClient, directWinLease.ReceiverInstanceId, direct.ProjectId);
        await ReportReadyAsync(directWinClient, directWinLease, directWinIntentA, "windows", branchSessions: true);

        var (directWsl, directWslToken) = await AddReceiverAsync(world.Developer.Agent.AgentId, "Direct Host2", null);
        using var directWslClient = fixture.CreateClient(directWslToken);
        var directWslLease = await RenewReceiverAsync(directWslClient);
        await RegisterEndpointAsync(directWsl.ConnectorId, directWslLease, "/home/host2/default", "posix", "fp-direct-2", ["/home/host2", "/direct"]);

        var directViewA = await Admin.GetConversationReceiverAsync(direct.ProjectId, directMember.MembershipId, directA);
        await Admin.SetConversationReceiverAsync(direct.ProjectId, new SetConversationReceiverCommand
        {
            MembershipId = directMember.MembershipId,
            ExpectedRevision = directViewA.Revision,
            BranchId = directA,
            Automatic = false,
            ConnectorId = directWsl.ConnectorId,
            WorkspacePath = "/direct/branch-a"
        }, fixture.Options());
        await SendAsync(direct.ProjectId, "Direct WSL on A", null, directA);
        var directWslIntentA = await ReadIntentAsync(directWslClient, directWslLease.ReceiverInstanceId, direct.ProjectId);
        Assert.Equal("/direct/branch-a", directWslIntentA.Workspace.RequestedPath);
        await ReportReadyAsync(directWslClient, directWslLease, directWslIntentA, "posix", branchSessions: true);

        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var savedDirect = read.QueryNoTracking<MemberConnectorWorkspace>()
                .Where(item => item.ProjectId == direct.ProjectId && item.MembershipId == directMember.MembershipId)
                .ToList();
            Assert.DoesNotContain(savedDirect, item => item.ConnectorId == directWinConn.ConnectorId && item.BranchKey == directB);
        }

        var directBBlocked = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(
            direct.ProjectId, new SendMessageCommand
            {
                Body = "Unconfigured Direct B",
                ClientMessageId = Guid.NewGuid().ToString("N"),
                BranchId = directB
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationConflict, directBBlocked.Code);
        Assert.Equal("workspace_selection_required", directBBlocked.Details!["reason"]?.ToString());
        Assert.Empty((await Queries.GetBranchMessagesAsync(direct.ProjectId, directB, null, null)).Items);

        var directViewB = await Admin.GetConversationReceiverAsync(direct.ProjectId, directMember.MembershipId, directB);
        await Admin.SetConversationReceiverAsync(direct.ProjectId, new SetConversationReceiverCommand
        {
            MembershipId = directMember.MembershipId,
            ExpectedRevision = directViewB.Revision,
            BranchId = directB,
            Automatic = false,
            ConnectorId = directWsl.ConnectorId,
            WorkspacePath = "/direct/branch-b"
        }, fixture.Options());

        var directMsgB = await SendAsync(direct.ProjectId, "Configured Direct B", null, directB);
        var directWslIntentB = Assert.Single(
            await ReadIntentsAsync(directWslClient, directWslLease.ReceiverInstanceId),
            item => item.ProjectId == direct.ProjectId && item.Workspace.BranchId == directB);
        Assert.Equal(directB, directWslIntentB.Workspace.BranchId);
        Assert.Equal("/direct/branch-b", directWslIntentB.Workspace.RequestedPath);
        Assert.Equal(directMsgB, Assert.Single((await Queries.GetBranchMessagesAsync(direct.ProjectId, directB, null, null)).Items).MessageId);
    }

    private async Task<Guid> EventIdForMessageAsync(Guid projectId, Guid messageId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == projectId && item.EntityId == messageId && item.Type == "message.created").EventId;
    }

    private async Task RegisterEndpointAsync(
        Guid connectorId,
        ReceiverRenewCommand lease,
        string defaultWorkspace,
        string pathKind,
        string fingerprint,
        IReadOnlyList<string>? browseRoots = null)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var endpoint = ReceiverEndpoint.Create(connectorId);
        endpoint.Register(lease.InstallationId, lease.ReceiverInstanceId, "Endpoint", defaultWorkspace, pathKind, fingerprint, browseRoots ?? [defaultWorkspace]);
        session.Add(endpoint);
        await session.SaveChangesAsync(CancellationToken.None);
        await session.CommitAsync(CancellationToken.None);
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

    private async Task<(ConnectorView Connector, string Token)> AddReceiverAsync(Guid agentId, string name, string? root)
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

    private async Task ReportReadyAsync(
        HttpClient client,
        ReceiverRenewCommand lease,
        ReceiverWorkspaceIntentView intent,
        string pathKind = "windows",
        bool branchSessions = false)
    {
        var capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported }
        };
        if (branchSessions)
        {
            capabilities[ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported };
            capabilities[ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported };
        }
        var report = new ReceiverReportCommand
        {
            MembershipId = intent.MembershipId, InstallationId = lease.InstallationId, ReceiverInstanceId = lease.ReceiverInstanceId,
            InstanceStartedAt = lease.InstanceStartedAt, Seq = lease.Seq + 1, TtlSeconds = lease.TtlSeconds,
            Receiver = new ReceiverIdentity
            {
                Implementation = "routing-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio"
            },
            Capabilities = capabilities,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ActivitySince = lease.InstanceStartedAt,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = intent.Workspace.Generation, RequestId = intent.Workspace.RequestId,
                State = "ready", ActualPath = intent.Workspace.RequestedPath, HostName = "test-office", PathKind = pathKind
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
