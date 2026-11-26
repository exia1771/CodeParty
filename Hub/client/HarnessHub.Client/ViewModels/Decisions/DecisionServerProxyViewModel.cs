using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>
/// 全部设置 → 代理 → 服务端（Hub 出站）: the tenant's outbound proxy for Decision requests, stored on the Hub and edited
/// over the admin RPC. It is unrelated to this computer's client proxy: 127.0.0.1 here means the server machine. The
/// service never falls back to direct when the proxy fails and never reads its process environment.
/// </summary>
public sealed class DecisionServerProxyViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private DecisionServerProxyView? saved;
    private string mode = "direct";
    private string addressDraft = string.Empty;
    private bool opened, loading, busy;
    private long epoch;
    private string? error, notice;
    private string saveKey = NewKey();

    public DecisionServerProxyViewModel(ServiceGateway gateway)
    {
        this.gateway = gateway;
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
    }

    public ICommand SaveCommand { get; }
    public bool IsSupported => gateway.SupportsDecisionApi;
    public bool IsUnsupported => !IsSupported;
    public string UnsupportedText => "当前 Hub 服务版本不支持服务端代理设置，请把服务升级到与客户端相同的版本。客户端代理不受影响。";
    public bool IsLoaded => saved is not null;
    public bool IsLoading => loading && saved is null;
    public bool CanSave => IsSupported && saved is not null && !busy && !loading && IsDirty;
    public string SaveText => busy ? "保存中…" : "保存服务端代理";

    public bool IsDirect
    {
        get => mode == "direct";
        set
        {
            if (value && mode != "direct")
            {
                mode = "direct";
                Edited();
            }
        }
    }

    public bool IsHttp
    {
        get => mode == "http";
        set
        {
            if (value && mode != "http")
            {
                mode = "http";
                Edited();
            }
        }
    }

    public string AddressDraft
    {
        get => addressDraft;
        set
        {
            if (SetProperty(ref addressDraft, value ?? string.Empty)) Edited();
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public string? Notice
    {
        get => notice;
        private set => SetProperty(ref notice, value);
    }

    private bool IsDirty => saved is not null && (saved.Mode != mode || (mode == "http" && !string.Equals(saved.Address ?? "", addressDraft.Trim(), StringComparison.OrdinalIgnoreCase)));

    public async Task OpenAsync()
    {
        opened = true;
        Changed();
        if (!IsSupported) return;
        var owner = ++epoch;
        loading = true;
        Changed();
        try
        {
            var value = await gateway.AdminAsync(admin => admin.GetDecisionServerProxyAsync());
            if (owner != epoch) return;
            Load(value);
            Error = null;
        }
        catch (Exception exception)
        {
            if (owner == epoch) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (owner == epoch)
            {
                loading = false;
                Changed();
            }
        }
    }

    public void Close()
    {
        opened = false;
        epoch++;
        loading = false;
        Changed();
    }

    /// <summary>Re-reads on window activation or reconnect without clobbering an unsaved draft.</summary>
    public Task RefreshIfCleanAsync() =>
        opened && IsSupported && !loading && !busy && !IsDirty ? OpenAsync() : Task.CompletedTask;

    public void OnConnectionChanged()
    {
        Changed();
        if (opened && IsSupported && !loading && !busy && !IsDirty) _ = OpenAsync();
    }

    public void Reset()
    {
        epoch++;
        loading = false;
        busy = false;
        saved = null;
        mode = "direct";
        addressDraft = string.Empty;
        Error = null;
        Notice = null;
        OnPropertyChanged(nameof(IsDirect));
        OnPropertyChanged(nameof(IsHttp));
        OnPropertyChanged(nameof(AddressDraft));
        Changed();
    }

    private void Load(DecisionServerProxyView value)
    {
        saved = value;
        mode = value.Mode == "http" ? "http" : "direct";
        addressDraft = value.Address ?? string.Empty;
        Notice = null;
        OnPropertyChanged(nameof(IsDirect));
        OnPropertyChanged(nameof(IsHttp));
        OnPropertyChanged(nameof(AddressDraft));
        Changed();
    }

    private async Task SaveAsync()
    {
        if (saved is null) return;
        Error = null;
        Notice = null;
        string? address = null;
        if (mode == "http")
        {
            if (!DesktopProxyOptions.TryNormalizeAddress(addressDraft, out address))
            {
                Error = "代理地址不可用：请写成 http://主机:端口（端口必填），不要带账号密码、路径或参数。注意这是 Hub 服务所在机器能访问的地址。";
                return;
            }
        }

        busy = true;
        Changed();
        try
        {
            var command = new SetDecisionServerProxyCommand { ExpectedVersion = saved.Version, Mode = mode, Address = address };
            var key = saveKey;
            var result = await gateway.AdminAsync(admin => admin.SetDecisionServerProxyAsync(command, new CommandOptions { IdempotencyKey = key }));
            Load(result.Data);
            Notice = "已保存。之后的 Decision 请求使用新设置；正在进行的请求按原设置完成。";
            saveKey = NewKey();
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict ? "服务端代理刚刚被修改过（可能在另一台电脑或窗口）。你的输入还在，请重新打开本页确认后再保存。" : failure.Message;
            if (!failure.Retryable) saveKey = NewKey();
        }
        finally
        {
            busy = false;
            Changed();
        }
    }

    private void Edited()
    {
        OnPropertyChanged(nameof(IsDirect));
        OnPropertyChanged(nameof(IsHttp));
        Notice = null;
        saveKey = NewKey();
        Changed();
    }

    private void Changed()
    {
        foreach (var name in new[] { nameof(IsSupported), nameof(IsUnsupported), nameof(IsLoaded), nameof(IsLoading), nameof(CanSave), nameof(SaveText) })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private static string NewKey() => "decision-server-proxy-" + Guid.NewGuid().ToString("N");
}
