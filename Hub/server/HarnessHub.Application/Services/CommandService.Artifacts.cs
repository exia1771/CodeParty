using HarnessHub.Application.Commands;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Errors;
using HarnessHub.Application.FreeCollaboration;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<ArtifactResult>> SubmitArtifactAsync(
        Guid projectId,
        SubmitArtifactCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ArtifactsSubmit,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(task);

                if (!TaskStateRules.CanSubmitArtifact(task.State) || task.State is TaskState.Completed or TaskState.Canceled)
                {
                    throw Fail.InvalidTransition("The task cannot accept an artifact in its current state.");
                }

                var run = LoadRun(context.Session, projectId, command.TaskId, command.RunId);
                if (run.ExecutionState != RunState.Succeeded)
                {
                    throw Fail.InvalidTransition("Only a succeeded run can submit an artifact.");
                }

                if (task.OwnerAgentId is null || run.AgentId != task.OwnerAgentId)
                {
                    throw Fail.Forbidden("The artifact must come from the current owner's run.");
                }

                var latestAttempt = context.Session.Query<Run>()
                    .Where(r => r.TaskId == task.Id)
                    .Select(r => (int?)r.AttemptNumber)
                    .Max() ?? 0;

                if (run.AttemptNumber != latestAttempt)
                {
                    throw Fail.InvalidTransition("Only the latest attempt may submit an artifact.");
                }

                var revisionDigest = CommandValidation.VisibleAscii(command.RevisionDigest, "revision_digest", 200);
                var baseRevision = CommandValidation.VisibleAscii(command.BaseRevision, "base_revision", 200);
                var location = CommandValidation.Text(command.Location, "location", 1, 1000);
                var repository = CommandValidation.OptionalText(command.Repository, "repository", 500);
                var evidence = CommandValidation.Evidence(command.Evidence, revisionDigest);
                var (summary, openItems) = FreeCollaborationRules.ValidateReport(command.Summary, command.OpenItems);

                var artifact = Artifact.Create(
                    Guid.NewGuid(),
                    task.Id,
                    run.Id,
                    revisionDigest,
                    baseRevision,
                    repository,
                    location,
                    evidence,
                    context.Now,
                    summary,
                    openItems);

                context.Session.Add(artifact);

                var pendingReviews = context.Session.Query<Review>()
                    .Where(r => r.TaskId == task.Id && r.State == ReviewState.Pending)
                    .ToList();
                foreach (var pending in pendingReviews)
                {
                    pending.Supersede();
                }

                task.SetReadyAfterArtifact(artifact.Id);

                context.Emit(
                    "artifact.submitted",
                    artifact.Id,
                    null,
                    new
                    {
                        artifact_id = artifact.Id,
                        task_id = task.Id,
                        run_id = run.Id,
                        revision_digest = artifact.RevisionDigest,
                        task_state = DomainEnumText.ToWire(task.State),
                        task_version = task.Version
                    });

                return Task.FromResult(new ArtifactResult
                {
                    ArtifactId = artifact.Id,
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context => AuthorizeTaskOwner(context, projectId, command.TaskId));
    }

    public Task<CommandResult<ArtifactResult>> AdoptResultAsync(
        Guid projectId,
        AdoptResultCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksAdoptResult,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(task);

                if (!TaskStateRules.CanAdopt(task.State))
                {
                    throw Fail.InvalidTransition("This task state cannot adopt a descendant result.");
                }

                if (HasActiveRun(context.Session, task.Id))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ActiveRunExists,
                        "A task with an active run cannot adopt another result.");
                }

                var artifact = context.Session.Query<Artifact>()
                    .SingleOrDefault(a => a.Id == command.SourceArtifactId)
                    ?? throw Fail.NotFound("Artifact");

                var sourceTask = LoadTask(context.Session, projectId, artifact.TaskId);
                if (sourceTask.State != TaskState.Completed || sourceTask.CurrentArtifactId != artifact.Id)
                {
                    throw Fail.InvalidTransition("Only a completed descendant's current artifact can be adopted.");
                }

                if (!IsDescendant(context.Session, projectId, task.Id, sourceTask.Id))
                {
                    throw Fail.Forbidden("The source artifact does not belong to a descendant task.");
                }

                if (DependencyUnavailable(context.Session, task.Id) || !DependenciesCompleted(context.Session, task.Id))
                {
                    throw Fail.InvalidTransition("Dependencies must be completed before adopting a result.");
                }

                task.AdoptArtifact(artifact.Id);

                context.Emit(
                    "artifact.adopted",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        artifact_id = artifact.Id,
                        source_task_id = sourceTask.Id,
                        task_state = DomainEnumText.ToWire(task.State)
                    });

                return Task.FromResult(new ArtifactResult
                {
                    ArtifactId = artifact.Id,
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context => AuthorizeTaskOwner(context, projectId, command.TaskId));
    }

    public Task<CommandResult<ReviewResult>> RequestReviewAsync(
        Guid projectId,
        RequestReviewCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ReviewsRequest,
            projectId,
            options,
            command,
            context =>
            {
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(task);

                // In review is allowed too, so "self-check passed, now ask someone else" needs no step back.
                if (task.State is not (TaskState.Ready or TaskState.InReview))
                {
                    throw Fail.InvalidTransition("Only a ready or in-review task can request review.");
                }

                if (context.Session.Query<Review>().Any(r => r.TaskId == task.Id && r.State == ReviewState.Pending))
                {
                    throw Fail.InvalidTransition("The task already has a pending review.");
                }

                var artifact = context.Session.Query<Artifact>()
                    .SingleOrDefault(a => a.Id == command.ArtifactId && a.TaskId == task.Id)
                    ?? throw Fail.NotFound("Artifact");

                if (task.CurrentArtifactId != artifact.Id)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ReviewStale,
                        "The review must target the task's current artifact.");
                }

                EnsureAgentPermission(
                    context.Session,
                    project,
                    command.ReviewerAgentId,
                    "reviews.submit",
                    "reviewer_agent_id");

                // The author may review their own result (自查); the flag keeps it from passing as an independent review.
                var run = context.Session.Query<Run>().SingleOrDefault(r => r.Id == artifact.RunId);
                var selfReview = run is not null && run.AgentId == command.ReviewerAgentId;

                foreach (var check in task.RequiredChecks)
                {
                    if (!EvidenceRules.IsSatisfied(check, artifact))
                    {
                        throw Fail.InvalidTransition($"Required check {check.CheckId} is not satisfied by this artifact.");
                    }
                }

                var review = Review.Create(
                    Guid.NewGuid(),
                    task.Id,
                    artifact.Id,
                    command.ReviewerAgentId,
                    context.Now,
                    selfReview);
                context.Session.Add(review);
                task.RequestReview();

                context.Emit(
                    "review.requested",
                    review.Id,
                    review.Version,
                    new
                    {
                        review_id = review.Id,
                        task_id = task.Id,
                        artifact_id = artifact.Id,
                        reviewer_agent_id = review.ReviewerAgentId,
                        self_review = review.SelfReview,
                        task_version = task.Version
                    },
                    review.ReviewerAgentId);

                return Task.FromResult(new ReviewResult
                {
                    ReviewId = review.Id,
                    ReviewState = DomainEnumText.ToWire(review.State),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                context.RequireOwnerOrAdmin(task);
                return AuthorizeReviewer(context, projectId, command.ReviewerAgentId);
            });
    }

    public Task<CommandResult<ReviewResult>> SubmitReviewAsync(
        Guid projectId,
        SubmitReviewCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ReviewsSubmit,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.ReviewsSubmit);
                ProjectMembership.RequireActorMember(context, projectId);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                var review = context.Session.Query<Review>()
                    .SingleOrDefault(r => r.Id == command.ReviewId)
                    ?? throw Fail.NotFound("Review");

                var task = LoadTask(context.Session, projectId, review.TaskId);
                EnsureVersion(task, command.ExpectedTaskVersion);

                if (review.Version != command.ExpectedReviewVersion)
                {
                    throw Fail.VersionConflict(
                        command.ExpectedReviewVersion,
                        review.Version,
                        DomainEnumText.ToWire(review.State));
                }

                if (!context.Principal.IsAdmin &&
                    (context.Principal.AgentId is null || review.ReviewerAgentId != context.Principal.AgentId))
                {
                    throw Fail.Forbidden("Only the assigned reviewer or the local administrator may submit.");
                }

                if (review.State != ReviewState.Pending)
                {
                    throw Fail.InvalidTransition("The review has already been submitted or superseded.");
                }

                if (task.CurrentArtifactId != review.ArtifactId)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ReviewStale,
                        "The reviewed artifact is no longer the task's current artifact.");
                }

                if (task.State != TaskState.InReview)
                {
                    throw Fail.InvalidTransition("The task is not awaiting review.");
                }

                ReviewVerdict verdict;
                if (command.Verdict == "approve")
                {
                    verdict = ReviewVerdict.Approve;
                }
                else if (command.Verdict == "request_changes")
                {
                    verdict = ReviewVerdict.RequestChanges;
                }
                else
                {
                    throw Fail.Validation("verdict must be approve or request_changes.", "verdict");
                }

                var findings = CommandValidation.Findings(command.Findings);
                review.Submit(verdict, findings, context.Now);

                if (verdict == ReviewVerdict.RequestChanges)
                {
                    task.SetReviewReverted();
                }

                context.Emit(
                    "review.submitted",
                    review.Id,
                    review.Version,
                    new
                    {
                        review_id = review.Id,
                        task_id = task.Id,
                        verdict = DomainEnumText.ToWire(verdict),
                        task_state = DomainEnumText.ToWire(task.State),
                        task_version = task.Version
                    },
                    task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

                return Task.FromResult(new ReviewResult
                {
                    ReviewId = review.Id,
                    ReviewState = DomainEnumText.ToWire(review.State),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequirePermission(PermissionNames.ReviewsSubmit);
                var review = context.Session.Query<Review>()
                    .SingleOrDefault(r => r.Id == command.ReviewId)
                    ?? throw Fail.NotFound("Review");
                if (!context.Principal.IsAdmin &&
                    (context.Principal.AgentId is null || review.ReviewerAgentId != context.Principal.AgentId))
                {
                    throw Fail.Forbidden("Only the assigned reviewer or the local administrator may submit.");
                }

                return Task.CompletedTask;
            });
    }
}
