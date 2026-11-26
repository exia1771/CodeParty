using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>@branch references and the message-scoped transcript read (conversation-branches.md §7).</summary>
public sealed class BranchContextTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task References_are_desktop_only_validated_stored_in_order_and_part_of_the_request()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var (b1, b2, b3) = await ThreeBranchesAsync(projectId);
        // Active is b3.
        using (var connector = await fixture.PostCommandRawAsync(world.Lead.Client, projectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Fixed", ClientMessageId = Guid.NewGuid().ToString("N"), ContextBranchIds = [b1] }, HarnessJson.Options)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, connector.StatusCode);
            Assert.Contains("context_branch_ids", await connector.Content.ReadAsStringAsync());
        }
        foreach (var (ids, field) in new (Guid[] Ids, string Field)[]
        {
            ([], "context_branch_ids"),
            ([b1, b2, b1, b2], "context_branch_ids"),
            ([b1, b1], "context_branch_ids[1]"),
            ([b1, b3], "context_branch_ids[1]"),
            ([Guid.NewGuid()], "context_branch_ids[0]"),
            ([(await fixture.CreateWorldAsync(includeReviewer: false)).Project.ActiveBranchId!.Value], "context_branch_ids[0]")
        })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(projectId, "Fixed reference", ids));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.Equal(field, error.Details!["field"]);
        }

        var clientId = Guid.NewGuid().ToString("N");
        var sent = await SendAsync(projectId, "Fixed @two @one", [b2, b1], clientId);
        var message = await Queries.GetMessageAsync(projectId, sent);
        Assert.Equal([b2, b1], message.ContextBranchIds);
        Assert.Equal(b3, message.BranchId);
        // Same client_message_id with another reference sequence is a different request.
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => SendAsync(projectId, "Fixed @two @one", [b1, b2], clientId));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);
        Assert.Equal(sent, await SendAsync(projectId, "Fixed @two @one", [b2, b1], clientId));
        // Plain messages keep their old shape.
        var plain = await Queries.GetMessageAsync(projectId, await SendAsync(projectId, "Fixed plain", null));
        Assert.Null(plain.ContextBranchIds);
        using var http = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{projectId}/messages/{plain.MessageId}");
        Assert.False(http.RootElement.GetProperty("data").TryGetProperty("context_branch_ids", out _));
    }

    [Fact]
    public async Task Transcript_is_canonical_bounded_to_older_messages_and_stable()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var initial = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = initial.ActiveBranchId;
        var root = await SendAsync(projectId, "Fixed root\nsecond line", null);
        var member = (await Queries.GetMembersAsync(projectId)).Members.Single(item => item.AgentId == world.Lead.Agent.AgentId);
        var agentReply = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, projectId, CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "Fixed agent reply", ClientMessageId = Guid.NewGuid().ToString("N"), ParentMessageId = root });
        await fixture.InvokeLegacyCommandAsync<HarnessHub.Contracts.Collaboration.ProposalView>(world.Lead.Client, projectId, CommandOperations.ProposalsCreate,
            new HarnessHub.Contracts.Collaboration.CreateProposalCommand { Title = "Fixed card", Description = "Fixed", Acceptance = ["Done"] });
        Assert.NotEqual(Guid.Empty, member.MembershipId);

        var created = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = initial.BranchRevision, ExpectedActiveBranchId = b1 }, fixture.Options())).Data;
        var reference = await SendAsync(projectId, "Fixed use @one", [b1]);
        var noReference = await SendAsync(projectId, "Fixed without reference", null);
        Assert.Empty((await Queries.GetMessageBranchContextAsync(projectId, noReference)).Items);

        var first = await Queries.GetMessageBranchContextAsync(projectId, reference);
        var item = Assert.Single(first.Items);
        Assert.Equal(b1, item.BranchId);
        Assert.Equal(3, item.MessageCount);
        Assert.Equal(3, item.IncludedMessageCount);
        Assert.False(item.Truncated);
        var lines = item.Transcript.Split('\n');
        Assert.Equal(5, lines.Length); // The card body carries its own second line, indented like any other.
        Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2} UTC\] 用户: Fixed root$", lines[0]);
        Assert.Equal("  second line", lines[1]);
        Assert.Matches($@"^  ↳ 回复 用户: \[[^\]]+ UTC\] {world.Lead.Agent.Name}: Fixed agent reply$", lines[2]);
        Assert.Matches($@"^\[[^\]]+ UTC\] {world.Lead.Agent.Name}: \[卡片\]Fixed card", lines[3]);
        Assert.Equal(agentReply.Data.ThreadId, root);

        // New messages in the referenced branch after the reference never change what the reference reads.
        await Admin.SwitchConversationBranchAsync(projectId, new SwitchConversationBranchCommand
        { ExpectedBranchRevision = created.BranchRevision, ExpectedActiveBranchId = created.ActiveBranchId, BranchId = b1 }, fixture.Options());
        await SendAsync(projectId, "Fixed later in branch one", null);
        var again = await Queries.GetMessageBranchContextAsync(projectId, reference);
        Assert.Equal(item.Transcript, again.Items[0].Transcript);

        // Connectors read it over HTTP and MCP with the message as the grant; unknown messages are 404.
        using (var http = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{projectId}/messages/{reference}/branch-context"))
            Assert.Equal(item.Transcript, http.RootElement.GetProperty("data").GetProperty("items")[0].GetProperty("transcript").GetString());
        using (var missing = await world.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/messages/{Guid.NewGuid()}/branch-context"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var outsider = await fixture.CreateWorldAsync(includeReviewer: false);
        using (var foreign = await outsider.Lead.Client.GetAsync($"/api/v1/projects/{projectId}/messages/{reference}/branch-context"))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            world.Lead.Client, NullLoggerFactory.Instance, ownsHttpClient: false), loggerFactory: NullLoggerFactory.Instance);
        var tool = await mcp.CallToolAsync("messages_branch_context",
            new Dictionary<string, object?> { ["project_id"] = projectId, ["message_id"] = reference }, cancellationToken: CancellationToken.None);
        Assert.NotEqual(true, tool.IsError);
        var view = JsonSerializer.Deserialize<MessageBranchContextView>(tool.Content.OfType<TextContentBlock>().First().Text, HarnessJson.Options)!;
        Assert.Equal(item.Transcript, view.Items[0].Transcript);
    }

    [Fact]
    public async Task Budget_is_split_evenly_keeps_newest_whole_entries_and_cuts_only_an_oversized_newest_one()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var view = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = view.ActiveBranchId;
        for (var index = 0; index < 4; index++) await SendAsync(projectId, $"m{index}" + new string('a', 3996), null);
        view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId }, fixture.Options())).Data;
        var b2 = view.ActiveBranchId;
        await SendAsync(projectId, "Fixed short", null);
        await SendAsync(projectId, new string('b', 12_000) + "\U0001F600end", null);
        view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId }, fixture.Options())).Data;
        var b3 = view.ActiveBranchId;
        view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId }, fixture.Options())).Data;
        var reference = await SendAsync(projectId, "Fixed three references", [b1, b2, b3]);

        var items = (await Queries.GetMessageBranchContextAsync(projectId, reference)).Items;
        Assert.Equal([b1, b2, b3], items.Select(item => item.BranchId));
        var budget = ConversationBranchLimits.BranchContextChars / 3;
        Assert.All(items, item => Assert.True(item.Transcript.Length <= budget));

        Assert.Equal(4, items[0].MessageCount);
        Assert.Equal(2, items[0].IncludedMessageCount);
        Assert.True(items[0].Truncated);
        Assert.StartsWith("（较早的 2 条消息已省略）\n", items[0].Transcript);
        Assert.Contains("m3", items[0].Transcript);
        Assert.DoesNotContain("m1", items[0].Transcript);

        Assert.Equal(2, items[1].MessageCount);
        Assert.Equal(1, items[1].IncludedMessageCount);
        Assert.True(items[1].Truncated);
        Assert.StartsWith("（较早的 1 条消息已省略）\n…", items[1].Transcript);
        Assert.EndsWith("\U0001F600end", items[1].Transcript);
        Assert.False(char.IsLowSurrogate(items[1].Transcript[items[1].Transcript.IndexOf('…') + 1]));

        Assert.Equal(0, items[2].MessageCount);
        Assert.Equal("", items[2].Transcript);
        Assert.False(items[2].Truncated);
    }

    private async Task<(Guid, Guid, Guid)> ThreeBranchesAsync(Guid projectId)
    {
        var view = await Queries.GetConversationBranchesAsync(projectId);
        var b1 = view.ActiveBranchId;
        view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId }, fixture.Options())).Data;
        var b2 = view.ActiveBranchId;
        view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId }, fixture.Options())).Data;
        return (b1, b2, view.ActiveBranchId);
    }

    private async Task<Guid> SendAsync(Guid projectId, string body, Guid[]? references, string? clientMessageId = null) =>
        (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = body, ClientMessageId = clientMessageId ?? Guid.NewGuid().ToString("N"), ContextBranchIds = references
        }, fixture.Options())).Data.MessageId;
}
