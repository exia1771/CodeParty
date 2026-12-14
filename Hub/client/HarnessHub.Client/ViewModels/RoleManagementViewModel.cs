using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// "全部设置 → 角色管理" (docs/contracts/team-roles.md): the team's roles shown as cards that expand
/// on their own. Editing and creating happen in a separate window (<see cref="RoleEditorViewModel"/>),
/// one per role. Every role is custom: it carries an explicit permission list, can be renamed,
/// re-prompted and re-permissioned, and can be deleted once nobody uses it. Saving permissions
/// synchronizes the friends who currently hold the role.
/// </summary>
public sealed class RoleManagementViewModel : ObservableObject
{
    public const int NameLimit = 16;
    public const int PromptLimit = 4000;

    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private readonly TeamRoleCatalog catalog;
    private readonly List<RoleEditorViewModel> editors = [];
    private Guid? teamId;
    private int loadSequence;
    private bool isLoading;
    private bool hasTeam = true;
    private string? error;

    public RoleManagementViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam, TeamRoleCatalog catalog)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        this.catalog = catalog;
        NewRoleCommand = new RelayCommand(() => OpenEditor(null), () => teamId is not null);
        Items.CollectionChanged += (_, _) => RaiseListState();
    }

    public ObservableCollection<RoleItem> Items { get; } = [];

    /// <summary>Called after a role was renamed, re-prompted, re-permissioned or deleted, so friend lists re-read role names.</summary>
    public Func<Task>? RolesChanged { get; set; }

    /// <summary>
    /// The view opens a window for this editor, or brings its window to the front when it is already
    /// open: each role (and "新建角色") has at most one editor at a time.
    /// </summary>
    public event Action<RoleEditorViewModel>? EditorRequested;

    public ICommand NewRoleCommand { get; }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                RaiseListState();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowsEmpty));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(error);

    public bool HasItems => Items.Count > 0;

    /// <summary>No team yet: roles belong to a team, which the first friend or group creates.</summary>
    public bool ShowsNoTeam => !IsLoading && !hasTeam;

    public bool ShowsRoles => !ShowsNoTeam;

    /// <summary>Loaded cleanly with a team and zero roles: shows one focused empty-state card with a single create button.</summary>
    public bool ShowsEmpty => !IsLoading && hasTeam && !HasError && Items.Count == 0;

    /// <summary>Top create button stays visible only when roles already exist, avoiding duplicate buttons in the empty state.</summary>
    public bool ShowsTopNewRoleButton => !ShowsNoTeam && Items.Count > 0;

    private void RaiseListState()
    {
        OnPropertyChanged(nameof(ShowsNoTeam));
        OnPropertyChanged(nameof(ShowsRoles));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowsEmpty));
        OnPropertyChanged(nameof(ShowsTopNewRoleButton));
    }

    /// <summary>Read when the category opens. Expanded cards and open edit windows stay as they are.</summary>
    public async Task LoadAsync()
    {
        var sequence = ++loadSequence;
        IsLoading = true;
        Error = null;
        try
        {
            var team = await resolveTeam();
            if (sequence != loadSequence)
            {
                return;
            }

            teamId = team;
            hasTeam = team is not null;
            var result = team is { } id ? await catalog.LoadAsync(id) : null;
            if (sequence != loadSequence)
            {
                return;
            }

            Apply(result?.Roles ?? []);
        }
        catch (Exception exception)
        {
            if (sequence == loadSequence)
            {
                Error = UiError.From(exception).Message;
            }
        }
        finally
        {
            if (sequence == loadSequence)
            {
                IsLoading = false;
                RaiseListState();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Whether a role other than <paramref name="exceptKey"/> already has this name.</summary>
    internal bool IsNameTaken(string name, string? exceptKey) =>
        Items.Any(item => item.Key != exceptKey && string.Equals(item.DisplayName, name, StringComparison.Ordinal));

    /// <summary>Opens the editor of this role (null: "新建角色"), reusing the one already open.</summary>
    internal void OpenEditor(RoleItem? item)
    {
        if (item is null && teamId is null)
        {
            return;
        }

        var key = item?.Key;
        var editor = editors.FirstOrDefault(open => open.RoleKey == key);
        if (editor is null)
        {
            editor = new RoleEditorViewModel(this, item?.Role);
            editors.Add(editor);
        }

        EditorRequested?.Invoke(editor);
    }

    /// <summary>The editor's window closed.</summary>
    internal void EditorClosed(RoleEditorViewModel editor) => editors.Remove(editor);

    /// <summary>Folds a fresh list into the cards in place, so expansion and focus stay; open editors follow.</summary>
    private void Apply(IReadOnlyList<TeamRoleView> roles)
    {
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            if (!Items[index].IsBusy && roles.All(role => role.RoleKey != Items[index].Key))
            {
                Items.RemoveAt(index);
            }
        }

        for (var index = 0; index < roles.Count; index++)
        {
            var existing = Items.FirstOrDefault(item => item.Key == roles[index].RoleKey);
            if (existing is null)
            {
                Items.Insert(Math.Min(index, Items.Count), new RoleItem(this, roles[index]));
                continue;
            }

            existing.Update(roles[index]);
            var at = Items.IndexOf(existing);
            if (at != index && index < Items.Count)
            {
                Items.Move(at, index);
            }
        }

        foreach (var editor in editors)
        {
            editor.Follow(roles);
        }
    }

    /// <summary>Re-reads after a change; a failed re-read only leaves the list as it is.</summary>
    private async Task ReloadAfterChangeAsync()
    {
        try
        {
            if (teamId is { } team && await catalog.LoadAsync(team) is { } result)
            {
                Apply(result.Roles);
            }
        }
        catch (Exception)
        {
            // The command itself succeeded; the next time the category opens reads again.
        }
    }

    /// <summary>Creates the role; true when it was created (the window then closes).</summary>
    internal async Task<bool> CreateAsync(RoleEditorViewModel editor)
    {
        if (teamId is not { } team)
        {
            editor.Fail(Loc.T("Settings.0091"), conflict: false);
            return false;
        }

        try
        {
            var created = await gateway.AdminAsync(admin => admin.CreateTeamRoleAsync(
                team,
                new CreateTeamRoleCommand
                {
                    DisplayName = editor.Name.Trim(),
                    Prompt = editor.Prompt,
                    Permissions = editor.Permissions
                },
                new CommandOptions { IdempotencyKey = $"role-create-{editor.SaveKey}" }));
            await ReloadAfterChangeAsync();
            var item = Items.FirstOrDefault(role => role.Key == created.Data.RoleKey);
            if (item is null)
            {
                // The re-read failed: show the created role anyway.
                item = new RoleItem(this, created.Data);
                Items.Add(item);
            }

            item.IsExpanded = true;
            return true;
        }
        catch (Exception exception)
        {
            editor.Fail(NameError(exception) ?? PermissionError(exception) ?? UiError.From(exception).Message, conflict: false);
            return false;
        }
    }

    /// <summary>Saves the changed fields; true when saved (the window then closes). Never re-sends on its own.</summary>
    internal async Task<bool> UpdateAsync(RoleEditorViewModel editor)
    {
        if (teamId is not { } team || editor.Saved is not { } basis)
        {
            editor.Fail(Loc.T("Settings.0091"), conflict: false);
            return false;
        }

        try
        {
            var name = editor.Name.Trim();
            var permissionsChanged = !PermissionSets.SameSet(editor.Permissions, basis.Permissions);
            var saved = await gateway.AdminAsync(admin => admin.UpdateTeamRoleAsync(
                team,
                basis.RoleKey,
                new UpdateTeamRoleCommand
                {
                    // Only what changed; an omitted field is kept.
                    ExpectedVersion = basis.Version,
                    DisplayName = name == basis.DisplayName ? null : name,
                    Prompt = editor.Prompt == basis.Prompt ? null : editor.Prompt,
                    Permissions = permissionsChanged ? editor.Permissions : null
                },
                new CommandOptions { IdempotencyKey = $"role-update-{editor.SaveKey}" }));
            editor.Accept(saved.Data);
            await ReloadAfterChangeAsync();
            if (RolesChanged is not null)
            {
                await RolesChanged();
            }

            return true;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            // Someone saved first: take the latest version as the base, keep what the user typed.
            try
            {
                var fresh = await catalog.LoadAsync(team);
                if (fresh?.Roles.FirstOrDefault(role => role.RoleKey == basis.RoleKey) is { } latest)
                {
                    editor.Rebase(latest);
                    editor.Fail(
                        Loc.F("Settings.0092", latest.DisplayName),
                        conflict: true);
                }
                else
                {
                    editor.MarkGone();
                }

                Apply(fresh?.Roles ?? []);
            }
            catch (Exception reloadError)
            {
                editor.Fail(UiError.From(reloadError).Message, conflict: false);
            }

            return false;
        }
        catch (Exception exception)
        {
            editor.Fail(NameError(exception) ?? PermissionError(exception) ?? UiError.From(exception).Message, conflict: false);
            return false;
        }
    }

    internal async Task DeleteAsync(RoleItem item)
    {
        if (teamId is not { } team || !item.CanDelete)
        {
            return;
        }

        item.BeginWork();
        try
        {
            await gateway.AdminAsync(admin => admin.DeleteTeamRoleAsync(
                team,
                item.Key,
                new CommandOptions { IdempotencyKey = $"role-delete-{item.DeleteKey}" }));
            item.EndWork();
            Items.Remove(item);
            await ReloadAfterChangeAsync();
            foreach (var editor in editors.Where(open => open.RoleKey == item.Key))
            {
                editor.MarkGone();
            }

            if (RolesChanged is not null)
            {
                await RolesChanged();
            }
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.RoleInUse)
        {
            var count = AgentCount(exception);
            item.Fail(count is { } n ? Loc.F("Settings.0093", n) : Loc.T("Settings.0094"));
            await ReloadAfterChangeAsync();
        }
        catch (Exception exception)
        {
            item.Fail(UiError.From(exception).Message);
        }
        finally
        {
            item.EndWork();
        }
    }

    /// <summary>A rejected name (empty, too long or taken), said plainly next to the field.</summary>
    private static string? NameError(Exception exception) =>
        exception is HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError } business &&
        business.Details?.GetValueOrDefault("field") is "display_name"
            ? Loc.F("Settings.0095", NameLimit)
            : null;

    private static string? PermissionError(Exception exception) =>
        exception is HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError } business &&
        business.Details?.GetValueOrDefault("field") is "permissions"
            ? Loc.T("Settings.0096")
            : null;

    private static int? AgentCount(HarnessHubBusinessException exception) =>
        exception.Details?.GetValueOrDefault("agent_count") switch
        {
            int value => value,
            long value => (int)value,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var value) => value,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
}

