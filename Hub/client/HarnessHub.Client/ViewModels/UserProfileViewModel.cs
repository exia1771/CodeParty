using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// “我” in 全部设置: what friends call the user (2026-11-07 user: “我看好友不知道怎么@我，给设置加个新东西，怎么让好友称呼我，
/// 这样就能让好友@我了”). Saved on the Hub (team-level), so every friend reads it as project.user_call_name and the user's
/// messages carry it as their author; friends then write “@称呼” in the body. Empty clears it (friends write “@用户”).
/// The Hub validates too; the same rules are checked here so the reason shows before saving.
/// </summary>
public sealed class UserProfileViewModel : ObservableObject
{
    public const int MaxLength = 24;

    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private Guid? teamId;
    private string draft = string.Empty;
    private string? saved;
    private string? error;
    private string? notice;
    private bool isBusy;
    private bool hasTeam = true;
    private int loadSequence;
    private (string? Value, string Key)? attempt;

    public UserProfileViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
    }

    /// <summary>The Hub accepted a new call name (null = cleared): every conversation shows it at once.</summary>
    public Action<string?>? Saved { get; set; }

    public string Draft
    {
        get => draft;
        set
        {
            if (!SetProperty(ref draft, value ?? string.Empty)) return;
            Notice = null;
            Error = Validate(draft);
            RaiseState();
        }
    }

    /// <summary>The name friends use now, as the Hub has it (null = not set).</summary>
    public string? SavedName => saved;
    public string SavedText => saved is null ? "还没有设置，好友会叫你“用户”，写 @用户 提及你。" : $"好友现在叫你“{saved}”，写 @{saved} 提及你。";
    public string? Error { get => error; private set { if (SetProperty(ref error, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => error is not null;
    public string? Notice { get => notice; private set => SetProperty(ref notice, value); }
    public bool IsBusy { get => isBusy; private set { if (SetProperty(ref isBusy, value)) RaiseState(); } }
    public bool HasTeam { get => hasTeam; private set => SetProperty(ref hasTeam, value); }
    public bool CanSave => !IsBusy && HasTeam && teamId is not null && Validate(draft) is null && Normalize(draft) != saved;
    public string SaveText => IsBusy ? "保存中…" : Normalize(draft) is null && saved is not null ? "清除称呼" : "保存";
    public ICommand SaveCommand { get; }

    /// <summary>Reads the current call name each time the page opens.</summary>
    public async Task LoadAsync()
    {
        var sequence = ++loadSequence;
        Error = null;
        Notice = null;
        try
        {
            var team = await resolveTeam();
            if (sequence != loadSequence) return;
            teamId = team;
            HasTeam = team is not null;
            if (team is null) { RaiseState(); return; }
            var projects = await gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None);
            if (sequence != loadSequence) return;
            Apply(projects.Projects.FirstOrDefault(project => project.TeamId == team)?.UserCallName, resetDraft: true);
        }
        catch (Exception exception)
        {
            if (sequence == loadSequence) Error = UiError.From(exception).Message;
        }
    }

    /// <summary>A snapshot elsewhere saw the Hub's value (another window saved it): follow unless the user is editing.</summary>
    public void Observe(string? callName)
    {
        var editing = Normalize(draft) != saved;
        Apply(Normalize(callName), resetDraft: !editing);
    }

    private async Task SaveAsync()
    {
        if (!CanSave || teamId is not { } team) return;
        var value = Normalize(draft);
        // The same value retried keeps its key (an uncertain result is not saved twice); a different value is a new attempt.
        if (attempt is not { } current || current.Value != value) attempt = (value, $"user-call-name-{Guid.NewGuid():N}");
        IsBusy = true;
        Error = null;
        Notice = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.UpdateUserCallNameAsync(team,
                new UpdateUserCallNameCommand { CallName = value }, new CommandOptions { IdempotencyKey = attempt.Value.Key }));
            attempt = null;
            Apply(result.Data.CallName, resetDraft: true);
            Notice = saved is null ? "已清除，好友会叫你“用户”。" : "已保存，好友下一次回复时就会用这个称呼。";
            Saved?.Invoke(saved);
        }
        catch (Exception exception)
        {
            Error = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError } business
                && business.Details?.GetValueOrDefault("field") is "call_name"
                ? "这个称呼不能用：最多 24 个字，不能包含 @ 或换行。"
                : UiError.From(exception).Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(string? value, bool resetDraft)
    {
        saved = Normalize(value);
        if (resetDraft) draft = saved ?? string.Empty;
        OnPropertyChanged(nameof(Draft));
        OnPropertyChanged(nameof(SavedName));
        OnPropertyChanged(nameof(SavedText));
        Error = Validate(draft);
        RaiseState();
    }

    private void RaiseState()
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveText));
        CommandManager.InvalidateRequerySuggested();
    }

    public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Same rules as the Hub: at most 24 characters, no “@”, line breaks or other control characters.</summary>
    public static string? Validate(string? value)
    {
        var name = Normalize(value);
        if (name is null) return null;
        if (name.Length > MaxLength) return $"最多 {MaxLength} 个字（现在 {name.Length} 个）。";
        if (name.Contains('@')) return "称呼里不能有 @，好友会在前面自己加上。";
        if (name.Any(char.IsControl)) return "称呼里不能有换行或控制字符。";
        return null;
    }
}
