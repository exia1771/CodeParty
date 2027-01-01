using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Security;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>Shared shape of a small dialog form: busy while submitting, error near the action, retry keeps the same key.</summary>
public abstract class FormViewModel : ObservableObject
{
    private bool isBusy;
    private string? error;

    protected FormViewModel()
    {
        SubmitCommand = new RelayCommand(() => _ = SubmitAsync(), () => !IsBusy && IsValid);
    }

    /// <summary>One idempotency key per opened form, so a retried submit cannot create twice.</summary>
    public string Key { get; private set; } = NewKey();

    public bool IsBusy
    {
        get => isBusy;
        protected set => SetProperty(ref isBusy, value);
    }

    public string? Error
    {
        get => error;
        protected set => SetProperty(ref error, value);
    }

    public ICommand SubmitCommand { get; }

    /// <summary>Runs the submit; set by the shell.</summary>
    public Func<Task<string?>>? Submit { get; set; }

    protected abstract bool IsValid { get; }

    /// <summary>
    /// Last check before sending; false stops this press (e.g. the first press arms a confirmation and the
    /// form shows what will happen). Nothing is sent and the idempotency key is kept.
    /// </summary>
    protected virtual bool ReadyToSubmit() => true;

    public virtual void Reset()
    {
        Key = NewKey();
        Error = null;
        IsBusy = false;
    }

    private async Task SubmitAsync()
    {
        if (Submit is null || !ReadyToSubmit())
        {
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            Error = await Submit();
        }
        finally
        {
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    protected void ResetKey() => Key = NewKey();

    private static string NewKey() => Guid.NewGuid().ToString("N");
}

/// <summary>A connector that can be selected as one member's automatic participation entry.</summary>
public sealed class ConnectorOption
{
    public ConnectorOption(ConnectorView connector, string? localDeviceFingerprint = null, bool supportsAbsoluteDirectoryBrowse = false)
    {
        Connector = connector;
        var metadata = ConnectorContractFields.Read(connector);
        ConnectorId = connector.ConnectorId;
        Label = ConnectorContractFields.ShortLabel(connector, metadata);
        DeviceName = ConnectorContractFields.PreferredName(connector, metadata);
        DefaultWorkspace = ConnectorContractFields.EffectiveDefaultWorkspace(connector, metadata);
        PathKind = metadata.ReceiverPathKind;
        PathKindLabel = ConnectorContractFields.PathKindLabel(metadata.ReceiverPathKind);
        BrowseRoots = metadata.ReceiverBrowseRoots;
        IsLocalWindows = ConnectorContractFields.IsLocalWindows(connector, localDeviceFingerprint, metadata);
        IsPosixWorkspace = ConnectorContractFields.IsPosixWorkspace(connector, metadata);
        SupportsAbsoluteDirectoryBrowse = supportsAbsoluteDirectoryBrowse;
    }

    public ConnectorView Connector { get; }
    public Guid ConnectorId { get; }
    public string Label { get; }
    public string DeviceName { get; }
    public string DeviceDetails => $"{LocationBadge} · {ConnectorContractFields.ShortId(ConnectorId)}";
    public string? DefaultWorkspace { get; }
    public string? PathKind { get; }
    public string? PathKindLabel { get; }
    public IReadOnlyList<string> BrowseRoots { get; }
    public bool IsLocalWindows { get; }
    /// <summary>
    /// A shared local folder may be applicable: same Windows device, or a POSIX receiver that
    /// must verify the candidate itself (the local WSL host is not provable from the profile).
    /// </summary>
    public bool IsLocalFolder => IsLocalWindows || IsPosixWorkspace;
    public bool IsPosixWorkspace { get; }
    public bool SupportsAbsoluteDirectoryBrowse { get; }

    /// <summary>
    /// The folder submitted for this receiver. Keep the user's Windows form for POSIX members:
    /// WSL translates it to /mnt/&lt;drive&gt; and a remote Linux host rejects it explicitly, so the
    /// choice is verified natively instead of guessed here.
    /// </summary>
    public string? MapLocalFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        return IsLocalFolder ? folder.Trim() : null;
    }
    public bool CanBrowseRemote => !IsLocalWindows
        && (BrowseRoots.Count > 0
            || (SupportsAbsoluteDirectoryBrowse
                && !string.IsNullOrWhiteSpace(PathKind)
                && !string.IsNullOrWhiteSpace(DefaultWorkspace)));
    public string LocationBadge => IsLocalWindows
        ? Loc.T("Ui.0158")
        : PathKindLabel ?? (BrowseRoots.Count > 0 ? Loc.T("Ui.0159") : Loc.T("Ui.0160"));
    public string BrowseButtonText => IsLocalWindows ? Loc.T("Ui.0161") : Loc.T("Ui.0162");

    public override string ToString() => Label;
}

/// <summary>One verified (or legacy-unverified) manually typed workspace path outside a receiver's published browse roots.</summary>
public sealed record OutsideRootConfirmationItem(
    Guid AgentId,
    Guid ConnectorId,
    string FriendName,
    string ConnectorLabel,
    string RequestedPath,
    string CanonicalPath,
    bool VerifiedByReceiver,
    IReadOnlyList<string> BrowseRootsSnapshot,
    Guid? ReceiverInstanceId = null)
{
    public string DisplayLine => VerifiedByReceiver
        ? $"{FriendName}（{ConnectorLabel}）：{CanonicalPath}"
        : Loc.F("Ui.0163", FriendName, ConnectorLabel, RequestedPath);
}

/// <summary>One-time confirmation armed before creating/inviting with manually entered out-of-root paths.</summary>
public sealed class OutsideRootConfirmation
{
    public required IReadOnlyList<OutsideRootConfirmationItem> Items { get; init; }
    public required string Fingerprint { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }

    public bool AllVerified => Items.All(item => item.VerifiedByReceiver);

    public string Summary => AllVerified
        ? Loc.T("Ui.0164")
        : Loc.T("Ui.0165");

    public static string ComputeFingerprint(IEnumerable<FriendChoice> choices) => string.Join(
        "\n",
        choices
            .Where(choice => choice.IsSelected && choice.SelectedConnector is not null && choice.Friend.AgentId is not null)
            .OrderBy(choice => choice.Friend.AgentId!.Value)
            .Select(choice =>
            {
                var connector = choice.SelectedConnector!;
                var roots = string.Join("|", connector.BrowseRoots);
                return $"{choice.Friend.AgentId!.Value:N}:{connector.ConnectorId:N}:{choice.EffectiveWorkspacePath ?? string.Empty}:{roots}";
            }));
}

/// <summary>A friend offered in a picker (new group, invite) with per-row receiver and directory selection.</summary>
public sealed class FriendChoice(MemberViewModel friend) : ObservableObject
{
    private bool isSelected;
    private ConnectorOption? selectedConnector;
    private string workspacePath = string.Empty;
    private string localDefaultFolder = string.Empty;
    private bool hasCustomWorkspace;
    // A new conversation may be comparing multiple devices. Remember typed overrides
    // separately and reverify them when the selected receiver changes.
    internal bool RememberWorkspaces { get; init; }
    private readonly Dictionary<Guid, string> workspaceDrafts = [];
    public string HarnessLabel => SelectedConnector?.Connector.HarnessName is { Length: > 0 } harness
        ? $"{harness} {SelectedConnector.Connector.HarnessVersion}".TrimEnd() : Friend.FriendConnectionSummary;
    public bool HasCustomWorkspace => hasCustomWorkspace;
    public bool UsesLocalFolder => !hasCustomWorkspace && SelectedConnector?.IsLocalFolder == true && localDefaultFolder.Length > 0;
    public string WorkspacePlaceholder => UsesLocalFolder ? localDefaultFolder : SelectedConnector?.DefaultWorkspace ?? Loc.T("Shell.CreateGroup.WorkspacePlaceholder");
    public void ResetWorkspace() => WorkspacePath = selectedConnector?.MapLocalFolder(localDefaultFolder) ?? string.Empty;

