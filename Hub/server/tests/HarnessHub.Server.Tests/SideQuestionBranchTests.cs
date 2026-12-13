using System.Text.Json;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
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
    public async Task Inactive_branch_remembers_source_only_while_visible(bool delete)
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.SideQuestions);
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
        var command = empty with { SideQuestionSourceBranchId = source.BranchId, SideQuestionSourceMessageId = sourceMessage };
        var options = fixture.Options();
        var created = await Admin.CreateConversationBranchAsync(project, command, options);
        Assert.Equal(created.CommandId, (await Admin.CreateConversationBranchAsync(project, command, options)).CommandId);
        Assert.Equal(state.ActiveBranchId, created.Data.ActiveBranchId);
        Assert.Equal(state.BranchRevision, created.Data.BranchRevision);
        var side = created.Data.Branches.Single(row => row.SideQuestionSourceMessageId == sourceMessage);
        Assert.Equal(source.BranchId, side.SideQuestionSourceBranchId);
        Assert.False(side.IsActive);
        Assert.Equal(0, side.MessageCount);

        var question = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = side.BranchId, ClientMessageId = Guid.NewGuid().ToString("N"), Body = quoted,
            Mentions = [world.Developer.Agent.AgentId]
        }, fixture.Options())).Data.MessageId;
        var read = await Queries.GetConversationBranchesAsync(project);
        var after = read.Branches.Single(row => row.BranchId == side.BranchId);
        Assert.Equal("> 引用合成消息", read.Branches.Single(row => row.BranchId == source.BranchId).Title);
        Assert.Equal("实际问题", after.Title);
        var json = JsonSerializer.SerializeToElement(after, HarnessJson.Options);
        Assert.Equal(source.BranchId, json.GetProperty("side_question_source_branch_id").GetGuid());
        Assert.Equal(sourceMessage, json.GetProperty("side_question_source_message_id").GetGuid());
        if (delete)
            await Admin.DeleteConversationBranchAsync(project, source.BranchId, new DeleteConversationBranchCommand
            {
                ExpectedBranchRevision = read.BranchRevision, ExpectedActiveBranchId = read.ActiveBranchId,
                ExpectedVersion = read.Branches.Single(row => row.BranchId == source.BranchId).Version
            }, fixture.Options());
        else
            await Admin.ClearConversationBranchHistoryAsync(project, source.BranchId, fixture.Options());

        var refreshed = await Queries.GetConversationBranchesAsync(project);
        var retained = refreshed.Branches.Single(row => row.BranchId == side.BranchId);
        Assert.True(retained.IsSideQuestion);
        Assert.Equal(world.Developer.Agent.AgentId, retained.SideQuestionRecipientAgentId);
        Assert.Null(retained.SideQuestionSourceBranchId);
        Assert.Null(retained.SideQuestionSourceMessageId);
        Assert.Equal(question, Assert.Single((await Queries.GetBranchMessagesAsync(project, side.BranchId, null, null)).Items).MessageId);
        await Reject(project, command with { ExpectedBranchRevision = refreshed.BranchRevision }, BusinessErrorCodes.NotFound);
    }

    [Fact]
    public async Task Requires_create_only_and_a_complete_matching_source_in_the_same_project()
    {
        var project = (await fixture.CreateWorldAsync(includeReviewer: false)).Project.ProjectId;
        var state = await Queries.GetConversationBranchesAsync(project);
        var other = (await fixture.CreateWorldAsync(includeReviewer: false)).Project.ProjectId;
        var foreign = (await Queries.GetConversationBranchesAsync(other)).ActiveBranchId;
        var valid = new CreateConversationBranchCommand
        {
            CreateOnly = true, ExpectedActiveBranchId = state.ActiveBranchId, ExpectedBranchRevision = state.BranchRevision,
            SideQuestionSourceBranchId = state.ActiveBranchId, SideQuestionSourceMessageId = await Send(project, state.ActiveBranchId)
        };
        await Reject(project, valid with { CreateOnly = false }, BusinessErrorCodes.ValidationError);
        await Reject(project, valid with { SideQuestionSourceBranchId = null }, BusinessErrorCodes.ValidationError);
        await Reject(project, valid with { SideQuestionSourceMessageId = null }, BusinessErrorCodes.ValidationError);
        await Reject(project, valid with { SideQuestionSourceBranchId = Guid.Empty }, BusinessErrorCodes.ValidationError);
        await Reject(project, valid with { SideQuestionSourceMessageId = Guid.Empty }, BusinessErrorCodes.ValidationError);
        await Reject(project, valid with { SideQuestionSourceBranchId = foreign }, BusinessErrorCodes.NotFound);
        await Reject(project, valid with { SideQuestionSourceBranchId = foreign, SideQuestionSourceMessageId = await Send(other, foreign) },
            BusinessErrorCodes.NotFound);
        Assert.Single((await Queries.GetConversationBranchesAsync(project)).Branches);
    }

    private async Task<Guid> Send(Guid project, Guid branch, string body = "synthetic branch message") =>
        (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            BranchId = branch, ClientMessageId = Guid.NewGuid().ToString("N"), Body = body
        }, fixture.Options())).Data.MessageId;

    private async Task Reject(Guid project, CreateConversationBranchCommand command, string code) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(
            () => Admin.CreateConversationBranchAsync(project, command, fixture.Options()))).Code);
}
