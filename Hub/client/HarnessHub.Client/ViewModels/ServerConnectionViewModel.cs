using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Mvvm;
using HarnessHub.Remote;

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
    private DesktopProxyMode? proxyModeDraft;
    private string proxyAddressDraft = string.Empty;
    private bool isBusy;
    private string? testResult;
    private bool testSucceeded;
    private string? error;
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
    }

    public ServerConnection Connection => connection;

    public ICommand TestCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ReconnectCommand { get; }

    public string UrlDraft
    {
        get => urlDraft;
        set
        {
            if (SetProperty(ref urlDraft, value))
            {
                OnPropertyChanged(nameof(ShowProxyBypassNote));
                OnPropertyChanged(nameof(ProxyTargetText));
                DraftChanged();
            }
        }
    }

    /// <summary>Set by the PasswordBox; empty means "keep the saved token".</summary>
    public string TokenDraft
    {
        get => tokenDraft;
        set
        {
            if (SetProperty(ref tokenDraft, value ?? string.Empty))
            {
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
        DesktopProxyMode.Direct => "直连",
        DesktopProxyMode.Http => ProxyAddressDraft.Trim() is { Length: > 0 } address ? $"HTTP 代理 · {address}" : "HTTP 代理（未填写地址）",
        _ => "未选择（保存的代理设置无法识别）"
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

    public string TokenHint => HasSavedToken
        ? "本机已注册租户，租户令牌加密保存在本机。留空表示继续使用它；粘贴另一枚本机租户令牌会替换。只改连接方式不会更换租户。"
        : "第一次连接请粘贴服务的初始化令牌（服务数据目录里的 desktop-access-token）：保存时会为本机注册一个独立租户，之后只用本机的租户令牌。";

    /// <summary>This computer's persistent identity; shown so the user can tell computers apart on the service.</summary>
    public string ClientIdText => connection.ClientId.ToString("D");

    public string TenantText => connection.TenantId is { } tenant
        ? connection.Endpoint?.TenantName is { Length: > 0 } name ? $"{name}（{tenant:D}）" : tenant.ToString("D")
        : "尚未注册";

    public string TenantNote => "每台电脑是独立租户：好友、群和聊天记录都只属于本机的租户。换一台电脑会注册新的租户，暂不支持同步或切换到其他电脑的租户。";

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
        private set => SetProperty(ref error, value);
    }

    /// <summary>Called when the page opens: shows the saved address and connection method again (unsaved edits are dropped).</summary>
    public void Open()
    {
        if (IsBusy)
        {
            return;
        }

        UrlDraft = connection.Endpoint?.ServerUrl ?? ServerEndpoint.DefaultServerUrl;
        var (mode, address) = SavedProxy(connection.Endpoint);
        ProxyModeDraft = mode;
        ProxyAddressDraft = address;
        ClearResult();
        ShowProxyProblem();
        OnPropertyChanged(nameof(HasSavedToken));
        OnPropertyChanged(nameof(HasProxyProblem));
        OnPropertyChanged(nameof(TokenHint));
    }

    /// <summary>The page closed: a running test is abandoned quietly (a cancel is not a service failure).</summary>
    public void Close() => testCancellation?.Cancel();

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
            Error = "地址不可用：本机服务用 http://127.0.0.1:端口，其他机器用 https://主机名[:端口]，不要带路径、账号或参数。";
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
                Error = "代理地址不可用：请写成 http://主机:端口（端口必填，例如 http://127.0.0.1:7890），不要带账号密码、路径或参数。";
                return null;
            default:
                Error = "请选择连接方式：直连或 HTTP 代理。";
                return null;
        }

        var token = TokenDraft.Trim();
        if (token.Length == 0)
        {
            token = connection.Endpoint?.AccessToken ?? string.Empty;
        }

        if (token.Length == 0)
        {
            Error = "请填写令牌：第一次用服务初始化令牌，之后是本机的租户令牌。";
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
            TokenDraft = string.Empty;
            TokenCleared?.Invoke();
            OnPropertyChanged(nameof(HasSavedToken));
            OnPropertyChanged(nameof(HasProxyProblem));
            OnPropertyChanged(nameof(TokenHint));
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            Error = "无法保存连接设置：客户端设置目录不可写。";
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

    /// <summary>Asks the view to clear the PasswordBox after a successful save.</summary>
    public event Action? TokenCleared;

    /// <summary>Any edit makes an earlier (or still running) 测试连接 result stale: drop it and abandon the test.</summary>
    private void DraftChanged()
    {
        testCancellation?.Cancel();
        ClearResult();
    }

    private void ClearResult()
    {
        TestResult = null;
        TestSucceeded = false;
        Error = null;
    }

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(ServerConnection.Endpoint))
        {
            OnPropertyChanged(nameof(HasUnsavedProxyChange));
            OnPropertyChanged(nameof(HasSavedToken));
            OnPropertyChanged(nameof(HasProxyProblem));
            OnPropertyChanged(nameof(TokenHint));
            OnPropertyChanged(nameof(TenantText));
        }
    }
}
