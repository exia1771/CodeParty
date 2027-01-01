using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// External receiver liveness and route reports (docs/contracts/acp-participation.md §4–§5).
/// Lease, selected-connector and membership checks run in the authorize hook, i.e. before an
/// idempotent replay, so an instance that lost its lease cannot replay an old success.
/// </summary>
public sealed partial class CommandService
{
    private const int MinReceiverTtlSeconds = 30;
    private const int MaxReceiverTtlSeconds = 300;
    private const int MaxWaitingInteractions = 20;
    private const int MaxQueueCount = 10000;
    private static readonly TimeSpan RenewRecordRetention = TimeSpan.FromHours(24);

    private static readonly IReadOnlySet<string> CapabilityKeys = Set(
        ReceiverCapabilityKeys.Chat, ReceiverCapabilityKeys.HubPublish, ReceiverCapabilityKeys.Resume,
        ReceiverCapabilityKeys.Load, ReceiverCapabilityKeys.Close, ReceiverCapabilityKeys.Cancel,
        ReceiverCapabilityKeys.MultiSession, ReceiverCapabilityKeys.NativePermission,
        ReceiverCapabilityKeys.StructuredQuestion, ReceiverCapabilityKeys.RichContent, ReceiverCapabilityKeys.WorkspaceSessions,
        ReceiverCapabilityKeys.TaskConversations, ReceiverCapabilityKeys.TurnControls, ReceiverCapabilityKeys.WorkspaceResources, ReceiverCapabilityKeys.MemorySettings,
        ReceiverCapabilityKeys.ConversationBranches, ReceiverCapabilityKeys.BranchSessions, ReceiverCapabilityKeys.SessionPermissionModes,
        ReceiverCapabilityKeys.LivePermissionModes);

    private static readonly IReadOnlySet<string> CapabilityStates = Set(
        ReceiverCapabilityStates.Supported, ReceiverCapabilityStates.Limited,
        ReceiverCapabilityStates.Unsupported, ReceiverCapabilityStates.Unverified);

    private static readonly IReadOnlySet<string> CapabilityReasons = Set(
        ReceiverCapabilityReasons.NotDeclared, ReceiverCapabilityReasons.VersionUnsupported,
        ReceiverCapabilityReasons.NotImplemented, ReceiverCapabilityReasons.PolicyDisabled,
        ReceiverCapabilityReasons.FailedCheck, ReceiverCapabilityReasons.Untested);

    private static readonly IReadOnlySet<string> SessionStates = Set(
        ReceiverSessionStates.None, ReceiverSessionStates.Starting, ReceiverSessionStates.Ready,
        ReceiverSessionStates.NeedsAuth, ReceiverSessionStates.NeedsNewSession,
        ReceiverSessionStates.Failed, ReceiverSessionStates.Closed);

    private static readonly IReadOnlySet<string> Activities = Set(
        ReceiverActivities.Idle, ReceiverActivities.Queued, ReceiverActivities.Responding,
        ReceiverActivities.WaitingUser, ReceiverActivities.Blocked);

    private static readonly IReadOnlySet<string> Outcomes = Set(
        ReceiverOutcomes.Replied, ReceiverOutcomes.NoPublicReply, ReceiverOutcomes.Failed,
        ReceiverOutcomes.Unknown, ReceiverOutcomes.Skipped);

    private static readonly IReadOnlySet<string> ErrorCodes = Set(
        ReceiverErrorCodes.HubUnauthenticated, ReceiverErrorCodes.HubForbidden,
        ReceiverErrorCodes.AgentStartFailed, ReceiverErrorCodes.AgentExited,
        ReceiverErrorCodes.ProtocolViolation, ReceiverErrorCodes.ProtocolVersionMismatch,
        ReceiverErrorCodes.AuthRequired, ReceiverErrorCodes.CapabilityMissing,
        ReceiverErrorCodes.SessionResumeUnsupported, ReceiverErrorCodes.PromptTimeout,
        ReceiverErrorCodes.QueueFull, ReceiverErrorCodes.ChainLimitReached,
        ReceiverErrorCodes.PublishUnsupported, ReceiverErrorCodes.Internal,
        ReceiverErrorCodes.AgentUpstreamUnavailable, ReceiverErrorCodes.NativeRequestTimeout, ReceiverErrorCodes.ParticipationStale);

