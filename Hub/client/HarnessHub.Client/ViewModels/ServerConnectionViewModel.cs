using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Mvvm;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// 全部设置 → 连接服务 / 代理: the HarnessHub service address, the client connection method (直连 / HTTP 代理, 2026-11-08
/// Cloudflare Tunnel task), the desktop access token, 测试连接 and 保存并连接, plus the live connection state. Since the
/// 2026-11-26 Decision API batch the client proxy is edited on its own 代理 page; both pages bind this one view model, so
/// they share a single draft and save the same local connection.json (no second client proxy store). The token draft
/// comes from a PasswordBox (code-behind) and is never shown, logged or put into a message; leaving it empty keeps the
/// saved one.
/// </summary>
public sealed class ServerConnectionViewModel : ObservableObject
{
    private readonly ServerConnection connection;
    private string urlDraft;
    private string tokenDraft = string.Empty;
    private string? initializedForUrl;
    private DesktopProxyMode? proxyModeDraft;
    private string proxyAddressDraft = string.Empty;
    private bool isBusy;
    private string? testResult;
    private bool testSucceeded;
    private string? initNoticeKey;
    private string? initNoticeArg;
    private bool initSucceeded;
    private string? error;
    private long draftVersion;
    private CancellationTokenSource? testCancellation;

