using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Events;
using HarnessHub.Application.Services;
using HarnessHub.Application.Serialization;
using HarnessHub.Application.Validation;
using HarnessHub.Application.Interactions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Commands;

/// <summary>
/// The single write pipeline: authenticate, open an immediate write transaction, deduplicate
/// by idempotency key, authorize, mutate, append events and the command result, commit.
/// </summary>
public sealed class CommandExecutor
{
    private readonly IDataSessionFactory sessions;
    private readonly IPrincipalAccessor accessor;
    private readonly IConnectorAuthenticator authenticator;
    private readonly IEventNotifier notifier;
    private readonly ReceiverInboxNotifier inboxNotifier;
    private readonly IClock clock;
    private readonly RequestDiagnostics? diagnostics;
    private static readonly IReadOnlyDictionary<string, string> OperationPermissions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CommandOperations.MessagesSend] = "messages.send",
            [CommandOperations.InteractionsCreate] = "messages.send",
            [CommandOperations.TasksCreate] = "tasks.create",
            [CommandOperations.TasksDelegate] = "tasks.delegate",
            [CommandOperations.TasksClaim] = "runs.execute",
            [CommandOperations.ReviewsSubmit] = "reviews.submit",
            [CommandOperations.ProposalsCreate] = "tasks.create",
            [CommandOperations.ProposalsRevise] = "tasks.create",
            [CommandOperations.ExecutionsRequest] = "runs.execute",
            [CommandOperations.SpansCreate] = "runs.execute",
            [CommandOperations.TelemetryReport] = "runs.execute"
        };

    /// <summary>
    /// Stored command results live as long as the database, while result records gain or drop
    /// fields in later builds. Replay therefore tolerates members the current record no longer
    /// has and members that did not exist when the row was written (they keep their CLR
    /// defaults). Only local replay is lenient; the wire contract stays strict.
    /// </summary>
    private static readonly JsonSerializerOptions ReplayJsonOptions = CreateReplayJsonOptions();

    private static JsonSerializerOptions CreateReplayJsonOptions()
    {
        return new JsonSerializerOptions(HarnessJson.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    static typeInfo =>
                    {
                        foreach (var property in typeInfo.Properties)
                        {
                            property.IsRequired = false;
                        }
                    }
                }
            }
        };
    }

    /// <summary>Desktop-only conversation list operations (never mapped to HTTP / MCP).</summary>
    internal const string ProjectArchiveOperation = "admin.projects.archive";

    internal const string ProjectRestoreOperation = "admin.projects.restore";

    internal const string ProjectPinOperation = "admin.projects.pin";

    internal const string ProjectHideOperation = "admin.projects.hide";

    /// <summary>The only operations that may target an archived project.</summary>
    private static readonly IReadOnlySet<string> ArchiveOperations =
        new HashSet<string>(StringComparer.Ordinal) { ProjectArchiveOperation, ProjectRestoreOperation };

    /// <summary>Operations that may run inside a direct conversation; everything else is group-scoped.</summary>
    private static readonly IReadOnlySet<string> DirectConversationOperations =
        new HashSet<string>(StringComparer.Ordinal)
        {
            ProjectArchiveOperation,
            ProjectRestoreOperation,
            ProjectPinOperation,
            ProjectHideOperation,
            "admin.receivers.request_session",
            "admin.receivers.request_extensions",
            "admin.receivers.stop_turn",
            "admin.receivers.resume_turn",
            "admin.receivers.retry_event",
            "admin.receivers.permission_mode",
            "admin.branches.permission_default",
            "admin.branches.permission_override",
            // conversation-branches.md §11 and receiver-route-model-settings.md RO-3: direct chats have both.
            "admin.branches.create",
            "admin.branches.switch",
            "admin.branches.rename",
            "admin.branches.delete",
            "admin.branches.update_settings",
            "admin.branches.reopen_sessions",
            "admin.conversation_receiver.set",
            "admin.receivers.route_model_override",
            "admin.friend_clones.create",
            CommandOperations.MessagesSend,
            CommandOperations.InboxAck,
            CommandOperations.ParticipationReceipt,
            CommandOperations.InteractionsCreate,
            CommandOperations.InteractionsRespond,
            CommandOperations.InteractionsWithdraw,
            CommandOperations.InteractionsDelivery,
            CommandOperations.InteractionsApprovalUse,
            CommandOperations.InteractionsApprovalFinish,
            CommandOperations.InteractionsApprovalRevoke,
            CommandOperations.ReceiversReport,
            ReceiverOperations.Thoughts,
            // session-tasks.md §3: direct chats have session tasks too.
            CommandOperations.SessionTasksSet
        };

    public CommandExecutor(
        IDataSessionFactory sessions,
        IPrincipalAccessor accessor,
        IConnectorAuthenticator authenticator,
        IEventNotifier notifier,
        ReceiverInboxNotifier inboxNotifier,
        IClock clock,
        RequestDiagnostics? diagnostics = null)
    {
        this.sessions = sessions;
        this.accessor = accessor;
        this.authenticator = authenticator;
        this.notifier = notifier;
        this.inboxNotifier = inboxNotifier;
        this.clock = clock;
        this.diagnostics = diagnostics;
    }

    public Task<CommandResult<T>> ExecuteAsync<T>(
        string operation,
        Guid projectId,
        CommandOptions options,
        object payload,
        Func<CommandContext, Task<T>> action,
        string? requestId = null,
        Func<T, T>? storageTransform = null,
        CancellationToken cancellationToken = default,
        Func<CommandContext, Task>? authorize = null,
        object? requestIdentity = null)
    {
        return ExecuteCoreAsync(operation, projectId, options, payload, action, requestId, storageTransform, cancellationToken, authorize,
            requestIdentity);
    }

    public Task<CommandResult<T>> ExecuteAdminAsync<T>(
        string operation,
        Guid? projectId,
        CommandOptions options,
        object payload,
        Func<CommandContext, Task<T>> action,
        string? requestId = null,
        Func<T, T>? storageTransform = null,
        CancellationToken cancellationToken = default,
        Func<CommandContext, Task>? authorize = null)
    {
        return ExecuteCoreAsync(operation, projectId, options, payload, action, requestId, storageTransform, cancellationToken, authorize);
    }

    /// <summary>
    /// A Hub-initiated maintenance transaction (branch-sessions.md §6: idle close, background approval timeout) run as the
    /// local administrator: events are written and subscribers woken like any command, but no idempotent command record
    /// is kept, so a periodic sweep does not grow the command ledger.
    /// </summary>
    internal async Task<long> ExecuteSystemAsync(Func<CommandContext, Task> action, CancellationToken cancellationToken)
    {
        var principal = accessor.Current;
        if (!principal.IsAdmin) throw Fail.Forbidden("Only the local Hub may run maintenance.");
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var context = new CommandContext(session, principal, null, clock.UtcNow, Guid.NewGuid(), "sys-" + Guid.NewGuid().ToString("N"));
        await action(context);
        var cursor = await context.FlushEventsAsync(cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        foreach (var eventProjectId in context.Events.Select(item => item.ProjectId).Distinct()) notifier.Notify(eventProjectId, cursor);
        if (context.Events.Any(item => item.Type == "receiver.session_closed"))
            notifier.Notify(EventNotifier.ReceiverWorkspaceChannel, cursor);
        PublishInboxWakes(context);
        return cursor;
    }

    public Task<CommandResult<T>> ExecuteGlobalAsync<T>(
        string operation,
        CommandOptions options,
        object payload,
        Func<CommandContext, Task<T>> action,
        string? requestId = null,
        Func<T, T>? storageTransform = null,
        CancellationToken cancellationToken = default,
        Func<CommandContext, Task>? authorize = null)
    {
        return ExecuteCoreAsync(operation, null, options, payload, action, requestId, storageTransform, cancellationToken, authorize);
    }

    private async Task<CommandResult<T>> ExecuteCoreAsync<T>(
        string operation,
        Guid? projectId,
        CommandOptions options,
        object payload,
        Func<CommandContext, Task<T>> action,
        string? requestId,
        Func<T, T>? storageTransform,
        CancellationToken cancellationToken,
        Func<CommandContext, Task>? authorize,
        object? requestIdentity = null)
    {
        diagnostics?.SetOperationIfUnset("commands", operation);
        CommandValidation.IdempotencyKey(options.IdempotencyKey);

        var principal = accessor.Current;
        principal = await authenticator.RevalidateAsync(principal, cancellationToken);

        // Global commands (connector heartbeat) have no project scope; project commands must be
        // inside the connector's allowlist.
        if (!principal.IsAdmin &&
            projectId is not null &&
            !principal.CanAccess(projectId.Value))
        {
            throw Fail.NotFound("Project");
        }

        if (projectId is not null)
        {
            await using var probe = await sessions.BeginReadAsync(cancellationToken);
            var project = probe.QueryNoTracking<Project>().SingleOrDefault(p => p.Id == projectId.Value)
                ?? throw Fail.NotFound("Project");

            // An archived project is invisible to every principal and operation except archive
            // (which must still replay its stored result) and restore; both re-check inside.
            if (project.IsArchived && !ArchiveOperations.Contains(operation))
            {
                throw Fail.NotFound("Project");
            }

            // A direct conversation is for chat and participation only. This keeps normal
            // conversation from becoming a task/run scope through any entry point; future
            // interaction-card operations must be added here explicitly.
            if (project.IsDirect && !DirectConversationOperations.Contains(operation))
            {
                throw Fail.InvalidTransition(
                    "A direct conversation only supports chat and participation; task, run and group operations are not available.");
            }
        }

        // Reauthentication is not operation authorization. Check the current permission before
        // returning a stored idempotent result, so a downgraded connector cannot replay old success.
        if (!principal.IsAdmin &&
            OperationPermissions.TryGetValue(operation, out var requiredPermission) &&
            !principal.HasPermission(requiredPermission))
        {
            throw Fail.Forbidden($"The authenticated member lacks {requiredPermission}.");
        }

        var requestHash = CanonicalJson.HashRequest(projectId, ContractInfo.Version, operation, requestIdentity ?? payload);
        var commandId = Guid.NewGuid();
        var effectiveRequestId = (!string.IsNullOrWhiteSpace(requestId) ? requestId : diagnostics?.CurrentRequestId)
            ?? "req-" + Guid.NewGuid().ToString("N");

        if (projectId is { } directoryProjectId)
            await TaskConversations.CheckDirectoryAsync(sessions, directoryProjectId, clock.UtcNow, cancellationToken);

        await using var session = await sessions.BeginWriteAsync(cancellationToken);

        var context = new CommandContext(session, principal, projectId, clock.UtcNow, commandId, effectiveRequestId);
        TaskConversations.Fence(context, operation, payload, options.IdempotencyKey);
        ReceiverTurnControls.FenceOutput(context, operation, options.IdempotencyKey, payload);
        if (!NativeInteractionBindings.FenceControl(context, operation, options.IdempotencyKey, payload))
            WorkspaceBindings.FenceOutput(context, operation, options.IdempotencyKey);
        await TaskConversations.PrepareParticipantsAsync(context, payload, cancellationToken);
        if (authorize is not null)
        {
            await authorize(context);
        }

        var existing = session.Query<CommandRecord>()
            .SingleOrDefault(c => c.PrincipalId == principal.PrincipalId && c.IdempotencyKey == options.IdempotencyKey);

        if (existing is not null)
        {
            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                throw Fail.IdempotencyConflict();
            }

            var replay = JsonSerializer.Deserialize<CommandResult<T>>(existing.ResponseJson, ReplayJsonOptions)
                ?? throw new BusinessException(BusinessErrorCodes.InternalError, "The stored command result is unreadable.");
            if (replay.Data is null)
            {
                throw new BusinessException(BusinessErrorCodes.InternalError, "The stored command result is unreadable.");
            }

            return replay;
        }

        var data = await action(context);
        TaskConversations.PublishRequest(context, payload, data);

        var scopeProject = projectId is { } scopeId ? session.Query<Project>().SingleOrDefault(item => item.Id == scopeId) : null;
        if (scopeProject?.GroupProjectId is { } groupProjectId && context.Events.Count > 0)
            context.EmitFor(groupProjectId, "task.conversation_updated", scopeProject.RootTaskId!.Value, null,
                new { task_id = scopeProject.RootTaskId, conversation_project_id = scopeProject.Id });

        var cursor = await context.FlushEventsAsync(cancellationToken);

        var result = new CommandResult<T>
        {
            RequestId = effectiveRequestId,
            CommandId = commandId,
            Data = data,
            EventCursor = cursor
        };

        var stored = storageTransform is null ? result : result with { Data = storageTransform(data) };
        var output = principal.IsAdmin ? null : ActionOutputs.Describe(operation, data);

        session.Add(CommandRecord.Create(
            commandId,
            principal.PrincipalId,
            operation,
            options.IdempotencyKey,
            requestHash,
            JsonSerializer.Serialize(stored, HarnessJson.Options),
            cursor,
            context.Now,
            projectId,
            output?.Kind,
            output?.Id));

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);

        // Global commands (receiver release, connector revocation) may emit into several projects.
        foreach (var eventProjectId in context.Events.Select(item => item.ProjectId).Distinct())
        {
            notifier.Notify(eventProjectId, cursor);
        }

        // Wake control subscribers only after commit. They revalidate their own connector and
        // read current metadata; ordinary chat messages never wake this channel.
        if (operation.StartsWith("admin.", StringComparison.Ordinal) || operation == CommandOperations.ReceiversRelease ||
            context.Events.Any(item => item.Type is "receiver.session_requested" or "receiver.session_closed" or "receiver.permission_mode_requested" or "conversation.branch_changed" ||
                item.Type.StartsWith("project.member_", StringComparison.Ordinal)))
            notifier.Notify(EventNotifier.ReceiverWorkspaceChannel, cursor);
        PublishInboxWakes(context);

        return result;
    }

    private void PublishInboxWakes(CommandContext context)
    {
        foreach (var (connectorId, projectId) in context.InboxWakes) inboxNotifier.Notify(connectorId, projectId);
    }
}
