using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HarnessHub.Application;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Transports.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HarnessHub.Transports;

public static class DesktopEndpointExtensions
{
    private static readonly IReadOnlyDictionary<Type, string[]> ReceiverGroupWorkflowFields = new Dictionary<Type, string[]>
    {
        [typeof(ProjectView)] = ["receivers_locked"],
        [typeof(ConnectorView)] = ["receiver_pending", "can_invite", "receiver_default_workspace", "receiver_path_kind",
            "receiver_browse_roots", "receiver_device_fingerprint"],
        [typeof(MessageView)] = ["author_connector_name"],
        [typeof(BranchSessionView)] = ["historical_runtime"],
        [typeof(MemberView)] = ["historical_runtime"],
        [typeof(MetaEntriesView)] = ["receiver_endpoint_profiles", "receiver_directory_verify"]
    };

    private static readonly IReadOnlyDictionary<Type, string[]> UnifiedExtensionFields = new Dictionary<Type, string[]>
    {
        [typeof(SharedMcpView)] = ["enabled", "definition_version"],
        [typeof(MessageView)] = ["extension_mentions"]
    };

    private static readonly IReadOnlyDictionary<Type, string[]> FriendDefaultConnectorFields = new Dictionary<Type, string[]>
    {
        [typeof(AgentAdminView)] = ["default_connector_id"],
        [typeof(MetaEntriesView)] = ["friend_default_connector"]
    };

    // Desktop responses can nest these DTOs inside snapshots, search results, threads, command results and message receipts.
    // Suppress optional capability fields by DTO type so every nested envelope uses the same compatibility rules.
    private static readonly ConcurrentDictionary<(bool Workflows, bool Unified, bool BuiltinExtensions, bool DisplayMetadata, bool WebsiteAccounts, bool DeviceBindings, bool FriendDefaultConnector, bool TurnProgress, bool CacheUsage), JsonSerializerOptions>
        DesktopJsonOptionsCache = new();

