using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Client.Localization;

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
    private int draftVersion;
    private int? validationRejectedVersion;
    private bool pendingCommitAfterBusy;
    private string? inFlightValue;
    private (string? Value, string Key)? attempt;

    public UserProfileViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        SaveCommand = new RelayCommand(() => _ = CommitPendingAsync(), () => CanSave);
        ObserveLanguage(nameof(SavedText), nameof(SaveText));
    }

    /// <summary>The Hub accepted a new call name (null = cleared): every conversation shows it at once.</summary>
    public Action<string?>? Saved { get; set; }

    public string Draft
    {
        get => draft;
        set
        {
            if (!SetProperty(ref draft, value ?? string.Empty)) return;
            draftVersion++;
            validationRejectedVersion = null;
            // The user resumed typing; never auto-submit an in-progress draft when an earlier save returns.
            pendingCommitAfterBusy = false;
            Notice = null;
            Error = Validate(draft);
            RaiseState();
        }
    }

    /// <summary>The name friends use now, as the Hub has it (null = not set).</summary>
    public string? SavedName => saved;
    public string SavedText => saved is null ? Loc.T("Ui.0240") : Loc.F("Ui.0241", saved, saved);
    public string? Error { get => error; private set { if (SetProperty(ref error, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => error is not null;
    public string? Notice { get => notice; private set => SetProperty(ref notice, value); }
    public bool IsBusy { get => isBusy; private set { if (SetProperty(ref isBusy, value)) RaiseState(); } }
    public bool HasTeam { get => hasTeam; private set => SetProperty(ref hasTeam, value); }
    public bool CanSave => !IsBusy && HasTeam && teamId is not null && Validate(draft) is null && Normalize(draft) != saved;
    public string SaveText => IsBusy ? Loc.T("Settings.0177") : Normalize(draft) is null && saved is not null ? Loc.T("Ui.0242") : Loc.T("Common.Save");
    public ICommand SaveCommand { get; }

    /// <summary>
    /// Reads the current call name each time the page opens.
    /// Within the same team, keeps any unsaved draft and failure feedback so the user can retry;
    /// switching teams resets the draft and loads the new team's value.
    /// </summary>
    public async Task LoadAsync()
    {
        var sequence = ++loadSequence;
        var previousTeamId = teamId;
        var startDraftVersion = draftVersion;
        if (!IsBusy)
        {
            Notice = null;
            if (previousTeamId is null)
                Error = null;
        }
        try
        {
            var team = await resolveTeam();
            if (sequence != loadSequence) return;
            var teamChanged = team != previousTeamId;
            teamId = team;
            HasTeam = team is not null;
            if (teamChanged)
            {
                attempt = null;
                validationRejectedVersion = null;
                pendingCommitAfterBusy = false;
                if (!IsBusy) Error = null;
            }
            if (team is null)
            {
                if (teamChanged && draftVersion == startDraftVersion)
                    Apply(null, resetDraft: true);
                else
                    RaiseState();
                return;
            }
            var projects = await gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None);
            if (sequence != loadSequence || IsBusy) return;
            var serverValue = Normalize(projects.Projects.FirstOrDefault(project => project.TeamId == team)?.UserCallName);
            var draftTypedDuringLoad = draftVersion != startDraftVersion;
            var sameTeamHasPendingDraft = !teamChanged
                && (Normalize(draft) != saved || Error is not null)
                && Normalize(draft) != serverValue;
            var resetDraft = !draftTypedDuringLoad && !sameTeamHasPendingDraft;
            if (resetDraft && !teamChanged && Normalize(draft) == serverValue)
            {
                attempt = null;
                validationRejectedVersion = null;
                Error = null;
            }
            Apply(serverValue, resetDraft: resetDraft);
        }
        catch (Exception exception)
        {
            if (sequence == loadSequence && !IsBusy && (teamId != previousTeamId || Error is null))
                Error = UiError.From(exception).Message;
        }
    }

    /// <summary>A snapshot elsewhere saw the Hub's value (another window saved it): follow unless the user is editing.</summary>
    public void Observe(string? callName)
    {
        var editing = IsBusy || Normalize(draft) != saved;
        Apply(Normalize(callName), resetDraft: !editing);
    }

    /// <summary>
    /// Commits a valid pending call-name change on blur, category switch, or window close.
    /// Never submits half-typed text on keystrokes, keeps any newer input typed while a request is in flight,
    /// and preserves clear semantics plus server validation / failure feedback.
    /// </summary>
    public async Task CommitPendingAsync()
    {
        if (!HasTeam || teamId is not { } team) return;
        if (Validate(draft) is not null) return;
        if (validationRejectedVersion == draftVersion) return;
        var value = Normalize(draft);
        if (IsBusy)
        {
            if (value != inFlightValue)
                pendingCommitAfterBusy = true;
            return;
        }
        if (value == saved) return;
        await SaveCoreAsync(team);
    }

    private async Task SaveCoreAsync(Guid team)
    {
        while (true)
        {
            pendingCommitAfterBusy = false;
            if (!HasTeam || teamId != team) return;
            if (validationRejectedVersion == draftVersion) return;
            var sentVersion = draftVersion;
            var value = Normalize(draft);
            if (Validate(draft) is not null || value == saved) return;

            // The same value retried keeps its key (an uncertain result is not saved twice); a different value is a new attempt.
            if (attempt is not { } current || current.Value != value) attempt = (value, $"user-call-name-{Guid.NewGuid():N}");
            inFlightValue = value;
            IsBusy = true;
            Error = null;
            Notice = null;
            var succeeded = false;
            try
            {
                var result = await gateway.AdminAsync(admin => admin.UpdateUserCallNameAsync(team,
                    new UpdateUserCallNameCommand { CallName = value }, new CommandOptions { IdempotencyKey = attempt.Value.Key }));
                attempt = null;
                succeeded = true;
                var unchangedDuringRequest = draftVersion == sentVersion;
                Apply(result.Data.CallName, resetDraft: unchangedDuringRequest);
                if (unchangedDuringRequest)
                    Notice = saved is null ? Loc.T("Ui.0243") : Loc.T("Ui.0244");
                Saved?.Invoke(saved);
            }
            catch (Exception exception)
            {
                var isCallNameValidation = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError } business
                    && business.Details?.GetValueOrDefault("field") is "call_name";
                if (draftVersion == sentVersion)
                {
                    if (isCallNameValidation) validationRejectedVersion = sentVersion;
                    Error = isCallNameValidation
                        ? Loc.T("Ui.0245")
                        : UiError.From(exception).Message;
                }
            }
            finally
            {
                inFlightValue = null;
                IsBusy = false;
            }

            if (!pendingCommitAfterBusy) return;
            if (!succeeded && draftVersion == sentVersion) return;
        }
    }

    private void Apply(string? value, bool resetDraft)
    {
        saved = Normalize(value);
        if (resetDraft)
        {
            draft = saved ?? string.Empty;
            validationRejectedVersion = null;
            OnPropertyChanged(nameof(Draft));
            Error = Validate(draft);
        }
        else if (Validate(draft) is { } localError)
        {
            Error = localError;
        }
        OnPropertyChanged(nameof(SavedName));
        OnPropertyChanged(nameof(SavedText));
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
        if (name.Length > MaxLength) return Loc.F("Ui.0246", MaxLength, name.Length);
        if (name.Contains('@')) return Loc.T("Ui.0247");
        if (name.Any(char.IsControl)) return Loc.T("Ui.0248");
        return null;
    }
}
