using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class MessageMarkerTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public void SelfMention_ignores_quoted_lines_and_matches_outside_quotes()
    {
        Assert.False(HarnessHub.Contracts.Queries.SelfMention.Matches("> Alice：\n> @Exia 请查看\n\n已处理", "Exia"));
        Assert.False(HarnessHub.Contracts.Queries.SelfMention.Matches("  >@Exia", "Exia"));
        Assert.True(HarnessHub.Contracts.Queries.SelfMention.Matches("> Alice：\n> @Exia 请查看\n\n@Exia 请复核", "Exia"));
    }

    [Fact]
    public async Task Scoped_personal_marks_include_folded_nested_replies_and_page_without_bodies()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var queries = fixture.GetService<IQueryService>();
        var commands = fixture.GetService<ICommandService>();
        await fixture.GetService<IAdminService>().UpdateUserCallNameAsync(world.Team.TeamId,
            new UpdateUserCallNameCommand { CallName = "Synthetic Ming" }, fixture.Options());

        Task<Guid> SendMine(string body, Guid? replyTo = null) => Send(body, replyTo, true);
        Task<Guid> SendFriend(string body, Guid? replyTo = null) => Send(body, replyTo, false);

        async Task<Guid> Send(string body, Guid? replyTo, bool mine)
        {
            var input = new SendMessageCommand { Body = body, ParentMessageId = replyTo, ClientMessageId = Guid.NewGuid().ToString("N") };
            var result = mine
                ? await commands.SendMessageAsync(projectId, input, fixture.Options())
                : await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, projectId, CommandOperations.MessagesSend, input);
            return result.Data.MessageId;
        }

        var own = await SendMine("SYNTHETIC_OWN_ROOT");
        var directReply = await SendFriend("SYNTHETIC_DIRECT_REPLY", own);
        var replyingToFriend = await SendFriend("SYNTHETIC_NOT_A_REPLY_TO_ME", directReply);
        var friendRoot = await SendFriend("SYNTHETIC_FRIEND_ROOT");
        var ownReply = await SendMine("SYNTHETIC_MY_NESTED_REPLY", friendRoot);
        var nestedReply = await SendFriend("SYNTHETIC_REPLY_TO_MY_NESTED_REPLY", ownReply);
        var both = await SendFriend("确认了，@Synthetic Ming", own);
        var emailLike = await SendFriend("mail@Synthetic Ming", friendRoot);
        var unselectedRoot = await SendFriend("请看，@Synthetic Ming");
        var branch = (await queries.GetMessageAsync(projectId, own)).BranchId
            ?? throw new InvalidOperationException("The test message has no conversation branch.");

        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var now = DateTimeOffset.UtcNow;
            for (var index = 0; index < 140; index++)
            {
                var id = Guid.NewGuid();
                var message = Message.Create(id, projectId, "synthetic-friend", world.Lead.Agent.AgentId, friendRoot, friendRoot,
                    null, "SYNTHETIC_BODY_PAGINATION · @Synthetic Ming", [], $"synthetic-{id:N}", now);
                message.PlaceInBranch(branch);
                session.Add(message);
                session.Add(EventRecord.Create(Guid.NewGuid(), projectId, "message.created", id, null, "{}", null, now));
            }
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        var first = await queries.GetMessageMarkersAsync(projectId, branch, [own, friendRoot], null);
        Assert.NotNull(first.NextSequence);
        var last = await queries.GetMessageMarkersAsync(projectId, branch, [own, friendRoot], first.NextSequence);
        Assert.Null(last.NextSequence);
        var markers = first.Items.Concat(last.Items).ToDictionary(mark => mark.MessageId);
        Assert.Equal(145, markers.Count);
        Assert.Null(markers[own].AuthorAgentId);
        Assert.Null(markers[ownReply].AuthorAgentId);
        Assert.True(markers[directReply].RepliesToSelf);
        Assert.Equal(own, markers[directReply].RootId);
        Assert.True(markers[nestedReply].RepliesToSelf);
        Assert.Equal(friendRoot, markers[nestedReply].RootId);
        Assert.True(markers[both].MentionsSelf);
        Assert.True(markers[both].RepliesToSelf);
        Assert.DoesNotContain(replyingToFriend, markers.Keys);
        Assert.DoesNotContain(emailLike, markers.Keys);
        Assert.DoesNotContain(unselectedRoot, markers.Keys);
        Assert.DoesNotContain("SYNTHETIC_BODY_PAGINATION", JsonSerializer.Serialize(first), StringComparison.Ordinal);

        var latest = await SendFriend("又有一条，@Synthetic Ming", friendRoot);
        var refreshed = await queries.GetMessageMarkersAsync(projectId, branch, [friendRoot], first.NextSequence);
        Assert.Contains(refreshed.Items, mark => mark.MessageId == latest && mark.MentionsSelf);
        var unselected = await queries.GetMessageMarkersAsync(projectId, branch, [unselectedRoot], null);
        Assert.True(Assert.Single(unselected.Items).MentionsSelf);

        var connector = new ExecutionPrincipal("synthetic-connector", PrincipalKind.Connector, world.Team.TeamId,
            world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, world.Lead.AccessTokenId,
            new HashSet<Guid> { projectId }, new HashSet<string>());
        using var principal = fixture.GetService<IPrincipalAccessor>().Push(connector);
        var rejection = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            queries.GetMessageMarkersAsync(projectId, branch, [friendRoot], null));
        Assert.Equal(BusinessErrorCodes.Forbidden, rejection.Code);
    }
}