    private static JsonSerializerOptions CreateSuppressedOptions(
        bool omitReceiverGroupWorkflows,
        bool omitUnifiedExtensions,
        bool omitBuiltinExtensions,
        bool omitReceiverDisplayMetadata,
        bool omitKeyVaultWebsiteAccounts,
        bool omitKeyVaultDeviceBindings,
        bool omitFriendDefaultConnector,
        bool omitReceiverTurnProgress,
        bool omitCacheUsage) =>
        new(HarnessJson.Options)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        if (omitReceiverGroupWorkflows) ApiResults.OmitFields(info, ReceiverGroupWorkflowFields);
                        if (omitUnifiedExtensions) ApiResults.OmitFields(info, UnifiedExtensionFields);
                        if (omitBuiltinExtensions) ApiResults.OmitBuiltinExtensions(info);
                        if (omitReceiverDisplayMetadata) ApiResults.OmitReceiverDisplayMetadata(info);
                        if (omitKeyVaultWebsiteAccounts) ApiResults.OmitKeyVaultWebsiteAccounts(info);
                        if (omitKeyVaultDeviceBindings) ApiResults.OmitKeyVaultDeviceBindings(info);
                        if (omitFriendDefaultConnector) ApiResults.OmitFields(info, FriendDefaultConnectorFields);
                        if (omitReceiverTurnProgress) ApiResults.OmitReceiverTurnProgress(info);
                        if (omitCacheUsage && (typeof(UsageDashboardTotals).IsAssignableFrom(info.Type) ||
                            info.Type == typeof(RequestUsageTotals)))
                        {
                            var property = info.Properties.FirstOrDefault(p => p.Name == "cache_hits");
                            if (property is not null) info.Properties.Remove(property);
                        }
                    }
                }
            }
        };

    private static bool SupportsUnifiedExtensions(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.UnifiedExtensionsHeader] == DesktopProtocol.Version;

    private static bool SupportsBuiltinExtensions(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.BuiltinExtensionMentionsHeader] == DesktopProtocol.Version;

    private static bool SupportsReceiverDisplayMetadata(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.ReceiverDisplayMetadataHeader] == DesktopProtocol.Version;

    private static bool SupportsKeyVaultUsernames(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.KeyVaultHeader] == DesktopProtocol.Version &&
        context.Request.Headers[DesktopProtocol.KeyVaultUsernamesHeader] == DesktopProtocol.Version;

    private static bool SupportsKeyVaultWebsiteAccounts(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.KeyVaultWebsiteAccountsHeader] == DesktopProtocol.Version;

    private static bool SupportsKeyVaultDeviceBindings(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.KeyVaultDeviceBindingsHeader] == DesktopProtocol.Version;

    private static bool SupportsFriendDefaultConnector(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.FriendDefaultConnectorHeader] == DesktopProtocol.Version;

    private static bool SupportsReceiverTurnProgress(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.ReceiverTurnProgressHeader] == DesktopProtocol.Version;

    private static JsonSerializerOptions ResponseOptions(HttpContext context)
    {
        var workflows = context.Request.Headers[DesktopProtocol.ReceiverGroupWorkflowsHeader] == DesktopProtocol.Version;
        var unified = SupportsUnifiedExtensions(context);
        var builtinExtensions = SupportsBuiltinExtensions(context);
        var displayMetadata = SupportsReceiverDisplayMetadata(context);
        var websiteAccounts = SupportsKeyVaultWebsiteAccounts(context);
        var deviceBindings = SupportsKeyVaultDeviceBindings(context);
        var friendDefaultConnector = SupportsFriendDefaultConnector(context);
        var turnProgress = SupportsReceiverTurnProgress(context);
        var cacheUsage = context.Request.Headers[DesktopProtocol.CacheUsageHeader] == DesktopProtocol.Version;
        if (workflows && unified && builtinExtensions && displayMetadata && websiteAccounts && deviceBindings && friendDefaultConnector && turnProgress && cacheUsage)
            return HarnessJson.Options;

        return DesktopJsonOptionsCache.GetOrAdd((workflows, unified, builtinExtensions, displayMetadata, websiteAccounts, deviceBindings, friendDefaultConnector, turnProgress, cacheUsage),
            static key => CreateSuppressedOptions(
                omitReceiverGroupWorkflows: !key.Workflows,
                omitUnifiedExtensions: !key.Unified,
                omitBuiltinExtensions: !key.BuiltinExtensions,
                omitReceiverDisplayMetadata: !key.DisplayMetadata,
                omitKeyVaultWebsiteAccounts: !key.WebsiteAccounts,
                omitKeyVaultDeviceBindings: !key.DeviceBindings,
                omitFriendDefaultConnector: !key.FriendDefaultConnector,
                omitReceiverTurnProgress: !key.TurnProgress,
                omitCacheUsage: !key.CacheUsage));
    }

    public static IServiceCollection AddHarnessHubDesktopServer(this IServiceCollection services, string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length < 32)
            throw new ArgumentException("A high-entropy desktop token of at least 32 characters is required.", nameof(accessToken));
        services.AddSingleton(new DesktopCredential(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken))));
        services.AddSingleton<DesktopSessionPresence>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<DesktopSessionPresence>());
        return services;
    }

    public static IEndpointRouteBuilder MapHarnessHubDesktopEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var desktop = endpoints.MapGroup(DesktopProtocol.Path);
        desktop.AddEndpointFilter<DesktopAuthenticationFilter>();
        desktop.MapAttachmentUploads();
        desktop.MapDeviceChat();
        desktop.MapPost("/session/renew", (HttpContext context) =>
        {
            RequireSession(context);
            return Results.Json(new { }, HarnessJson.Options);
        });
        desktop.MapDelete("/session", (HttpContext context, DesktopSessionPresence presence) =>
            ApiResults.RunAsync(context, async () =>
            {
                await presence.ReleaseAsync(RequireSession(context), context.RequestAborted);
                return Results.Json(new { }, HarnessJson.Options);
            }));
        desktop.MapGet("/connection", (HttpContext context, IMetaQuery meta, IApplicationInfoQuery info) =>
            ApiResults.RunAsync(context, () => Task.FromResult<IResult>(Results.Json(
                new DesktopProbeResult(DesktopMeta(context, meta.GetMeta()), info.GetApplicationInfo())
                {
                    TenantId = context.RequestServices.GetService<DesktopTenantContext>()?.TenantId
                }, ResponseOptions(context))))).WithMetadata(new LinkedDeviceRead());
        desktop.MapPost("/rpc/{service}", (string service, HttpContext context) =>
            ApiResults.RunAsync(context, () => InvokeAsync(service, context))).WithMetadata(new LinkedDeviceRead());
        desktop.MapGet("/projects/{projectId:guid}/events", (Guid projectId, long? after, HttpContext context,
            IQueryService queries, IEventStreamService events) => ApiResults.RunAsync(context, async () =>
            {
                if (after is < 0) throw new BusinessException(BusinessErrorCodes.InvalidCursor, "after must be non-negative.");
                // Validate before sending HTTP 200, including when no event has yet been persisted.
                await queries.GetConversationBranchesAsync(projectId, context.RequestAborted);
                await StreamAsync(context, projectId, after ?? 0, events);
                return Results.Empty;
            })).WithMetadata(new LinkedDeviceRead());
        desktop.MapGet("/projects/{projectId:guid}/branches/{branchId:guid}/browser-previews/{previewId:guid}/stream",
            (Guid projectId, Guid branchId, Guid previewId, HttpContext context, HarnessHub.Application.Services.BrowserPreviewService previews) =>
                BrowserPreviewWebSockets.HandleDesktopAsync(projectId, branchId, previewId, context, previews));
        desktop.MapGet("/files", (string storage_ref, HttpContext context) =>
            ApiResults.RunAsync(context, () => DesktopFiles.DownloadAsync(context, storage_ref, null)));
        desktop.MapGet("/projects/{projectId:guid}/attachments", (Guid projectId, string storage_ref, HttpContext context) =>
            ApiResults.RunAsync(context, () => DesktopFiles.DownloadAsync(context, storage_ref, projectId)));
        desktop.MapPut("/avatars/{reference}", (string reference, HttpContext context) =>
            ApiResults.RunAsync(context, () => DesktopFiles.UploadAvatarAsync(context, reference)));
        return endpoints;
    }

    private static bool SupportsModelServiceTiers(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.ModelServiceTiersHeader] == DesktopProtocol.ModelServiceTiersVersion;

    private static bool SupportsConversationFeatures(HttpContext context) =>
        context.Request.Headers[DesktopProtocol.ConversationFeaturesHeader] == "1";

    private static MemberView WithoutConversationFeatures(MemberView member) => member with
    {
        ScopeBranchId = null, SourceAgentId = null, CloneStartState = null, CloneStartDetail = null
    };

    private static InteractionView WithoutConversationFeatures(InteractionView view) => view with
    {
        Steps = null,
        Response = view.Response is null ? null : view.Response with { StepAnswers = null }
    };

    private static ConversationBranchView WithoutBranchWorkspace(ConversationBranchView branch) =>
        branch with { WorkspacePath = null, WorkspaceFolderLocked = null };

    private static ConversationBranchesView WithoutBranchWorkspace(ConversationBranchesView view) =>
        view with { Branches = view.Branches.Select(WithoutBranchWorkspace).ToArray() };

    private static object? WithoutConversationFeatures(object? result) => result switch
    {
        MembersResult members => members with { Members = members.Members.Select(WithoutConversationFeatures).ToArray() },
        ProjectSnapshotView snapshot => snapshot with { Members = snapshot.Members.Select(WithoutConversationFeatures).ToArray() },
        InteractionView view => WithoutConversationFeatures(view),
        PageResult<InteractionView> page => page with { Items = page.Items.Select(WithoutConversationFeatures).ToArray() },
        CommandResult<InteractionView> command => command with { Data = WithoutConversationFeatures(command.Data) },
        CommandResult<PageResult<InteractionView>> command => command with
        {
            Data = command.Data with { Items = command.Data.Items.Select(WithoutConversationFeatures).ToArray() }
        },
        _ => result
    };

    private static MetaView DesktopMeta(HttpContext context, MetaView meta)
    {
        // This capability is negotiated exclusively by receiver HTTP clients.
        meta = meta with { Entries = meta.Entries with { ReceiverNativePrewarm = false } };
        if (context.Request.Headers[DesktopProtocol.UpdatesHeader] == DesktopProtocol.UpdatesVersion)
            meta = meta with { Entries = meta.Entries with { Updates = true } };
        if (!SupportsModelServiceTiers(context)) meta = meta with { Entries = meta.Entries with { ReceiverModelServiceTiers = false } };
        if (context.Request.Headers[DesktopProtocol.NativeModelDefaultsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverNativeModelDefaults = false } };
        if (context.Request.Headers[DesktopProtocol.ReceiverModelCatalogRefreshHeader] == DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverModelCatalogRefresh = true } };
        if (context.Request.Headers[DesktopProtocol.ReceiverModelSettingsIntentReadHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverModelSettingsIntentRead = false } };
        if (context.Request.Headers[DesktopProtocol.BackgroundTaskHistoryHeader] != DesktopProtocol.BackgroundTaskHistoryVersion)
            meta = meta with { Entries = meta.Entries with { ReceiverBackgroundTaskHistory = false } };
        if (context.Request.Headers[DesktopProtocol.BackgroundTaskDetailsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverBackgroundTaskDetails = false } };
        if (context.Request.Headers[DesktopProtocol.BackgroundTaskTargetsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverBackgroundTaskTargets = false } };
        if (context.Request.Headers[DesktopProtocol.BrowserPreviewsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverBrowserPreviews = false, ReceiverWebDrafts = false } };
        if (context.Request.Headers[DesktopProtocol.BrowserPreviewStreamHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverBrowserPreviewStream = false } };
        if (context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverBrowserInteractive = false } };
        if (!SupportsUnifiedExtensions(context))
            meta = meta with { Entries = meta.Entries with { UnifiedExtensions = false, MessageExtensionMentions = false } };
        if (!SupportsBuiltinExtensions(context))
            meta = meta with { Entries = meta.Entries with { BuiltinExtensionMentions = false } };
        if (context.Request.Headers[DesktopProtocol.ToolHelpHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ToolHelp = false } };
        if (!SupportsReceiverDisplayMetadata(context))
            meta = meta with { Entries = meta.Entries with { ReceiverDisplayMetadata = false } };
        if (context.Request.Headers[DesktopProtocol.KeyVaultHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { KeyVault = false } };
        // Keep this opt-in exclusive to the authenticated desktop channel.
        if (meta.Entries.KeyVault && SupportsKeyVaultUsernames(context))
            meta = meta with { Entries = meta.Entries with { KeyVaultUsernames = true } };
        if (!SupportsKeyVaultWebsiteAccounts(context))
            meta = meta with { Entries = meta.Entries with { KeyVaultWebsiteAccounts = false } };
        if (!SupportsKeyVaultDeviceBindings(context))
            meta = meta with { Entries = meta.Entries with { KeyVaultDeviceBindings = false } };
        if (!SupportsFriendDefaultConnector(context))
            meta = meta with { Entries = meta.Entries with { FriendDefaultConnector = false } };
        if (!SupportsReceiverTurnProgress(context))
            meta = meta with { Entries = meta.Entries with { ReceiverTurnProgress = false } };
        if (context.Request.Headers[DesktopProtocol.ModelMcpSurfaceHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ModelMcpSurface = false } };
        if (context.Request.Headers[DesktopProtocol.ReceiverDirectoryV2Header] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverDirectoryAbsolute = false, ReceiverEndpointWait = false } };
        if (context.Request.Headers[DesktopProtocol.ConversationReceiverWorkspacesHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ConversationReceiverWorkspaces = false } };
        if (context.Request.Headers[DesktopProtocol.CacheUsageHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { UsageCacheHits = false } };
        if (context.Request.Headers[DesktopProtocol.RequestUsageHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverRequestUsage = false } };
        if (context.Request.Headers[DesktopProtocol.BranchUsageHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { BranchUsage = false } };
        if (context.Request.Headers[DesktopProtocol.MemberTurnHistoryHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { MemberTurnHistory = false } };
        if (context.Request.Headers[DesktopProtocol.MemberTurnSnapshotsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { MemberTurnSnapshots = false } };
        if (context.Request.Headers[DesktopProtocol.ChatActivitySnapshotsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ChatActivitySnapshots = false } };
        if (context.Request.Headers[DesktopProtocol.ChatActivitySnapshotContextHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ChatActivitySnapshotContext = false } };
        if (context.Request.Headers[DesktopProtocol.ActivityAttributionsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ActivityAttributions = false } };
        if (context.Request.Headers[DesktopProtocol.TimelineActivitiesHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { TimelineActivities = false } };
        if (context.Request.Headers[DesktopProtocol.FlatMessageTimelineHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { FlatMessageTimeline = false } };
        if (context.Request.Headers[DesktopProtocol.MemorySettingsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { ReceiverMemorySettings = false } };
        if (context.Request.Headers[DesktopProtocol.SideQuestionStartHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { SideQuestions = false, SideQuestionStart = false } };
        if (context.Request.Headers[DesktopProtocol.NewBranchStartHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { NewBranchStart = false } };
        if (context.Request.Headers[DesktopProtocol.DeferredGroupBranchHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { DeferredGroupBranch = false } };
        if (context.Request.Headers[DesktopProtocol.NewBranchModelsHeader] != DesktopProtocol.Version)
            meta = meta with { Entries = meta.Entries with { NewBranchModels = false } };
        if (!SupportsConversationFeatures(context))
            meta = meta with { Entries = meta.Entries with
            {
                FriendClones = false, InteractionForms = false, ReceiverUsageLedger = false
            } };
        if (context.Request.Headers[AttachmentUploadProtocol.Header] != AttachmentUploadProtocol.Version)
            meta = meta with
            {
                Entries = meta.Entries with { AttachmentStaging = false },
                Limits = meta.Limits with
                {
                    StagedAttachmentsPerMessage = 0, StagedAttachmentBytes = 0, StagedTotalBytes = 0,
                    AttachmentUploadTtlSeconds = 0
                }
            };
        return meta;
    }

    private static async Task<IResult> InvokeAsync(string service, HttpContext context)
    {
        if (!DesktopProtocol.Services.TryGetValue(service, out var contract))
            throw new BusinessException(BusinessErrorCodes.NotFound, "Desktop service not found.");
        var call = await JsonSerializer.DeserializeAsync<DesktopCall>(context.Request.Body, HarnessJson.Options, context.RequestAborted)
            ?? throw Fail.Validation("A desktop call is required.");
        var method = contract.GetMethods().SingleOrDefault(candidate =>
            DesktopProtocol.IsDesktopMethod(candidate) && DesktopProtocol.MethodKey(candidate) == call.Method)
            ?? throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The desktop method is not supported.");
        var linked = context.Features.Get<LinkedDeviceRead>() is not null;
        var deviceMembers = linked && context.Features.Get<LinkedDeviceChat>() is { ChatSend: true } &&
            contract == typeof(IQueryService) && method.Name == nameof(IQueryService.GetBranchMembersAsync);
        if (linked && !deviceMembers &&
            (contract != typeof(IQueryService) || method.Name is not (
                nameof(IQueryService.GetProjectsAsync) or nameof(IQueryService.GetConversationBranchesAsync) or
                nameof(IQueryService.GetMessageAsync) or nameof(IQueryService.GetMessagesAsync) or
                nameof(IQueryService.GetBranchMessagesAsync) or nameof(IQueryService.GetTimelineMessagesAsync) or
                nameof(IQueryService.GetMessagesByIdsAsync) or nameof(IQueryService.GetMessageContextAsync))))
            throw Fail.Forbidden("This device can only read conversations.");
        // Only canonical names from the validated contract enter diagnostics; raw route values and
        // the caller-supplied method string never do.
        context.RequestServices.GetRequiredService<RequestDiagnostics>().SetOperation(service, method.Name);
        if (contract == typeof(IAdminService) && method.Name == nameof(IAdminService.GetKeyVaultUsernamesAsync) &&
            !SupportsKeyVaultUsernames(context))
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "Key Vault usernames must be negotiated.");
        var parameters = method.GetParameters();
        if (parameters.Count(p => p.ParameterType != typeof(CancellationToken)) != call.Arguments.Count)
            throw Fail.Validation("The desktop argument count is invalid.");
        var arguments = new object?[parameters.Length];
        var argumentIndex = 0;
        var nullability = new NullabilityInfoContext();
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            if (parameter.ParameterType == typeof(CancellationToken))
            {
                arguments[index] = context.RequestAborted;
                continue;
            }
            var argument = call.Arguments[argumentIndex++];
            if (argument.ValueKind == JsonValueKind.Null &&
                (parameter.ParameterType.IsValueType && Nullable.GetUnderlyingType(parameter.ParameterType) is null ||
                 !parameter.ParameterType.IsValueType && nullability.Create(parameter).ReadState == NullabilityState.NotNull))
                throw Fail.Validation("A required desktop argument is null.", parameter.Name);
            arguments[index] = argument.Deserialize(parameter.ParameterType, HarnessJson.Options);
        }

        if (deviceMembers)
        {
            // The picker needs only the branch's names and agent IDs. Never return
            // full desktop MemberView fields such as workspace, receiver or quota.
            var rows = await context.RequestServices.GetRequiredService<IQueryService>()
                .GetBranchMembersAsync((Guid)arguments[0]!, (Guid)arguments[1]!, context.RequestAborted);
            return Results.Json(new
            {
                Members = rows.Members.Where(member => !member.Archived)
                    .Select(member => new { member.AgentId, member.Name })
            }, HarnessJson.Options);
        }

        var supportsNewConversationSpeed = SupportsModelServiceTiers(context) &&
            context.Request.Headers[DesktopProtocol.NewConversationServiceTierHeader] == DesktopProtocol.Version;
        if (!supportsNewConversationSpeed && arguments.OfType<RequestReceiverModelSettingsCommand>().Any(command =>
            command.ExpectedNewConversationServiceTierRevision is not null || command.NewConversationServiceTier is not null))
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "New conversation speed must be negotiated.");

        var supportsDecisionRuleTargets = context.Request.Headers[DesktopProtocol.DecisionRuleTargetsHeader] == DesktopProtocol.Version;
        var supportsDecisionRuleMultiTargets = context.Request.Headers[DesktopProtocol.DecisionRuleMultiTargetsHeader] == DesktopProtocol.Version;
        using var decisionTargetScope = Application.Decisions.DecisionClientCapabilityContext.BeginScope(
            supportsDecisionRuleTargets, supportsDecisionRuleMultiTargets);
        object? result;
        if (contract == typeof(IAdminService) && method.Name == nameof(IAdminService.SetForegroundBranchesAsync))
        {
            await context.RequestServices.GetRequiredService<DesktopSessionPresence>().ReportAsync(
                RequireSession(context), (Guid)arguments[0]!, (IReadOnlyList<Guid>)arguments[1]!, context.RequestAborted);
            return Results.Json(new { }, HarnessJson.Options);
        }
        try { result = method.Invoke(context.RequestServices.GetRequiredService(contract), arguments); }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
        if (result is Task task)
        {
            await task;
            result = method.ReturnType == typeof(Task) ? new { } : method.ReturnType.GetProperty("Result")!.GetValue(task);
        }
        // Older desktops reject unknown response fields. No new query parameter
        // is needed, so the same request also works against earlier gateways.
        if (result is ChatActivitySnapshotPage snapshots)
        {
            var includeAnchor = context.Request.Headers[DesktopProtocol.ChatDisplayAnchorHeader] == DesktopProtocol.Version;
            var includeAnchors = context.Request.Headers[DesktopProtocol.ChatDisplayAnchorsHeader] == DesktopProtocol.Version;
            if (!includeAnchor || !includeAnchors)
                result = snapshots with { Items = snapshots.Items.Select(item => item with
                {
                    DisplayAnchor = includeAnchor ? item.DisplayAnchor : null,
                    DisplayAnchors = includeAnchors ? item.DisplayAnchors : null
                }).ToArray() };
        }
        var responseOptions = ResponseOptions(context);
        if (context.Request.Headers[DesktopMessageReceipts.Header] == DesktopMessageReceipts.Version)
        {
            var messages = result switch
            {
                MessageView message => new[] { message },
                PageResult<MessageView> page => page.Items,
                _ => null
            };
            if (messages is not null)
            {
                var includeCards = (result is MessageView or PageResult<MessageView>) &&
                    context.Request.Headers[DesktopMessageReceipts.HistoryCardsHeader] == DesktopMessageReceipts.Version;
                var historyCards = includeCards
                    ? messages.Where(message => message.DesktopInteraction is not null)
                        .ToDictionary(message => message.MessageId, message => message.DesktopInteraction!)
                    : null;
                if (historyCards is not null && !SupportsConversationFeatures(context))
                {
                    historyCards = historyCards.ToDictionary(pair => pair.Key,
                        pair => WithoutConversationFeatures(pair.Value), EqualityComparer<Guid>.Default);
                }
                var includeCursor = result is PageResult<MessageView> &&
                    context.Request.Headers[DesktopMessageReceipts.EventCursorHeader] == DesktopMessageReceipts.Version;
                var eventCursor = includeCursor && result is PageResult<MessageView> pageWithCursor
                    ? pageWithCursor.EventCursor
                    : null;
                return Results.Json(new DesktopMessageReadResult<object?>
                {
                    Version = DesktopMessageReceipts.Version,
                    Data = result,
                    ClientMessageIds = messages.Where(message => message.ClientMessageId is not null)
                        .ToDictionary(message => message.MessageId, message => message.ClientMessageId!),
                    HistoryCards = historyCards,
                    EventCursor = eventCursor
                }, responseOptions);
            }
        }
        if (result is MetaView meta) result = DesktopMeta(context, meta);
        if (result is BackgroundTaskHistoryView { Operations: { } operations } history)
        {
            var supportsDetails = context.Request.Headers[DesktopProtocol.BackgroundTaskDetailsHeader] == DesktopProtocol.Version;
            var supportsTargets = context.Request.Headers[DesktopProtocol.BackgroundTaskTargetsHeader] == DesktopProtocol.Version;
            if (!supportsDetails || !supportsTargets) result = history with
            {
                Operations = operations.Select(operation => operation with
                {
                    Summary = supportsDetails ? operation.Summary : null,
                    Status = supportsDetails ? operation.Status : null,
                    DurationMs = supportsDetails ? operation.DurationMs : null,
                    ExitCode = supportsDetails ? operation.ExitCode : null,
                    Files = supportsTargets ? operation.Files : null,
                    MessageId = supportsTargets ? operation.MessageId : null
                }).ToArray()
            };
        }
        if (!SupportsConversationFeatures(context)) result = WithoutConversationFeatures(result);
        if (context.Request.Headers[DesktopProtocol.BranchWorkspaceHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                ConversationBranchesView view => WithoutBranchWorkspace(view),
                CommandResult<ConversationBranchView> command => command with { Data = WithoutBranchWorkspace(command.Data) },
                CommandResult<ConversationBranchesView> command => command with { Data = WithoutBranchWorkspace(command.Data) },
                CommandResult<SendMessageResult> { Data.Branch: not null } command => command with
                {
                    Data = command.Data with { Branch = WithoutBranchWorkspace(command.Data.Branch) }
                },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.ConversationReceiverWorkspacesHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                ConversationReceiverView view => view with { BranchWorkspacePath = null, ConnectorWorkspaces = null },
                CommandResult<ConversationReceiverView> command => command with
                {
                    Data = command.Data with { BranchWorkspacePath = null, ConnectorWorkspaces = null }
                },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.ReceiverModelCatalogRefreshHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                ReceiverModelSettingsView view => view with { CatalogFresh = false },
                RouteModelSettingsView view => view with { CatalogFresh = false },
                _ => result
            };
        }
        if (!supportsNewConversationSpeed)
        {
            result = result switch
            {
                ReceiverModelSettingsView view => WithoutNewConversationSpeed(view),
                CommandResult<ReceiverModelSettingsView> command => command with { Data = WithoutNewConversationSpeed(command.Data) },
                _ => result
            };
        }
        if (!SupportsModelServiceTiers(context))
        {
            result = result switch
            {
                ReceiverModelSettingsView view => WithoutServiceTiers(view),
                RouteModelSettingsView view => WithoutServiceTiers(view),
                CommandResult<ReceiverModelSettingsView> command => command with { Data = WithoutServiceTiers(command.Data) },
                CommandResult<RouteModelSettingsView> command => command with { Data = WithoutServiceTiers(command.Data) },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.NativeModelDefaultsHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                ReceiverModelSettingsView view => view with { Catalog = WithoutNativeDefault(view.Catalog) },
                RouteModelSettingsView view => view with { Catalog = WithoutNativeDefault(view.Catalog) },
                CommandResult<ReceiverModelSettingsView> command => command with { Data = command.Data with { Catalog = WithoutNativeDefault(command.Data.Catalog) } },
                CommandResult<RouteModelSettingsView> command => command with { Data = command.Data with { Catalog = WithoutNativeDefault(command.Data.Catalog) } },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.RouteModelSessionHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                RouteModelSettingsView view => view with { SessionActive = null, ReceiverBusy = null },
                CommandResult<RouteModelSettingsView> command => command with
                {
                    Data = command.Data with { SessionActive = null, ReceiverBusy = null }
                },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.RouteModelAppliedHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                RouteModelSettingsView view => view with { AppliedReceipt = null },
                CommandResult<RouteModelSettingsView> command => command with
                {
                    Data = command.Data with { AppliedReceipt = null }
                },
                _ => result
            };
        }
        if (!supportsDecisionRuleTargets || !supportsDecisionRuleMultiTargets)
        {
            result = ProjectDecisionRuleTargets(result, supportsDecisionRuleTargets, supportsDecisionRuleMultiTargets);
        }
        if (context.Request.Headers[DesktopProtocol.BrowserPreviewStreamHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                IReadOnlyList<BrowserPreviewView> list => list.Select(item => item with { StreamCapable = false, StreamConnected = false }).ToArray(),
                BrowserPreviewFrameView frame => frame with { Preview = frame.Preview with { StreamCapable = false, StreamConnected = false } },
                _ => result
            };
        }
        if (context.Request.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] != DesktopProtocol.Version)
        {
            result = result switch
            {
                IReadOnlyList<BrowserPreviewView> list => list.Select(item => item with { SiteOrigin = null, ControlCapable = false }).ToArray(),
                BrowserPreviewFrameView frame => frame with { Preview = frame.Preview with { SiteOrigin = null, ControlCapable = false } },
                BrowserPreviewStreamState state => SanitizeStreamStateForLegacy(state),
                _ => result
            };
        }
        return Results.Json(result, responseOptions);
    }

    private static BrowserPreviewStreamState SanitizeStreamStateForLegacy(BrowserPreviewStreamState state) => new()
    {
        Capable = state.Capable,
        Connected = state.Connected,
        ViewerCount = state.ViewerCount,
        Requested = state.Requested.Quality == BrowserPreviewStreamQuality.Original
            ? state.Requested with { Quality = BrowserPreviewStreamQuality.Sharp }
            : state.Requested,
        Applied = state.Applied is null ? null : state.Applied with
        {
            Quality = state.Applied.Quality == BrowserPreviewStreamQuality.Original ? BrowserPreviewStreamQuality.Sharp : state.Applied.Quality,
            Encoding = null,
            Viewport = null
        },
        AppliedRevision = state.AppliedRevision,
        Stats = state.Stats is null ? null : state.Stats with
        {
            Quality = state.Stats.Quality == BrowserPreviewStreamQuality.Original ? BrowserPreviewStreamQuality.Sharp : state.Stats.Quality,
            Encoding = null,
            Viewport = null
        }
    };

    private static object? ProjectDecisionRuleTargets(object? result, bool supportsText, bool supportsMultiple)
    {
        DecisionRuleView[] Rules(IReadOnlyList<DecisionRuleView> rules) => rules.Select(rule => rule with
        {
            TargetText = supportsText ? rule.TargetText : null,
            AgentState = !supportsText && rule.AgentState == "unbound" ? "unknown" : rule.AgentState,
            AdditionalAgents = supportsMultiple ? rule.AdditionalAgents : null
        }).ToArray();

        DecisionPresetView Preset(DecisionPresetView view) => view with { Rules = Rules(view.Rules) };
        DecisionProjectRulesView Project(DecisionProjectRulesView view) => view with { Rules = Rules(view.Rules) };
        DecisionPresetImportResult Import(DecisionPresetImportResult import) => import with { Rules = Project(import.Rules) };
        return result switch
        {
            DecisionPresetView view => Preset(view),
            DecisionProjectRulesView view => Project(view),
            DecisionPresetImportResult import => Import(import),
            CommandResult<DecisionPresetView> command => command with { Data = Preset(command.Data) },
            CommandResult<DecisionProjectRulesView> command => command with { Data = Project(command.Data) },
            CommandResult<DecisionPresetImportResult> command => command with { Data = Import(command.Data) },
            _ => result
        };
    }

    private static ReceiverModelSettingsView WithoutNewConversationSpeed(ReceiverModelSettingsView view) =>
        view with { NewConversationServiceTier = null, NewConversationServiceTierRevision = null };

    private static ReceiverModelSettingsView WithoutServiceTiers(ReceiverModelSettingsView view) => view with
    {
        Catalog = WithoutServiceTiers(view.Catalog),
        RouteOverrides = view.RouteOverrides?.Select(item => item with { ServiceTier = null }).ToArray()
    };

    private static RouteModelSettingsView WithoutServiceTiers(RouteModelSettingsView view) => view with
    {
        Catalog = WithoutServiceTiers(view.Catalog),
        Override = view.Override is { } selected ? selected with { ServiceTier = null } : null,
        Effective = view.Effective with { ServiceTier = null },
        Receipt = view.Receipt is { } receipt ? receipt with { ServiceTier = null } : null,
        AppliedReceipt = view.AppliedReceipt is { } applied ? applied with { ServiceTier = null } : null
    };

    private static ReceiverModelCatalog? WithoutServiceTiers(ReceiverModelCatalog? catalog) => catalog is null ? null : catalog with
    {
        SpeedBilling = null,
        Models = catalog.Models.Select(model => model with { ServiceTiers = null, DefaultServiceTier = null }).ToArray()
    };

    private static ReceiverModelCatalog? WithoutNativeDefault(ReceiverModelCatalog? catalog) =>
        catalog is null ? null : catalog with { NativeDefault = null };

    internal static Guid RequireSession(HttpContext context) =>
        Guid.TryParse(context.Request.Headers[DesktopProtocol.SessionHeader], out var sessionId) && sessionId != Guid.Empty
            ? sessionId : throw Fail.Validation("A desktop connection session is required.");

    private static async Task StreamAsync(HttpContext context, Guid projectId, long after, IEventStreamService events)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        await using var iterator = events.ReadAsync(projectId, after, lifetime.Token).GetAsyncEnumerator(lifetime.Token);
        Task<bool>? moveNext = null;
        try
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.StartAsync(lifetime.Token);
            await context.Response.WriteAsync(": connected\n\n", lifetime.Token);
            await context.Response.Body.FlushAsync(lifetime.Token);
            moveNext = iterator.MoveNextAsync().AsTask();
            while (!lifetime.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var tick = Task.Delay(TimeSpan.FromSeconds(15), heartbeat.Token);
                var winner = await Task.WhenAny(moveNext, tick);
                // A cancelled delay is also a completed Task. Shutdown must not
                // turn cancellation into a final heartbeat or event write.
                lifetime.Token.ThrowIfCancellationRequested();
                if (winner == tick)
                {
                    await context.Response.WriteAsync(": heartbeat\n\n", lifetime.Token);
                    await context.Response.Body.FlushAsync(lifetime.Token);
                    continue;
                }
                heartbeat.Cancel();
                if (!await moveNext) break;
                var item = iterator.Current;
                if (context.Features.Get<LinkedDeviceRead>() is not null)
                {
                    // Device events are invalidations only. Never forward runtime or command payloads.
                    if (!item.Type.StartsWith("message.", StringComparison.Ordinal) &&
                        !item.Type.StartsWith("conversation.branch_", StringComparison.Ordinal))
                    {
                        moveNext = iterator.MoveNextAsync().AsTask();
                        continue;
                    }
                    item = item with { Payload = JsonSerializer.SerializeToElement(new { }) };
                }
                await context.Response.WriteAsync($"id: {item.Seq}\nevent: {item.Type}\ndata: {JsonSerializer.Serialize(item, HarnessJson.Options)}\n\n", lifetime.Token);
                await context.Response.Body.FlushAsync(lifetime.Token);
                moveNext = iterator.MoveNextAsync().AsTask();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (IOException) { }
        catch (BusinessException) when (context.Response.HasStarted) { }
        finally
        {
            lifetime.Cancel();
            if (moveNext is { IsCompleted: false })
            {
                try { await moveNext; }
                catch (OperationCanceledException) { }
                catch (BusinessException) { }
            }
        }
    }
}

/// <summary>Only the authenticated worker gateway may establish this feature.
/// Endpoints also opt in explicitly. RPC calls additionally check the resolved method.</summary>
public sealed class LinkedDeviceRead;

internal sealed record DesktopCredential(byte[] Hash);

internal sealed class DesktopAuthenticationFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        using var languageScope = Application.Localization.RequestLanguageContext.BeginScope(
            Contracts.Localization.HarnessLanguage.ParseAcceptLanguage(context.Request.Headers.AcceptLanguage.ToString()));
        context.Response.Headers["X-Request-Id"] = ApiResults.RequestId(context);
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            TransportGuards.ValidateHostAndOrigin(context, context.RequestServices.GetRequiredService<HarnessHubServerOptions>());
            var linked = context.Features.Get<LinkedDeviceRead>() is not null;
            if (linked)
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<LinkedDeviceRead>() is null) throw Unauthorized();
            }
            else
            {
                string token;
                try { token = TransportGuards.RequireBearer(context); }
                catch (BusinessException) { throw Unauthorized(); }
                var expected = context.RequestServices.GetRequiredService<DesktopCredential>();
                if (!CryptographicOperations.FixedTimeEquals(expected.Hash, SHA256.HashData(Encoding.UTF8.GetBytes(token))))
                    throw Unauthorized();
            }
            if (context.Request.Headers[DesktopProtocol.VersionHeader] != DesktopProtocol.Version)
                throw new BusinessException(BusinessErrorCodes.UnsupportedContractVersion, "The desktop protocol version is incompatible.");
            RequestBodyLimit.Apply(context);
            if (!linked && context.Request.Headers.ContainsKey(DesktopProtocol.SessionHeader))
                await context.RequestServices.GetRequiredService<DesktopSessionPresence>()
                    .TouchAsync(DesktopEndpointExtensions.RequireSession(context), context.RequestAborted);
            // Authentication is the only path to the default local administrator. Connector
            // credentials are never accepted here and browser origins remain blocked.
            return await next(invocation);
        }
        catch (BusinessException exception) { return ApiResults.FromError(context, exception); }
    }

    private static BusinessException Unauthorized() => new(BusinessErrorCodes.DesktopUnauthorized,
        "The desktop administration token is missing or invalid.");
}
