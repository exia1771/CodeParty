using System.Collections;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace HarnessHub.Server.Tests;

public sealed class ConversationSearchTests(ServerTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServerTestFixture>
{
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private static readonly DateTimeOffset FixedTime = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Global_search_pages_by_viewed_branch_then_project_then_other_listed_chats()
    {
        var world = await fixture.CreateWorldAsync();
        var project = world.Project.ProjectId;
        var other = (await fixture.CreateWorldAsync()).Project.ProjectId;
        var excluded = (await fixture.CreateWorldAsync()).Project.ProjectId;
        var viewed = Guid.NewGuid();
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            session.Add(ConversationBranch.Create(viewed, project, 72, "Viewed", "synthetic", FixedTime));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        const string word = "synthetic-scope";
        var first = await SeedAsync(project, 55, _ => word, branch: viewed);
        var second = await SeedAsync(project, 51, _ => word);
        var last = await SeedAsync(other, 3, _ => word);
        await SeedAsync(excluded, 1, _ => word);
        await SeedAsync(other, 1, _ => "unmatched", first[0]);
        var page = await Queries.SearchGlobalMessagesAsync(project, viewed, [other], word, null);
        Assert.NotNull(page.NextCursor);
        var cursor = page.NextCursor;
        await SeedAsync(other, 1, _ => word);
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchGlobalMessagesAsync(project, null, [other], word, cursor));
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchGlobalMessagesAsync(project, viewed, [excluded], word, cursor));
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchMessagesAsync(project, word, cursor));
        var hits = page.Items.ToList();
        while (page.NextCursor is { } next)
        {
            page = await Queries.SearchGlobalMessagesAsync(project, viewed, [other], word, next);
            hits.AddRange(page.Items);
        }
        Assert.Equal(first.Reverse().Concat(second.Reverse()).Concat(last.Reverse()), hits.Select(hit => hit.MessageId));
        Assert.All(hits.Take(first.Length), hit => Assert.Equal("Viewed", hit.BranchTitle));
        Assert.All(hits.TakeLast(last.Length), hit => Assert.Equal(other, hit.ProjectId));
        Assert.All(hits, hit => Assert.Equal(0, hit.ThreadReplyCount));
        var connector = new ExecutionPrincipal("synthetic", PrincipalKind.Connector, world.Team.TeamId,
            world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, world.Lead.AccessTokenId,
            new HashSet<Guid> { project }, new HashSet<string>());
        using (fixture.GetService<IPrincipalAccessor>().Push(connector))
            await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.SearchGlobalMessagesAsync(project, viewed, [other], word, cursor));
    }

    [Fact]
    public async Task Thread_flags_cover_old_roots_replies_and_all_search_pages_without_cross_project_leaks()
    {
        var world = await fixture.CreateWorldAsync();
        const string marker = "fixed-thread-flag-sample";
        var roots = await SeedAsync(world.Project.ProjectId, 125, index => marker + " root " + index);
        var replies = await SeedAsync(world.Project.ProjectId, 1, _ => marker + " reply", roots[0]);
        await SeedAsync(world.Project.ProjectId, 250, index => index == 0 ? marker + " counted reply" : "fixed unrelated reply body", roots[100]);
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            session.Add(MessageThought.Create(roots[1], world.Project.ProjectId, world.Lead.Agent.AgentId,
                "fixed-thought-without-thread", 1, false, FixedTime));
            session.Add(MessageAttachment.Create(Guid.NewGuid(), roots[1], world.Project.ProjectId, 0, "file", "fixed-file.txt",
                "text/plain", 1, new string('0', 64), "attachments/" + new string('0', 64) + ".txt", null, null, FixedTime));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        var other = await fixture.CreateWorldAsync();
        // The database's parent FK is not composite; exercise projection isolation even with an adversarial legacy row.
        var foreignReplies = await SeedAsync(other.Project.ProjectId, 1, _ => marker + " foreign reply", roots[2]);
        var found = new Dictionary<Guid, MessageSearchHitView>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await Queries.SearchMessagesAsync(world.Project.ProjectId, marker, cursor);
            pages++;
            foreach (var hit in page.Items)
            {
                Assert.True(found.TryAdd(hit.MessageId, hit));
                Assert.Equal(hit.ParentMessageId is not null || hit.MessageId == roots[0] || hit.MessageId == roots[100], hit.HasThread);
                var expectedCount = hit.ThreadId == roots[0] ? 1 : hit.ThreadId == roots[100] ? 250 : 0;
                Assert.Equal(expectedCount, hit.ThreadReplyCount);
                var json = JsonSerializer.SerializeToNode(hit, HarnessJson.Options)!.AsObject();
                Assert.Equal(hit.HasThread, json["has_thread"]!.GetValue<bool>());
                Assert.Equal(expectedCount, json["thread_reply_count"]!.GetValue<int>());
                Assert.Equal(hit.HasThread, JsonSerializer.Deserialize<MessageSearchHitView>(json, HarnessJson.Options)!.HasThread);
                Assert.Equal(expectedCount, JsonSerializer.Deserialize<MessageSearchHitView>(json, HarnessJson.Options)!.ThreadReplyCount);
                // Missing optional count and flag stay compatible with older responses.
                Assert.True(json.Remove("thread_reply_count"));
                Assert.Equal(0, JsonSerializer.Deserialize<MessageSearchHitView>(json, HarnessJson.Options)!.ThreadReplyCount);
                Assert.True(json.Remove("has_thread"));
                Assert.False(JsonSerializer.Deserialize<MessageSearchHitView>(json, HarnessJson.Options)!.HasThread);
            }
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(3, pages);
        Assert.Equal(127, found.Count);
        Assert.True(found[roots[0]].HasThread); // This root lies outside the ordinary latest message page.
        Assert.True(found[roots[100]].HasThread); // Hundreds of replies yield one distinct root flag.
        Assert.True(found[replies[0]].HasThread);
        Assert.Equal(1, found[roots[0]].ThreadReplyCount);
        Assert.Equal(1, found[replies[0]].ThreadReplyCount);
        Assert.Equal(250, found[roots[100]].ThreadReplyCount);
        Assert.Equal(250, Assert.Single(found.Values, hit => hit.ParentMessageId == roots[100]).ThreadReplyCount);
        Assert.False(found[roots[1]].HasThread); // Private thoughts and files are not public replies.
        Assert.Equal(0, found[roots[1]].ThreadReplyCount);
        Assert.False(found[roots[2]].HasThread);
        Assert.Equal(0, found[roots[2]].ThreadReplyCount);
        Assert.DoesNotContain(foreignReplies[0], found.Keys);
    }

    [Fact]
    public async Task All_four_real_creation_paths_have_one_searchable_creation_record()
    {
        var world = await fixture.CreateWorldAsync();
        const string marker = "FIXED-FOUR-CREATION-PATHS";
        await Admin.UpdateProjectAsync(world.Project.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = world.Project.Version, ExecutionApproval = ExecutionApprovalPolicies.Required }, fixture.Options());
        await fixture.GetService<ICommandService>().SendMessageAsync(world.Project.ProjectId,
            new SendMessageCommand { Body = marker, ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var task = await fixture.CreateRootTaskViaProposalAsync(world.Lead, world.Project.ProjectId, world.Lead.Agent.AgentId, marker);
        await fixture.SendCommandAsync<InteractionView>(world.Lead.Client, world.Project.ProjectId, CommandOperations.InteractionsCreate,
            new CreateInteractionCommand { Kind = InteractionKinds.Text, Title = marker, NativeRef = "fixed-search-question", ExpiresInSeconds = 3600 });
        await fixture.InvokeLegacyCommandAsync<ExecutionApprovalView>(world.Lead.Client, world.Project.ProjectId, CommandOperations.ExecutionsRequest,
            new RequestExecutionCommand { TaskId = task.TaskId });
        var hits = (await Queries.SearchMessagesAsync(world.Project.ProjectId, marker, null)).Items;
        Assert.Equal(new[] { "execution_approval", "interaction", "proposal", "text" }, hits.Select(hit => hit.Kind).OrderBy(kind => kind, StringComparer.Ordinal));
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var events = session.QueryNoTracking<EventRecord>().Where(created => created.ProjectId == world.Project.ProjectId && created.Type == "message.created").ToList();
        Assert.Equal(hits.Select(hit => hit.MessageId).OrderBy(id => id), events.Select(created => created.EntityId).OrderBy(id => id));
        Assert.Equal(4, events.Select(created => created.EntityId).Distinct().Count());
    }

    [Fact]
    public async Task Search_uses_creation_order_and_freezes_new_messages_across_same_timestamp_pages()
    {
        var world = await fixture.CreateWorldAsync();
        var ids = await SeedAsync(world.Project.ProjectId, 125, index => "SYNTHETIC keyword " + index);
        var first = await Queries.SearchMessagesAsync(world.Project.ProjectId, "KEYWORD", null);
        Assert.Equal(ids.Reverse().Take(50), first.Items.Select(hit => hit.MessageId));
        Assert.DoesNotContain("KEYWORD", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(first.NextCursor!)));
        // A later persisted message may have an older source timestamp and must still stay outside this search.
        var added = await SeedAsync(world.Project.ProjectId, 1, _ => "keyword new", at: FixedTime.AddDays(-1));
        var all = first.Items.Select(hit => hit.MessageId).ToList();
        var cursor = first.NextCursor;
        while (cursor is not null)
        {
            var page = await Queries.SearchMessagesAsync(world.Project.ProjectId, "KEYWORD", cursor);
            all.AddRange(page.Items.Select(hit => hit.MessageId));
            cursor = page.NextCursor;
        }
        Assert.Equal(ids.Reverse(), all);
        Assert.Equal(125, all.Distinct().Count());
        Assert.DoesNotContain(added[0], all);
        Assert.Equal(added[0], (await Queries.SearchMessagesAsync(world.Project.ProjectId, "keyword", null)).Items[0].MessageId);
    }

    [Fact]
    public async Task Body_matching_is_literal_ascii_only_and_excerpt_does_not_split_emoji()
    {
        var world = await fixture.CreateWorldAsync();
        const string marker = "FAKE-SEARCH-PRIVATE-7b21";
        var ids = await SeedAsync(world.Project.ProjectId, 1, _ => new string('x', 270) + "😀Literal%_\\ ÄONLY ΣONLY 中文😀" + new string('y', 350));
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            session.Add(MessageThought.Create(ids[0], world.Project.ProjectId, world.Lead.Agent.AgentId, marker, 1, false, FixedTime));
            session.Add(MessageAttachment.Create(Guid.NewGuid(), ids[0], world.Project.ProjectId, 0, "file", "fixed-attachment-only-marker.txt",
                "text/plain", 1, new string('0', 64), "attachments/" + new string('0', 64) + ".txt", null, null, FixedTime));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        var hit = Assert.Single((await Queries.SearchMessagesAsync(world.Project.ProjectId, "literal%_\\", null)).Items);
        Assert.InRange(hit.Excerpt.Length, 1, 320);
        Assert.Equal("Literal%_\\", hit.Excerpt.Substring(hit.MatchStart, hit.MatchLength));
        AssertValidUnicode(hit.Excerpt);
        Assert.Single((await Queries.SearchMessagesAsync(world.Project.ProjectId, "Ä", null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(world.Project.ProjectId, "äONLY", null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(world.Project.ProjectId, "σONLY", null)).Items);
        Assert.Single((await Queries.SearchMessagesAsync(world.Project.ProjectId, "中文😀", null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(world.Project.ProjectId, marker, null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(world.Project.ProjectId, "fixed-attachment-only-marker", null)).Items);
        var context = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[0], false, null);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(context));
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(marker, StringComparison.Ordinal) || line.Contains("literal%_\\", StringComparison.Ordinal));
        // A second excerpt starts immediately after an emoji; the 60-unit prefix must move to a scalar boundary.
        var emojiId = (await SeedAsync(world.Project.ProjectId, 1, _ => "😀" + new string('a', 59) + "needle" + new string('b', 400)))[0];
        var emojiHit = Assert.Single((await Queries.SearchMessagesAsync(world.Project.ProjectId, "needle", null)).Items);
        Assert.Equal(emojiId, emojiHit.MessageId);
        AssertValidUnicode(emojiHit.Excerpt);
        Assert.Equal("needle", emojiHit.Excerpt.Substring(emojiHit.MatchStart, emojiHit.MatchLength));
    }

    [Fact]
    public async Task Validation_and_cursor_errors_do_not_echo_source_text()
    {
        var world = await fixture.CreateWorldAsync();
        await SeedAsync(world.Project.ProjectId, 60, _ => "fixed sample");
        foreach (var query in new[] { "", " \t", "bad\0value", "\ud800", "\udc00", new string('x', 201) })
            await ErrorAsync(BusinessErrorCodes.ValidationError, () => Queries.SearchMessagesAsync(world.Project.ProjectId, query, null));
        var cursor = (await Queries.SearchMessagesAsync(world.Project.ProjectId, "sample", null)).NextCursor!;
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchMessagesAsync(world.Project.ProjectId, "fixed", cursor));
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchMessagesAsync(world.Project.ProjectId, "sample", "broken"));
        var other = await fixture.CreateWorldAsync();
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchMessagesAsync(other.Project.ProjectId, "sample", cursor));
        var payload = JsonNode.Parse(Convert.FromBase64String(cursor))!;
        payload["Boundary"] = long.MaxValue;
        var damaged = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString()));
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.SearchMessagesAsync(world.Project.ProjectId, "sample", damaged));
    }

    [Fact]
    public async Task Old_main_and_reply_positions_have_bounded_windows_and_bidirectional_pages()
    {
        var world = await fixture.CreateWorldAsync();
        var ids = await SeedAsync(world.Project.ProjectId, 140, index => "timeline " + index);
        var initial = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[70], false, null);
        Assert.False(initial.IsThread);
        Assert.Null(initial.Root);
        Assert.Equal(ids.Skip(50).Take(41), initial.Items.Select(message => message.MessageId));
        var older = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[70], false, initial.OlderCursor);
        Assert.Equal(ids.Take(50), older.Items.Select(message => message.MessageId));
        Assert.Null(older.OlderCursor);
        var newer = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[70], false, initial.NewerCursor);
        Assert.Equal(ids.Skip(91), newer.Items.Select(message => message.MessageId));
        Assert.Null(newer.NewerCursor);
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.GetMessageContextAsync(world.Project.ProjectId, ids[69], false, initial.OlderCursor));
        await ErrorAsync(BusinessErrorCodes.InvalidCursor, () => Queries.GetMessageContextAsync(world.Project.ProjectId, ids[70], true, initial.OlderCursor));
        var replies = await SeedAsync(world.Project.ProjectId, 140, index => "reply " + index, ids[0]);
        var thread = await Queries.GetMessageContextAsync(world.Project.ProjectId, replies[70], false, null);
        Assert.True(thread.IsThread);
        Assert.Equal(ids[0], thread.Root!.MessageId);
        Assert.Equal(140, thread.Root.ReplyCount);
        Assert.Equal(replies.Skip(50).Take(41), thread.Items.Select(message => message.MessageId));
        Assert.All(thread.Items, message => Assert.Equal(0, message.ReplyCount));
        var added = await SeedAsync(world.Project.ProjectId, 1, _ => "new reply", ids[0]);
        var threadNewer = await Queries.GetMessageContextAsync(world.Project.ProjectId, replies[70], false, thread.NewerCursor);
        Assert.Equal(replies.Skip(91), threadNewer.Items.Select(message => message.MessageId));
        Assert.DoesNotContain(threadNewer.Items, message => message.MessageId == added[0]);
        var openedRoot = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[0], true, null);
        Assert.Equal(replies.Skip(91).Append(added[0]), openedRoot.Items.Select(message => message.MessageId));
        Assert.Equal(50, openedRoot.Items.Count);
        var emptyThread = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[1], true, null);
        Assert.Empty(emptyThread.Items);
        Assert.Equal(ids[1], emptyThread.Root!.MessageId);
        Assert.Null(emptyThread.OlderCursor);
        Assert.Null(emptyThread.NewerCursor);
        var replyHit = Assert.Single((await Queries.SearchMessagesAsync(world.Project.ProjectId, "reply 70", null)).Items);
        Assert.Equal(ids[0], replyHit.ThreadId);
    }

    [Fact]
    public async Task Every_page_rechecks_project_membership_archive_and_target_visibility()
    {
        var world = await fixture.CreateWorldAsync();
        var ids = await SeedAsync(world.Project.ProjectId, 60, _ => "allowed body");
        var cursor = (await Queries.SearchMessagesAsync(world.Project.ProjectId, "allowed", null)).NextCursor;
        var context = await Queries.GetMessageContextAsync(world.Project.ProjectId, ids[30], false, null);
        var principal = new ExecutionPrincipal("fixed-test-connector", PrincipalKind.Connector, world.Team.TeamId,
            world.Lead.Agent.AgentId, world.Lead.Connector.ConnectorId, world.Lead.AccessTokenId,
            new HashSet<Guid>(), new HashSet<string>());
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.SearchMessagesAsync(world.Project.ProjectId, "allowed", cursor));
            await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(world.Project.ProjectId, ids[30], false, context.OlderCursor));
        }
        await Admin.RemoveProjectMemberAsync(world.Project.ProjectId, world.Lead.Agent.AgentId, fixture.Options());
        using (fixture.GetService<IPrincipalAccessor>().Push(principal with { AllowedProjectIds = new HashSet<Guid> { world.Project.ProjectId } }))
            await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.SearchMessagesAsync(world.Project.ProjectId, "allowed", cursor));
        var other = await fixture.CreateWorldAsync();
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(other.Project.ProjectId, ids[0], false, null));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(world.Project.ProjectId, Guid.NewGuid(), false, null));
        var direct = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId, new OpenDirectConversationCommand(), fixture.Options())).Data;
        var directIds = await SeedAsync(direct.ProjectId, 1, _ => "fixed-direct-only-marker");
        Assert.Single((await Queries.SearchMessagesAsync(direct.ProjectId, "fixed-direct-only-marker", null)).Items);
        Assert.Empty((await Queries.SearchMessagesAsync(world.Project.ProjectId, "fixed-direct-only-marker", null)).Items);
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(world.Project.ProjectId, directIds[0], false, null));
        // Membership removal increments the project version; use its current snapshot for archiving.
        var project = (await Queries.GetSnapshotAsync(world.Project.ProjectId)).Project;
        await Admin.ArchiveProjectAsync(project.ProjectId, new ArchiveProjectCommand { ExpectedVersion = project.Version }, fixture.Options());
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.SearchMessagesAsync(project.ProjectId, "allowed", cursor));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Queries.GetMessageContextAsync(project.ProjectId, ids[30], false, context.OlderCursor));
    }

    [Fact]
    public async Task Cancellation_during_a_sql_read_stops_following_reads()
    {
        var world = await fixture.CreateWorldAsync();
        var ids = await SeedAsync(world.Project.ProjectId, 60, _ => "cancel fixed body");
        foreach (var search in new[] { true, false })
        {
            using var cancellation = new CancellationTokenSource();
            var audit = new QueryAuditFactory(fixture.GetService<IDataSessionFactory>()) { AfterCreationRead = cancellation.Cancel };
            var queries = new QueryService(audit, fixture.GetService<IPrincipalAccessor>(), fixture.GetService<HarnessHubServerOptions>(), fixture.Clock);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                if (search) await queries.SearchMessagesAsync(world.Project.ProjectId, "cancel", null, cancellation.Token);
                else await queries.GetMessageContextAsync(world.Project.ProjectId, ids[30], false, null, cancellation.Token);
            });
            Assert.Single(audit.Materializations);
        }
    }

    [Fact]
    public async Task Ten_thousand_message_probe_reports_latency_and_actual_bounded_sql_materialization()
    {
        var world = await fixture.CreateWorldAsync();
        var ids = await SeedAsync(world.Project.ProjectId, 10_000, index => "SYNTHETIC-PROBE common " + index + new string('x', 128));
        var audit = new QueryAuditFactory(fixture.GetService<IDataSessionFactory>());
        var queries = new QueryService(audit, fixture.GetService<IPrincipalAccessor>(), fixture.GetService<HarnessHubServerOptions>(), fixture.Clock);
        var stopwatch = Stopwatch.StartNew();
        var first = await queries.SearchMessagesAsync(world.Project.ProjectId, "common", null);
        output.WriteLine("10,000 messages: common first page {0:F1} ms, {1} hits", stopwatch.Elapsed.TotalMilliseconds, first.Items.Count);
        stopwatch.Restart();
        var none = await queries.SearchMessagesAsync(world.Project.ProjectId, "absent-fixed-probe", null);
        output.WriteLine("10,000 messages: no match {0:F1} ms, {1} hits", stopwatch.Elapsed.TotalMilliseconds, none.Items.Count);
        stopwatch.Restart();
        var old = await queries.GetMessageContextAsync(world.Project.ProjectId, ids[20], false, null);
        output.WriteLine("10,000 messages: old target context {0:F1} ms, {1} messages", stopwatch.Elapsed.TotalMilliseconds, old.Items.Count);
        Assert.Equal(50, first.Items.Count);
        Assert.Empty(none.Items);
        Assert.Equal(41, old.Items.Count);
        Assert.NotEmpty(audit.Materializations);
        Assert.All(audit.Materializations, entry =>
        {
            Assert.True(entry.HasLimit, "Creation-row reads must contain SQL LIMIT.");
            Assert.InRange(entry.Rows, 0, 51);
        });
        output.WriteLine("SQL creation-row materializations: {0}; maximum rows {1}; each used LIMIT. Substring scan, no FTS.",
            audit.Materializations.Count, audit.Materializations.Max(entry => entry.Rows));
    }

    private async Task<Guid[]> SeedAsync(Guid projectId, int count, Func<int, string> body, Guid? root = null, DateTimeOffset? at = null, Guid? branch = null)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        var ids = new Guid[count];
        var events = new List<EventRecord>(count);
        for (var index = 0; index < count; index++)
        {
            ids[index] = Guid.NewGuid();
            var message = Message.Create(ids[index], projectId, "fixed-synthetic-user", null, root, root, null,
                body(index), [], "synthetic-" + ids[index].ToString("N"), at ?? FixedTime);
            if (branch is { } id) message.PlaceInBranch(id);
            session.Add(message);
            var created = EventRecord.Create(Guid.NewGuid(), projectId, "message.created", ids[index], null, "{}", null, at ?? FixedTime);
            events.Add(created);
            session.Add(created);
        }
        await session.SaveChangesAsync(CancellationToken.None);
        await session.CommitAsync(CancellationToken.None);
        return events.OrderBy(created => created.Seq).Select(created => created.EntityId).ToArray();
    }

    private static async Task ErrorAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(code, error.Code);
    }

    private static void AssertValidUnicode(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            Assert.True(char.IsHighSurrogate(text[index]));
            Assert.True(index + 1 < text.Length && char.IsLowSurrogate(text[++index]));
        }
    }

    // Observe the real EF/SQLite query at enumeration, without recording SQL parameters or source text.
    private sealed class QueryAuditFactory(IDataSessionFactory inner) : IDataSessionFactory
    {
        public List<(bool HasLimit, int Rows)> Materializations { get; } = [];
        public Action? AfterCreationRead { get; init; }
        public async Task<IDataSession> BeginReadAsync(CancellationToken cancellationToken) => new AuditSession(await inner.BeginReadAsync(cancellationToken), this);
        public Task<IDataSession> BeginWriteAsync(CancellationToken cancellationToken) => inner.BeginWriteAsync(cancellationToken);
        private sealed class AuditSession(IDataSession session, QueryAuditFactory audit) : IDataSession
        {
            public IQueryable<T> Query<T>() where T : class => new AuditQuery<T>(session.Query<T>(), audit);
            public IQueryable<T> QueryNoTracking<T>() where T : class => new AuditQuery<T>(session.QueryNoTracking<T>(), audit);
            public void Add<T>(T entity) where T : class => session.Add(entity);
            public void Remove<T>(T entity) where T : class => session.Remove(entity);
            public Task SaveChangesAsync(CancellationToken cancellationToken) => session.SaveChangesAsync(cancellationToken);
            public Task CommitAsync(CancellationToken cancellationToken) => session.CommitAsync(cancellationToken);
            public ValueTask DisposeAsync() => session.DisposeAsync();
        }
        private sealed class AuditQuery<T>(IQueryable<T> query, QueryAuditFactory audit) : IOrderedQueryable<T>
        {
            public Type ElementType => typeof(T);
            public Expression Expression => query.Expression;
            public IQueryProvider Provider => new AuditProvider(query.Provider, audit);
            public IEnumerator<T> GetEnumerator()
            {
                var rows = query.ToList();
                if (typeof(T).Name == "CreationRow")
                {
                    audit.Materializations.Add((query.ToQueryString().Contains("LIMIT", StringComparison.Ordinal), rows.Count));
                    audit.AfterCreationRead?.Invoke();
                }
                return rows.GetEnumerator();
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
        private sealed class AuditProvider(IQueryProvider provider, QueryAuditFactory audit) : IQueryProvider
        {
            public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new AuditQuery<TElement>(provider.CreateQuery<TElement>(expression), audit);
            public IQueryable CreateQuery(Expression expression) => throw new NotSupportedException();
            public TResult Execute<TResult>(Expression expression) => provider.Execute<TResult>(expression);
            public object? Execute(Expression expression) => provider.Execute(expression);
        }
    }
}
