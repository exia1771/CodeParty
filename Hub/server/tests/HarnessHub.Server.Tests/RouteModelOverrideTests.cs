using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Events;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Conversation-only model overrides (docs/contracts/receiver-route-model-settings.md §6 server matrix).</summary>
public sealed class RouteModelOverrideTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-model-settings/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Receiver_native_default_cache_is_shared_by_unstarted_branches_and_only_replaced_by_new_evidence()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high", "low"]), ("other-model", ["high"]));
        var native = new ReceiverNativeModelDefault { ModelId = "fixed-model", Provider = "openai", ReasoningEffort = "high" };
        await AcceptSyncAsync(setup, catalog with { NativeDefault = native }, supports: true);
        var initial = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal(native, initial.Catalog!.NativeDefault);
        Assert.Equal(catalog.Version, initial.Catalog.Version);
        Assert.Null(initial.Effective.ModelId);
        Assert.False(initial.SessionActive);
        var branches = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(setup.ProjectId);
        var created = (await Admin.CreateConversationBranchAsync(setup.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branches.BranchRevision, ExpectedActiveBranchId = branches.ActiveBranchId, CreateOnly = true
        }, fixture.Options())).Data;
        var second = created.Branches.Single(item => item.BranchId != branches.ActiveBranchId).BranchId;
        await AcceptSyncAsync(setup, catalog, supports: true); // old receiver omitted the field
        Assert.Equal(native, (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second)).Catalog!.NativeDefault);
        await AcceptSyncAsync(setup, catalog with { NativeDefault = native with { ReasoningEffort = null } }, supports: true);
        Assert.Equal(native, (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second)).Catalog!.NativeDefault);
        var next = native with { ModelId = "other-model" };
        await AcceptSyncAsync(setup, catalog with { NativeDefault = next }, supports: true);
        Assert.Equal(next, (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second)).Catalog!.NativeDefault);
        Assert.Equal(next, (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, branches.ActiveBranchId)).Catalog!.NativeDefault);

        using var client = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, client);
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverNativeModelDefaults);
        Assert.Equal(next, (await remote.Create<IAdminService>().GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second)).Catalog!.NativeDefault);
        using var read = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        read.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        read.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.GetRouteModelSettingsAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(setup.ProjectId), JsonSerializer.SerializeToElement(setup.MembershipId),
                JsonSerializer.SerializeToElement<Guid?>(second)]
        }, options: HarnessJson.Options);
        using var response = await client.SendAsync(read);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain("\"native_default\":", body, StringComparison.Ordinal); // old clients still use strict JSON
    }

    [Fact]
    public async Task Desktop_catalog_refresh_waits_for_the_receivers_matching_reply()
    {
        var setup = await SetupAsync();
        var empty = Catalog();
        await AcceptSyncAsync(setup, empty, supports: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stream = await setup.Client.GetAsync($"/api/v1/receiver-workspaces/events?receiver_instance_id={setup.InstanceId:D}",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        stream.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));

        async Task<ReceiverWorkspaceIntentsView> ReadSnapshot()
        {
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
                if (line.StartsWith("data: ", StringComparison.Ordinal))
                    return JsonSerializer.Deserialize<ReceiverWorkspaceIntentsView>(line[6..], HarnessJson.Options)!;
            throw new EndOfStreamException();
        }

        var before = await ReadSnapshot();
        Assert.Null(before.ModelCatalogRefreshId);
        using var client = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, client);
        var pending = remote.Create<IAdminService>().RefreshRouteModelCatalogAsync(setup.ProjectId, setup.MembershipId,
            cancellationToken: timeout.Token);
        var intent = await ReadSnapshot();
        var id = Assert.IsType<Guid>(intent.ModelCatalogRefreshId);
        Assert.Equal(Assert.Single(before.Workspaces).Workspace, Assert.Single(intent.Workspaces).Workspace);

        using (var unrelated = await SyncAsync(setup, empty, true, null, refresh: new() { RequestId = Guid.NewGuid(), Success = true }))
            unrelated.EnsureSuccessStatusCode();
        Assert.False(pending.IsCompleted);
        var updated = Catalog(("imported-model", ["high"]));
        using (var accepted = await SyncAsync(setup, updated, true, null, refresh: new() { RequestId = id, Success = true }))
            accepted.EnsureSuccessStatusCode();
        var result = await pending;
        Assert.Equal("imported-model", Assert.Single(result.Catalog!.Models).ModelId);
        Assert.False(result.SessionActive);
        await timeout.CancelAsync();

        var branches = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(setup.ProjectId);
        var created = (await Admin.CreateConversationBranchAsync(setup.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branches.BranchRevision, ExpectedActiveBranchId = branches.ActiveBranchId, CreateOnly = true
        }, fixture.Options())).Data;
        var second = created.Branches.Single(item => item.BranchId != branches.ActiveBranchId).BranchId;
        var saved = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second);
        Assert.Equal(updated.Version, saved.Catalog?.Version);
        Assert.False(saved.SessionActive);
    }

    [Theory]
    [InlineData("catalog_changed", ReceiverSessionStates.Ready)]
    [InlineData("native_rejected", ReceiverSessionStates.None)]
    [InlineData("unconfirmed", ReceiverSessionStates.Starting)]
    public async Task Desktop_queue_shows_when_the_current_model_is_unavailable_and_clears_after_a_new_choice(string errorCode, string session)
    {
        var setup = await SetupAsync();
        var originalCatalog = Catalog(("old-model", ["high"]));
        await AcceptSyncAsync(setup, originalCatalog, supports: true);
        await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        {
            ExpectedCatalogVersion = originalCatalog.Version, ExpectedRevision = 0, ModelId = "old-model", ReasoningEffort = "high"
        }, fixture.Options());

        var report = new ReceiverReportCommand
        {
            MembershipId = setup.MembershipId, InstallationId = setup.InstallationId, ReceiverInstanceId = setup.InstanceId,
            InstanceStartedAt = setup.StartedAt, Seq = 2, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>(), Session = session,
            Activity = ReceiverActivities.Queued, ActivitySince = setup.StartedAt, WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
        };
        using var reported = await fixture.PostCommandRawAsync(setup.Client, setup.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(setup.InstanceId, report.Seq));
        Assert.Equal(HttpStatusCode.OK, reported.StatusCode);

        async Task<BranchSessionView> SessionAsync() => Assert.Single((await Admin.GetBranchSessionsAsync(setup.ProjectId)).Items,
            item => item.MembershipId == setup.MembershipId && item.IsBase);

        Assert.Equal(ReceiverActivities.Queued, (await SessionAsync()).Activity);
        Assert.True((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).ReceiverBusy);
        var catalog = errorCode == "catalog_changed" ? Catalog(("new-model", ["high"])) : Catalog(("old-model", ["high"]), ("new-model", ["high"]));
        var receipt = Receipt(setup, 0, "failed", "old-model", "high") with { ConnectorRevision = 1, ErrorCode = errorCode };
        await AcceptSyncAsync(setup, catalog, supports: true, [receipt]);
        var blocked = await SessionAsync();
        Assert.Equal(ReceiverActivities.Blocked, blocked.Activity);
        Assert.Equal(BranchSessionView.ModelUnavailableErrorCode, blocked.Error?.Code);
        Assert.Equal(1, blocked.Queue?.Queued);
        Assert.False((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).ReceiverBusy);

        var active = report with { Seq = 3, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            Queue = report.Queue with { InFlight = 1 } };
        using (var response = await fixture.PostCommandRawAsync(setup.Client, setup.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(active, HarnessJson.Options), ReceiverKeys.Report(setup.InstanceId, active.Seq)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).ReceiverBusy);
        var queued = report with { Seq = 4 };
        using (var response = await fixture.PostCommandRawAsync(setup.Client, setup.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(queued, HarnessJson.Options), ReceiverKeys.Report(setup.InstanceId, queued.Seq)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        {
            ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 1, ModelId = "new-model", ReasoningEffort = "high"
        }, fixture.Options());
        var unblocked = await SessionAsync();
        Assert.Equal(ReceiverActivities.Queued, unblocked.Activity);
        Assert.Null(unblocked.Error);
        Assert.Equal(1, unblocked.Queue?.Queued);
        Assert.True((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).ReceiverBusy);
    }

    [Fact]
    public async Task Model_busy_counts_only_background_tasks_of_the_current_native_session_and_lease()
    {
        var setup = await SetupAsync();
        await AcceptSyncAsync(setup, Catalog(("fixed-model", ["high"])), supports: true);
        var report = new ReceiverReportCommand
        {
            MembershipId = setup.MembershipId, InstallationId = setup.InstallationId, ReceiverInstanceId = setup.InstanceId,
            InstanceStartedAt = setup.StartedAt, Seq = 2, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>(), Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle, ActivitySince = setup.StartedAt, WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
        };
        using (var response = await fixture.PostCommandRawAsync(setup.Client, setup.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(setup.InstanceId, report.Seq)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var branch = Assert.Single((await Admin.GetBranchSessionsAsync(setup.ProjectId)).Items,
            item => item.MembershipId == setup.MembershipId && item.IsBase).BranchId;
        var sessions = fixture.GetService<IDataSessionFactory>();
        var oldLease = Guid.NewGuid();
        ReceiverBackgroundTaskRecord TaskRecord(string sessionKey, Guid receiverInstanceId, string taskId)
        {
            var task = ReceiverBackgroundTaskRecord.Create(setup.ProjectId, setup.World.Developer.Agent.AgentId,
                setup.MembershipId, branch, sessionKey, taskId);
            task.Replace(setup.ConnectorId, receiverInstanceId, 0, "command", ReceiverWorkItemStatuses.Running,
                setup.StartedAt, setup.StartedAt, "{}", setup.StartedAt);
            return task;
        }
        async Task<bool?> BusyAsync() => (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).ReceiverBusy;

        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var work = ReceiverWorkState.Create(setup.ProjectId, setup.World.Developer.Agent.AgentId, setup.MembershipId, branch);
            work.Replace(setup.ConnectorId, setup.InstanceId, 0, "new-thread", 1, "{}", setup.StartedAt);
            write.Add(work);
            write.Add(TaskRecord("old-thread", setup.InstanceId, "old-thread-task"));
            write.Add(TaskRecord("new-thread", oldLease, "old-lease-task"));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.False(await BusyAsync());
        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            write.Add(TaskRecord("new-thread", setup.InstanceId, "current-task"));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.True(await BusyAsync());
    }

    [Fact]
    public async Task Fresh_clone_confirms_its_initial_speed_with_its_own_catalog_before_first_input()
    {
        var source = await SetupAsync();
        var branch = source.World.Project.ActiveBranchId!.Value;
        var clone = (await Admin.CreateFriendCloneAsync(source.ProjectId, new CreateFriendCloneCommand
        {
            BranchId = branch, ExpectedBranchRevision = source.World.Project.BranchRevision, SourceMembershipId = source.MembershipId,
            Model = new FriendCloneModel { ModelId = "fixed-model", ReasoningEffort = "high", ServiceTier = "fast" }
        }, fixture.Options())).Data;
        var instance = Guid.NewGuid();
        using var claim = await source.Client.PostAsJsonAsync("/api/v1/receiver-launches/claim", new ReceiverLaunchClaim
        {
            AgentId = clone.AgentId, SourceReceiverInstanceId = source.InstanceId, CloneReceiverInstanceId = instance
        }, HarnessJson.Options);
        claim.EnsureSuccessStatusCode();
        using var envelope = JsonDocument.Parse(await claim.Content.ReadAsStringAsync());
        var credentials = envelope.RootElement.GetProperty("data").Deserialize<ReceiverLaunchClaimResult>(HarnessJson.Options)!;
        using var client = fixture.CreateClient(credentials.AccessToken);
        var setup = source with { Client = client, ConnectorId = clone.ConnectorId, MembershipId = clone.MembershipId, InstanceId = instance };
        await RenewAsync(setup);

        var sync = new ReceiverModelSettingsSync
        {
            ReceiverInstanceId = instance, SupportsRouteOverrides = true, SupportsBranchOverrides = true, SupportsServiceTiers = true,
            RouteReceipts = [Receipt(setup, 1, "applied", "fixed-model", "high") with
                { BranchId = branch, SessionGeneration = 0, ServiceTier = "fast" }]
        };
        using var missing = await client.PostAsJsonAsync(Endpoint, sync, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        using var subscription = fixture.GetService<IEventNotifier>().Subscribe(source.ProjectId);
        using var confirmed = await client.PostAsJsonAsync(Endpoint, sync with { Catalog = SpeedCatalog() }, HarnessJson.Options);
        confirmed.EnsureSuccessStatusCode();
        var view = await Admin.GetRouteModelSettingsAsync(source.ProjectId, clone.MembershipId, branch);
        Assert.True(view is { Online: true, SessionActive: true, Receipt: { State: "applied", ServiceTier: "fast" } });
        Assert.True(subscription.Reader.TryRead(out var cursor));
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Equal("receiver.model_override_updated", session.QueryNoTracking<EventRecord>().Single(item => item.Seq == cursor).Type);
    }

    [Fact]
    public async Task Service_tier_is_validated_persisted_and_confirmed_for_one_branch()
    {
        var setup = await SetupAsync();
        var catalog = SpeedCatalog();
        using (var undeclared = await SyncAsync(setup, catalog, true, null))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, undeclared.StatusCode);
        var synced = await AcceptSyncAsync(setup, catalog, true, speedSupports: true);
        Assert.Equal(new[] { "fast", "ultrafast" }, synced.Catalog!.Models.Single(item => item.ModelId == "fixed-model").ServiceTiers);

        var choice = Request(setup, catalog, 0, "fixed-model", "high") with { ServiceTier = "fast" };
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            choice with { ModelId = "other-model", ReasoningEffort = null }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            choice with { ServiceTier = "priority" }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            choice with { ModelId = null, ReasoningEffort = null }, fixture.Options()));
        var accepted = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, choice, fixture.Options())).Data;
        Assert.Equal("fast", accepted.Override!.ServiceTier);
        Assert.Equal("fast", accepted.Effective.ServiceTier);
        Assert.Null(accepted.Receipt);

        var deferred = Receipt(setup, 1, "deferred", "fixed-model", "high") with { ServiceTier = "fast" };
        var route = Assert.Single((await AcceptSyncAsync(setup, catalog, true, [deferred], speedSupports: true)).RouteOverrides!);
        Assert.Equal("fast", route.ServiceTier);
        Assert.Equal("deferred", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);
        await AcceptSyncAsync(setup, catalog, true, [deferred with { State = "applying" }], speedSupports: true);
        Assert.Equal("applying", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);
        using (var wrong = await SyncAsync(setup, catalog, true, [deferred with { State = "applied", ServiceTier = "default" }], speedSupports: true))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        using var subscription = fixture.GetService<IEventNotifier>().Subscribe(setup.ProjectId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var receiptSignal = subscription.Reader.ReadAsync(timeout.Token).AsTask();
        await AcceptSyncAsync(setup, catalog, true, [deferred with { State = "applied" }], speedSupports: true);
        var receiptCursor = await receiptSignal;
        await AcceptSyncAsync(setup, catalog, true, [deferred with { State = "applied" }], speedSupports: true);
        Assert.False(subscription.Reader.TryRead(out _));
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var notice = session.QueryNoTracking<EventRecord>().Single(item => item.Seq == receiptCursor);
            Assert.Equal("receiver.model_override_updated", notice.Type);
            Assert.DoesNotContain("fixed-model", notice.PayloadJson, StringComparison.Ordinal);
            Assert.Empty(session.QueryNoTracking<InboxEntry>().Where(item => item.EventSeq == receiptCursor));
        }
        Assert.Equal("applied", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);

        // Catalog withdrawal leaves the request intact and invalidates the old applied receipt.
        var legacy = Catalog(("fixed-model", ["high", "low"]), ("other-model", []));
        using (var unavailable = await SyncAsync(setup, legacy, true, [deferred with { State = "applied" }], speedSupports: true))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unavailable.StatusCode);
        await AcceptSyncAsync(setup, legacy, true, [deferred with { State = "failed", ErrorCode = "catalog_changed" }], speedSupports: true);
        Assert.Equal("failed", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);

        await AcceptSyncAsync(setup, catalog, true, [deferred with { State = "applied" }], speedSupports: true);
        var downgraded = await AcceptSyncAsync(setup, legacy, true, [deferred with { State = "applied", ServiceTier = null }]);
        Assert.Empty(downgraded.RouteOverrides!);
        var retained = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal("fast", retained.Override!.ServiceTier);
        Assert.Null(retained.Receipt);
        await AcceptSyncAsync(setup, catalog, true, speedSupports: true);
        Assert.Null((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt);
    }

    [Fact]
    public async Task Intent_read_and_catalog_free_receipt_preserve_saved_selection_and_speed_catalog()
    {
        var setup = await SetupAsync();
        var catalog = SpeedCatalog();
        await AcceptSyncAsync(setup, catalog, true, speedSupports: true);
        var desired = (await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        {
            ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 0, ModelId = "other-model"
        }, fixture.Options())).Data.Desired;
        Assert.NotNull(desired);
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "fixed-model", "high") with { ServiceTier = "fast" }, fixture.Options());

        var url = $"/api/v1/receiver-model-settings/intent?receiver_instance_id={setup.InstanceId:D}&supports_branch_overrides=true";
        using (var withoutSpeeds = await setup.Client.GetAsync(url))
        {
            withoutSpeeds.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await withoutSpeeds.Content.ReadAsStringAsync());
            var intent = document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsIntentView>(HarnessJson.Options)!;
            Assert.Empty(intent.RouteOverrides!);
        }
        using (var read = await setup.Client.GetAsync(url + "&supports_service_tiers=true"))
        {
            read.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            var intent = document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsIntentView>(HarnessJson.Options)!;
            Assert.Equal(setup.InstanceId, intent.ReceiverInstanceId);
            Assert.Equal(desired, intent.Desired);
            Assert.Equal(desired.Revision, intent.Revision);
            var route = Assert.Single(intent.RouteOverrides!);
            Assert.Equal(setup.MembershipId, route.MembershipId);
            Assert.Equal(1, route.Revision);
            Assert.Equal("fast", route.ServiceTier);
        }

        var native = new ReceiverNativeModelDefault { ModelId = "fixed-model", ReasoningEffort = "low" };
        using var posted = await setup.Client.PostAsJsonAsync(Endpoint, new ReceiverModelSettingsSync
        {
            ReceiverInstanceId = setup.InstanceId,
            SupportsRouteOverrides = true,
            SupportsBranchOverrides = true,
            SupportsServiceTiers = true,
            NativeDefault = native,
            RouteReceipts = [Receipt(setup, 1, "applied", "fixed-model", "high") with { ServiceTier = "fast" }]
        }, HarnessJson.Options);
        posted.EnsureSuccessStatusCode();
        var current = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal(catalog.Version, current.Catalog!.Version);
        Assert.Equal(catalog.SpeedBilling, current.Catalog.SpeedBilling);
        Assert.Equal(native, current.Catalog.NativeDefault);
        Assert.Equal("applied", current.Receipt!.State);
        Assert.Equal("fast", current.Receipt.ServiceTier);
    }

    [Fact]
    public async Task Desktop_speed_fields_are_opt_in_for_strict_legacy_readers()
    {
        var setup = await SetupAsync();
        var catalog = SpeedCatalog();
        await AcceptSyncAsync(setup, catalog, true, speedSupports: true);
        using var client = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
        }, client);
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverModelServiceTiers);
        var admin = remote.Create<IAdminService>();
        var updated = (await admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "fixed-model", "high") with { ServiceTier = "default" }, fixture.Options())).Data;
        Assert.Equal("default", updated.Effective.ServiceTier);
        Assert.Equal("chatgpt", updated.Catalog!.SpeedBilling);
        Assert.NotNull(updated.SessionActive);
        Assert.NotNull(updated.ReceiverBusy);

        using var read = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        read.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        read.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.GetRouteModelSettingsAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(setup.ProjectId), JsonSerializer.SerializeToElement(setup.MembershipId),
                JsonSerializer.SerializeToElement<Guid?>(null)]
        }, options: HarnessJson.Options);
        using var response = await client.SendAsync(read);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain("service_tier", body, StringComparison.Ordinal);
        Assert.DoesNotContain("speed_billing", body, StringComparison.Ordinal);
        Assert.DoesNotContain("session_active", body, StringComparison.Ordinal);
        Assert.DoesNotContain("receiver_busy", body, StringComparison.Ordinal);
        Assert.DoesNotContain("applied_receipt", body, StringComparison.Ordinal);
        var view = JsonSerializer.Deserialize<RouteModelSettingsView>(body, HarnessJson.Options)!;
        Assert.Equal("fixed-model", view.Effective.ModelId);
        Assert.Equal(catalog.Version, view.Catalog!.Version);
    }

    [Fact]
    public async Task Pending_switch_cancels_when_reverted_to_applied_selection_and_keeps_latest_when_overridden()
    {
        var setup = await SetupAsync();
        var catalog = SpeedCatalog();
        await AcceptSyncAsync(setup, catalog, true, speedSupports: true);

        // 1. Apply initial model A (fixed-model, high, fast).
        var choiceA = Request(setup, catalog, 0, "fixed-model", "high") with { ServiceTier = "fast" };
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, choiceA, fixture.Options());
        var appliedA = Receipt(setup, 1, "applied", "fixed-model", "high") with { ServiceTier = "fast" };
        await AcceptSyncAsync(setup, catalog, true, [appliedA], speedSupports: true);
        var current = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal("applied", current.Receipt!.State);
        Assert.Equal("fixed-model", current.AppliedReceipt!.ModelId);

        // 2. Request model B while active -> preserves AppliedReceipt for A; receiver marks B deferred.
        var toB = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 1, "other-model", null), fixture.Options())).Data;
        Assert.Equal(2, toB.RouteRevision);
        Assert.Null(toB.Receipt);
        Assert.Equal("fixed-model", toB.AppliedReceipt!.ModelId);
        Assert.Equal("fast", toB.AppliedReceipt.ServiceTier);
        await AcceptSyncAsync(setup, catalog, true, [Receipt(setup, 2, "deferred", "other-model", null)], speedSupports: true);
        var deferredB = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal("deferred", deferredB.Receipt!.State);
        Assert.Equal("fixed-model", deferredB.AppliedReceipt!.ModelId);

        // 3. Override with model C before B applies -> latest C wins, AppliedReceipt still A.
        var toC = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 2, "fixed-model", "low"), fixture.Options())).Data;
        Assert.Equal(3, toC.RouteRevision);
        Assert.Null(toC.Receipt);
        Assert.Equal("low", toC.Effective.ReasoningEffort);
        Assert.Equal("fixed-model", toC.AppliedReceipt!.ModelId);
        Assert.Equal("high", toC.AppliedReceipt.ReasoningEffort);
        await AcceptSyncAsync(setup, catalog, true, [Receipt(setup, 3, "deferred", "fixed-model", "low")], speedSupports: true);
        var listedLatest = Assert.Single((await AcceptSyncAsync(setup, catalog, true, speedSupports: true)).RouteOverrides!);
        Assert.Equal((3L, "fixed-model", "low"), (listedLatest.Revision, listedLatest.ModelId, listedLatest.ReasoningEffort));

        // 4. Revert back to model A before C starts applying -> immediately cancels and restores applied receipt.
        var reverted = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 3, "fixed-model", "high") with { ServiceTier = "fast" }, fixture.Options())).Data;
        Assert.Equal(4, reverted.RouteRevision);
        Assert.NotNull(reverted.Receipt);
        Assert.Equal("applied", reverted.Receipt!.State);
        Assert.Equal(4, reverted.Receipt.RouteRevision);
        Assert.Equal("fixed-model", reverted.Receipt.ModelId);
        Assert.Equal("high", reverted.Receipt.ReasoningEffort);
        Assert.Equal("fast", reverted.Receipt.ServiceTier);
        Assert.Equal(4, reverted.AppliedReceipt!.RouteRevision);

        // 5. Once receiver has started applying another model (state == applying), switching back waits for receiver confirmation.
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 4, "other-model", null), fixture.Options());
        await AcceptSyncAsync(setup, catalog, true, [Receipt(setup, 5, "applying", "other-model", null)], speedSupports: true);
        var whileApplying = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 5, "fixed-model", "high") with { ServiceTier = "fast" }, fixture.Options())).Data;
        Assert.Equal(6, whileApplying.RouteRevision);
        Assert.Null(whileApplying.Receipt);

        // 6. Clearing override back to an already-applied connector selection also cancels immediately.
        await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 0, ModelId = "fixed-model", ReasoningEffort = "low" }, fixture.Options());
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 6, null, null), fixture.Options());
        await AcceptSyncAsync(setup, catalog, true,
            [Receipt(setup, 7, "applied", "fixed-model", "low") with { ConnectorRevision = 1 }], speedSupports: true);
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 7, "other-model", null), fixture.Options());
        await AcceptSyncAsync(setup, catalog, true, [Receipt(setup, 8, "deferred", "other-model", null)], speedSupports: true);
        var clearedBack = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 8, null, null), fixture.Options())).Data;
        Assert.Equal(9, clearedBack.RouteRevision);
        Assert.Null(clearedBack.Override);
        Assert.Equal("applied", clearedBack.Receipt!.State);
        Assert.Equal(1, clearedBack.Receipt.ConnectorRevision);
    }

    [Fact]
    public async Task Legacy_receiver_sync_does_not_receive_branch_overrides_or_claim_picker_support()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high"]));
        await AcceptSyncAsync(setup, catalog, supports: true);
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "fixed-model", "high"), fixture.Options());

        var legacy = await AcceptSyncAsync(setup, catalog, supports: true, branchSupports: false);
        Assert.Null(legacy.RouteOverrides);
        Assert.False((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Supported);
        await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 1, "fixed-model", "high"), fixture.Options()));
    }

    [Fact]
    public async Task Model_overrides_and_receipts_are_independent_per_branch()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high", "low"]), ("other-model", []));
        await AcceptSyncAsync(setup, catalog, supports: true);
        var branches = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(setup.ProjectId);
        var first = branches.ActiveBranchId;
        var created = (await Admin.CreateConversationBranchAsync(setup.ProjectId,
            new CreateConversationBranchCommand
            {
                ExpectedBranchRevision = branches.BranchRevision, ExpectedActiveBranchId = first, CreateOnly = true
            }, fixture.Options())).Data;
        var second = created.Branches.Single(item => item.BranchId != first).BranchId;

        var initialSecond = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second);
        Assert.Equal(0, initialSecond.RouteRevision);
        Assert.Equal(second, initialSecond.BranchId);
        Assert.False(initialSecond.SessionActive);
        var firstChoice = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "fixed-model", "high") with { BranchId = first }, fixture.Options())).Data;
        Assert.Equal(first, firstChoice.BranchId);
        Assert.Equal(0, (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, second)).RouteRevision);
        var secondChoice = (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "other-model", null) with { BranchId = second }, fixture.Options())).Data;
        Assert.Equal("other-model", secondChoice.Override!.ModelId);
        Assert.False(secondChoice.SessionActive);
        Assert.Null(secondChoice.Receipt);
        Assert.Equal("fixed-model", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId, first)).Override!.ModelId);

        var listed = (await AcceptSyncAsync(setup, catalog, supports: true)).RouteOverrides!;
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, item => item.BranchId == first && item.ModelId == "fixed-model");
        Assert.Contains(listed, item => item.BranchId == second && item.ModelId == "other-model");
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "other-model", null) with { BranchId = first }, fixture.Options()));
    }

    [Fact]
    public async Task Override_is_desktop_cas_idempotent_listed_to_the_receiver_and_confirmed_by_route_receipts()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high", "low"]), ("other-model", []));
        var synced = await AcceptSyncAsync(setup, catalog, supports: true);
        Assert.Empty(synced.RouteOverrides!);

        var initial = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.True(initial.Supported);
        Assert.True(initial.Online);
        Assert.Equal(setup.ConnectorId, initial.ConnectorId);
        Assert.Equal(0, initial.RouteRevision);
        Assert.Null(initial.Override);
        Assert.Equal(RouteModelSources.NativeDefault, initial.Effective.Source);

        var command = Request(setup, catalog, 0, "fixed-model", "high");
        var key = fixture.Options();
        var set = await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, command, key);
        Assert.Equal(1, set.Data.RouteRevision);
        Assert.Equal(RouteModelSources.Override, set.Data.Effective.Source);
        Assert.Equal("high", set.Data.Override!.ReasoningEffort);
        Assert.Null(set.Data.Receipt);
        Assert.Equal(set.CommandId, (await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, command, key)).CommandId);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId, command with { ReasoningEffort = "low" }, key));
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId, command, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 1, "fixed-model", "high") with { ExpectedCatalogVersion = new string('0', 64) }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 1, "missing-model", null), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 1, "other-model", "high"), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 1, null, "high"), fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationConflict, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 1, "fixed-model", "low") with { ExpectedConnectorId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 1, "fixed-model", "low") with { MembershipId = Guid.NewGuid() }, fixture.Options()));

        var listed = Assert.Single((await AcceptSyncAsync(setup, catalog, supports: true)).RouteOverrides!);
        Assert.Equal((setup.ProjectId, setup.MembershipId, 1L, "fixed-model", "high"),
            (listed.ProjectId, listed.MembershipId, listed.Revision, listed.ModelId, listed.ReasoningEffort));

        var receipt = Receipt(setup, 1, "applied", "fixed-model", "high");
        foreach (var (invalid, field) in new (IReadOnlyList<RouteModelReceipt> Receipts, string Field)[]
        {
            ([receipt, receipt], "route_receipts[1]"),
            ([receipt with { RouteRevision = 2 }], "route_receipts[0]"),
            ([receipt with { ModelId = "other-model", ReasoningEffort = null }], "route_receipts[0]"),
            ([receipt with { ConnectorRevision = 1 }], "route_receipts[0]"),
            ([receipt with { State = "failed" }], "route_receipts[0]"),
            ([receipt with { State = "applied", ErrorCode = "unavailable" }], "route_receipts[0]"),
            ([receipt with { State = "done" }], "route_receipts[0]"),
            (Enumerable.Range(0, 201).Select(_ => receipt with { MembershipId = Guid.NewGuid() }).ToArray(), "route_receipts")
        })
        {
            using var response = await SyncAsync(setup, catalog, true, invalid);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Contains(field, await response.Content.ReadAsStringAsync());
        }
        using (var undeclared = await SyncAsync(setup, catalog, null, [receipt])) Assert.Equal(HttpStatusCode.UnprocessableEntity, undeclared.StatusCode);
        // Unknown routes and older revisions are ignored, the rest is applied.
        await AcceptSyncAsync(setup, catalog, true, [receipt with { MembershipId = Guid.NewGuid() }, receipt]);
        var confirmed = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal("applied", confirmed.Receipt!.State);
        await AcceptSyncAsync(setup, catalog, true, [receipt with { RouteRevision = 0, ModelId = null, ReasoningEffort = null, State = "pending" }]);
        Assert.Equal("applied", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);

        // A native session change keeps the override but needs a new confirmation.
        await Admin.RequestReceiverSessionAsync(setup.ProjectId, new RequestReceiverSessionCommand { MembershipId = setup.MembershipId }, fixture.Options());
        var afterSession = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Null(afterSession.Receipt);
        Assert.Equal("fixed-model", afterSession.Override!.ModelId);
    }

    [Fact]
    public async Task Clearing_inherits_the_friend_setting_works_offline_and_old_receivers_see_no_change()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high", "low"]));
        // An old receiver neither sends nor receives the extension.
        var old = await AcceptSyncAsync(setup, catalog, supports: null);
        Assert.Null(old.RouteOverrides);
        Assert.False((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Supported);
        await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
            Request(setup, catalog, 0, "fixed-model", "low"), fixture.Options()));

        await AcceptSyncAsync(setup, catalog, supports: true);
        await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 0, ModelId = "fixed-model", ReasoningEffort = "high" }, fixture.Options());
        var inherited = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal(RouteModelSources.Connector, inherited.Effective.Source);
        Assert.Equal("high", inherited.Effective.ReasoningEffort);
        await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 0, "fixed-model", "low"), fixture.Options());

        try
        {
            fixture.Clock.Offset = TimeSpan.FromMinutes(10);
            Assert.False((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Online);
            await ErrorAsync(BusinessErrorCodes.ResourceBusy, () => Admin.RequestRouteModelOverrideAsync(setup.ProjectId,
                Request(setup, catalog, 1, "fixed-model", "high"), fixture.Options()));
            var cleared = await Admin.RequestRouteModelOverrideAsync(setup.ProjectId, Request(setup, catalog, 1, null, null), fixture.Options());
            Assert.Equal(2, cleared.Data.RouteRevision);
            Assert.Null(cleared.Data.Override);
            Assert.Equal(RouteModelSources.Connector, cleared.Data.Effective.Source);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }

        setup = setup with { InstanceId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow };
        await RenewAsync(setup);
        var listed = Assert.Single((await AcceptSyncAsync(setup, catalog, supports: true)).RouteOverrides!);
        Assert.Equal(2, listed.Revision);
        Assert.Null(listed.ModelId);
        // An inheriting route confirms the friend-level revision; a lower one is ignored, a higher one rejected.
        var inheritedReceipt = Receipt(setup, 2, "applied", "fixed-model", "high") with { ConnectorRevision = 1 };
        using (var future = await SyncAsync(setup, catalog, true, [inheritedReceipt with { ConnectorRevision = 2 }]))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, future.StatusCode);
        using (var missing = await SyncAsync(setup, catalog, true, [inheritedReceipt with { ConnectorRevision = null }]))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        await AcceptSyncAsync(setup, catalog, true, [inheritedReceipt]);
        Assert.Equal("applied", (await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt!.State);
        // A later friend-level change does not reuse the old route receipt.
        await Admin.RequestReceiverModelSettingsAsync(setup.ConnectorId, new RequestReceiverModelSettingsCommand
        { ExpectedCatalogVersion = catalog.Version, ExpectedRevision = 1, ModelId = "fixed-model", ReasoningEffort = "low" }, fixture.Options());
        Assert.Null((await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId)).Receipt);
        await AcceptSyncAsync(setup, catalog, true, [inheritedReceipt]);
    }

    [Fact]
    public async Task Overrides_belong_to_one_conversation_and_reset_with_a_new_receiver()
    {
        var setup = await SetupAsync();
        var catalog = Catalog(("fixed-model", ["high", "low"]));
        await AcceptSyncAsync(setup, catalog, supports: true);
        var direct = (await Admin.OpenDirectConversationAsync(setup.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = setup.ConnectorId }, fixture.Options())).Data;
        var directMember = Assert.Single((await fixture.GetService<IQueryService>().GetMembersAsync(direct.ProjectId)).Members);
        var directRoute = setup with { ProjectId = direct.ProjectId, MembershipId = directMember.MembershipId };
        await Admin.RequestRouteModelOverrideAsync(direct.ProjectId, Request(directRoute, catalog, 0, "fixed-model", "low"), fixture.Options());
        Assert.Equal(RouteModelSources.Override, (await Admin.GetRouteModelSettingsAsync(direct.ProjectId, directRoute.MembershipId)).Effective.Source);
        var group = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, setup.MembershipId);
        Assert.Equal(RouteModelSources.NativeDefault, group.Effective.Source);
        Assert.Equal(0, group.RouteRevision);
        var listed = Assert.Single((await AcceptSyncAsync(setup, catalog, supports: true)).RouteOverrides!);
        Assert.Equal(direct.ProjectId, listed.ProjectId);

        var groupMember = (await fixture.GetService<IQueryService>().GetMembersAsync(setup.ProjectId)).Members
            .Single(item => item.MembershipId == setup.MembershipId);
        var binding = groupMember.Workspace!;
        await fixture.SendCommandAsync<ReceiverLeaseResult>(setup.Client, setup.ProjectId, CommandOperations.ReceiversReport,
            new ReceiverReportCommand
            {
                MembershipId = setup.MembershipId, ReceiverInstanceId = setup.InstanceId, InstallationId = setup.InstallationId,
                InstanceStartedAt = setup.StartedAt, Seq = 2, TtlSeconds = 120,
                Receiver = new ReceiverIdentity { Implementation = "fixed-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
                Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Queued, ActivitySince = fixture.Clock.UtcNow,
                Queue = new ReceiverQueueCounts { Queued = 1, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport { Generation = binding.Generation, RequestId = binding.RequestId, State = "ready",
                    ActualPath = fixture.DataDirectory, PathKind = "windows", HostName = "fixed-test-host" }
            }, ReceiverKeys.Report(setup.InstanceId, 2));
        var whileGroupWorks = await Admin.GetRouteModelSettingsAsync(direct.ProjectId, directRoute.MembershipId);
        Assert.True(whileGroupWorks.ReceiverBusy);
        Assert.False(whileGroupWorks.SessionActive);

        // A route without a selected receiver has no picker.
        var manual = (await fixture.GetService<IQueryService>().GetMembersAsync(setup.ProjectId)).Members.Single(item => item.AgentId == setup.World.Lead.Agent.AgentId);
        var none = await Admin.GetRouteModelSettingsAsync(setup.ProjectId, manual.MembershipId);
        Assert.Null(none.ConnectorId);
        Assert.False(none.Supported);

        // Changing the selected receiver drops the override and advances the revision.
        var member = ProjectMember.Create(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "fixed");
        member.SelectParticipationConnector(Guid.NewGuid());
        member.RequestRouteModel("{\"model_id\":\"fixed-model\"}");
        member.AcknowledgeRouteModel("{}");
        member.SelectParticipationConnector(Guid.NewGuid());
        Assert.Equal(2, member.ModelRouteRevision);
        Assert.Null(member.ModelOverrideJson);
        Assert.Null(member.ModelRouteReceiptJson);
    }

    private sealed record Setup(World World, Guid ProjectId, Guid MembershipId, Guid ConnectorId, HttpClient Client,
        Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt);

    private async Task<Setup> SetupAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var setup = new Setup(world, world.Project.ProjectId, members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId,
            world.Developer.Connector.ConnectorId, world.Developer.Client, Guid.NewGuid(), Guid.NewGuid(), fixture.Clock.UtcNow);
        await RenewAsync(setup);
        return setup;
    }

    private async Task RenewAsync(Setup setup)
    {
        using var response = await fixture.PostCommandRawAsync(setup.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand { InstallationId = setup.InstallationId, ReceiverInstanceId = setup.InstanceId,
                InstanceStartedAt = setup.StartedAt, Seq = 1, TtlSeconds = 120 }, HarnessJson.Options), ReceiverKeys.Renew(setup.InstanceId, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<ReceiverModelSettingsView> AcceptSyncAsync(Setup setup, ReceiverModelCatalog catalog, bool? supports,
        IReadOnlyList<RouteModelReceipt>? receipts = null, bool? branchSupports = null, bool? speedSupports = null)
    {
        using var response = await SyncAsync(setup, catalog, supports, receipts, branchSupports, speedSupports);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("data").Deserialize<ReceiverModelSettingsView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> SyncAsync(Setup setup, ReceiverModelCatalog catalog, bool? supports,
        IReadOnlyList<RouteModelReceipt>? receipts, bool? branchSupports = null, bool? speedSupports = null,
        ReceiverModelCatalogRefreshReceipt? refresh = null) =>
        setup.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(new ReceiverModelSettingsSync
        {
            ReceiverInstanceId = setup.InstanceId, Catalog = catalog, SupportsRouteOverrides = supports,
            SupportsBranchOverrides = branchSupports ?? supports, SupportsServiceTiers = speedSupports, RouteReceipts = receipts, CatalogRefresh = refresh
        }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private static RequestRouteModelOverrideCommand Request(Setup setup, ReceiverModelCatalog catalog, long revision, string? model, string? effort) => new()
    {
        MembershipId = setup.MembershipId, ExpectedConnectorId = setup.ConnectorId, ExpectedCatalogVersion = catalog.Version,
        ExpectedRouteRevision = revision, ModelId = model, ReasoningEffort = effort
    };

    private static RouteModelReceipt Receipt(Setup setup, long revision, string state, string? model, string? effort) => new()
    {
        ProjectId = setup.ProjectId, MembershipId = setup.MembershipId, RouteRevision = revision, State = state, ModelId = model, ReasoningEffort = effort
    };

    private static async Task ErrorAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
        Assert.Equal(code, error.Code);
    }

    private static ReceiverModelCatalog Catalog(params (string Id, string[] Efforts)[] entries)
    {
        var text = new StringBuilder("receiver-model-settings-v1\n").Append(entries.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var model in entries.OrderBy(model => model.Id, StringComparer.Ordinal))
        {
            Part(model.Id); text.Append(model.Efforts.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
            foreach (var effort in model.Efforts.OrderBy(value => value, StringComparer.Ordinal)) Part(effort);
        }
        return new ReceiverModelCatalog { Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))),
            Models = entries.Select(model => new ReceiverModelOption { ModelId = model.Id, ReasoningEfforts = model.Efforts }).ToArray() };
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    private static ReceiverModelCatalog SpeedCatalog()
    {
        // Keep this literal independent of the implementation to verify the cross-language wire hash.
        const string canonical = "receiver-model-settings-v3\n7:chatgpt2:0:11:fixed-model2:4:high3:low2:4:fast9:ultrafast7:default0:11:other-model0:0:0:";
        return new ReceiverModelCatalog
        {
            Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))),
            SpeedBilling = "chatgpt",
            Models =
            [
                new ReceiverModelOption { ModelId = "other-model", ReasoningEfforts = [] },
                new ReceiverModelOption { ModelId = "fixed-model", ReasoningEfforts = ["low", "high"],
                    ServiceTiers = ["ultrafast", "fast"], DefaultServiceTier = "default" }
            ]
        };
    }
}
