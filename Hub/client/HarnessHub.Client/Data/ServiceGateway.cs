using System.Runtime.CompilerServices;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Entry point to the HarnessHub services (remote proxies of the shared contracts). Every call is moved
/// off the Dispatcher so the UI never waits on the network or on storage.
/// <para>
/// With a <see cref="ServerConnection"/> this is a switchable facade: each call captures the connection's
/// current <see cref="ServiceSet"/> once, when it starts, so its arguments and its target always belong to
/// the same connection generation. A call that started before a switch keeps its old (then disposed) set
/// and fails instead of silently reaching the new server. Connection-level failures also update the
/// visible connection state; the caller still receives the exception.
/// </para>
/// </summary>
public sealed class ServiceGateway
{
    private readonly Func<ServiceSet?> current;
    private readonly ServerConnection? connection;
    private readonly MetaEntriesView? fixedEntries;
    private readonly IReadOnlyList<string>? fixedUiCapabilities;

    /// <summary>Fixed services (in-memory checks): one generation, never switched.</summary>
    public ServiceGateway(
        IQueryService queries,
        ICommandService commands,
        IAdminService admin,
        IEventStreamService events,
        IReceiverResourceService? resources = null,
        MetaEntriesView? entries = null,
        IReadOnlyList<string>? uiCapabilities = null,
        IReceiverMemoryService? memory = null)
    {
        var fixedSet = new ServiceSet(0, null, null, queries, commands, admin, events, resources, memory);
        current = () => fixedSet;
        fixedEntries = entries;
        fixedUiCapabilities = uiCapabilities;
    }

    internal ServiceGateway(Func<ServiceSet?> current, ServerConnection? connection, IReadOnlyList<string>? uiCapabilities = null)
    {
        this.current = current;
        this.connection = connection;
        fixedUiCapabilities = uiCapabilities;
    }

    /// <summary>The current connection generation; async results started under another one are stale.</summary>
    public long Generation => current()?.Generation ?? 0;

    /// <summary>Fixed in-memory services are probed by their contract; remote services advertise this entry in meta.</summary>
    public bool SupportsBranchPermissionSettings => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { BranchPermissionSettings: true, BranchPermissionUnified: true };

    /// <summary>Older services can change individual native sessions without supporting durable common defaults.</summary>
    public bool SupportsLivePermissionModes => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { LivePermissionModes: true };

    /// <summary>Branch-scoped temporary friend cloning and GetBranchMembersAsync support.</summary>
    public bool SupportsFriendClones => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { FriendClones: true };

    public bool SupportsFlatMessageTimeline =>
        (connection?.Meta?.Entries ?? fixedEntries) is { FlatMessageTimeline: true };

    internal bool SupportsFriendCloneReconnect =>
        (connection?.Meta?.Entries ?? fixedEntries) is { FriendCloneReconnect: true };

