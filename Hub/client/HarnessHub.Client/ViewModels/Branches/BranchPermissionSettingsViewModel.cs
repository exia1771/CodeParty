using System.ComponentModel;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Branches;

/// <summary>Persisted branch policy and native receipts are separate facts. Menus share this source and command path.</summary>
public sealed partial class BranchPermissionSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly ConversationBranchesViewModel branches;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer;
    private BranchPermissionSettingsView? settings;
    private long? settingsConnectionGeneration;
    private long readSerial;
    private int openMenus;
    private bool isReading;
    private bool isSubmitting;
    private string? readError;
    private string? writeError;
    private string? writeErrorMode;
    private bool writeOutcomeUnknown;
    private string? publishedError;
    private (string Intent, string Key)? attempt;

    public BranchPermissionSettingsViewModel(ServiceGateway gateway, Guid projectId, GroupViewModel group, ConversationBranchesViewModel branches)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        this.branches = branches;
        branches.ViewedBranchChanged += OnBranchChanged;
        branches.SessionStateChanged += OnSessionStateChanged;
        group.PropertyChanged += OnGroupChanged;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => _ = RefreshAsync();
    }

    public Guid? BranchId => branches.IsSupported ? branches.ViewedBranchId : null;
    public BranchPermissionSettingsView? Settings => settings?.BranchId == BranchId && settingsConnectionGeneration == gateway.Generation ? settings : null;
    public bool IsReading => isReading;
    public bool IsSubmitting => isSubmitting;
    /// <summary>Capability limitations apply to both choices; native failures belong only to the affected mode.</summary>
    public string? ProblemFor(string mode)
    {
        var problems = new List<string>();
        if (writeErrorMode == mode && writeError is not null) problems.Add(ErrorText!);
        if (readError is not null) problems.Add("暂时读不到最新权限状态：" + readError);
        else if (!IsReading && DisabledReason is { } disabled) problems.Add(disabled);
        if (UsesReceiverPermissions)
            problems.AddRange(ReceiverProblems(mode));
        else if (Settings is { } current)
        {
            // Normal pending/deferred/next-session application is not a failure.
            problems.AddRange(current.Members.Where(member => member.State == BranchPermissionStates.Unavailable
                || member.ReasonCode == "receiver_offline"
                || member.ReasonCode == "live_permissions_unsupported"
                || current.DefaultPermissionMode == mode && member.State == BranchPermissionStates.Failed)
                .Select(member => member.AgentName + "：" + ProblemReason(member.ReasonCode)));
        }
        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    private static string ProblemReason(string? code) => code switch
    {
        "no_connector" => "未选择接入端",
        "receiver_offline" => "接入端离线",
        "capability_unreported" => "接入端尚未报告权限能力",
        "session_permissions_unsupported" => "接入端不支持会话权限",
        "live_permissions_unsupported" => "接入端不支持原位切换权限，下次开启生效",
        "unsupported" => "接入端不支持原位切换权限",
        "session_not_ready" => "会话尚未就绪",
        "session_closed" => "会话已关闭，下次开启生效",
        "session_not_opened" => "会话尚未开启，下次开启生效",
        "permission_unconfirmed" or "native_unconfirmed" or "unconfirmed" => "接入端尚未确认权限",
        "native_rejected" => "接入端拒绝应用权限",
        "busy" => "接入端正忙",
        "state_conflict" => "会话状态已变化",
        _ => "暂时无法应用权限"
    };
    internal bool IsPolling => timer.IsEnabled;
    public string? Error => writeError ?? readError;
    public string? ReadError => readError;
    public string? ErrorText => writeError is not null ? (writeOutcomeUnknown ? "上次保存结果未确认：" : "上次保存失败：") + writeError
        : readError is null ? null : "暂时读不到最新权限状态：" + readError;
    public bool CanEdit => group.CanManageConversation && !isSubmitting && !lifetime.IsCancellationRequested
        && (gateway.SupportsBranchPermissionSettings && Settings is not null
            || UsesReceiverPermissions && ReceiverSnapshotReady && ReceiverTargets().Any(target => target.Problem is null));
    public string? DisabledReason => !group.CanManageConversation ? "没有管理此会话的权限"
        : !gateway.HasPermissionMetadata ? "尚未读取到服务权限能力，请检查服务连接"
        : UsesReceiverPermissions ? !ReceiverSnapshotReady ? "还没读取到会话权限状态"
            : ReceiverTargets().Any(target => target.Problem is null) ? null : "当前没有可切换权限的好友，具体原因见下方"
        : !gateway.SupportsBranchPermissionSettings ? "当前服务不支持权限切换，请升级服务"
        : Settings is null ? "还没读取到会话权限设置" : null;

    public void OpenMenu()
    {
        openMenus++;
        timer.Start();
        _ = RefreshAsync();
    }

    public void CloseMenu()
    {
        openMenus = Math.Max(0, openMenus - 1);
        if (openMenus == 0) timer.Stop();
    }

    private void OnBranchChanged()
    {
        readSerial++;
        settings = null;
        ResetReceiverSelection();
        attempt = null;
        readError = writeError = null;
        writeErrorMode = null;
        writeOutcomeUnknown = false;
        ClearWriteNotice();
        isReading = false;
        Changed();
        _ = RefreshAsync();
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(GroupViewModel.CanManageConversation)) Changed();
    }

    public async Task RefreshAsync()
    {
        if (BranchId is not { } branch || lifetime.IsCancellationRequested || isReading || isSubmitting) return;
        if (UsesReceiverPermissions)
        {
            await RefreshReceiverPermissionsAsync(branch);
            return;
        }
        if (!gateway.SupportsBranchPermissionSettings)
        {
            settings = null;
            readError = DisabledReason;
            Changed();
            return;
        }
        var serial = ++readSerial;
        var generation = gateway.Generation;
        isReading = true;
        Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.GetBranchPermissionSettingsAsync(projectId, branch, lifetime.Token));
            if (serial != readSerial || BranchId != branch || gateway.Generation != generation || lifetime.IsCancellationRequested) return;
            if (result.BranchId != branch) throw new InvalidOperationException("权限设置属于另一个会话分支");
            if (settings is null || settingsConnectionGeneration != generation || settings.BranchId != branch || result.Version >= settings.Version)
            {
                settings = result;
                settingsConnectionGeneration = generation;
            }
            // Reading the current policy is not an acknowledgement of this client's last command.
            readError = null;
        }
        catch (Exception exception)
        {
            if (serial == readSerial && BranchId == branch && gateway.Generation == generation && !lifetime.IsCancellationRequested)
            {
                if (exception is NotSupportedException) settings = null;
                readError = exception is NotSupportedException ? "当前服务不支持会话权限设置" : UiError.From(exception).Message;
            }
        }
        finally
        {
            if (serial == readSerial)
            {
                isReading = false;
                Changed();
            }
        }
    }

    /// <summary>Each rendered choice captures its branch, policy revision and one request key; failures never silently retry.</summary>
    public async Task SelectAsync(Guid branch, long expectedVersion, Guid? membership, string? mode, string idempotencyKey)
    {
        if (lifetime.IsCancellationRequested) return;
        if (isSubmitting) return;
        if (BranchId != branch) { WriteError("当前会话已变化，请重新打开权限菜单。", membership, permissionMode: mode); return; }
        if (!CanEdit) { WriteError(DisabledReason ?? "权限设置正在保存", membership, permissionMode: mode); return; }
        if (mode is not null && mode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess)) return;
        if (membership is null && mode is null) return;
        var generation = gateway.Generation;
        var intent = $"{branch:N}:{expectedVersion}:{membership?.ToString("N") ?? "default"}:{mode ?? "follow"}";
        // An unknown-outcome retry keeps its original key/revision. Other old choices must be reopened.
        if (Settings?.Version != expectedVersion && attempt?.Intent != intent)
        {
            WriteError("权限设置已变化，请重新打开菜单。", membership, permissionMode: mode);
            return;
        }
        if (attempt is not { } prior || prior.Intent != intent) attempt = (intent, idempotencyKey);
        var requestKey = attempt.Value.Key;
        readSerial++;
        isReading = false;
        isSubmitting = true;
        readError = writeError = null;
        writeErrorMode = null;
        writeOutcomeUnknown = false;
        ClearWriteNotice();
        Changed();
        try
        {
            var result = membership is { } member
                ? await gateway.AdminAsync(admin => admin.SetBranchMemberPermissionOverrideAsync(projectId,
                    new SetBranchMemberPermissionOverrideCommand { BranchId = branch, MembershipId = member, PermissionMode = mode, ExpectedVersion = expectedVersion },
                    new CommandOptions { IdempotencyKey = requestKey }, lifetime.Token))
                : await gateway.AdminAsync(admin => admin.SetBranchPermissionDefaultAsync(projectId,
                    new SetBranchPermissionDefaultCommand { BranchId = branch, PermissionMode = mode!, ExpectedVersion = expectedVersion, ResetMemberOverrides = true },
                    new CommandOptions { IdempotencyKey = requestKey }, lifetime.Token));
            if (BranchId != branch || gateway.Generation != generation || lifetime.IsCancellationRequested) return;
            if (result.Data.BranchId != branch) throw new InvalidOperationException("权限设置属于另一个会话分支");
            if (settings is null || settingsConnectionGeneration != generation || settings.BranchId != branch || result.Data.Version >= settings.Version)
            {
                settings = result.Data;
                settingsConnectionGeneration = generation;
            }
            attempt = null;
        }
        catch (Exception exception)
        {
            // Desktop transport failures are also business-exception subclasses. They do not tell us whether the server committed.
            var knownFailure = exception is NotSupportedException || exception is HarnessHubBusinessException
                { Code: not (BusinessErrorCodes.ServiceUnreachable or BusinessErrorCodes.UnsupportedContractVersion) };
            if (knownFailure) attempt = null;
            if (BranchId == branch && gateway.Generation == generation && !lifetime.IsCancellationRequested)
                WriteError(UiError.From(exception).Message, membership, outcomeUnknown: !knownFailure, permissionMode: mode);
        }
        finally
        {
            isSubmitting = false;
            Changed();
        }
        // Refresh receipts after a request, without turning a refresh failure into a failed save or retrying the request.
        if (BranchId == branch && gateway.Generation == generation && !lifetime.IsCancellationRequested)
        {
            await RefreshAsync();
            try { await branches.RefreshSessionsAsync(); } catch (Exception) { }
        }
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Settings));
    }

    private void ClearWriteNotice()
    {
        if (group.BranchNotice == publishedError) group.BranchNotice = null;
        publishedError = null;
    }

    private void WriteError(string message, Guid? membership, bool outcomeUnknown = false, string? permissionMode = null)
    {
        writeError = message;
        writeErrorMode = permissionMode ?? Settings?.DefaultPermissionMode;
        writeOutcomeUnknown = outcomeUnknown;
        var name = membership is { } member ? Settings?.Members.FirstOrDefault(item => item.MembershipId == member)?.AgentName : null;
        var outcome = outcomeUnknown ? "的上次保存结果未确认：" : "保存失败：";
        publishedError = (name is null ? "会话共同权限" : name + " 的权限") + outcome + message;
        group.BranchNotice = publishedError;
        Changed();
    }

    public void Dispose()
    {
        branches.ViewedBranchChanged -= OnBranchChanged;
        branches.SessionStateChanged -= OnSessionStateChanged;
        group.PropertyChanged -= OnGroupChanged;
        timer.Stop();
        lifetime.Cancel();
        readSerial++;
    }
}
