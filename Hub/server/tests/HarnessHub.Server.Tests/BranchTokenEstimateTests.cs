using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BranchTokenEstimateTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Branch_estimates_require_every_member_and_only_sum_session_input_and_output()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var queries = fixture.GetService<IQueryService>();
        var admin = fixture.GetService<IAdminService>();
        var first = (await queries.GetConversationBranchesAsync(projectId)).Branches.Single();
        Assert.Null(first.EstimatedTokens);

        await SeedBaseAsync(projectId, world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, Runtime(10, 5, 8));
        Assert.Null((await queries.GetConversationBranchesAsync(projectId)).Branches.Single().EstimatedTokens);

        await SeedBaseAsync(projectId, world.Developer.Agent.AgentId, world.Developer.Connector.ConnectorId, Runtime(20, 7, 12));
        Assert.Equal(42, (await queries.GetConversationBranchesAsync(projectId)).Branches.Single().EstimatedTokens);

        // A stopped receiver does not erase the last known native session total.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var member = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == world.Lead.Agent.AgentId);
            member.CloseSession(RouteSessionCloseReasons.User, fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Equal(42, (await queries.GetConversationBranchesAsync(projectId)).Branches.Single().EstimatedTokens);

        var current = await queries.GetConversationBranchesAsync(projectId);
        var created = (await admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = current.BranchRevision, ExpectedActiveBranchId = current.ActiveBranchId, CreateOnly = true
        }, fixture.Options())).Data;
        var secondId = created.Branches.Single(item => item.BranchId != first.BranchId).BranchId;
        Assert.Null(created.Branches.Single(item => item.BranchId == secondId).EstimatedTokens);
        Assert.Equal(42, created.Branches.Single(item => item.BranchId == first.BranchId).EstimatedTokens);

        await SeedBranchAsync(projectId, secondId, world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, Runtime(30, 9, 25));
        Assert.Null((await queries.GetConversationBranchesAsync(projectId)).Branches.Single(item => item.BranchId == secondId).EstimatedTokens);
        await SeedBranchAsync(projectId, secondId, world.Developer.Agent.AgentId, world.Developer.Connector.ConnectorId, Runtime(40, 11, 30));
        var branches = (await queries.GetConversationBranchesAsync(projectId)).Branches;
        Assert.Equal(90, branches.Single(item => item.BranchId == secondId).EstimatedTokens);
        Assert.Equal(42, branches.Single(item => item.BranchId == first.BranchId).EstimatedTokens);

        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var row = write.Query<BranchSession>().Single(item => item.ProjectId == projectId &&
                item.BranchId == secondId && item.AgentId == world.Developer.Agent.AgentId);
            row.RecordRuntime(JsonSerializer.Serialize(new ReceiverRuntime { ObservedAt = fixture.Clock.UtcNow }, HarnessJson.Options));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Null((await queries.GetConversationBranchesAsync(projectId)).Branches.Single(item => item.BranchId == secondId).EstimatedTokens);

        // A newly requested base generation must not inherit the old report's usage before its receipt.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var member = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == world.Developer.Agent.AgentId);
            member.RequestSession(Guid.NewGuid(), null, 0, first.BranchId);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Null((await queries.GetConversationBranchesAsync(projectId)).Branches.Single(item => item.BranchId == first.BranchId).EstimatedTokens);
    }

    private async Task SeedBaseAsync(Guid projectId, Guid agentId, Guid connectorId, ReceiverRuntime runtime)
    {
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var member = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == agentId);
        member.SelectParticipationConnector(connectorId);
        var report = ReceiverReport.Create(Guid.NewGuid(), projectId, agentId, member.MembershipId);
        report.Update(connectorId, Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow, 1, ReceiverSessionStates.Ready,
            ReceiverActivities.Idle, "null", fixture.Clock.UtcNow.AddMinutes(-1), fixture.Clock.UtcNow);
        report.RecordRuntime(JsonSerializer.Serialize(runtime, HarnessJson.Options), fixture.Clock.UtcNow);
        write.Add(report);
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
    }

    private async Task SeedBranchAsync(Guid projectId, Guid branchId, Guid agentId, Guid connectorId, ReceiverRuntime runtime)
    {
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var member = write.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == agentId);
        var row = BranchSession.Create(projectId, agentId, member.MembershipId, branchId, connectorId, fixture.Clock.UtcNow);
        row.RequestSession(Guid.NewGuid(), null, 0, branchId);
        row.RecordRuntime(JsonSerializer.Serialize(runtime, HarnessJson.Options));
        write.Add(row);
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
    }

    private ReceiverRuntime Runtime(long input, long output, long cached) => new()
    {
        ObservedAt = fixture.Clock.UtcNow,
        SessionUsage = new ReceiverRuntimeUsage
        {
            Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(output),
            CachedInputTokens = Counter(cached), ReasoningOutputTokens = Counter(1)
        }
    };

    private static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };
}
