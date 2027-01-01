using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

public sealed record CloneRoleChoice(string RoleKey, string DisplayName, string? Prompt)
{
    /// <summary>The first choice: no role, no role prompt. The empty key is the clone contract's explicit no-role value.</summary>
    public static CloneRoleChoice NoRole { get; } = new(string.Empty, string.Empty, string.Empty);

    public bool IsNoRole => RoleKey.Length == 0;

    public string DisplayLabel => IsNoRole
        ? Loc.T("Ui.0090")
        : string.Equals(DisplayName, RoleKey, StringComparison.OrdinalIgnoreCase)
            ? DisplayName
            : $"{DisplayName} ({RoleKey})";

    public override string ToString() => DisplayLabel;
}

public sealed record CloneModelChoice(string? Provider, string? ModelId, IReadOnlyList<string> Efforts,
    IReadOnlyList<string> ServiceTiers, string? SourceTag = null, string? DefaultServiceTier = null)
{
    public bool IsNativeDefault => string.IsNullOrWhiteSpace(ModelId);

    public string DisplayLabel => IsNativeDefault
        ? Loc.T("Member.0005")
        : string.IsNullOrWhiteSpace(Provider) ? ModelId! : $"{Provider} / {ModelId}";

    internal string? Harness { get; init; }
    public string Brand => ModelPickerRowState.ResolveBrand(Provider, ModelId ?? string.Empty, Harness);
    public string Title => IsNativeDefault ? DisplayLabel : ModelLabel.Of(Provider, ModelLabel.PickerTitle(ModelId!));
    public string Label => Subtitle;
    public string Subtitle => SourceTag is { Length: > 0 } ? $"{DisplayLabel} · {SourceTag}" : DisplayLabel;

    public override string ToString() => Subtitle;
}

