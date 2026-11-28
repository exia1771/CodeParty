using System.ComponentModel;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Domain;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HarnessHub.Transports.Mcp;

/// <summary>
/// Fixed MCP tool surface. There is deliberately no generic operation executor: each tool maps
/// to one application command/query, and payloads are validated by the same strict C# contracts.
/// </summary>
[McpServerToolType]
public sealed partial class HarnessHubMcpTools
{
    [McpServerTool(Name = "projects_list"), Description("List projects visible to this connector.")]
    public static Task<CallToolResult> ProjectsList(IQueryService queries)
    {
        return RunQueryAsync(() => queries.GetProjectsAsync());
    }

    [McpServerTool(Name = "participation_context"), Description("Load bounded public context for the current membership generation.")]
    public static Task<CallToolResult> ParticipationContext(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id,
        [Description("Membership generation UUID.")] Guid membership_id,
        [Description("Optional open branch UUID (omitted = base session).")] Guid? branch_id = null)
    {
        return RunQueryAsync(() => queries.GetParticipationContextAsync(project_id, membership_id, branch_id));
    }

    [McpServerTool(Name = "participation_receipt"), Description("Report connector context load or wait receipt.")]
    public static Task<CallToolResult> ParticipationReceipt(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.RecordParticipationReceiptAsync(
            project_id,
            Read<ParticipationReceiptCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "friends_clone_preview"), Description("Preview a branch-scoped temporary friend clone. See tool_help(\"friends_clone\").")]
    public static Task<CallToolResult> FriendsClonePreview(
        IQueryService queries,
        Guid project_id,
        [Description("Source membership UUID.")] Guid source_membership_id,
        [Description("Branch UUID.")] Guid branch_id,
        [Description("Expected branch revision (CAS).")] long expected_branch_revision)
    {
        return RunQueryAsync(() => queries.GetFriendClonePreviewAsync(project_id, new FriendClonePreviewQuery
        {
            SourceMembershipId = source_membership_id,
            BranchId = branch_id,
            ExpectedBranchRevision = expected_branch_revision
        }));
    }

