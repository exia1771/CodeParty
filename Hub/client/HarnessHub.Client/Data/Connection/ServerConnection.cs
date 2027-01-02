using System.Diagnostics;
using System.Windows.Threading;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Connection;

public enum ServerConnectionState
{
    /// <summary>No server address / token yet: the window opens and points at 全部设置 → 连接服务.</summary>
    NotConfigured,
    Connecting,
    Connected,
    /// <summary>The service cannot be reached; retried in the background with a growing delay.</summary>
    Offline,
    /// <summary>The desktop access token was refused; not retried until the user changes it.</summary>
    Unauthorized,
    /// <summary>The server speaks another contract version (or is not a HarnessHub service).</summary>
    Incompatible,
    /// <summary>
    /// Held until the user acts, never retried (2026-11-08 proxy option): the saved proxy setting is unusable, the proxy
    /// wants authentication (407) or refuses the tunnel, or the secure connection cannot be verified. Not the tenant's
    /// Unauthorized: the tenant token is fine and must not be replaced.
    /// </summary>
    ConnectionBlocked
}

/// <summary>The outcome of a 测试连接 / probe, worded for people. The token is never part of it.</summary>
public sealed record ServerProbeOutcome(ServerConnectionState State, string Message, MetaView? Meta = null)
{
    public bool Succeeded => State == ServerConnectionState.Connected;
}

/// <summary>Remote byte access the avatar and attachment caches need.</summary>
public interface IRemoteFiles
{
    Task<byte[]> DownloadAvatarAsync(string avatarRef, CancellationToken cancellationToken);

    Task<byte[]> DownloadAttachmentAsync(Guid? projectId, string storageRef, CancellationToken cancellationToken);

    Task UploadAvatarAsync(string avatarRef, byte[] png, CancellationToken cancellationToken);
}