public sealed record CloneSpeedChoice(string? Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>ViewModel for cloning a friend with branch-scoped effective defaults and editable overrides.</summary>
public sealed class CloneFriendViewModel : ObservableObject, IModelEffortEditor
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Guid? teamId;
    private readonly MemberViewModel sourceMember;
    private readonly Guid branchId;
    private readonly long expectedBranchRevision;
    private readonly Func<FriendCloneResult, Task>? onCreated;

    private sealed record Draft(string Name, string Prompt, string? Role, string? Provider, string? Model, string? Effort, string? Speed);
    private Draft? defaults;
    private readonly long generation;
    private readonly Guid? sourceMembershipId;
    private long loadSequence;
    private FriendClonePreviewView? preview;
    internal GroupViewModel? Group { get; set; }
    private bool isLoading = true;
    private bool isCreating;
    private string? error;
    private string name = string.Empty;
    private string prompt = string.Empty;
    private IReadOnlyList<CloneRoleChoice> roles = [];
    private CloneRoleChoice? selectedRole;
    private IReadOnlyList<CloneModelChoice> models = [];
    private CloneModelChoice? selectedModel;
    private IReadOnlyList<string> effortOptions = [];
    private string? selectedEffort;
    private IReadOnlyList<CloneSpeedChoice> speedOptions = [];
    private CloneSpeedChoice? selectedSpeed;
    private string? attemptIdentity;
    private string? attemptKey;

    public CloneFriendViewModel(
        ServiceGateway gateway,
        Guid projectId,
        Guid? teamId,
        MemberViewModel sourceMember,
        Guid branchId,
        long expectedBranchRevision,
        string branchTitle,
        Func<FriendCloneResult, Task>? onCreated = null)
    {
        this.gateway = gateway;
        generation = gateway.Generation;
        sourceMembershipId = sourceMember.MembershipId;
        this.projectId = projectId;
        this.teamId = teamId;
        this.sourceMember = sourceMember;
        this.branchId = branchId;
        this.expectedBranchRevision = expectedBranchRevision;
        this.onCreated = onCreated;
        BranchTitle = branchTitle;

        ObserveLanguage();
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsLoading && !IsCreating && TargetError is null);
        ResetCommand = new RelayCommand(Reset, () => HasChanges && CanEditSelection);
        CreateCommand = new RelayCommand(() => _ = CreateAsync(), () => CanCreate);
    }

    public MemberViewModel SourceMember => sourceMember;
    public string SourceName => preview?.SourceName ?? sourceMember.Name;
    public string BranchTitle { get; }
    public string HeaderSubtitle => Loc.F("Member.0006", SourceName, BranchTitle);

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                UpdateActions();
            }
        }
    }

    public bool IsCreating
    {
        get => isCreating;
        private set
        {
            if (SetProperty(ref isCreating, value))
            {
                OnPropertyChanged(nameof(CreateButtonText));
                UpdateActions();
            }
        }
    }

    public string CreateButtonText => IsCreating ? Loc.T("Member.0007") : Loc.T("Member.0008");

    public string? Error
    {
        get => TargetError ?? error;
        private set
        {
            if (SetProperty(ref error, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public string Name
    {
        get => name;
        set
        {
            if (!SetProperty(ref name, value)) return;
            OnPropertyChanged(nameof(Initial));
            OnPropertyChanged(nameof(NameError));
            OnPropertyChanged(nameof(CanCreate));
            DraftChanged();
        }
    }

    public string Initial => Name.Trim() is { Length: > 0 } text
        ? StringInfo.GetNextTextElement(text).ToUpperInvariant() : "?";

    public string? NameError
    {
        get
        {
            if (preview is null) return null;
            var value = Name.Trim();
            if (value.Length == 0) return Loc.T("Clone.NameRequired");
            var key = value.Normalize().ToUpperInvariant();
            return (!preview.NameAvailable && key == preview.DefaultName.Trim().Normalize().ToUpperInvariant())
                || Group?.Members.Any(member => member.Name.Trim().Normalize().ToUpperInvariant() == key) == true
                ? Loc.T("Clone.DuplicateName") : null;
        }
    }

    public string Prompt
    {
        get => prompt;
        set
        {
            if (!SetProperty(ref prompt, value)) return;
            OnPropertyChanged(nameof(EffectivePromptSummary));
            DraftChanged();
        }
    }

    public bool PromptOverrideAllowed => preview?.PromptOverrideAllowed ?? true;
    public string PromptHint => PromptOverrideAllowed
        ? Loc.T("Member.0009")
        : Loc.T("Member.0010");

    public IReadOnlyList<CloneRoleChoice> Roles
    {
        get => roles;
        private set => SetProperty(ref roles, value);
    }

    public CloneRoleChoice? SelectedRole
    {
        get => selectedRole;
        set
        {
            if (value is not null && Roles.Contains(value) && SetProperty(ref selectedRole, value))
            {
                OnPropertyChanged(nameof(RolePromptText));
                DraftChanged();
                OnPropertyChanged(nameof(HasRolePrompt));
                OnPropertyChanged(nameof(EffectivePromptSummary));
            }
        }
    }

    public string? RolePromptText => SelectedRole is { } role ? role.Prompt : preview?.RolePrompt;
    public bool HasRolePrompt => !string.IsNullOrWhiteSpace(RolePromptText);

    public IReadOnlyList<CloneModelChoice> Models
    {
        get => models;
        private set
        {
            if (SetProperty(ref models, value)) OnPropertyChanged(nameof(HasModels));
        }
    }

    public CloneModelChoice? SelectedModel
    {
        get => selectedModel;
        set
        {
            if (value is null || !Models.Contains(value) || !SetProperty(ref selectedModel, value)) return;
            UpdateModelTuningOptions();
            TuningChanged();
        }
    }

    public IReadOnlyList<string> EffortOptions
    {
        get => effortOptions;
        private set
        {
            if (SetProperty(ref effortOptions, value)) OnPropertyChanged(nameof(HasEffortOptions));
        }
    }

    public bool HasEffortOptions => EffortOptions.Count > 0;

    public string? SelectedEffort
    {
        get => selectedEffort;
        set { if (SetProperty(ref selectedEffort, value)) TuningChanged(); }
    }

    public IReadOnlyList<CloneSpeedChoice> SpeedOptions
    {
        get => speedOptions;
        private set
        {
            if (SetProperty(ref speedOptions, value)) OnPropertyChanged(nameof(HasSpeedOptions));
        }
    }

    public bool HasSpeedOptions => SpeedOptions.Count > 0;

    public CloneSpeedChoice? SelectedSpeed
    {
        get => selectedSpeed;
        set { if (SetProperty(ref selectedSpeed, value)) TuningChanged(); }
    }

    public bool HasModels => Models.Count > 0;
    public bool CanEditSelection => !IsLoading && !IsCreating && preview is not null;
    public ModelPickerRowState? Row
    {
        get
        {
            if (SelectedModel?.ModelId is not { } id || (!HasEffortOptions && !HasSpeedOptions)) return null;
            var efforts = EffortOptions.Select(value => new RouteEffortChoice(value, value == SelectedEffort)).ToArray();
            var speed = SelectedSpeed?.Value is { } tier
                ? new RouteServiceTierChoice(tier, ModelSpeedPresentation.Name(tier),
                    Loc.F("Settings.FriendModelSpeedHint", ModelSpeedPresentation.Name(NextSpeed()?.Value)), true, false)
                : null;
            return new ModelPickerRowState(sourceMembershipId.GetValueOrDefault(), id, SelectedModel.Provider,
                sourceMember.HarnessName, efforts, speed, CanEditSelection) { SpeedAvailable = SpeedOptions.Count > 1 };
        }
    }

    private CloneSpeedChoice? NextSpeed() => SpeedOptions.SkipWhile(option => option != SelectedSpeed)
        .Skip(1).FirstOrDefault() ?? SpeedOptions.FirstOrDefault();

    void IModelEffortEditor.CycleSpeed()
    {
        if (CanEditSelection && SpeedOptions.Count > 1) SelectedSpeed = NextSpeed();
    }

    void IModelEffortEditor.SelectEffort(string value)
    {
        if (CanEditSelection && EffortOptions.Contains(value)) SelectedEffort = value;
    }

    private void TuningChanged()
    {
        OnPropertyChanged(nameof(Row));
        DraftChanged();
    }

    private void DraftChanged()
    {
        OnPropertyChanged(nameof(HasChanges));
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateActions()
    {
        OnPropertyChanged(nameof(CanEditSelection));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(Row));
        CommandManager.InvalidateRequerySuggested();
    }

    private Draft Capture() => new(Name, Prompt, SelectedRole?.RoleKey, SelectedModel?.Provider, SelectedModel?.ModelId,
        SelectedEffort, SelectedSpeed?.Value);

    public bool HasChanges => defaults is not null && defaults != Capture();

    private void Reset()
    {
        if (CanEditSelection && defaults is not null)
        {
            Error = null;
            Restore(defaults);
        }
    }

    private void Restore(Draft draft)
    {
        Name = draft.Name;
        if (PromptOverrideAllowed) Prompt = draft.Prompt;
        if (Roles.FirstOrDefault(role => role.RoleKey == draft.Role) is { } role) SelectedRole = role;
        else Error = Loc.T("Chat.0386");
        if (Models.FirstOrDefault(model => model.Provider == draft.Provider && model.ModelId == draft.Model) is { } model)
        {
            SelectedModel = model;
            if (draft.Effort is not null && EffortOptions.Contains(draft.Effort)) SelectedEffort = draft.Effort;
            if (SpeedOptions.FirstOrDefault(speed => speed.Value == draft.Speed) is { } speed) SelectedSpeed = speed;
        }
        if (SelectedModel?.ModelId != draft.Model || SelectedModel?.Provider != draft.Provider
            || SelectedEffort != draft.Effort || SelectedSpeed?.Value != draft.Speed)
            Error = Loc.T("Chat.0386");
    }

    public string PermissionsSummary => preview is { Permissions.Count: > 0 }
        ? string.Join(" · ", preview.Permissions)
        : Loc.T("Member.0011");

    public bool ShowThoughts => preview?.ShowThoughts ?? sourceMember.ShowThoughts;
    public IReadOnlyList<string> Warnings => preview?.Warnings ?? [];
    public bool HasWarnings => Warnings.Count > 0;
    public string WarningsText => string.Join(Environment.NewLine, Warnings);

    public string EffectivePromptSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(RolePromptText)) parts.Add(Loc.F("Member.0012", RolePromptText!.Trim()));
            if (!string.IsNullOrWhiteSpace(Prompt)) parts.Add(Loc.F("Member.0013", Prompt.Trim()));
            return parts.Count > 0 ? string.Join(Environment.NewLine + Environment.NewLine, parts) : Loc.T("Member.0014");
        }
    }

    private string? TargetError => gateway.Generation != generation ||
        Group is { } group && (group.Branches?.ViewedBranchId != branchId || group.Branches.BranchRevision != expectedBranchRevision)
        ? Loc.T("Member.0023")
        : Group is { } owner && (!owner.CanCloneMember(sourceMember) || owner.FindCurrentMember(sourceMember)?.MembershipId != sourceMembershipId)
            ? Loc.T("Member.0024") : null;

    internal void RecheckTarget()
    {
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(NameError));
        UpdateActions();
    }

    public bool CanCreate => CanEditSelection && TargetError is null && NameError is null;

    public FriendCloneResult? CreatedResult { get; private set; }
    public event Action<FriendCloneResult>? Cloned;

    public ICommand RefreshCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand CreateCommand { get; }

    public async Task LoadAsync()
    {
        if (IsCreating) return;
        var sequence = ++loadSequence;
        if (sourceMembershipId is not { } membershipId)
        {
            IsLoading = false;
            Error = Loc.T("Member.0015");
            return;
        }

        IsLoading = true;
        Error = null;
        try
        {
            var query = new FriendClonePreviewQuery
            {
                SourceMembershipId = membershipId,
                BranchId = branchId,
                ExpectedBranchRevision = expectedBranchRevision
            };
            FriendClonePreviewView loadedPreview;
            try
            {
                loadedPreview = await gateway.AdminAsync(admin => admin.GetFriendClonePreviewAsync(projectId, query));
            }
            catch (NotSupportedException)
            {
                loadedPreview = await gateway.QueryAsync((queries, token) => queries.GetFriendClonePreviewAsync(projectId, query, token), CancellationToken.None);
            }

            if (sequence != loadSequence || TargetError is not null) return;
            if (loadedPreview.SourceAgentId != sourceMember.AgentId)
            {
                Error = Loc.T("Member.0024");
                return;
            }

            TeamRolesResult? rolesResult = null;
            if (teamId is { } tid)
            {
                try { rolesResult = await gateway.AdminAsync(admin => admin.GetTeamRolesAsync(tid)); }
                catch { /* Fall back to the preview role alone. */ }
            }

            if (sequence != loadSequence || TargetError is not null) return;
            RouteModelSettingsView? modelSettings = null;
            try { modelSettings = await gateway.AdminAsync(admin => admin.GetRouteModelSettingsAsync(projectId, membershipId, branchId)); }
            catch { /* Fall back to the preview model selection. */ }

            if (sequence != loadSequence || TargetError is not null) return;
            if (modelSettings is not null && (modelSettings.ProjectId != projectId || modelSettings.MembershipId != membershipId
                || modelSettings.AgentId != loadedPreview.SourceAgentId || modelSettings.BranchId != branchId))
                modelSettings = null;

            var edits = HasChanges ? Capture() : null;
            preview = loadedPreview;
            ApplyPreview(loadedPreview, rolesResult, modelSettings);
            defaults = Capture();
            if (edits is not null) Restore(edits);
            // Changing the preview also changes these derived fields. Keep the directory,
            // branch metadata and command bindings intact on model refresh.
            OnPropertyChanged(nameof(SourceName));
            OnPropertyChanged(nameof(HeaderSubtitle));
            OnPropertyChanged(nameof(NameError));
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(PromptOverrideAllowed));
            OnPropertyChanged(nameof(PromptHint));
            OnPropertyChanged(nameof(PermissionsSummary));
            OnPropertyChanged(nameof(ShowThoughts));
            OnPropertyChanged(nameof(Warnings));
            OnPropertyChanged(nameof(WarningsText));
            OnPropertyChanged(nameof(HasWarnings));
        }
        catch (Exception exception)
        {
            if (sequence == loadSequence) Error = DescribeCloneError(exception);
        }
        finally
        {
            if (sequence == loadSequence) IsLoading = false;
        }
    }

    private void ApplyPreview(FriendClonePreviewView loaded, TeamRolesResult? rolesResult, RouteModelSettingsView? modelSettings)
    {
        Name = loaded.DefaultName;
        Prompt = loaded.AgentPreferences ?? string.Empty;

        var sourceRoleKey = string.IsNullOrWhiteSpace(loaded.Role) ? string.Empty : loaded.Role;
        var roleChoices = new List<CloneRoleChoice> { CloneRoleChoice.NoRole };
        roleChoices.AddRange((rolesResult?.Roles ?? [])
            .Where(role => !string.IsNullOrWhiteSpace(role.RoleKey))
            .Select(role => new CloneRoleChoice(role.RoleKey, role.DisplayName, role.Prompt)));
        if (sourceRoleKey.Length > 0
            && !roleChoices.Any(role => string.Equals(role.RoleKey, sourceRoleKey, StringComparison.Ordinal)))
        {
            roleChoices.Insert(1, new CloneRoleChoice(sourceRoleKey, loaded.RoleDisplayName ?? sourceRoleKey, loaded.RolePrompt));
        }
        Roles = roleChoices;
        SelectedRole = roleChoices.FirstOrDefault(role => string.Equals(role.RoleKey, sourceRoleKey, StringComparison.Ordinal))
            ?? CloneRoleChoice.NoRole;

        var modelChoices = new List<CloneModelChoice>();
        var supportsServiceTiers = modelSettings?.Supported == true;
        var catalogModels = modelSettings?.Catalog?.Models ?? [];
        foreach (var option in catalogModels)
        {
            var orderedEfforts = RouteModelPickerViewModel.OrderEfforts(option.ReasoningEfforts, effort => effort);
            var availableTiers = supportsServiceTiers ? ModelSpeedPresentation.AvailableModes(option) : [];
            modelChoices.Add(new CloneModelChoice(option.Provider, option.ModelId, orderedEfforts,
                availableTiers, DefaultServiceTier: option.DefaultServiceTier));
        }
        if (loaded.Model is { ModelId: { Length: > 0 } currentModelId })
        {
            var matchIndex = modelChoices.FindIndex(item =>
                string.Equals(item.ModelId, currentModelId, StringComparison.Ordinal)
                && (item.Provider is null || loaded.Model.Provider is null || string.Equals(item.Provider, loaded.Model.Provider, StringComparison.Ordinal)));
            var sourceLabel = loaded.Model.Source switch
            {
                RouteModelSources.Override => Loc.T("Member.0016"),
                RouteModelSources.Connector => Loc.T("Member.0017"),
                _ => Loc.T("Member.0018")
            };
            if (matchIndex >= 0)
            {
                var found = modelChoices[matchIndex];
                modelChoices[matchIndex] = found with { Provider = found.Provider ?? loaded.Model.Provider, SourceTag = sourceLabel };
            }
            else
            {
                var efforts = string.IsNullOrWhiteSpace(loaded.Model.ReasoningEffort) ? Array.Empty<string>() : [loaded.Model.ReasoningEffort!];
                var tiers = string.IsNullOrWhiteSpace(loaded.Model.ServiceTier) ? Array.Empty<string>() : [loaded.Model.ServiceTier!];
                modelChoices.Insert(0, new CloneModelChoice(loaded.Model.Provider, currentModelId, efforts, tiers, sourceLabel));
            }
        }
        if (loaded.Model?.ModelId is not { Length: > 0 } && !modelChoices.Any(item => item.IsNativeDefault))
        {
            modelChoices.Insert(0, new CloneModelChoice(null, null, [], [], Loc.T("Member.0019")));
        }

        Models = modelChoices.Select(option => option with { Harness = sourceMember.HarnessName }).ToArray();
        SelectedEffort = null;
        SelectedSpeed = null;
        SelectedModel = Models.FirstOrDefault(model => model.SourceTag is not null) ?? Models.First();
        ApplyInitialTuningFromPreview(loaded.Model);
    }

    private void ApplyInitialTuningFromPreview(RouteModelEffectiveSelection? selection)
    {
        if (selection is null) return;
        if (!string.IsNullOrWhiteSpace(selection.ReasoningEffort))
        {
            if (!EffortOptions.Contains(selection.ReasoningEffort, StringComparer.Ordinal))
                EffortOptions = RouteModelPickerViewModel.OrderEfforts(EffortOptions.Concat([selection.ReasoningEffort!]), effort => effort);
            SelectedEffort = selection.ReasoningEffort;
        }
        if (!string.IsNullOrWhiteSpace(selection.ServiceTier))
        {
            if (!SpeedOptions.Any(item => string.Equals(item.Value, selection.ServiceTier, StringComparison.Ordinal)))
                SpeedOptions = SpeedOptions.Concat([new CloneSpeedChoice(selection.ServiceTier, FormatSpeed(selection.ServiceTier!))]).ToArray();
            SelectedSpeed = SpeedOptions.FirstOrDefault(item => string.Equals(item.Value, selection.ServiceTier, StringComparison.Ordinal));
        }
    }

    private void UpdateModelTuningOptions()
    {
        if (SelectedModel is not { } model)
        {
            EffortOptions = [];
            SelectedEffort = null;
            SpeedOptions = [];
            SelectedSpeed = null;
            return;
        }

        var orderedEfforts = RouteModelPickerViewModel.OrderEfforts(model.Efforts, effort => effort);
        EffortOptions = orderedEfforts;
        SelectedEffort = SelectedEffort is { } existing && orderedEfforts.Contains(existing, StringComparer.Ordinal)
            ? existing
            : orderedEfforts.FirstOrDefault();

        var speeds = model.ServiceTiers.Count > 0
            ? model.ServiceTiers.Select(tier => new CloneSpeedChoice(tier, FormatSpeed(tier))).ToArray()
            : [];
        SpeedOptions = speeds;
        SelectedSpeed = ResolveSelectedSpeed(speeds, SelectedSpeed?.Value, model.DefaultServiceTier);
    }

    private static CloneSpeedChoice? ResolveSelectedSpeed(IReadOnlyList<CloneSpeedChoice> speeds, string? previousTier, string? defaultTier)
    {
        if (speeds.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(previousTier)
            && speeds.FirstOrDefault(item => string.Equals(item.Value, previousTier, StringComparison.Ordinal)) is { } preserved)
        {
            return preserved;
        }
        if (!string.IsNullOrWhiteSpace(defaultTier)
            && speeds.FirstOrDefault(item => string.Equals(item.Value, defaultTier, StringComparison.Ordinal)) is { } modelDefault)
        {
            return modelDefault;
        }
        return speeds.FirstOrDefault(item => string.Equals(item.Value, ModelServiceTiers.Standard, StringComparison.Ordinal))
            ?? speeds[0];
    }

    private static string FormatSpeed(string tier) => tier switch
    {
        ModelServiceTiers.Fast => Loc.T("Member.0020"),
        ModelServiceTiers.Ultrafast => Loc.T("Member.0021"),
        ModelServiceTiers.Standard => Loc.T("Member.0022"),
        _ => tier
    };

    private async Task CreateAsync()
    {
        if (!CanCreate || preview is null || sourceMembershipId is not { } membershipId) return;

        var trimmedName = Name.Trim();
        var trimmedPrompt = Prompt.Trim();
        string? promptValue = string.IsNullOrEmpty(trimmedPrompt)
            ? (!string.IsNullOrWhiteSpace(preview.AgentPreferences) ? string.Empty : null)
            : trimmedPrompt;
        var reasoningEffort = SelectedEffort is null
            || (SelectedEffort.Length == 0 && !EffortOptions.Contains(string.Empty, StringComparer.Ordinal))
            ? null
            : SelectedEffort;
        var modelValue = SelectedModel is { IsNativeDefault: false, ModelId: { Length: > 0 } modelId }
            ? new FriendCloneModel
            {
                Provider = SelectedModel.Provider,
                ModelId = modelId,
                ReasoningEffort = reasoningEffort,
                ServiceTier = string.IsNullOrWhiteSpace(SelectedSpeed?.Value) ? null : SelectedSpeed.Value
            }
            : null;

        var command = new CreateFriendCloneCommand
        {
            SourceMembershipId = membershipId,
            BranchId = branchId,
            ExpectedBranchRevision = expectedBranchRevision,
            Name = trimmedName,
            // Explicitly send the empty key for 无: omitting role (null) inherits the source role.
            Role = SelectedRole?.RoleKey ?? string.Empty,
            Prompt = PromptOverrideAllowed ? promptValue : null,
            Model = modelValue
        };

        var identity = JsonSerializer.Serialize(command);
        if (attemptIdentity != identity || attemptKey is null)
        {
            attemptIdentity = identity;
            attemptKey = "friend-clone-" + Guid.NewGuid().ToString("N");
        }
        var options = new CommandOptions { IdempotencyKey = attemptKey };

        IsCreating = true;
        Error = null;
        try
        {
            CommandResult<FriendCloneResult> result;
            try
            {
                result = await gateway.AdminAsync(admin => admin.CreateFriendCloneAsync(projectId, command, options));
            }
            catch (NotSupportedException)
            {
                result = await gateway.CommandAsync(commands => commands.CreateFriendCloneAsync(projectId, command, options));
            }

            CreatedResult = result.Data;
            if (onCreated is not null) await onCreated(result.Data);
            Cloned?.Invoke(result.Data);
        }
        catch (Exception exception)
        {
            Error = DescribeCloneError(exception);
        }
        finally
        {
            IsCreating = false;
        }
    }

    private static string DescribeCloneError(Exception exception) => exception switch
    {
        HarnessHubBusinessException { Code: BusinessErrorCodes.BranchConflict } =>
            Loc.T("Member.0023"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound } =>
            Loc.T("Member.0024"),
        HarnessHubBusinessException business => business.Message,
        _ => UiError.From(exception).Message
    };
}
