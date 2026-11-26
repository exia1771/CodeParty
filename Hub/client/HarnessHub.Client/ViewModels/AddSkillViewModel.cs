using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// "添加 Skill": queues a request for one receiver to add a local SKILL.md. The Hub does not read or
/// write receiver files; the window stays open and shows only the stages a real receipt supports.
/// </summary>
public sealed class AddSkillViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid teamId;
    private readonly Action<ReceiverSkillRequestView> submitted;
    private SkillTarget? selectedTarget;
    private string skillPath = "", displayName = "", description = "";
    private string? error, attempt, key = Guid.NewGuid().ToString("N");
    private bool loading, busy;
    private ReceiverSkillRequestView? receipt;
    public AddSkillViewModel(ServiceGateway gateway, Guid teamId, Action<ReceiverSkillRequestView> submitted)
    {
        this.gateway = gateway; this.teamId = teamId; this.submitted = submitted;
        SubmitCommand = new RelayCommand(() => _ = SubmitAsync(), () => CanSubmit);
        RetryCommand = new RelayCommand(() => _ = SubmitAsync(), () => CanRetry);
        ReloadTargetsCommand = new RelayCommand(() => _ = LoadAsync(), () => !loading && !busy);
        RefreshReceiptCommand = new RelayCommand(() => _ = RefreshReceiptAsync(), () => CanRefreshReceipt);
    }
    public Guid TeamId => teamId;
    public string Title => "添加 Skill";
    public ObservableCollection<SkillTarget> Targets { get; } = [];
    public SkillTarget? SelectedTarget
    {
        get => selectedTarget;
        set
        {
            if (SetProperty(ref selectedTarget, value))
            {
                OnPropertyChanged(nameof(TargetWarning));
                OnPropertyChanged(nameof(ShowTargetWarning));
                Changed();
            }
        }
    }
    public string SkillPath { get => skillPath; set { if (SetProperty(ref skillPath, value)) Changed(); } }
    public string DisplayName { get => displayName; set { if (SetProperty(ref displayName, value)) Changed(); } }
    public string Description { get => description; set { if (SetProperty(ref description, value)) Changed(); } }
    public string PathExample => "例如：D:\\Skills\\review\\SKILL.md 或 /home/me/skills/review/SKILL.md";
    public bool IsLoadingTargets => loading;
    public bool IsBusy => busy;
    public bool HasTargets => Targets.Count > 0;
    public bool IsTargetListEmpty => !loading && !Targets.Any(item => item.IsSelectable);
    public bool CanSubmit => !busy && SelectedTarget is { IsSelectable: true } && !string.IsNullOrWhiteSpace(SkillPath);
    public bool CanRetry => !busy && Error is not null;
    public bool CanRefreshReceipt => !busy && receipt is not null;
    public string RefreshReceiptText => busy ? "刷新中…" : "刷新回执";
    public string SubmitText => busy ? "正在发送…" : receipt is not null ? "再次发送" : "发送到接收端";
    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(CanRetry));
                OnPropertyChanged(nameof(ShowRetry));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool HasError => Error is not null;
    public bool ShowRetry => Error is not null && !busy;
    public string TargetWarning => SelectedTarget switch
    {
        null => "",
        { HasActiveConnector: false } => "这个接收端的连接已失效，不能发送。请先让好友重新接入。",
        { SupportsSkillRequests: false } => "这个接收端还没有 Skill 请求消费端，不能实际添加 Skill；请换用已支持该通道的接收端。",
        { IsOnline: false } => "接收端当前离线：保存后要等接收端上线才会同步。",
        _ => "接收端在线且支持 Skill 请求；请求会先进入 Hub 队列，接收端确认后才算保存。"
    };
    public bool ShowTargetWarning => !string.IsNullOrEmpty(TargetWarning);
    public bool HasReceipt => receipt is not null;
    public bool IsPending => receipt?.Status == ReceiverSkillRequestStatuses.Pending;
    public bool IsSaved => receipt?.Status == ReceiverSkillRequestStatuses.Saved;
    public bool IsFailed => receipt?.Status == ReceiverSkillRequestStatuses.Failed;
    public bool IsUnsupported => receipt?.Status == ReceiverSkillRequestStatuses.Unsupported;
    public string StatusText => receipt is { } value ? value.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => "已发送，等待接收端同步",
        ReceiverSkillRequestStatuses.Saved => "接收端已保存，等待出现在目录",
        ReceiverSkillRequestStatuses.Failed => "同步失败",
        ReceiverSkillRequestStatuses.Unsupported => "接收端不支持",
        _ => "接收端报告了未知状态"
    } : "";
    public string StatusDetail => receipt is { } value ? value.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => "Hub 已记录请求，但还没有接收端回执。现在还不能说 Skill 已导入。",
        ReceiverSkillRequestStatuses.Saved => "接收端报告已保存文件；是否出现在扩展目录仍要等接收端自己的目录同步。",
        ReceiverSkillRequestStatuses.Failed => string.IsNullOrWhiteSpace(value.Error) ? "接收端报告保存失败。" : $"接收端报告：{value.Error}",
        ReceiverSkillRequestStatuses.Unsupported => string.IsNullOrWhiteSpace(value.Error) ? "接收端不支持在这个位置添加 Skill。" : $"接收端说明：{value.Error}",
        _ => $"接收端报告了未知状态：{value.Status}"
    } : "";
    public string StageSentText => receipt is null ? "○ 已发送" : "✓ 已发送 — 请求已写入 Hub";
    public string StageSavedText => receipt switch
    {
        null => "○ 接收端已保存",
        { Status: ReceiverSkillRequestStatuses.Saved } => "✓ 接收端已保存",
        { Status: ReceiverSkillRequestStatuses.Failed } => "✕ 接收端未保存",
        { Status: ReceiverSkillRequestStatuses.Unsupported } => "✕ 接收端不支持",
        _ => "○ 接收端已保存（等待接收端同步）"
    };
    public string StageCatalogText => receipt is { Status: ReceiverSkillRequestStatuses.Saved }
        ? "○ 已出现在目录（等待接收端目录同步）"
        : "○ 已出现在目录（需接收端确认）";
    public string ReceiptPath => receipt?.Path ?? "";
    public bool ShowsResendHint => receipt is not null && attempt != Signature();
    public ICommand SubmitCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand ReloadTargetsCommand { get; }
    public ICommand RefreshReceiptCommand { get; }
    public async Task LoadAsync()
    {
        if (loading) return;
        var previous = SelectedTarget?.ConnectorId;
        loading = true; Changed();
        try
        {
            var connectors = (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId))).Connectors;
            var values = new List<SkillTarget>();
            foreach (var connector in connectors)
            {
                var active = connector.RevokedAt is null;
                var online = false;
                var supports = false;
                if (active)
                {
                    try
                    {
                        var view = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connector.ConnectorId));
                        online = view.Online;
                        supports = view.SkillRequestsSupported;
                    }
                    catch (Exception) { online = false; supports = false; }
                }
                values.Add(new SkillTarget(connector.ConnectorId, connector.AgentName ?? "好友",
                    connector.HarnessName ?? connector.EntryType, online, active, supports));
            }
            Targets.Clear();
            foreach (var value in values.OrderByDescending(item => item.IsOnline).ThenBy(item => item.Display, StringComparer.CurrentCulture))
                Targets.Add(value);
            SelectedTarget = Targets.FirstOrDefault(item => item.ConnectorId == previous)
                ?? Targets.FirstOrDefault(item => item.IsSelectable);
            Error = Targets.Any(item => item.IsSelectable) ? null : "没有可用的接收端。先让好友接入 Harness，再来添加 Skill。";
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally
        {
            loading = false;
            OnPropertyChanged(nameof(IsLoadingTargets));
            OnPropertyChanged(nameof(HasTargets));
            OnPropertyChanged(nameof(IsTargetListEmpty));
            Changed();
        }
    }
    public async Task SubmitAsync()
    {
        if (!CanSubmit || SelectedTarget is not { } target) return;
        var path = SkillPath.Trim();
        if (Validate(path) is { } localError) { Error = localError; return; }
        var signature = Signature();
        // A failed/unsupported request is terminal: "再次发送" must create a new request rather
        // than replay the old Add key. Pending/saved retries keep the same key.
        var terminal = receipt is { Status: ReceiverSkillRequestStatuses.Failed or ReceiverSkillRequestStatuses.Unsupported };
        if (attempt != signature || terminal)
        {
            attempt = signature;
            key = Guid.NewGuid().ToString("N");
            receipt = null;
        }
        var command = new AddReceiverSkillCommand
        {
            Path = path,
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
            Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim()
        };
        busy = true; Error = null; Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.AddReceiverSkillAsync(target.ConnectorId, command,
                new CommandOptions { IdempotencyKey = $"receiver-skill-{key}" }));
            var value = result.Data;
            receipt = value;
            submitted(value);
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { busy = false; Changed(); }
    }
    /// <summary>Reads the Hub row again so a later receiver report can advance stages without polling.</summary>
    private async Task RefreshReceiptAsync()
    {
        if (receipt is not { } current || busy) return;
        busy = true; Error = null; Changed();
        try
        {
            var view = await gateway.AdminAsync(admin => admin.GetReceiverSkillRequestsAsync(current.ConnectorId));
            var latest = view.Requests.FirstOrDefault(item => item.RequestId == current.RequestId);
            if (latest is null) Error = "Hub 里找不到这条请求了，请确认后再发送一次。";
            else
            {
                receipt = latest;
                submitted(latest);
            }
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { busy = false; Changed(); }
    }
    private string? Validate(string path)
    {
        if (path.Length == 0) return "请填写接收端机器上的 SKILL.md 绝对路径。";
        if (path.Length > 4096) return "路径最多 4096 个字符。";
        if (path.Any(char.IsControl)) return "路径不能包含换行或控制字符。";
        var absolute = path.StartsWith('/') || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            (path.Length >= 4 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
        if (!absolute) return "请填写接收端机器上的绝对路径（例如 D:\\Skills\\review\\SKILL.md）。";
        var separator = path.LastIndexOfAny(['/', '\\']);
        var fileName = separator >= 0 ? path[(separator + 1)..] : path;
        if (!string.Equals(fileName, "SKILL.md", StringComparison.OrdinalIgnoreCase)) return "路径必须以 SKILL.md 结尾。";
        if (DisplayName.Length > 200) return "名字最多 200 个字。";
        if (Description.Length > 1000) return "说明最多 1000 个字。";
        return null;
    }
    private string Signature() => JsonSerializer.Serialize(new
    {
        connector = SelectedTarget?.ConnectorId,
        path = SkillPath.Trim(),
        displayName = DisplayName.Trim(),
        description = Description.Trim()
    });
    private void Changed()
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(IsLoadingTargets));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(IsTargetListEmpty));
        OnPropertyChanged(nameof(SubmitText));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(ShowRetry));
        OnPropertyChanged(nameof(CanRefreshReceipt));
        OnPropertyChanged(nameof(RefreshReceiptText));
        OnPropertyChanged(nameof(HasReceipt));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsSaved));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsUnsupported));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StageSentText));
        OnPropertyChanged(nameof(StageSavedText));
        OnPropertyChanged(nameof(StageCatalogText));
        OnPropertyChanged(nameof(ReceiptPath));
        OnPropertyChanged(nameof(ShowsResendHint));
        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>One receiver offered as a Skill target; offline is selectable but warned, revoked is disabled.</summary>
public sealed class SkillTarget(Guid connectorId, string friendName, string harnessName, bool isOnline, bool hasActiveConnector, bool supportsSkillRequests)
{
    public Guid ConnectorId => connectorId;
    public string Display => $"{friendName} · {harnessName}";
    public string OnlineText => !hasActiveConnector ? "连接已失效"
        : !supportsSkillRequests ? (isOnline ? "在线 · 不支持 Skill 请求" : "离线 · 不支持 Skill 请求")
        : isOnline ? "在线 · 支持 Skill 请求" : "离线 · 支持 Skill 请求";
    public bool IsOnline => isOnline;
    public bool HasActiveConnector => hasActiveConnector;
    public bool SupportsSkillRequests => supportsSkillRequests;
    public bool IsSelectable => hasActiveConnector && supportsSkillRequests;
    public string AccessibleName => $"{Display}，{OnlineText}";
}
