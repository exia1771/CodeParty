using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

public sealed class ConversationReceiverPickerViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Guid membershipId;
    private readonly Guid? branchId;
    private readonly Func<bool> scopeIsCurrent;
    private readonly bool receiversLocked;
    private readonly bool isDirect;
    private readonly Action? onApplied;
    private readonly bool requireWorkspaceConfirmation;
    private Guid? defaultConnectorId;
    private readonly long connectionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private ConversationReceiverView? view;
    private IReadOnlyList<Choice> choices = [];
    private Choice? selected;
    private string? feedback;
    private string? error;
    private string? selectedWorkspacePath;
    private string? initialResolvedWorkspacePath;
    private bool usingDefaultWorkspace;
    private bool workspaceSelectionRequired;
    private string? workspaceStatusText;
    private string? workspaceError;
    private bool isVerifyingWorkspace;
    private bool workspaceVerifyFailed;
    private bool hasConfirmedDirectoryInput;
    private bool updatingChoices;
    private int verifySerial;
    private bool isBusy;
    private bool isSaving;
    private bool disposed;
    private (SetConversationReceiverCommand Command, string Key)? attempt;

    internal ConversationReceiverPickerViewModel(ServiceGateway gateway, Guid projectId, Guid membershipId,
        Guid? branchId, string conversationMember, Func<bool> scopeIsCurrent, bool receiversLocked = false,
        bool isDirect = false, Action? onApplied = null, bool requireWorkspaceConfirmation = false,
        Guid? defaultConnectorId = null)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.membershipId = membershipId;
        this.branchId = branchId;
        this.scopeIsCurrent = scopeIsCurrent;
        this.receiversLocked = receiversLocked;
        this.isDirect = isDirect;
        this.onApplied = onApplied;
        this.requireWorkspaceConfirmation = requireWorkspaceConfirmation;
        this.defaultConnectorId = defaultConnectorId;
        connectionGeneration = gateway.Generation;
        ConversationMember = conversationMember;
        ReloadCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsBusy && IsCurrent);
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
        UseDefaultReceiverCommand = new RelayCommand(UseDefaultReceiver, () => CanUseDefaultReceiver);
        ChooseDirectoryCommand = new RelayCommand(() => PickDirectoryRequested?.Invoke(this),
            () => gateway.SupportsConversationReceiverWorkspaces && CanEdit && Selected is { Automatic: false } && SelectedConnectorOption is not null);
        UseDefaultWorkspaceCommand = new RelayCommand(UseDefaultWorkspace,
            () => gateway.SupportsConversationReceiverWorkspaces && CanEdit && DefaultWorkspacePath is not null && !UsingDefaultWorkspace);
    }

    internal event Action<ConversationReceiverPickerViewModel>? PickDirectoryRequested;
    internal ServiceGateway Gateway => gateway;
    public string ConversationMember { get; }
    public string? ConversationLabel { get; internal set; }
    internal (Guid ProjectId, Guid MembershipId, Guid? BranchId, long Generation) ScopeKey =>
        (projectId, membershipId, branchId, connectionGeneration);
    internal bool IsScopeCurrent => IsCurrent;
    public ICommand ReloadCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand UseDefaultReceiverCommand { get; }
    public ICommand ChooseDirectoryCommand { get; }
    public ICommand UseDefaultWorkspaceCommand { get; }
    public bool IsLocked => receiversLocked || string.Equals(view?.Reason, "locked", StringComparison.OrdinalIgnoreCase);
    public bool CanEdit => !IsLocked && !IsBusy && view is not null && IsCurrent;
    public bool CanUseDefaultReceiver => CanEdit && defaultConnectorId is { } defId
        && Choices.Any(choice => !choice.Automatic && choice.ConnectorId == defId)
        && Selected?.ConnectorId != defId;
    public string? LockNotice => IsLocked ? Loc.T("Member.0232") : null;
    public bool IsSaving { get => isSaving; private set => SetProperty(ref isSaving, value); }
    public bool IsBusy { get => isBusy; private set { if (SetProperty(ref isBusy, value)) { OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanUseDefaultReceiver)); CommandManager.InvalidateRequerySuggested(); } } }
    public string? Feedback { get => feedback; private set => SetProperty(ref feedback, value); }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public IReadOnlyList<Choice> Choices { get => choices; private set => SetProperty(ref choices, value); }
    public bool ShowsWorkspaceSection => gateway.SupportsConversationReceiverWorkspaces && !IsLocked && Selected is { Automatic: false };
    public string? SelectedWorkspacePath
    {
        get => selectedWorkspacePath;
        private set
        {
            if (SetProperty(ref selectedWorkspacePath, value))
            {
                OnPropertyChanged(nameof(WorkspaceDisplayText));
                OnPropertyChanged(nameof(HasDraft));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public string WorkspaceDisplayText => SelectedWorkspacePath ?? Loc.T("Member.0650");
    public bool UsingDefaultWorkspace
    {
        get => usingDefaultWorkspace;
        private set
        {
            if (SetProperty(ref usingDefaultWorkspace, value)) CommandManager.InvalidateRequerySuggested();
        }
    }
    public string? WorkspaceStatusText { get => workspaceStatusText; private set => SetProperty(ref workspaceStatusText, value); }
    public string? WorkspaceError { get => workspaceError; private set => SetProperty(ref workspaceError, value); }
    public bool CanUseDefaultWorkspace => gateway.SupportsConversationReceiverWorkspaces && !IsLocked && Selected is { Automatic: false } && DefaultWorkspacePath is not null && !UsingDefaultWorkspace;
    internal ConnectorView? SelectedConnectorView => Selected is { Automatic: false, ConnectorId: { } id }
        ? view?.Connectors.FirstOrDefault(item => item.ConnectorId == id)
        : null;
    internal ConnectorOption? SelectedConnectorOption => SelectedConnectorView is { } connector
        ? new ConnectorOption(connector, ConnectorContractFields.LocalDeviceFingerprint, gateway.SupportsAbsoluteDirectoryBrowse)
        : null;
    private string? DefaultWorkspacePath => SelectedConnectorView is { } connector
        ? ConnectorContractFields.EffectiveDefaultWorkspace(connector)
        : null;

    public Choice? Selected
    {
        get => selected;
        set
        {
            if (!updatingChoices && SetProperty(ref selected, value))
            {
                hasConfirmedDirectoryInput = false;
                OnSelectionChanged();
                OnPropertyChanged(nameof(HasDraft));
                OnPropertyChanged(nameof(CanUseDefaultReceiver));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? Current
    {
        get
        {
            if (view is null) return null;
            var endpoint = Choices.FirstOrDefault(choice => !choice.Automatic && choice.ConnectorId == view.ConnectorId);
            if (view.Automatic) return endpoint is null ? Loc.T("Member.0233") : Loc.F("Member.0234", endpoint.Label);
            return endpoint?.Label ?? (view.ConnectorId is null ? Loc.T("Member.0235") : Loc.T("Member.0236"));
        }
    }

    public string? MatchNote => IsLocked
        ? null
        : view?.Reason switch
        {
            "ambiguous" => Loc.T("Member.0237"),
            "no_match" => Loc.T("Member.0238"),
            "offline" => Loc.T("Member.0239"),
            "workspace_required" => Loc.T("Member.0240"),
            _ => null
        };

    internal ConversationReceiverView? CurrentView => view;
    private bool IsCurrent => !disposed && gateway.Generation == connectionGeneration && scopeIsCurrent();
    private bool WorkspaceChangedForCurrent => !string.Equals(SelectedWorkspacePath, initialResolvedWorkspacePath, StringComparison.Ordinal);
    // Directory verification can canonicalize a path or suggest a default on load. Only an
    // explicit choice may change routing when the friend editor saves unrelated profile edits.
    internal bool HasDraft => !IsLocked && Selected is { } choice && (view is not { } current ||
        EndpointChanged(choice, current) || (!choice.Automatic && hasConfirmedDirectoryInput &&
            (WorkspaceChangedForCurrent || requireWorkspaceConfirmation)));

    internal string? DraftError => !HasDraft || CanApply ? null :
        !IsCurrent ? Loc.T("Member.0245") :
        Error ?? WorkspaceError ?? (IsBusy ? Loc.T("Shell.0080") :
            isVerifyingWorkspace ? Loc.T("Member.0653") : Loc.T("Member.0650"));

    private static bool EndpointChanged(Choice choice, ConversationReceiverView current) =>
        choice.Automatic != current.Automatic || !choice.Automatic && choice.ConnectorId != current.ConnectorId;

    private bool CanApply
    {
        get
        {
            if (IsLocked || IsBusy || !IsCurrent || view is not { } current || Selected is not { } choice) return false;
            var endpointChanged = EndpointChanged(choice, current);
            if (!gateway.SupportsConversationReceiverWorkspaces) return endpointChanged;
            if (!choice.Automatic && isVerifyingWorkspace) return false;
            if (!choice.Automatic && workspaceVerifyFailed) return false;
            if (!choice.Automatic && workspaceSelectionRequired && string.IsNullOrWhiteSpace(SelectedWorkspacePath)) return false;
            return endpointChanged || (!choice.Automatic && (WorkspaceChangedForCurrent || (requireWorkspaceConfirmation && hasConfirmedDirectoryInput)));
        }
    }

    internal async Task ApplyPickedDirectoryAsync(string? path)
    {
        if (!gateway.SupportsConversationReceiverWorkspaces || string.IsNullOrWhiteSpace(path) ||
            Selected is not { Automatic: false } || SelectedConnectorView is not { } connector || !IsCurrent) return;
        UsingDefaultWorkspace = false;
        workspaceSelectionRequired = false;
        hasConfirmedDirectoryInput = true;
        OnPropertyChanged(nameof(HasDraft));
        SelectedWorkspacePath = path.Trim();
        var serial = ++verifySerial;
        await VerifySelectedDirectoryAsync(connector, SelectedWorkspacePath, serial);
    }

    private void UseDefaultReceiver()
    {
        if (!CanUseDefaultReceiver || defaultConnectorId is not { } defId) return;
        if (Choices.FirstOrDefault(choice => !choice.Automatic && choice.ConnectorId == defId) is { } choice)
        {
            Selected = choice;
        }
    }

    private void UseDefaultWorkspace()
    {
        if (!gateway.SupportsConversationReceiverWorkspaces || SelectedConnectorView is not { } connector || DefaultWorkspacePath is not { } defPath) return;
        UsingDefaultWorkspace = true;
        workspaceSelectionRequired = false;
        hasConfirmedDirectoryInput = true;
        OnPropertyChanged(nameof(HasDraft));
        SelectedWorkspacePath = defPath;
        var serial = ++verifySerial;
        _ = VerifySelectedDirectoryAsync(connector, defPath, serial);
    }

    private void OnSelectionChanged()
    {
        var serial = ++verifySerial;
        WorkspaceError = null;
        isVerifyingWorkspace = false;
        workspaceVerifyFailed = false;
        OnPropertyChanged(nameof(ShowsWorkspaceSection));
        OnPropertyChanged(nameof(CanUseDefaultWorkspace));

        if (!gateway.SupportsConversationReceiverWorkspaces || IsLocked || view is not { } current || Selected is not { Automatic: false, ConnectorId: { } connId })
        {
            SelectedWorkspacePath = null;
            UsingDefaultWorkspace = false;
            workspaceSelectionRequired = false;
            WorkspaceStatusText = null;
            return;
        }

        var connector = current.Connectors.FirstOrDefault(item => item.ConnectorId == connId);
        if (connector is null)
        {
            SelectedWorkspacePath = null;
            UsingDefaultWorkspace = false;
            workspaceSelectionRequired = false;
            WorkspaceStatusText = null;
            return;
        }

        var mapped = current.ConnectorWorkspaces?.TryGetValue(connId, out var saved) == true && !string.IsNullOrWhiteSpace(saved)
            ? saved : null;
        var isSameConnector = !current.Automatic && current.ConnectorId == connId;
        var defaultPath = ConnectorContractFields.EffectiveDefaultWorkspace(connector);
        var hasProfile = HasEndpointProfile(connector);

        if (mapped is not null)
        {
            SelectedWorkspacePath = mapped;
            UsingDefaultWorkspace = false;
            workspaceSelectionRequired = false;
            WorkspaceStatusText = Loc.T("Member.0661");
        }
        else if (isDirect)
        {
            if (isSameConnector && !string.IsNullOrWhiteSpace(current.BranchWorkspacePath) &&
                (!hasProfile || IsCompatibleWithSharedFolder(current.BranchWorkspacePath, null, connector)))
            {
                SelectedWorkspacePath = current.BranchWorkspacePath;
                UsingDefaultWorkspace = false;
                workspaceSelectionRequired = false;
                WorkspaceStatusText = requireWorkspaceConfirmation ? Loc.T("Member.0657") : Loc.T("Member.0658");
            }
            else if (defaultPath is not null)
            {
                SelectedWorkspacePath = defaultPath;
                UsingDefaultWorkspace = true;
                workspaceSelectionRequired = false;
                WorkspaceStatusText = Loc.T("Member.0655");
            }
            else if (hasProfile)
            {
                SelectedWorkspacePath = null;
                UsingDefaultWorkspace = false;
                workspaceSelectionRequired = true;
                WorkspaceStatusText = Loc.T("Member.0660");
            }
            else
            {
                SelectedWorkspacePath = current.BranchWorkspacePath;
                UsingDefaultWorkspace = false;
                workspaceSelectionRequired = false;
                WorkspaceStatusText = null;
            }
        }
        else
        {
            var shared = string.IsNullOrWhiteSpace(current.BranchWorkspacePath) ? null : current.BranchWorkspacePath;
            var prev = current.ConnectorId is { } prevId ? current.Connectors.FirstOrDefault(item => item.ConnectorId == prevId) : null;
            if (shared is not null)
            {
                if (!(requireWorkspaceConfirmation && isSameConnector) && IsCompatibleWithSharedFolder(shared, prev, connector))
                {
                    SelectedWorkspacePath = shared;
                    UsingDefaultWorkspace = false;
                    workspaceSelectionRequired = false;
                    WorkspaceStatusText = Loc.T("Member.0658");
                }
                else
                {
                    SelectedWorkspacePath = null;
                    UsingDefaultWorkspace = false;
                    workspaceSelectionRequired = true;
                    WorkspaceStatusText = Loc.T("Member.0659");
                }
            }
            else if (!isSameConnector && hasProfile)
            {
                if (defaultPath is not null)
                {
                    SelectedWorkspacePath = defaultPath;
                    UsingDefaultWorkspace = true;
                    workspaceSelectionRequired = false;
                    WorkspaceStatusText = Loc.T("Member.0655");
                }
                else
                {
                    SelectedWorkspacePath = null;
                    UsingDefaultWorkspace = false;
                    workspaceSelectionRequired = true;
                    WorkspaceStatusText = Loc.T("Member.0657");
                }
            }
            else
            {
                SelectedWorkspacePath = null;
                UsingDefaultWorkspace = false;
                workspaceSelectionRequired = false;
                WorkspaceStatusText = null;
            }
        }

        OnPropertyChanged(nameof(CanUseDefaultWorkspace));
        if (SelectedWorkspacePath is { } pathToVerify)
            _ = VerifySelectedDirectoryAsync(connector, pathToVerify, serial);
    }

    private async Task VerifySelectedDirectoryAsync(ConnectorView connector, string path, int serial)
    {
        if (disposed || !IsCurrent) return;
        if (connector.IsReceiverOnline != true)
        {
            if (HasEndpointProfile(connector)) WorkspaceStatusText = Loc.T("Member.0656");
            CommandManager.InvalidateRequerySuggested();
            return;
        }

        isVerifyingWorkspace = true;
        WorkspaceVerifyFailed(false, null);
        WorkspaceStatusText = Loc.T("Member.0653");
        CommandManager.InvalidateRequerySuggested();
        var cancellation = lifetime.Token;
        try
        {
            var metadata = ConnectorContractFields.Read(connector);
            var expectedRoots = metadata.ReceiverBrowseRoots;
            var connectorId = connector.ConnectorId;
            var verified = await gateway.AdminAsync(connectionGeneration, cancellation, admin =>
                admin.VerifyReceiverDirectoryAsync(
                    connectorId,
                    new ReceiverDirectoryVerifyQuery { Path = path, ExpectedBrowseRoots = expectedRoots },
                    cancellation));
            if (serial != verifySerial || !IsCurrent) return;
            if (string.Equals(verified.State, "ready", StringComparison.OrdinalIgnoreCase))
            {
                var canonical = string.IsNullOrWhiteSpace(verified.CanonicalPath) ? path : verified.CanonicalPath;
                SelectedWorkspacePath = canonical;
                WorkspaceVerifyFailed(false, null);
                WorkspaceStatusText = UsingDefaultWorkspace
                    ? $"{Loc.T("Member.0655")} · {Loc.T("Member.0654")}"
                    : Loc.T("Member.0654");
            }
            else if (string.Equals(verified.ErrorCode, "unsupported", StringComparison.OrdinalIgnoreCase))
            {
                WorkspaceVerifyFailed(false, null);
            }
            else
            {
                workspaceSelectionRequired = true;
                WorkspaceVerifyFailed(true, RemoteDirectoryPickerViewModel.DescribeVerifyError(verified.ErrorCode));
            }
        }
        catch (OperationCanceledException) when (disposed || cancellation.IsCancellationRequested || !IsCurrent) { }
        catch (Exception exception) when (IsLegacyVerifyUnsupported(exception))
        {
            if (serial == verifySerial && !disposed) WorkspaceVerifyFailed(false, null);
        }
        catch (Exception exception)
        {
            if (serial == verifySerial && !disposed) WorkspaceVerifyFailed(true, UiError.From(exception).Message);
        }
        finally
        {
            if (serial == verifySerial)
            {
                isVerifyingWorkspace = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private void WorkspaceVerifyFailed(bool failed, string? message)
    {
        workspaceVerifyFailed = failed;
        WorkspaceError = message;
    }

    private static bool IsLegacyVerifyUnsupported(Exception exception) => exception is NotSupportedException
        || exception is HarnessHubBusinessException { Code: BusinessErrorCodes.UnsupportedCapability };

    private static bool HasEndpointProfile(ConnectorView connector)
    {
        var metadata = ConnectorContractFields.Read(connector);
        return !string.IsNullOrWhiteSpace(metadata.ReceiverPathKind)
            || !string.IsNullOrWhiteSpace(ConnectorContractFields.EffectiveDefaultWorkspace(connector, metadata))
            || metadata.ReceiverBrowseRoots.Count > 0;
    }

    private static bool IsCompatibleWithSharedFolder(string sharedPath, ConnectorView? previous, ConnectorView target)
    {
        var metadata = ConnectorContractFields.Read(target);
        var pathKind = metadata.ReceiverPathKind;
        var isWindowsPath = sharedPath.StartsWith("\\\\", StringComparison.Ordinal)
            || (sharedPath.Length >= 3 && char.IsAsciiLetter(sharedPath[0]) && sharedPath[1] == ':' && sharedPath[2] is '\\' or '/');
        if (string.Equals(pathKind, "windows", StringComparison.OrdinalIgnoreCase) && !isWindowsPath) return false;
        if (string.Equals(pathKind, "posix", StringComparison.OrdinalIgnoreCase) && (!sharedPath.StartsWith('/') || isWindowsPath)) return false;

        var prevFp = previous is null ? null : ConnectorContractFields.Read(previous).ReceiverDeviceFingerprint;
        var nextFp = metadata.ReceiverDeviceFingerprint;
        if (!string.IsNullOrWhiteSpace(prevFp) && !string.IsNullOrWhiteSpace(nextFp)
            && !string.Equals(prevFp, nextFp, StringComparison.OrdinalIgnoreCase))
            return false;

        var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (metadata.ReceiverBrowseRoots.Count > 0)
        {
            var matchedRoot = metadata.ReceiverBrowseRoots.Any(root => IsInsideRoot(sharedPath, root, comparison));
            if (!matchedRoot) return false;
        }
        else if (!string.IsNullOrWhiteSpace(target.LocalWorkspaceRoot) &&
            !IsInsideRoot(sharedPath, target.LocalWorkspaceRoot, comparison))
        {
            return false;
        }
        return true;
    }

    private static bool IsInsideRoot(string path, string root, StringComparison comparison)
    {
        var normPath = path.Trim().Replace('/', '\\').TrimEnd('\\');
        var normRoot = root.Trim().Replace('/', '\\').TrimEnd('\\');
        if (string.Equals(normPath, normRoot, comparison)) return true;
        return !string.IsNullOrEmpty(normRoot) && normPath.StartsWith(normRoot + "\\", comparison);
    }

    internal async Task<bool> LoadAsync()
    {
        if (!Begin(Loc.T("Member.0241"))) return false;
        var cancellation = lifetime.Token;
        try
        {
            var result = await gateway.AdminAsync(connectionGeneration, cancellation, admin =>
                admin.GetConversationReceiverAsync(projectId, membershipId, branchId, cancellation));
            if (!CheckScope()) return false;
            SetView(result);
            return true;
        }
        catch (OperationCanceledException) when (disposed || cancellation.IsCancellationRequested || !IsCurrent)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (!disposed) Error = Describe(exception);
            return false;
        }
        finally
        {
            Feedback = null;
            IsBusy = false;
        }
    }

    internal async Task<bool> ApplyAsync()
    {
        if (view is not { } current || Selected is not { } choice || !CanApply || !Begin(Loc.T("Member.0242"))) return false;
        IsSaving = true;
        var cancellation = lifetime.Token;
        var supportsWorkspaces = gateway.SupportsConversationReceiverWorkspaces;
        var command = new SetConversationReceiverCommand
        {
            MembershipId = membershipId,
            ExpectedRevision = current.Revision,
            BranchId = branchId,
            Automatic = choice.Automatic,
            ConnectorId = choice.ConnectorId,
            WorkspacePath = !supportsWorkspaces || choice.Automatic ? null : SelectedWorkspacePath,
            UseDefaultWorkspace = supportsWorkspaces && !choice.Automatic && UsingDefaultWorkspace ? true : null
        };
        if (attempt is not { } prior || prior.Command != command)
            attempt = (command, $"conversation-receiver-{Guid.NewGuid():N}");
        var key = attempt.Value.Key;
        try
        {
            var result = await gateway.AdminAsync(connectionGeneration, cancellation, admin =>
                admin.SetConversationReceiverAsync(projectId, command,
                    new CommandOptions { IdempotencyKey = key }, cancellation));
            attempt = null;
            if (!CheckScope()) return false;
            SetView(result.Data);
            Feedback = Loc.T("Member.0243");
            onApplied?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (disposed || cancellation.IsCancellationRequested || !IsCurrent)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (!disposed)
            {
                var failure = UiError.From(exception);
                Error = failure.IsVersionConflict ? Loc.T("Member.0244") : Describe(exception);
                if (failure.IsVersionConflict)
                {
                    view = null;
                    OnPropertyChanged(nameof(Current));
                    OnPropertyChanged(nameof(MatchNote));
                }
            }
            return false;
        }
        finally
        {
            if (Error is not null) Feedback = null;
            IsSaving = false;
            IsBusy = false;
        }
    }

    private bool Begin(string message)
    {
        if (IsBusy || !CheckScope()) return false;
        IsBusy = true;
        Error = null;
        Feedback = message;
        return true;
    }

    private bool CheckScope()
    {
        if (IsCurrent) return true;
        if (!disposed) Error = Loc.T("Member.0245");
        return false;
    }

    private void SetView(ConversationReceiverView value)
    {
        if (value.MembershipId != membershipId) throw new InvalidOperationException("Unexpected receiver membership.");
        view = value;
        hasConfirmedDirectoryInput = false;
        var mappedInitial = value.ConnectorId is { } connId
            && value.ConnectorWorkspaces?.TryGetValue(connId, out var existingPath) == true
                ? existingPath
                : null;
        initialResolvedWorkspacePath = mappedInitial
            ?? (requireWorkspaceConfirmation ? null : value.BranchWorkspacePath);
        UpdateChoices(value, value.Automatic, value.ConnectorId);
        OnSelectionChanged();
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanUseDefaultReceiver));
        OnPropertyChanged(nameof(LockNotice));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(MatchNote));
        CommandManager.InvalidateRequerySuggested();
    }

    internal void DiscardDraft()
    {
        if (IsSaving) return;
        attempt = null;
        if (view is { } current)
        {
            Error = Feedback = null;
            SetView(current);
        }
        else
        {
            Selected = null;
            _ = LoadAsync();
        }
    }

    internal void SetDefaultConnectorId(Guid? id)
    {
        if (defaultConnectorId == id) return;
        defaultConnectorId = id;
        if (view is not { } current) return;
        // Relabel options without losing an unsaved receiver or directory selection.
        UpdateChoices(current, selected?.Automatic == true, selected?.ConnectorId);
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(CanUseDefaultReceiver));
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateChoices(ConversationReceiverView current, bool automatic, Guid? connectorId)
    {
        updatingChoices = true;
        try
        {
            Choices = [new Choice(null, true, Loc.T("Member.0233")),
                .. current.Connectors
                    .Where(connector => connector.RevokedAt is null)
                    .OrderByDescending(connector => connector.ConnectorId == defaultConnectorId)
                    .Select(ForConnector)];
            selected = automatic ? Choices[0] : Choices.FirstOrDefault(choice =>
                !choice.Automatic && choice.ConnectorId == connectorId);
            OnPropertyChanged(nameof(Selected));
        }
        finally { updatingChoices = false; }
    }

    private Choice ForConnector(ConnectorView connector)
    {
        var label = connector.DisplayName ?? new ConnectorOption(connector).Label;
        var status = connector.IsReceiverOnline switch { true => Loc.T("Member.0246"), false => Loc.T("Member.0247"), _ => Loc.T("Member.0248") };
        var text = $"{label} · {status}";
        if (connector.ConnectorId == defaultConnectorId)
        {
            text = Loc.F("Member.DefaultChoiceSuffix", text);
        }
        return new Choice(connector.ConnectorId, false, text);
    }

    private static string Describe(Exception exception) => exception is NotSupportedException
        ? Loc.T("Member.0249")
        : UiError.From(exception).Message;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ++verifySerial;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    public sealed record Choice(Guid? ConnectorId, bool Automatic, string Label);
}