/// <summary>One role card in 角色管理: what is saved, whether the card is expanded, and the two-step delete.</summary>
public sealed class RoleItem : ObservableObject
{
    private readonly RoleManagementViewModel owner;
    private TeamRoleView role;
    private bool isExpanded;
    private bool isBusy;
    private bool isConfirmingDelete;
    private string? error;
    private string deleteKey = Guid.NewGuid().ToString("N");

    internal RoleItem(RoleManagementViewModel owner, TeamRoleView role)
    {
        this.owner = owner;
        this.role = role;
        EditCommand = new RelayCommand(() => owner.OpenEditor(this), () => !IsBusy);
        DeleteCommand = new RelayCommand(() => _ = DeleteAsync(), () => CanDelete && !IsBusy);
        CancelDeleteCommand = new RelayCommand(CancelDelete, () => !IsBusy);
    }

    internal TeamRoleView Role => role;

    public string Key => role.RoleKey;

    public string DisplayName => role.DisplayName;

    public int AgentCount => role.AgentCount;

    public string UsageText => AgentCount == 0 ? Loc.T("Settings.0097") : Loc.F("Settings.0098", AgentCount);

    /// <summary>A compact permission line for the collapsed and expanded card.</summary>
    public string PermissionSummary => PermissionSets.Summary(role.Permissions);

