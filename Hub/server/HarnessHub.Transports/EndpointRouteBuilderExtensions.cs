using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HarnessHub.Transports;

public static class EndpointRouteBuilderExtensions
{
    public static IEndpointRouteBuilder MapHarnessHubEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Public, unauthenticated update delivery (docs/contracts/app-updates.md); the
        // gateway maps the same routes from its own deployment directory.
        endpoints.MapHarnessHubUpdateEndpoints();

        endpoints.MapGet(
            "/health/live",
            () => Results.Json(new { status = "alive" }, HarnessJson.Options));

        endpoints.MapGet(
            "/health/ready",
            async (IStorageInitializer storage, HttpContext context) =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));

                var ready = await storage.IsReadyAsync(timeout.Token);
                return ready
                    ? Results.Json(
                        new { status = "ready", database = "ready", contract_version = ContractInfo.Version },
                        HarnessJson.Options)
                    : Results.Json(
                        new { status = "not_ready", reason = "storage_unavailable" },
                        HarnessJson.Options,
                        statusCode: StatusCodes.Status503ServiceUnavailable);
            });

        // Meta is public version information; it never exposes credentials or connection details.
        endpoints.MapGet(
            "/api/v1/meta",
            (IMetaQuery meta, HttpContext context) =>
            {
                var view = meta.GetMeta();
                view = view with { Entries = view.Entries with { FlatMessageTimeline = false } };
                // Strict older clients reject unfamiliar capability fields.
                if (context.Request.Headers[DesktopProtocol.NativePrewarmHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverNativePrewarm = false } };
                if (context.Request.Headers[DesktopProtocol.UpdatesHeader] == DesktopProtocol.UpdatesVersion)
                    view = view with { Entries = view.Entries with { Updates = true } };
                if (context.Request.Headers[DesktopProtocol.ReceiverGroupWorkflowsHeader] != "1")
                    view = view with { Entries = view.Entries with { ReceiverEndpointProfiles = false, ReceiverDirectoryVerify = false } };
                if (context.Request.Headers[DesktopProtocol.ReceiverDirectoryV2Header] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverDirectoryAbsolute = false, ReceiverEndpointWait = false } };
                if (context.Request.Headers[DesktopProtocol.BackgroundTaskDetailsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverBackgroundTaskDetails = false } };
                if (context.Request.Headers[DesktopProtocol.BackgroundTaskTargetsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverBackgroundTaskTargets = false } };
                if (context.Request.Headers[DesktopProtocol.BrowserPreviewsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverBrowserPreviews = false, ReceiverWebDrafts = false } };
                if (context.Request.Headers[DesktopProtocol.BrowserPreviewStreamHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverBrowserPreviewStream = false } };
                if (context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverBrowserInteractive = false } };
                if (context.Request.Headers[DesktopProtocol.UnifiedExtensionsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { UnifiedExtensions = false, MessageExtensionMentions = false } };
                if (context.Request.Headers[DesktopProtocol.BuiltinExtensionMentionsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { BuiltinExtensionMentions = false } };
                if (context.Request.Headers[DesktopProtocol.ToolHelpHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ToolHelp = false } };
                if (context.Request.Headers[DesktopProtocol.ReceiverDisplayMetadataHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverDisplayMetadata = false } };
                if (context.Request.Headers[DesktopProtocol.ModelMcpSurfaceHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ModelMcpSurface = false } };
                if (context.Request.Headers[DesktopProtocol.ReceiverModelSettingsIntentReadHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverModelSettingsIntentRead = false } };
                if (context.Request.Headers[DesktopProtocol.KeyVaultHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { KeyVault = false } };
                if (context.Request.Headers[DesktopProtocol.KeyVaultWebsiteAccountsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { KeyVaultWebsiteAccounts = false } };
                if (context.Request.Headers[DesktopProtocol.KeyVaultDeviceBindingsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { KeyVaultDeviceBindings = false } };
                if (context.Request.Headers[DesktopProtocol.FriendDefaultConnectorHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { FriendDefaultConnector = false } };
                if (context.Request.Headers[DesktopProtocol.ReceiverTurnProgressHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverTurnProgress = false } };
                if (context.Request.Headers[DesktopProtocol.CacheUsageHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { UsageCacheHits = false } };
                if (context.Request.Headers[DesktopProtocol.RequestUsageHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverRequestUsage = false } };
                if (context.Request.Headers[DesktopProtocol.BranchUsageHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { BranchUsage = false } };
                if (context.Request.Headers[DesktopProtocol.MemberTurnHistoryHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { MemberTurnHistory = false } };
                if (context.Request.Headers[DesktopProtocol.MemberTurnSnapshotsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { MemberTurnSnapshots = false } };
                if (context.Request.Headers[DesktopProtocol.ChatActivitySnapshotsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ChatActivitySnapshots = false } };
                if (context.Request.Headers[DesktopProtocol.ChatActivitySnapshotContextHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ChatActivitySnapshotContext = false } };
                if (context.Request.Headers[DesktopProtocol.ActivityAttributionsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ActivityAttributions = false } };
                if (context.Request.Headers[DesktopProtocol.TimelineActivitiesHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { TimelineActivities = false } };
                if (context.Request.Headers[DesktopProtocol.MemorySettingsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { ReceiverMemorySettings = false } };
                if (context.Request.Headers[DesktopProtocol.SideQuestionStartHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { SideQuestionStart = false } };
                if (context.Request.Headers[DesktopProtocol.NewBranchStartHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { NewBranchStart = false } };
                if (context.Request.Headers[DesktopProtocol.DeferredGroupBranchHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { DeferredGroupBranch = false } };
                if (context.Request.Headers[DesktopProtocol.NewBranchModelsHeader] != DesktopProtocol.Version)
                    view = view with { Entries = view.Entries with { NewBranchModels = false } };
                return ApiResults.Data(context, view);
            });

        // Receiver discovery (receiver-discovery §3) is its own group: it accepts only a receiver
        // credential, never a connector access token, and is not an MCP tool.
        var receivers = endpoints.MapGroup("/api/v1/receivers");
        receivers.AddEndpointFilter<ReceiverCredentialAuthenticationFilter>();
        receivers.MapPost(
            "/announce",
            (IReceiverDiscoveryService discovery, HttpContext context) => HandleAnnounceAsync(discovery, context));

        var api = endpoints.MapGroup("/api/v1");
        api.AddEndpointFilter<ConnectorAuthenticationFilter>();
        api.MapAttachmentUploads();

        // Key Vault HTTP endpoints expose metadata and friend entry submission/metadata updates only.
        // Neither decrypted secret reads nor generic outbound HTTP proxying are exposed here.
        api.MapGet("/key-vault/entries",
            (Guid? project_id, Guid? branch_id, string? category, string? site_domain, string? site_origin, IKeyVaultService vault, HttpContext context) => ApiResults.RunAsync(context, async () =>
                ApiResults.Data(context, await vault.ListVisibleEntriesAsync(project_id, branch_id, category, site_domain, site_origin, context.RequestAborted))));

        api.MapGet("/key-vault/entries/{entryId:guid}",
            (Guid entryId, Guid? project_id, Guid? branch_id, IKeyVaultService vault, HttpContext context) => ApiResults.RunAsync(context, async () =>
                ApiResults.Data(context, await vault.GetVisibleEntryAsync(entryId, project_id, branch_id, context.RequestAborted))));

        api.MapPost("/key-vault/entries",
            (IKeyVaultService vault, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                var options = RequireIdempotencyOptions(context);
                RequestBodyLimit.Apply(context, BusinessLimits.CommandBodyBytes);
                var command = await JsonSerializer.DeserializeAsync<CreateKeyVaultEntryCommand>(
                    context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The Key Vault entry payload is required.");
                return ApiResults.Command(context, await vault.CreateFriendEntryAsync(command, options, context.RequestAborted));
            }));

        api.MapPatch("/key-vault/entries/{entryId:guid}",
            (Guid entryId, IKeyVaultService vault, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                var options = RequireIdempotencyOptions(context);
                RequestBodyLimit.Apply(context, BusinessLimits.CommandBodyBytes);
                var command = await JsonSerializer.DeserializeAsync<UpdateKeyVaultEntryMetadataCommand>(
                    context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The Key Vault metadata update payload is required.");
                return ApiResults.Command(context, await vault.UpdateFriendEntryMetadataAsync(entryId, command, options, context.RequestAborted));
            }));

        api.MapPost("/key-vault/entries/{entryId:guid}/revoke",
            (Guid entryId, IKeyVaultService vault, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                var options = RequireIdempotencyOptions(context);
                RequestBodyLimit.Apply(context, BusinessLimits.CommandBodyBytes);
                var command = await JsonSerializer.DeserializeAsync<RevokeKeyVaultEntryCommand>(
                    context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The Key Vault revocation payload is required.");
                return ApiResults.Command(context, await vault.RevokeOwnPendingEntryAsync(entryId, command, options, context.RequestAborted));
            }));

        api.MapPost("/projects/{projectId:guid}/key-vault/browser-login",
            (Guid projectId, HarnessHub.Application.KeyVault.KeyVaultService vault, HttpContext context) =>
                ApiResults.RunAsync(context, async () =>
                {
                    RequestBodyLimit.Apply(context, BusinessLimits.CommandBodyBytes);
                    var request = await JsonSerializer.DeserializeAsync<BrowserLoginRequest>(
                        context.Request.Body, HarnessJson.Options, context.RequestAborted)
                        ?? throw Fail.Validation("The browser login payload is required.");
                    return ApiResults.Data(context, await vault.ExecuteBrowserLoginAsync(projectId, request, context.RequestAborted));
                }));

        api.MapPost("/receiver-costs/sync",
            (IReceiverCostService costs, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverCostSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The cost synchronization body is required.");
                return ApiResults.Data(context, await costs.SyncAsync(command, context.RequestAborted));
            }));
        api.MapGet("/receiver-launches/pending",
            (IReceiverLaunchService launches, HttpContext context) => ApiResults.RunAsync(context, async () =>
                ApiResults.Data(context, await launches.PendingAsync(context.RequestAborted))));

        api.MapPost("/receiver-launches/claim",
            (IReceiverLaunchService launches, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverLaunchClaim>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The launch claim body is required.");
                return ApiResults.Data(context, await launches.ClaimAsync(command, context.RequestAborted));
            }));

        api.MapPost("/receiver-launches/state",
            (IReceiverLaunchService launches, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var report = await JsonSerializer.DeserializeAsync<ReceiverLaunchStateReport>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The launch state body is required.");
                await launches.ReportStateAsync(report, context.RequestAborted);
                return ApiResults.Data(context, new { ok = true });
            }));

        api.MapPost("/receiver-endpoint/sync",
            (IReceiverEndpointService endpoints, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverEndpointSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The receiver endpoint profile is required.");
                return ApiResults.Data(context, await endpoints.SyncAsync(command, context.RequestAborted));
            }));

        api.MapPost("/receiver-usage/sync",
            (IReceiverUsageService usage, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverUsageSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The usage synchronization body is required.");
                return ApiResults.Data(context, await usage.SyncAsync(command, context.RequestAborted));
            }));

        api.MapPost("/receiver-request-usage/sync",
            (IReceiverUsageService usage, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                RequestBodyLimit.Apply(context, 1024 * 1024);
                var command = await JsonSerializer.DeserializeAsync<ReceiverRequestUsageSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The request usage synchronization body is required.");
                return ApiResults.Data(context, await usage.SyncRequestsAsync(command, context.RequestAborted));
            }));

        // Account-level quota per connector (receiver-quotas.md §3); no project or route required, not an MCP tool.
        api.MapPost("/receiver-quotas/sync",
            (IReceiverQuotaService quotas, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverQuotaSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The quota synchronization body is required.");
                return ApiResults.Data(context, await quotas.SyncAsync(command, context.RequestAborted));
            }));

        // Instance-scoped receiver control, including friends with no project routes.
        // This is intentionally not an MCP tool or a remote administration endpoint.
        api.MapGet("/receiver-model-settings/intent",
            (Guid receiver_instance_id, bool? supports_branch_overrides, bool? supports_service_tiers,
                IReceiverModelSettingsService settings, HttpContext context) => ApiResults.RunAsync(context, async () =>
                ApiResults.Data(context, await settings.ReadIntentAsync(receiver_instance_id, supports_branch_overrides == true,
                    supports_service_tiers == true, context.RequestAborted))));

        api.MapPost("/receiver-model-settings/sync",
            (IReceiverModelSettingsService settings, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverModelSettingsSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The model settings synchronization body is required.");
                return ApiResults.Data(context, await settings.SyncAsync(command, context.RequestAborted));
            }));

        api.MapPost("/receiver-extensions/sync",
            (IReceiverExtensionsService extensions, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var command = await JsonSerializer.DeserializeAsync<ReceiverExtensionsSync>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The extension synchronization body is required.");
                return ApiResults.Data(context, await extensions.SyncAsync(command, context.RequestAborted));
            }));

        api.MapGet("/receiver-shared-skills/{skillId:guid}/bundle",
            (Guid skillId, int version, Guid receiver_instance_id, IReceiverExtensionsService extensions, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context,
                    await extensions.GetSharedSkillBundleAsync(skillId, version, receiver_instance_id, context.RequestAborted))));

        api.MapGet("/receiver-skill-requests",
            (Guid receiver_instance_id, IReceiverSkillRequestService requests, HttpContext context) => ApiResults.RunAsync(context, async () =>
                ApiResults.Data(context, await requests.GetPendingAsync(receiver_instance_id, context.RequestAborted))));

        api.MapPost("/receiver-skill-requests/report",
            (IReceiverSkillRequestService requests, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes) throw RequestBodyLimit.Exceeded();
                var report = await JsonSerializer.DeserializeAsync<ReceiverSkillRequestReport>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
                    ?? throw Fail.Validation("The Skill request report body is required.");
                return ApiResults.Data(context, await requests.ReportAsync(report, context.RequestAborted));
            }));

        api.MapGet(
            "/projects",
            (IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetProjectsAsync(context.RequestAborted,
                    string.Equals(context.Request.Query["include_task_conversations"], "true", StringComparison.OrdinalIgnoreCase)))));

        api.MapGet("/receiver-workspaces",
            (Guid receiver_instance_id, IReceiverWorkspaceService workspaces, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context,
                    await workspaces.GetAsync(receiver_instance_id, context.RequestAborted))));

        api.MapGet("/receiver-workspaces/events",
            (Guid receiver_instance_id, bool? inbox_wake, bool? native_prewarm, IReceiverWorkspaceService workspaces, HttpContext context) =>
                HandleWorkspaceEventsAsync(receiver_instance_id, inbox_wake == true, native_prewarm == true, context, workspaces));

        api.MapPost("/receiver-memory/settings/sync",
            (IReceiverMemoryService memory, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                RequestBodyLimit.Apply(context, 16 * 1024);
                var command = await JsonSerializer.DeserializeAsync<ReceiverMemorySettingsSync>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("A memory settings synchronization body is required.");
                return ApiResults.Data(context, await memory.SyncSettingsAsync(command, context.RequestAborted));
            }));

        api.MapPost("/projects/{projectId:guid}/receiver-resources/sync",
            (Guid projectId, IReceiverResourceService resources, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                RequestBodyLimit.Apply(context, 1536 * 1024);
                var command = await JsonSerializer.DeserializeAsync<ReceiverResourceSync>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("A workspace resource synchronization body is required.");
                return ApiResults.Data(context, await resources.SyncAsync(projectId, command, context.RequestAborted));
            }));

        api.MapPost("/projects/{projectId:guid}/browser-previews/report",
            (Guid projectId, IBrowserPreviewService previews, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                RequestBodyLimit.Apply(context, BrowserPreviewService.MaxReportBodyBytes);
                var report = await JsonSerializer.DeserializeAsync<BrowserPreviewReport>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("A browser preview report is required.");
                return ApiResults.Data(context, await previews.ReportAsync(projectId, report, context.RequestAborted));
            }));

        api.MapGet("/projects/{projectId:guid}/browser-previews/stream",
            (Guid projectId, BrowserPreviewService previews, HttpContext context) =>
                BrowserPreviewWebSockets.HandleReceiverAsync(projectId, context, previews));

        api.MapGet("/projects/{projectId:guid}/browser-sites",
            (Guid projectId, Guid membership_id, Guid receiver_instance_id, Guid? branch_id,
             IBrowserPreviewService previews, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context,
                    await previews.GetBrowserSitesForReceiverAsync(projectId, membership_id, receiver_instance_id, branch_id, context.RequestAborted))));

        api.MapPost("/projects/{projectId:guid}/receiver-event-failures",
            (Guid projectId, IReceiverEventFailureService failures, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                RequestBodyLimit.Apply(context, 16 * 1024);
                var command = await JsonSerializer.DeserializeAsync<ReportReceiverEventFailureCommand>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("An event failure body is required.");
                return ApiResults.Data(context, await failures.ReportAsync(projectId, command, context.RequestAborted));
            }));

        api.MapPost("/projects/{projectId:guid}/receiver-turn-controls/sync",
            (Guid projectId, IReceiverTurnControlService controls, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                var command = await JsonSerializer.DeserializeAsync<ReceiverTurnControlSyncCommand>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("A turn-control synchronization body is required.");
                return ApiResults.Data(context, await controls.SyncAsync(projectId, command, context.RequestAborted));
            }));

        // receiver-work.md §3: desktop-only display data; HTTP only, never an MCP tool or a harness read.
        api.MapPost("/projects/{projectId:guid}/receiver-work/sync",
            (Guid projectId, IReceiverWorkService work, HttpContext context) => ApiResults.RunAsync(context, async () =>
            {
                RequestBodyLimit.Apply(context, ReceiverWorkLimits.MaxBodyBytes);
                var command = await JsonSerializer.DeserializeAsync<ReceiverWorkSyncCommand>(context.Request.Body,
                    HarnessJson.Options, context.RequestAborted) ?? throw Fail.Validation("A work synchronization body is required.");
                return ApiResults.Data(context, await work.SyncAsync(projectId, command, context.RequestAborted));
            }));

        api.MapGet(
            "/projects/{projectId:guid}/participation/context",
            (Guid projectId, Guid membership_id, Guid? branch_id, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(
                    context,
                    await queries.GetParticipationContextAsync(projectId, membership_id, branch_id, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/members",
            (Guid projectId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetMembersAsync(projectId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/messages",
            (Guid projectId, string? before, Guid? thread_id, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetMessagesAsync(projectId, before, thread_id, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/messages/{messageId:guid}",
            (Guid projectId, Guid messageId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetMessageAsync(projectId, messageId, context.RequestAborted))));

        // Attachment bytes are granted by the same message read, never by a caller-supplied storage reference.
        api.MapGet(
            "/projects/{projectId:guid}/messages/{messageId:guid}/attachments/{attachmentId:guid}",
            (Guid projectId, Guid messageId, Guid attachmentId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, () => MessageAttachmentDownload.ReadAsync(queries, projectId, messageId, attachmentId, context)));

        // conversation-branches.md §7.2: the referencing message is the grant; only the branches it names.
        api.MapGet(
            "/projects/{projectId:guid}/messages/{messageId:guid}/branch-context",
            (Guid projectId, Guid messageId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetMessageBranchContextAsync(projectId, messageId, context.RequestAborted))));

        // conversation-branches.md §6: read-only branch list; deliberately not an MCP tool.
        api.MapGet(
            "/projects/{projectId:guid}/branches",
            (Guid projectId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetConversationBranchesAsync(projectId, context.RequestAborted))));

        // Receiver bookkeeping (acp-participation §8.2); deliberately not an MCP tool.
        api.MapGet(
            "/projects/{projectId:guid}/actions/{actionId}/outputs",
            (Guid projectId, string actionId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetActionOutputsAsync(projectId, actionId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/tasks",
            (Guid projectId, string? state, string? cursor, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetTasksAsync(projectId, state, cursor, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/tasks/{taskId:guid}",
            (Guid projectId, Guid taskId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetTaskAsync(projectId, taskId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/snapshot",
            (Guid projectId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetSnapshotAsync(projectId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/interactions",
            (Guid projectId, string? state, string? cursor, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetInteractionsAsync(projectId, state, cursor, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/interactions/{interactionId:guid}",
            (Guid projectId, Guid interactionId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetInteractionAsync(projectId, interactionId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/proposals",
            (Guid projectId, string? state, string? cursor, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetProposalsAsync(projectId, state, cursor, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/proposals/{proposalId:guid}",
            (Guid projectId, Guid proposalId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetProposalAsync(projectId, proposalId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/execution-approvals",
            (Guid projectId, string? state, string? cursor, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetExecutionApprovalsAsync(projectId, state, cursor, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/execution-approvals/{approvalId:guid}",
            (Guid projectId, Guid approvalId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetExecutionApprovalAsync(projectId, approvalId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/runs/{runId:guid}/tree",
            (Guid projectId, Guid runId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetRunTreeAsync(projectId, runId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/members/{agentId:guid}/status",
            (Guid projectId, Guid agentId, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetMemberStatusAsync(projectId, agentId, context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/usage",
            (Guid projectId, string? scope, Guid? scope_id, bool? active_only, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(
                    context,
                    await queries.GetUsageAsync(
                        projectId,
                        scope ?? UsageScopes.Project,
                        scope_id,
                        active_only ?? false,
                        context.RequestAborted))));

        api.MapGet(
            "/projects/{projectId:guid}/events",
            (Guid projectId, long? after, HttpContext context, IEventStreamService events) =>
                HandleEventsAsync(projectId, after, context, events));

        api.MapGet(
            "/projects/{projectId:guid}/inbox",
            (Guid projectId, long? after, IQueryService queries, HttpContext context) =>
                ApiResults.RunAsync(context, async () => ApiResults.Data(context, await queries.GetInboxAsync(projectId, after ?? 0, context.RequestAborted))));

        api.MapPost(
            "/projects/{projectId:guid}/commands",
            (Guid projectId, ICommandService commands, HttpContext context) =>
                HandleCommandAsync(projectId, commands, context));

        var options = endpoints.ServiceProvider.GetRequiredService<HarnessHubServerOptions>();
        if (options.McpEnabled)
        {
            endpoints.MapMcp(HarnessHub.Transports.Mcp.HarnessHubMcpSurfaces.LegacyPath);
            endpoints.MapMcp(HarnessHub.Transports.Mcp.HarnessHubMcpSurfaces.ModelPath);
        }

        return endpoints;
    }

    private static CommandOptions RequireIdempotencyOptions(HttpContext context)
    {
        var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new BusinessException(BusinessErrorCodes.ValidationError, "The Idempotency-Key header is required.");
        }
        return new CommandOptions { IdempotencyKey = idempotencyKey };
    }

    private static async Task<IResult> HandleCommandAsync(Guid projectId, ICommandService commands, HttpContext context)
    {
        return await ApiResults.RunAsync(context, async () =>
        {
            if (context.Request.ContentLength > BusinessLimits.CommandBodyBytes)
            {
                throw RequestBodyLimit.Exceeded();
            }

            var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new BusinessException(
                    BusinessErrorCodes.ValidationError,
                    "The Idempotency-Key header is required.");
            }

            var envelope = await JsonSerializer.DeserializeAsync<CommandEnvelope>(
                context.Request.Body,
                HarnessJson.Options,
                context.RequestAborted);

            if (envelope is null)
            {
                throw new BusinessException(BusinessErrorCodes.ValidationError, "The command envelope is required.");
            }

            if (!string.Equals(envelope.ContractVersion, ContractInfo.Version, StringComparison.Ordinal))
            {
                throw new BusinessException(
                    BusinessErrorCodes.UnsupportedContractVersion,
                    $"Only contract_version {ContractInfo.Version} is supported.");
            }

            if (envelope.Payload.ValueKind != JsonValueKind.Object)
            {
                throw new BusinessException(BusinessErrorCodes.ValidationError, "payload must be a JSON object.");
            }

            var options = new CommandOptions { IdempotencyKey = idempotencyKey };
            var cancellationToken = context.RequestAborted;

            // Only connector-safe operations are mapped. runs.mark_unknown / resources.release
            // and every admin operation deliberately have no HTTP route.
            DelegationRetirement.RequireSupportedOperation(envelope.Operation);
            switch (envelope.Operation)
            {
                case CommandOperations.MessagesSend:
                {
                    var command = Read<SendMessageCommand>(envelope.Payload);
                    var result = await commands.SendMessageAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.RunsStarted:
                {
                    var command = Read<StartRunCommand>(envelope.Payload);
                    var result = await commands.StartRunAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.RunsFinish:
                {
                    var command = Read<FinishRunCommand>(envelope.Payload);
                    var result = await commands.FinishRunAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.SpansCreate:
                {
                    var command = Read<CreateSpanCommand>(envelope.Payload);
                    var result = await commands.CreateSpanAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.TelemetryReport:
                {
                    var report = Read<RuntimeReport>(envelope.Payload);
                    var result = await commands.ReportTelemetryAsync(projectId, report, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.InboxAck:
                {
                    var command = Read<AcknowledgeInboxCommand>(envelope.Payload);
                    var result = await commands.AcknowledgeInboxAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.ParticipationReceipt:
                {
                    var command = Read<ParticipationReceiptCommand>(envelope.Payload);
                    var result = await commands.RecordParticipationReceiptAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                // interactions.respond and interactions.approval_revoke are desktop-only.
                case CommandOperations.InteractionsCreate:
                {
                    var command = Read<CreateInteractionCommand>(envelope.Payload);
                    DelegationRetirement.RequireSupportedInteraction(command);
                    var result = await commands.CreateInteractionAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.InteractionsWithdraw:
                {
                    var command = Read<WithdrawInteractionCommand>(envelope.Payload);
                    var result = await commands.WithdrawInteractionAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.InteractionsDelivery:
                {
                    var command = Read<ReportInteractionDeliveryCommand>(envelope.Payload);
                    var result = await commands.ReportInteractionDeliveryAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.InteractionsApprovalUse:
                {
                    var command = Read<UseInteractionApprovalCommand>(envelope.Payload);
                    var result = await commands.UseInteractionApprovalAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.InteractionsApprovalFinish:
                {
                    var command = Read<FinishInteractionApprovalCommand>(envelope.Payload);
                    var result = await commands.FinishInteractionApprovalAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.SessionTasksSet:
                {
                    var command = Read<SetSessionTaskCommand>(envelope.Payload);
                    var result = await commands.SetSessionTaskAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.ConnectionsHeartbeat:
                {
                    var command = Read<HeartbeatCommand>(envelope.Payload);
                    var result = await commands.HeartbeatAsync(command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                // Receiver commands are HTTP only: the model shares the connector, so they stay off MCP.
                case CommandOperations.ReceiversReport:
                {
                    var command = Read<ReceiverReportCommand>(envelope.Payload);
                    var result = await commands.ReportReceiverAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case ReceiverOperations.Thoughts:
                {
                    var command = Read<ReceiverThoughtsCommand>(envelope.Payload);
                    var result = await commands.SubmitReceiverThoughtsAsync(projectId, command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.ReceiversRenew:
                {
                    var command = Read<ReceiverRenewCommand>(envelope.Payload);
                    var result = await commands.RenewReceiverAsync(command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                case CommandOperations.ReceiversRelease:
                {
                    var command = Read<ReceiverReleaseCommand>(envelope.Payload);
                    var result = await commands.ReleaseReceiverAsync(command, options, cancellationToken);
                    return ApiResults.Command(context, result);
                }

                default:
                    throw new BusinessException(
                        BusinessErrorCodes.ValidationError,
                        $"Operation '{envelope.Operation}' is not available on this entry.");
            }
        });
    }

    private static async Task<IResult> HandleAnnounceAsync(IReceiverDiscoveryService discovery, HttpContext context)
    {
        return await ApiResults.RunAsync(context, async () =>
        {
            ReceiverAnnounceCommand? command;
            try
            {
                command = await JsonSerializer.DeserializeAsync<ReceiverAnnounceCommand>(
                    context.Request.Body,
                    HarnessJson.Options,
                    context.RequestAborted);
            }
            catch (JsonException exception)
            {
                // Name the offending member when the reader knows it; never echo the body.
                var field = exception.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal)
                    ? path[2..]
                    : null;
                throw new BusinessException(
                    BusinessErrorCodes.ValidationError,
                    "The request body is not valid contract JSON.",
                    field is null ? null : new Dictionary<string, object?> { ["field"] = field });
            }

            if (command is null)
            {
                throw new BusinessException(BusinessErrorCodes.ValidationError, "The announce body is required.");
            }

            var result = await discovery.AnnounceAsync(command, context.RequestAborted);
            return ApiResults.Data(context, result);
        });
    }

    private static async Task<IResult> HandleWorkspaceEventsAsync(Guid receiverInstanceId, bool includeInboxWake, bool includeNativePrewarm,
        HttpContext context, IReceiverWorkspaceService workspaces)
    {
        try
        {
            await ServerSentEvents.StreamWorkspacesAsync(context, receiverInstanceId, includeInboxWake, includeNativePrewarm, workspaces);
            return Results.Empty;
        }
        catch (BusinessException exception) when (!context.Response.HasStarted)
        {
            return ApiResults.FromError(context, exception);
        }
    }

    private static async Task<IResult> HandleEventsAsync(
        Guid projectId,
        long? after,
        HttpContext context,
        IEventStreamService events)
    {
        long cursor = after ?? 0;
        var lastEventId = context.Request.Headers["Last-Event-ID"].ToString();
        if (!string.IsNullOrWhiteSpace(lastEventId))
        {
            if (!long.TryParse(lastEventId, out cursor) || cursor < 0)
            {
                return ApiResults.FromError(
                    context,
                    new BusinessException(BusinessErrorCodes.InvalidCursor, "Last-Event-ID is not a valid cursor."));
            }
        }

        if (cursor < 0)
        {
            return ApiResults.FromError(
                context,
                new BusinessException(BusinessErrorCodes.InvalidCursor, "after must be non-negative."));
        }

        try
        {
            await ServerSentEvents.StreamAsync(context, projectId, cursor, events);
            return Results.Empty;
        }
        catch (BusinessException exception) when (!context.Response.HasStarted)
        {
            return ApiResults.FromError(context, exception);
        }
    }

    private static T Read<T>(JsonElement payload)
    {
        return payload.Deserialize<T>(HarnessJson.Options)
            ?? throw new BusinessException(BusinessErrorCodes.ValidationError, "payload is required.");
    }
}
