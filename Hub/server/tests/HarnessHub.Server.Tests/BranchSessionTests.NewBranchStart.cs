using System.Net;
using System.Net.Http.Json;
using HarnessHub.Contracts.Receivers;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task New_branch_start_commits_selected_model_with_delivery_and_replays_original_intent()
    {
        var route = await RouteAsync(branchSessions: true);
        var project = route.ProjectId;
        var catalog = RouteModelOverrideTests.SpeedCatalog();
        async Task<ReceiverModelSettingsView> Sync()
        {
            using var response = await route.World.Developer.Client.PostAsJsonAsync("/api/v1/receiver-model-settings/sync",
                new ReceiverModelSettingsSync
                {
                    ReceiverInstanceId = route.InstanceId, Catalog = catalog, SupportsRouteOverrides = true,
                    SupportsBranchOverrides = true, SupportsServiceTiers = true
                }, HarnessJson.Options);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsView>(HarnessJson.Options)!;
        }
        await Sync();
        await using var remote = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = fixture.Client.BaseAddress!.ToString(), AccessToken = ServerTestFixture.DesktopToken },
            fixture.App.GetTestClient());
        Assert.True((await remote.ProbeAsync()).Meta.Entries.NewBranchModels);
        var choice = new RequestRouteModelOverrideCommand
        {
            MembershipId = route.MembershipId, ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
            ExpectedCatalogVersion = catalog.Version, ExpectedRouteRevision = 0, ModelId = "fixed-model",
            ReasoningEffort = "high", ServiceTier = "fast"
        };
        await Admin.RequestRouteModelOverrideAsync(project, choice with
            { ModelId = "other-model", ReasoningEffort = null, ServiceTier = null }, fixture.Options());
        var preview = await remote.Create<IAdminService>().GetNewBranchModelSettingsAsync(project, route.MembershipId);
        Assert.True(preview is { Online: true, Supported: true, SessionActive: false, BranchId: null, Override: null,
            RouteRevision: 0, Effective.Source: RouteModelSources.NativeDefault });
        Assert.Equal(catalog.Version, preview.Catalog!.Version);
        var send = new SendMessageCommand
        {
            StartNewBranch = true, Body = "First message", ClientMessageId = Guid.NewGuid().ToString("N"),
            Mentions = [route.World.Developer.Agent.AgentId], NewBranchModels = [choice]
        };
        await ErrorAsync(BusinessErrorCodes.ValidationError, () =>
            Commands.SendMessageAsync(project, send with { StartNewBranch = null }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Commands.SendMessageAsync(project,
            send with { NewBranchModels = [choice with { ExpectedCatalogVersion = "old" }] }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationConflict, () => Commands.SendMessageAsync(project,
            send with { NewBranchModels = [choice with { ExpectedConnectorId = Guid.NewGuid() }] }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () =>
            Commands.SendMessageAsync(project, send with { NewBranchModels = [choice, choice] }, fixture.Options()));
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
        Assert.Single((await Sync()).RouteOverrides!);

        var sent = (await remote.Create<ICommandService>().SendMessageAsync(project, send, fixture.Options())).Data;
        Assert.Equal(sent.BranchId, await InboxBranchAsync(route, sent.MessageId));
        var saved = Assert.Single((await Sync()).RouteOverrides!, row => row.BranchId == sent.BranchId);
        Assert.True(saved is { ModelId: "fixed-model", ReasoningEffort: "high", ServiceTier: "fast", Revision: 1 });
        Assert.Equal("other-model", (await Admin.GetRouteModelSettingsAsync(project, route.MembershipId)).Effective.ModelId);
        Assert.Equal(sent.MessageId, (await Commands.SendMessageAsync(project, send, fixture.Options())).Data.MessageId);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Commands.SendMessageAsync(project,
            send with { NewBranchModels = [choice with { ReasoningEffort = "low" }] }, fixture.Options()));
        Assert.Equal(2, (await Queries.GetConversationBranchesAsync(project)).Branches.Count);
    }

    [Fact]
    public async Task New_branch_start_delivers_first_message_once_and_preserves_primary()
    {
        var route = await RouteAsync(branchSessions: true);
        var project = route.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(project);
        var command = new SendMessageCommand
        {
            StartNewBranch = true, ClientMessageId = Guid.NewGuid().ToString("N"), Body = "First line\nSecond",
            Mentions = [route.World.Developer.Agent.AgentId],
            Attachments = [new MessageAttachmentInput { Name = "note.txt", DataBase64 = Convert.ToBase64String("test"u8) }]
        };
        var options = fixture.Options();
        var sent = await Commands.SendMessageAsync(project, command, options);
        var branch = Assert.IsType<ConversationBranchView>(sent.Data.Branch);
        Assert.Equal(branch.BranchId, sent.Data.BranchId);
        Assert.False(branch.IsSideQuestion);
        Assert.False(branch.IsActive);
        Assert.Equal("First line", branch.Title);
        Assert.Equal(1, branch.MessageCount);
        Assert.Equal(branch.BranchId, await InboxBranchAsync(route, sent.Data.MessageId));
        Assert.Equal(branch.BranchId, Assert.Single(await RowsAsync(route)).BranchId);
        Assert.Single((await Queries.GetMessageAsync(project, sent.Data.MessageId)).Attachments);

        var replay = await Commands.SendMessageAsync(project, command, options);
        Assert.Equal(sent.CommandId, replay.CommandId);
        var retry = await Commands.SendMessageAsync(project, command, fixture.Options());
        Assert.Equal(sent.Data.MessageId, retry.Data.MessageId);
        Assert.Equal(branch.BranchId, retry.Data.BranchId);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () =>
            Commands.SendMessageAsync(project, command with { Body = "changed" }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () =>
            Commands.SendMessageAsync(project, command with { StartNewBranch = null }, fixture.Options()));
        var current = await Queries.GetConversationBranchesAsync(project);
        Assert.Equal(initial.ActiveBranchId, current.ActiveBranchId);
        Assert.Equal(initial.BranchRevision, current.BranchRevision);
        Assert.Equal(2, current.Branches.Count);
        Assert.Empty((await Queries.GetMessagesAsync(project, null, null)).Items);
        Assert.Single((await Queries.GetBranchMessagesAsync(project, branch.BranchId, null, null)).Items);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var created = read.QueryNoTracking<EventRecord>().Single(row => row.ProjectId == project &&
            row.Type == "message.created" && row.EntityId == sent.Data.MessageId);
        Assert.DoesNotContain("steer_active_turn", created.PayloadJson);
    }

    [Fact]
    public async Task New_branch_start_rolls_back_branch_message_and_events_when_delivery_fails()
    {
        var route = await RouteAsync(branchSessions: false);
        var project = route.ProjectId;
        var cursor = (await Queries.GetSnapshotAsync(project)).EventCursor;
        var command = new SendMessageCommand
        {
            StartNewBranch = true, ClientMessageId = Guid.NewGuid().ToString("N"), Body = "First message",
            Mentions = [route.World.Developer.Agent.AgentId]
        };
        var options = fixture.Options();
        await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Commands.SendMessageAsync(project, command, options));
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
        Assert.Equal(cursor, (await Queries.GetSnapshotAsync(project)).EventCursor);
        Assert.Empty(await RowsAsync(route));
        await ReportAsync(route, branchSessions: true);
        var sent = await Commands.SendMessageAsync(project, command, options);
        Assert.Equal(2, sent.Data.Branch!.Ordinal);
        Assert.Equal(sent.Data.BranchId, await InboxBranchAsync(route, sent.Data.MessageId));
    }

    [Fact]
    public async Task New_branch_start_rejects_connectors_existing_targets_and_clones_from_other_branches()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(project);
        var command = new SendMessageCommand
        {
            StartNewBranch = true, ClientMessageId = Guid.NewGuid().ToString("N"), Body = "First message"
        };
        using var response = await fixture.PostCommandRawAsync(world.Developer.Client, project,
            CommandOperations.MessagesSend, JsonSerializer.SerializeToElement(command, HarnessJson.Options));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var primary = initial.ActiveBranchId;
        foreach (var invalid in new[]
        {
            command with { BranchId = primary },
            command with { ExpectedBranchId = primary },
            command with { SteerActiveTurn = true },
            command with { SideQuestion = new StartSideQuestionInput { SourceBranchId = primary } },
            command with { MembershipId = Guid.NewGuid() },
            command with { TaskId = Guid.NewGuid() },
            command with { ParentMessageId = Guid.NewGuid() },
            command with { Body = "" },
            command with { Mentions = [Guid.NewGuid()] }
        })
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Commands.SendMessageAsync(project, invalid, fixture.Options()));

        var source = (await Queries.GetMembersAsync(project)).Members.Single(member => member.AgentId == world.Developer.Agent.AgentId);
        var clone = (await Admin.CreateFriendCloneAsync(project, new CreateFriendCloneCommand
        {
            SourceMembershipId = source.MembershipId, BranchId = primary, ExpectedBranchRevision = initial.BranchRevision
        }, fixture.Options())).Data;
        await ErrorAsync(BusinessErrorCodes.NotFound, () =>
            Commands.SendMessageAsync(project, command with { Mentions = [clone.AgentId] }, fixture.Options()));
        var ordinary = command with { StartNewBranch = null };
        Assert.DoesNotContain("start_new_branch", JsonSerializer.Serialize(ordinary, HarnessJson.Options));
        await Commands.SendMessageAsync(project, ordinary, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Commands.SendMessageAsync(project, command, fixture.Options()));
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_branch_start_after_last_deletion_binds_staged_upload_without_creating_an_empty_branch(bool direct)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = direct
            ? (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId, new OpenDirectConversationCommand(), fixture.Options())).Data.ProjectId
            : world.Project.ProjectId;
        var before = await Queries.GetConversationBranchesAsync(project);
        var empty = (await Admin.DeleteConversationBranchAsync(project, before.ActiveBranchId, new DeleteConversationBranchCommand
        {
            ExpectedActiveBranchId = before.ActiveBranchId, ExpectedBranchRevision = before.BranchRevision,
            ExpectedVersion = Assert.Single(before.Branches).Version
        }, fixture.Options())).Data;
        Assert.Equal(Guid.Empty, empty.ActiveBranchId);

        await using var remote = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = fixture.Client.BaseAddress!.ToString(), AccessToken = ServerTestFixture.DesktopToken },
            fixture.App.GetTestClient());
        Assert.True((await remote.ProbeAsync()).Meta.Entries.NewBranchStart);
        var bytes = "new branch file"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var clientId = Guid.NewGuid().ToString("N");
        var begin = new BeginAttachmentUploadRequest
        {
            ClientMessageId = clientId, StartNewBranch = true,
            Items = [new AttachmentUploadItemRequest { Name = "note.txt", ByteSize = bytes.Length, Sha256 = digest }]
        };
        var upload = await remote.BeginAttachmentUploadAsync(project, begin);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () =>
            remote.BeginAttachmentUploadAsync(project, begin with { StartNewBranch = null }));
        var commit = new AttachmentUploadCommitRequest
        {
            Message = new SendMessageCommand { Body = "", ClientMessageId = clientId, StartNewBranch = true },
            Items = [new AttachmentUploadCommitItem { Index = 0, Sha256 = digest }]
        };
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        await ErrorAsync(BusinessErrorCodes.AttachmentUploadIncomplete, () =>
            remote.CommitAttachmentUploadAsync(project, upload.UploadId, commit, options));
        using var stream = new MemoryStream(bytes);
        await remote.UploadAttachmentAsync(project, upload.UploadId, 0, stream, "text/plain", 0, bytes.Length);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => remote.CommitAttachmentUploadAsync(project, upload.UploadId,
            commit with { Message = commit.Message with { StartNewBranch = null } }, options));
        // Invalid context is detected after the pending branch and activation were prepared.
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => remote.CommitAttachmentUploadAsync(project, upload.UploadId,
            commit with { Message = commit.Message with { ContextBranchIds = [before.ActiveBranchId] } }, options));
        var unchanged = await Queries.GetConversationBranchesAsync(project);
        Assert.Empty(unchanged.Branches);
        Assert.Equal(Guid.Empty, unchanged.ActiveBranchId);
        Assert.Equal(empty.BranchRevision, unchanged.BranchRevision);

        var sent = await remote.CommitAttachmentUploadAsync(project, upload.UploadId, commit, options);
        var replay = await remote.CommitAttachmentUploadAsync(project, upload.UploadId, commit, options);
        Assert.Equal(sent.CommandId, replay.CommandId);
        Assert.Equal(sent.Data.BranchId, replay.Data.BranchId);
        Assert.True(sent.Data.Branch!.IsActive);
        Assert.Equal(2, sent.Data.Branch.Ordinal);
        var current = await Queries.GetConversationBranchesAsync(project);
        Assert.Equal(sent.Data.BranchId, current.ActiveBranchId);
        Assert.Equal(empty.BranchRevision + 1, current.BranchRevision);
        Assert.Equal(1, Assert.Single(current.Branches).MessageCount);
        Assert.Single((await Queries.GetMessageAsync(project, sent.Data.MessageId)).Attachments);
    }
}