/// <summary>
/// The desktop's link to the HarnessHub service: the current connection generation (<see cref="ServiceSet"/>),
/// the visible connection state and background reconnection. The client never starts, stops or opens the
/// service's storage; closing the window only drops this connection.
/// <para>
/// Switching (new address or token) runs in this order on the UI thread: <see cref="Switching"/> lets the
/// views drop or quiesce what belongs to the old generation, the old set is unpublished and its factory
/// disposed, then the new set is published and probed. Probe and retry results are applied only when
/// their generation is still current.
/// </para>
/// </summary>
public sealed class ServerConnection : ObservableObject, IRemoteFiles, IAsyncDisposable
{
    private static readonly TimeSpan MinimumStreamProbeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30)
    ];

    internal WifiBridge Wifi { get; }
    private readonly ServerConnectionStore store;
    private readonly Dispatcher dispatcher;
    private ServerEndpoint? endpoint;
    private ServiceSet? current;
    private long generation;
    private ServerConnectionState state;
    private string statusText;
    private string? lastError;
    private MetaView? meta;
    private Guid? connectedInstance;
    private string? connectedUrl;
    private CancellationTokenSource? retry;
    private CancellationTokenSource? streamProbe;
    private long? lastStreamProbeAt;
    private bool disposed;

    /// <param name="enroll">Registers this computer's tenant with an initialization token; null uses the service (checks inject a fake).</param>
    public ServerConnection(ServerConnectionStore store, Dispatcher dispatcher, TenantEnroller? enroll = null)
    {
        this.store = store;
        Wifi = new WifiBridge(System.IO.Path.GetDirectoryName(store.FilePath)!);
        this.dispatcher = dispatcher;
        this.enroll = enroll ?? EnrollWithServiceAsync;
        ClientId = store.ClientId;
        endpoint = store.Load();
        Exception? blocked = null;
        if (IsConfigured(endpoint))
        {
            try
            {
                current = CreateSet(endpoint!);
            }
            catch (ArgumentException exception)
            {
                // HarnessHub.Remote refused the saved transport settings: hold, never fall back to direct.
                blocked = exception;
            }
        }

        state = current is not null ? ServerConnectionState.Connecting
            : endpoint is { HasProxyProblem: true } || blocked is not null ? ServerConnectionState.ConnectionBlocked
            : ServerConnectionState.NotConfigured;
        statusText = Describe(state, blocked);
        lastError = state == ServerConnectionState.ConnectionBlocked ? statusText : null;
        Gateway = new ServiceGateway(() => current, this);
        ObserveLanguage<ServerConnection>(static self =>
        {
            self.OnPropertyChanged(nameof(RouteText));
            self.OnPropertyChanged(nameof(ServerVersionText));
            if (self.state is ServerConnectionState.NotConfigured or ServerConnectionState.Connecting or ServerConnectionState.Connected or ServerConnectionState.Unauthorized or ServerConnectionState.Incompatible)
            {
                self.StatusText = Describe(self.state, null);
            }
        });
    }

    /// <summary>The gateway every view model uses; it captures the current generation per call.</summary>
    public ServiceGateway Gateway { get; }

    /// <summary>
    /// Raised on the UI thread just before the current generation is replaced. The flag is true when the new
    /// endpoint is another server (different address): views must drop everything from the old one (groups,
    /// connections, watchers, unread, pending async results). False (same address, new token): views keep
    /// their content and resynchronise after <see cref="Connected"/>.
    /// </summary>
    public event Action<bool>? Switching;

    /// <summary>
    /// Raised on the UI thread each time the connection becomes usable. The flag is true when it is a
    /// different HarnessHub instance than the last successful one (found by hub_instance_id even at the same
    /// address), so views reset instead of merging.
    /// </summary>
    public event Action<bool>? Connected;

    public ServerEndpoint? Endpoint => endpoint;

    /// <summary>The current generation, for checks that attribute a failure to it (or to a retired one).</summary>
    internal ServiceSet? CurrentSet => current;

    public ServerConnectionState State
    {
        get => state;
        private set
        {
            if (SetProperty(ref state, value))
            {
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(NeedsAttention));
                OnPropertyChanged(nameof(IsRetrying));
                OnPropertyChanged(nameof(IsIncompatible));
            }
        }
    }

    public bool IsConnected => State == ServerConnectionState.Connected;

    public bool IsRetrying => State == ServerConnectionState.Offline;

    public bool IsIncompatible => State == ServerConnectionState.Incompatible;

    /// <summary>The user has to do something (configure or fix the token / version) before it can connect.</summary>
    public bool NeedsAttention => State is ServerConnectionState.NotConfigured or ServerConnectionState.Unauthorized or ServerConnectionState.Incompatible or ServerConnectionState.ConnectionBlocked;

    /// <summary>
    /// The saved route, for the 连接服务 status area: 直连, or the HTTP proxy in use (or bypassed for a local server).
    /// Describes the setting only — never claims the proxy path works before a probe succeeds.
    /// </summary>
    public string? RouteText => endpoint switch
    {
        null => null,
        { HasProxyProblem: true } => Loc.T("Conn.0050"),
        { Proxy.Mode: DesktopProxyMode.Http, BypassesProxy: true } => Loc.T("Conn.0051"),
        { Proxy.Mode: DesktopProxyMode.Http } value => Loc.F("Conn.0052", value.Proxy.Address),
        _ => Loc.T("Conn.0053")
    };

    /// <summary>One line for the status chip and the settings page; never contains the token.</summary>
    public string StatusText
    {
        get => statusText;
        private set
        {
            if (SetProperty(ref statusText, value))
            {
                OnPropertyChanged(nameof(ErrorDetail));
            }
        }
    }

    /// <summary>The last failure's wording, kept until a later success.</summary>
    public string? LastError
    {
        get => lastError;
        private set
        {
            if (SetProperty(ref lastError, value))
            {
                OnPropertyChanged(nameof(ErrorDetail));
            }
        }
    }

    /// <summary>
    /// <see cref="LastError"/> only when it adds something to the status line (e.g. the reason behind "N 秒后重试");
    /// a held or refused state already says it there, so the page does not show the same sentence twice.
    /// </summary>
    public string? ErrorDetail => string.Equals(lastError, statusText, StringComparison.Ordinal) ? null : lastError;

    /// <summary>The connected service's metadata (version, limits); null while not connected.</summary>
    public MetaView? Meta
    {
        get => meta;
        private set
        {
            if (SetProperty(ref meta, value))
            {
                OnPropertyChanged(nameof(ServerVersionText));
            }
        }
    }

    public string? ServerVersionText => Meta is { } value
        ? Loc.F("Conn.0054", ContractInfo.DisplayProductName(value.ProductName), value.ApplicationVersion, value.ContractVersion)
        : null;

    private readonly TenantEnroller enroll;

    /// <summary>This computer's persistent identity, sent with every request (X-HarnessHub-Client-Id).</summary>
    public Guid ClientId { get; }

    /// <summary>The name this computer enrolls its tenant under.</summary>
    public static string ClientName => Environment.MachineName;

    /// <summary>This computer's tenant on the connected service; null before enrollment.</summary>
    public Guid? TenantId => endpoint?.TenantId ?? ServerEndpoint.TenantOf(endpoint?.AccessToken);

    /// <summary>
    /// Starts the first connection attempt. Call once from the UI thread. A saved tenant token connects directly; a
    /// first-run launch default (development scripts' initialization token, nothing saved yet) enrolls this computer
    /// once. A tenant token that later fails is reported, never replaced by a new enrollment.
    /// </summary>
    public void Start()
    {
        if (current is { } set)
        {
            _ = ProbeAsync(set);
        }
        else if (endpoint is { AccessToken.Length: > 0, HasTenantToken: false, HasProxyProblem: false } initial)
        {
            _ = EnrollFromLaunchDefaultsAsync(initial);
        }
    }

    /// <summary>
    /// First run with launch defaults: enrolls once. While the service is still starting (unreachable) it tries again
    /// with the usual growing delay; any other failure stops and is shown. Saving something on the page takes over.
    /// </summary>
    private async Task EnrollFromLaunchDefaultsAsync(ServerEndpoint initial)
    {
        for (var attempt = 0; !disposed && ReferenceEquals(endpoint, initial); attempt++)
        {
            SetState(ServerConnectionState.Connecting, null);
            StatusText = Loc.T("Conn.0055");
            try
            {
                await SaveAndConnectAsync(initial);
                return;
            }
            catch (Exception exception) when (!disposed)
            {
                var classified = exception is TenantEnrollmentMismatchException ? ServerConnectionState.NotConfigured : Classify(exception);
                var unreachable = classified == ServerConnectionState.Offline;
                LastError = DescribeEnrollment(exception);
                SetState(unreachable ? ServerConnectionState.Offline
                    : classified == ServerConnectionState.ConnectionBlocked ? ServerConnectionState.ConnectionBlocked
                    : ServerConnectionState.NotConfigured, exception);
                StatusText = LastError;
                if (!unreachable)
                {
                    return;
                }
            }

            await Task.Delay(RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)]);
        }
    }

    /// <summary>
    /// Registers this computer's tenant with the service's initialization token. The returned tenant token must belong
    /// to this computer (same client id) and name the tenant it reports; anything else is refused, never saved.
    /// </summary>
    private async Task<ServerEndpoint> EnrollAsync(ServerEndpoint initial)
    {
        // Read (or create) the secret key only when enrolling; a tenant token alone never needs it.
        var key = await Task.Run(() => store.EnrollmentKey);
        var result = await Task.Run(() => enroll(initial, ClientId, ClientName, key, CancellationToken.None));
        if (result.ClientId != ClientId || ServerEndpoint.TenantOf(result.AccessToken) is not { } tenant || tenant != result.TenantId)
        {
            throw new TenantEnrollmentMismatchException();
        }

        // `with` keeps the transport (proxy) the enrollment went through; only the identity is replaced.
        return initial with { AccessToken = result.AccessToken, TenantId = result.TenantId, TenantName = result.Name };
    }

    private static async Task<TenantEnrollment> EnrollWithServiceAsync(ServerEndpoint initial, Guid clientId, string clientName, string enrollmentKey, CancellationToken cancellationToken)
    {
        // The same mapping as every other factory: enrollment goes through the chosen proxy too.
        await using var factory = new RemoteServiceFactory(Options(initial, clientId));
        var result = await factory.EnrollTenantAsync(clientId, clientName, enrollmentKey, cancellationToken);
        return new TenantEnrollment(result.TenantId, result.AccessToken, result.ClientId, result.Name);
    }

    /// <summary>People-facing wording for a failed enrollment (the initialization token is never echoed).</summary>
    internal static string DescribeEnrollment(Exception exception) => exception switch
    {
        TenantEnrollmentMismatchException => Loc.T("Conn.0056"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.DesktopUnauthorized } =>
            Loc.T("Conn.0057"),
        // Local identity / key problems (unreadable key, unwritable directory) carry their own user-facing wording.
        InvalidOperationException local => local.Message,
        _ => Loc.T("Conn.0058") + Describe(Classify(exception), exception)
    };

    /// <summary>
    /// 测试连接 on a throwaway factory (with this computer's client id); the current connection is untouched. A tenant
    /// token is probed; an initialization token is only validated by the service (no tenant is created — that happens
    /// once, on 保存并连接).
    /// </summary>
    public async Task<ServerProbeOutcome> TestAsync(ServerEndpoint candidate, CancellationToken cancellationToken)
    {
        RemoteServiceFactory factory;
        try
        {
            // The draft's own transport (proxy included); an unusable proxy setting is refused here, never tried directly.
            factory = new RemoteServiceFactory(Options(candidate, ClientId));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return new ServerProbeOutcome(ServerConnectionState.ConnectionBlocked, Describe(ServerConnectionState.ConnectionBlocked, null));
        }

        try
        {
            if (!candidate.HasTenantToken)
            {
                try
                {
                    await Task.Run(() => factory.ValidateEnrollmentTokenAsync(cancellationToken), cancellationToken);
                    return new ServerProbeOutcome(ServerConnectionState.Connected, Loc.T("Conn.0059"));
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    var failed = Classify(exception);
                    return new ServerProbeOutcome(
                        failed,
                        failed == ServerConnectionState.Unauthorized ? Loc.T("Conn.0060") : DescribeTest(failed, exception));
                }
            }

            try
            {
                var result = await Task.Run(() => factory.ProbeAsync(cancellationToken), cancellationToken);
                return new ServerProbeOutcome(
                    ServerConnectionState.Connected,
                    Loc.F("Conn.0061", ContractInfo.DisplayProductName(result.Meta.ProductName), result.Meta.ApplicationVersion, result.Meta.ContractVersion),
                    result.Meta);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var failed = Classify(exception);
                return new ServerProbeOutcome(failed, DescribeTest(failed, exception));
            }
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    /// <summary>A 测试连接 result is a one-off: no "正在重试" (the test is never retried); the reason stays.</summary>
    private static string DescribeTest(ServerConnectionState failed, Exception exception) =>
        failed == ServerConnectionState.Offline && exception is not DesktopTransportException
            ? Loc.T("Conn.0062")
            : Describe(failed, exception);

    /// <summary>
    /// 保存并连接: saves the endpoint (token DPAPI-encrypted), retires the current generation and connects a
    /// new one — even when only the token changed.
    /// </summary>
    public async Task SaveAndConnectAsync(ServerEndpoint next)
    {
        if (!next.HasTenantToken)
        {
            // An initialization token is used once, here, to enroll this computer; only the tenant token is saved.
            // Enrollment failures throw before anything is saved or switched.
            next = await EnrollAsync(next);
        }
        else
        {
            var tenant = ServerEndpoint.TenantOf(next.AccessToken);
            next = next with
            {
                TenantId = tenant,
                TenantName = next.TenantName ?? (endpoint?.TenantId == tenant ? endpoint?.TenantName : null)
            };
        }

        await store.SaveAsync(next);
        if (endpoint != next) await Wifi.StopAsync();
        var serverChanged = endpoint is null || !next.IsSameServer(endpoint);
        // Same address, other proxy: serverChanged stays false — tenant, token and the views' content are kept, only the
        // generation (factory, connection pool, event stream) is rebuilt.
        endpoint = next;
        OnPropertyChanged(nameof(Endpoint));
        OnPropertyChanged(nameof(RouteText));
        await SwitchAsync(serverChanged);
    }

    /// <summary>重新连接 now (status chip / settings page) with a fresh generation for the same endpoint.</summary>
    public Task ReconnectAsync() => IsConfigured(endpoint) ? SwitchAsync(serverChanged: false) : Task.CompletedTask;

    private async Task SwitchAsync(bool serverChanged)
    {
        CancelRetry();
        CancelStreamProbe();
        // 1. Views drop / quiesce what belongs to the old generation while it is still current.
        Switching?.Invoke(serverChanged);
        if (serverChanged)
        {
            connectedInstance = null;
            connectedUrl = null;
        }

        // 2. Unpublish and dispose the old factory: anything still holding it fails clearly.
        var old = current;
        current = null;
        Meta = null;
        if (old?.Factory is { } oldFactory)
        {
            await oldFactory.DisposeAsync();
        }

        if (disposed)
        {
            return;
        }

        // 3. Publish the new generation and probe it.
        if (!IsConfigured(endpoint))
        {
            if (endpoint is { HasProxyProblem: true })
            {
                LastError = Describe(ServerConnectionState.ConnectionBlocked, null);
                SetState(ServerConnectionState.ConnectionBlocked, null);
            }
            else
            {
                SetState(ServerConnectionState.NotConfigured, null);
            }

            return;
        }

        ServiceSet set;
        try
        {
            set = current = CreateSet(endpoint!);
        }
        catch (ArgumentException exception)
        {
            // Unusable transport settings: held for the user, never retried and never tried directly.
            LastError = Describe(ServerConnectionState.ConnectionBlocked, exception);
            SetState(ServerConnectionState.ConnectionBlocked, exception);
            return;
        }

        await ProbeAsync(set);
    }

    /// <summary>
    /// A gateway, event-stream or file call made on <paramref name="set"/> (captured when the call started)
    /// failed. A connection-level failure changes the state only while that generation is still current, so a
    /// late SERVICE_UNREACHABLE from a retired server never marks the new connection offline.
    /// </summary>
    internal void Observe(Exception exception, ServiceSet set, bool isEventStream = false)
    {
        if (exception is AggregateException { InnerException: { } inner })
        {
            exception = inner;
        }

        if (exception is not HarnessHubBusinessException { Code: BusinessErrorCodes.ServiceUnreachable or BusinessErrorCodes.DesktopUnauthorized or BusinessErrorCodes.UnsupportedContractVersion } ||
            !ReferenceEquals(set, current))
        {
            return;
        }

        var failed = Classify(exception);
        dispatcher.BeginInvoke(() =>
        {
            // Only a failure of the generation that is still current, and only once per state.
            if (disposed || !ReferenceEquals(set, current) || State is ServerConnectionState.Connecting || State == failed)
            {
                return;
            }

            if (isEventStream && failed == ServerConnectionState.Offline)
            {
                // A project stream can end while the tenant connection and other projects are healthy.
                // The project retries its own stream. Confirm the shared connection before changing its status.
                if (State == ServerConnectionState.Connected) _ = VerifyStreamConnectionAsync(set);
                return;
            }

            Fail(set, failed, exception);
        });
    }

    private async Task VerifyStreamConnectionAsync(ServiceSet set)
    {
        if (streamProbe is not null ||
            lastStreamProbeAt is { } previous && Stopwatch.GetElapsedTime(previous) < MinimumStreamProbeInterval) return;

        using var probe = new CancellationTokenSource();
        streamProbe = probe;
        lastStreamProbeAt = Stopwatch.GetTimestamp();
        bool IsCurrent() => ReferenceEquals(streamProbe, probe) && ReferenceEquals(set, current) && !disposed;
        try
        {
            var result = await Task.Run(() => set.Factory!.ProbeAsync(probe.Token), probe.Token);
            if (IsCurrent()) Succeed(set, result.Meta, notifyIfUnchanged: false);
        }
        catch (Exception exception)
        {
            if (IsCurrent()) Fail(set, Classify(exception), exception);
        }
        finally
        {
            if (ReferenceEquals(streamProbe, probe)) streamProbe = null;
        }
    }

    private async Task ProbeAsync(ServiceSet set)
    {
        CancelRetry();
        SetState(ServerConnectionState.Connecting, null);
        try
        {
            var result = await Task.Run(() => set.Factory!.ProbeAsync(CancellationToken.None));
            Succeed(set, result.Meta);
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(set, current) && !disposed)
            {
                Fail(set, Classify(exception), exception);
            }
        }
    }

    /// <summary>Applies a successful probe when its generation is still current (UI thread).</summary>
    private void Succeed(ServiceSet set, MetaView result, bool notifyIfUnchanged = true)
    {
        if (!ReferenceEquals(set, current) || disposed)
        {
            return;
        }

        var instanceChanged = connectedUrl is not null &&
            (result.HubInstanceId is { } instance && connectedInstance is { } previous
                ? instance != previous
                : !string.Equals(connectedUrl, set.Endpoint!.ServerUrl, StringComparison.OrdinalIgnoreCase));
        connectedInstance = result.HubInstanceId ?? connectedInstance;
        connectedUrl = set.Endpoint!.ServerUrl;
        Meta = result;
        LastError = null;
        SetState(ServerConnectionState.Connected, null);
        if (instanceChanged || notifyIfUnchanged) Connected?.Invoke(instanceChanged);
    }

    private void Fail(ServiceSet set, ServerConnectionState failed, Exception exception)
    {
        // Any failure ends the running retry first: a held state (407 / TLS / refused tunnel reported by SSE or lease
        // renewal while offline) must not keep probing, nor be turned back into Connected by a late retry result.
        CancelRetry();
        Meta = null;
        LastError = Describe(failed, exception);
        if (failed == ServerConnectionState.ConnectionBlocked && ReferenceEquals(set, current))
        {
            // Held: retire this generation so nothing keeps talking through the refused transport — no lease renewal,
            // no event-stream reconnects, no in-flight calls. Synchronous Dispose cancels them without the session
            // release request DisposeAsync would send. Endpoint, identity and views stay (no Switching); only
            // 重新连接 / 保存并连接 builds a new generation. Late results of this set are ignored by generation checks.
            current = null;
            set.Factory?.Dispose();
        }

        SetState(failed, exception);
        if (failed == ServerConnectionState.Offline)
        {
            var cancellation = retry = new CancellationTokenSource();
            _ = RetryAsync(set, cancellation.Token);
        }
    }

    /// <summary>Re-probes the same generation with a growing delay while it is current and offline.</summary>
    private async Task RetryAsync(ServiceSet set, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var delay = RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)];
            StatusText = Loc.F("Conn.0063", delay.TotalSeconds);
            try
            {
                await Task.Delay(delay, cancellationToken);
                var result = await Task.Run(() => set.Factory!.ProbeAsync(cancellationToken), cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                Succeed(set, result.Meta);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Switched, reconnected by hand or closed: not a service failure.
                return;
            }
            catch (Exception exception)
            {
                // A probe that fails after this retry was cancelled (held, switched, reconnected) changes nothing.
                if (cancellationToken.IsCancellationRequested || !ReferenceEquals(set, current) || disposed)
                {
                    return;
                }

                var failed = Classify(exception);
                if (failed != ServerConnectionState.Offline)
                {
                    Fail(set, failed, exception);
                    return;
                }

                LastError = Describe(failed, exception);
            }
        }
    }

    private void CancelRetry()
    {
        retry?.Cancel();
        retry?.Dispose();
        retry = null;
    }

    private void CancelStreamProbe()
    {
        var pending = streamProbe;
        streamProbe = null;
        lastStreamProbeAt = null;
        pending?.Cancel();
    }

    private void SetState(ServerConnectionState next, Exception? exception)
    {
        if (next != ServerConnectionState.Connected) CancelStreamProbe();
        State = next;
        StatusText = Describe(next, exception);
    }

    /// <summary>Throws ArgumentException when HarnessHub.Remote refuses the transport settings.</summary>
    private ServiceSet CreateSet(ServerEndpoint target)
    {
        var factory = new RemoteServiceFactory(Options(target, ClientId));
        var set = new ServiceSet(
            ++generation,
            target,
            factory,
            factory.Create<IQueryService>(),
            factory.Create<ICommandService>(),
            factory.Create<IAdminService>(),
            factory.Events,
            factory.Create<IReceiverResourceService>(),
            factory.Create<IReceiverMemoryService>());
        // Background lease renewal reports its transport failures (proxy / TLS / timeout) here, attributed to this
        // generation: Observe ignores them once the set is retired, so an old factory never marks a new connection.
        factory.TransportFailed += exception => Observe(exception, set);
        return set;
    }

    /// <summary>
    /// The one mapping from an endpoint to HarnessHub.Remote's options (probe, 测试连接, enrollment, live generation).
    /// Every request carries this computer's client id (X-HarnessHub-Client-Id) and goes through the endpoint's proxy
    /// setting; an endpoint whose saved proxy setting is unusable is refused rather than mapped to direct.
    /// </summary>
    internal static DesktopConnectionOptions Options(ServerEndpoint target, Guid clientId) => target.HasProxyProblem
        ? throw new InvalidOperationException(ServerConnectionStore.ProxyProblemText)
        : new()
        {
            ServerUrl = target.ServerUrl,
            AccessToken = target.AccessToken,
            ClientId = clientId,
            Proxy = target.Proxy,
            Language = AppLocalization.Current.EffectiveLanguage,
            LanguageProvider = static () => AppLocalization.Current.EffectiveLanguage
        };

    /// <summary>Connectable: an address, this computer's tenant token (an initialization token only enrolls) and a usable proxy setting.</summary>
    private static bool IsConfigured(ServerEndpoint? value) =>
        value is { ServerUrl.Length: > 0, HasTenantToken: true, HasProxyProblem: false };

    private static ServerConnectionState Classify(Exception exception) => exception switch
    {
        AggregateException { InnerException: { } inner } => Classify(inner),
        // Transport failures first: their Code is SERVICE_UNREACHABLE, so the generic branches below would flatten them.
        DesktopTransportException { Error: DesktopTransportError.ProxyAuthenticationRequired or DesktopTransportError.TlsFailure } =>
            ServerConnectionState.ConnectionBlocked,
        DesktopTransportException transport => transport.Retryable ? ServerConnectionState.Offline : ServerConnectionState.ConnectionBlocked,
        // HarnessHub.Remote refused the transport settings (factory construction).
        ArgumentException => ServerConnectionState.ConnectionBlocked,
        HarnessHubBusinessException { Code: BusinessErrorCodes.DesktopUnauthorized } => ServerConnectionState.Unauthorized,
        HarnessHubBusinessException { Code: BusinessErrorCodes.UnsupportedContractVersion } => ServerConnectionState.Incompatible,
        HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError } => ServerConnectionState.NotConfigured,
        _ => ServerConnectionState.Offline
    };

    /// <summary>People-facing wording. Server messages are English protocol text, so they are not shown as is.</summary>
    internal static string Describe(ServerConnectionState value, Exception? exception) => value switch
    {
        _ when Unwrap(exception) is DesktopTransportException transport => DescribeTransport(transport),
        ServerConnectionState.ConnectionBlocked => ServerConnectionStore.ProxyProblemText,
        ServerConnectionState.NotConfigured when exception is not null =>
            Loc.T("Conn.0064"),
        ServerConnectionState.NotConfigured => Loc.T("Conn.0065"),
        ServerConnectionState.Connecting => Loc.T("Conn.0066"),
        ServerConnectionState.Connected => Loc.T("Conn.0067"),
        ServerConnectionState.Offline => Loc.T("Conn.0068"),
        ServerConnectionState.Unauthorized => Loc.T("Conn.0024"),
        ServerConnectionState.Incompatible => Loc.T("Conn.0025"),
        _ => string.Empty
    };

    private static Exception? Unwrap(Exception? exception) =>
        exception is AggregateException { InnerException: { } inner } ? Unwrap(inner) : exception;

    /// <summary>
    /// Wording per transport failure (HarnessHub.Remote's classification, never its English message). Held failures say
    /// what the user can change; retried ones say the reason only (the status line adds the retry countdown). A proxy
    /// failure is not blamed on the proxy machine without evidence, and nothing here mentions the token.
    /// </summary>
    internal static string DescribeTransport(DesktopTransportException transport) => transport.Error switch
    {
        DesktopTransportError.ProxyAuthenticationRequired =>
            Loc.T("Conn.0069"),
        DesktopTransportError.TlsFailure =>
            Loc.T("Conn.0070"),
        DesktopTransportError.ProxyTunnelFailed when !transport.Retryable =>
            Loc.F("Conn.0071", StatusSuffix(transport)),
        DesktopTransportError.ProxyTunnelFailed =>
            Loc.F("Conn.0072", StatusSuffix(transport)),
        DesktopTransportError.ProxyUnavailable => Loc.T("Conn.0073"),
        DesktopTransportError.Timeout => transport.UsesProxy ? Loc.T("Conn.0074") : Loc.T("Conn.0075"),
        _ => transport.UsesProxy ? Loc.T("Conn.0076") : Loc.T("Conn.0077")
    };

    private static string StatusSuffix(DesktopTransportException transport) =>
        transport.ProxyStatusCode is { } code ? $"（HTTP {(int)code}）" : string.Empty;

    Task<byte[]> IRemoteFiles.DownloadAvatarAsync(string avatarRef, CancellationToken cancellationToken) =>
        Observed(Capture(), factory => factory.DownloadFileAsync(avatarRef, cancellationToken));

    Task<byte[]> IRemoteFiles.DownloadAttachmentAsync(Guid? projectId, string storageRef, CancellationToken cancellationToken) =>
        Observed(Capture(), factory => projectId is { } project
            ? factory.DownloadAttachmentAsync(project, storageRef, cancellationToken)
            : factory.DownloadFileAsync(storageRef, cancellationToken));

    Task IRemoteFiles.UploadAvatarAsync(string avatarRef, byte[] png, CancellationToken cancellationToken) =>
        Observed(Capture(), async factory =>
        {
            await factory.UploadAvatarAsync(avatarRef, png, cancellationToken);
            return true;
        });

    private ServiceSet Capture() => current is { Factory: not null } set ? set : throw new ServerNotConnectedException();

    /// <summary>Runs a file call on the generation captured when it started; failures are attributed to that generation.</summary>
    private async Task<T> Observed<T>(ServiceSet set, Func<RemoteServiceFactory, Task<T>> call)
    {
        try
        {
            return await Task.Run(() => call(set.Factory!));
        }
        catch (Exception exception)
        {
            Observe(exception, set);
            throw;
        }
    }

    /// <summary>Drops the connection when the client exits; the service keeps running.</summary>
    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await Wifi.StopAsync();
        CancelRetry();
        CancelStreamProbe();
        var old = current;
        current = null;
        if (old?.Factory is { } factory)
        {
            await factory.DisposeAsync();
        }
    }
}
