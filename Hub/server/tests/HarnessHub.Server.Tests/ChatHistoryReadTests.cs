using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// Regression coverage for the data the phase-one chat/list surface consumes: roots-only timeline
/// pages with exact reply counts, flat replies with their real quote target, branch-bound pagination,
/// and interaction cards that stay readable outside the first page. These tests deliberately use the
/// same public contracts as the desktop instead of reading persistence rows directly.
/// </summary>
public sealed class ChatHistoryReadTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Top_level_history_has_exact_counts_and_preserves_each_real_reply_target()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project.ProjectId;
        var root = await SendAsync(project, "synthetic root");
        var first = await SendAsync(project, "synthetic first reply", root);
        var second = await SendAsync(project, "synthetic reply to reply", first);

        var top = await Queries.GetMessagesAsync(project, null, null);
        var rootView = Assert.Single(top.Items);
        Assert.Equal(root, rootView.MessageId);
        Assert.Null(rootView.ParentMessageId);
        Assert.Equal(root, rootView.ThreadId);
        Assert.Equal(2, rootView.ReplyCount);
        Assert.Equal((await Queries.GetMessageAsync(project, second)).CreatedAt, rootView.LastReplyAt);

        var thread = await Queries.GetMessagesAsync(project, null, root);
        var byId = thread.Items.ToDictionary(message => message.MessageId);
        Assert.Equal(3, byId.Count);
        Assert.Equal(root, byId[first].ParentMessageId);
        Assert.Equal(root, byId[first].ThreadId);
        Assert.Equal(root, byId[first].ReplyToMessageId);
        Assert.Equal(root, byId[second].ParentMessageId);
        Assert.Equal(root, byId[second].ThreadId);
        Assert.Equal(first, byId[second].ReplyToMessageId);
        Assert.Equal(2, byId[root].ReplyCount);
        Assert.Equal(0, byId[first].ReplyCount);
        Assert.Equal(0, byId[second].ReplyCount);

        // A quote rendered on a reply needs the target body/author even when that target is not in
        // the current page. The desktop batch lookup is the supported desktop-only resolution path.
        var targets = await Queries.GetMessagesByIdsAsync(project, [second, first]);
        Assert.Equal(2, targets.Items.Count);
        var quoted = Assert.Single(targets.Items, message => message.MessageId == first);
        Assert.Equal("synthetic first reply", quoted.Body);
        Assert.Equal(MessageAuthorKinds.User, quoted.AuthorKind);
    }

    [Fact]
    public async Task Branch_history_pages_do_not_repeat_or_lose_roots_and_keep_counts_across_pages()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project.ProjectId;
        var branch = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var oldest = await SendAsync(project, "synthetic oldest root");
        await SendAsync(project, "synthetic oldest reply one", oldest);
        await SendAsync(project, "synthetic oldest reply two", oldest);
        for (var index = 0; index < 55; index++)
            await SendAsync(project, $"synthetic newer root {index}");

        var seen = new List<MessageView>();
        string? cursor = null;
        do
        {
            var page = await Queries.GetBranchMessagesAsync(project, branch, cursor, null);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(56, seen.Count);
        Assert.Equal(56, seen.Select(message => message.MessageId).Distinct().Count());
        Assert.All(seen, message => Assert.Null(message.ParentMessageId));
        var oldestView = Assert.Single(seen, message => message.MessageId == oldest);
        Assert.Equal(2, oldestView.ReplyCount);
        Assert.NotNull(oldestView.LastReplyAt);

        // The cursor is bound to the branch, not just to the page position.
        var state = await Queries.GetConversationBranchesAsync(project);
        var other = (await Admin.CreateConversationBranchAsync(project, new CreateConversationBranchCommand
        {
            ExpectedActiveBranchId = state.ActiveBranchId,
            ExpectedBranchRevision = state.BranchRevision,
            CreateOnly = true
        }, fixture.Options())).Data.Branches.Single(row => row.BranchId != branch);
        var firstPage = await Queries.GetBranchMessagesAsync(project, branch, null, null);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Queries.GetBranchMessagesAsync(project, other.BranchId, firstPage.NextCursor, null));
        Assert.Equal(BusinessErrorCodes.BranchConflict, error.Code);
    }

    [Fact]
    public async Task Long_threads_page_without_duplicates_and_keep_the_root_count_with_the_root()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project.ProjectId;
        var branch = (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId;
        var root = await SendAsync(project, "synthetic long thread root");
        for (var index = 0; index < 60; index++)
            await SendAsync(project, $"synthetic long thread reply {index}", root);

        var seen = new List<MessageView>();
        var pages = new List<IReadOnlyList<MessageView>>();
        string? cursor = null;
        do
        {
            var page = await Queries.GetBranchMessagesAsync(project, branch, cursor, root);
            pages.Add(page.Items);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(61, seen.Count);
        Assert.Equal(61, seen.Select(message => message.MessageId).Distinct().Count());
        var rootView = Assert.Single(seen, message => message.MessageId == root);
        Assert.Equal(60, rootView.ReplyCount);
        Assert.Equal(60, seen.Count(message => message.ParentMessageId == root));
        Assert.All(seen.Where(message => message.ParentMessageId is not null), message => Assert.Equal(0, message.ReplyCount));
        Assert.All(seen.Where(message => message.ParentMessageId is not null), message => Assert.Equal(root, message.ThreadId));
        // Each page is chronological; walking NextCursor follows the newest page back to the root.
        Assert.All(pages, page => Assert.Equal(
            page.OrderBy(message => message.CreatedAt).ThenBy(message => message.MessageId).Select(message => message.MessageId),
            page.Select(message => message.MessageId)));
    }

    [Fact]
    public async Task Pending_cards_are_queryable_outside_the_loaded_page_and_answer_state_survives_in_history()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project.ProjectId;
        var card = await fixture.SendCommandAsync<InteractionView>(
            world.Developer.Client,
            project,
            CommandOperations.InteractionsCreate,
            new CreateInteractionCommand
            {
                Kind = InteractionKinds.SingleChoice,
                Title = "synthetic history card",
                Body = "Pick one synthetic path.",
                Options =
                [
                    new InteractionOption { OptionId = "a", Label = "A" },
                    new InteractionOption { OptionId = "b", Label = "B" }
                ],
                NativeRef = "synthetic-history-card",
                ExpiresInSeconds = 600
            });

        for (var index = 0; index < 55; index++)
            await SendAsync(project, $"synthetic message after card {index}");

        // The card is older than the first page; the pending entry must still find it.
        var pending = await Queries.GetInteractionsAsync(project, InteractionStates.Pending, null);
        Assert.Contains(pending.Items, item => item.InteractionId == card.Data.InteractionId);

        var pages = new List<MessageView>();
        string? cursor = null;
        do
        {
            var page = await Queries.GetMessagesAsync(project, cursor, null);
            pages.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);
        var cardMessage = Assert.Single(pages, message => message.MessageId == card.Data.MessageId);
        Assert.NotNull(cardMessage.DesktopInteraction);
        Assert.Equal(card.Data.InteractionId, cardMessage.DesktopInteraction!.InteractionId);
        Assert.Equal(card.Data.MessageId, cardMessage.DesktopInteraction.MessageId);
        Assert.Equal(InteractionStates.Pending, cardMessage.DesktopInteraction.State);

        var answered = await Commands.RespondInteractionAsync(project, new RespondInteractionCommand
        {
            InteractionId = card.Data.InteractionId,
            ExpectedVersion = card.Data.Version,
            OptionIds = ["a"]
        }, fixture.Options());
        Assert.Equal(InteractionStates.Answered, answered.Data.State);

        var stored = await Queries.GetMessageAsync(project, card.Data.MessageId);
        Assert.NotNull(stored.DesktopInteraction);
        Assert.Equal(InteractionStates.Answered, stored.DesktopInteraction!.State);
        var context = await Queries.GetMessageContextAsync(project, card.Data.MessageId, false, null);
        var contextCard = Assert.Single(context.Items, message => message.MessageId == card.Data.MessageId);
        Assert.NotNull(contextCard.DesktopInteraction);
        Assert.Equal(card.Data.InteractionId, contextCard.DesktopInteraction!.InteractionId);
        Assert.Equal(InteractionStates.Answered, contextCard.DesktopInteraction.State);
        var pendingAfter = await Queries.GetInteractionsAsync(project, InteractionStates.Pending, null);
        Assert.DoesNotContain(pendingAfter.Items, item => item.InteractionId == card.Data.InteractionId);
    }

    private async Task<Guid> SendAsync(Guid projectId, string body, Guid? parent = null)
    {
        var result = await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = body,
            ParentMessageId = parent
        }, fixture.Options());
        return result.Data.MessageId;
    }
}