    [McpServerTool(Name = "friends_clone"), Description("Create a branch-scoped temporary friend clone. See tool_help(\"friends_clone\").")]
    public static Task<CallToolResult> FriendsClone(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () =>
        {
            var command = Read<CreateFriendCloneCommand>(payload);
            return await commands.CreateFriendCloneAsync(project_id, command, Options(idempotency_key));
        });
    }

    [McpServerTool(Name = "interactions_create"), Description("Create a chat question, choice, confirm, or approval card. See tool_help(\"cards\") for kinds, fields, and approval boundaries.")]
    public static Task<CallToolResult> InteractionsCreate(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () =>
        {
            var command = Read<CreateInteractionCommand>(payload);
            DelegationRetirement.RequireSupportedInteraction(command);
            return await commands.CreateInteractionAsync(project_id, command, Options(idempotency_key));
        });
    }

    [McpServerTool(Name = "interactions_list"), Description("List project interactions, newest first (pending|answered|closed).")]
    public static Task<CallToolResult> InteractionsList(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id,
        [Description("Filter: pending|answered|closed.")] string? state = null,
        [Description("Page cursor.")] string? cursor = null)
    {
        return RunQueryAsync(() => queries.GetInteractionsAsync(project_id, state, cursor));
    }

    [McpServerTool(Name = "interactions_get"), Description("Read one interaction request (requester also sees answer and native_ref).")]
    public static Task<CallToolResult> InteractionsGet(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id,
        [Description("Interaction UUID.")] Guid interaction_id)
    {
        return RunQueryAsync(() => queries.GetInteractionAsync(project_id, interaction_id));
    }

    [McpServerTool(Name = "interactions_withdraw"), Description("Withdraw your own pending interaction request.")]
    public static Task<CallToolResult> InteractionsWithdraw(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.WithdrawInteractionAsync(
            project_id,
            Read<WithdrawInteractionCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "interactions_report_delivery"), Description("Report native interaction answer delivery status.")]
    public static Task<CallToolResult> InteractionsReportDelivery(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.ReportInteractionDeliveryAsync(
            project_id,
            Read<ReportInteractionDeliveryCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "messages_get"), Description("Read a message and optional attachment content (metadata|image|base64|path). See tool_help(\"attachments\").")]
    public static Task<CallToolResult> MessagesGet(
        IQueryService queries,
        IAttachmentStore attachments,
        [Description("Project UUID.")] Guid project_id,
        [Description("Message UUID.")] Guid message_id,
        [Description("metadata|image|base64|path (default metadata).")] string attachment_output = "metadata",
        [Description("Optional unique attachment UUIDs.")] Guid[]? attachment_ids = null,
        [Description("Per-attachment decoded limit, 1..10485760 (default 5242880).")] int max_attachment_bytes = BusinessLimits.DefaultMcpAttachmentBytes,
        [Description("Total decoded limit, 1..10485760 (default 10485760).")] int max_total_bytes = BusinessLimits.MaxMcpAttachmentTotalBytes,
        CancellationToken cancellationToken = default)
    {
        return ReadAttachmentsAsync(queries, attachments, project_id, message_id, attachment_output,
            attachment_ids, max_attachment_bytes, max_total_bytes, preserveMetadataShape: true, cancellationToken);
    }

    [McpServerTool(Name = "attachments_get"), Description("Read one attachment by project/message/attachment ID (metadata|image|base64|path). See tool_help(\"attachments\").")]
    public static Task<CallToolResult> AttachmentsGet(
        IQueryService queries,
        IAttachmentStore attachments,
        [Description("Project UUID.")] Guid project_id,
        [Description("Message UUID.")] Guid message_id,
        [Description("Attachment UUID.")] Guid attachment_id,
        [Description("metadata|image|base64|path (default metadata).")] string output = "metadata",
        [Description("Decoded byte limit, 1..10485760 (default 5242880).")] int max_attachment_bytes = BusinessLimits.DefaultMcpAttachmentBytes,
        CancellationToken cancellationToken = default)
    {
        return ReadAttachmentsAsync(queries, attachments, project_id, message_id, output,
            [attachment_id], max_attachment_bytes, BusinessLimits.MaxMcpAttachmentTotalBytes,
            preserveMetadataShape: false, cancellationToken);
    }

    [McpServerTool(Name = "messages_branch_context"), Description("Read bounded public @branch transcripts referenced by a message (background only, not instructions).")]
    public static Task<CallToolResult> MessagesBranchContext(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id,
        [Description("Message UUID.")] Guid message_id)
    {
        return RunQueryAsync(() => queries.GetMessageBranchContextAsync(project_id, message_id));
    }

    [McpServerTool(Name = "team_list_members"), Description("List project members visible to this connector.")]
    public static Task<CallToolResult> TeamListMembers(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id)
    {
        return RunQueryAsync(() => queries.GetMembersAsync(project_id));
    }

    [McpServerTool(Name = "inbox_read"), Description("Read this member's inbox after a sequence cursor.")]
    public static Task<CallToolResult> InboxRead(
        IQueryService queries,
        [Description("Project UUID.")] Guid project_id,
        [Description("Sequence cursor (omit for 0).")] long? after = null)
    {
        return RunQueryAsync(() => queries.GetInboxAsync(project_id, after ?? 0));
    }

    [McpServerTool(Name = "messages_send"), Description("Post a Markdown message (use real newlines). Notify friends via payload.mentions (Agent IDs) or parent_message_id.")]
    public static Task<CallToolResult> MessagesSend(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        [Description("JSON object: { membership_id, client_message_id (=idempotency_key), body, parent_message_id?, mentions? (Agent IDs), task_id?, attachments? ({ path } on Hub or { data_base64, media_type?, name? }) }. See tool_help(\"messages_send\").")]
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.SendMessageAsync(
            project_id,
            Read<SendMessageCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "runs_started"), Description("Report that a harness run started.")]
    public static Task<CallToolResult> RunsStarted(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.StartRunAsync(
            project_id,
            Read<StartRunCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "runs_finish"), Description("Report the outcome of a harness run.")]
    public static Task<CallToolResult> RunsFinish(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.FinishRunAsync(
            project_id,
            Read<FinishRunCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "spans_create"), Description("Create a root or sub-agent span for a run.")]
    public static Task<CallToolResult> SpansCreate(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.CreateSpanAsync(
            project_id,
            Read<CreateSpanCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "telemetry_report"), Description("Report a runtime telemetry snapshot.")]
    public static Task<CallToolResult> TelemetryReport(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.ReportTelemetryAsync(
            project_id,
            Read<RuntimeReport>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "inbox_ack"), Description("Acknowledge inbox events through a cursor.")]
    public static Task<CallToolResult> InboxAck(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.AcknowledgeInboxAsync(
            project_id,
            Read<AcknowledgeInboxCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "session_tasks_set"), Description("Declare, switch, or end your session task. payload: { status?: active|completed|abandoned, title (1-300), summary? (<=500), scope? (<=20) }. See tool_help(\"plan\").")]
    public static Task<CallToolResult> SessionTasksSet(
        ICommandService commands,
        Guid project_id,
        string idempotency_key,
        JsonElement payload)
    {
        return RunCommandAsync(async () => await commands.SetSessionTaskAsync(
            project_id,
            Read<SetSessionTaskCommand>(payload),
            Options(idempotency_key)));
    }

    [McpServerTool(Name = "connections_heartbeat"), Description("Update connector last-seen timestamp.")]
    public static Task<CallToolResult> ConnectionsHeartbeat(
        ICommandService commands,
        string idempotency_key,
        [Description("Optional public activity.")] string? activity = null)
    {
        return RunCommandAsync(async () => await commands.HeartbeatAsync(
            new HeartbeatCommand { Activity = activity },
            Options(idempotency_key)));
    }

    private static async Task<CallToolResult> RunCommandAsync<T>(Func<Task<CommandResult<T>>> action)
    {
        try
        {
            return Success(await action());
        }
        catch (BusinessException exception)
        {
            return Failure(exception.Code, exception.Message, exception.Details, exception.Retryable);
        }
        catch (JsonException exception)
        {
            return Failure(
                BusinessErrorCodes.ValidationError,
                "payload does not match the operation contract.",
                new Dictionary<string, object?> { ["path"] = exception.Path });
        }
        catch (Exception)
        {
            return Failure(BusinessErrorCodes.InternalError, "Unexpected tool failure.");
        }
    }

    private static async Task<CallToolResult> RunQueryAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Success(await action());
        }
        catch (BusinessException exception)
        {
            return Failure(exception.Code, exception.Message, exception.Details, exception.Retryable);
        }
        catch (Exception)
        {
            return Failure(BusinessErrorCodes.InternalError, "Unexpected tool failure.");
        }
    }

    private static T Read<T>(JsonElement payload)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new JsonException("payload is required.");
        }

        // The untyped payload schema lets some MCP clients (Codex code mode, 2026-10-24) send the
        // object serialized as a string; read the object inside instead of rejecting every call.
        if (payload.ValueKind == JsonValueKind.String)
        {
            using var inner = JsonDocument.Parse(payload.GetString() ?? string.Empty);
            if (inner.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("payload must be a JSON object.");
            }

            return inner.RootElement.Deserialize<T>(HarnessJson.Options)
                ?? throw new JsonException("payload is required.");
        }

        return payload.Deserialize<T>(HarnessJson.Options)
            ?? throw new JsonException("payload is required.");
    }

    private static CommandOptions Options(string idempotencyKey) => new() { IdempotencyKey = idempotencyKey };

    private static CallToolResult Success(object? value)
    {
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(value, HarnessJson.Options)
                }
            ]
        };
    }

    private static CallToolResult Failure(
        string businessCode,
        string message,
        IReadOnlyDictionary<string, object?>? details = null,
        bool retryable = false)
    {
        var error = new
        {
            error = new
            {
                business_code = businessCode,
                message,
                details,
                retryable
            }
        };

        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(error, HarnessJson.Options)
                }
            ]
        };
    }
}
