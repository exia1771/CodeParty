using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

public sealed record CloneRoleChoice(string RoleKey, string DisplayName, string? Prompt)
{
    public string DisplayLabel => string.Equals(DisplayName, RoleKey, StringComparison.OrdinalIgnoreCase)
        ? DisplayName
        : $"{DisplayName} ({RoleKey})";

    public override string ToString() => DisplayLabel;
}

public sealed record CloneModelChoice(string? Provider, string? ModelId, IReadOnlyList<string> Efforts,
    IReadOnlyList<string> ServiceTiers, string? SourceTag = null)
{
    public bool IsNativeDefault => string.IsNullOrWhiteSpace(ModelId);

    public string DisplayLabel => IsNativeDefault
        ? "沿用接入端默认模型"
        : string.IsNullOrWhiteSpace(Provider) ? ModelId! : $"{Provider} / {ModelId}";

    public string Subtitle => SourceTag is { Length: > 0 } ? $"{DisplayLabel} · {SourceTag}" : DisplayLabel;

    public override string ToString() => Subtitle;
}

public sealed record CloneSpeedChoice(string? Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>ViewModel for cloning a friend with branch-scoped effective defaults and editable overrides.</summary>
public sealed class CloneFriendViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Guid? teamId;
    private readonly MemberViewModel sourceMember;
    private readonly Guid branchId;
    private readonly long expectedBranchRevision;
    private readonly Func<FriendCloneResult, Task>? onCreated;

    private FriendClonePreviewView? preview;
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
        this.projectId = projectId;
        this.teamId = teamId;
        this.sourceMember = sourceMember;
        this.branchId = branchId;
        this.expectedBranchRevision = expectedBranchRevision;
        this.onCreated = onCreated;
        BranchTitle = branchTitle;

        ReloadCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsLoading && !IsCreating);
        CreateCommand = new RelayCommand(() => _ = CreateAsync(), () => CanCreate);
    }

    public string SourceName => preview?.SourceName ?? sourceMember.Name;
    public string BranchTitle { get; }
    public string HeaderSubtitle => $"基于「{SourceName}」当前分支有效配置创建独立临时好友（仅在「{BranchTitle}」可见）";

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(CanCreate));
                CommandManager.InvalidateRequerySuggested();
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
                OnPropertyChanged(nameof(CanCreate));
                OnPropertyChanged(nameof(CreateButtonText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string CreateButtonText => IsCreating ? "正在创建并启动…" : "创建并加入当前分支";

    public string? Error
    {
        get => error;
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
            if (SetProperty(ref name, value))
            {
                OnPropertyChanged(nameof(CanCreate));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string Prompt
    {
        get => prompt;
        set
        {
            if (SetProperty(ref prompt, value))
                OnPropertyChanged(nameof(EffectivePromptSummary));
        }
    }

    public bool PromptOverrideAllowed => preview?.PromptOverrideAllowed ?? true;
    public string PromptHint => PromptOverrideAllowed
        ? "已预填源好友的补充提示词/偏好；留空可清除个人补充提示，沿用上方角色基础提示。"
        : "当前角色/服务端限制个人提示覆盖，创建后将主要沿用角色基础提示。";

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
            if (SetProperty(ref selectedRole, value))
            {
                OnPropertyChanged(nameof(RolePromptText));
                OnPropertyChanged(nameof(HasRolePrompt));
                OnPropertyChanged(nameof(EffectivePromptSummary));
            }
        }
    }

    public string? RolePromptText => SelectedRole?.Prompt ?? preview?.RolePrompt;
    public bool HasRolePrompt => !string.IsNullOrWhiteSpace(RolePromptText);

    public IReadOnlyList<CloneModelChoice> Models
    {
        get => models;
        private set => SetProperty(ref models, value);
    }

    public CloneModelChoice? SelectedModel
    {
        get => selectedModel;
        set
        {
            if (SetProperty(ref selectedModel, value)) UpdateModelTuningOptions();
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
        set => SetProperty(ref selectedEffort, value);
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
        set => SetProperty(ref selectedSpeed, value);
    }

    public string PermissionsSummary => preview is { Permissions.Count: > 0 }
        ? string.Join(" · ", preview.Permissions)
        : "无特殊执行权限";

    public bool ShowThoughts => preview?.ShowThoughts ?? sourceMember.ShowThoughts;
    public IReadOnlyList<string> Warnings => preview?.Warnings ?? [];
    public bool HasWarnings => Warnings.Count > 0;
    public string WarningsText => string.Join(Environment.NewLine, Warnings);

    public string EffectivePromptSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(RolePromptText)) parts.Add($"角色：{RolePromptText!.Trim()}");
            if (!string.IsNullOrWhiteSpace(Prompt)) parts.Add($"个人补充：{Prompt.Trim()}");
            return parts.Count > 0 ? string.Join(Environment.NewLine + Environment.NewLine, parts) : "（未设置角色或个人提示词）";
        }
    }

    public bool CanCreate => !IsLoading && !IsCreating && preview is not null && !string.IsNullOrWhiteSpace(Name);

    public FriendCloneResult? CreatedResult { get; private set; }
    public event Action<FriendCloneResult>? Cloned;

    public ICommand ReloadCommand { get; }
    public ICommand CreateCommand { get; }

    public async Task LoadAsync()
    {
        if (sourceMember.MembershipId is not { } membershipId)
        {
            IsLoading = false;
            Error = "该好友当前没有有效的群成员身份，无法克隆。";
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

            TeamRolesResult? rolesResult = null;
            if (teamId is { } tid)
            {
                try { rolesResult = await gateway.AdminAsync(admin => admin.GetTeamRolesAsync(tid)); }
                catch { /* Fall back to the preview role alone. */ }
            }

            RouteModelSettingsView? modelSettings = null;
            try { modelSettings = await gateway.AdminAsync(admin => admin.GetRouteModelSettingsAsync(projectId, membershipId, branchId)); }
            catch { /* Fall back to the preview model selection. */ }

            preview = loadedPreview;
            ApplyPreview(loadedPreview, rolesResult, modelSettings);
        }
        catch (Exception exception)
        {
            Error = DescribeCloneError(exception);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyPreview(FriendClonePreviewView loaded, TeamRolesResult? rolesResult, RouteModelSettingsView? modelSettings)
    {
        Name = loaded.DefaultName;
        Prompt = loaded.AgentPreferences ?? string.Empty;

        var roleChoices = (rolesResult?.Roles ?? [])
            .Select(role => new CloneRoleChoice(role.RoleKey, role.DisplayName, role.Prompt))
            .ToList();
        if (!roleChoices.Any(role => string.Equals(role.RoleKey, loaded.Role, StringComparison.Ordinal)))
        {
            roleChoices.Insert(0, new CloneRoleChoice(loaded.Role, loaded.RoleDisplayName ?? loaded.Role, loaded.RolePrompt));
        }
        Roles = roleChoices;
        SelectedRole = roleChoices.FirstOrDefault(role => string.Equals(role.RoleKey, loaded.Role, StringComparison.Ordinal))
            ?? roleChoices.FirstOrDefault();

        var modelChoices = new List<CloneModelChoice>();
        var catalogModels = modelSettings?.Catalog?.Models ?? [];
        foreach (var option in catalogModels)
        {
            modelChoices.Add(new CloneModelChoice(option.Provider, option.ModelId, option.ReasoningEfforts,
                option.ServiceTiers ?? []));
        }
        if (loaded.Model is { ModelId: { Length: > 0 } currentModelId })
        {
            var matchIndex = modelChoices.FindIndex(item =>
                string.Equals(item.ModelId, currentModelId, StringComparison.Ordinal)
                && (item.Provider is null || loaded.Model.Provider is null || string.Equals(item.Provider, loaded.Model.Provider, StringComparison.Ordinal)));
            var sourceLabel = loaded.Model.Source switch
            {
                RouteModelSources.Override => "分支已选",
                RouteModelSources.Connector => "好友默认",
                _ => "当前有效"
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
        if (loaded.Model is null && !modelChoices.Any(item => item.IsNativeDefault))
        {
            modelChoices.Insert(0, new CloneModelChoice(null, null, [], [], "默认配置"));
        }

        Models = modelChoices;
        SelectedModel = loaded.Model is { ModelId: { Length: > 0 } targetId }
            ? modelChoices.FirstOrDefault(item => string.Equals(item.ModelId, targetId, StringComparison.Ordinal)) ?? modelChoices.FirstOrDefault()
            : modelChoices.FirstOrDefault();

        ApplyInitialTuningFromPreview(loaded.Model);
        OnPropertyChanged(string.Empty);
    }

    private void ApplyInitialTuningFromPreview(RouteModelEffectiveSelection? selection)
    {
        if (selection is null) return;
        if (!string.IsNullOrWhiteSpace(selection.ReasoningEffort))
        {
            if (!EffortOptions.Contains(selection.ReasoningEffort, StringComparer.Ordinal))
                EffortOptions = EffortOptions.Concat([selection.ReasoningEffort!]).ToArray();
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

        EffortOptions = model.Efforts;
        SelectedEffort = SelectedEffort is { Length: > 0 } existing && model.Efforts.Contains(existing, StringComparer.Ordinal)
            ? existing
            : model.Efforts.FirstOrDefault();

        var speeds = model.ServiceTiers.Count > 0
            ? model.ServiceTiers.Select(tier => new CloneSpeedChoice(tier, FormatSpeed(tier))).ToArray()
            : [];
        SpeedOptions = speeds;
        SelectedSpeed = SelectedSpeed?.Value is { Length: > 0 } prevTier
            ? speeds.FirstOrDefault(item => string.Equals(item.Value, prevTier, StringComparison.Ordinal)) ?? speeds.FirstOrDefault()
            : speeds.FirstOrDefault();
    }

    private static string FormatSpeed(string tier) => tier switch
    {
        ModelServiceTiers.Fast => "Fast（快速）",
        ModelServiceTiers.Ultrafast => "Ultrafast（极速）",
        ModelServiceTiers.Standard => "Standard（标准）",
        _ => tier
    };

    private async Task CreateAsync()
    {
        if (!CanCreate || preview is null || sourceMember.MembershipId is not { } membershipId) return;

        var trimmedName = Name.Trim();
        var trimmedPrompt = Prompt.Trim();
        string? promptValue = string.IsNullOrEmpty(trimmedPrompt)
            ? (!string.IsNullOrWhiteSpace(preview.AgentPreferences) ? string.Empty : null)
            : trimmedPrompt;
        var modelValue = SelectedModel is { IsNativeDefault: false, ModelId: { Length: > 0 } modelId }
            ? new FriendCloneModel
            {
                Provider = SelectedModel.Provider,
                ModelId = modelId,
                ReasoningEffort = string.IsNullOrWhiteSpace(SelectedEffort) ? null : SelectedEffort,
                ServiceTier = string.IsNullOrWhiteSpace(SelectedSpeed?.Value) ? null : SelectedSpeed.Value
            }
            : null;

        var command = new CreateFriendCloneCommand
        {
            SourceMembershipId = membershipId,
            BranchId = branchId,
            ExpectedBranchRevision = expectedBranchRevision,
            Name = trimmedName,
            Role = SelectedRole?.RoleKey,
            Prompt = promptValue,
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
            "当前会话分支刚有变化，请点击“刷新预览”或重新打开弹窗后再试。",
        HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound } =>
            "这个分支或好友已不存在，无法克隆。",
        HarnessHubBusinessException business => business.Message,
        _ => UiError.From(exception).Message
    };
}
