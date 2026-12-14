using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BranchTraceSummaryTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Latest_trace_summary_prefers_newest_visible_message_or_activity_respects_clear_and_stays_desktop_only()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;

        var initial = await Queries.GetConversationBranchesAsync(project);
        var branch = initial.ActiveBranchId;
        Assert.Null(initial.Branches.Single(item => item.BranchId == branch).LatestTraceSummary);

        // Markdown headings and newlines collapse into a single readable line.
        await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "## 架构核对\n已对齐两侧接口"
        }, fixture.Options());

        var afterMessage = await Queries.GetConversationBranchesAsync(project);
        var messageSummary = afterMessage.Branches.Single(item => item.BranchId == branch).LatestTraceSummary;
        Assert.NotNull(messageSummary);
        Assert.Contains("架构核对", messageSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("##", messageSummary, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', messageSummary);

        // Non-admin connector queries must omit desktop-only latest_trace_summary.
        var connectorPrincipal = await fixture.GetService<IConnectorAuthenticator>()
            .AuthenticateAsync(world.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(connectorPrincipal))
        {
            var connectorView = await Queries.GetConversationBranchesAsync(project);
            Assert.Null(connectorView.Branches.Single(item => item.BranchId == branch).LatestTraceSummary);
        }

        // A newer bounded timeline activity supersedes the older message summary.
        var devMember = (await Queries.GetMembersAsync(project)).Members
            .Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var now = fixture.Clock.UtcNow.AddMinutes(5);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var maxEventSeq = write.QueryNoTracking<EventRecord>()
                .Where(row => row.ProjectId == project)
                .Select(row => (long?)row.Seq)
                .Max() ?? 0;
            write.Add(new TimelineActivityRecord
            {
                ProjectId = project,
                AgentId = world.Developer.Agent.AgentId,
                MembershipId = devMember.MembershipId,
                BranchId = branch,
                ConnectorId = world.Developer.Connector.ConnectorId,
                SessionKey = "sess-trace-test",
                ActivityId = "act-trace-1",
                Kind = "tool",
                Subtype = "edit",
                Summary = "更新设置页卡片圆角",
                Status = "completed",
                StartedAt = now.AddSeconds(-2),
                EndedAt = now,
                ObservedAt = now,
                TimeSource = "reported",
                FirstObservedEventSeq = maxEventSeq
            });
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var afterActivity = await Queries.GetConversationBranchesAsync(project);
        var activitySummary = afterActivity.Branches.Single(item => item.BranchId == branch).LatestTraceSummary;
        Assert.Equal($"{world.Developer.Agent.Name}：更新设置页卡片圆角", activitySummary);

        // Clearing branch history hides both old messages and old timeline activities.
        await Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options());
        var afterClear = await Queries.GetConversationBranchesAsync(project);
        Assert.Null(afterClear.Branches.Single(item => item.BranchId == branch).LatestTraceSummary);
    }
}
