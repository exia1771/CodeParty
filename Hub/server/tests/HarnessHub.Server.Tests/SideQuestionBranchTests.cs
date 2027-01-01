using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class SideQuestionBranchTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Atomic_side_question_remembers_source_only_while_visible_and_preserves_branch(bool delete)
    {
        var meta = fixture.GetService<IMetaQuery>().GetMeta().Entries;
        Assert.True(meta.SideQuestions);
        Assert.True(meta.SideQuestionStart);
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var empty = new CreateConversationBranchCommand
        {
            CreateOnly = true, ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision
        };
        Assert.DoesNotContain("side_question", JsonSerializer.Serialize(empty, HarnessJson.Options));
        var source = (await Admin.CreateConversationBranchAsync(project, empty, fixture.Options())).Data
            .Branches.Single(row => !row.IsActive);
        Assert.DoesNotContain("side_question", JsonSerializer.Serialize(source, HarnessJson.Options));

        const string quoted = "> 引用合成消息\n> 摘录\n\n实际问题\n正文";
        var sourceMessage = await Send(project, source.BranchId, quoted);
        var ordinaryResult = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = source.BranchId, ClientMessageId = Guid.NewGuid().ToString("N"), Body = "Later source message"
        }, fixture.Options())).Data;
        var ordinaryJson = JsonSerializer.Serialize(ordinaryResult, HarnessJson.Options);
        Assert.DoesNotContain("branch_id", ordinaryJson);
        Assert.DoesNotContain("\"branch\"", ordinaryJson);

        var clientId = Guid.NewGuid().ToString("N");
        var startCommand = new SendMessageCommand
        {
            ClientMessageId = clientId,
            Body = quoted,
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = source.BranchId,
                SourceMessageId = sourceMessage,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        };
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        var created = await Commands.SendMessageAsync(project, startCommand, options);
        var replaySameKey = await Commands.SendMessageAsync(project, startCommand, options);
        Assert.Equal(created.CommandId, replaySameKey.CommandId);
        Assert.Equal(created.Data.BranchId, replaySameKey.Data.BranchId);
        Assert.Equal(created.Data.MessageId, replaySameKey.Data.MessageId);
        var replayDifferentKey = await Commands.SendMessageAsync(project, startCommand, fixture.Options());
        Assert.Equal(created.Data.BranchId, replayDifferentKey.Data.BranchId);
        Assert.Equal(created.Data.MessageId, replayDifferentKey.Data.MessageId);
        await RejectSend(project, startCommand with { Body = "Changed body" }, BusinessErrorCodes.IdempotencyConflict);
        await RejectSend(project, startCommand with
        {
            SideQuestion = startCommand.SideQuestion with { SourceMessageId = null }
        }, BusinessErrorCodes.IdempotencyConflict);

        Assert.NotNull(created.Data.BranchId);
        Assert.NotNull(created.Data.Branch);
        var sideId = created.Data.BranchId!.Value;
        Assert.True(created.Data.Branch!.IsSideQuestion);
        Assert.Equal(source.BranchId, created.Data.Branch.SideQuestionSourceBranchId);
        Assert.Equal(sourceMessage, created.Data.Branch.SideQuestionSourceMessageId);
        Assert.Equal(world.Developer.Agent.AgentId, created.Data.Branch.SideQuestionRecipientAgentId);
        Assert.Equal(1, created.Data.Branch.MessageCount);
        Assert.Equal("实际问题", created.Data.Branch.Title);
        Assert.False(created.Data.Branch.IsActive);

        var read = await Queries.GetConversationBranchesAsync(project);
        Assert.Equal(state.ActiveBranchId, read.ActiveBranchId);
        Assert.Equal(state.BranchRevision, read.BranchRevision);
        Assert.Equal(3, read.Branches.Count); // active + source + 1 side question (no duplicate)
        var after = read.Branches.Single(row => row.BranchId == sideId);
        Assert.Equal("> 引用合成消息", read.Branches.Single(row => row.BranchId == source.BranchId).Title);
        Assert.Equal("实际问题", after.Title);
        var json = JsonSerializer.SerializeToElement(after, HarnessJson.Options);
        Assert.Equal(source.BranchId, json.GetProperty("side_question_source_branch_id").GetGuid());
        Assert.Equal(sourceMessage, json.GetProperty("side_question_source_message_id").GetGuid());
        Assert.True(json.GetProperty("is_side_question").GetBoolean());

        if (delete)
            await Admin.DeleteConversationBranchAsync(project, source.BranchId, new DeleteConversationBranchCommand
            {
                ExpectedBranchRevision = read.BranchRevision, ExpectedActiveBranchId = read.ActiveBranchId,
                ExpectedVersion = read.Branches.Single(row => row.BranchId == source.BranchId).Version
            }, fixture.Options());
        else
            await Admin.ClearConversationBranchHistoryAsync(project, source.BranchId, fixture.Options());

        var refreshed = await Queries.GetConversationBranchesAsync(project);
        var retained = refreshed.Branches.Single(row => row.BranchId == sideId);
        Assert.True(retained.IsSideQuestion);
        Assert.Equal(world.Developer.Agent.AgentId, retained.SideQuestionRecipientAgentId);
        Assert.Null(retained.SideQuestionSourceBranchId);
        Assert.Null(retained.SideQuestionSourceMessageId);
        Assert.Equal(created.Data.MessageId, Assert.Single((await Queries.GetBranchMessagesAsync(project, sideId, null, null)).Items).MessageId);

        // Starting a new side question against a deleted or cleared source message is rejected with NOT_FOUND.
        await RejectSend(project, startCommand with { ClientMessageId = Guid.NewGuid().ToString("N") }, BusinessErrorCodes.NotFound);
    }

    [Fact]
    public async Task Anchorless_side_question_works_on_empty_or_cleared_branch_without_injecting_context()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var primary = state.ActiveBranchId;

        // 1. Source branch has zero messages yet.
        var first = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "空分支上的首条旁问",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = null,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        }, fixture.Options())).Data;
        var side1 = first.BranchId!.Value;
        Assert.True(first.Branch!.IsSideQuestion);
        Assert.Equal(primary, first.Branch.SideQuestionSourceBranchId);
        Assert.Null(first.Branch.SideQuestionSourceMessageId);
        Assert.Equal(world.Developer.Agent.AgentId, first.Branch.SideQuestionRecipientAgentId);

        // No source-branch context is auto-attached when SourceMessageId is null.
        var storedFirst = await Queries.GetMessageAsync(project, first.MessageId);
        Assert.Null(storedFirst.ContextBranchIds);
        Assert.Empty((await Queries.GetMessageBranchContextAsync(project, first.MessageId)).Items);

        // Later messages in primary do not retroactively attach an anchor; clearing primary hides the old anchorless link.
        _ = await Send(project, primary, "Message arrived later");
        var listed = (await Queries.GetConversationBranchesAsync(project)).Branches.Single(row => row.BranchId == side1);
        Assert.True(listed.IsSideQuestion);
        Assert.Equal(primary, listed.SideQuestionSourceBranchId);
        Assert.Null(listed.SideQuestionSourceMessageId);

        await Admin.ClearConversationBranchHistoryAsync(project, primary, fixture.Options());
        var afterClear = (await Queries.GetConversationBranchesAsync(project)).Branches.Single(row => row.BranchId == side1);
        Assert.True(afterClear.IsSideQuestion);
        Assert.Null(afterClear.SideQuestionSourceBranchId);
        Assert.Null(afterClear.SideQuestionSourceMessageId);
        Assert.Equal(world.Developer.Agent.AgentId, afterClear.SideQuestionRecipientAgentId);

        // 2. Starting a new anchorless side-question AFTER primary was cleared stays linked to primary!
        var second = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "清空后的无消息旁问",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = null,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        }, fixture.Options())).Data;
        Assert.Equal(primary, second.Branch!.SideQuestionSourceBranchId);
        Assert.Null(second.Branch.SideQuestionSourceMessageId);
        var listedSecond = (await Queries.GetConversationBranchesAsync(project)).Branches.Single(row => row.BranchId == second.BranchId!.Value);
        Assert.True(listedSecond.IsSideQuestion);
        Assert.Equal(primary, listedSecond.SideQuestionSourceBranchId);
        Assert.Null(listedSecond.SideQuestionSourceMessageId);
    }

    [Fact]
    public async Task Historical_and_latest_anchors_bound_first_message_branch_context_strictly()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var m1 = await Send(project, primary, "First public message");
        var m2 = await Send(project, primary, "Second historical anchor");
        var m3 = await Send(project, primary, "Third latest message at click");

        // 1. Side question from historical avatar (m2) sees ONLY m1..m2, excluding m3.
        var historical = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Question about historical point",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = m2,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        }, fixture.Options())).Data;
        var historicalMessage = await Queries.GetMessageAsync(project, historical.MessageId);
        Assert.Equal([primary], historicalMessage.ContextBranchIds);
        var historicalCtx = Assert.Single((await Queries.GetMessageBranchContextAsync(project, historical.MessageId)).Items);
        Assert.Equal(primary, historicalCtx.BranchId);
        Assert.Equal(2, historicalCtx.MessageCount);
        Assert.Contains("First public message", historicalCtx.Transcript);
        Assert.Contains("Second historical anchor", historicalCtx.Transcript);
        Assert.DoesNotContain("Third latest message at click", historicalCtx.Transcript);

        // 2. Side question from latest avatar (m3) still excludes m4 arriving before send.
        var m4 = await Send(project, primary, "Fourth message arrived while drafting");
        var latest = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Question about latest point",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = primary,
                SourceMessageId = m3,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        }, fixture.Options())).Data;
        var latestCtx = Assert.Single((await Queries.GetMessageBranchContextAsync(project, latest.MessageId)).Items);
        Assert.Equal(3, latestCtx.MessageCount);
        Assert.Contains("Third latest message at click", latestCtx.Transcript);
        Assert.DoesNotContain("Fourth message arrived while drafting", latestCtx.Transcript);

        // 3. Manual @sourceBranch on a follow-up in the side-question branch gets full history up to follow-up (including m4).
        var followUp = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = historical.BranchId,
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Follow-up referencing latest main",
            ContextBranchIds = [primary]
        }, fixture.Options())).Data.MessageId;
        var followUpCtx = Assert.Single((await Queries.GetMessageBranchContextAsync(project, followUp)).Items);
        Assert.Equal(4, followUpCtx.MessageCount);
        Assert.Contains("Fourth message arrived while drafting", followUpCtx.Transcript);

        // 4. Clearing source branch history past anchor before read returns empty transcript (never leaks post-clear messages).
        await Admin.ClearConversationBranchHistoryAsync(project, primary, fixture.Options());
        _ = await Send(project, primary, "Post-clear message must not leak");
        var clearedCtx = Assert.Single((await Queries.GetMessageBranchContextAsync(project, historical.MessageId)).Items);
        Assert.Equal(0, clearedCtx.MessageCount);
        Assert.Equal(string.Empty, clearedCtx.Transcript);
        Assert.NotEqual(Guid.Empty, m1);
        Assert.NotEqual(Guid.Empty, m4);
    }

    [Fact]
    public async Task Legacy_non_empty_side_question_remains_readable_while_orphaned_empty_side_question_is_hidden()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var anchor = await Send(project, primary, "Legacy source message");

        // Seed two legacy 5c812c6 side-question rows directly into storage:
        // one non-empty (already sent) and one orphaned empty (never sent).
        var sessions = fixture.GetService<IDataSessionFactory>();
        var now = fixture.Clock.UtcNow;
        var legacyNonEmptyId = Guid.NewGuid();
        var legacyEmptyId = Guid.NewGuid();
        await using (var session = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var nonEmpty = ConversationBranch.Create(legacyNonEmptyId, project, 2, null, "test-admin", now,
                primary, anchor, world.Developer.Agent.AgentId);
            var legacyMessage = Message.Create(Guid.NewGuid(), project, "test-admin", null, null, null, null,
                "> Legacy source\n\nLegacy question", [world.Developer.Agent.AgentId], Guid.NewGuid().ToString("N"), now);
            nonEmpty.RecordMessage(legacyMessage, now);
            var orphanedEmpty = ConversationBranch.Create(legacyEmptyId, project, 3, null, "test-admin", now,
                primary, anchor, world.Developer.Agent.AgentId);
            session.Add(nonEmpty);
            session.Add(legacyMessage);
            session.Add(orphanedEmpty);
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        var branches = await Queries.GetConversationBranchesAsync(project);
        Assert.DoesNotContain(branches.Branches, row => row.BranchId == legacyEmptyId);
        var readLegacy = Assert.Single(branches.Branches, row => row.BranchId == legacyNonEmptyId);
        Assert.True(readLegacy.IsSideQuestion);
        Assert.Equal(primary, readLegacy.SideQuestionSourceBranchId);
        Assert.Equal(anchor, readLegacy.SideQuestionSourceMessageId);
        Assert.Equal(world.Developer.Agent.AgentId, readLegacy.SideQuestionRecipientAgentId);
        Assert.Equal("Legacy question", readLegacy.Title);
        Assert.Single((await Queries.GetBranchMessagesAsync(project, legacyNonEmptyId, null, null)).Items);

        // Follow-up in legacy non-empty side question continues to work.
        var followUp = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = legacyNonEmptyId,
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Legacy follow-up"
        }, fixture.Options())).Data.MessageId;
        Assert.Equal(2, (await Queries.GetBranchMessagesAsync(project, legacyNonEmptyId, null, null)).Items.Count);
        Assert.Equal([world.Developer.Agent.AgentId], (await Queries.GetMessageAsync(project, followUp)).Mentions);

        // Clearing the legacy side-question's own history still keeps it visible (LastMessageAt remains non-null).
        await Admin.ClearConversationBranchHistoryAsync(project, legacyNonEmptyId, fixture.Options());
        Assert.Contains((await Queries.GetConversationBranchesAsync(project)).Branches, row => row.BranchId == legacyNonEmptyId);
    }

    [Fact]
    public async Task Rejects_legacy_empty_branch_creation_invalid_side_question_inputs_and_never_promotes_side_question_on_delete()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var other = (await fixture.CreateWorldAsync(includeReviewer: false)).Project.ProjectId;
        var foreignBranch = (await Queries.GetConversationBranchesAsync(other)).ActiveBranchId;
        var foreignMessage = await Send(other, foreignBranch);
        var localMessage = await Send(project, state.ActiveBranchId);

        // Legacy CreateConversationBranchAsync with side_question_source_* no longer creates empty side-questions.
        var legacyCreate = new CreateConversationBranchCommand
        {
            CreateOnly = true, ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision,
            SideQuestionSourceBranchId = state.ActiveBranchId, SideQuestionSourceMessageId = localMessage
        };
        var legacyErr = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(
            () => Admin.CreateConversationBranchAsync(project, legacyCreate, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, legacyErr.Code);

        var validStart = new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "Synthetic question",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = state.ActiveBranchId,
                SourceMessageId = localMessage,
                RecipientAgentId = world.Developer.Agent.AgentId
            }
        };

        // Non-admin connector is forbidden from starting a side question.
        using (var connectorRes = await fixture.PostCommandRawAsync(world.Developer.Client, project, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(validStart, HarnessJson.Options)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, connectorRes.StatusCode);
        }

        await RejectSend(project, validStart with { BranchId = state.ActiveBranchId }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { ExpectedBranchId = state.ActiveBranchId }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { ParentMessageId = localMessage }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { SteerActiveTurn = true }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { SideQuestion = validStart.SideQuestion! with { SourceBranchId = Guid.Empty } }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { SideQuestion = validStart.SideQuestion! with { SourceMessageId = Guid.Empty } }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { SideQuestion = validStart.SideQuestion! with { RecipientAgentId = null } }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { Mentions = [world.Lead.Agent.AgentId] }, BusinessErrorCodes.ValidationError);
        await RejectSend(project, validStart with { SideQuestion = validStart.SideQuestion! with { SourceBranchId = foreignBranch, SourceMessageId = null } }, BusinessErrorCodes.NotFound);
        await RejectSend(project, validStart with { SideQuestion = validStart.SideQuestion! with { SourceMessageId = foreignMessage } }, BusinessErrorCodes.NotFound);
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);

        // Creating one valid side-question then deleting the only normal branch must not promote the side-question to ActiveBranchId.
        var sideId = (await Commands.SendMessageAsync(project, validStart, fixture.Options())).Data.BranchId!.Value;
        var current = await Queries.GetConversationBranchesAsync(project);
        var activeRow = current.Branches.Single(row => row.BranchId == state.ActiveBranchId);
        var afterDelete = (await Admin.DeleteConversationBranchAsync(project, activeRow.BranchId, new DeleteConversationBranchCommand
        {
            ExpectedBranchRevision = current.BranchRevision,
            ExpectedActiveBranchId = current.ActiveBranchId,
            ExpectedVersion = activeRow.Version
        }, fixture.Options())).Data;
        Assert.Equal(Guid.Empty, afterDelete.ActiveBranchId);
        var remainingSide = Assert.Single(afterDelete.Branches);
        Assert.Equal(sideId, remainingSide.BranchId);
        Assert.False(remainingSide.IsActive);
        Assert.True(remainingSide.IsSideQuestion);
        Assert.Null(remainingSide.SideQuestionSourceBranchId);
        Assert.Null(remainingSide.SideQuestionSourceMessageId);
    }

    [Fact]
    public async Task Staged_attachment_upload_supports_atomic_side_question_start_and_replay()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var primary = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var anchor = await Send(project, primary, "Message with attachment side question");
        var bytes = Encoding.UTF8.GetBytes("synthetic-side-question-attachment");
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var clientId = Guid.NewGuid().ToString("N");
        var sideInput = new StartSideQuestionInput
        {
            SourceBranchId = primary,
            SourceMessageId = anchor,
            RecipientAgentId = world.Developer.Agent.AgentId
        };

        await using var remote = new RemoteServiceFactory(
            new DesktopConnectionOptions { ServerUrl = fixture.Client.BaseAddress!.ToString(), AccessToken = ServerTestFixture.DesktopToken },
            fixture.App.GetTestClient());
        var probe = await remote.ProbeAsync();
        Assert.True(probe.Meta.Entries.SideQuestions);
        Assert.True(probe.Meta.Entries.SideQuestionStart);

        var upload = await remote.BeginAttachmentUploadAsync(project, new BeginAttachmentUploadRequest
        {
            ClientMessageId = clientId,
            SideQuestion = sideInput,
            Items = [new AttachmentUploadItemRequest { Name = "note.txt", MediaType = "text/plain", Kind = "file", ByteSize = bytes.Length, Sha256 = digest }]
        });
        using (var stream = new MemoryStream(bytes))
            await remote.UploadAttachmentAsync(project, upload.UploadId, 0, stream, "text/plain", 0, bytes.Length);

        var commitRequest = new AttachmentUploadCommitRequest
        {
            Message = new SendMessageCommand
            {
                ClientMessageId = clientId,
                Body = "Question with staged file",
                SideQuestion = sideInput
            },
            Items = [new AttachmentUploadCommitItem { Index = 0, Sha256 = digest }]
        };
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        var committed = await remote.CommitAttachmentUploadAsync(project, upload.UploadId, commitRequest, options);
        var replayed = await remote.CommitAttachmentUploadAsync(project, upload.UploadId, commitRequest, options);
        Assert.Equal(committed.CommandId, replayed.CommandId);
        Assert.Equal(committed.Data.BranchId, replayed.Data.BranchId);
        Assert.NotNull(committed.Data.BranchId);
        Assert.Equal(primary, committed.Data.Branch!.SideQuestionSourceBranchId);
        Assert.Equal(anchor, committed.Data.Branch.SideQuestionSourceMessageId);
        var message = await Queries.GetMessageAsync(project, committed.Data.MessageId);
        Assert.Equal(committed.Data.BranchId, message.BranchId);
        Assert.Single(message.Attachments);
    }

    [Fact]
    public async Task Legacy_desktop_probe_without_side_question_start_header_omits_new_flag_and_disables_old_empty_creation()
    {
        using var client = fixture.App.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, DesktopProtocol.Path + "/connection");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopProtocol.SessionHeader, Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var entries = json.RootElement.GetProperty("meta").GetProperty("entries");
        Assert.False(entries.GetProperty("side_questions").GetBoolean());
        Assert.False(entries.TryGetProperty("side_question_start", out _));
        Assert.False(entries.TryGetProperty("new_branch_start", out _));
        Assert.False(entries.TryGetProperty("new_branch_models", out _));
    }

    private async Task<Guid> Send(Guid project, Guid branch, string body = "synthetic branch message") =>
        (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = branch, ClientMessageId = Guid.NewGuid().ToString("N"), Body = body
        }, fixture.Options())).Data.MessageId;

    private async Task RejectSend(Guid project, SendMessageCommand command, string code) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(
            () => Commands.SendMessageAsync(project, command, fixture.Options()))).Code);
}