    public ServerConnectionViewModel(ServerConnection connection)
    {
        this.connection = connection;
        urlDraft = connection.Endpoint?.ServerUrl ?? ServerEndpoint.DefaultServerUrl;
        (proxyModeDraft, proxyAddressDraft) = SavedProxy(connection.Endpoint);
        connection.PropertyChanged += OnConnectionChanged;
        TestCommand = new RelayCommand(() => _ = TestAsync(), () => !IsBusy);
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => !IsBusy);
        ReconnectCommand = new RelayCommand(() => _ = connection.ReconnectAsync(), () => !IsBusy && HasSavedToken && !HasProxyProblem);
        InitializeCommand = new RelayCommand(() => _ = InitializeFromTrustedSourceAsync(), () => !IsBusy);
        ObserveLanguage(nameof(PageStatusText), nameof(ProxySummaryText), nameof(TokenHint), nameof(TokenPlaceholder),
            nameof(TenantName), nameof(InitializeHelpText), nameof(InitNotice));
    }

    public ServerConnection Connection => connection;

    /// <summary>
    /// Concise status heading for the 连接服务 page itself: when unconfigured with no failure reason, avoids repeating
    /// the "go to 全部设置 → 连接服务" navigation hint while preserving every real connection or enrollment error verbatim.
    /// </summary>
    public string PageStatusText => connection.State switch
    {
        ServerConnectionState.NotConfigured when string.IsNullOrEmpty(connection.LastError) => Loc.T("Settings.Server.NotConfigured"),
        ServerConnectionState.Connected => Loc.T("Settings.Server.Connected"),
        _ => connection.StatusText
    };

    public ICommand TestCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ReconnectCommand { get; }
    public ICommand InitializeCommand { get; }

    /// <summary>
    /// Optional user-driven file selector wired by the view when no injected launch token source exists
    /// (e.g. portable builds connecting to a local server). Returns the chosen file path or null when cancelled.
    /// </summary>
    public Func<string?>? TokenFilePicker { get; set; }

    /// <summary>
    /// Internal test hook overriding the background file read; defaults to <see cref="Task.Run"/> calling
    /// <see cref="ServerConnectionStore.ReadAuthorizedTokenFile"/> off the UI thread.
    /// </summary>
    internal Func<string?, Task<ServerConnectionStore.TokenFileReadResult>>? TokenFileReader { get; set; }

    public string UrlDraft
    {
        get => urlDraft;
        set
        {
            if (SetProperty(ref urlDraft, value))
            {
                var clearedInitializedToken = false;
                if (initializedForUrl is not null)
                {
                    var normalized = ServerEndpoint.NormalizeUrl(value);
                    if (normalized is null
                        || !string.Equals(normalized, initializedForUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        initializedForUrl = null;
                        tokenDraft = string.Empty;
                        OnPropertyChanged(nameof(TokenDraft));
                        TokenCleared?.Invoke();
                        clearedInitializedToken = true;
                    }
                }

                OnPropertyChanged(nameof(ShowProxyBypassNote));
                OnPropertyChanged(nameof(ProxyTargetText));
                OnPropertyChanged(nameof(InitializeHelpText));
                NotifyTokenHelpChanged();
                DraftChanged();
                if (clearedInitializedToken)
                {
                    SetInitNotice(false, "Conn.Init.ClearedOnAddressChange");
                }
            }
        }
    }

    /// <summary>Set by the PasswordBox; empty means "keep the saved token" only while the address still matches the saved endpoint.</summary>
    public string TokenDraft
    {
        get => tokenDraft;
        set
        {
            if (SetProperty(ref tokenDraft, value ?? string.Empty))
            {
                initializedForUrl = null;
                DraftChanged();
            }
        }
    }

    /// <summary>
    /// The chosen connection method; null only when the saved setting could not be read, so the user has to pick one
    /// explicitly (an unreadable setting is never silently shown as 直连).
    /// </summary>
    public DesktopProxyMode? ProxyModeDraft
    {
        get => proxyModeDraft;
        private set
        {
            if (SetProperty(ref proxyModeDraft, value))
            {
                OnPropertyChanged(nameof(IsDirectProxy));
                OnPropertyChanged(nameof(IsHttpProxy));
                OnPropertyChanged(nameof(ShowProxyBypassNote));
                OnProxySummaryChanged();
                DraftChanged();
            }
        }
    }

    /// <summary>直连 radio button. Unchecking (another choice in the group) is ignored; the other setter decides.</summary>
    public bool IsDirectProxy
    {
        get => ProxyModeDraft == DesktopProxyMode.Direct;
        set
        {
            if (value)
            {
                ProxyModeDraft = DesktopProxyMode.Direct;
            }
        }
    }

    /// <summary>HTTP 代理 radio button; shows the proxy address field.</summary>
    public bool IsHttpProxy
    {
        get => ProxyModeDraft == DesktopProxyMode.Http;
        set
        {
            if (value)
            {
                ProxyModeDraft = DesktopProxyMode.Http;
            }
        }
    }

    /// <summary>The proxy address being typed. Kept while switching to 直连 so switching back needs no retyping; saved only for HTTP 代理.</summary>
    public string ProxyAddressDraft
    {
        get => proxyAddressDraft;
        set
        {
            if (SetProperty(ref proxyAddressDraft, value ?? string.Empty))
            {
                OnProxySummaryChanged();
                DraftChanged();
            }
        }
    }

    /// <summary>HTTP 代理 chosen for a local server address: HarnessHub.Remote always goes direct there (same loopback rule).</summary>
    public bool ShowProxyBypassNote =>
        IsHttpProxy && ServerEndpoint.NormalizeUrl(UrlDraft) is { } url && ServerEndpoint.IsLoopbackServer(url);

    public bool HasSavedToken => connection.Endpoint is { HasTenantToken: true };

    /// <summary>The method shown on 连接服务 (the proxy itself is edited on 代理), including unsaved edits from 代理.</summary>
    public string ProxySummaryText => ProxyModeDraft switch
    {
        DesktopProxyMode.Direct => Loc.T("Conn.0092"),
        DesktopProxyMode.Http => ProxyAddressDraft.Trim() is { Length: > 0 } address ? Loc.F("Conn.0093", address) : Loc.T("Conn.0094"),
        _ => Loc.T("Conn.0095")
    };

    /// <summary>The proxy draft differs from what is saved: 连接服务 says so, because 保存并连接 also saves it.</summary>
    public bool HasUnsavedProxyChange
    {
        get
        {
            var (mode, address) = SavedProxy(connection.Endpoint);
            if (ProxyModeDraft != mode)
            {
                return true;
            }

            return ProxyModeDraft == DesktopProxyMode.Http
                && !string.Equals(Normalized(ProxyAddressDraft), Normalized(address), StringComparison.OrdinalIgnoreCase);

            static string Normalized(string value) =>
                DesktopProxyOptions.TryNormalizeAddress(value, out var normalized) && normalized is not null ? normalized : value.Trim();
        }
    }

    /// <summary>Where 代理 → 保存并重新连接 connects (the address on 连接服务, typed or saved).</summary>
    public string ProxyTargetText => ServerEndpoint.NormalizeUrl(UrlDraft) ?? UrlDraft.Trim();

    /// <summary>The saved proxy setting is unusable; the connection is held until a method is chosen and saved again.</summary>
    public bool HasProxyProblem => connection.Endpoint is { HasProxyProblem: true };

    private void NotifyTokenHelpChanged()
    {
        OnPropertyChanged(nameof(TokenHint));
        OnPropertyChanged(nameof(TokenPlaceholder));
    }

    private (string Hint, string Placeholder) TokenHelpKeys => !HasSavedToken
        ? ("Conn.0097", "Settings.Server.NewToken")
        : MatchesSavedAddress(ServerEndpoint.NormalizeUrl(UrlDraft))
            ? ("Conn.0096", "Settings.Server.SavedToken")
            : ("Conn.Init.TokenHintAddressChanged", "Settings.Server.ChangedAddressToken");

    public string TokenPlaceholder => Loc.T(TokenHelpKeys.Placeholder);
    public string TokenHint => Loc.T(TokenHelpKeys.Hint);

    private bool MatchesSavedAddress(string? normalizedUrl) =>
        normalizedUrl is not null
        && connection.Endpoint?.ServerUrl is { } savedUrl
        && ServerEndpoint.NormalizeUrl(savedUrl) is { } normalizedSaved
        && string.Equals(normalizedUrl, normalizedSaved, StringComparison.OrdinalIgnoreCase);

    /// <summary>Contextual help text describing what clicking 初始化 will do for the current address and launch configuration.</summary>
    public string InitializeHelpText
    {
        get
        {
            var normalized = ServerEndpoint.NormalizeUrl(UrlDraft);
            var injected = ServerConnectionStore.InspectInjectedTokenSource();
            if (injected.Status == ServerConnectionStore.InjectedTokenSourceStatus.Available
                && normalized is not null
                && string.Equals(normalized, injected.BoundServerUrl, StringComparison.OrdinalIgnoreCase))
            {
                return Loc.F("Settings.Server.InitializeHelpConfigured", injected.BoundServerUrl!);
            }

            if (normalized is not null && !ServerEndpoint.IsLoopbackServer(normalized))
            {
                return Loc.T("Settings.Server.InitializeHelpRemote");
            }

            return Loc.T("Settings.Server.InitializeHelpPickFile");
        }
    }

    public string? InitNotice => initNoticeKey is null
        ? null
        : initNoticeArg is null ? Loc.T(initNoticeKey) : Loc.F(initNoticeKey, initNoticeArg);

    public bool InitSucceeded
    {
        get => initSucceeded;
        private set => SetProperty(ref initSucceeded, value);
    }

    private void SetInitNotice(bool succeeded, string? key, string? arg = null)
    {
        initNoticeKey = key;
        initNoticeArg = arg;
        InitSucceeded = succeeded;
        OnPropertyChanged(nameof(InitNotice));
    }

    /// <summary>This computer's persistent identity; shown so the user can tell computers apart on the service.</summary>
    public string ClientIdText => connection.ClientId.ToString("D");

    public string? TenantIdText => connection.TenantId?.ToString("D");

    public string? TenantName => connection.TenantId is null ? Loc.T("Conn.0098") : connection.Endpoint?.TenantName;

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? TestResult
    {
        get => testResult;
        private set => SetProperty(ref testResult, value);
    }

    public bool TestSucceeded
    {
        get => testSucceeded;
        private set => SetProperty(ref testSucceeded, value);
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value)) OnPropertyChanged(nameof(PageError));
        }
    }

    // A blocked proxy already explains the failure in the service header. Keep Error on the separate proxy page.
    public string? PageError => Error == PageStatusText ? null : Error;

    /// <summary>Called when the page opens: shows the saved address and connection method again (unsaved edits are dropped).</summary>
    public void Open()
    {
        if (IsBusy)
        {
            return;
        }

        draftVersion++;
        UrlDraft = connection.Endpoint?.ServerUrl ?? ServerEndpoint.DefaultServerUrl;
        var (mode, address) = SavedProxy(connection.Endpoint);
        ProxyModeDraft = mode;
        ProxyAddressDraft = address;
        ClearResult();
        ShowProxyProblem();
        OnPropertyChanged(nameof(HasSavedToken));
        OnPropertyChanged(nameof(HasProxyProblem));
        NotifyTokenHelpChanged();
        OnPropertyChanged(nameof(InitializeHelpText));
    }

    /// <summary>The page closed: a running test or background token read is abandoned quietly (not a service failure).</summary>
    public void Close()
    {
        draftVersion++;
        testCancellation?.Cancel();
    }

    /// <summary>
    /// The saved method and address for the drafts. An unknown saved mode leaves no choice selected; an invalid saved
    /// HTTP address is shown as typed so it can be corrected.
    /// </summary>
    private static (DesktopProxyMode? Mode, string Address) SavedProxy(ServerEndpoint? saved) => saved switch
    {
        null => (DesktopProxyMode.Direct, string.Empty),
        { HasProxyProblem: true, Proxy.Mode: DesktopProxyMode.Direct } => (null, string.Empty),
        { } value => (value.Proxy.Mode, value.Proxy.Address ?? string.Empty)
    };

    private void ShowProxyProblem()
    {
        if (HasProxyProblem)
        {
            Error = ServerConnectionStore.ProxyProblemText;
        }
    }

    private ServerEndpoint? Draft()
    {
        if (ServerEndpoint.NormalizeUrl(UrlDraft) is not { } url)
        {
            Error = Loc.T("Conn.0100");
            return null;
        }

        DesktopProxyOptions proxy;
        switch (ProxyModeDraft)
        {
            case DesktopProxyMode.Direct:
                proxy = new DesktopProxyOptions();
                break;
            case DesktopProxyMode.Http when DesktopProxyOptions.TryNormalizeAddress(ProxyAddressDraft, out var address):
                proxy = new DesktopProxyOptions { Mode = DesktopProxyMode.Http, Address = address };
                break;
            case DesktopProxyMode.Http:
                Error = Loc.T("Conn.0101");
                return null;
            default:
                Error = Loc.T("Conn.0102");
                return null;
        }

        if (initializedForUrl is not null
            && !string.Equals(url, initializedForUrl, StringComparison.OrdinalIgnoreCase))
        {
            initializedForUrl = null;
            tokenDraft = string.Empty;
            OnPropertyChanged(nameof(TokenDraft));
            TokenCleared?.Invoke();
        }

        var token = TokenDraft.Trim();
        var matchesSavedAddress = MatchesSavedAddress(url);
        if (token.Length == 0 && matchesSavedAddress)
        {
            token = connection.Endpoint?.AccessToken ?? string.Empty;
        }

        if (token.Length == 0)
        {
            Error = HasSavedToken && !matchesSavedAddress
                ? Loc.T("Conn.Init.TokenRequiredForNewAddress")
                : Loc.T("Conn.0103");
            return null;
        }

        return new ServerEndpoint(url, token) { Proxy = proxy };
    }

    private async Task TestAsync()
    {
        ClearResult();
        if (Draft() is not { } candidate)
        {
            return;
        }

        IsBusy = true;
        testCancellation?.Cancel();
        var cancellation = testCancellation = new CancellationTokenSource();
        try
        {
            var outcome = await connection.TestAsync(candidate, cancellation.Token);
            if (!cancellation.IsCancellationRequested)
            {
                TestSucceeded = outcome.Succeeded;
                TestResult = outcome.Message;
            }
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // The page was closed or the draft changed; whatever the abandoned test threw is not a result.
        }
        finally
        {
            if (ReferenceEquals(testCancellation, cancellation))
            {
                testCancellation = null;
            }

            cancellation.Dispose();
            IsBusy = false;
        }
    }

    private async Task SaveAsync()
    {
        ClearResult();
        if (Draft() is not { } next)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await connection.SaveAndConnectAsync(next);
            draftVersion++;
            initializedForUrl = null;
            TokenDraft = string.Empty;
            TokenCleared?.Invoke();
            OnPropertyChanged(nameof(HasSavedToken));
            OnPropertyChanged(nameof(HasProxyProblem));
            NotifyTokenHelpChanged();
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            Error = Loc.T("Conn.0104");
        }
        catch (Exception exception) when (exception is TenantEnrollmentMismatchException or HarnessHub.Contracts.Errors.HarnessHubBusinessException or InvalidOperationException or ArgumentException)
        {
            // Enrollment failed (or the transport settings were refused): nothing was saved and the current connection is unchanged.
            Error = ServerConnection.DescribeEnrollment(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnProxySummaryChanged()
    {
        OnPropertyChanged(nameof(ProxySummaryText));
        OnPropertyChanged(nameof(HasUnsavedProxyChange));
    }

    private bool HasManualTokenDraft => !string.IsNullOrWhiteSpace(tokenDraft) && initializedForUrl is null;

    /// <summary>
    /// Fills the token draft from an explicit trusted launch source (<c>HARNESSHUB_DESKTOP_TOKEN_FILE</c>, bound to its
    /// normalized target URL or default loopback endpoint) or, for ordinary portable runs targeting a local loopback server
    /// without an injected source, lets the user pick an authorized token file. Preserves any manually typed token draft,
    /// reads files off the UI thread, re-verifies the draft version and normalized target URL before backfilling, and never
    /// probes server data directories, auto-enrolls, or overwrites saved tenant credentials.
    /// </summary>
    private async Task InitializeFromTrustedSourceAsync()
    {
        ClearResult();
        if (ServerEndpoint.NormalizeUrl(UrlDraft) is not { } normalizedUrl)
        {
            Error = Loc.T("Conn.0100");
            return;
        }

        var injected = ServerConnectionStore.InspectInjectedTokenSource();
        if (injected.Status == ServerConnectionStore.InjectedTokenSourceStatus.InvalidServerUrl)
        {
            SetInitNotice(false, "Conn.Init.InvalidInjectedUrl");
            return;
        }

        var capturedVersion = draftVersion;
        string? filePath;
        bool fromInjectedSource;
        if (injected.Status == ServerConnectionStore.InjectedTokenSourceStatus.Available)
        {
            if (!string.Equals(normalizedUrl, injected.BoundServerUrl, StringComparison.OrdinalIgnoreCase))
            {
                SetInitNotice(
                    false,
                    ServerEndpoint.IsLoopbackServer(normalizedUrl)
                        ? "Conn.Init.TargetMismatchLocal"
                        : "Conn.Init.TargetMismatchRemote",
                    injected.BoundServerUrl!);
                return;
            }

            if (HasManualTokenDraft)
            {
                SetInitNotice(false, "Conn.Init.ManualDraftPreserved");
                return;
            }

            filePath = injected.TokenFilePath;
            fromInjectedSource = true;
        }
        else
        {
            // No injected launch source (ordinary portable build / Start-Client.ps1).
            if (!ServerEndpoint.IsLoopbackServer(normalizedUrl))
            {
                SetInitNotice(false, "Conn.Init.RemoteManualRequired");
                return;
            }

            if (HasManualTokenDraft)
            {
                SetInitNotice(false, "Conn.Init.ManualDraftPreserved");
                return;
            }

            if (TokenFilePicker is null)
            {
                SetInitNotice(false, "Conn.Init.NoLocalSource");
                return;
            }

            var selectedPath = TokenFilePicker();
            if (draftVersion != capturedVersion
                || !string.Equals(ServerEndpoint.NormalizeUrl(UrlDraft), normalizedUrl, StringComparison.OrdinalIgnoreCase)
                || HasManualTokenDraft)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                SetInitNotice(false, "Conn.Init.PickCancelled");
                return;
            }

            filePath = selectedPath;
            fromInjectedSource = false;
        }

        IsBusy = true;
        ServerConnectionStore.TokenFileReadResult read;
        try
        {
            read = TokenFileReader is { } customReader
                ? await customReader(filePath)
                : await Task.Run(() => ServerConnectionStore.ReadAuthorizedTokenFile(filePath));
        }
        finally
        {
            IsBusy = false;
        }

        if (draftVersion != capturedVersion
            || !string.Equals(ServerEndpoint.NormalizeUrl(UrlDraft), normalizedUrl, StringComparison.OrdinalIgnoreCase)
            || HasManualTokenDraft)
        {
            return;
        }

        switch (read.Status)
        {
            case ServerConnectionStore.TokenFileReadStatus.Ok:
                ApplyInitializedToken(
                    read.Token!,
                    normalizedUrl,
                    fromInjectedSource
                        ? (HasSavedToken ? "Conn.Init.FilledFromSourceExisting" : "Conn.Init.FilledFromSource")
                        : (HasSavedToken ? "Conn.Init.FilledFromFileExisting" : "Conn.Init.FilledFromFile"));
                return;
            case ServerConnectionStore.TokenFileReadStatus.InvalidFormat:
                Error = Loc.T(fromInjectedSource ? "Conn.Init.ConfiguredInvalidFormat" : "Conn.Init.FileInvalid");
                return;
            default:
                Error = Loc.T(fromInjectedSource ? "Conn.Init.ConfiguredMissingOrUnreadable" : "Conn.Init.FileUnreadable");
                return;
        }
    }

    private void ApplyInitializedToken(string token, string normalizedUrl, string noticeKey)
    {
        draftVersion++;
        testCancellation?.Cancel();
        TestResult = null;
        TestSucceeded = false;
        Error = null;
        initializedForUrl = normalizedUrl;
        tokenDraft = token;
        OnPropertyChanged(nameof(TokenDraft));
        TokenFilled?.Invoke(token);
        SetInitNotice(true, noticeKey);
    }

    /// <summary>Asks the view to clear the PasswordBox after a successful save.</summary>
    public event Action? TokenCleared;

    /// <summary>Asks the view to populate the PasswordBox when 初始化 reads an authorized token file.</summary>
    public event Action<string>? TokenFilled;

    /// <summary>Any edit makes an earlier (or still running) 测试连接 result or background token read stale: drop it and abandon.</summary>
    private void DraftChanged()
    {
        draftVersion++;
        testCancellation?.Cancel();
        ClearResult();
    }

    private void ClearResult()
    {
        TestResult = null;
        TestSucceeded = false;
        SetInitNotice(false, null);
        Error = null;
    }

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(ServerConnection.State) or nameof(ServerConnection.StatusText) or nameof(ServerConnection.LastError))
        {
            OnPropertyChanged(nameof(PageStatusText));
            OnPropertyChanged(nameof(PageError));
        }

        if (eventArgs.PropertyName == nameof(ServerConnection.Endpoint))
        {
            OnPropertyChanged(nameof(HasUnsavedProxyChange));
            OnPropertyChanged(nameof(HasSavedToken));
            OnPropertyChanged(nameof(HasProxyProblem));
            NotifyTokenHelpChanged();
            OnPropertyChanged(nameof(TenantName));
            OnPropertyChanged(nameof(TenantIdText));
        }
    }
}