    internal bool SupportsConversationReceiverRouting => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ConversationReceiverRouting: true };

    internal bool SupportsConversationReceiverWorkspaces => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ConversationReceiverWorkspaces: true };

    /// <summary>Subagent operation history (<c>GetBackgroundTaskHistoryAsync</c>) support advertised in Hub meta.</summary>
    public bool SupportsBackgroundTaskHistory => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverBackgroundTaskHistory: true };

    /// <summary>Desktop-only bounded timeline observations advertised in Hub meta.</summary>
    public bool SupportsTimelineActivities => (connection is null && fixedEntries is null)
        || (connection?.Meta?.Entries ?? fixedEntries) is { TimelineActivities: true };

    public bool SupportsChatActivitySnapshots => (connection is null && fixedEntries is null)
        || (connection?.Meta?.Entries ?? fixedEntries) is { ChatActivitySnapshots: true };

    public bool SupportsChatActivitySnapshotContext =>
        (connection?.Meta?.Entries ?? fixedEntries) is { ChatActivitySnapshotContext: true };

    public bool SupportsActivityAttributions => (connection is null && fixedEntries is null)
        || (connection?.Meta?.Entries ?? fixedEntries) is { ActivityAttributions: true };

    public bool SupportsMemberTurnHistory => (connection?.Meta?.Entries ?? fixedEntries) is { MemberTurnHistory: true };
    public bool SupportsBranchUsage => (connection?.Meta?.Entries ?? fixedEntries) is { BranchUsage: true };
    public bool SupportsMemberTurnSnapshots => (connection?.Meta?.Entries ?? fixedEntries) is { MemberTurnSnapshots: true };

    /// <summary>Model request-level usage ledger query (<c>GetRequestUsageAsync</c>) advertised in Hub meta.</summary>
    public bool SupportsRequestUsage => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverRequestUsage: true };

    /// <summary>Account-level receiver quota projection (<c>receiver_quotas</c>) advertised in Hub meta.</summary>
    public bool SupportsReceiverQuotas => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverQuotas: true };

    /// <summary>Receiver-owned Memory switches advertised in Hub meta.</summary>
    public bool SupportsMemorySettings => (connection is null && fixedEntries is null && current()?.Memory is not null)
        || (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverMemorySettings: true };

    public bool SupportsBrowserPreviews => (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverBrowserPreviews: true };

    internal bool SupportsFriendCatalogRefresh =>
        (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverModelCatalogRefresh: true };

    internal bool SupportsOnDemandModelCatalog =>
        (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverModelSettingsIntentRead: true };

    /// <summary>Tenant Key Vault metadata, grants and audit ledger advertised in Hub meta.</summary>
    public bool SupportsKeyVault => (connection?.Meta?.Entries ?? fixedEntries) is { KeyVault: true };

    public bool SupportsKeyVaultUsernames => (connection?.Meta?.Entries ?? fixedEntries) is { KeyVault: true, KeyVaultUsernames: true };

    /// <summary>Website-account grouping and origin-bound grants advertised in Hub meta.</summary>
    public bool SupportsKeyVaultWebsiteAccounts => (connection?.Meta?.Entries ?? fixedEntries) is { KeyVaultWebsiteAccounts: true };

    /// <summary>Receiver device bindings on website-account grants and usage/audit metadata advertised in Hub meta.</summary>
    public bool SupportsKeyVaultDeviceBindings => (connection?.Meta?.Entries ?? fixedEntries) is { KeyVaultDeviceBindings: true };

    /// <summary>Friend default receiver persisted on AgentAdminView / UpdateAgentCommand.</summary>
    public bool SupportsFriendDefaultConnector => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { FriendDefaultConnector: true };

    public bool SupportsBrowserPreviewStream => (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverBrowserPreviewStream: true };

    public bool SupportsBrowserInteractive => (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverBrowserInteractive: true };

    /// <summary>Live webpage drafts are opt-in; older services are never polled for this feature.</summary>
    public bool SupportsWebDrafts => (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverWebDrafts: true };

    /// <summary>Absolute-path remote directory browsing (<c>ReceiverDirectoryQuery.AbsolutePath</c>) advertised in Hub meta.</summary>
    public bool SupportsAbsoluteDirectoryBrowse => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverDirectoryAbsolute: true };

    /// <summary>
    /// Decision API settings, group rules and server proxy (meta.ui_capabilities contains <c>decision-api/1</c>).
    /// Older services never get these admin calls; fixed in-memory services must opt in explicitly.
    /// </summary>
    public bool SupportsDecisionApi =>
        (connection?.Meta?.UiCapabilities ?? fixedUiCapabilities)?.Contains(Contracts.Decisions.DecisionContract.Capability, StringComparer.Ordinal) == true;

    /// <summary>Free-text Decision rule targets (<c>target_text</c> / <c>unbound</c>) advertised in Hub meta.</summary>
    public bool SupportsDecisionRuleTargets =>
        (connection?.Meta?.UiCapabilities ?? fixedUiCapabilities)?.Contains(Contracts.Decisions.DecisionContract.RuleTargetsCapability, StringComparer.Ordinal) == true;

    public bool SupportsDecisionRuleMultiTargets =>
        (connection?.Meta?.UiCapabilities ?? fixedUiCapabilities)?.Contains(Contracts.Decisions.DecisionContract.RuleMultiTargetsCapability, StringComparer.Ordinal) == true;

    /// <summary>Deleting configured Decision providers (<c>DeleteDecisionProviderAsync</c>) advertised in Hub meta.</summary>
    public bool SupportsDecisionProviderDelete =>
        (connection?.Meta?.UiCapabilities ?? fixedUiCapabilities)?.Contains(Contracts.Decisions.DecisionContract.ProviderDeleteCapability, StringComparer.Ordinal) == true;

    /// <summary>Unified extension protocol support (hides legacy per-session selector when true).</summary>
    public bool SupportsUnifiedExtensions => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { UnifiedExtensions: true };

    /// <summary>Legacy Hub-shared MCP distribution capability (false on read-only local-extensions Hub).</summary>
    public bool SupportsReceiverSharedMcp =>
        (connection?.Meta?.Entries ?? fixedEntries) is { ReceiverSharedMcp: true };

    /// <summary>Structured @mcp / @skill message mentions normalized by the Hub.</summary>
    public bool SupportsMessageExtensionMentions => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { MessageExtensionMentions: true };

    /// <summary>
    /// Local Receiver-installed @mcp / @skill mentions resolved from active conversation inventories.
    /// False against legacy Hubs that still advertise receiver_shared_mcp=true so new Desktop never sends
    /// local-semantic mentions to an old Hub.
    /// </summary>
    public bool SupportsLocalExtensionMentions => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { MessageExtensionMentions: true, ReceiverExtensions: true, ReceiverSharedMcp: false };

    /// <summary>Built-in receiver capability @mentions (e.g. HTML drafts &amp; file preview) and verified author_kind supported by Hub.</summary>
    public bool SupportsBuiltinExtensionMentions => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { BuiltinExtensionMentions: true };

    public bool SupportsNewBranchStart => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries)?.NewBranchStart == true;

    public bool SupportsDeferredGroupBranch => (connection?.Meta?.Entries ?? fixedEntries) is
        { ConversationBranches: true, NewBranchStart: true, DeferredGroupBranch: true };

    public bool SupportsNewBranchModels => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries) is { NewBranchStart: true, NewBranchModels: true };

    public bool SupportsSideQuestionStart => connection is null && fixedEntries is null
        || (connection?.Meta?.Entries ?? fixedEntries)?.SideQuestionStart == true;

    /// <summary>Conversation branches capability; returns false only when capabilities explicitly mark it unsupported.</summary>
    public bool SupportsConversationBranches => (connection?.Meta?.Entries ?? fixedEntries) is not { ConversationBranches: false };

    public bool HasPermissionMetadata => connection is null || connection.Meta is not null;
    /// <summary>
    /// Effective attachment count from the connected service's <c>Meta.Limits.AttachmentsPerMessage</c>.
    /// In-memory checks get this build's ceiling; a real connection that has not probed yet is optimistic
    /// until the next <see cref="ServerConnection.Connected"/> applies the published value; a service that
    /// predates the field (or publishes 0) keeps the legacy 4.
    /// </summary>
    public int AttachmentsPerMessageLimit
    {
        get
        {
            if (connection?.Meta is not { } meta) return ComposerAttachmentReader.MaxCount;
            var published = meta.Limits.AttachmentsPerMessage;
            return published <= 0
                ? ComposerAttachmentReader.LegacyMaxCount
                : Math.Min(published, ComposerAttachmentReader.MaxCount);
        }
    }


    public IEventStreamService Events => events ??= new GenerationEvents(this);

    private IEventStreamService? events;

    /// <summary>The remote byte access for avatars and attachments; null for in-memory checks.</summary>
    public IRemoteFiles? Files => connection;

    public Task<T> QueryAsync<T>(Func<IQueryService, CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => call(set.Queries, cancellationToken), cancellationToken));
    }

    /// <summary>Commands are not cancelled once sent; the result (or its replay) decides the outcome.</summary>
    public Task<T> CommandAsync<T>(Func<ICommandService, Task<T>> call)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => call(set.Commands)));
    }

    /// <summary>All stages of a send use the same captured connection, including its attachment transport and limits.</summary>
    internal Task<T> MessageSendAsync<T>(Func<ICommandService, RemoteServiceFactory?, MetaView?, Task<T>> call)
    {
        var set = Capture();
        return Observe(set, call(set.Commands, set.Factory, set.Factory?.ProbedMeta));
    }

    public Task<T> AdminAsync<T>(Func<IAdminService, Task<T>> call)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => call(set.Admin)));
    }

    internal Task<T> AdminAsync<T>(long expectedGeneration, CancellationToken cancellationToken, Func<IAdminService, Task<T>> call)
    {
        var set = Capture();
        if (set.Generation != expectedGeneration || cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken.IsCancellationRequested ? cancellationToken : new CancellationToken(canceled: true));
        return Observe(set, Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return call(set.Admin);
        }, cancellationToken));
    }

    public Task<ReceiverResourceResult> ResourceAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => set.Resources is null
            ? throw new InvalidOperationException(Loc.T("Ui.0111"))
            : set.Resources.BrowseAsync(projectId, query, cancellationToken), cancellationToken));
    }

    public Task<ReceiverMemorySettingsView> GetReceiverMemorySettingsAsync(Guid connectorId, Guid receiverInstanceId,
        CancellationToken cancellationToken = default)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => set.Memory is null
            ? throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, Loc.T("Memory.HubUnsupported"))
            : set.Memory.GetSettingsAsync(connectorId, receiverInstanceId, cancellationToken), cancellationToken));
    }

    public Task<ReceiverMemorySettingsView> UpdateReceiverMemorySettingsAsync(Guid connectorId, Guid receiverInstanceId,
        ReceiverMemorySettingsUpdate update, CancellationToken cancellationToken = default)
    {
        var set = Capture();
        return Observe(set, Task.Run(() => set.Memory is null
            ? throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, Loc.T("Memory.HubUnsupported"))
            : set.Memory.UpdateSettingsAsync(connectorId, receiverInstanceId, update, cancellationToken), cancellationToken));
    }

    public Task<IBrowserPreviewStreamConnection> ConnectBrowserPreviewStreamAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        CancellationToken cancellationToken)
    {
        var set = Capture();
        if (set.Factory is null)
            throw new NotSupportedException("Browser preview streaming requires a remote service connection.");
        return Observe(set, Task.Run(() => set.Factory.ConnectBrowserPreviewStreamAsync(projectId, branchId, previewId, cancellationToken), cancellationToken));
    }

    private ServiceSet Capture() => current() ?? throw new ServerNotConnectedException();

    private async Task<T> Observe<T>(ServiceSet set, Task<T> call)
    {
        if (connection is null)
        {
            return await call;
        }

        try
        {
            return await call;
        }
        catch (Exception exception)
        {
            connection.Observe(exception, set);
            throw;
        }
    }

    /// <summary>
    /// Opens each stream on the set that is current when reading starts and reports failures to the connection.
    /// After a switch the reader's retry opens a stream on the new set.
    /// </summary>
    private sealed class GenerationEvents(ServiceGateway owner) : IEventStreamService
    {
        public async IAsyncEnumerable<ProjectEventView> ReadAsync(
            Guid projectId,
            long after,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var set = owner.Capture();
            await using var enumerator = set.Events.ReadAsync(projectId, after, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync();
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    owner.connection?.Observe(exception, set, isEventStream: true);
                    throw;
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
    }
}