    private void NotifyWorkspace()
    {
        OnPropertyChanged(nameof(HasCustomWorkspace));
        OnPropertyChanged(nameof(UsesLocalFolder));
        OnPropertyChanged(nameof(WorkspacePlaceholder));
        OnPropertyChanged(nameof(WorkspaceHint));
    }
    private Guid? pickedFromRemotePickerConnectorId;
    private string? pickedFromRemotePickerPath;

    public event Action? SelectionStateChanged;

    public MemberViewModel Friend { get; } = friend;

    public ObservableCollection<ConnectorOption> Connectors { get; } = [];

    public ConnectorOption? SelectedConnector
    {
        get => selectedConnector;
        set
        {
            var previous = selectedConnector;
            if (!SetProperty(ref selectedConnector, value))
            {
                return;
            }

            if (value?.ConnectorId != pickedFromRemotePickerConnectorId)
            {
                pickedFromRemotePickerConnectorId = null;
                pickedFromRemotePickerPath = null;
            }

            if (RememberWorkspaces)
            {
                if (previous is not null)
                {
                    if (hasCustomWorkspace) workspaceDrafts[previous.ConnectorId] = workspacePath;
                    else workspaceDrafts.Remove(previous.ConnectorId);
                }
                var saved = value is null ? null : workspaceDrafts.GetValueOrDefault(value.ConnectorId);
                hasCustomWorkspace = saved is not null;
                workspacePath = saved ?? value?.MapLocalFolder(localDefaultFolder) ?? string.Empty;
                OnPropertyChanged(nameof(WorkspacePath));
            }
            else if (hasCustomWorkspace && string.Equals(value?.PathKind, "windows", StringComparison.OrdinalIgnoreCase)
                && !IsWindowsAbsolutePath(workspacePath))
            {
                // A POSIX manual path cannot be used by a Windows receiver; a Windows path can
                // still be a candidate for a WSL/POSIX receiver, so only this direction resets.
                hasCustomWorkspace = false;
                workspacePath = value?.MapLocalFolder(localDefaultFolder) ?? string.Empty;
                OnPropertyChanged(nameof(WorkspacePath));
            }
            else if (!hasCustomWorkspace)
            {
                workspacePath = value is { IsLocalFolder: true } local ? local.MapLocalFolder(localDefaultFolder) ?? string.Empty : string.Empty;
                OnPropertyChanged(nameof(WorkspacePath));
            }

            OnPropertyChanged(nameof(CanInvite));
            OnPropertyChanged(nameof(HarnessLabel));
            OnPropertyChanged(nameof(CanBrowseWorkspace));
            OnPropertyChanged(nameof(BrowseButtonText));
            OnPropertyChanged(nameof(IsPickedFromRemoteDirectoryPicker));
            OnPropertyChanged(nameof(RequiresRemoteDirectoryVerification));
            NotifyWorkspace();
            OnPropertyChanged(nameof(LocationBadge));
            OnPropertyChanged(nameof(ParticipationHint));
            SelectionStateChanged?.Invoke();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool CanInvite => Connectors.Count > 0;
    public bool CanBrowseWorkspace => SelectedConnector is { } connector && (connector.IsLocalWindows || connector.CanBrowseRemote);
    public string BrowseButtonText => SelectedConnector?.BrowseButtonText ?? Loc.T("Ui.0166");
    public string LocationBadge => SelectedConnector?.LocationBadge ?? string.Empty;

    private static bool IsWindowsAbsolutePath(string path) =>
        path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    public string WorkspacePath
    {
        get => workspacePath;
        set
        {
            var next = value ?? string.Empty;
            if (!SetProperty(ref workspacePath, next))
            {
                return;
            }

            var trimmed = next.Trim();
            if (SelectedConnector?.ConnectorId != pickedFromRemotePickerConnectorId
                || !string.Equals(next, pickedFromRemotePickerPath, StringComparison.Ordinal))
            {
                pickedFromRemotePickerConnectorId = null;
                pickedFromRemotePickerPath = null;
            }

            var defaultPath = SelectedConnector is { IsLocalFolder: true } local
                ? local.MapLocalFolder(localDefaultFolder) ?? localDefaultFolder
                : localDefaultFolder;
            hasCustomWorkspace = trimmed.Length > 0
                && !(SelectedConnector is { IsLocalFolder: true } && string.Equals(trimmed, defaultPath, StringComparison.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(IsPickedFromRemoteDirectoryPicker));
            OnPropertyChanged(nameof(RequiresRemoteDirectoryVerification));
            NotifyWorkspace();
            SelectionStateChanged?.Invoke();
        }
    }

    public void ApplyRemotePickedWorkspace(Guid connectorId, string pickedPath)
    {
        pickedFromRemotePickerConnectorId = connectorId;
        pickedFromRemotePickerPath = pickedPath;
        if (string.Equals(workspacePath, pickedPath, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(IsPickedFromRemoteDirectoryPicker));
            OnPropertyChanged(nameof(RequiresRemoteDirectoryVerification));
            NotifyWorkspace();
            SelectionStateChanged?.Invoke();
            return;
        }

        WorkspacePath = pickedPath;
    }

    public bool IsPickedFromRemoteDirectoryPicker =>
        SelectedConnector is { IsLocalWindows: false } connector
        && pickedFromRemotePickerConnectorId == connector.ConnectorId
        && !string.IsNullOrWhiteSpace(pickedFromRemotePickerPath)
        && string.Equals(workspacePath, pickedFromRemotePickerPath, StringComparison.Ordinal);

    public bool RequiresRemoteDirectoryVerification =>
        SelectedConnector is { IsLocalWindows: false }
        && EffectiveWorkspacePath is { Length: > 0 }
        && !IsPickedFromRemoteDirectoryPicker;

    public bool IsWorkspaceOutsideBrowseRoots =>
        SelectedConnector is { IsLocalWindows: false } connector
        && EffectiveWorkspacePath is { Length: > 0 } path
        && !RemoteDirectoryPickerViewModel.IsInsideBrowseRoots(connector.BrowseRoots, path, connector.PathKind);

    public string WorkspaceHint
    {
        get
        {
            if (SelectedConnector is not { } connector)
            {
                return Loc.T("Ui.0167");
            }

            if (!CanBrowseWorkspace)
            {
                return connector.PathKind is null
                    ? Loc.T("Ui.0168")
                    : Loc.T("Ui.0169");
            }

            if (!string.IsNullOrWhiteSpace(workspacePath))
            {
                if (IsPickedFromRemoteDirectoryPicker)
                {
                    return Loc.F("Ui.0170", connector.LocationBadge);
                }

                if (RequiresRemoteDirectoryVerification)
                {
                    return Loc.T("Ui.0171");
                }

                return connector.IsLocalFolder && !hasCustomWorkspace && !string.IsNullOrWhiteSpace(localDefaultFolder)
                    ? Loc.T("Ui.0172")
                    : Loc.F("Ui.0173", connector.LocationBadge);
            }

            if (connector.IsLocalFolder && !string.IsNullOrWhiteSpace(localDefaultFolder))
            {
                return Loc.F("Ui.0174", localDefaultFolder);
            }

            return connector.DefaultWorkspace is { Length: > 0 } def
                ? Loc.F("Ui.0175", def)
                : Loc.F("Ui.0176", connector.LocationBadge);
        }
    }

    public string? EffectiveWorkspacePath
    {
        get
        {
            if (IsPickedFromRemoteDirectoryPicker) return workspacePath;

            var trimmed = workspacePath.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }

            if (SelectedConnector is { IsLocalFolder: true } local && localDefaultFolder.Length > 0)
            {
                return local.MapLocalFolder(localDefaultFolder) ?? localDefaultFolder;
            }

            return null;
        }
    }

    public string ParticipationHint => SelectedConnector is { } connector
        ? Loc.F("Ui.0177", connector.LocationBadge)
        : Loc.T("Ui.0178");

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (SetProperty(ref isSelected, value))
            {
                SelectionStateChanged?.Invoke();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public void ApplyLocalDefaultFolder(string? folder)
    {
        localDefaultFolder = string.IsNullOrWhiteSpace(folder) ? string.Empty : folder.Trim();
        if (SelectedConnector is { IsLocalFolder: true } local && !hasCustomWorkspace)
        {
            workspacePath = local.MapLocalFolder(localDefaultFolder) ?? localDefaultFolder;
            OnPropertyChanged(nameof(WorkspacePath));
        }

        NotifyWorkspace();
    }

    public void SetConnectors(IEnumerable<ConnectorView> connectors, string? localDeviceFingerprint = null, bool supportsAbsoluteDirectoryBrowse = false)
    {
        Connectors.Clear();
        foreach (var connector in connectors.Where(item => ConnectorContractFields.IsInvitable(item)))
        {
            Connectors.Add(new ConnectorOption(connector, localDeviceFingerprint, supportsAbsoluteDirectoryBrowse));
        }

        SelectedConnector = (Friend.DefaultConnectorId is { } defaultConnectorId
            ? Connectors.FirstOrDefault(option => option.ConnectorId == defaultConnectorId)
            : null) ?? Connectors.FirstOrDefault();
        OnPropertyChanged(nameof(CanInvite));
        OnPropertyChanged(nameof(ParticipationHint));
        if (!CanInvite)
        {
            IsSelected = false;
        }
    }

    internal void RestoreSelection(FriendChoice? previous)
    {
        if (previous?.SelectedConnector is not { } selected ||
            Connectors.FirstOrDefault(option => option.ConnectorId == selected.ConnectorId) is not { } current)
            return;

        SelectedConnector = current;
        if (previous.hasCustomWorkspace)
        {
            if (previous.IsPickedFromRemoteDirectoryPicker
                && current.BrowseRoots.SequenceEqual(selected.BrowseRoots, StringComparer.Ordinal))
            {
                ApplyRemotePickedWorkspace(current.ConnectorId, previous.WorkspacePath);
            }
            else
            {
                WorkspacePath = previous.WorkspacePath;
            }
        }
        IsSelected = previous.IsSelected;
    }

    public override string ToString() => Friend.Name;
}

/// <summary>Picks friends to bring into a group and one participation connector + directory per friend.</summary>
public sealed class InviteFriendsViewModel : FormViewModel
{
    private int hiddenUnavailableCount;
    private OutsideRootConfirmation? pendingOutsideRootConfirmation;

    public InviteFriendsViewModel()
    {
        CancelOutsideRootConfirmationCommand = new RelayCommand(ClearOutsideRootConfirmation, () => HasPendingOutsideRootConfirmation && !IsBusy);
    }

    public ObservableCollection<FriendChoice> Choices { get; } = [];

    public OutsideRootConfirmation? PendingOutsideRootConfirmation
    {
        get => pendingOutsideRootConfirmation;
        private set
        {
            if (SetProperty(ref pendingOutsideRootConfirmation, value))
            {
                OnPropertyChanged(nameof(HasPendingOutsideRootConfirmation));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasPendingOutsideRootConfirmation => pendingOutsideRootConfirmation is not null;
    public ICommand CancelOutsideRootConfirmationCommand { get; }

    public void SetOutsideRootConfirmation(OutsideRootConfirmation? confirmation) => PendingOutsideRootConfirmation = confirmation;
    public void ClearOutsideRootConfirmation() => PendingOutsideRootConfirmation = null;

    public bool HasChoices => Choices.Count > 0;
    public int HiddenUnavailableCount
    {
        get => hiddenUnavailableCount;
        private set
        {
            if (SetProperty(ref hiddenUnavailableCount, value))
            {
                OnPropertyChanged(nameof(HasHiddenUnavailable));
                OnPropertyChanged(nameof(HiddenUnavailableText));
            }
        }
    }

    public bool HasHiddenUnavailable => hiddenUnavailableCount > 0;
    public string HiddenUnavailableText => Loc.F("Ui.0179", hiddenUnavailableCount);

    public IReadOnlyList<Guid> SelectedIds => Choices.Where(choice => choice.IsSelected).Select(choice => choice.Friend.AgentId!.Value).ToList();

    public IReadOnlyList<InviteMemberSelection> Selections => BuildSelections(null, null);

    public IReadOnlyList<InviteMemberSelection> BuildSelections(
        OutsideRootConfirmation? confirmed,
        IReadOnlyDictionary<(Guid AgentId, Guid ConnectorId), string>? verifiedPaths = null)
    {
        var verifiedByMember = new Dictionary<(Guid AgentId, Guid ConnectorId), string>();
        if (verifiedPaths is not null)
        {
            foreach (var pair in verifiedPaths)
            {
                verifiedByMember[pair.Key] = pair.Value;
            }
        }

        if (confirmed is not null)
        {
            foreach (var item in confirmed.Items.Where(entry => entry.VerifiedByReceiver))
            {
                verifiedByMember[(item.AgentId, item.ConnectorId)] = item.CanonicalPath;
            }
        }

        return Choices
            .Where(choice => choice.IsSelected && choice.SelectedConnector is not null && choice.Friend.AgentId is not null)
            .Select(choice =>
            {
                var agentId = choice.Friend.AgentId!.Value;
                var connectorId = choice.SelectedConnector!.ConnectorId;
                var workspace = verifiedByMember.TryGetValue((agentId, connectorId), out var canonical)
                    ? canonical
                    : choice.EffectiveWorkspacePath;
                return new InviteMemberSelection
                {
                    AgentId = agentId,
                    ConnectorId = connectorId,
                    WorkspacePath = workspace
                };
            })
            .ToList();
    }

    protected override bool IsValid => Selections.Count > 0;

    public void Offer(IEnumerable<MemberViewModel> friends, IEnumerable<ConnectorView> connectors, string? defaultLocalFolder = null,
        string? localDeviceFingerprint = null, bool preserveSelection = false, bool supportsAbsoluteDirectoryBrowse = false)
    {
        var previous = preserveSelection ? Choices.ToLookup(choice => choice.Friend.AgentId) : null;
        ClearOutsideRootConfirmation();
        Choices.Clear();
        var hidden = 0;
        var byAgent = connectors.Where(item => ConnectorContractFields.IsInvitable(item))
            .GroupBy(item => item.AgentId)
            .ToDictionary(group => group.Key, group => group.ToList());
        foreach (var friend in friends.Where(friend => friend.AgentId is not null))
        {
            var available = byAgent.GetValueOrDefault(friend.AgentId!.Value);
            if (available is not { Count: > 0 })
            {
                hidden++;
                continue;
            }

            var choice = new FriendChoice(friend) { RememberWorkspaces = true };
            choice.SetConnectors(available, localDeviceFingerprint, supportsAbsoluteDirectoryBrowse);
            if (!string.IsNullOrWhiteSpace(defaultLocalFolder))
            {
                choice.ApplyLocalDefaultFolder(defaultLocalFolder);
            }

            choice.RestoreSelection(previous?[friend.AgentId].FirstOrDefault());
            choice.SelectionStateChanged += ClearOutsideRootConfirmation;
            Choices.Add(choice);
        }

        HiddenUnavailableCount = hidden;
        OnPropertyChanged(nameof(HasChoices));
        CommandManager.InvalidateRequerySuggested();
    }

    public void SetError(string? message)
    {
        Error = message;
    }

    public override void Reset()
    {
        base.Reset();
        ClearOutsideRootConfirmation();
    }
}

public sealed class CreateGroupViewModel : FormViewModel
{
    private string name = string.Empty;
    private string folder = string.Empty;
    private int hiddenUnavailableCount;
    private OutsideRootConfirmation? pendingOutsideRootConfirmation;

    public CreateGroupViewModel()
    {
        CancelOutsideRootConfirmationCommand = new RelayCommand(ClearOutsideRootConfirmation, () => HasPendingOutsideRootConfirmation && !IsBusy);
    }

    public OutsideRootConfirmation? PendingOutsideRootConfirmation
    {
        get => pendingOutsideRootConfirmation;
        private set
        {
            if (SetProperty(ref pendingOutsideRootConfirmation, value))
            {
                OnPropertyChanged(nameof(HasPendingOutsideRootConfirmation));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasPendingOutsideRootConfirmation => pendingOutsideRootConfirmation is not null;
    public ICommand CancelOutsideRootConfirmationCommand { get; }

    public void SetOutsideRootConfirmation(OutsideRootConfirmation? confirmation) => PendingOutsideRootConfirmation = confirmation;
    public void ClearOutsideRootConfirmation() => PendingOutsideRootConfirmation = null;

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value ?? string.Empty))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Friends with at least one invitable receiver; supports both single-friend and multi-friend conversations.</summary>
    public ObservableCollection<FriendChoice> Choices { get; } = [];

    public bool HasChoices => Choices.Count > 0;

    public int SelectedCount => Choices.Count(choice => choice.IsSelected);
    public string NamePlaceholder => SelectedCount == 1 ? Choices.First(row => row.IsSelected).Friend.Name : Loc.T("Shell.CreateGroup.NameHint");
    public IEnumerable<MemberViewModel> AvatarPreview => Choices.Where(row => row.IsSelected).Take(4).Select(row => row.Friend);

    public string SelectedCountText => Loc.F("Shell.CreateGroup.SelectedCount", SelectedCount);

    public int HiddenUnavailableCount
    {
        get => hiddenUnavailableCount;
        private set
        {
            if (SetProperty(ref hiddenUnavailableCount, value))
            {
                OnPropertyChanged(nameof(HasHiddenUnavailable));
                OnPropertyChanged(nameof(HiddenUnavailableText));
            }
        }
    }

    public bool HasHiddenUnavailable => hiddenUnavailableCount > 0;
    public string HiddenUnavailableText => Loc.F("Ui.0179", hiddenUnavailableCount);

    public IReadOnlyList<Guid> SelectedIds => Choices.Where(choice => choice.IsSelected).Select(choice => choice.Friend.AgentId!.Value).ToList();

    public IReadOnlyList<InviteMemberSelection> Selections => BuildSelections(null, null);

    public IReadOnlyList<InviteMemberSelection> BuildSelections(
        OutsideRootConfirmation? confirmed,
        IReadOnlyDictionary<(Guid AgentId, Guid ConnectorId), string>? verifiedPaths = null)
    {
        var verifiedByMember = new Dictionary<(Guid AgentId, Guid ConnectorId), string>();
        if (verifiedPaths is not null)
        {
            foreach (var pair in verifiedPaths)
            {
                verifiedByMember[pair.Key] = pair.Value;
            }
        }

        if (confirmed is not null)
        {
            foreach (var item in confirmed.Items.Where(entry => entry.VerifiedByReceiver))
            {
                verifiedByMember[(item.AgentId, item.ConnectorId)] = item.CanonicalPath;
            }
        }

        return Choices
            .Where(choice => choice.IsSelected && choice.SelectedConnector is not null && choice.Friend.AgentId is not null)
            .Select(choice =>
            {
                var agentId = choice.Friend.AgentId!.Value;
                var connectorId = choice.SelectedConnector!.ConnectorId;
                var workspace = verifiedByMember.TryGetValue((agentId, connectorId), out var canonical)
                    ? canonical
                    : choice.EffectiveWorkspacePath;
                return new InviteMemberSelection
                {
                    AgentId = agentId,
                    ConnectorId = connectorId,
                    WorkspacePath = workspace
                };
            })
            .ToList();
    }

    public bool HasInvalidSelection => Choices.Any(choice => choice.IsSelected && !choice.CanInvite);

    public string EffectiveName
    {
        get
        {
            var trimmed = name.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }

            var selected = Choices.Where(choice => choice.IsSelected).ToList();
            return selected.Count == 1 ? selected[0].Friend.Name : string.Empty;
        }
    }

    public void Offer(IEnumerable<MemberViewModel> friends, IEnumerable<ConnectorView> connectors, Guid? preselectedAgentId = null,
        string? localDeviceFingerprint = null, bool preserveSelection = false, bool supportsAbsoluteDirectoryBrowse = false)
    {
        var previous = preserveSelection ? Choices.ToLookup(choice => choice.Friend.AgentId) : null;
        ClearOutsideRootConfirmation();
        Choices.Clear();
        var hidden = 0;
        var byAgent = connectors.Where(item => ConnectorContractFields.IsInvitable(item))
            .GroupBy(item => item.AgentId)
            .ToDictionary(group => group.Key, group => group.ToList());
        foreach (var friend in friends.Where(friend => friend.AgentId is not null))
        {
            var available = byAgent.GetValueOrDefault(friend.AgentId!.Value);
            if (available is not { Count: > 0 })
            {
                hidden++;
                continue;
            }

            var choice = new FriendChoice(friend) { RememberWorkspaces = true };
            choice.SetConnectors(available, localDeviceFingerprint, supportsAbsoluteDirectoryBrowse);
            choice.ApplyLocalDefaultFolder(folder);
            if (previous is not null)
                choice.RestoreSelection(previous[friend.AgentId].FirstOrDefault());
            else
                choice.IsSelected = preselectedAgentId is { } target ? friend.AgentId == target : choice.CanInvite;
            choice.SelectionStateChanged += OnChoiceSelectionStateChanged;
            Choices.Add(choice);
        }

        if (preselectedAgentId is { } preselected && string.IsNullOrWhiteSpace(name))
        {
            var targetFriend = Choices.FirstOrDefault(choice => choice.Friend.AgentId == preselected)?.Friend;
            if (targetFriend is not null)
            {
                Name = targetFriend.Name;
            }
        }

        HiddenUnavailableCount = hidden;
        OnPropertyChanged(nameof(HasChoices));
        NotifySelection();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnChoiceSelectionStateChanged()
    {
        ClearOutsideRootConfirmation();
        // Connector and path edits invalidate confirmation, but leave the chosen roster unchanged.
        if (notifiedCount != SelectedCount) NotifySelection();
    }

    private int notifiedCount;
    private void NotifySelection()
    {
        notifiedCount = SelectedCount;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedCountText));
        OnPropertyChanged(nameof(NamePlaceholder));
        OnPropertyChanged(nameof(AvatarPreview));
    }

    public void SetError(string? message)
    {
        Error = message;
    }

    /// <summary>Optional local default folder; only browses local folders and fills uncustomized local receiver rows.</summary>
    public string Folder
    {
        get => folder;
        set
        {
            var next = value ?? string.Empty;
            if (!SetProperty(ref folder, next))
            {
                return;
            }

            foreach (var choice in Choices)
            {
                choice.ApplyLocalDefaultFolder(next);
            }
        }
    }

    protected override bool IsValid => !string.IsNullOrWhiteSpace(EffectiveName);

    public override void Reset()
    {
        base.Reset();
        ClearOutsideRootConfirmation();
        Name = string.Empty;
        Folder = string.Empty;
        HiddenUnavailableCount = 0;
        NotifySelection();
    }
}

/// <summary>Edits the group name, folder and background idle threshold from the saved service values.</summary>
public sealed class GroupSettingsViewModel : FormViewModel
{
    private int idleCloseMinutes = HarnessHub.Contracts.Branches.BranchSessionLimits.DefaultIdleCloseMinutes;
    private GroupViewModel? loadedGroup;
    private ImportedAvatar? chosenAvatar;
    private bool avatarCleared;
    private bool avatarSubmitted;
    private string? originalAvatarRef;
    private ImageSource? avatarPreview;
    private IReadOnlyList<GroupAvatarCell> avatarCells = [];
    private bool isImporting;
    private int expectedVersion;

    public GroupSettingsViewModel()
    {
        RestoreDefaultAvatarCommand = new RelayCommand(RestoreDefaultAvatar,
            () => HasCustomAvatar && !IsBusy && !IsImporting);
    }

    /// <summary>Where picked pictures are normalized and uploaded; null leaves the avatar buttons disabled.</summary>
    public AvatarStore? Avatars { get; init; }

    /// <summary>The group being edited, for the name placeholder and palette behind the preview.</summary>
    public GroupViewModel? Group => loadedGroup;
    public GroupViewModel? Conversation { get; private set; }
    public bool HasFolderDraft => Conversation?.ViewedWorkspaceBranch is null && Folder != (Group?.Repository ?? string.Empty);

    /// <summary>
    /// The version the draft was opened against. Saving must use this, not the live
    /// <see cref="GroupViewModel.ProjectVersion"/>: a background update (another window's avatar save)
    /// otherwise turns an old draft into a write against the new version and silently overwrites it.
    /// </summary>
    public int ExpectedVersion => expectedVersion;

    internal void SyncExpectedVersion(int version)
    {
        if (version > expectedVersion) expectedVersion = version;
    }

    /// <summary>The group's saved picture, or the draft picture / montage when the dialog changed it.</summary>
    public ImageSource? AvatarPreview
    {
        get => avatarPreview;
        private set
        {
            if (SetProperty(ref avatarPreview, value))
            {
                OnPropertyChanged(nameof(HasCustomAvatar));
                OnPropertyChanged(nameof(AvatarSummary));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Friends for the montage preview (same sorted, capped list the rail shows).</summary>
    public IReadOnlyList<GroupAvatarCell> AvatarCells
    {
        get => avatarCells;
        private set
        {
            if (SetProperty(ref avatarCells, value))
            {
                OnPropertyChanged(nameof(AvatarSummary));
            }
        }
    }

    /// <summary>True while the dialog shows a custom picture (saved or picked); false shows the montage.</summary>
    public bool HasCustomAvatar => !avatarCleared && (chosenAvatar is not null || originalAvatarRef is not null);

    public bool CanPickAvatar => Avatars is not null;

    public bool IsImporting
    {
        get => isImporting;
        private set
        {
            if (SetProperty(ref isImporting, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public ICommand RestoreDefaultAvatarCommand { get; }

    public string AvatarSummary => avatarCleared
        ? Loc.T("Ui.0180")
        : chosenAvatar is not null ? Loc.T("Ui.0181")
        : HasCustomAvatar ? Loc.T("Ui.0182")
        : Loc.T("Ui.0183");

    /// <summary>
    /// The <c>avatar_ref</c> to send: a new reference, "" to clear and fall back to the montage, or null
    /// to keep the saved picture (the field is then omitted).
    /// </summary>
    public string? AvatarChange
    {
        get
        {
            if (chosenAvatar is { } chosen)
            {
                return chosen.AvatarRef == originalAvatarRef ? null : chosen.AvatarRef;
            }

            return avatarCleared && originalAvatarRef is not null ? string.Empty : null;
        }
    }

    /// <summary>Picked by the view's file dialog; decoding and upload run off the UI thread.</summary>
    public async Task PickAvatarAsync(string path)
    {
        if (Avatars is not { } store || IsImporting)
        {
            return;
        }

        IsImporting = true;
        Error = null;
        try
        {
            var imported = await store.ImportAsync(path);
            DiscardUnsavedAvatar();
            chosenAvatar = imported;
            avatarCleared = false;
            AvatarPreview = imported.Image;
            OnPropertyChanged(nameof(HasCustomAvatar));
            OnPropertyChanged(nameof(AvatarSummary));
        }
        catch (AvatarImportException exception)
        {
            Error = exception.Message;
        }
        finally
        {
            IsImporting = false;
        }
    }

    private void RestoreDefaultAvatar()
    {
        DiscardUnsavedAvatar();
        chosenAvatar = null;
        avatarCleared = true;
        AvatarPreview = null;
        OnPropertyChanged(nameof(HasCustomAvatar));
        OnPropertyChanged(nameof(AvatarSummary));
    }

    /// <summary>The draft reference is about to be sent: from now on it may be referenced, so it is never deleted.</summary>
    public void MarkAvatarSubmitted()
    {
        if (chosenAvatar is not null)
        {
            avatarSubmitted = true;
        }
    }

    /// <summary>Removes a picture this dialog created and never sent; a saved or sent picture always stays.</summary>
    public void DiscardUnsavedAvatar()
    {
        if (chosenAvatar is { } chosen && !avatarSubmitted && chosen.AvatarRef != originalAvatarRef)
        {
            Avatars?.DiscardUnsaved(chosen);
        }
    }

    /// <summary>branch-sessions.md §6.3: 5–30 minutes; the choices stay inside the service's range.</summary>
    public int IdleCloseMinutes { get => idleCloseMinutes; set => SetProperty(ref idleCloseMinutes, value); }

    public IReadOnlyList<IdleCloseChoice> IdleCloseChoices { get; } =
        new[] { 5, 10, 15, 20, 30 }.Select(minutes => new IdleCloseChoice(minutes, Loc.F("Ui.0184", minutes))).ToArray();
    private string name = string.Empty;
    private string folder = string.Empty;
    private bool isDirect;
    private bool notifyUnmentionedMembers;

    public bool NotifyUnmentionedMembers
    {
        get => notifyUnmentionedMembers;
        set => SetProperty(ref notifyUnmentionedMembers, value);
    }

    /// <summary>Direct chats have neither group participation settings nor legacy task policies.</summary>
    public bool ShowsPolicies
    {
        get => !isDirect;
        private set => SetProperty(ref isDirect, !value);
    }

    public string Name
    {
        get => name;
        set => SetProperty(ref name, value);
    }

    /// <summary>Empty clears the folder.</summary>
    public string Folder
    {
        get => folder;
        set
        {
            if (SetProperty(ref folder, value)) OnPropertyChanged(nameof(HasFolderDraft));
        }
    }

    private string? folderLockReason;

    /// <summary>
    /// 2026-11-08: the folder is read-only once the conversation has any chat record (or is a task conversation);
    /// the dialog shows this text next to the read-only path. Null = the folder may change.
    /// </summary>
    public string? FolderLockReason
    {
        get => folderLockReason;
        private set
        {
            if (SetProperty(ref folderLockReason, value))
            {
                OnPropertyChanged(nameof(IsFolderLocked));
                OnPropertyChanged(nameof(CanEditFolder));
            }
        }
    }

    public bool IsFolderLocked => FolderLockReason is not null;

    public bool CanEditFolder => FolderLockReason is null;

    /// <summary>Takes the conversation's current lock state (e.g. a message arrived while the dialog was open).</summary>
    public void RefreshFolderLock(GroupViewModel group) => FolderLockReason = group.FolderLockReason;

    protected override bool IsValid => !string.IsNullOrWhiteSpace(Name) && !IsImporting;

    public void Load(GroupViewModel group)
    {
        DiscardUnsavedAvatar();
        if (loadedGroup is { } previous)
        {
            previous.PropertyChanged -= OnGroupChanged;
        }

        Reset();
        Conversation = group;
        group = group.BranchViewSource ?? group;
        loadedGroup = group;
        OnPropertyChanged(nameof(Conversation));
        OnPropertyChanged(nameof(HasFolderDraft));
        group.PropertyChanged += OnGroupChanged;
        expectedVersion = group.ProjectVersion;
        originalAvatarRef = group.AvatarRef;
        chosenAvatar = null;
        avatarCleared = false;
        AvatarPreview = group.AvatarImage;
        AvatarCells = group.AvatarCells;
        OnPropertyChanged(nameof(Group));
        OnPropertyChanged(nameof(HasCustomAvatar));
        OnPropertyChanged(nameof(AvatarSummary));
        Name = group.Name;
        Folder = group.Repository ?? string.Empty;
        FolderLockReason = group.FolderLockReason;
        ShowsPolicies = !group.IsDirect;
        NotifyUnmentionedMembers = group.NotifyUnmentionedMembers;
        IdleCloseMinutes = group.IdleCloseMinutes;
    }

    /// <summary>
    /// The command for this draft: fields equal to the saved group are omitted, and the version is the
    /// baseline from <see cref="Load"/>. The shell validates the folder lock first.
    /// </summary>
    public UpdateProjectCommand BuildUpdateCommand(GroupViewModel group)
    {
        var trimmedName = Name.Trim();
        var folder = Folder.Trim();
        return new UpdateProjectCommand
        {
            ExpectedVersion = expectedVersion,
            Name = trimmedName == group.Name ? null : trimmedName,
            Repository = folder == (group.Repository ?? string.Empty) ? null : folder,
            // branch-sessions.md §11: "切换聊天时同步切换好友会话" is obsolete; groups edit the idle threshold instead.
            IdleCloseMinutes = group.IsDirect || IdleCloseMinutes == group.IdleCloseMinutes ? null : IdleCloseMinutes,
            // Null keeps the saved picture; "" restores the friends montage (2026-11-08).
            AvatarRef = AvatarChange
        };
    }

    /// <summary>Follows the group while the dialog is open: a friend's new picture or a member change redraws the montage.</summary>
    private void OnGroupChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs changed)
    {
        switch (changed.PropertyName)
        {
            case nameof(GroupViewModel.AvatarCells):
                AvatarCells = loadedGroup?.AvatarCells ?? [];
                break;
            case nameof(GroupViewModel.AvatarImage) when chosenAvatar is null && !avatarCleared:
                AvatarPreview = loadedGroup?.AvatarImage;
                break;
        }
    }
}

public sealed record IdleCloseChoice(int Minutes, string Text);

/// <summary>
/// Name + initial role of a new friend. 无角色 is the default and the only choice before the team's
/// role list is read; a role picks the service's explicit permissions, and no role gives the base
/// set (speak + execute). Roles come from the team's role list (角色管理), so custom roles are
/// offered too.
/// </summary>
public abstract class FriendRoleForm : FormViewModel
{
    private string name = string.Empty;

    protected FriendRoleForm(TeamRoleCatalog roles)
    {
        Roles = new RolePicker(roles);
    }

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public RolePicker Roles { get; }

    /// <summary>Service role key; empty string means 无角色.</summary>
    public string Role => Roles.SelectedKey ?? string.Empty;

    protected override bool IsValid => !string.IsNullOrWhiteSpace(Name);

    /// <summary>Starts a fresh attempt (new idempotency key) with the given default name.</summary>
    public void Start(string defaultName)
    {
        Reset();
        Name = defaultName;
        Roles.Sync();
        Roles.Select(string.Empty);
    }
}

/// <summary>"手动添加": a friend without a receiver, connected later through the HTTP API.</summary>
public sealed class AddFriendViewModel(TeamRoleCatalog roles) : FriendRoleForm(roles)
{
}

/// <summary>
/// Edits a friend's avatar, name, role and extra prompt (扩充提示词, stored as responsibilities).
/// Only what changed is sent: switching the role applies the new role's default permissions on the
/// service, so it is confirmed in the dialog first; permissions themselves are never edited here.
/// </summary>
public sealed class EditFriendViewModel : FormViewModel
{
    /// <summary>Same limit as the service's responsibilities.</summary>
    public const int ExtraPromptLimit = 4000;

    private string name = string.Empty;
    private string originalName = string.Empty;
    private string originalRoleKey = string.Empty;
    private string originalRoleName = string.Empty;
    private string currentPermissionSummary = string.Empty;
    private string originalExtraPrompt = string.Empty;
    private string extraPrompt = string.Empty;
    private bool isExtraPromptExpanded;
    private bool isConfirmingRoleChange;
    private Guid agentId;
    private int expectedVersion;
    private string? originalAvatarRef;
    private ImportedAvatar? chosenAvatar;
    private bool avatarCleared;
    private bool avatarSubmitted;
    private ImageSource? avatarPreview;
    private bool isImporting;
    private string initial = string.Empty;
    private Color startColor = Colors.LightSeaGreen;
    private Color endColor = Colors.SkyBlue;

    private ConversationReceiverPickerViewModel? conversationReceiver;

    public ConversationReceiverPickerViewModel? ConversationReceiver
    {
        get => conversationReceiver;
        internal set
        {
            if (conversationReceiver == value) return;
            if (conversationReceiver is { } previous)
            {
                previous.PropertyChanged -= OnReceiverChanged;
                previous.Dispose();
            }
            SetProperty(ref conversationReceiver, value);
            if (value is null) return;
            value.PropertyChanged += OnReceiverChanged;
            _ = value.LoadAsync();
        }
    }

    private void OnReceiverChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationReceiverPickerViewModel.HasDraft))
            OnPropertyChanged(nameof(ConversationReceiver));
    }

    public EditFriendViewModel(TeamRoleCatalog roles)
    {
        ClearAvatarCommand = new RelayCommand(ClearAvatar, () => HasAvatar && !IsBusy && !IsImporting);
        Roles = new RolePicker(roles);
        Roles.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(RolePicker.Selected))
            {
                // Another role means another explanation: the confirmation starts over.
                IsConfirmingRoleChange = false;
                OnPropertyChanged(nameof(RoleChange));
                OnPropertyChanged(nameof(IsRoleChanged));
                OnPropertyChanged(nameof(RoleChangeNotice));
                OnPropertyChanged(nameof(ExtraPromptCaption));
            }
        };
    }

    /// <summary>The team's roles; the friend's current one is selected when the dialog opens.</summary>
    public RolePicker Roles { get; }

    /// <summary>The <c>role</c> to send: the newly picked key, or null to keep the current role.</summary>
    public string? RoleChange => Roles.SelectedKey is { } key && key != originalRoleKey ? key : null;

    public bool IsRoleChanged => RoleChange is not null;

    /// <summary>One sentence on what switching does to effective permissions; there is no permission editor here.</summary>
    public string? RoleChangeNotice
    {
        get
        {
            if (!IsRoleChanged || Roles.Selected is not { } role)
            {
                return null;
            }

            var nextPermissions = role.Key.Length == 0 ? PermissionNames.BaseRolePermissions : role.Permissions;
            var next = PermissionSets.Summary(nextPermissions);
            if (next != currentPermissionSummary)
            {
                return Loc.F("Ui.0186", currentPermissionSummary, next);
            }

            return role.Key.Length == 0
                ? Loc.F("Ui.RoleClearNotice", next)
                : Loc.F("Ui.0185", next, role.DisplayName);
        }
    }

    /// <summary>The first 保存 after switching roles arms the confirmation; the second one saves.</summary>
    public bool IsConfirmingRoleChange
    {
        get => isConfirmingRoleChange;
        private set
        {
            if (SetProperty(ref isConfirmingRoleChange, value))
            {
                OnPropertyChanged(nameof(SaveText));
            }
        }
    }

    public string SaveText => IsConfirmingRoleChange ? Loc.T("Ui.0187") : Loc.T("Common.Save");

    /// <summary>Extra prompt for this friend only, sent to the Harness after the role prompt.</summary>
    public string ExtraPrompt
    {
        get => extraPrompt;
        set
        {
            if (SetProperty(ref extraPrompt, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(ExtraPromptSummary));
                OnPropertyChanged(nameof(ExtraPromptCounter));
                OnPropertyChanged(nameof(ExtraPromptAccessibleName));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Collapsed every time the dialog opens, whether or not something is written.</summary>
    public bool IsExtraPromptExpanded
    {
        get => isExtraPromptExpanded;
        set => SetProperty(ref isExtraPromptExpanded, value);
    }

    public string ExtraPromptSummary
    {
        get
        {
            var text = ExtraPrompt.Trim().ReplaceLineEndings(" ");
            if (text.Length == 0) return Loc.T("Ui.0188");
            var preview = new System.Globalization.StringInfo(text);
            return preview.LengthInTextElements <= 48 ? text : preview.SubstringByTextElements(0, 48) + "…";
        }
    }

    public string ExtraPromptCounter => $"{ExtraPrompt.Length} / {ExtraPromptLimit}";

    public string ExtraPromptAccessibleName => Loc.F("Ui.0190", ExtraPromptSummary);

    public string ExtraPromptCaption => Loc.F("Ui.0191", Roles.Selected?.DisplayName ?? originalRoleName);

    /// <summary>The <c>responsibilities</c> to send: the edited text ("" clears), or null when unchanged.</summary>
    public string? ResponsibilitiesChange => ExtraPrompt == originalExtraPrompt ? null : ExtraPrompt;

    protected override bool ReadyToSubmit()
    {
        if (IsRoleChanged && !IsConfirmingRoleChange)
        {
            IsConfirmingRoleChange = true;
            return false;
        }

        return true;
    }

    /// <summary>Where picked pictures are normalized and stored; null leaves the avatar buttons disabled.</summary>
    public AvatarStore? Avatars { get; init; }

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string Initial
    {
        get => initial;
        private set => SetProperty(ref initial, value);
    }

    public Color StartColor
    {
        get => startColor;
        private set => SetProperty(ref startColor, value);
    }

    public Color EndColor
    {
        get => endColor;
        private set => SetProperty(ref endColor, value);
    }

    /// <summary>What the friend will look like after saving: the draft picture, or null for the initial.</summary>
    public ImageSource? AvatarPreview
    {
        get => avatarPreview;
        private set
        {
            if (SetProperty(ref avatarPreview, value))
            {
                OnPropertyChanged(nameof(HasAvatar));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasAvatar => AvatarPreview is not null || (!avatarCleared && chosenAvatar is null && originalAvatarRef is not null);

    public bool CanPickAvatar => Avatars is not null;

    /// <summary>A picked picture is being decoded and stored; saving waits for it.</summary>
    public bool IsImporting
    {
        get => isImporting;
        private set
        {
            if (SetProperty(ref isImporting, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public ICommand ClearAvatarCommand { get; }

    /// <summary>
    /// The <c>avatar_ref</c> to send: a new reference, "" to clear, or null to leave the saved avatar
    /// alone (the field is then omitted and the service keeps it).
    /// </summary>
    public string? AvatarChange
    {
        get
        {
            if (chosenAvatar is { } chosen)
            {
                return chosen.AvatarRef == originalAvatarRef ? null : chosen.AvatarRef;
            }

            return avatarCleared && originalAvatarRef is not null ? string.Empty : null;
        }
    }

    public void Load(MemberViewModel friend)
    {
        DiscardUnsavedAvatar();
        Reset();
        agentId = friend.AgentId ?? Guid.Empty;
        expectedVersion = friend.Version ?? 0;
        originalName = Name = friend.Name;
        Initial = friend.Initial;
        StartColor = friend.StartColor;
        EndColor = friend.EndColor;
        originalAvatarRef = friend.AvatarRef;
        chosenAvatar = null;
        avatarCleared = false;
        avatarSubmitted = false;
        IsImporting = false;
        AvatarPreview = friend.AvatarImage;
        OnPropertyChanged(nameof(HasAvatar));

        TakeRole(friend);
        Roles.Sync();
        Roles.Select(friend.RoleKey);
        originalExtraPrompt = friend.Responsibilities ?? string.Empty;
        ExtraPrompt = originalExtraPrompt;
        IsExtraPromptExpanded = false;
        IsConfirmingRoleChange = false;
        RaiseRoleChange();
    }

    private void TakeRole(MemberViewModel friend)
    {
        originalRoleKey = friend.RoleKey ?? string.Empty;
        originalRoleName = friend.Role;
        currentPermissionSummary = PermissionSets.Summary(friend.PermissionKeys);
        Roles.SetRetained(originalRoleKey.Length > 0
            ? new RoleOption(originalRoleKey, originalRoleName, string.Empty, friend.PermissionKeys)
            : null);
    }

    private void RaiseRoleChange()
    {
        OnPropertyChanged(nameof(RoleChange));
        OnPropertyChanged(nameof(IsRoleChanged));
        OnPropertyChanged(nameof(RoleChangeNotice));
        OnPropertyChanged(nameof(ExtraPromptCaption));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>After a version conflict: takes the service's latest version and keeps what the user typed and picked.</summary>
    public void Refresh(MemberViewModel fresh)
    {
        expectedVersion = fresh.Version ?? 0;
        if (Name.Trim() == originalName) Name = fresh.Name;
        originalName = fresh.Name;
        ResetKey();
        originalAvatarRef = fresh.AvatarRef;

        // Fields the user did not touch follow the latest version; touched ones keep the draft.
        var roleUntouched = Roles.SelectedKey == originalRoleKey;
        var promptUntouched = ExtraPrompt == originalExtraPrompt;
        TakeRole(fresh);
        Roles.Sync();
        originalExtraPrompt = fresh.Responsibilities ?? string.Empty;
        if (roleUntouched)
        {
            Roles.Select(fresh.RoleKey);
        }

        if (promptUntouched)
        {
            ExtraPrompt = originalExtraPrompt;
        }

        IsConfirmingRoleChange = false;
        RaiseRoleChange();
        if (chosenAvatar is null && !avatarCleared)
        {
            AvatarPreview = fresh.AvatarImage;
        }

        OnPropertyChanged(nameof(HasAvatar));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// Normalizes and stores the picked file, then shows it as the draft. Only the draft changes: the
    /// friend keeps the saved avatar until 保存 succeeds. Problems are shown on the dialog's error line.
    /// </summary>
    public async Task PickAvatarAsync(string path)
    {
        if (Avatars is not { } store || IsBusy || IsImporting)
        {
            return;
        }

        IsImporting = true;
        Error = null;
        try
        {
            var imported = await store.ImportAsync(path);
            DiscardUnsavedAvatar();
            chosenAvatar = imported;
            avatarSubmitted = false;
            avatarCleared = false;
            AvatarPreview = imported.Image;
            OnPropertyChanged(nameof(HasAvatar));
        }
        catch (AvatarImportException exception)
        {
            Error = exception.Message;
        }
        finally
        {
            IsImporting = false;
        }
    }

    private void ClearAvatar()
    {
        DiscardUnsavedAvatar();
        chosenAvatar = null;
        avatarCleared = true;
        AvatarPreview = null;
        OnPropertyChanged(nameof(HasAvatar));
    }

    /// <summary>The draft reference is about to be sent: from now on it may be referenced, so it is never deleted.</summary>
    public void MarkAvatarSubmitted()
    {
        if (chosenAvatar is not null)
        {
            avatarSubmitted = true;
        }
    }

    /// <summary>
    /// Called when the dialog closes or the draft picture is replaced: a file this dialog created and never
    /// sent to the service is removed. Anything that was sent (even if the save failed) stays.
    /// </summary>
    public void DiscardUnsavedAvatar()
    {
        if (chosenAvatar is { } chosen && !avatarSubmitted && chosen.AvatarRef != originalAvatarRef)
        {
            Avatars?.DiscardUnsaved(chosen);
        }
    }

    public Guid AgentId => agentId;

    public int ExpectedVersion => expectedVersion;

    internal bool HasProfileEdits => Name.Trim() != originalName || AvatarChange is not null
        || RoleChange is not null || ResponsibilitiesChange is not null;

    // Profile and model requests are independent. If the second fails, retry only the unsaved fields.
    internal void AcceptProfile(AgentAdminView saved)
    {
        expectedVersion = saved.Version;
        originalName = saved.Name;
        originalAvatarRef = saved.AvatarRef;
        originalRoleKey = saved.Role;
        originalRoleName = saved.RoleDisplayName ?? saved.Role;
        currentPermissionSummary = PermissionSets.Summary(saved.Permissions);
        Roles.SetRetained(originalRoleKey.Length > 0
            ? new RoleOption(originalRoleKey, originalRoleName, string.Empty, saved.Permissions)
            : null);
        Roles.Sync();
        Roles.Select(originalRoleKey);
        originalExtraPrompt = saved.Responsibilities;
        IsConfirmingRoleChange = false;
        RaiseRoleChange();
        ResetKey();
    }

    internal void SyncExpectedVersion(int version)
    {
        if (version > expectedVersion) expectedVersion = version;
    }

    protected override bool IsValid => !string.IsNullOrWhiteSpace(Name) && agentId != Guid.Empty && expectedVersion > 0 && !IsImporting
        && ExtraPrompt.Length <= ExtraPromptLimit;
}
