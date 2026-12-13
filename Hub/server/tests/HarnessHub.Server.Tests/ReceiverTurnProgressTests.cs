using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverTurnProgressTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Steering_keeps_display_root_after_completion_without_rewriting_delivery_or_old_desktop_responses()
    {
        var route = await RouteAsync(branchSessions: true);
        var project = route.ProjectId;
        var branch = route.Binding.BranchId!.Value;
        var original = Assert.Single((await Admin.GetChatActivitySnapshotsAsync(project, branch, new())).Items);
        Assert.Null(original.DisplayAnchor);
        Assert.Null(original.DisplayAnchors);
        Assert.NotNull(original.Attribution.AnchorMessageId);

        async Task<ReceiverSteeredInput> Steer(Guid branchId)
        {
            var sent = await Commands.SendMessageAsync(project, new SendMessageCommand
            {
                Body = "Additional input", BranchId = branchId, SteerActiveTurn = true,
                ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [route.World.Developer.Agent.AgentId]
            }, fixture.Options());
            await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            var source = session.QueryNoTracking<EventRecord>().Single(item =>
                item.EntityId == sent.Data.MessageId && item.Type == "message.created");
            return new ReceiverSteeredInput
            {
                EventId = source.EventId, MessageId = sent.Data.MessageId,
                ReceivedAt = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Clock.UtcNow.ToUnixTimeMilliseconds())
            };
        }

        var input = await Steer(branch);
        using (var accepted = await PostReportAsync(route, route.Turn, steered: input))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var delayed = (await Steer(branch)) with { ReceivedAt = input.ReceivedAt.AddSeconds(1) };
        var latest = (await Steer(branch)) with { ReceivedAt = input.ReceivedAt.AddSeconds(2) };
        foreach (var receipt in new[] { latest, delayed, input, latest })
        {
            using var accepted = await PostReportAsync(route, route.Turn, steered: receipt);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        using (var done = await PostReportAsync(route, null, ReceiverActivities.Idle, inFlight: 0))
            Assert.Equal(HttpStatusCode.OK, done.StatusCode);

        var query = new ChatActivitySnapshotQuery { IncludeHistory = false, Turns = [new(route.MembershipId, route.Turn.ActionId)] };
        using var desktop = fixture.App.GetTestClient();
        await using var remote = RemoteFactory(desktop);
        var cold = Assert.Single((await remote.Create<IAdminService>().GetChatActivitySnapshotsAsync(project, branch, new())).Items);
        Assert.Equal(original.Attribution, cold.Attribution);
        Assert.Equal(original.Sequence, cold.Sequence);
        var expected = new[] { input, delayed, latest }.Select(receipt =>
            new ChatActivityDisplayAnchor(receipt.MessageId, receipt.ReceivedAt)).ToArray();
        Assert.Equal(expected[^1], cold.DisplayAnchor);
        Assert.Equal(expected, cold.DisplayAnchors);
        Assert.Equal(expected, Assert.Single((await Admin.GetChatActivitySnapshotsAsync(project, branch, query)).Items).DisplayAnchors);

        using var legacyCall = RpcRequest("admin", nameof(IAdminService.GetChatActivitySnapshotsAsync), project, branch, query);
        legacyCall.Headers.Add(DesktopProtocol.ChatActivitySnapshotContextHeader, DesktopProtocol.Version);
        var old = await ReadDesktopJsonAsync(desktop, legacyCall);
        Assert.False(old.GetProperty("items")[0].TryGetProperty("display_anchor", out _));
        Assert.False(old.GetProperty("items")[0].TryGetProperty("display_anchors", out _));
        Assert.Null(Assert.Single(old.Deserialize<ChatActivitySnapshotPage>(HarnessJson.Options)!.Items).DisplayAnchor);

        using var singleCall = RpcRequest("admin", nameof(IAdminService.GetChatActivitySnapshotsAsync), project, branch, query);
        singleCall.Headers.Add(DesktopProtocol.ChatDisplayAnchorHeader, DesktopProtocol.Version);
        var single = await ReadDesktopJsonAsync(desktop, singleCall);
        Assert.False(single.GetProperty("items")[0].TryGetProperty("display_anchors", out _));
        var previousVersion = Assert.Single(single.Deserialize<ChatActivitySnapshotPage>(HarnessJson.Options)!.Items);
        Assert.Equal(cold.DisplayAnchor, previousVersion.DisplayAnchor);
        Assert.Null(previousVersion.DisplayAnchors);

        var next = route.Turn with { ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow,
            ActionId = await SendInputAsync(route, "Next turn", null) };
        using (var repeated = await PostReportAsync(route, next, steered: input))
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var after = (await Admin.GetChatActivitySnapshotsAsync(project, branch, new())).Items;
        Assert.Null(Assert.Single(after, item => item.Attribution.ActionId == next.ActionId).DisplayAnchor);
        Assert.Equal(cold.DisplayAnchor, Assert.Single(after, item => item.Attribution.ActionId == route.Turn.ActionId).DisplayAnchor);
        var firstPage = await Admin.GetChatActivitySnapshotsAsync(project, branch, new() { Limit = 1 });
        Assert.True(firstPage.HasMore);
        Assert.Null(Assert.Single(firstPage.Items).DisplayAnchors);
        var priorPage = await Admin.GetChatActivitySnapshotsAsync(project, branch,
            new() { Limit = 1, BeforeSequence = firstPage.NextSequence });
        Assert.Equal(expected, Assert.Single(priorPage.Items).DisplayAnchors);

        var other = await CreateNonBaseBranchAsync(project, "Independent");
        var otherAction = await SendInputAsync(route, "Branch turn", other);
        var otherTurn = new ReceiverActiveTurn { ActionId = otherAction, ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        var otherRow = await FindBranchRowAsync(project, route.MembershipId, other);
        var otherInput = await Steer(other);
        using (var accepted = await PostReportAsync(route, next,
            branches: [BranchElement(otherRow!, otherTurn) with { SteeredInput = otherInput }]))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var otherSnapshot = Assert.Single((await Admin.GetChatActivitySnapshotsAsync(project, other, new())).Items);
        Assert.Equal(otherInput.MessageId, otherSnapshot.DisplayAnchor?.MessageId);
        Assert.Equal(otherSnapshot.DisplayAnchor, Assert.Single(otherSnapshot.DisplayAnchors!));
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, other, query)).Items);
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, branch,
            query with { Turns = [new(Guid.NewGuid(), route.Turn.ActionId)] })).Items);
        await Admin.ClearConversationBranchHistoryAsync(project, branch, fixture.Options());
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(project, branch, query)).Items);
    }

    [Fact]
    public async Task Legacy_and_opted_in_readers_omit_or_project_native_progress_at_across_meta_top_branch_nested_and_sse()
    {
        var route = await RouteAsync(branchSessions: true);
        var branchId = await CreateNonBaseBranchAsync(route.ProjectId, "Progress branch");
        var branchSource = await SendInputAsync(route, "Branch prompt", branchId);
        var branchRow = await FindBranchRowAsync(route.ProjectId, route.MembershipId, branchId);
        Assert.NotNull(branchRow);

        var t0 = fixture.Clock.UtcNow;
        var tBaseProgress = t0.AddSeconds(-4);
        var tBranchProgress = t0.AddSeconds(-2);
        route.Turn = route.Turn with { NativeProgressAt = tBaseProgress };
        var branchTurn = new ReceiverActiveTurn
        {
            ExecutionId = Guid.NewGuid(),
            ActionId = branchSource,
            StartedAt = t0.AddSeconds(-3),
            NativeProgressAt = tBranchProgress
        };
        using (var reportResponse = await PostReportAsync(route, route.Turn, branches:
        [
            new ReceiverBranchSessionReport
            {
                BranchId = branchId,
                Generation = branchRow.SessionGeneration,
                RequestId = branchRow.SessionRequestId,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = branchTurn.StartedAt,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                ActiveTurn = branchTurn,
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = branchRow.SessionGeneration,
                    RequestId = branchRow.SessionRequestId,
                    State = "ready",
                    ActualPath = route.Workspace ?? fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows"
                }
            }
        ]))
        {
            Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
        }

        // 1. /api/v1/meta & /api/v1 HTTP reads: omitted without opt-in header, included with opt-in header.
        using (var legacyMetaDoc = await fixture.GetJsonAsync(route.World.Developer.Client, "/api/v1/meta"))
        {
            Assert.False(legacyMetaDoc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_turn_progress", out _));
        }
        using (var optedMetaRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            optedMetaRequest.Headers.Add(DesktopProtocol.ReceiverTurnProgressHeader, DesktopProtocol.Version);
            using var metaResponse = await route.World.Developer.Client.SendAsync(optedMetaRequest);
            metaResponse.EnsureSuccessStatusCode();
            using var metaDoc = JsonDocument.Parse(await metaResponse.Content.ReadAsStringAsync());
            Assert.True(metaDoc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_turn_progress").GetBoolean());
        }

        // Owning connector without opt-in header gets top-level ActiveTurn without native_progress_at (strict legacy DTO safe).
        using (var legacyHttpMembers = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.ProjectId}/members"))
        {
            var receiverJson = legacyHttpMembers.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
                .Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId)
                .GetProperty("receiver");
            var turnJson = receiverJson.GetProperty("active_turn");
            Assert.False(turnJson.TryGetProperty("native_progress_at", out _));
            var legacyTurn = turnJson.Deserialize<LegacyActiveTurn>(HarnessJson.Options)!;
            Assert.Equal(route.Turn.ExecutionId, legacyTurn.ExecutionId);
        }
        using (var optedHttpMembersReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{route.ProjectId}/members"))
        {
            optedHttpMembersReq.Headers.Add(DesktopProtocol.ReceiverTurnProgressHeader, DesktopProtocol.Version);
            using var resp = await route.World.Developer.Client.SendAsync(optedHttpMembersReq);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var turn = doc.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
                .Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId)
                .GetProperty("receiver").GetProperty("active_turn");
            Assert.True(turn.TryGetProperty("native_progress_at", out var ts));
            Assert.Equal(tBaseProgress, ts.GetDateTimeOffset());
        }

        // Non-owning connector sees only redacted { status, session, activity } regardless of header.
        using (var peerReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{route.ProjectId}/members"))
        {
            peerReq.Headers.Add(DesktopProtocol.ReceiverTurnProgressHeader, DesktopProtocol.Version);
            using var resp = await route.World.Lead.Client.SendAsync(peerReq);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var peerReceiver = doc.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
                .Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId)
                .GetProperty("receiver");
            Assert.Equal(JsonValueKind.Null, peerReceiver.GetProperty("active_turn").ValueKind);
        }

        // 2. Desktop connection/RPC without opt-in header omits across top-level, branch_sessions, and nested responses.
        using var desktop = fixture.App.GetTestClient();
        await using var remote = RemoteFactory(desktop);
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverTurnProgress);
        var optSnapshot = await remote.Create<IQueryService>().GetSnapshotAsync(route.ProjectId);
        Assert.Equal(tBaseProgress, optSnapshot.Members.Single(m => m.MembershipId == route.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);
        Assert.Equal(tBaseProgress, optSnapshot.ActiveReceiverTurns.Single().ActiveTurn.NativeProgressAt);
        var optBranches = await remote.Create<IAdminService>().GetBranchSessionsAsync(route.ProjectId);
        Assert.Equal(tBranchProgress, optBranches.Items.Single(item => item.BranchId == branchId).ActiveTurn!.NativeProgressAt);

        var legacyProbe = await ReadDesktopJsonAsync(desktop, DesktopRequest(HttpMethod.Get, "/connection"));
        Assert.False(legacyProbe.GetProperty("meta").GetProperty("entries").TryGetProperty("receiver_turn_progress", out _));
        var legacyRpcMeta = await ReadDesktopJsonAsync(desktop, RpcRequest("meta", nameof(IMetaQuery.GetMeta)));
        Assert.False(legacyRpcMeta.GetProperty("entries").TryGetProperty("receiver_turn_progress", out _));

        var legacyRpcMembers = await ReadDesktopJsonAsync(desktop, RpcRequest("queries", nameof(IQueryService.GetMembersAsync), route.ProjectId));
        var legacyMemberTurn = legacyRpcMembers.GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId)
            .GetProperty("receiver").GetProperty("active_turn");
        Assert.False(legacyMemberTurn.TryGetProperty("native_progress_at", out _));

        var legacyRpcSnapshot = await ReadDesktopJsonAsync(desktop, RpcRequest("queries", nameof(IQueryService.GetSnapshotAsync), route.ProjectId));
        var legacySnapshotMemberTurn = legacyRpcSnapshot.GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId)
            .GetProperty("receiver").GetProperty("active_turn");
        var legacySnapshotTargetTurn = legacyRpcSnapshot.GetProperty("active_receiver_turns").EnumerateArray().Single().GetProperty("active_turn");
        Assert.False(legacySnapshotMemberTurn.TryGetProperty("native_progress_at", out _));
        Assert.False(legacySnapshotTargetTurn.TryGetProperty("native_progress_at", out _));

        var legacyRpcBranches = await ReadDesktopJsonAsync(desktop, RpcRequest("admin", nameof(IAdminService.GetBranchSessionsAsync), route.ProjectId));
        foreach (var item in legacyRpcBranches.GetProperty("items").EnumerateArray())
        {
            if (item.TryGetProperty("active_turn", out var turnProp) && turnProp.ValueKind == JsonValueKind.Object)
            {
                Assert.False(turnProp.TryGetProperty("native_progress_at", out _));
            }
        }

        // 3. Receiver -> old Hub strict JSON check: when meta lacks receiver_turn_progress, omitting NativeProgressAt deserializes cleanly under strict schema.
        var omittedJson = JsonSerializer.Serialize(route.Turn with { NativeProgressAt = null }, HarnessJson.Options);
        Assert.DoesNotContain("native_progress_at", omittedJson, StringComparison.Ordinal);
        var strictLegacyTurn = JsonSerializer.Deserialize<LegacyActiveTurn>(omittedJson, HarnessJson.Options)!;
        Assert.Equal(route.Turn.ExecutionId, strictLegacyTurn.ExecutionId);

        // 4. Persisted receiver.reported event payload (SSE stream payload source) never contains active_turn / native_progress_at.
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var reportedEvents = read.QueryNoTracking<EventRecord>()
            .Where(evt => evt.ProjectId == route.ProjectId && evt.Type == "receiver.reported")
            .OrderByDescending(evt => evt.Seq)
            .ToList();
        Assert.NotEmpty(reportedEvents);
        foreach (var evt in reportedEvents)
        {
            Assert.DoesNotContain("active_turn", evt.PayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain("native_progress_at", evt.PayloadJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Same_turn_preserves_first_e5_timestamp_emits_once_and_clears_on_turn_or_generation_change_while_legacy_rows_stay_null()
    {
        var route = await RouteAsync(branchSessions: true);
        var branchId = await CreateNonBaseBranchAsync(route.ProjectId, "E5 monotonic branch");
        var branchAction1 = await SendInputAsync(route, "Branch prompt 1", branchId);
        var branchRow = await FindBranchRowAsync(route.ProjectId, route.MembershipId, branchId);
        Assert.NotNull(branchRow);

        // Pre-E5 report: active_turn with NativeProgressAt == null.
        var branchTurn1 = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = branchAction1, StartedAt = fixture.Clock.UtcNow, NativeProgressAt = null };
        using (var preE5 = await PostReportAsync(route, route.Turn with { NativeProgressAt = null }, branches: [BranchElement(branchRow, branchTurn1)]))
        {
            Assert.Equal(HttpStatusCode.OK, preE5.StatusCode);
        }
        var countAfterPreE5 = await CountReportedEventsAsync(route.ProjectId);

        // First E5 on base + branch: emits ONE visibleChange SSE; subsequent frames on same turn with later/earlier/null timestamp keep T1 and emit ZERO extra SSE.
        var t1 = fixture.Clock.UtcNow.AddSeconds(-3);
        var tb1 = fixture.Clock.UtcNow.AddSeconds(-2);
        using (var firstE5 = await PostReportAsync(route, route.Turn with { NativeProgressAt = t1 }, branches: [BranchElement(branchRow, branchTurn1 with { NativeProgressAt = tb1 })]))
        {
            Assert.Equal(HttpStatusCode.OK, firstE5.StatusCode);
        }
        var countAfterFirstE5 = await CountReportedEventsAsync(route.ProjectId);
        Assert.Equal(countAfterPreE5 + 1, countAfterFirstE5);

        using (var laterFrame = await PostReportAsync(route, route.Turn with { NativeProgressAt = t1.AddSeconds(1) }, branches: [BranchElement(branchRow, branchTurn1 with { NativeProgressAt = tb1.AddSeconds(1) })]))
        {
            Assert.Equal(HttpStatusCode.OK, laterFrame.StatusCode);
        }
        using (var olderOrNullFrame = await PostReportAsync(route, route.Turn with { NativeProgressAt = null }, branches: [BranchElement(branchRow, branchTurn1 with { NativeProgressAt = t1.AddSeconds(-10) })]))
        {
            Assert.Equal(HttpStatusCode.OK, olderOrNullFrame.StatusCode);
        }
        Assert.Equal(countAfterFirstE5, await CountReportedEventsAsync(route.ProjectId));

        var persistedBase = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(m => m.MembershipId == route.MembershipId).Receiver!.ActiveTurn!;
        Assert.Equal(t1, persistedBase.NativeProgressAt);
        var persistedBranch = (await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.BranchId == branchId).ActiveTurn!;
        Assert.Equal(tb1, persistedBranch.NativeProgressAt);

        // Replacing ExecutionId / ActionId clears old NativeProgressAt completely.
        var nextBaseAction = await SendInputAsync(route, "Base prompt 2", null);
        var nextBaseTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = nextBaseAction, StartedAt = fixture.Clock.UtcNow, NativeProgressAt = null };
        var nextBranchTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = branchAction1, StartedAt = fixture.Clock.UtcNow, NativeProgressAt = null };
        using (var replacement = await PostReportAsync(route, nextBaseTurn, branches: [BranchElement(branchRow, nextBranchTurn)]))
        {
            Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        }
        Assert.Null((await Queries.GetMembersAsync(route.ProjectId)).Members.Single(m => m.MembershipId == route.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);
        Assert.Null((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.BranchId == branchId).ActiveTurn!.NativeProgressAt);

        // Invalid NativeProgressAt rejected; active_turn on queued/in_flight==0 still rejected.
        using (var futureInvalid = await PostReportAsync(route, nextBaseTurn with { NativeProgressAt = fixture.Clock.UtcNow.AddMinutes(10) }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, futureInvalid.StatusCode);
        }
        using (var queuedInvalid = await PostReportAsync(route, nextBaseTurn, activity: ReceiverActivities.Queued, inFlight: 0, queued: 1))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, queuedInvalid.StatusCode);
        }

        // Legacy persisted StateJson / BranchSession.ReportJson without "native_progress_at" cleanly deserializes with null.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var r = write.Query<ReceiverReport>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId);
            var legacyState = JsonSerializer.SerializeToElement(
                new ReceiverReportCommand
                {
                    MembershipId = route.MembershipId,
                    InstallationId = Guid.Empty,
                    ReceiverInstanceId = Guid.Empty,
                    InstanceStartedAt = default,
                    Seq = 0,
                    TtlSeconds = 0,
                    Receiver = new ReceiverIdentity { Implementation = "legacy", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                    Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActivitySince = fixture.Clock.UtcNow,
                    WaitingInteractionIds = [],
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    ActiveTurn = new ReceiverActiveTurn { ExecutionId = nextBaseTurn.ExecutionId, ActionId = nextBaseTurn.ActionId, StartedAt = nextBaseTurn.StartedAt, NativeProgressAt = null }
                }, HarnessJson.Options);
            r.Update(r.ConnectorId, r.InstallationId, r.ReceiverInstanceId, r.InstanceStartedAt, r.Seq, ReceiverSessionStates.Ready, ReceiverActivities.Responding, legacyState.GetRawText(), r.ExpiresAt, fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var fromLegacyRow = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(m => m.MembershipId == route.MembershipId).Receiver!.ActiveTurn!;
        Assert.Equal(nextBaseTurn.ExecutionId, fromLegacyRow.ExecutionId);
        Assert.Null(fromLegacyRow.NativeProgressAt);
    }

    [Fact]
    public async Task Stop_resume_and_steer_work_identically_before_and_after_native_progress_at_is_set()
    {
        var route = await RouteAsync(branchSessions: false);

        // Stop & resume works cleanly when NativeProgressAt is set on the active turn.
        var t0 = fixture.Clock.UtcNow;
        var e5At = t0.AddSeconds(1);
        route.Turn = route.Turn with { NativeProgressAt = e5At };
        using (var resp = await PostReportAsync(route, route.Turn))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, new RequestReceiverTurnStopCommand
        {
            MembershipId = route.MembershipId,
            ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
            ExpectedReceiverInstanceId = route.InstanceId,
            ExpectedGeneration = route.Binding.Generation,
            ExpectedExecutionId = route.Turn.ExecutionId,
            ExpectedActionId = route.Turn.ActionId
        }, fixture.Options())).Data;
        Assert.Equal("requested", stop.State);

        var syncCmd = new ReceiverTurnControlSyncCommand
        {
            MembershipId = route.MembershipId,
            ReceiverInstanceId = route.InstanceId,
            Generation = route.Binding.Generation,
            ExecutionId = route.Turn.ExecutionId,
            ActionId = route.Turn.ActionId,
            Receipt = new ReceiverTurnStopReceipt
            {
                RequestId = stop.RequestId,
                ExecutionId = stop.ExecutionId,
                ActionId = stop.ActionId,
                State = "interrupted"
            }
        };
        using var syncResp = await route.World.Developer.Client.PostAsync(
            $"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync",
            new StringContent(JsonSerializer.Serialize(syncCmd, HarnessJson.Options), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);

        using (var idleResp = await PostReportAsync(route, null, activity: ReceiverActivities.Idle, inFlight: 0))
            Assert.Equal(HttpStatusCode.OK, idleResp.StatusCode);
        var stoppedView = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(m => m.MembershipId == route.MembershipId).Receiver!;
        Assert.Null(stoppedView.ActiveTurn);
        Assert.True(stoppedView.TurnStop!.CanResume);

        var resumed = await Admin.ResumeReceiverTurnAsync(route.ProjectId, new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options());
        Assert.NotEqual(Guid.Empty, resumed.Data.MessageId);

        // Steering during an active turn works identically with NativeProgressAt set.
        var resumedAction = await SendInputAsync(route, "Turn 2 prompt", null);
        route.Turn = new ReceiverActiveTurn
        {
            ExecutionId = Guid.NewGuid(),
            ActionId = resumedAction,
            StartedAt = fixture.Clock.UtcNow,
            NativeProgressAt = fixture.Clock.UtcNow.AddSeconds(1)
        };
        using (var turn2 = await PostReportAsync(route, route.Turn))
            Assert.Equal(HttpStatusCode.OK, turn2.StatusCode);

        var steerSend = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
        {
            Body = "Steer note",
            Mentions = [route.World.Developer.Agent.AgentId],
            ClientMessageId = Guid.NewGuid().ToString("N"),
            SteerActiveTurn = true
        }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var steerEvent = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == steerSend.Data.MessageId && item.Type == "message.created");

        using (var steeredResp = await PostReportAsync(route, route.Turn, steered: new ReceiverSteeredInput
        {
            EventId = steerEvent.EventId,
            MessageId = steerSend.Data.MessageId,
            ReceivedAt = fixture.Clock.UtcNow
        }))
        {
            Assert.Equal(HttpStatusCode.OK, steeredResp.StatusCode);
        }

        var memberView = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(m => m.MembershipId == route.MembershipId).Receiver!;
        Assert.Equal(route.Turn.NativeProgressAt, memberView.ActiveTurn!.NativeProgressAt);
        Assert.Equal(steerSend.Data.MessageId, memberView.SteeredInput!.MessageId);
    }

    [Fact]
    public async Task Generation_instance_change_clears_progress_and_task_conversation_count_stays_invariant()
    {
        var route = await RouteAsync(branchSessions: false);

        // Task conversation execution count stays invariant across null and E5 NativeProgressAt.
        var proposal = await fixture.InvokeLegacyCommandAsync<HarnessHub.Contracts.Collaboration.ProposalView>(
            route.World.Lead.Client,
            route.ProjectId,
            CommandOperations.ProposalsCreate,
            new HarnessHub.Contracts.Collaboration.CreateProposalCommand
            {
                Title = "Progress task scope",
                Description = "Verify CountActiveTaskConversations invariance",
                Acceptance = ["Done"],
                SuggestedExecutorAgentId = route.World.Developer.Agent.AgentId
            });
        var taskWorkspace = Path.Combine(fixture.DataDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(taskWorkspace);
        var confirmed = await Commands.DecideProposalAsync(route.ProjectId, new HarnessHub.Contracts.Collaboration.DecideProposalCommand
        {
            ProposalId = proposal.Data.ProposalId,
            ExpectedVersion = proposal.Data.Version,
            Decision = "confirm",
            WorkspacePath = taskWorkspace
        }, fixture.Options());
        var scopeId = confirmed.Data.ConversationProjectId!.Value;
        var scopeMember = Assert.Single((await Queries.GetMembersAsync(scopeId)).Members);
        var scopeRoute = new RouteState
        {
            World = route.World,
            ProjectId = scopeId,
            MembershipId = scopeMember.MembershipId,
            Binding = scopeMember.Workspace!,
            BranchSessions = false,
            InstallationId = route.InstallationId,
            InstanceId = route.InstanceId,
            StartedAt = route.StartedAt,
            Workspace = taskWorkspace,
            Counter = route.Counter,
            Turn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "e" + Guid.NewGuid().ToString("N"),
                StartedAt = fixture.Clock.UtcNow,
                NativeProgressAt = null
            }
        };
        scopeRoute.Turn = scopeRoute.Turn with { ActionId = await SendInputAsync(scopeRoute, "Task prompt", null) };
        using (var preE5Task = await PostReportAsync(scopeRoute, scopeRoute.Turn with { NativeProgressAt = null }))
            Assert.Equal(HttpStatusCode.OK, preE5Task.StatusCode);
        Assert.Equal(1, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);

        var t1 = fixture.Clock.UtcNow.AddSeconds(-2);
        using (var postE5Task = await PostReportAsync(scopeRoute, scopeRoute.Turn with { NativeProgressAt = t1 }))
            Assert.Equal(HttpStatusCode.OK, postE5Task.StatusCode);
        Assert.Equal(1, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        Assert.Equal(t1, (await Queries.GetMembersAsync(scopeId)).Members.Single(m => m.MembershipId == scopeRoute.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);

        // Finish turn cleanly, then request a new session generation and start a fresh turn with NativeProgressAt == null.
        using (var idleBetweenGen = await PostReportAsync(scopeRoute, null, activity: ReceiverActivities.Idle, inFlight: 0))
            Assert.Equal(HttpStatusCode.OK, idleBetweenGen.StatusCode);
        var nextSession = (await Admin.RequestReceiverSessionAsync(scopeId, new RequestReceiverSessionCommand
        {
            MembershipId = scopeRoute.MembershipId,
            ExpectedGeneration = scopeRoute.Binding.Generation
        }, fixture.Options())).Data;
        scopeRoute.Binding = nextSession;
        var freshAction = await SendInputAsync(scopeRoute, "Fresh generation prompt", null);
        scopeRoute.Turn = scopeRoute.Turn with { ActionId = freshAction, NativeProgressAt = null };
        using (var nextGenResp = await PostReportAsync(scopeRoute, scopeRoute.Turn))
            Assert.Equal(HttpStatusCode.OK, nextGenResp.StatusCode);
        Assert.Null((await Queries.GetMembersAsync(scopeId)).Members.Single(m => m.MembershipId == scopeRoute.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);

        // Same instance E5 followed by lease expiration + new ReceiverInstanceId clears NativeProgressAt.
        var t2 = fixture.Clock.UtcNow;
        using (var postE5Again = await PostReportAsync(scopeRoute, scopeRoute.Turn with { NativeProgressAt = t2 }))
            Assert.Equal(HttpStatusCode.OK, postE5Again.StatusCode);
        Assert.Equal(t2, (await Queries.GetMembersAsync(scopeId)).Members.Single(m => m.MembershipId == scopeRoute.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);

        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            scopeRoute.InstanceId = Guid.NewGuid();
            scopeRoute.StartedAt = fixture.Clock.UtcNow;
            scopeRoute.Counter = new SeqCounter();
            using var restartResp = await PostReportAsync(scopeRoute, scopeRoute.Turn with { NativeProgressAt = null });
            Assert.Equal(HttpStatusCode.OK, restartResp.StatusCode);
            Assert.Null((await Queries.GetMembersAsync(scopeId)).Members.Single(m => m.MembershipId == scopeRoute.MembershipId).Receiver!.ActiveTurn!.NativeProgressAt);
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }
    }

    private sealed class SeqCounter
    {
        public long Seq;
    }

    private sealed record RouteState
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public required ReceiverActiveTurn Turn { get; set; }
        public required bool BranchSessions { get; init; }
        public string? Workspace { get; init; }
        public Guid InstallationId { get; init; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public SeqCounter Counter { get; set; } = new();
    }

    private sealed record LegacyActiveTurn
    {
        [JsonPropertyName("execution_id")] public Guid ExecutionId { get; init; }
        [JsonPropertyName("action_id")] public string ActionId { get; init; } = string.Empty;
        [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; init; }
    }

    private async Task<RouteState> RouteAsync(bool branchSessions)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var route = new RouteState
        {
            World = world,
            ProjectId = world.Project.ProjectId,
            MembershipId = member.MembershipId,
            Binding = binding,
            BranchSessions = branchSessions,
            Turn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "e" + Guid.NewGuid().ToString("N"),
                StartedAt = fixture.Clock.UtcNow
            }
        };
        var actionId = await SendInputAsync(route, "Base prompt", null);
        route.Turn = route.Turn with { ActionId = actionId };
        using var initial = await PostReportAsync(route, route.Turn);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        return route;
    }

    private async Task<Guid> CreateNonBaseBranchAsync(Guid projectId, string title)
    {
        var before = await Queries.GetConversationBranchesAsync(projectId);
        var view = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = before.BranchRevision,
            ExpectedActiveBranchId = before.ActiveBranchId,
            Title = title,
            CreateOnly = true
        }, fixture.Options())).Data;
        return view.Branches.Single(branch => branch.BranchId != before.ActiveBranchId && branch.Title == title).BranchId;
    }

    private async Task<string> SendInputAsync(RouteState route, string body, Guid? branchId)
    {
        var message = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
        {
            Body = body,
            Mentions = [route.World.Developer.Agent.AgentId],
            ClientMessageId = Guid.NewGuid().ToString("N"),
            BranchId = branchId
        }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var source = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == message.Data.MessageId && item.Type == "message.created");
        return ReceiverKeys.ActionId(source.EventId);
    }

    private async Task<BranchSession?> FindBranchRowAsync(Guid projectId, Guid membershipId, Guid branchId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<BranchSession>().SingleOrDefault(item =>
            item.ProjectId == projectId && item.MembershipId == membershipId && item.BranchId == branchId);
    }

    private async Task<int> CountReportedEventsAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<EventRecord>().Count(evt => evt.ProjectId == projectId && evt.Type == "receiver.reported");
    }

    private ReceiverBranchSessionReport BranchElement(BranchSession row, ReceiverActiveTurn turn) => new()
    {
        BranchId = row.BranchId,
        Generation = row.SessionGeneration,
        RequestId = row.SessionRequestId,
        Session = ReceiverSessionStates.Ready,
        Activity = ReceiverActivities.Responding,
        ActivitySince = turn.StartedAt,
        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
        ActiveTurn = turn,
        Workspace = new ReceiverWorkspaceReport
        {
            Generation = row.SessionGeneration,
            RequestId = row.SessionRequestId,
            State = "ready",
            ActualPath = fixture.DataDirectory,
            HostName = Environment.MachineName,
            PathKind = "windows"
        }
    };

    private Task<HttpResponseMessage> PostReportAsync(
        RouteState route,
        ReceiverActiveTurn? activeTurn,
        string activity = ReceiverActivities.Responding,
        int inFlight = 1,
        int queued = 0,
        IReadOnlyList<ReceiverBranchSessionReport>? branches = null,
        ReceiverSteeredInput? steered = null)
    {
        var seq = ++route.Counter.Seq;
        var caps = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TaskConversations] = new() { State = ReceiverCapabilityStates.Supported }
        };
        if (route.BranchSessions)
        {
            caps[ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported };
            caps[ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported };
        }

        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId,
            InstallationId = route.InstallationId,
            ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt,
            Seq = seq,
            TtlSeconds = 90,
            Receiver = new ReceiverIdentity
            {
                Implementation = "fixed-progress-test",
                ImplementationVersion = "1",
                ProfileVersion = "1",
                Transport = "stdio"
            },
            Capabilities = caps,
            Session = ReceiverSessionStates.Ready,
            Activity = activity,
            ActivitySince = route.StartedAt,
            WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = queued, InFlight = inFlight, WaitingUser = 0, Failed = 0, Unknown = 0 },
            ActiveTurn = activity == ReceiverActivities.Idle ? null : activeTurn,
            SteeredInput = steered,
            BranchSessions = branches,
            Workspace = new ReceiverWorkspaceReport
            {
                Generation = route.Binding.Generation,
                RequestId = route.Binding.RequestId,
                State = "ready",
                ActualPath = route.Workspace ?? fixture.DataDirectory,
                HostName = Environment.MachineName,
                PathKind = "windows"
            }
        };
        return fixture.PostCommandRawAsync(
            route.World.Developer.Client,
            route.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options),
            ReceiverKeys.Report(route.InstanceId, seq));
    }

    private static RemoteServiceFactory RemoteFactory(HttpClient desktop) =>
        new(new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktop);

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, DesktopProtocol.Path + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        return request;
    }

    private static HttpRequestMessage RpcRequest(string service, string methodName, params object?[] arguments)
    {
        var request = DesktopRequest(HttpMethod.Post, "/rpc/" + service);
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(DesktopProtocol.Services[service].GetMethod(methodName)!),
            Arguments = arguments.Select(argument => JsonSerializer.SerializeToElement(argument, HarnessJson.Options)).ToArray()
        }, options: HarnessJson.Options);
        return request;
    }

    private static async Task<JsonElement> ReadDesktopJsonAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
