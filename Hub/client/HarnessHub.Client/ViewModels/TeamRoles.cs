using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>A team role as the pickers and the Harness prompt need it. The empty key is 无角色.</summary>
public sealed record RoleOption(string Key, string DisplayName, string Prompt, IReadOnlyList<string> Permissions)
{
    private readonly string displayName = DisplayName;

    public string DisplayName
    {
        get => IsNoRole ? Loc.T("Ui.0090") : displayName;
        init => displayName = value;
    }

    /// <summary>The first choice everywhere: no role, no prompt, no role permissions.</summary>
    public static RoleOption NoRole { get; } = new(string.Empty, string.Empty, string.Empty, []);

    public bool IsNoRole => Key.Length == 0;

    public static RoleOption From(TeamRoleView role) =>
        new(role.RoleKey, role.DisplayName, role.Prompt, role.Permissions);
}

/// <summary>
/// The team's roles as last read from the service (docs/contracts/team-roles.md). Shared by the
/// friend forms, access setup and 角色管理. A team starts with no roles, so before the first read
/// the only choice is 无角色.
/// </summary>
public sealed class TeamRoleCatalog(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
{
    private static readonly IReadOnlyList<RoleOption> NoRoleOnly = [RoleOption.NoRole];

    private IReadOnlyList<RoleOption>? roles;
    private long loadSequence;

    /// <summary>Raised on the UI thread after the list changed, so open forms can follow it.</summary>
    public event Action? Changed;

    public IReadOnlyList<RoleOption> Options => roles ?? NoRoleOnly;

    public RoleOption? Find(string? key) => key is null ? null : Options.FirstOrDefault(role => role.Key == key);

    /// <summary>Reads the roles of the given team (else the managed one); failures propagate.</summary>
    public async Task<TeamRolesResult?> LoadAsync(Guid? teamId = null)
    {
        var sequence = ++loadSequence;
        var generation = gateway.Generation;
        var team = teamId ?? await resolveTeam();
        if (sequence != loadSequence || generation != gateway.Generation || team is not { } id)
        {
            return null;
        }

        var result = await gateway.AdminAsync(admin => admin.GetTeamRolesAsync(id));
        if (sequence != loadSequence || generation != gateway.Generation) return null;
        Set(result.Roles);
        return result;
    }

    /// <summary>Best-effort refresh for forms: a failed read keeps what is already shown.</summary>
    public async Task RefreshAsync(Guid? teamId = null)
    {
        try
        {
            await LoadAsync(teamId);
        }
        catch (Exception)
        {
            // The forms keep the previous (or no-role) list; the service still validates the role.
        }
    }

    public void Set(IReadOnlyList<TeamRoleView> fresh)
    {
        ++loadSequence;
        roles = [RoleOption.NoRole, .. fresh.Where(role => role.RoleKey.Length > 0).Select(RoleOption.From)];
        Changed?.Invoke();
    }
}

/// <summary>One role offered in a <see cref="RolePicker"/>; updated in place so a selection survives a refresh.</summary>
public sealed class RoleChoice : ObservableObject
{
    private readonly RolePicker owner;
    private RoleOption option;

    internal RoleChoice(RolePicker owner, RoleOption option)
    {
        this.owner = owner;
        this.option = option;
    }

    public string Key => option.Key;

    public string DisplayName => option.DisplayName;

    public IReadOnlyList<string> Permissions => option.Permissions;

    public string Prompt => option.Prompt;

    public string GroupName => owner.GroupName;

    public string AccessibleName => Loc.F("Member.0012", DisplayName);

    public bool IsSelected
    {
        get => ReferenceEquals(owner.Selected, this);
        set
        {
            if (value)
            {
                owner.Selected = this;
            }
        }
    }

    internal void Update(RoleOption fresh)
    {
        if (fresh == option)
        {
            return;
        }

        option = fresh;
        OnPropertyChanged(string.Empty);
    }

    internal void RaiseSelected() => OnPropertyChanged(nameof(IsSelected));

    /// <summary>Combo boxes and screen readers show the role's name.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// The role choice of one form: segmented buttons for up to four roles, a drop-down beyond that.
/// 无角色 is always first and is the default for a new friend. Each form owns its picker, so two
/// open forms never share a selection.
/// </summary>
public sealed class RolePicker : ObservableObject
{
    private const int MaxSegments = 4;

    private readonly TeamRoleCatalog catalog;
    private RoleChoice? selected;
    private RoleOption? retained;

    // The role asked for last; a key that is not listed yet (custom role before the first read) is picked once it appears.
    private string? requestedKey;

    public RolePicker(TeamRoleCatalog catalog)
    {
        this.catalog = catalog;
        Sync();
        Selected = Choices.FirstOrDefault(choice => choice.Key.Length == 0);
    }

    /// <summary>Keeps this form's segment buttons in their own radio group.</summary>
    public string GroupName { get; } = $"role-{Guid.NewGuid():N}";

    public ObservableCollection<RoleChoice> Choices { get; } = [];

    public bool UsesSegments => Choices.Count <= MaxSegments;

    public bool UsesComboBox => !UsesSegments;

    public RoleChoice? Selected
    {
        get => selected;
        set
        {
            var previous = selected;
            if (value is not null)
            {
                requestedKey = value.Key;
            }

            if (SetProperty(ref selected, value))
            {
                previous?.RaiseSelected();
                value?.RaiseSelected();
                OnPropertyChanged(nameof(SelectedKey));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? SelectedKey => Selected?.Key;

    /// <summary>Selects the role with this key; null means 无角色, an unknown key leaves nothing selected.</summary>
    public void Select(string? key)
    {
        requestedKey = key ?? string.Empty;
        Selected = Choices.FirstOrDefault(choice => choice.Key == requestedKey);
    }

    /// <summary>Keeps an already-assigned deleted role visible in EditFriendDialog without adding it to the team catalog.</summary>
    public void SetRetained(RoleOption? option)
    {
        retained = option is { IsNoRole: false } ? option : null;
    }

    /// <summary>Follows the catalog in place: renamed roles update, new ones appear, deleted ones go.</summary>
    public void Sync()
    {
        var catalogOptions = catalog.Options;
        IReadOnlyList<RoleOption> options = retained is { } kept && catalogOptions.All(option => option.Key != kept.Key)
            ? [RoleOption.NoRole, kept, .. catalogOptions.Where(option => !option.IsNoRole)]
            : catalogOptions;
        var keep = Selected?.Key ?? requestedKey ?? string.Empty;
        for (var index = Choices.Count - 1; index >= 0; index--)
        {
            if (options.All(option => option.Key != Choices[index].Key))
            {
                Choices.RemoveAt(index);
            }
        }

        for (var index = 0; index < options.Count; index++)
        {
            var existing = Choices.FirstOrDefault(choice => choice.Key == options[index].Key);
            if (existing is null)
            {
                Choices.Insert(Math.Min(index, Choices.Count), new RoleChoice(this, options[index]));
                continue;
            }

            existing.Update(options[index]);
            var at = Choices.IndexOf(existing);
            if (at != index && index < Choices.Count)
            {
                Choices.Move(at, index);
            }
        }

        // 无角色 is always present; a deleted custom role leaves nothing selected rather than
        // silently picking another real role.
        Selected = keep.Length == 0
            ? Choices.FirstOrDefault(choice => choice.Key.Length == 0)
            : Choices.FirstOrDefault(choice => choice.Key == keep);
        OnPropertyChanged(nameof(UsesSegments));
        OnPropertyChanged(nameof(UsesComboBox));
    }
}