    /// <summary>The full permission sentence for the expanded card.</summary>
    public string PermissionSummaryDetail => PermissionSets.Detail(role.Permissions);

    /// <summary>True for an old role that still carries retired tasks/reviews keys.</summary>
    public bool HasRetiredPermissions => PermissionSets.HasRetired(role.Permissions);

    public bool HasPrompt => role.Prompt.Length > 0;

    public string PromptText => HasPrompt ? role.Prompt : Loc.T("Settings.0099");

    /// <summary>Each card opens and closes on its own; the state survives a refresh of the list.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value))
            {
                if (!value)
                {
                    CancelDelete();
                }

                OnPropertyChanged(nameof(HeaderAccessibleName));
            }
        }
    }

    /// <summary>The header toggle's name; says the expanded state in words too.</summary>
    public string HeaderAccessibleName => string.Join("，", new[]
    {
        DisplayName, PermissionSummary, UsageText, IsExpanded ? Loc.T("Settings.0100") : Loc.T("Settings.0101")
    });

    public string EditAccessibleName => Loc.F("Settings.0102", DisplayName);

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(DeleteText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    /// <summary>Every role is deletable when no active friend holds it.</summary>
    public bool CanDelete => AgentCount == 0;

    public bool ShowsDelete => true;

    /// <summary>Why 删除 is not offered, in words; null when it is.</summary>
    public string? DeleteUnavailableText => AgentCount > 0 ? Loc.F("Settings.0103", AgentCount) : null;

    public bool IsConfirmingDelete
    {
        get => isConfirmingDelete;
        private set
        {
            if (SetProperty(ref isConfirmingDelete, value))
            {
                OnPropertyChanged(nameof(DeleteText));
                OnPropertyChanged(nameof(DeleteAccessibleName));
            }
        }
    }

    public string DeleteText => IsConfirmingDelete ? (IsBusy ? Loc.T("Ui.0157") : Loc.T("Settings.0104")) : Loc.T("Settings.0105");

    public string DeleteAccessibleName => IsConfirmingDelete ? Loc.F("Settings.0106", DisplayName) : Loc.F("Settings.0107", DisplayName);

    public ICommand EditCommand { get; }

    public ICommand DeleteCommand { get; }

    public ICommand CancelDeleteCommand { get; }

    internal string DeleteKey => deleteKey;

    /// <summary>The card's UI Automation name.</summary>
    public override string ToString() => HeaderAccessibleName;

    /// <summary>A fresh read; the expanded state is kept.</summary>
    internal void Update(TeamRoleView fresh)
    {
        if (fresh == role)
        {
            return;
        }

        role = fresh;
        if (!CanDelete)
        {
            CancelDelete();
        }

        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    internal void BeginWork()
    {
        Error = null;
        IsBusy = true;
    }

    internal void EndWork() => IsBusy = false;

    internal void Fail(string message) => Error = message;

    private void CancelDelete()
    {
        if (!IsBusy)
        {
            IsConfirmingDelete = false;
        }
    }

    private async Task DeleteAsync()
    {
        if (!IsConfirmingDelete)
        {
            Error = null;
            IsConfirmingDelete = true;
            return;
        }

        await owner.DeleteAsync(this);
        IsConfirmingDelete = false;
        deleteKey = Guid.NewGuid().ToString("N");
    }
}

/// <summary>
/// The "编辑角色 / 新建角色" window: a draft of one role (or of a new one). Saving sends only what
/// changed, with one idempotency key per (draft, base version); a version conflict keeps the draft and
/// offers 重新载入, never re-sending on its own. Closing with unsaved changes asks once.
/// </summary>
public sealed class RoleEditorViewModel : ObservableObject
{
    // Roles no longer expose permission switches: every role starts with all active permissions.
    private static readonly IReadOnlyList<string> DefaultNewRolePermissions = PermissionSets.Active;

    private readonly RoleManagementViewModel owner;
    private TeamRoleView? saved;
    private string name;
    private string prompt;
    private bool canSendMessages;
    private bool canExecuteRuns;
    private bool isBusy;
    private string? error;
    private bool hasConflict;
    private bool isGone;
    private bool isConfirmingDiscard;
    private bool mayClose;
    private string? saveKey;

    internal RoleEditorViewModel(RoleManagementViewModel owner, TeamRoleView? role)
    {
        this.owner = owner;
        saved = role;
        RoleKey = role?.RoleKey;
        name = role?.DisplayName ?? string.Empty;
        prompt = role?.Prompt ?? string.Empty;

        // Permission editing is hidden; a new role starts able to speak and execute, and an
        // existing role keeps the explicit list it was saved with.
        var permissions = role?.Permissions ?? DefaultNewRolePermissions;
        canSendMessages = permissions.Contains(PermissionNames.MessagesSend, StringComparer.Ordinal);
        canExecuteRuns = permissions.Contains(PermissionNames.RunsExecute, StringComparer.Ordinal);

        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        ReloadCommand = new RelayCommand(Reload, () => !IsBusy && HasConflict);
        DiscardCommand = new RelayCommand(Discard);
        KeepEditingCommand = new RelayCommand(() => IsConfirmingDiscard = false);
    }

    /// <summary>Raised when the window should close (saved, or the user chose to discard).</summary>
    public event Action? CloseRequested;

    /// <summary>The edited role; null while creating.</summary>
    public string? RoleKey { get; }

    public bool IsCreate => RoleKey is null;

    public bool IsEdit => !IsCreate;

    internal TeamRoleView? Saved => saved;

    public string WindowTitle => saved is null ? Loc.T("Settings.0108") : Loc.F("Settings.0109", saved.DisplayName);

    public string MessagesPermissionName => PermissionSets.Name(PermissionNames.MessagesSend);

    public string MessagesPermissionDescription => PermissionSets.Description(PermissionNames.MessagesSend);

    public string MessagesPermissionAccessibleName =>
        $"{MessagesPermissionName}：{MessagesPermissionDescription}";

    public string RunsPermissionName => PermissionSets.Name(PermissionNames.RunsExecute);

    public string RunsPermissionDescription => PermissionSets.Description(PermissionNames.RunsExecute);

    public string RunsPermissionAccessibleName =>
        $"{RunsPermissionName}：{RunsPermissionDescription}";

    /// <summary>The explicit list the save sends, ordinal-sorted.</summary>
    public IReadOnlyList<string> Permissions
    {
        get
        {
            var permissions = new List<string>(2);
            if (CanSendMessages)
            {
                permissions.Add(PermissionNames.MessagesSend);
            }

            if (CanExecuteRuns)
            {
                permissions.Add(PermissionNames.RunsExecute);
            }

            return permissions;
        }
    }

    public string PermissionSummary => PermissionSets.Summary(Permissions);

    /// <summary>Both switches off: the role exists but grants nothing.</summary>
    public bool ShowsNoPermissions => !CanSendMessages && !CanExecuteRuns;

    /// <summary>Switch for "在群聊和私聊里发言、提问".</summary>
    public bool CanSendMessages
    {
        get => canSendMessages;
        set
        {
            if (SetProperty(ref canSendMessages, value))
            {
                PermissionDraftChanged();
            }
        }
    }

    /// <summary>Switch for "执行回合、上报运行信息与处理工具审批".</summary>
    public bool CanExecuteRuns
    {
        get => canExecuteRuns;
        set
        {
            if (SetProperty(ref canExecuteRuns, value))
            {
                PermissionDraftChanged();
            }
        }
    }

    /// <summary>Shown before saving an existing role: how many friends follow this role, archived included.</summary>
    public string ImpactText => saved is null
        ? string.Empty
        : Loc.F("Settings.0110", saved.HolderCount);

    /// <summary>The added / removed permission names for an existing role.</summary>
    public string PermissionImpactText
    {
        get
        {
            if (saved is null)
            {
                return string.Empty;
            }

            var before = saved.Permissions;
            var after = Permissions;
            var added = after.Where(permission => !before.Contains(permission, StringComparer.Ordinal))
                .Select(ImpactName)
                .ToList();
            var removed = before.Where(permission => !after.Contains(permission, StringComparer.Ordinal))
                .Select(ImpactName)
                .ToList();
            if (added.Count == 0 && removed.Count == 0)
            {
                return Loc.T("Settings.0111");
            }

            var parts = new List<string>(2);
            if (added.Count > 0) parts.Add(Loc.F("Settings.0112", string.Join("、", added)));
            if (removed.Count > 0) parts.Add(Loc.F("Settings.0113", string.Join("、", removed)));
            return string.Join("；", parts) + "。";
        }
    }

    /// <summary>An old role may still carry retired keys; saving replaces them with the switches.</summary>
    public bool HasRetiredPermissions => saved is not null && PermissionSets.HasRetired(saved.Permissions);

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(NameError));
                DraftChanged();
            }
        }
    }

    public string Prompt
    {
        get => prompt;
        set
        {
            if (SetProperty(ref prompt, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(PromptCounter));
                DraftChanged();
            }
        }
    }

    public string PromptCounter => $"{Prompt.Length} / {RoleManagementViewModel.PromptLimit}";

    /// <summary>Checked as the user types; the service checks again. An untouched new name only keeps 创建 disabled.</summary>
    public string? NameError
    {
        get
        {
            var trimmed = Name.Trim();
            if (trimmed.Length == 0)
            {
                return IsCreate ? null : Loc.T("Settings.0114");
            }

            if (trimmed.Length > RoleManagementViewModel.NameLimit)
            {
                return Loc.F("Settings.0115", RoleManagementViewModel.NameLimit);
            }

            return owner.IsNameTaken(trimmed, RoleKey) ? Loc.F("Settings.0116", trimmed) : null;
        }
    }

    public bool PermissionsChanged => saved is not null &&
        !PermissionSets.SameSet(Permissions, saved.Permissions);

    public bool IsDirty => saved is null
        ? Name.Trim().Length > 0 || Prompt.Length > 0 ||
          !PermissionSets.SameSet(Permissions, DefaultNewRolePermissions)
        : Name.Trim() != saved.DisplayName || Prompt != saved.Prompt || PermissionsChanged;

    public bool CanSave =>
        !IsBusy && !isGone && Name.Trim().Length > 0 && NameError is null &&
        Prompt.Length <= RoleManagementViewModel.PromptLimit && (IsCreate || IsDirty);

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(SaveText));
                OnPropertyChanged(nameof(CanSave));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string SaveText => IsCreate
        ? (IsBusy ? Loc.T("Settings.0117") : Loc.T("Settings.0118"))
        : (IsBusy ? Loc.T("Settings.0119") : Loc.T("Common.Save"));

    public string SaveAccessibleName => IsCreate ? Loc.T("Settings.0120") : Loc.F("Settings.0121", saved?.DisplayName);

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    /// <summary>The last save hit a newer version: offer 重新载入 next to the message.</summary>
    public bool HasConflict
    {
        get => hasConflict;
        private set
        {
            if (SetProperty(ref hasConflict, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>The close was stopped once to ask "放弃修改？".</summary>
    public bool IsConfirmingDiscard
    {
        get => isConfirmingDiscard;
        private set => SetProperty(ref isConfirmingDiscard, value);
    }

    public ICommand SaveCommand { get; }

    /// <summary>After a version conflict: drop the draft and show the latest saved content.</summary>
    public ICommand ReloadCommand { get; }

    public ICommand DiscardCommand { get; }

    public ICommand KeepEditingCommand { get; }

    /// <summary>One key per (draft, base version), so an identical retry replays instead of saving twice.</summary>
    internal string SaveKey => saveKey ??= Guid.NewGuid().ToString("N");

    /// <summary>
    /// Asked by the window before it closes: true lets it close. With unsaved changes the first attempt
    /// shows "放弃修改？" and returns false; closing again while it is shown closes.
    /// </summary>
    public bool TryClose()
    {
        if (mayClose || !IsDirty || IsConfirmingDiscard)
        {
            return true;
        }

        IsConfirmingDiscard = true;
        return false;
    }

    /// <summary>The window has closed.</summary>
    public void Closed() => owner.EditorClosed(this);

    /// <summary>A fresh list: an untouched draft follows the latest version; a deleted role cannot be saved any more.</summary>
    internal void Follow(IReadOnlyList<TeamRoleView> roles)
    {
        if (saved is null || IsBusy || isGone)
        {
            return;
        }

        var fresh = roles.FirstOrDefault(role => role.RoleKey == saved.RoleKey);
        if (fresh is null)
        {
            MarkGone();
            return;
        }

        if (fresh.Version == saved.Version || IsDirty)
        {
            // A changed draft keeps its base: saving then hits the conflict and offers 重新载入.
            return;
        }

        saved = fresh;
        name = fresh.DisplayName;
        prompt = fresh.Prompt;
        TakePermissions(fresh.Permissions);
        saveKey = null;
        RaiseAll();
    }

    /// <summary>After a conflict: the latest version becomes the base, the draft stays.</summary>
    internal void Rebase(TeamRoleView latest)
    {
        saved = latest;
        saveKey = null;
        RaiseAll();
    }

    internal void Accept(TeamRoleView fresh)
    {
        saved = fresh;
        saveKey = null;
        name = fresh.DisplayName;
        prompt = fresh.Prompt;
        TakePermissions(fresh.Permissions);
        Error = null;
        HasConflict = false;
        RaiseAll();
    }

    internal void MarkGone()
    {
        isGone = true;
        Error = Loc.T("Settings.0122");
        HasConflict = false;
        RaiseAll();
    }

    internal void Fail(string message, bool conflict)
    {
        Error = message;
        HasConflict = conflict;
    }

    private async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        IsBusy = true;
        Error = null;
        IsConfirmingDiscard = false;
        bool done;
        try
        {
            done = IsCreate ? await owner.CreateAsync(this) : await owner.UpdateAsync(this);
        }
        finally
        {
            IsBusy = false;
        }

        if (done)
        {
            mayClose = true;
            CloseRequested?.Invoke();
        }
    }

    private void Reload()
    {
        if (saved is null)
        {
            return;
        }

        name = saved.DisplayName;
        prompt = saved.Prompt;
        TakePermissions(saved.Permissions);
        saveKey = null;
        Error = null;
        HasConflict = false;
        IsConfirmingDiscard = false;
        RaiseAll();
    }

    private void Discard()
    {
        mayClose = true;
        CloseRequested?.Invoke();
    }

    private static string ImpactName(string permission) =>
        PermissionNames.IsActive(permission)
            ? PermissionSets.Name(permission)
            : PermissionSets.Label(permission);

    private void TakePermissions(IReadOnlyList<string>? permissions)
    {
        canSendMessages = permissions is not null &&
            permissions.Contains(PermissionNames.MessagesSend, StringComparer.Ordinal);
        canExecuteRuns = permissions is not null &&
            permissions.Contains(PermissionNames.RunsExecute, StringComparer.Ordinal);
    }

    private void PermissionDraftChanged()
    {
        OnPropertyChanged(nameof(Permissions));
        OnPropertyChanged(nameof(PermissionSummary));
        OnPropertyChanged(nameof(ShowsNoPermissions));
        OnPropertyChanged(nameof(PermissionImpactText));
        OnPropertyChanged(nameof(PermissionsChanged));
        DraftChanged();
    }

    private void DraftChanged()
    {
        saveKey = null;
        IsConfirmingDiscard = false;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseAll()
    {
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }
}
