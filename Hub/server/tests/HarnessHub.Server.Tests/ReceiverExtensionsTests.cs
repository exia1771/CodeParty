using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverExtensionsTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-extensions/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Catalog_sync_requires_authentication_and_current_lease_without_consuming_sequence()
    {
        var route = await RouteAsync(report: false);
        var catalog = Catalog();
        using (var anonymous = await fixture.Client.PostAsync(Endpoint, Body(new ReceiverExtensionsSync { ReceiverInstanceId = route.InstanceId, Catalog = catalog })))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var missing = await SyncAsync(route, catalog)) Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        await AcceptReportAsync(route, Ready());
        var accepted = await AcceptSyncAsync(route, catalog);
        Assert.True(accepted.Online);
        Assert.Equal(route.ConnectorId, accepted.ConnectorId);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverExtensions);
        await AcceptSyncAsync(route, catalog);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            Assert.Equal(route.Seq, read.QueryNoTracking<ReceiverLease>().Single(row => row.ConnectorId == route.ConnectorId).MaxSeq);
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
    }

    [Fact]
    public async Task Catalog_normalization_and_definition_digest_preserve_exact_configuration_identity()
    {
        var route = await RouteAsync();
        var catalog = WithHash(Catalog() with { Entries = Catalog().Entries.Select(entry => entry.Kind == "mcp" ? entry with { ExtensionId = "MCP.One" } : entry).ToArray() });
        var first = await AcceptSyncAsync(route, catalog);
        var reversed = await AcceptSyncAsync(route, catalog with { Entries = catalog.Entries.Reverse().ToArray() });
        Assert.Equal(JsonSerializer.Serialize(first.Catalog, HarnessJson.Options), JsonSerializer.Serialize(reversed.Catalog, HarnessJson.Options));
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ["MCP.One"]), fixture.Options())).Data;
        Assert.Equal(["MCP.One"], selected.Extensions!.DefinitionVersions!.Keys);
        Assert.Equal(["MCP.One"], (await WorkspaceAsync(route)).Extensions!.DefinitionVersions!.Keys);
        var changed = catalog with { Entries = catalog.Entries.Select(entry => entry with { DefinitionVersion = new string('b', 64) }).ToArray() };
        using (var wrongHash = await SyncAsync(route, changed)) Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongHash.StatusCode);
        changed = WithHash(changed);
        Assert.NotEqual(catalog.Version, changed.Version);
        await AcceptSyncAsync(route, changed);
        Assert.Equal(changed.Version, (await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).Catalog!.Version);
    }

    [Fact]
    public async Task Applying_selection_is_atomic_idempotent_private_and_fences_old_generation()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var old = await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId,
            new SendMessageCommand { Body = "Fixed retained history", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        var key = fixture.Options();
        var command = Request(route, catalog, ["skill-one", "mcp-one"]);
        var applied = await Admin.RequestReceiverExtensionsAsync(route.ProjectId, command, key);
        Assert.Equal(1, applied.Data.Generation);
        Assert.Equal("pending", applied.Data.State);
        Assert.Equal(["mcp-one", "skill-one"], applied.Data.Extensions!.ExtensionIds);
        Assert.Equal(applied.CommandId, (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, command, key)).CommandId);
        Assert.Contains((await Queries.GetMessagesAsync(route.ProjectId, null, null)).Items, message => message.MessageId == old.Data.MessageId);
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, command, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, conflict.Code);
        using (var changed = await ReportAsync(route, Ready())) Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        using (var own = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId}"))
            Assert.Equal(catalog.Version, own.RootElement.GetProperty("data").GetProperty("workspace").GetProperty("extensions").GetProperty("catalog_version").GetString());
        using (var other = await fixture.GetJsonAsync(route.World.Lead.Client, $"/api/v1/projects/{route.ProjectId}/members"))
        {
            var target = other.RootElement.GetProperty("data").GetProperty("members").EnumerateArray().Single(item => item.GetProperty("membership_id").GetGuid() == route.MembershipId);
            Assert.Equal(JsonValueKind.Null, target.GetProperty("workspace").ValueKind);
            Assert.Equal(JsonValueKind.Null, target.GetProperty("receiver").GetProperty("workspace").ValueKind);
        }
        await AcceptReportAsync(route, Ready(applied.Data, Report(catalog, ["skill-one", "mcp-one"])));
        Assert.Equal("ready", (await WorkspaceAsync(route)).State);
    }

    [Fact]
    public async Task Managed_ready_requires_exact_native_set_catalog_and_clean_applied_state()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var pending = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ["mcp-one"]), fixture.Options())).Data;
        var valid = Report(catalog, ["mcp-one"]);
        foreach (var receipt in new ReceiverExtensionReport?[] { null, valid with { ExtensionIds = [] }, valid with { ExtensionIds = ["mcp-one", "skill-one"] },
            valid with { ExtensionIds = ["mcp-one", "mcp-one"] }, valid with { CatalogVersion = new string('0', 64) }, valid with { State = "pending" },
            valid with { ErrorCode = "unconfirmed" }, valid with { State = "failed", ErrorCode = "native_rejected" } })
        {
            using var rejected = await ReportAsync(route, Ready(pending, receipt));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        Assert.Equal("pending", (await WorkspaceAsync(route)).State);
        await AcceptReportAsync(route, Ready(pending, valid));
        Assert.Equal("applied", (await WorkspaceAsync(route)).Applied!.Extensions!.State);
    }

    [Fact]
    public async Task Explicit_empty_selection_is_not_legacy_unconfigured_and_survives_normal_restart()
    {
        var route = await RouteAsync();
        Assert.Null((await WorkspaceAsync(route)).Extensions);
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var pending = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options())).Data;
        Assert.NotNull(pending.Extensions);
        Assert.Empty(pending.Extensions.ExtensionIds);
        await AcceptReportAsync(route, Ready(pending, Report(catalog, [])));
        var restarted = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        Assert.Equal(2, restarted.Generation);
        Assert.Equal(catalog.Version, restarted.Extensions!.CatalogVersion);
        Assert.Empty(restarted.Extensions.ExtensionIds);
    }

    [Fact]
    public async Task Unsupported_catalog_stale_catalog_unknown_duplicate_and_reserved_ids_cannot_reopen()
    {
        var route = await RouteAsync();
        var catalog = Catalog(exclusive: false);
        await AcceptSyncAsync(route, catalog);
        var unsupported = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, unsupported.Code);
        catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        foreach (var ids in new string[][] { ["unknown"], ["mcp-one", "mcp-one"], ["harnesshub"], ["Hub"], ["bad/id"], ["mcp-one\n"], ["\ud800"] })
        {
            var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ids), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        }
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId,
            Request(route, catalog, []) with { ExpectedCatalogVersion = new string('0', 64) }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);
        Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
    }

    [Fact]
    public async Task Busy_routes_are_not_interrupted_by_import()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        foreach (var activity in new[] { ReceiverActivities.Responding, ReceiverActivities.Queued })
        {
            await AcceptReportAsync(route, Ready(), activity);
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ResourceBusy, error.Code);
            Assert.Equal(0, (await WorkspaceAsync(route)).Generation);
        }
        await AcceptReportAsync(route, Ready());
        var interaction = (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate,
            new CreateInteractionCommand { Kind = "confirm", Title = "Fixed native confirmation", NativeRef = "fixed-native", MembershipId = route.MembershipId, ExpiresInSeconds = 600 })).Data;
        using (var waiting = await ReportAsync(route, Ready(), ReceiverActivities.WaitingUser, waiting: interaction.InteractionId))
            Assert.True(waiting.IsSuccessStatusCode, await waiting.Content.ReadAsStringAsync());
        var waitingError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, waitingError.Code);
        using (var unknown = await ReportAsync(route, Ready(), unknown: 1)) Assert.True(unknown.IsSuccessStatusCode);
        var unknownError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, unknownError.Code);
    }

    [Fact]
    public async Task Instance_replacement_expiry_and_revocation_reject_stale_control()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var replacement = route.CopyWithNewInstance();
        await AcceptReportAsync(replacement, Ready());
        Assert.False((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).Online);
        using (var stale = await SyncAsync(route, catalog)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await AcceptSyncAsync(replacement, catalog);
        var wrongInstance = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, []), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, wrongInstance.Code);
        fixture.Clock.Offset = TimeSpan.FromMinutes(10);
        try
        {
            Assert.False((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).Online);
            using var expired = await SyncAsync(replacement, catalog);
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await Admin.RevokeConnectorAsync(route.ConnectorId, fixture.Options());
        using (var revoked = await SyncAsync(replacement, catalog)) Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Catalog_change_preserves_intent_but_cannot_confirm_an_obsolete_definition()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var pending = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ["mcp-one"]), fixture.Options())).Data;
        var changed = WithHash(catalog with { Entries = catalog.Entries.Select(entry => entry with { DefinitionVersion = new string('b', 64) }).ToArray() });
        await AcceptSyncAsync(route, changed);
        Assert.Equal(catalog.Version, (await WorkspaceAsync(route)).Extensions!.CatalogVersion);
        using (var invalid = await ReportAsync(route, Ready(pending, Report(catalog, ["mcp-one"]))))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var failed = new ReceiverWorkspaceReport { Generation = pending.Generation, RequestId = pending.RequestId, State = "failed", ErrorCode = "native_start_failed",
            Extensions = Report(catalog, ["mcp-one"]) with { State = "failed", ErrorCode = "catalog_changed" } };
        await AcceptReportAsync(route, failed);
        Assert.Equal("failed", (await WorkspaceAsync(route)).State);
        var retry = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, changed, [], pending.Generation), fixture.Options())).Data;
        Assert.Equal(2, retry.Generation);
    }

    [Fact]
    public async Task Different_conversations_keep_independent_complete_selections_and_direct_chat_is_supported()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var direct = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.ConnectorId }, fixture.Options())).Data;
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        var other = route.CopyTo(direct.ProjectId, member.MembershipId);
        await AcceptReportAsync(other, Ready());
        var one = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ["mcp-one"]), fixture.Options())).Data;
        var two = (await Admin.RequestReceiverExtensionsAsync(other.ProjectId, Request(other, catalog, ["skill-one"]), fixture.Options())).Data;
        Assert.Equal(["mcp-one"], one.Extensions!.ExtensionIds);
        Assert.Equal(["skill-one"], two.Extensions!.ExtensionIds);
        Assert.Equal(["mcp-one"], (await WorkspaceAsync(route)).Extensions!.ExtensionIds);
        Assert.Equal(["skill-one"], (await WorkspaceAsync(other)).Extensions!.ExtensionIds);
    }

    [Fact]
    public async Task Replacing_selected_connector_clears_the_previous_connectors_selection()
    {
        var route = await RouteAsync();
        var direct = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.ConnectorId }, fixture.Options())).Data;
        var member = Assert.Single((await Queries.GetMembersAsync(direct.ProjectId)).Members);
        route = route.CopyTo(direct.ProjectId, member.MembershipId);
        await AcceptReportAsync(route, Ready());
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var pending = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, ["mcp-one"]), fixture.Options())).Data;
        await AcceptReportAsync(route, Ready(pending, Report(catalog, ["mcp-one"])));
        var next = (await Admin.CreateConnectorAsync(route.World.Developer.Agent.AgentId,
            new CreateConnectorCommand { EntryType = "http", ProjectAllowlist = [route.ProjectId] }, fixture.Options())).Data;
        await Admin.RevokeConnectorAsync(route.ConnectorId, fixture.Options());
        await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = next.ConnectorId }, fixture.Options());
        var changed = await WorkspaceAsync(route);
        Assert.Null(changed.Extensions);
        Assert.Equal(0, changed.Generation);
    }

    [Fact]
    public async Task Invalid_metadata_is_rejected_without_echoing_configuration_or_logging_it()
    {
        var route = await RouteAsync();
        var valid = Catalog();
        foreach (var bad in new[] { valid with { Version = new string('0', 64) },
            WithHash(valid with { Entries = [valid.Entries[0] with { ExtensionId = "harnesshub" }] }),
            WithHash(valid with { Entries = [valid.Entries[0] with { DefinitionVersion = "PRIVATE_RAW_CONFIGURATION" }] }),
            WithHash(valid with { Entries = [valid.Entries[0] with { DisplayName = "PRIVATE_RAW_CONFIGURATION\n" }] }),
            WithHash(valid with { Entries = [valid.Entries[0] with { Kind = "untrusted" }] }),
            WithHash(valid with { Entries = [valid.Entries[0], valid.Entries[0]] }) })
        {
            using var rejected = await SyncAsync(route, bad);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain("PRIVATE_RAW_CONFIGURATION", await rejected.Content.ReadAsStringAsync());
        }
        using var unknown = await route.Client.PostAsync(Endpoint, new StringContent("{\"receiver_instance_id\":\"" + route.InstanceId + "\",\"catalog\":{},\"secret\":\"PRIVATE_RAW_CONFIGURATION\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("PRIVATE_RAW_CONFIGURATION", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Delegation_import_keeps_fixed_directory_and_respects_directory_lock_and_archive()
    {
        var group = await RouteAsync();
        var path = Path.Combine(fixture.DataDirectory, "extension-task-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var proposal = (await fixture.InvokeLegacyCommandAsync<ProposalView>(group.World.Lead.Client, group.ProjectId, CommandOperations.ProposalsCreate,
            new CreateProposalCommand { Title = "Fixed extension delegation", Description = "Fixed description", Acceptance = ["Fixed acceptance"],
                SuggestedExecutorAgentId = group.World.Developer.Agent.AgentId })).Data;
        var decided = (await fixture.GetService<ICommandService>().DecideProposalAsync(group.ProjectId,
            new DecideProposalCommand { ProposalId = proposal.ProposalId, ExpectedVersion = proposal.Version, Decision = "confirm", WorkspacePath = path }, fixture.Options())).Data;
        Assert.NotNull(decided.ConversationProjectId);
        var scopeId = decided.ConversationProjectId!.Value;
        var member = Assert.Single((await Queries.GetMembersAsync(scopeId)).Members);
        var route = group.CopyTo(scopeId, member.MembershipId);
        var initial = await WorkspaceAsync(route);
        await AcceptReportAsync(route, Ready(initial) with { ActualPath = path });
        var catalog = Catalog();
        await AcceptSyncAsync(route, catalog);
        var changed = (await Admin.RequestReceiverExtensionsAsync(scopeId, Request(route, catalog, ["skill-one"], initial.Generation), fixture.Options())).Data;
        Assert.Equal(path, changed.RequestedPath);
        await AcceptReportAsync(route, Ready(changed, Report(catalog, ["skill-one"])) with { ActualPath = path });
        var project = (await Queries.GetSnapshotAsync(scopeId)).Project;
        await Admin.MarkTaskDirectoryUnavailableAsync(scopeId, new TaskDirectoryUnavailableCommand { ExpectedVersion = project.Version }, fixture.Options());
        var locked = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(scopeId,
            Request(route, catalog, [], changed.Generation), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, locked.Code);
        var root = await Queries.GetTaskAsync(scopeId, decided.TaskId!.Value);
        await Admin.ArchiveTaskConversationAsync(group.ProjectId, new TaskConversationCommand { TaskId = root.Task.TaskId, ExpectedVersion = root.Task.Version }, fixture.Options());
        var archived = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(scopeId,
            Request(route, catalog, [], changed.Generation), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, archived.Code);
    }

    [Fact]
    public async Task Unconfigured_failure_receipt_cannot_persist_unbounded_or_untrusted_catalog_text()
    {
        var route = await RouteAsync();
        var failed = new ReceiverWorkspaceReport { Generation = 0, State = "failed", ErrorCode = "native_start_failed",
            Extensions = new ReceiverExtensionReport { CatalogVersion = "PRIVATE_RAW_CONFIGURATION", ExtensionIds = [], State = "failed", ErrorCode = "unconfirmed" } };
        using var rejected = await ReportAsync(route, failed);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.DoesNotContain("PRIVATE_RAW_CONFIGURATION", await rejected.Content.ReadAsStringAsync());
    }

    private sealed class Route(World world, Guid membershipId, Guid? projectId = null)
    {
        public World World { get; } = world;
        public Guid ProjectId { get; } = projectId ?? world.Project.ProjectId;
        public Guid MembershipId { get; } = membershipId;
        public Guid ConnectorId => World.Developer.Connector.ConnectorId;
        public HttpClient Client => World.Developer.Client;
        public Guid InstallationId { get; init; } = Guid.NewGuid();
        public Guid InstanceId { get; init; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
        public Route CopyWithNewInstance() => new(World, MembershipId, ProjectId) { InstallationId = InstallationId, StartedAt = StartedAt.AddSeconds(1) };
        public Route CopyTo(Guid projectId, Guid membershipId) => new(World, membershipId, projectId)
        { InstallationId = InstallationId, InstanceId = InstanceId, StartedAt = StartedAt, Seq = Seq };
    }

    private async Task<Route> RouteAsync(bool report = true)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var result = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = result.Data.Members.Single(row => row.AgentId == world.Developer.Agent.AgentId);
        var route = new Route(world, member.MembershipId);
        if (report) await AcceptReportAsync(route, Ready());
        return route;
    }

    private async Task<ReceiverWorkspaceView> WorkspaceAsync(Route route) =>
        (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(member => member.MembershipId == route.MembershipId).Workspace!;

    private static ReceiverWorkspaceReport Ready(ReceiverWorkspaceView? desired = null, ReceiverExtensionReport? extensions = null) => new()
    { Generation = desired?.Generation ?? 0, RequestId = desired?.RequestId, State = "ready", ActualPath = "D:\\fixed-extension-workspace", HostName = "fixed-machine", PathKind = "windows", Extensions = extensions };

    private Task<HttpResponseMessage> ReportAsync(Route route, ReceiverWorkspaceReport workspace, string activity = ReceiverActivities.Idle, int unknown = 0, Guid? waiting = null)
    {
        var seq = ++route.Seq;
        var command = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-extension-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }, [ReceiverCapabilityKeys.TaskConversations] = new() { State = "supported" } },
            Session = "ready", Activity = activity, ActivitySince = route.StartedAt,
            Queue = new ReceiverQueueCounts { Queued = activity == ReceiverActivities.Queued ? 1 : 0, InFlight = activity == ReceiverActivities.Responding ? 1 : 0,
                WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Failed = 0, Unknown = unknown }, Workspace = workspace,
            WaitingInteractionIds = waiting is { } waitingId ? [waitingId] : []
        };
        return fixture.PostCommandRawAsync(route.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }

    private async Task AcceptReportAsync(Route route, ReceiverWorkspaceReport workspace, string activity = ReceiverActivities.Idle)
    {
        using var response = await ReportAsync(route, workspace, activity);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Skill_request_support_is_explicit_and_never_inferred_from_online()
    {
        var route = await RouteAsync();
        var catalog = Catalog();
        using (var defaultSync = await SyncAsync(route, catalog))
            Assert.True(defaultSync.IsSuccessStatusCode, await defaultSync.Content.ReadAsStringAsync());
        Assert.False((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).SkillRequestsSupported);

        using (var supported = await route.Client.PostAsync(Endpoint, Body(new ReceiverExtensionsSync
        {
            ReceiverInstanceId = route.InstanceId, Catalog = catalog, SkillRequestsSupported = true
        })))
            Assert.True(supported.IsSuccessStatusCode, await supported.Content.ReadAsStringAsync());
        Assert.True((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).SkillRequestsSupported);
    }

    [Fact]
    public async Task Skill_requests_write_is_retired_and_historical_rows_remain_readable_without_redistribution()
    {
        var route = await RouteAsync();
        var retired = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AddReceiverSkillAsync(route.ConnectorId, new AddReceiverSkillCommand
        {
            Path = "D:\\Skills\\review\\SKILL.md",
            DisplayName = "固定 Skill",
            Description = "Fixed skill request"
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, retired.Code);

        // Seed a historical pending request directly in storage to prove Hub preserves old rows without redistributing them.
        var historical = ReceiverSkillRequest.Create(route.ConnectorId, "D:\\Skills\\review\\SKILL.md", "固定 Skill", "Historical skill request", fixture.Clock.UtcNow);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(historical);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        // Pending pull returns empty even when historical pending rows exist, while preserving live-lease fencing.
        Assert.Empty((await PendingSkillsAsync(route)).Requests);

        using (var wrongInstance = await route.Client.GetAsync(
            $"/api/v1/receiver-skill-requests?receiver_instance_id={Guid.NewGuid()}"))
            Assert.Equal(HttpStatusCode.Conflict, wrongInstance.StatusCode);

        using (var badStatus = await ReportSkillAsync(route, new ReceiverSkillRequestReport
        {
            ReceiverInstanceId = route.InstanceId, RequestId = historical.Id, Status = ReceiverSkillRequestStatuses.Pending
        }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus.StatusCode);

        // Legacy in-flight report completion and read-only desktop inspection remain compatible.
        using (var report = await ReportSkillAsync(route, new ReceiverSkillRequestReport
        {
            ReceiverInstanceId = route.InstanceId, RequestId = historical.Id, Status = ReceiverSkillRequestStatuses.Saved
        }))
        {
            Assert.True(report.IsSuccessStatusCode, await report.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await report.Content.ReadAsStringAsync());
            Assert.Equal(ReceiverSkillRequestStatuses.Saved, json.RootElement.GetProperty("data").GetProperty("status").GetString());
        }

        var desktop = (await Admin.GetReceiverSkillRequestsAsync(route.ConnectorId)).Requests.Single();
        Assert.Equal(historical.Id, desktop.RequestId);
        Assert.Equal(ReceiverSkillRequestStatuses.Saved, desktop.Status);

        using (var other = await ReportSkillAsync(route, new ReceiverSkillRequestReport
        {
            ReceiverInstanceId = route.InstanceId, RequestId = Guid.NewGuid(), Status = ReceiverSkillRequestStatuses.Failed, Error = "fixed failure"
        }))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task Skill_request_write_endpoint_is_retired_without_creating_rows()
    {
        var route = await RouteAsync();
        foreach (var path in new[] { "relative/SKILL.md", "D:\\Skills\\review\\README.md", "D:\\Skills\\review\\SKILL.md" })
        {
            var retired = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.AddReceiverSkillAsync(
                route.ConnectorId, new AddReceiverSkillCommand { Path = path }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, retired.Code);
        }
        Assert.Empty((await Admin.GetReceiverSkillRequestsAsync(route.ConnectorId)).Requests);
    }

    [Fact]
    public async Task Archived_friend_and_revoked_connector_are_rejected_with_localized_message()
    {
        var route = await RouteAsync();
        await AcceptSyncAsync(route, Catalog());

        // Archiving the friend keeps its connector unrevoked by design, yet extension/skill reads still enforce TokenRevoked.
        var agentId = route.World.Developer.Agent.AgentId;
        var version = route.World.Developer.Agent.Version;
        await Admin.UpdateAgentAsync(agentId, new UpdateAgentCommand { Archived = true, ExpectedVersion = version }, fixture.Options());
        var extError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverExtensionsAsync(route.ConnectorId));
        Assert.Equal(BusinessErrorCodes.TokenRevoked, extError.Code);
        var skillError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverSkillRequestsAsync(route.ConnectorId));
        Assert.Equal(BusinessErrorCodes.TokenRevoked, skillError.Code);

        // Localized zh-CN error copy translates the server message instead of returning raw English.
        Assert.Equal("该接入端或好友已停用。", HarnessHub.Application.Localization.ServerText.LocalizeError(extError.Message, "zh-CN"));

        // Restoring the friend and revoking the connector still rejects reads with TokenRevoked.
        await Admin.UpdateAgentAsync(agentId, new UpdateAgentCommand { Archived = false, ExpectedVersion = version + 1 }, fixture.Options());
        await Admin.RevokeConnectorAsync(route.ConnectorId, fixture.Options());
        var revokedError = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.GetReceiverExtensionsAsync(route.ConnectorId));
        Assert.Equal(BusinessErrorCodes.TokenRevoked, revokedError.Code);
    }

    private async Task<ReceiverSkillRequestsView> PendingSkillsAsync(Route route)
    {
        using var json = await fixture.GetJsonAsync(route.Client,
            $"/api/v1/receiver-skill-requests?receiver_instance_id={route.InstanceId}");
        return json.RootElement.GetProperty("data").Deserialize<ReceiverSkillRequestsView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> ReportSkillAsync(Route route, ReceiverSkillRequestReport report) =>
        route.Client.PostAsync("/api/v1/receiver-skill-requests/report", Body(report));

    private Task<HttpResponseMessage> SyncAsync(Route route, ReceiverExtensionCatalog catalog) =>
        route.Client.PostAsync(Endpoint, Body(new ReceiverExtensionsSync { ReceiverInstanceId = route.InstanceId, Catalog = catalog }));

    private async Task<ReceiverExtensionsView> AcceptSyncAsync(Route route, ReceiverExtensionCatalog catalog)
    {
        using var response = await SyncAsync(route, catalog);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, content);
        using var json = JsonDocument.Parse(content);
        return json.RootElement.GetProperty("data").Deserialize<ReceiverExtensionsView>(HarnessJson.Options)!;
    }

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value, HarnessJson.Options), Encoding.UTF8, "application/json");
    private static RequestReceiverExtensionsCommand Request(Route route, ReceiverExtensionCatalog catalog, string[] ids, long generation = 0) => new()
    { MembershipId = route.MembershipId, ExpectedGeneration = generation, ExpectedConnectorId = route.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId,
        ExpectedCatalogVersion = catalog.Version, ExtensionIds = ids };
    private static ReceiverExtensionReport Report(ReceiverExtensionCatalog catalog, string[] ids) => new() { CatalogVersion = catalog.Version, ExtensionIds = ids, State = "applied" };
    private static ReceiverExtensionCatalog Catalog(bool exclusive = true) => WithHash(new ReceiverExtensionCatalog
    { Version = "", ExclusiveSelection = exclusive, Entries = [new() { ExtensionId = "mcp-one", Kind = "mcp", DisplayName = "Fixed MCP", DefinitionVersion = new string('a', 64) },
        new() { ExtensionId = "skill-one", Kind = "skill", DisplayName = "固定 Skill", Description = "Fixed metadata", DefinitionVersion = new string('a', 64) }] });
    private static ReceiverExtensionCatalog WithHash(ReceiverExtensionCatalog catalog)
    {
        var text = new StringBuilder("receiver-extensions-v1\n").Append(catalog.ExclusiveSelection ? '1' : '0').Append(':')
            .Append(catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var entry in catalog.Entries.OrderBy(entry => entry.ExtensionId, StringComparer.Ordinal))
        { Part(entry.ExtensionId); Part(entry.Kind); Part(entry.DefinitionVersion); Part(entry.DisplayName); Part(entry.Description ?? ""); }
        return catalog with { Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))) };
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
