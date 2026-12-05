using System.Net;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class QueryReadOptimizationEquivalenceTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task BuildUsage_and_GetSnapshot_preserve_zero_run_partial_unknown_fallback_tiebreaker_scopes_and_active_turns()
    {
        var world = await fixture.CreateWorldAsync();
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }
            ]
        }, fixture.Options());

        var devMember = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members
            .Single(m => m.AgentId == world.Developer.Agent.AgentId);

        // Create an active task conversation + active live receiver turn on both group and child scope
        // so GetSnapshotAsync exercises BuildMembers reuse in BuildActiveReceiverTurns and CountActiveTaskConversations.
        var proposal = await fixture.CreateRootTaskViaProposalAsync(world.Lead, world.Project.ProjectId, world.Lead.Agent.AgentId, "Zero-run active turn task");
        var devClaim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = proposal.TaskId, ExpectedVersion = 1 });
        var emptyRunStarted = await fixture.SendCommandAsync<RunStateResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.RunsStarted, new StartRunCommand { RunId = devClaim.Data.RunId, TaskId = proposal.TaskId, ExpectedVersion = devClaim.Data.Version });

        var sent = await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "Fixed turn trigger",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Mentions = [world.Developer.Agent.AgentId]
        }, fixture.Options());
        Guid triggerEventId;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            triggerEventId = await read.QueryNoTracking<EventRecord>()
                .Where(ev => ev.ProjectId == world.Project.ProjectId && ev.Type == "message.created" && ev.EntityId == sent.Data.MessageId)
                .Select(ev => ev.EventId)
                .SingleAsync();
        }

        var devInstance = Guid.NewGuid();
        var baseTurnStartedAt = fixture.Clock.UtcNow;
        var activeTurn = new ReceiverActiveTurn
        {
            ExecutionId = Guid.NewGuid(),
            ActionId = ReceiverKeys.ActionId(triggerEventId),
            StartedAt = baseTurnStartedAt
        };
        using (var reportResp = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(BuildBaseTurnReport(devMember.MembershipId, devInstance, baseTurnStartedAt, devMember.Workspace!, activeTurn), HarnessJson.Options),
            ReceiverKeys.Report(devInstance, 1)))
        {
            Assert.Equal(HttpStatusCode.OK, reportResp.StatusCode);
        }

        // 0-span active run -> snapshot returns Members + ActiveReceiverTurns (CanStop == true for admin) and unknown Usage (as_of == null).
        var initialSnap = await Queries.GetSnapshotAsync(world.Project.ProjectId);
        Assert.Equal(world.Project.ProjectId, initialSnap.Project.ProjectId);
        Assert.Contains(initialSnap.Members, m => m.AgentId == world.Developer.Agent.AgentId);
        var snapTurn = Assert.Single(initialSnap.ActiveReceiverTurns);
        Assert.Equal(activeTurn.ExecutionId, snapTurn.ActiveTurn.ExecutionId);
        Assert.True(snapTurn.CanStop);
        Assert.Null(initialSnap.Usage.AsOf);
        Assert.Null(initialSnap.Usage.TotalTokens.Value);
        Assert.Equal("unknown", initialSnap.Usage.TotalTokens.Quality);
        Assert.Equal(UsageScopes.Project, initialSnap.Usage.Scope);
        Assert.Equal(world.Project.ProjectId, initialSnap.Usage.ScopeId);

        // Same read via non-admin connector produces CanStop == false; outsider team/project stays NotFound.
        var devPrincipal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(devPrincipal))
        {
            var devSnap = await Queries.GetSnapshotAsync(world.Project.ProjectId);
            Assert.False(Assert.Single(devSnap.ActiveReceiverTurns).CanStop);
        }
        var otherWorld = await fixture.CreateWorldAsync(includeReviewer: false);
        var outsiderPrincipal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(otherWorld.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(outsiderPrincipal))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Queries.GetSnapshotAsync(world.Project.ProjectId));
            await Assert.ThrowsAnyAsync<Exception>(() => Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Project, null, false));
        }

        // Seed nested task tree + mixed runs:
        // 1) runNoSpans (completed, 0 spans -> keeps project usage partial/unknown)
        // 2) runNoTelemetry (root span with no reports)
        // 3) runLegacyFallback (root + child span using only ExecutionSpan.LatestReportJson)
        // 4) runTree (completed parent + child task with seq 1->2 plus duplicate latest seq tie-breaker on ReceivedAt)
        var tBase = fixture.Clock.UtcNow.AddMinutes(-10);
        await fixture.SendCommandAsync<RunStateResult>(world.Lead.Client, world.Project.ProjectId, CommandOperations.RunsFinish,
            new FinishRunCommand { RunId = devClaim.Data.RunId, TaskId = proposal.TaskId, ExpectedVersion = emptyRunStarted.Data.Version, Outcome = "succeeded", PublicSummary = "empty spans" });

        // Complete a second run on a separate branchless root task with TelemetryReport seq 1 -> seq 2 + duplicate seq 2 tie-breaker.
        var parentProposal = await fixture.CreateRootTaskViaProposalAsync(world.Lead, world.Project.ProjectId, world.Lead.Agent.AgentId, "Tree root task");
        var parentClaim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = parentProposal.TaskId, ExpectedVersion = 1 });
        var leadPrincipal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);
        Guid treeRunId;
        Guid legacyRunId;
        Guid noTelRunId;
        Guid childTaskId;
        var tieWinnerTime = tBase.AddMinutes(5);

        using (fixture.GetService<IPrincipalAccessor>().Push(leadPrincipal))
        {
            var treeStart = await Commands.StartRunAsync(world.Project.ProjectId,
                new StartRunCommand { RunId = parentClaim.Data.RunId, TaskId = parentProposal.TaskId, ExpectedVersion = parentClaim.Data.Version }, fixture.Options());
            treeRunId = parentClaim.Data.RunId;
            var rootSpan = await Commands.CreateSpanAsync(world.Project.ProjectId, new CreateSpanCommand { RunId = treeRunId, Kind = "root", Label = "root" }, fixture.Options());
            var childSpan = await Commands.CreateSpanAsync(world.Project.ProjectId,
                new CreateSpanCommand { RunId = treeRunId, ParentSpanId = rootSpan.Data.SpanId, Kind = "sub_agent", Label = "child" }, fixture.Options());

            try
            {
                fixture.Clock.FrozenUtcNow = tBase.AddSeconds(10);
                await Commands.ReportTelemetryAsync(world.Project.ProjectId,
                    BuildReport(treeRunId, rootSpan.Data.SpanId, 1, $"g-{treeRunId:N}-r", input: 100, output: 10, cost: "0.10", observedAt: tBase.AddSeconds(10)), fixture.Options());
                fixture.Clock.FrozenUtcNow = tBase.AddSeconds(20);
                await Commands.ReportTelemetryAsync(world.Project.ProjectId,
                    BuildReport(treeRunId, rootSpan.Data.SpanId, 2, $"g-{treeRunId:N}-r", input: 300, output: 30, cost: "0.25", observedAt: tBase.AddSeconds(20)), fixture.Options());
                fixture.Clock.FrozenUtcNow = tBase.AddSeconds(30);
                await Commands.ReportTelemetryAsync(world.Project.ProjectId,
                    BuildReport(treeRunId, childSpan.Data.SpanId, 1, $"g-{treeRunId:N}-c", input: 200, output: 20, cost: "0.15", observedAt: tBase.AddSeconds(30)), fixture.Options());
                fixture.Clock.FrozenUtcNow = tieWinnerTime;
                await Commands.ReportTelemetryAsync(world.Project.ProjectId,
                    BuildReport(treeRunId, rootSpan.Data.SpanId, 3, $"g-{treeRunId:N}-r", input: 400, output: 40, cost: "0.35", observedAt: tieWinnerTime), fixture.Options());
            }
            finally
            {
                fixture.Clock.FrozenUtcNow = null;
            }
            await Commands.FinishRunAsync(world.Project.ProjectId,
                new FinishRunCommand { RunId = treeRunId, TaskId = parentProposal.TaskId, ExpectedVersion = treeStart.Data.Version, Outcome = "succeeded", PublicSummary = "done" }, fixture.Options());

            // Seed legacy ExecutionSpan.LatestReportJson fallback and no-telemetry run directly.
            await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);

            // Child task + active run using legacy ExecutionSpan.LatestReportJson only (0 rows in telemetry_reports).
            childTaskId = Guid.NewGuid();
            var childTask = TaskItem.Create(childTaskId, world.Project.ProjectId, parentProposal.TaskId, parentProposal.TaskId,
                "Subtask legacy", "desc", [], world.Developer.Agent.AgentId, TaskState.Running, [], "test", tBase);
            write.Add(childTask);
            legacyRunId = Guid.NewGuid();
            var legacyRun = Run.Create(legacyRunId, childTaskId, world.Developer.Agent.AgentId, world.Developer.Connector.ConnectorId, 1, null, null, tBase.AddSeconds(1));
            legacyRun.Start(tBase.AddSeconds(1));
            write.Add(legacyRun);
            var legacySpan = ExecutionSpan.Create(Guid.NewGuid(), legacyRunId, null, SpanKind.Root, "legacy-root", null, tBase.AddSeconds(1));
            legacySpan.RecordLatest(1, JsonSerializer.Serialize(
                BuildReport(legacyRunId, legacySpan.Id, 1, $"g-{legacyRunId:N}", input: 50, output: 5, cost: "0.05", observedAt: tBase.AddSeconds(25), currency: "EUR"),
                HarnessJson.Options));
            write.Add(legacySpan);

            // Active run with span but zero telemetry reports (on a second subtask under the same root task).
            var childTask2Id = Guid.NewGuid();
            write.Add(TaskItem.Create(childTask2Id, world.Project.ProjectId, parentProposal.TaskId, parentProposal.TaskId,
                "Subtask no-tel", "desc", [], world.Developer.Agent.AgentId, TaskState.Running, [], "test", tBase));
            noTelRunId = Guid.NewGuid();
            var noTelRun = Run.Create(noTelRunId, childTask2Id, world.Developer.Agent.AgentId, world.Developer.Connector.ConnectorId, 1, null, null, tBase.AddSeconds(2));
            noTelRun.Start(tBase.AddSeconds(2));
            write.Add(noTelRun);
            write.Add(ExecutionSpan.Create(Guid.NewGuid(), noTelRunId, null, SpanKind.Root, "no-tel", null, tBase.AddSeconds(2)));

            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        // Scope = Run on treeRun (complete, duplicate latest seq tie-breaker picked ReceivedAt=tieWinnerTime -> 400+200=600 input, 40+20=60 output, 0.35+0.15=0.50 USD).
        var treeRunUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Run, treeRunId, activeOnly: false);
        Assert.Equal(600, treeRunUsage.InputTokens.Value);
        Assert.Equal(60, treeRunUsage.OutputTokens.Value);
        Assert.Equal(660, treeRunUsage.TotalTokens.Value);
        Assert.Equal("complete", treeRunUsage.TotalTokens.Completeness);
        Assert.Equal("reported", treeRunUsage.TotalTokens.Quality);
        var usd = Assert.Single(treeRunUsage.CostByCurrency);
        Assert.Equal("USD", usd.Currency);
        Assert.Equal("0.5", usd.Amount);
        Assert.Equal(tieWinnerTime, treeRunUsage.AsOf);

        // Scope = Run on empty 0-span run -> unknown, asOf null.
        var emptyRunUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Run, devClaim.Data.RunId, activeOnly: false);
        Assert.Null(emptyRunUsage.InputTokens.Value);
        Assert.Equal("unknown", emptyRunUsage.TotalTokens.Quality);
        Assert.Null(emptyRunUsage.AsOf);

        // Scope = Run on legacy fallback span (uses ExecutionSpan.LatestReportJson even when telemetry_reports has 0 rows; AsOf stays null because no TelemetryReport row exists).
        var legacyRunUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Run, legacyRunId, activeOnly: false);
        Assert.Equal(50, legacyRunUsage.InputTokens.Value);
        Assert.Equal(5, legacyRunUsage.OutputTokens.Value);
        Assert.Equal("EUR", Assert.Single(legacyRunUsage.CostByCurrency).Currency);
        Assert.Null(legacyRunUsage.AsOf);

        // Scope = Task (parentProposal collects both parent run treeRun + childTask runs legacyRun & noTelRun -> partial!).
        var parentTaskUsageAll = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Task, parentProposal.TaskId, activeOnly: false);
        Assert.Equal(650, parentTaskUsageAll.InputTokens.Value);
        Assert.Equal(65, parentTaskUsageAll.OutputTokens.Value);
        Assert.Equal("partial", parentTaskUsageAll.TotalTokens.Completeness);
        Assert.Equal(tieWinnerTime, parentTaskUsageAll.AsOf);
        Assert.Equal(2, parentTaskUsageAll.CostByCurrency.Count);

        // activeOnly = true excludes finished treeRun (so AsOf drops to null and InputTokens == 50 from active legacyRun!).
        var parentTaskUsageActive = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Task, parentProposal.TaskId, activeOnly: true);
        Assert.Equal(50, parentTaskUsageActive.InputTokens.Value);
        Assert.Null(parentTaskUsageActive.AsOf);
        Assert.Equal("partial", parentTaskUsageActive.TotalTokens.Completeness);

        // Scope = Agent & Project parity + Snapshot Usage == Project Usage (modulo ScopeId contract: GetSnapshot uses projectId, GetUsage(Project) uses null).
        var leadAgentUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Agent, world.Lead.Agent.AgentId, activeOnly: false);
        Assert.Equal(600, leadAgentUsage.InputTokens.Value);
        Assert.Equal("partial", leadAgentUsage.TotalTokens.Completeness); // includes emptyRun on Lead from devClaim!

        var devAgentUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Agent, world.Developer.Agent.AgentId, activeOnly: false);
        Assert.Equal(50, devAgentUsage.InputTokens.Value);
        Assert.Equal("partial", devAgentUsage.TotalTokens.Completeness);

        var projectUsage = await Queries.GetUsageAsync(world.Project.ProjectId, UsageScopes.Project, null, activeOnly: false);
        var fullSnap = await Queries.GetSnapshotAsync(world.Project.ProjectId);
        Assert.Equal(projectUsage.InputTokens, fullSnap.Usage.InputTokens);
        Assert.Equal(projectUsage.OutputTokens, fullSnap.Usage.OutputTokens);
        Assert.Equal(projectUsage.TotalTokens, fullSnap.Usage.TotalTokens);
        Assert.Equal(projectUsage.CostByCurrency, fullSnap.Usage.CostByCurrency);
        Assert.Equal(projectUsage.AsOf, fullSnap.Usage.AsOf);
        Assert.Equal(UsageScopes.Project, fullSnap.Usage.Scope);
        Assert.Equal(world.Project.ProjectId, fullSnap.Usage.ScopeId);
        Assert.Null(projectUsage.ScopeId);
    }

    [Fact]
    public async Task Participation_context_preserves_gen0_messages_and_gen_gt_0_truncation_and_fences()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options());
        var member = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(m => m.AgentId == world.Developer.Agent.AgentId);

        // Initial report unlocks BranchSessions capability at generation 0.
        var instanceId = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;
        using (var initReport = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(BuildBaseTurnReport(member.MembershipId, instanceId, startedAt, member.Workspace!, activeTurn: null, branchSessions: true), HarnessJson.Options),
            ReceiverKeys.Report(instanceId, 1)))
        {
            Assert.Equal(HttpStatusCode.OK, initReport.StatusCode);
        }

        // Create an alternate branch and seed 50 messages + attachments on base, 5 messages + attachments on altBranch.
        var branchesView = await Queries.GetConversationBranchesAsync(world.Project.ProjectId);
        var createdAlt = await Admin.CreateConversationBranchAsync(world.Project.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = branchesView.ActiveBranchId,
            ExpectedBranchRevision = branchesView.BranchRevision,
            Title = "Alt branch",
            CreateOnly = true
        }, fixture.Options());
        var altBranchId = createdAlt.Data.Branches.Single(b => b.BranchId != branchesView.ActiveBranchId).BranchId;
        var baseBranchId = branchesView.ActiveBranchId;

        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            for (var i = 0; i < 50; i++)
            {
                var isUser = i % 2 == 0;
                var msg = Message.Create(
                    Guid.NewGuid(),
                    world.Project.ProjectId,
                    isUser ? "desktop-user" : world.Lead.Agent.AgentId.ToString("D"),
                    isUser ? null : world.Lead.Agent.AgentId,
                    null,
                    null,
                    null,
                    $"msg-{i:D2}",
                    [],
                    $"seed-base-{i:D2}",
                    startedAt.AddSeconds(i),
                    authorKind: isUser ? "user" : "friend");
                msg.PlaceInBranch(baseBranchId);
                write.Add(msg);
                write.Add(MessageAttachment.Create(
                    Guid.NewGuid(), msg.Id, world.Project.ProjectId, 0, "file", $"f-{i:D2}.txt",
                    "text/plain", 12, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    "attachments/fake.txt", null, null, startedAt.AddSeconds(i)));
            }

            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        // Send 1 real message to altBranch so altBranch BranchSession opens cleanly with generation = 1.
        await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            BranchId = altBranchId,
            Body = "Open alt branch session",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Mentions = [world.Developer.Agent.AgentId]
        }, fixture.Options());

        // Add attachment on altBranch message so gen=1 branch has <=50 messages AND attachments.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var altMsg = await write.Query<Message>().SingleAsync(m => m.ProjectId == world.Project.ProjectId && m.BranchId == altBranchId);
            write.Add(MessageAttachment.Create(
                Guid.NewGuid(), altMsg.Id, world.Project.ProjectId, 0, "file", "alt.txt",
                "text/plain", 8, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "attachments/alt.txt", null, null, startedAt));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        // Case 1: gen = 0, exactly 50 messages -> Messages.Count == 50, Truncated == false, attachments & author names intact.
        var gen0Exact = await ReadContextAsync(world.Developer.Client, world.Project.ProjectId, member.MembershipId, baseBranchId);
        Assert.Equal(50, gen0Exact.Messages.Count);
        Assert.False(gen0Exact.Truncated);
        Assert.All(gen0Exact.Messages, m => Assert.Single(m.Attachments!));
        Assert.Contains(gen0Exact.Messages, m => m.AuthorAgentId == world.Lead.Agent.AgentId && m.AuthorName == world.Lead.Agent.Name);

        // Seed 2 more messages on base -> 52 visible messages (>50) -> gen = 0 returns 50, Truncated == true.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            for (var i = 50; i < 52; i++)
            {
                var msg = Message.Create(Guid.NewGuid(), world.Project.ProjectId, "desktop-user", null, null, null, null,
                    $"msg-{i:D2}", [], $"seed-base-{i:D2}", startedAt.AddSeconds(i), authorKind: "user");
                msg.PlaceInBranch(baseBranchId);
                write.Add(msg);
            }
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var gen0Truncated = await ReadContextAsync(world.Developer.Client, world.Project.ProjectId, member.MembershipId, baseBranchId);
        Assert.Equal(50, gen0Truncated.Messages.Count);
        Assert.True(gen0Truncated.Truncated);

        // Case 2: Transition base session to gen = 1 via RequestReceiverSessionAsync -> Messages == [], Truncated stays TRUE.
        var sessionRequested = (await Admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = member.MembershipId }, fixture.Options())).Data;
        Assert.Equal(1, sessionRequested.Generation);

        var gen1Base = await ReadContextAsync(world.Developer.Client, world.Project.ProjectId, member.MembershipId, null);
        Assert.Empty(gen1Base.Messages);
        Assert.True(gen1Base.Truncated);
        Assert.Equal(1, gen1Base.Workspace!.Generation);

        // Case 3: BranchSession at gen = 1 with <= 50 messages + attachment -> Messages == [], Truncated == false, ";bs:" present.
        var gen1Alt = await ReadContextAsync(world.Developer.Client, world.Project.ProjectId, member.MembershipId, altBranchId);
        Assert.Empty(gen1Alt.Messages);
        Assert.False(gen1Alt.Truncated);
        Assert.Contains(";bs:", gen1Alt.ContextVersion, StringComparison.Ordinal);

        // Case 4: Permission & stale boundary checks unchanged (unselected connector for same agent -> 403, stale membership -> 409, closed branch -> 409).
        var secondConnector = await fixture.ConnectAsync(world.Developer.Agent, world.Project.ProjectId);
        using (var wrongConnector = await secondConnector.Client.GetAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={member.MembershipId}"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongConnector.StatusCode);
        }
        using (var staleMembership = await world.Developer.Client.GetAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={Guid.NewGuid()}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleMembership.StatusCode);
        }
        await Admin.CloseBranchSessionsForRestartAsync();
        using (var closedBranch = await world.Developer.Client.GetAsync(
            $"/api/v1/projects/{world.Project.ProjectId}/participation/context?membership_id={member.MembershipId}&branch_id={altBranchId}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, closedBranch.StatusCode);
        }
    }

    private async Task<ParticipationContextView> ReadContextAsync(HttpClient client, Guid projectId, Guid membershipId, Guid? branchId)
    {
        var url = $"/api/v1/projects/{projectId}/participation/context?membership_id={membershipId:D}" +
            (branchId is null ? string.Empty : $"&branch_id={branchId.Value:D}");
        using var json = await fixture.GetJsonAsync(client, url);
        return json.RootElement.GetProperty("data").Deserialize<ParticipationContextView>(HarnessJson.Options)!;
    }

    private ReceiverReportCommand BuildBaseTurnReport(
        Guid membershipId,
        Guid instanceId,
        DateTimeOffset startedAt,
        ReceiverWorkspaceView workspace,
        ReceiverActiveTurn? activeTurn,
        bool branchSessions = false)
    {
        var caps = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported }
        };
        if (branchSessions)
            caps[ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported };

        return new ReceiverReportCommand
        {
            MembershipId = membershipId,
            InstallationId = Guid.NewGuid(),
            ReceiverInstanceId = instanceId,
            InstanceStartedAt = startedAt,
            Seq = 1,
            TtlSeconds = 90,
            Receiver = new ReceiverIdentity
            {
                Implementation = "test-receiver",
                ImplementationVersion = "1",
                ProfileVersion = "1",
                Transport = ReceiverTransports.Stdio
            },
            Capabilities = caps,
            Session = ReceiverSessionStates.Ready,
            Activity = activeTurn is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
            ActivitySince = startedAt,
            WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = activeTurn is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = workspace.Generation,
                RequestId = workspace.RequestId,
                State = "ready",
                ActualPath = fixture.DataDirectory,
                HostName = Environment.MachineName,
                PathKind = "windows"
            },
            ActiveTurn = activeTurn
        };
    }

    private static RuntimeReport BuildReport(
        Guid runId,
        Guid spanId,
        long seq,
        string usageGroup,
        long? input,
        long? output,
        string cost,
        DateTimeOffset observedAt,
        string currency = "USD") => new()
    {
        ContractVersion = "1.0",
        ReportId = Guid.NewGuid(),
        RunId = runId,
        SpanId = spanId,
        Seq = seq,
        ObservedAt = observedAt,
        UsageGroupId = usageGroup,
        Model = new RuntimeModel { Provider = "test-provider", Id = "test-model", DisplayName = "Test Model", Basis = ModelBasis.Effective, Source = "test" },
        Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Effective, Source = "test" },
        Activity = new RuntimeActivity { State = ActivityState.Working, Summary = "working" },
        Context = new RuntimeContext
        {
            UsedTokens = new CounterValue { Value = 500, Quality = MetricQuality.Reported, Source = "test" },
            WindowTokens = new WindowValue { Value = 128000, Quality = MetricQuality.Configured, Source = "config" },
            Basis = ContextBasis.EstimatedWindow,
            CompactionCount = 0,
            PublicSummary = "ctx"
        },
        Usage = new RuntimeUsage
        {
            Coverage = UsageCoverage.Self,
            InputTokens = new CounterValue { Value = input, Quality = input is null ? MetricQuality.Unknown : MetricQuality.Reported, Source = input is null ? null : "test" },
            OutputTokens = new CounterValue { Value = output, Quality = output is null ? MetricQuality.Unknown : MetricQuality.Reported, Source = output is null ? null : "test" },
            CachedInputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown },
            ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
        },
        Cost = new RuntimeCost
        {
            Amount = cost,
            Currency = currency,
            Quality = MetricQuality.Reported,
            Coverage = UsageCoverage.Self,
            Source = "test"
        },
        ChildrenVisibility = ChildrenVisibility.Complete
    };
}