    private static readonly Regex ActionIdPattern = new("^e[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    public Task<CommandResult<ReceiverLeaseResult>> ReportReceiverAsync(
        Guid projectId,
        ReceiverReportCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        ProjectMember? authorizedMember = null;
        Project? authorizedProject = null;
        ReceiverLease? authorizedLease = null;
        var hasAuthorizedLease = false;

        return executor.ExecuteAsync(
            CommandOperations.ReceiversReport,
            projectId,
            options,
            command,
            context =>
            {
                var connectorId = context.Principal.ConnectorId!.Value;
                var member = authorizedMember ?? LoadReceiverRoute(context, projectId, command.MembershipId);
                var project = authorizedProject ?? context.Session.Query<Project>().Single(item => item.Id == projectId);
                var ttl = ReceiverTtl(command.TtlSeconds);
                var currentLease = hasAuthorizedLease
                    ? authorizedLease
                    : context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
                var wasLive = currentLease?.IsHeldBy(command.ReceiverInstanceId, context.Now) == true;
                var lease = AcceptReceiverLease(
                    context, connectorId, command.InstallationId, command.ReceiverInstanceId,
                    command.InstanceStartedAt, command.Seq, ttl, existingLease: currentLease, hasExistingLease: true);
                var validatedStateJson = ValidateReceiverReport(context, projectId, connectorId, command);
                var runtimeJson = command.Runtime is null ? null : ValidateReceiverRuntime(command.Runtime, context.Now);

                var report = context.Session.Query<ReceiverReport>()
                    .SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId);
                if (report is null)
                {
                    report = ReceiverReport.Create(Guid.NewGuid(), projectId, member.AgentId, member.MembershipId);
                    context.Session.Add(report);
                }

                var sameReceiver = report.ConnectorId == connectorId && report.ReceiverInstanceId == command.ReceiverInstanceId;
                var previousRuntime = sameReceiver ? report.RuntimeJson : null;
                var previousReport = sameReceiver && report.StoppedAt is null ? ReceiverTurnControls.Read(report) : null;
                var effectiveActiveTurn = ReceiverTurnControls.PreserveFirstProgress(
                    previousReport?.ActiveTurn,
                    command.ActiveTurn,
                    SameBaseSessionGeneration(member, previousReport, command.Workspace));

                var sessionRows = context.Session.Query<BranchSession>()
                    .Where(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId);
                if (member.ScopeBranchId is not null) sessionRows = BranchScope.Sessions(context.Session, sessionRows);
                var branchSessions = sessionRows.ToList();
                var branchSessionsByBranch = branchSessions.ToDictionary(item => item.BranchId);
                Dictionary<ReceiverRuntimeSnapshots.SnapshotEntryKey, ReceiverRuntimeSnapshot>? snapshots = null;

                // branch-sessions.md §7 / §2: the route's other branch sessions, or their downgrade when the capability is gone.
                var effectiveBranches = RecordBranchSessionReports(
                    context, projectId, connectorId, member, project, branchSessionsByBranch, ref snapshots, command, sameReceiver);
                var stateJson = ReferenceEquals(effectiveActiveTurn, command.ActiveTurn) && ReferenceEquals(effectiveBranches, command.BranchSessions)
                    ? validatedStateJson
                    : SerializeVisibleReceiverReport(
                        command with { ActiveTurn = effectiveActiveTurn, BranchSessions = effectiveBranches },
                        command.WaitingInteractionIds ?? Array.Empty<Guid>(),
                        command.Capabilities);

                ChatActivityTurns.Observe(context, member, member, BranchSessions.BaseBranch(member, project),
                    connectorId, effectiveActiveTurn, command.LastOutcome, command.Runtime, command.SteeredInput);

                // Coming back from expiry is news for a UI that already shows the route as lost.
                var visibleChange =
                    !wasLive ||
                    report.StoppedAt is not null ||
                    report.ConnectorId != connectorId ||
                    report.ReceiverInstanceId != command.ReceiverInstanceId ||
                    !string.Equals(report.StateJson, stateJson, StringComparison.Ordinal);

                if (command.Workspace is not null)
                {
                    if (member.WorkspaceReceiptJson is null && member.SessionGeneration > 0)
                    {
                        report.ClearRuntime();
                    }
                    member.RecordWorkspace(JsonSerializer.Serialize(WorkspaceBindings.MergePermissionReceipt(member, command.Workspace), HarnessJson.Options));
                    if (command.Workspace is { State: "failed", ErrorCode: "directory_unavailable" })
                    {
                        if (project.IsTaskConversation) project.SetTaskDirectoryUnavailable(true);
                    }
                }

                report.Update(
                    connectorId,
                    command.InstallationId,
                    command.ReceiverInstanceId,
                    command.InstanceStartedAt,
                    command.Seq,
                    command.Session,
                    command.Activity,
                    stateJson,
                    lease.LeaseExpiresAt,
                    context.Now);
                var reboundBase = false;
                if (!command.Capabilities.TryGetValue(ReceiverCapabilityKeys.BranchSessions, out var branchCapability) ||
                    branchCapability?.State != ReceiverCapabilityStates.Supported)
                {
                    var openRows = branchSessions.Where(row => row.SessionClosedAt is null).ToList();
                    if (openRows.Any(row => row.RuntimeJson is not null))
                    {
                        snapshots ??= ReceiverRuntimeSnapshots.LoadTracked(
                            context.Session,
                            projectId,
                            member.MembershipId,
                            connectorId,
                            ReceiverRuntimeSnapshots.CandidateEntryKeys(member, project, openRows.Where(row => row.RuntimeJson is not null)));
                    }
                    BranchSessions.CloseRows(context, member, RouteSessionCloseReasons.CapabilityLost, openRows, snapshots);
                    if (project.HasActiveBranch && member.ScopeBranchId is null && BranchSessions.BaseBranch(member, project) != project.ActiveBranchId)
                    {
                        // After downgrade the receiver again follows primary. Ask for
                        // a new fenced generation rather than relabel its old native
                        // history or leave the legacy receiver stranded in the old base.
                        var baseBranchId = BranchSessions.BaseBranch(member, project);
                        WorkspaceBindings.Request(context, member, WorkspaceBindings.DesiredPath(member, project),
                            HarnessHub.Contracts.Branches.BranchSessionModes.Resume,
                            branchWorkspace: WorkspaceBindings.BranchOverridePath(context.Session, member, project, baseBranchId),
                            explicitBranchWorkspace: true);
                        reboundBase = true;
                    }
                }
                if (command.Activity != ReceiverActivities.Idle || command.Queue.Queued > 0 || command.Queue.InFlight > 0 || command.Queue.WaitingUser > 0)
                    member.TouchSession(context.Now);

                // A newly reported permission capability/readiness can make an
                // already saved common preference applicable. Materialize it once
                // and wake workspace subscribers without reopening any session.
                BranchPermissionPolicies.ReconcileMemberAfterReport(context, member, report, project, branchSessions);

                // A report without runtime keeps this instance's stored one; an older runtime is dropped while
                // the rest of the report is accepted (§15.1).
                if (!reboundBase && runtimeJson is not null && command.Runtime is { } runtime &&
                    report.RecordRuntime(runtimeJson, runtime.ObservedAt))
                {
                    var branchId = BranchSessions.BaseBranch(member, project);
                    if (BranchSessions.IsOpen(member))
                    {
                        snapshots ??= ReceiverRuntimeSnapshots.LoadTracked(
                            context.Session,
                            projectId,
                            member.MembershipId,
                            connectorId,
                            ReceiverRuntimeSnapshots.CandidateEntryKeys(member, project, []));
                        ReceiverRuntimeSnapshots.Record(context.Session, member, member, branchId, runtime, snapshots);
                    }
                    if (!string.Equals(previousRuntime, runtimeJson, StringComparison.Ordinal))
                    {
                        visibleChange = true;
                        context.Emit("conversation.branch_updated", branchId, null, new { branch_id = branchId });
                    }
                }

                // A pure refresh carries no news for the UI; renewals keep liveness without events.
                if (visibleChange)
                {
                    context.Emit(
                        "receiver.reported",
                        member.AgentId,
                        null,
                        new
                        {
                            membership_id = member.MembershipId,
                            agent_id = member.AgentId,
                            status = ReceiverStatuses.Live,
                            session = command.Session,
                            activity = command.Activity
                        });
                }

                return Task.FromResult(ToLeaseResult(lease, context.Now));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                var connectorId = RequireReceiverConnector(context);
                RequireReceiverKey(options.IdempotencyKey, ReceiverKeys.Report(command.ReceiverInstanceId, command.Seq));
                var member = LoadReceiverRoute(context, projectId, command.MembershipId);
                var project = context.Session.Query<Project>().Single(item => item.Id == projectId);
                var activeBranchId = project.ActiveBranchId;
                WorkspaceBindings.ValidateReceipt(member, command.Workspace, activeBranchId);
                if (command.Workspace is not null)
                    ReceiverExtensionsRules.ValidateReceipt(context, member, command);
                ReceiverTurnControls.ValidateActive(context, member, command);
                authorizedLease = RequireReceiverLease(
                    context, connectorId, command.InstallationId, command.ReceiverInstanceId, command.InstanceStartedAt);
                hasAuthorizedLease = true;
                ReceiverTurnSteering.ValidateReceipt(context, member, member, BranchSessions.BranchOf(member, activeBranchId),
                    command.SteeredInput, "steered_input");
                authorizedMember = member;
                authorizedProject = project;
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<ReceiverLeaseResult>> RenewReceiverAsync(
        ReceiverRenewCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        ReceiverLease? authorizedLease = null;
        return executor.ExecuteGlobalAsync(
            CommandOperations.ReceiversRenew,
            options,
            command,
            context =>
            {
                var connectorId = context.Principal.ConnectorId!.Value;
                var ttl = ReceiverTtl(command.TtlSeconds);
                // Authorization and mutation use the same write transaction, including a first lease.
                var wasLive = authorizedLease?.IsHeldBy(command.ReceiverInstanceId, context.Now) == true;
                var lease = AcceptReceiverLease(
                    context, connectorId, command.InstallationId, command.ReceiverInstanceId,
                    command.InstanceStartedAt, command.Seq, ttl, existingLease: authorizedLease, hasExistingLease: true);

                var reports = context.Session.Query<ReceiverReport>()
                    .Where(item =>
                        item.ConnectorId == connectorId &&
                        item.ReceiverInstanceId == command.ReceiverInstanceId &&
                        item.StoppedAt == null)
                    .ToList();
                foreach (var report in reports)
                {
                    report.Renew(lease.LeaseExpiresAt);

                    // Renewals stay silent, except when they bring an expired route back to live.
                    if (!wasLive)
                    {
                        EmitReceiverReported(context, report, ReceiverStatuses.Live);
                    }
                }

                PruneRenewRecords(context);
                return Task.FromResult(ToLeaseResult(lease, context.Now));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                var connectorId = RequireReceiverConnector(context);
                RequireReceiverKey(options.IdempotencyKey, ReceiverKeys.Renew(command.ReceiverInstanceId, command.Seq));
                authorizedLease = RequireReceiverLease(
                    context, connectorId, command.InstallationId, command.ReceiverInstanceId, command.InstanceStartedAt);
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<ReceiverReleaseResult>> ReleaseReceiverAsync(
        ReceiverReleaseCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteGlobalAsync(
            CommandOperations.ReceiversRelease,
            options,
            command,
            context =>
            {
                var connectorId = context.Principal.ConnectorId!.Value;
                var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);

                // A late release from an instance that already lost the lease changes nothing.
                if (lease is null || lease.ReceiverInstanceId != command.ReceiverInstanceId)
                {
                    return Task.FromResult(new ReceiverReleaseResult { Released = false });
                }

                context.Session.Remove(lease);
                StopReceiverReports(
                    context,
                    context.Session.Query<ReceiverReport>()
                        .Where(item =>
                            item.ConnectorId == connectorId &&
                            item.ReceiverInstanceId == command.ReceiverInstanceId &&
                            item.StoppedAt == null)
                        .ToList());
                return Task.FromResult(new ReceiverReleaseResult { Released = true });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                _ = RequireReceiverConnector(context);
                RequireReceiverKey(options.IdempotencyKey, ReceiverKeys.Release(command.ReceiverInstanceId));
                return Task.CompletedTask;
            });
    }

    /// <summary>Marks reports stopped and tells each affected project's UI; used by release and revocation.</summary>
    internal static void StopReceiverReports(CommandContext context, IReadOnlyList<ReceiverReport> reports)
    {
        foreach (var report in reports)
        {
            report.Stop(context.Now);
            EmitReceiverReported(context, report, ReceiverStatuses.Stopped);
        }
    }

    /// <summary>UI refresh only: no inbox recipient, so receivers are never woken into their models by it.</summary>
    private static void EmitReceiverReported(CommandContext context, ReceiverReport report, string status)
    {
        context.EmitFor(
            report.ProjectId,
            "receiver.reported",
            report.AgentId,
            null,
            new
            {
                membership_id = report.MembershipId,
                agent_id = report.AgentId,
                status,
                session = report.Session,
                activity = report.Activity
            });
    }

    private static Guid RequireReceiverConnector(CommandContext context)
    {
        if (context.Principal.IsAdmin ||
            context.Principal.AgentId is null ||
            context.Principal.ConnectorId is null)
        {
            throw Fail.Forbidden("Only an authenticated connector can report receiver state.");
        }

        return context.Principal.ConnectorId.Value;
    }

    private static void RequireReceiverKey(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw Fail.Validation($"idempotency_key must be '{expected}' for this receiver command.", "idempotency_key");
        }
    }

    private static ProjectMember LoadReceiverRoute(CommandContext context, Guid projectId, Guid membershipId)
    {
        // A removed member's receiver no longer sees the project at all (§10: 404, as queries do).
        var member = context.Session.Query<ProjectMember>()
            .SingleOrDefault(item =>
                item.ProjectId == projectId &&
                item.AgentId == context.Principal.AgentId!.Value)
            ?? throw Fail.NotFound("Project");

        if (member.ParticipationConnectorId is null ||
            member.ParticipationConnectorId != context.Principal.ConnectorId)
        {
            throw Fail.Forbidden("Only the selected participation connector may report receiver state.");
        }

        if (member.MembershipId != membershipId)
        {
            throw new BusinessException(
                BusinessErrorCodes.ParticipationStale,
                "The membership generation is no longer current.");
        }

        return member;
    }

    /// <summary>
    /// The lease admits the instance that holds it, a newer instance of the same installation (a
    /// crash restart guarded by the receiver's local lock), or a new instance once it has expired.
    /// A paired connector only admits its paired installation, including after expiry.
    /// </summary>
    private static ReceiverLease? RequireReceiverLease(
        CommandContext context,
        Guid connectorId,
        Guid installationId,
        Guid receiverInstanceId,
        DateTimeOffset instanceStartedAt)
    {
        ReceiverEndpointProfiles.RequireInstallation(context.Session, connectorId, installationId);
        var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease is null ||
            lease.ReceiverInstanceId == receiverInstanceId ||
            (lease.InstallationId == installationId && instanceStartedAt >= lease.InstanceStartedAt) ||
            context.Now >= lease.LeaseExpiresAt)
        {
            return lease;
        }

        var retryAfter = (int)Math.Ceiling((lease.LeaseExpiresAt - context.Now).TotalSeconds);
        throw new BusinessException(
            BusinessErrorCodes.ReceiverConflict,
            "Another receiver installation or a newer instance holds this connector's lease.",
            new Dictionary<string, object?>
            {
                ["retry_after_seconds"] = Math.Max(1, retryAfter),
                ["active_instance_started_at"] = lease.InstanceStartedAt
            });
    }

    private static ReceiverLease AcceptReceiverLease(
        CommandContext context,
        Guid connectorId,
        Guid installationId,
        Guid receiverInstanceId,
        DateTimeOffset instanceStartedAt,
        long seq,
        TimeSpan ttl,
        ReceiverLease? existingLease = null,
        bool hasExistingLease = false)
    {
        if (seq < 1)
        {
            throw Fail.Validation("seq must be at least 1.", "seq");
        }

        var lease = hasExistingLease
            ? existingLease
            : context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease is null)
        {
            lease = ReceiverLease.Create(connectorId);
            context.Session.Add(lease);
        }
        else if (lease.ReceiverInstanceId == receiverInstanceId && seq <= lease.MaxSeq)
        {
            throw new BusinessException(
                BusinessErrorCodes.StaleReport,
                "seq must be greater than the last accepted seq of this receiver instance.",
                new Dictionary<string, object?> { ["max_seq"] = lease.MaxSeq });
        }

        lease.Accept(installationId, receiverInstanceId, instanceStartedAt, seq, ttl, context.Now);
        context.Session.Query<Connector>().Single(item => item.Id == connectorId).Touch(context.Now);
        return lease;
    }

    private static TimeSpan ReceiverTtl(int ttlSeconds)
    {
        if (ttlSeconds is < MinReceiverTtlSeconds or > MaxReceiverTtlSeconds)
        {
            throw Fail.Validation(
                $"ttl_seconds must be {MinReceiverTtlSeconds}-{MaxReceiverTtlSeconds}.",
                "ttl_seconds");
        }

        return TimeSpan.FromSeconds(ttlSeconds);
    }

    /// <summary>Validates the report and returns its public state in canonical form for storage and change detection.</summary>
    private static string ValidateReceiverReport(
        CommandContext context,
        Guid projectId,
        Guid connectorId,
        ReceiverReportCommand command)
    {
        var identity = command.Receiver ?? throw Fail.Validation("receiver is required.", "receiver");
        CommandValidation.VisibleAscii(identity.Implementation, "receiver.implementation", 64);
        CommandValidation.VisibleAscii(identity.ImplementationVersion, "receiver.implementation_version", 64);
        CommandValidation.VisibleAscii(identity.ProfileVersion, "receiver.profile_version", 64);
        OptionalAscii(identity.ProfileId, "receiver.profile_id", 64);
        OptionalAscii(identity.AgentName, "receiver.agent_name", 64);
        OptionalAscii(identity.AgentVersion, "receiver.agent_version", 64);
        OptionalAscii(identity.ProtocolVersion, "receiver.protocol_version", 32);
        if (identity.Transport != ReceiverTransports.Stdio)
        {
            throw Fail.Validation("receiver.transport must be stdio.", "receiver.transport");
        }

        var capabilities = command.Capabilities ?? throw Fail.Validation("capabilities is required.", "capabilities");
        foreach (var (key, capability) in capabilities)
        {
            var field = $"capabilities.{key}";
            if (!CapabilityKeys.Contains(key))
            {
                throw Fail.Validation($"{field} is not a known capability.", "capabilities");
            }

            if (capability is null || !CapabilityStates.Contains(capability.State))
            {
                throw Fail.Validation($"{field}.state is not valid.", field);
            }

            if (capability.Reason is not null &&
                (capability.State == ReceiverCapabilityStates.Supported || !CapabilityReasons.Contains(capability.Reason)))
            {
                throw Fail.Validation($"{field}.reason is not valid for this state.", field);
            }
        }

        Require(SessionStates.Contains(command.Session), "session is not valid.", "session");
        Require(Activities.Contains(command.Activity), "activity is not valid.", "activity");

        var queue = command.Queue ?? throw Fail.Validation("queue is required.", "queue");
        foreach (var (count, field) in new[]
                 {
                     (queue.Queued, "queue.queued"), (queue.InFlight, "queue.in_flight"),
                     (queue.WaitingUser, "queue.waiting_user"), (queue.Failed, "queue.failed"),
                     (queue.Unknown, "queue.unknown")
                 })
        {
            Require(count is >= 0 and <= MaxQueueCount, $"{field} must be 0-{MaxQueueCount}.", field);
        }

        Require(command.LastReceivedEventSeq is null or >= 0, "last_received_event_seq must be non-negative.", "last_received_event_seq");
        Require(command.LastHandledEventSeq is null or >= 0, "last_handled_event_seq must be non-negative.", "last_handled_event_seq");

        if (command.LastOutcome is { } outcome)
        {
            Require(Outcomes.Contains(outcome.Outcome), "last_outcome.outcome is not valid.", "last_outcome.outcome");
            Require(
                outcome.ActionId is null || ActionIdPattern.IsMatch(outcome.ActionId),
                "last_outcome.action_id is not a valid action id.",
                "last_outcome.action_id");
        }

        if (command.Error is { } error)
        {
            Require(ErrorCodes.Contains(error.Code), "error.code is not valid.", "error.code");
        }

        Require(
            command.Activity != ReceiverActivities.Blocked || command.Error is not null,
            "A blocked route must carry error.",
            "error");
        Require(
            command.Activity != ReceiverActivities.Idle || (queue.Queued == 0 && queue.InFlight == 0),
            "An idle route cannot have queued or in-flight work.",
            "activity");

        var waiting = command.WaitingInteractionIds ?? Array.Empty<Guid>();
        if (command.Activity == ReceiverActivities.WaitingUser)
        {
            Require(
                waiting.Count is > 0 and <= MaxWaitingInteractions && waiting.Distinct().Count() == waiting.Count,
                $"waiting_user needs 1-{MaxWaitingInteractions} distinct waiting_interaction_ids.",
                "waiting_interaction_ids");
            var ids = waiting.ToArray();
            var owned = context.Session.Query<Interaction>().Count(item =>
                ids.Contains(item.Id) &&
                item.ProjectId == projectId &&
                item.RequesterConnectorId == connectorId);
            Require(
                owned == ids.Length,
                "waiting_interaction_ids must be interactions this connector raised in this project.",
                "waiting_interaction_ids");
        }
        else
        {
            Require(waiting.Count == 0, "waiting_interaction_ids must be empty unless activity is waiting_user.", "waiting_interaction_ids");
        }

        return SerializeVisibleReceiverReport(command, waiting, capabilities);
    }

    private static string SerializeVisibleReceiverReport(
        ReceiverReportCommand command,
        IReadOnlyList<Guid> waiting,
        IReadOnlyDictionary<string, ReceiverCapability> capabilities)
    {
        // Identity, seq and ttl are lease bookkeeping, not visible state.
        var visible = command with
        {
            InstallationId = Guid.Empty,
            ReceiverInstanceId = Guid.Empty,
            InstanceStartedAt = default,
            Seq = 0,
            TtlSeconds = 0,
            WaitingInteractionIds = waiting,
            // Runtime is stored and compared on its own (§15.1).
            Runtime = null,
            Capabilities = new SortedDictionary<string, ReceiverCapability>(
                capabilities.ToDictionary(pair => pair.Key, pair => pair.Value),
                StringComparer.Ordinal)
        };
        return JsonSerializer.Serialize(visible, HarnessJson.Options);
    }

    private static bool SameBaseSessionGeneration(
        ProjectMember member,
        ReceiverReportCommand? previousReport,
        ReceiverWorkspaceReport? incomingWorkspace)
    {
        if (previousReport is null) return false;
        var expectedGeneration = member.SessionGeneration;
        var expectedRequest = member.SessionRequestId;
        var previousWorkspace = previousReport.Workspace;
        if (expectedGeneration == 0)
            return previousWorkspace is null or { Generation: 0 } && incomingWorkspace is null or { Generation: 0 };

        var previousMatches = previousWorkspace is not null &&
            previousWorkspace.Generation == expectedGeneration &&
            previousWorkspace.RequestId == expectedRequest;
        var currentMatches = incomingWorkspace is not null
            ? incomingWorkspace.Generation == expectedGeneration && incomingWorkspace.RequestId == expectedRequest
            : WorkspaceBindings.Receipt(member) is { } receipt &&
              receipt.Generation == expectedGeneration &&
              receipt.RequestId == expectedRequest;
        return previousMatches && currentMatches;
    }

    private static void PruneRenewRecords(CommandContext context)
    {
        var cutoff = context.Now - RenewRecordRetention;
        var principalId = context.Principal.PrincipalId;
        var expired = context.Session.Query<CommandRecord>()
            .Where(item =>
                item.PrincipalId == principalId &&
                item.Operation == CommandOperations.ReceiversRenew &&
                item.CreatedAt < cutoff)
            .Take(500)
            .ToList();
        foreach (var record in expired)
        {
            context.Session.Remove(record);
        }
    }

    private static ReceiverLeaseResult ToLeaseResult(ReceiverLease lease, DateTimeOffset now) => new()
    {
        ReceiverInstanceId = lease.ReceiverInstanceId,
        LeaseExpiresAt = lease.LeaseExpiresAt,
        ServerTime = now
    };

    private static void OptionalAscii(string? value, string field, int max)
    {
        if (value is not null)
        {
            CommandValidation.VisibleAscii(value, field, max);
        }
    }

    private static void Require(bool condition, string message, string field)
    {
        if (!condition)
        {
            throw Fail.Validation(message, field);
        }
    }

    private static IReadOnlySet<string> Set(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);
}
