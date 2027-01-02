using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Serialization;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<SendMessageResult>> SendMessageAsync(
        Guid projectId,
        SendMessageCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default) =>
        SendMessageCoreAsync(projectId, command, options, null, null, cancellationToken);

    internal Task<CommandResult<SendMessageResult>> SendStagedMessageAsync(
        Guid projectId,
        Guid uploadId,
        AttachmentUploadCommitRequest request,
        CommandOptions options,
        Func<PreparedStagedAttachments> prepare,
        CancellationToken cancellationToken) =>
        SendMessageCoreAsync(projectId, request.Message, options, prepare,
            new { upload_id = uploadId, request }, cancellationToken);

    private Task<CommandResult<SendMessageResult>> SendMessageCoreAsync(
        Guid projectId,
        SendMessageCommand command,
        CommandOptions options,
        Func<PreparedStagedAttachments>? prepareStaged,
        object? requestIdentity,
        CancellationToken cancellationToken)
    {
        return executor.ExecuteAsync(
            CommandOperations.MessagesSend,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.MessagesSend);
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                var startSideQuestion = command.SideQuestion;
                var startNewBranch = command.StartNewBranch == true;
                var firstProjectBranch = startNewBranch && project.BranchRevision == 0;
                if (command.NewBranchModels is { } models && (!startNewBranch || models.Count == 0))
                    throw Fail.Validation("Model choices require a new conversation.", "new_branch_models");
                var createsBranch = startNewBranch || startSideQuestion is not null;
                if (startNewBranch)
                {
                    ConversationBranches.ValidateNewBranchStart(context.Principal.IsAdmin, command.BranchId, command.ExpectedBranchId, startSideQuestion);
                    if (command.MembershipId is not null)
                        throw Fail.Validation("The desktop does not specify a membership.", "membership_id");
                    if (command.ParentMessageId is not null)
                        throw Fail.Validation("A new branch cannot start with a reply.", "parent_message_id");
                    if (command.TaskId is not null)
                        throw Fail.Validation("task_id is not available when starting a new branch.", "task_id");
                    if (command.SteerActiveTurn == true)
                        throw Fail.Validation("Starting a new branch cannot steer an active turn.", "steer_active_turn");
                    // Validate mentions in the new scope, never against the primary branch or its clones.
                    context.Branch = Guid.NewGuid();
                }
                else if (startSideQuestion is not null)
                {
                    if (!context.Principal.IsAdmin)
                        throw new BusinessException(BusinessErrorCodes.Forbidden,
                            "Only the desktop user can start a side question.",
                            new Dictionary<string, object?> { ["field"] = "side_question" });
                    if (command.BranchId is not null)
                        throw Fail.Validation("Starting a side question must not specify branch_id.", "branch_id");
                    if (command.ExpectedBranchId is not null)
                        throw Fail.Validation("Starting a side question must not specify expected_branch_id.", "expected_branch_id");
                    if (command.ParentMessageId is not null)
                        throw Fail.Validation("The first message of a side question cannot reply to another message.", "parent_message_id");
                    if (command.TaskId is not null)
                        throw Fail.Validation("task_id is not available when starting a side question.", "task_id");
                    if (command.SteerActiveTurn == true)
                        throw Fail.Validation("Starting a side question cannot steer an active turn.", "steer_active_turn");
                }
                else if (context.Principal.IsAdmin)
                {
                    context.Branch = command.BranchId ?? project.ActiveBranchId;
                }
                var attachmentInputs = command.Attachments ?? Array.Empty<MessageAttachmentInput>();
                if (attachmentInputs.Count > BusinessLimits.MaxAttachmentsPerMessage)
                {
                    throw Application.Errors.Fail.Validation(
                        $"attachments may hold at most {BusinessLimits.MaxAttachmentsPerMessage} items.",
                        "attachments");
                }

                // conversation-branches.md §7.1: @branch references are a desktop-only, bounded, ordered list.
                var contextBranchIds = command.ContextBranchIds;
                if (contextBranchIds is not null)
                {
                    if (!context.Principal.IsAdmin)
                        throw new Application.Errors.BusinessException(Contracts.Errors.BusinessErrorCodes.Forbidden,
                            "Only the desktop user can reference conversation branches.",
                            new Dictionary<string, object?> { ["field"] = "context_branch_ids" });
                    if (contextBranchIds.Count is 0 or > Contracts.Branches.ConversationBranchLimits.ContextBranchesPerMessage)
                        throw Application.Errors.Fail.Validation(
                            $"context_branch_ids must hold 1-{Contracts.Branches.ConversationBranchLimits.ContextBranchesPerMessage} branches; omit it otherwise.",
                            "context_branch_ids");
                    for (var index = 0; index < contextBranchIds.Count; index++)
                    {
                        if (contextBranchIds[index] == Guid.Empty || contextBranchIds.Take(index).Contains(contextBranchIds[index]))
                            throw Application.Errors.Fail.Validation("Each referenced branch must be a distinct branch id.", $"context_branch_ids[{index}]");
                    }
                }

                // A picture can be the whole message; text stays required without attachments.
                var hasAttachments = prepareStaged is not null || attachmentInputs.Count > 0;
                var desktopSteer = command.SteerActiveTurn == true;
                if (desktopSteer)
                {
                    context.RequireAdmin();
                    if (contextBranchIds is not null)
                        throw Application.Errors.Fail.Validation("Steering requires a message without branch references.", "steer_active_turn");
                    if (command.ExtensionMentions is { Count: > 0 })
                        throw Application.Errors.Fail.Validation("Steering requires a message without extension mentions.", "steer_active_turn");
                }
                var body = CommandValidation.Text(
                    context.Principal.IsAdmin ? (hasAttachments ? command.Body ?? string.Empty : command.Body) :
                        LiteralNewlineBody.Normalize(hasAttachments ? command.Body ?? string.Empty : command.Body),
                    "body",
                    hasAttachments ? 0 : 1,
                    BusinessLimits.MaxBodyLength);
                var clientMessageId = CommandValidation.VisibleAscii(
                    command.ClientMessageId,
                    "client_message_id",
                    BusinessLimits.MaxClientMessageIdLength);
                var mentions = CommandValidation.Mentions(command.Mentions);
                Guid? startRecipient = null;
                IReadOnlyList<Guid>? effectiveContextBranchIds = contextBranchIds;
                if (startSideQuestion is not null)
                {
                    startRecipient = ConversationBranches.ValidateSideQuestionStart(
                        context.Session, project, startSideQuestion, checkExistence: false);
                    if (startRecipient is null)
                    {
                        if (mentions.Count > 1 || (mentions.Count == 1 && mentions[0] != project.DirectAgentId))
                            throw Fail.Validation("旁问只能发给当前私聊好友。", "mentions");
                    }
                    else
                    {
                        if (mentions.Count > 1 || (mentions.Count == 1 && mentions[0] != startRecipient.Value))
                            throw Fail.Validation("旁问只能发给选定的好友。", "mentions");
                        mentions = [startRecipient.Value];
                    }

                    if (startSideQuestion.SourceMessageId is not null)
                    {
                        var merged = new List<Guid>(1 + (contextBranchIds?.Count ?? 0)) { startSideQuestion.SourceBranchId };
                        if (contextBranchIds is not null)
                        {
                            foreach (var id in contextBranchIds)
                            {
                                if (!merged.Contains(id)) merged.Add(id);
                            }
                        }
                        if (merged.Count > Contracts.Branches.ConversationBranchLimits.ContextBranchesPerMessage)
                            throw Fail.Validation(
                                $"context_branch_ids must hold 1-{Contracts.Branches.ConversationBranchLimits.ContextBranchesPerMessage} branches; omit it otherwise.",
                                "context_branch_ids");
                        effectiveContextBranchIds = merged;
                    }
                }

                if (project.IsDirect && command.TaskId is not null)
                {
                    throw Application.Errors.Fail.Validation(
                        "task_id is not available in a direct conversation.",
                        "task_id");
                }

                // Keep the message actually replied to, separately from the flattened thread root.
                Message? replyTarget = null;
                Guid? parentMessageId = null;
                if (command.ParentMessageId is { } requestedParent)
                {
                    replyTarget = context.Session.Query<Message>()
                        .SingleOrDefault(m => m.Id == requestedParent && m.ProjectId == projectId)
                        ?? throw Application.Errors.Fail.NotFound("Parent message");

                    // Replies are single-level: the thread root stays the grouping anchor.
                    parentMessageId = replyTarget.ParentMessageId ?? replyTarget.Id;
                }

                var effectiveTaskId = command.TaskId ?? (project.IsTaskConversation ? replyTarget?.TaskId ?? project.RootTaskId : null);

                if (effectiveTaskId is not null)
                {
                    _ = context.Session.Query<TaskItem>()
                        .SingleOrDefault(t => t.Id == effectiveTaskId.Value && t.ProjectId == projectId)
                        ?? throw Application.Errors.Fail.NotFound("Task");
                }

                if (startSideQuestion is null)
                {
                    if (startNewBranch && project.DirectAgentId is { } direct)
                    {
                        if (mentions.Any(id => id != direct))
                            throw Fail.Validation("A direct conversation can only address its own friend.", "mentions");
                        if (mentions.Count == 0)
                            ProjectMembership.EnsureTargetMember(context.Session, projectId, direct, "mentions", branchId: context.Branch);
                    }
                    foreach (var mention in mentions)
                    {
                        ProjectMembership.EnsureTargetMember(context.Session, projectId, mention, "mentions",
                            branchId: ConversationBranches.Target(context, project));
                    }
                }

                // Reads files and decodes inline data; done after the cheap checks so a bad
                // request never touches the group's folder.
                var staged = prepareStaged?.Invoke();
                var inline = AttachmentIntake.Prepare(attachmentInputs, project.Repository);
                var hashes = staged is not null ? staged.Items.Select(item => item.Sha256) : inline.Select(item => item.Sha256);

                var existing = context.Session.Query<Message>()
                    .SingleOrDefault(m =>
                        m.ProjectId == projectId &&
                        m.AuthorPrincipalId == context.Principal.PrincipalId &&
                        m.ClientMessageId == clientMessageId);

                if (existing is not null)
                {
                    ConversationBranch? existingBranch = null;
                    if (createsBranch)
                    {
                        existingBranch = context.Session.QueryNoTracking<ConversationBranch>()
                            .SingleOrDefault(row => row.ProjectId == projectId && row.BranchId == existing.BranchId);
                        if (existingBranch is null || (startNewBranch && existingBranch.IsSideQuestion))
                            throw Fail.IdempotencyConflict();
                    }
                    if (startSideQuestion is not null)
                    {
                        var sameSideQuestion = existingBranch is { IsSideQuestion: true } &&
                            existingBranch.SideQuestionSourceBranchId == startSideQuestion.SourceBranchId &&
                            existingBranch.SideQuestionSourceMessageId == startSideQuestion.SourceMessageId &&
                            existingBranch.SideQuestionRecipientAgentId == startRecipient;
                        if (!sameSideQuestion)
                            throw Application.Errors.Fail.IdempotencyConflict();
                    }
                    // Replays use the original branch, even after the user has switched the primary branch.
                    else if (context.Principal.IsAdmin && mentions.Count == 0 && existing.Mentions is [var recipient] &&
                        context.Session.QueryNoTracking<ConversationBranch>().Any(row => row.BranchId == existing.BranchId &&
                            row.ProjectId == projectId && row.SideQuestionRecipientAgentId == recipient))
                        mentions = existing.Mentions;
                    var existingHashes = context.Session.Query<MessageAttachment>()
                        .Where(a => a.MessageId == existing.Id)
                        .OrderBy(a => a.Ordinal)
                        .Select(a => a.Sha256)
                        .ToList();
                    // Rows written before reply_to_message_id existed only carry the thread root;
                    // accept both shapes so a retry after an upgrade is not a false conflict.
                    var sameReplyTarget =
                        command.ParentMessageId == existing.ReplyToMessageId ||
                        command.ParentMessageId == existing.ParentMessageId;
                    var existingMentions = SharedSkillRules.ReadMessageMentions(existing.ExtensionMentionsJson);
                    var sameRequest =
                        string.Equals(existing.Body, body, StringComparison.Ordinal) &&
                        existing.ParentMessageId == parentMessageId &&
                        sameReplyTarget &&
                        existing.TaskId == effectiveTaskId &&
                        existing.Mentions.OrderBy(m => m).SequenceEqual(mentions.OrderBy(m => m)) &&
                        (existing.ContextBranchIds ?? []).SequenceEqual(effectiveContextBranchIds ?? []) &&
                        SharedSkillRules.SameMentions(existingMentions, command.ExtensionMentions) &&
                        existingHashes.SequenceEqual(hashes, StringComparer.Ordinal);

                    if (!sameRequest)
                    {
                        throw Application.Errors.Fail.IdempotencyConflict();
                    }

                    if (context.Principal.IsAdmin)
                    {
                        var created = context.Session.Query<EventRecord>().FirstOrDefault(item => item.ProjectId == projectId &&
                            item.Type == "message.created" && item.EntityId == existing.Id);
                        if (desktopSteer != ReceiverTurnSteering.IsRequested(created) || !MatchesBranchStart(created, command))
                            throw Application.Errors.Fail.IdempotencyConflict();
                    }

                    return Task.FromResult(new SendMessageResult
                    {
                        MessageId = existing.Id,
                        ThreadId = existing.ParentMessageId ?? existing.Id,
                        CreatedAt = existing.CreatedAt,
                        BranchId = existingBranch?.BranchId,
                        Branch = existingBranch is not null
                            ? ConversationBranches.View(context.Session, project, existingBranch)
                            : null
                    });
                }

                // A harness output carries its source event's branch from the output fence.
                if (!context.Principal.IsAdmin && command.BranchId is { } claimed && claimed != ConversationBranches.Target(context, project))
                    throw ConversationBranches.Conflict(project, "A harness writes only into the branch of its source event.");
                Guid targetBranch;
                ConversationBranch branch;
                if (createsBranch)
                {
                    if (startSideQuestion is not null)
                        _ = ConversationBranches.ValidateSideQuestionStart(context.Session, project, startSideQuestion, checkExistence: true);
                    if (staged is not null && staged.BranchId != (startSideQuestion?.SourceBranchId ?? Guid.Empty))
                        throw ConversationBranches.Conflict(project, "The staged attachments belong to a different or deleted branch.");
                    targetBranch = startNewBranch ? ConversationBranches.Target(context, project) : Guid.NewGuid();
                    branch = ConversationBranch.Create(
                        targetBranch,
                        projectId,
                        ConversationBranches.NextOrdinal(context.Session, projectId),
                        null,
                        context.Principal.PrincipalId,
                        context.Now,
                        startSideQuestion?.SourceBranchId,
                        startSideQuestion?.SourceMessageId,
                        startRecipient);
                    context.Session.Add(branch);
                    context.Branch = targetBranch;
                    AdminService.EmitBranchUpdated(context, branch);
                    if (startNewBranch && !project.HasActiveBranch)
                        AdminService.ActivateBranch(context, project, branch, created: true);
                }
                else
                {
                    targetBranch = ConversationBranches.Target(context, project);
                    if (command.ExpectedBranchId is { } expectedBranch && expectedBranch != targetBranch)
                        throw ConversationBranches.Conflict(project);
                    if (staged is not null && (staged.BranchId != targetBranch ||
                        !context.Session.Query<ConversationBranch>().Any(item => item.ProjectId == projectId &&
                            item.BranchId == targetBranch && item.DeletedAt == null)))
                        throw ConversationBranches.Conflict(project, "The staged attachments belong to a different or deleted branch.");
                    if (replyTarget is not null)
                        ConversationBranches.RequireActive(context, project, replyTarget, "The replied message belongs to another branch.");
                    branch = ConversationBranches.TargetBranch(context, project);
                }

                if (effectiveContextBranchIds is not null)
                {
                    var known = context.Session.Query<ConversationBranch>()
                        .Where(item => item.ProjectId == projectId && item.DeletedAt == null && effectiveContextBranchIds.Contains(item.BranchId))
                        .Select(item => item.BranchId).ToHashSet();
                    for (var index = 0; index < effectiveContextBranchIds.Count; index++)
                    {
                        if (!known.Contains(effectiveContextBranchIds[index]) || effectiveContextBranchIds[index] == targetBranch)
                            throw Application.Errors.Fail.Validation("A referenced branch must be another existing branch of this conversation.",
                                $"context_branch_ids[{index}]");
                    }
                }

                // Keep historical client-message replays above unchanged. Only new sends
                // must not appear successful while omitting an explicitly addressed friend.
                var directedSideQuestion = branch.IsSideQuestion &&
                    (project.ConversationKind == Contracts.Queries.ConversationKinds.Group || branch.SideQuestionRecipientAgentId is not null);
                if (directedSideQuestion)
                    mentions = SideQuestionMentions(context, branch, mentions);
                MessageAddressing.Validate(context, project, targetBranch, body, mentions, replyTarget);
                var resolvedExtensionMentions = SharedSkillRules.ResolveMessageMentions(
                    context.Session, projectId, project.TeamId, targetBranch, command.ExtensionMentions);

                var authorKind = context.Principal.AgentId is not null
                    ? Contracts.Queries.MessageAuthorKinds.Friend
                    : context.Principal.IsAdmin
                        ? Contracts.Queries.MessageAuthorKinds.User
                        : throw Fail.Forbidden("Only an authenticated user or member agent may send messages.");

                var authorConnector = !context.Principal.IsAdmin && context.Principal.ConnectorId is { } connectorId
                    ? context.Session.QueryNoTracking<Connector>().SingleOrDefault(connector =>
                        connector.Id == connectorId && connector.AgentId == context.Principal.AgentId)
                    : null;
                var message = Message.Create(
                    Guid.NewGuid(),
                    projectId,
                    context.Principal.PrincipalId,
                    context.Principal.AgentId,
                    parentMessageId,
                    command.ParentMessageId,
                    effectiveTaskId,
                    body,
                    mentions,
                    clientMessageId,
                    context.Now,
                    authorConnector is null ? null : ReceiverEndpointProfiles.DisplayName(context.Session, authorConnector),
                    authorKind);
                if (directedSideQuestion && context.Principal.IsAdmin)
                    branch.SelectSideQuestionRecipient(mentions[0]);
                branch.RecordMessage(message, context.Now);
                if (effectiveContextBranchIds is not null) message.ReferenceBranches(effectiveContextBranchIds);
                if (resolvedExtensionMentions is { Count: > 0 })
                    message.ReferenceExtensions(ReceiverModelSettingsRules.Json(resolvedExtensionMentions));
                var threadId = parentMessageId ?? message.Id;
                // A side question is one-to-one even when the branch allows ambient group notifications.
                var recipients = directedSideQuestion
                    ? (context.Principal.IsAdmin ? mentions : Array.Empty<Guid>())
                    : ResolveMessageRecipients(context, project, branch.BranchId, replyTarget, threadId, mentions, effectiveTaskId);
                ConversationReceivers.PrepareDelivery(context, project, branch, recipients);
                if (firstProjectBranch)
                    AdminService.InitializeFirstBranchModelDefaults(context, project, command.NewBranchModels);
                if (command.NewBranchModels is { } selections)
                    AdminService.ApplyNewBranchModels(context, project, targetBranch, selections);

                // Bytes go to the content-addressed store before any row: an orphan file after a
                // rollback is harmless, a row without its file is not.
                var attachments = staged is null
                    ? inline.Select(a => new StoredAttachment(a.Description, a.Bytes.Length, a.Sha256,
                        attachmentStore.Store(a.Bytes, a.Sha256, a.Description.Extension))).ToArray()
                    : StoreStagedAttachments(staged, cancellationToken);

                context.Session.Add(message);
                for (var ordinal = 0; ordinal < attachments.Length; ordinal++)
                {
                    var prepared = attachments[ordinal];
                    context.Session.Add(MessageAttachment.Create(
                        Guid.NewGuid(),
                        message.Id,
                        projectId,
                        ordinal,
                        prepared.Description.Kind,
                        prepared.Description.Name,
                        prepared.Description.MediaType,
                        prepared.ByteSize,
                        prepared.Sha256,
                        prepared.StorageRef,
                        prepared.Description.Width,
                        prepared.Description.Height,
                        context.Now));
                }

                var ambientRecipients = directedSideQuestion ? [] : ResolveAmbientMessageRecipients(context, project, branch)
                    .Where(recipient => !recipients.Contains(recipient.AgentId))
                    .ToArray();
                var payload = new Dictionary<string, object?>
                {
                    ["message_id"] = message.Id,
                    ["thread_id"] = threadId,
                    ["reply_to_message_id"] = message.ReplyToMessageId,
                    ["task_id"] = message.TaskId,
                    ["author_principal_id"] = message.AuthorPrincipalId,
                    ["author_agent_id"] = message.AuthorAgentId,
                    ["author_kind"] = Mapping.MessageOrigins.Of(message),
                    ["attachment_count"] = attachments.Length,
                    ["branch_id"] = message.BranchId,
                    ["ambient_recipients"] = ambientRecipients.Select(recipient => new
                    {
                        agent_id = recipient.AgentId,
                        membership_id = recipient.MembershipId,
                        connector_id = recipient.ConnectorId
                    }).ToArray()
                };
                // Preserve the creation intent for client_message_id replays under a different command key.
                if (startNewBranch) payload["start_new_branch"] = true;
                if (command.NewBranchModels is not null) payload["new_branch_models_hash"] = ModelSelectionHash(command);
                // Mark desktop attachments here so clients can retry the same request across Hub versions.
                var autoSteer = !context.Principal.IsAdmin || (hasAttachments && command.SteerActiveTurn is null);
                if (desktopSteer || (autoSteer && !createsBranch && effectiveContextBranchIds is null && resolvedExtensionMentions is null && recipients.Count > 0))
                    payload["steer_active_turn"] = true;
                var messageEvent = context.Emit(
                    "message.created",
                    message.Id,
                    null,
                    payload,
                    recipients.ToArray());
                foreach (var recipient in ambientRecipients)
                    context.NotifyAmbient(messageEvent, recipient.AgentId, recipient.MembershipId, recipient.ConnectorId);
                // branch-sessions.md §4.2 / §4.4: open each recipient's session in this branch (send-to-activate) and
                // drop deliveries to receivers that can only run their base branch.
                context.DeliverInBranch(messageEvent, project, message.BranchId);
                var requiredSideQuestionRecipient = !context.Principal.IsAdmin
                    ? (Guid?)null
                    : directedSideQuestion
                        ? mentions[0]
                        : (branch.IsSideQuestion && project.IsDirect ? project.DirectAgentId : null);
                if (requiredSideQuestionRecipient is { } requiredRecipient && !context.HasDelivery(messageEvent, requiredRecipient) ||
                    startNewBranch && recipients.Any(recipient => !context.HasDelivery(messageEvent, recipient)))
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "接收端尚未确认支持此分支。请等接收端就绪后再发送。");

                return Task.FromResult(new SendMessageResult
                {
                    MessageId = message.Id,
                    ThreadId = threadId,
                    CreatedAt = message.CreatedAt,
                    BranchId = createsBranch ? branch.BranchId : null,
                    Branch = createsBranch ? ConversationBranches.ViewNewBranch(branch, project.ActiveBranchId) : null
                });
            },
            cancellationToken: cancellationToken,
            requestIdentity: requestIdentity);
    }

    private static string? ModelSelectionHash(SendMessageCommand command) => command.NewBranchModels is null
        ? null : CanonicalJson.Sha256(CanonicalJson.Serialize(command.NewBranchModels));

    private static bool MatchesBranchStart(EventRecord? created, SendMessageCommand command)
    {
        if (created is null) return command.StartNewBranch != true;
        using var payload = JsonDocument.Parse(created.PayloadJson);
        var started = payload.RootElement.TryGetProperty("start_new_branch", out var flag) && flag.ValueKind == JsonValueKind.True;
        var hash = payload.RootElement.TryGetProperty("new_branch_models_hash", out var value) ? value.GetString() : null;
        return started == (command.StartNewBranch == true) && hash == ModelSelectionHash(command);
    }

    private static IReadOnlyList<Guid> SideQuestionMentions(CommandContext context, ConversationBranch branch, IReadOnlyList<Guid> mentions)
    {
        var recipient = branch.SideQuestionRecipientAgentId;
        if (!context.Principal.IsAdmin && (recipient is null || recipient != context.Principal.AgentId))
            throw Fail.Forbidden("Only the selected friend may respond to this side question.");
        if (mentions.Count > 1 || (mentions.Count == 1 && recipient.HasValue && mentions[0] != recipient))
            throw Fail.Validation("旁问只能发给选定的好友。", "mentions");
        if (!context.Principal.IsAdmin || mentions.Count == 1) return mentions;
        if (recipient is null) throw Fail.Validation("请为旁问选择一位好友。", "mentions");
        ProjectMembership.EnsureTargetMember(context.Session, branch.ProjectId, recipient.Value, "mentions", branchId: branch.BranchId);
        return [recipient.Value];
    }

    private StoredAttachment[] StoreStagedAttachments(PreparedStagedAttachments staged, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)staged.Items.Max(item => item.ByteSize));
        try
        {
            var stored = new StoredAttachment[staged.Items.Count];
            for (var index = 0; index < stored.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = staged.Items[index];
                using var source = staged.OpenRead(index);
                if (source.Length != item.ByteSize)
                    throw new BusinessException(BusinessErrorCodes.AttachmentContentMismatch, "A staged attachment has the wrong length.");
                var bytes = buffer.AsMemory(0, (int)item.ByteSize);
                source.ReadExactly(bytes.Span);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes.Span)) != item.Sha256)
                    throw new BusinessException(BusinessErrorCodes.AttachmentContentMismatch, "A staged attachment has the wrong digest.");
                var description = AttachmentIntake.Describe(bytes.Span, item.Name, item.MediaType, item.Kind, index);
                stored[index] = new StoredAttachment(description, item.ByteSize, item.Sha256,
                    attachmentStore.Store(bytes, item.Sha256, description.Extension));
            }
            return stored;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed record StoredAttachment(AttachmentDescription Description, long ByteSize, string Sha256, string StorageRef);

    internal sealed record PreparedStagedAttachments(Guid BranchId, IReadOnlyList<AttachmentUploadItemRequest> Items,
        Func<int, Stream> OpenRead);

    /// <summary>
    /// Routes a new message without turning ordinary chat into a broadcast. A direct
    /// conversation always targets its fixed friend. Groups notify mentions and the message actually
    /// replied to (falling back to the most recent other author for the user's own thread), or the
    /// sole ordinary member of a receiver-locked group. Removed, archived and the sender itself are filtered out; mentions and a
    /// reply to the same agent collapse into one inbox entry.
    /// </summary>
    private static IReadOnlyList<Guid> ResolveMessageRecipients(
        CommandContext context,
        Project project,
        Guid branchId,
        Message? replyTarget,
        Guid threadId,
        IReadOnlyList<Guid> mentions,
        Guid? taskId)
    {
        var recipients = new HashSet<Guid>(mentions);

        if (replyTarget is not null)
        {
            var target = replyTarget.AuthorAgentId;
            if (target is null || target == context.Principal.AgentId)
            {
                // The user replied to their own message: continue with the latest other voice
                // in this thread instead of notifying nobody.
                target = MostRecentThreadAuthor(
                    context.Session,
                    project.Id,
                    threadId,
                    context.Principal.AgentId);
            }

            if (target is not null)
            {
                recipients.Add(target.Value);
            }
        }

        if (project.DirectAgentId is { } directAgent)
        {
            recipients.Add(directAgent);
        }
        if (project.IsTaskConversation && context.Principal.IsAdmin && mentions.Count == 0 &&
            (replyTarget is null || recipients.Count == 0 || replyTarget.ClientMessageId.StartsWith("task-request:", StringComparison.Ordinal) ||
             replyTarget.ClientMessageId.StartsWith("task-introduction:", StringComparison.Ordinal)))
        {
            var owner = context.Session.Query<TaskItem>().Where(task => task.Id == taskId).Select(task => task.OwnerAgentId).SingleOrDefault();
            if (owner is { } ownerId) { recipients.Clear(); recipients.Add(ownerId); }
        }

        if (project.ReceiversLocked && context.Principal.IsAdmin && context.Principal.AgentId is null && recipients.Count == 0)
        {
            var ordinaryMembers = (
                from member in context.Session.QueryNoTracking<ProjectMember>()
                join agent in context.Session.QueryNoTracking<Agent>() on member.AgentId equals agent.Id
                where member.ProjectId == project.Id && member.ScopeBranchId == null &&
                      agent.TeamId == project.TeamId && !agent.Archived
                select new { member.AgentId, member.ParticipationConnectorId }).Take(2).ToArray();
            if (ordinaryMembers is [{ ParticipationConnectorId: { } connectorId } sole] &&
                context.Session.QueryNoTracking<Connector>().SingleOrDefault(item =>
                    item.Id == connectorId && item.AgentId == sole.AgentId)?.CanAccess(project.Id) == true)
                recipients.Add(sole.AgentId);
        }

        if (context.Principal.AgentId is { } sender)
        {
            recipients.Remove(sender);
        }

        return recipients
            .Where(agentId => ProjectMembership.IsActiveMember(context.Session, project.Id, agentId, branchId))
            .ToArray();
    }

    private static Guid? MostRecentThreadAuthor(
        IDataSession session,
        Guid projectId,
        Guid threadId,
        Guid? excludeAgentId)
    {
        var query = session.Query<Message>()
            .Where(message =>
                message.ProjectId == projectId &&
                message.AuthorAgentId != null &&
                (message.Id == threadId || message.ParentMessageId == threadId));

        if (excludeAgentId is not null)
        {
            query = query.Where(message => message.AuthorAgentId != excludeAgentId);
        }

        return query
            .OrderByDescending(message => message.CreatedAt)
            .ThenByDescending(message => message.Id)
            .Select(message => message.AuthorAgentId)
            .FirstOrDefault();
    }

    /// <summary>
    /// Optional group participation is evaluated once, when the user message is persisted.
    /// Offline receivers retain their inbox; toggling the setting never rewrites old deliveries.
    /// Ordinary directed recipients keep their existing semantics.
    /// </summary>
    private sealed record AmbientMessageRecipient(Guid AgentId, Guid MembershipId, Guid ConnectorId);

    private static IReadOnlyList<AmbientMessageRecipient> ResolveAmbientMessageRecipients(CommandContext context, Project project, ConversationBranch branch)
    {
        if (!context.Principal.IsAdmin || context.Principal.AgentId is not null ||
            project.IsDirect || !branch.NotifyUnmentionedMembers)
        {
            return Array.Empty<AmbientMessageRecipient>();
        }

        var routes = (
            from member in context.Session.QueryNoTracking<ProjectMember>()
            join agent in context.Session.QueryNoTracking<Agent>() on member.AgentId equals agent.Id
            join connector in context.Session.QueryNoTracking<Connector>() on member.ParticipationConnectorId equals (Guid?)connector.Id
            where member.ProjectId == project.Id && (member.ScopeBranchId == null || member.ScopeBranchId == branch.BranchId) &&
                  !agent.Archived && agent.TeamId == project.TeamId &&
                  connector.AgentId == agent.Id && connector.RevokedAt == null
            select new { AgentId = agent.Id, Member = member, Connector = connector })
            .ToList();

        // Connector project lists are JSON-backed; evaluate their bounded contents in memory.
        return routes
            .Where(route => route.Connector.CanAccess(project.Id))
            .Where(route => route.Member.ReceiverRoutingAutomatic
                ? ConversationReceivers.Resolve(context, project, route.Member, branch).Connector?.Id == route.Connector.Id
                : MemberConnectorWorkspaces.IsBranchWorkspaceReady(context.Session, project, route.Member, branch))
            .Select(route => new AmbientMessageRecipient(route.AgentId, route.Member.MembershipId, route.Connector.Id))
            .OrderBy(recipient => recipient.AgentId)
            .ToArray();
    }
}
