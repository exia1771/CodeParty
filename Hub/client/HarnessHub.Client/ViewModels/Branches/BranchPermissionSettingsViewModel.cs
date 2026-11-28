using System.ComponentModel;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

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
        if (readError is not null) problems.Add(Loc.T("Settings.0219") + readError);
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
        "no_connector" => Loc.T("Settings.0210"),
        "receiver_offline" => Loc.T("Settings.0220"),
        "capability_unreported" => Loc.T("Settings.0211"),
        "session_permissions_unsupported" => Loc.T("Settings.0221"),
        "live_permissions_unsupported" => Loc.T("Settings.0222"),
        "unsupported" => Loc.T("Settings.0213"),
        "session_not_ready" => Loc.T("Settings.0223"),
        "session_closed" => Loc.T("Settings.0224"),
        "session_not_opened" => Loc.T("Settings.0225"),
        "permission_unconfirmed" or "native_unconfirmed" or "unconfirmed" => Loc.T("Settings.0226"),
        "native_rejected" => Loc.T("Settings.0227"),
        "busy" => Loc.T("Branch.0065"),
        "state_conflict" => Loc.T("Settings.0228"),
        _ => Loc.T("Settings.0229")
    };
    internal bool IsPolling => timer.IsEnabled;
    public string? Error => writeError ?? readError;
    public string? ReadError => readError;
    public string? ErrorText => writeError is not null ? (writeOutcomeUnknown ? Loc.T("Settings.0230") : Loc.T("Settings.0231")) + writeError
        : readError is null ? null : Loc.T("Settings.0219") + readError;
    public bool CanEdit => group.CanManageConversation && !isSubmitting && !lifetime.IsCancellationRequested
        && (gateway.SupportsBranchPermissionSettings && Settings is not null
            || UsesReceiverPermissions && ReceiverSnapshotReady && ReceiverTargets().Any(target => target.Problem is null));
    public string? DisabledReason => !group.CanManageConversation ? Loc.T("Settings.0216")
        : !gateway.HasPermissionMetadata ? Loc.T("Settings.0232")
        : UsesReceiverPermissions ? !ReceiverSnapshotReady ? Loc.T("Settings.0233")
            : ReceiverTargets().Any(target => target.Problem is null) ? null : Loc.T("Settings.0234")
        : !gateway.SupportsBranchPermissionSettings ? Loc.T("Settings.0235")
        : Settings is null ? Loc.T("Settings.0236") : null;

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
            if (result.BranchId != branch) throw new InvalidOperationException(Loc.T("Settings.0237"));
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
                readError = exception is NotSupportedException ? Loc.T("Settings.0238") : UiError.From(exception).Message;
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
        if (BranchId != branch) { WriteError(Loc.T("Settings.0239"), membership, permissionMode: mode); return; }
        if (!CanEdit) { WriteError(DisabledReason ?? Loc.T("Settings.0215"), membership, permissionMode: mode); return; }
        if (mode is not null && mode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess)) return;
        if (membership is null && mode is null) return;
        var generation = gateway.Generation;
        var intent = $"{branch:N}:{expectedVersion}:{membership?.ToString("N") ?? "default"}:{mode ?? "follow"}";
        // An unknown-outcome retry keeps its original key/revision. Other old choices must be reopened.
        if (Settings?.Version != expectedVersion && attempt?.Intent != intent)
        {
            WriteError(Loc.T("Settings.0240"), membership, permissionMode: mode);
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
            if (result.Data.BranchId != branch) throw new InvalidOperationException(Loc.T("Settings.0237"));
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
        var outcome = outcomeUnknown ? Loc.T("Settings.0241") : Loc.T("Settings.0242");
        publishedError = (name is null ? Loc.T("Settings.0243") : name + Loc.T("Settings.0244")) + outcome + message;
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
