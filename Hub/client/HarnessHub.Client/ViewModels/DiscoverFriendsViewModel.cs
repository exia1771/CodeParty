using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Receivers waiting to be added, dismissed requests and the team's receiver credentials.
/// Discoveries are polled only while the dialog is open. The shell owns the scoped friend list.
/// </summary>
public sealed class DiscoverFriendsViewModel : ObservableObject
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private readonly Func<Task<Guid>> ensureTeam;
    private readonly TeamRoleCatalog roles;
    private readonly Dictionary<Guid, DiscoveredReceiverItem> receivers = [];
    private CancellationTokenSource? session;
    private long sessionGeneration;
    private Guid? teamId;
    private bool isRefreshing;
    private bool refreshAgain;
    private bool hasLoaded;
    private string? loadError;
    private bool isDismissedExpanded;
    private bool isManualExpanded;
    private DiscoveredReceiverItem? accepting;
    private string newCredentialLabel = DefaultCredentialLabel;
    private string issueKey = NewKey();
    private bool isIssuing;
    private string? issueError;
    private string? issuedToken;
    private string? issuedLabel;
    private string? copyStatus;
    private string? successText;
    private Guid? acceptedAgentId;
    private bool isCredentialExpanded;
    private string? friendsLoadError;

    private static string DefaultCredentialLabel => Loc.T("Member.0025");

    public DiscoverFriendsViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam, Func<Task<Guid>> ensureTeam, TeamRoleCatalog roles)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        this.ensureTeam = ensureTeam;
        this.roles = roles;
        ObserveLanguage(nameof(DismissedHeader), nameof(IssuedTitle));

        // Open "加为好友" forms follow a fresh role list in place.
        roles.Changed += () =>
        {
            foreach (var item in receivers.Values)
            {
                item.Form.Roles.Sync();
            }
        };
        IssueCommand = new RelayCommand(() => _ = IssueAsync(), () => CanIssue);
        CopyIssuedCommand = new RelayCommand(CopyIssued, () => HasIssuedToken);
        OpenAcceptedCommand = new RelayCommand(() =>
        {
            if (acceptedAgentId is { } agent)
            {
                OpenFriend?.Invoke(agent);
            }
        }, () => acceptedAgentId is not null);
    }

    /// <summary>Called after a receiver became a friend, so the shell can reload its friend list.</summary>
    public Func<Guid, Task>? Accepted { get; set; }

    /// <summary>Opens a friend's profile (closing this dialog).</summary>
    public Action<Guid>? OpenFriend { get; set; }

    public ObservableCollection<DiscoveredReceiverItem> Pending { get; } = [];

    public ObservableCollection<DiscoveredReceiverItem> Dismissed { get; } = [];

    public ObservableCollection<ReceiverCredentialItem> Credentials { get; } = [];

    public bool HasPending => Pending.Count > 0;

    public bool HasDismissed => Dismissed.Count > 0;

    public string DismissedHeader => Loc.F("Member.0026", Dismissed.Count);

    public bool HasLoaded
    {
        get => hasLoaded;
        private set => SetProperty(ref hasLoaded, value);
    }

    public string? FriendsLoadError
    {
        get => friendsLoadError;
        internal set => SetProperty(ref friendsLoadError, value);
    }

    /// <summary>The last refresh failed; earlier results stay on screen.</summary>
    public string? LoadError
    {
        get => loadError;
        private set => SetProperty(ref loadError, value);
    }

    public bool IsDismissedExpanded
    {
        get => isDismissedExpanded;
        set => SetProperty(ref isDismissedExpanded, value);
    }

    public DiscoveredReceiverItem? Accepting
    {
        get => accepting;
        private set
        {
            if (SetProperty(ref accepting, value)) OnPropertyChanged(nameof(IsAdding));
        }
    }

    public bool IsAdding => IsManualExpanded || Accepting is not null || IsCredentialExpanded || HasIssuedToken;

    public bool IsManualExpanded
    {
        get => isManualExpanded;
        set
        {
            if (SetProperty(ref isManualExpanded, value)) OnPropertyChanged(nameof(IsAdding));
        }
    }

    public bool IsCredentialExpanded
    {
        get => isCredentialExpanded;
        set
        {
            if (SetProperty(ref isCredentialExpanded, value))
            {
                if (!value) IssueError = null;
                OnPropertyChanged(nameof(IsAdding));
            }
        }
    }

    public bool HasCredentials => Credentials.Count > 0;
    public int ActiveCredentialCount => Credentials.Count(credential => !credential.IsRevoked);
    public bool HasRevokedCredentials => Credentials.Any(credential => credential.IsRevoked);

    public string NewCredentialLabel
    {
        get => newCredentialLabel;
        set
        {
            if (SetProperty(ref newCredentialLabel, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public ICommand IssueCommand { get; }

    public bool IsIssuing
    {
        get => isIssuing;
        private set
        {
            if (SetProperty(ref isIssuing, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanIssue => !IsIssuing && session is { } current && IsCurrent(current.Token)
        && NewCredentialLabel.Trim().Length is > 0 and <= 64;

    public string? IssueError
    {
        get => issueError;
        private set => SetProperty(ref issueError, value);
    }

    /// <summary>The plaintext credential, shown once; cleared when the dialog closes or another one is issued.</summary>
    public string? IssuedToken
    {
        get => issuedToken;
        private set
        {
            if (SetProperty(ref issuedToken, value))
            {
                OnPropertyChanged(nameof(HasIssuedToken));
                OnPropertyChanged(nameof(IsAdding));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasIssuedToken => !string.IsNullOrEmpty(IssuedToken);

    public string IssuedTitle => Loc.F("Member.0027", issuedLabel);

    public ICommand CopyIssuedCommand { get; }

    public string? CopyStatus
    {
        get => copyStatus;
        private set => SetProperty(ref copyStatus, value);
    }

    /// <summary>"已把 X 加为好友" after an accept; offers to open the new friend's profile.</summary>
    public string? SuccessText
    {
        get => successText;
        private set => SetProperty(ref successText, value);
    }

    public ICommand OpenAcceptedCommand { get; }

    /// <summary>A command is in flight; the dialog stays open until it settles.</summary>
    public bool IsBusy => IsIssuing || receivers.Values.Any(item => item.IsBusy) || Credentials.Any(item => item.IsBusy);

    /// <summary>The team's roles, offered as the initial role of an accepted receiver.</summary>
    internal TeamRoleCatalog Roles => roles;

    /// <summary>The dialog opened: start polling and read everything once.</summary>
    public void Open()
    {
        StopPolling();
        teamId = null;
        HasLoaded = false;
        LoadError = null;
        SuccessText = null;
        acceptedAgentId = null;
        IsDismissedExpanded = false;
        IsManualExpanded = false;
        IsCredentialExpanded = false;
        FriendsLoadError = null;
        NewCredentialLabel = DefaultCredentialLabel;
        IssueError = null;
        ClearIssued();
        Accepting = null;

        // A new window can now belong to a different team. Never expose a previous team's
        // actionable rows while waiting for the first scoped read.
        ApplyReceivers([]);
        ApplyCredentials([]);
        session = new CancellationTokenSource();
        sessionGeneration = gateway.Generation;
        CommandManager.InvalidateRequerySuggested();
        _ = PollAsync(session.Token);
        _ = roles.RefreshAsync();
    }

    /// <summary>The dialog closed: stop polling and forget the one-time plaintext.</summary>
    public void Close()
    {
        StopPolling();
        Accepting = null;
        IsManualExpanded = IsCredentialExpanded = false;
        ClearIssued();
        IssueError = null;
        SuccessText = null;
        acceptedAgentId = null;
        foreach (var credential in Credentials)
        {
            credential.CancelRevoke();
        }
    }

    private void StopPolling()
    {
        if (session is not null)
        {
            session.Cancel();
            session.Dispose();
            session = null;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private bool IsCurrent(CancellationToken token) =>
        session is { } current && current.Token == token && !token.IsCancellationRequested
        && sessionGeneration == gateway.Generation;

    private static string ScopeChanged => Loc.T("Member.0028");

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await RefreshAsync(cancellationToken);
            try
            {
                await Task.Delay(PollInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Re-reads discoveries and credentials. A refresh asked for while one runs is folded into one more pass.</summary>
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (isRefreshing)
        {
            refreshAgain = true;
            return;
        }

        isRefreshing = true;
        try
        {
            do
            {
                refreshAgain = false;
                await RefreshOnceAsync(cancellationToken);
            }
            while (refreshAgain && !cancellationToken.IsCancellationRequested);
        }
        finally
        {
            isRefreshing = false;
        }
    }

    internal Task RefreshNowAsync() => session is { } current ? RefreshAsync(current.Token) : Task.CompletedTask;

    private async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!IsCurrent(cancellationToken)) return;
            var resolvedTeam = teamId ?? await resolveTeam();
            if (!IsCurrent(cancellationToken)) return;
            teamId ??= resolvedTeam;

            if (teamId is not { } team)
            {
                // No team yet: nothing can have announced. Issuing a credential creates the team.
                ApplyReceivers([]);
                ApplyCredentials([]);
                LoadError = null;
                HasLoaded = true;
                return;
            }

            var discovered = await gateway.AdminAsync(admin => admin.GetDiscoveredReceiversAsync(team, cancellationToken));
            if (!IsCurrent(cancellationToken)) return;
            var credentials = await gateway.AdminAsync(admin => admin.GetReceiverCredentialsAsync(team, cancellationToken));
            if (!IsCurrent(cancellationToken))
            {
                return;
            }

            ApplyReceivers(discovered.Receivers);
            ApplyCredentials(credentials.Credentials);
            LoadError = null;
            HasLoaded = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (IsCurrent(cancellationToken))
            {
                LoadError = Loc.F("Member.0029", UiError.From(exception).Message);
                HasLoaded = true;
            }
        }
    }

    /// <summary>Updates cards in place so an open accept form keeps what the user typed.</summary>
    private void ApplyReceivers(IReadOnlyList<DiscoveredReceiverView> views)
    {
        var seen = new HashSet<Guid>();
        var now = DateTimeOffset.Now;
        foreach (var view in views)
        {
            seen.Add(view.DiscoveryId);
            if (!receivers.TryGetValue(view.DiscoveryId, out var item))
            {
                item = new DiscoveredReceiverItem(this, view);
                receivers.Add(view.DiscoveryId, item);
            }
            else
            {
                item.Update(view);
            }

            item.Tick(now);
        }

        foreach (var gone in receivers.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            if (Accepting?.DiscoveryId == gone) Accepting = null;
            receivers.Remove(gone);
        }

        // Most recently seen first, as the service orders them.
        Sync(Pending, views.Where(view => view.Status != DiscoveryStatuses.Dismissed).Select(view => receivers[view.DiscoveryId]).ToList());
        Sync(Dismissed, views.Where(view => view.Status == DiscoveryStatuses.Dismissed).Select(view => receivers[view.DiscoveryId]).ToList());
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(HasDismissed));
        OnPropertyChanged(nameof(DismissedHeader));
    }

    private void ApplyCredentials(IReadOnlyList<ReceiverCredentialView> views)
    {
        var existing = Credentials.ToDictionary(item => item.CredentialId);
        var ordered = new List<ReceiverCredentialItem>();
        foreach (var view in views)
        {
            if (existing.TryGetValue(view.CredentialId, out var item))
            {
                item.Update(view);
            }
            else
            {
                item = new ReceiverCredentialItem(this, view);
            }

            ordered.Add(item);
        }

        Sync(Credentials, ordered);
        OnPropertyChanged(nameof(HasCredentials));
        OnPropertyChanged(nameof(ActiveCredentialCount));
        OnPropertyChanged(nameof(HasRevokedCredentials));
    }

    /// <summary>Makes <paramref name="target"/> match <paramref name="wanted"/> with minimal moves (keeps focus on unchanged rows).</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> wanted)
        where T : class
    {
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < wanted.Count; index++)
        {
            var current = target.IndexOf(wanted[index]);
            if (current < 0)
            {
                target.Insert(index, wanted[index]);
            }
            else if (current != index)
            {
                target.Move(current, index);
            }
        }
    }

    internal void BeginAccept(DiscoveredReceiverItem item)
    {
        Accepting = item;
        SuccessText = null;
        acceptedAgentId = null;
    }

    internal void CancelAdd()
    {
        if (IsIssuing || Accepting?.Form.IsBusy == true) return;
        Accepting = null;
        IsManualExpanded = IsCredentialExpanded = false;
        ClearIssued();
    }

    internal async Task<string?> AcceptAsync(DiscoveredReceiverItem item)
    {
        if (session is not { } current || !IsCurrent(current.Token)) return ScopeChanged;
        var token = current.Token;
        var form = item.Form;
        var name = form.Name.Trim();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.AcceptDiscoveredReceiverAsync(
                item.DiscoveryId,
                new AcceptDiscoveredReceiverCommand { Name = name, Role = form.Role },
                new CommandOptions { IdempotencyKey = $"discovery-accept-{form.Key}" }));
            if (!IsCurrent(token)) return ScopeChanged;

            if (Accepting == item) Accepting = null;
            receivers.Remove(item.DiscoveryId);
            Pending.Remove(item);
            Dismissed.Remove(item);
            OnPropertyChanged(nameof(HasPending));
            OnPropertyChanged(nameof(HasDismissed));
            OnPropertyChanged(nameof(DismissedHeader));

            acceptedAgentId = result.Data.Agent.AgentId;
            SuccessText = Loc.F("Member.0030", result.Data.Agent.Name);
            CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception exception)
        {
            if (!IsCurrent(token)) return ScopeChanged;
            var message = AcceptError(exception);
            if (exception is HarnessHubBusinessException
                {
                    Code: BusinessErrorCodes.InvalidTransition or BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.NotFound
                })
            {
                _ = RefreshNowAsync();
            }

            return message;
        }

        // The friend exists now; reloading the shell's lists is best effort and never reported as a failed accept.
        try
        {
            if (Accepted is not null && acceptedAgentId is { } agent)
            {
                await Accepted(agent);
            }
        }
        catch (Exception)
        {
            // The friend list refreshes again on the next team event or reload.
        }

        if (IsCurrent(token))
        {
            _ = RefreshNowAsync();
        }
        return null;
    }

    private static string AcceptError(Exception exception) => exception switch
    {
        HarnessHubBusinessException { Code: BusinessErrorCodes.DiscoveryConflict } =>
            Loc.T("Member.0031"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.InvalidTransition } =>
            Loc.T("Member.0032"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.TokenRevoked } =>
            Loc.T("Member.0033"),
        HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound } =>
            Loc.T("Member.0034"),
        _ => UiError.From(exception).Message
    };

    internal async Task<string?> DismissAsync(DiscoveredReceiverItem item)
    {
        if (session is not { } current || !IsCurrent(current.Token)) return ScopeChanged;
        var token = current.Token;
        try
        {
            await gateway.AdminAsync(admin => admin.DismissDiscoveredReceiverAsync(
                item.DiscoveryId,
                new CommandOptions { IdempotencyKey = $"discovery-dismiss-{item.DiscoveryId:N}-{NewKey()}" }));
            if (IsCurrent(token)) await RefreshNowAsync();
            return null;
        }
        catch (Exception exception)
        {
            if (IsCurrent(token)) _ = RefreshNowAsync();
            return exception is HarnessHubBusinessException { Code: BusinessErrorCodes.InvalidTransition or BusinessErrorCodes.NotFound }
                ? Loc.T("Member.0035")
                : UiError.From(exception).Message;
        }
    }

    internal async Task<string?> RevokeAsync(ReceiverCredentialItem credential)
    {
        if (session is not { } current || !IsCurrent(current.Token)) return ScopeChanged;
        var token = current.Token;
        try
        {
            await gateway.AdminAsync(admin => admin.RevokeReceiverCredentialAsync(
                credential.CredentialId,
                new CommandOptions { IdempotencyKey = $"receiver-credential-revoke-{credential.CredentialId:N}" }));
            if (IsCurrent(token)) await RefreshNowAsync();
            return null;
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }

    internal void ClearAcceptedIf(Guid agentId)
    {
        if (acceptedAgentId != agentId) return;
        acceptedAgentId = null;
        SuccessText = null;
        CommandManager.InvalidateRequerySuggested();
    }

    internal void RaiseBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task IssueAsync()
    {
        if (session is not { } current || !IsCurrent(current.Token)) return;
        var scopeToken = current.Token;
        var label = NewCredentialLabel.Trim();
        IsIssuing = true;
        IssueError = null;
        ClearIssued();
        try
        {
            var team = await ensureTeam();
            if (!IsCurrent(scopeToken)) return;
            teamId = team;
            var result = await gateway.AdminAsync(admin => admin.IssueReceiverCredentialAsync(
                team,
                new IssueReceiverCredentialCommand { Label = label },
                new CommandOptions { IdempotencyKey = $"receiver-credential-{issueKey}" }));
            if (!IsCurrent(scopeToken)) return;
            issueKey = NewKey();
            if (result.Data.Token is { Length: > 0 } token)
            {
                issuedLabel = result.Data.Credential.Label;
                OnPropertyChanged(nameof(IssuedTitle));
                IssuedToken = token;
                IsCredentialExpanded = false;
            }
            else
            {
                // A replay of an earlier attempt: the credential exists but its plaintext is never shown again.
                IssueError = Loc.T("Member.0036");
            }

            NewCredentialLabel = DefaultCredentialLabel;
            await RefreshNowAsync();
        }
        catch (Exception exception)
        {
            if (!IsCurrent(scopeToken)) return;
            // The key is kept, so retrying this attempt cannot create a second credential.
            IssueError = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.ValidationError }
                ? Loc.T("Member.0037")
                : UiError.From(exception).Message;
        }
        finally
        {
            IsIssuing = false;
        }
    }

    private void CopyIssued()
    {
        if (IssuedToken is not { Length: > 0 } token)
        {
            return;
        }

        CopyStatus = ClipboardText.TrySet(token) ? Loc.T("Member.0038") : ClipboardText.BusyMessage;
    }

    private void ClearIssued()
    {
        IssuedToken = null;
        issuedLabel = null;
        CopyStatus = null;
        OnPropertyChanged(nameof(IssuedTitle));
    }

    internal static string NewKey() => Guid.NewGuid().ToString("N");

    internal static string RelativeTime(TimeSpan ago, DateTimeOffset at, string verb) => ago switch
    {
        { TotalMinutes: < 1 } => Loc.F("Member.0040", verb),
        { TotalHours: < 1 } => Loc.F("Member.0041", (int)ago.TotalMinutes, verb),
        { TotalDays: < 1 } => Loc.F("Member.0042", (int)ago.TotalHours, verb),
        _ => $"{Stamp(at)} {verb}"
    };

    internal static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture);
}

/// <summary>Name and initial role for an announced receiver; one idempotency key per opened form.</summary>
public sealed class AcceptReceiverForm(TeamRoleCatalog roles) : FriendRoleForm(roles)
{
}

/// <summary>One receiver that announced itself and waits for the user (pending) or was dismissed.</summary>
public sealed class DiscoveredReceiverItem : ObservableObject
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    private readonly DiscoverFriendsViewModel owner;
    private DiscoveredReceiverView view;
    private DateTimeOffset now = DateTimeOffset.Now;
    private bool isDismissing;
    private string? error;

    internal DiscoveredReceiverItem(DiscoverFriendsViewModel owner, DiscoveredReceiverView view)
    {
        this.owner = owner;
        this.view = view;
        ObserveLanguage(nameof(AccessibleText), nameof(LastSeenText));
        Form = new AcceptReceiverForm(owner.Roles) { Submit = SubmitAsync };
        Form.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(FormViewModel.IsBusy))
            {
                OnPropertyChanged(nameof(IsBusy));
                owner.RaiseBusy();
            }
        };
        BeginAcceptCommand = new RelayCommand(BeginAccept, () => !IsBusy);
        DismissCommand = new RelayCommand(() => _ = DismissAsync(), () => !IsBusy && !IsDismissed);
    }

    public Guid DiscoveryId => view.DiscoveryId;

    public AcceptReceiverForm Form { get; }

    public ICommand BeginAcceptCommand { get; }

    public ICommand DismissCommand { get; }

    public bool IsDismissed => view.Status == DiscoveryStatuses.Dismissed;

    public string Title => view.HarnessVersion is { Length: > 0 } version ? $"{view.HarnessName} {version}" : view.HarnessName;

    // The announcement has no separate OS field. Show the host and installation id it actually sent.
    public string DeviceSummary => string.Join(" · ", new[]
    {
        view.Host, view.InstallationId.ToString("N")[..8]
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public string RequestDetail => string.Join(" · ", new[]
    {
        view.Host, view.InstallationId.ToString("N")[..8], Title
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public string LastSeenText => DiscoverFriendsViewModel.RelativeTime(now - view.LastSeenAt, view.LastSeenAt, Loc.T("Member.0046"));

    /// <summary>Not seen for over a minute: it may have stopped. Said in words, not only by color.</summary>
    public bool IsStale => now - view.LastSeenAt > StaleAfter;

    public string AccessibleText => string.Join("，", new[]
    {
        RequestDetail, view.ReceiverName, view.ReceiverVersion, Loc.F("Member.0045", view.CredentialLabel),
        LastSeenText, IsStale ? Loc.T("Member.0047") : null, IsDismissed ? Loc.T("Member.0048") : null
    }.Where(part => part is not null));

    /// <summary>The list item's UI Automation name.</summary>
    public override string ToString() => AccessibleText;

    public bool IsBusy => Form.IsBusy || isDismissing;

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    internal void Update(DiscoveredReceiverView fresh)
    {
        var statusChanged = fresh.Status != view.Status;
        view = fresh;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DeviceSummary));
        OnPropertyChanged(nameof(RequestDetail));
        if (statusChanged)
        {
            OnPropertyChanged(nameof(IsDismissed));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    internal void Tick(DateTimeOffset at)
    {
        now = at;
        OnPropertyChanged(nameof(LastSeenText));
        OnPropertyChanged(nameof(IsStale));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void BeginAccept()
    {
        Error = null;
        Form.Start(string.IsNullOrWhiteSpace(view.SuggestedName) ? view.HarnessName : view.SuggestedName.Trim());
        owner.BeginAccept(this);
    }

    private Task<string?> SubmitAsync() => owner.AcceptAsync(this);

    private async Task DismissAsync()
    {
        isDismissing = true;
        Error = null;
        OnPropertyChanged(nameof(IsBusy));
        owner.RaiseBusy();
        try
        {
            Error = await owner.DismissAsync(this);
        }
        finally
        {
            isDismissing = false;
            OnPropertyChanged(nameof(IsBusy));
            owner.RaiseBusy();
        }
    }
}

/// <summary>One receiver credential: label, when it was made and last used, and a two-step revoke.</summary>
public sealed class ReceiverCredentialItem : ObservableObject
{
    private readonly DiscoverFriendsViewModel owner;
    private ReceiverCredentialView view;
    private bool isConfirmingRevoke;
    private bool isBusy;
    private string? error;

    internal ReceiverCredentialItem(DiscoverFriendsViewModel owner, ReceiverCredentialView view)
    {
        this.owner = owner;
        this.view = view;
        ObserveLanguage(nameof(DetailText), nameof(AccessibleText), nameof(RevokeText), nameof(RevokeAccessibleName));
        RevokeCommand = new RelayCommand(() => _ = RevokeAsync(), () => !IsRevoked && !IsBusy);
        CancelRevokeCommand = new RelayCommand(CancelRevoke, () => !IsBusy);
    }

    public Guid CredentialId => view.CredentialId;

    public string Label => view.Label;

    public bool IsRevoked => view.RevokedAt is not null;

    public string DetailText
    {
        get
        {
            var created = Loc.F("Member.0049", DiscoverFriendsViewModel.Stamp(view.CreatedAt));
            if (view.RevokedAt is { } revoked)
            {
                return Loc.F("Member.0050", DiscoverFriendsViewModel.Stamp(revoked));
            }

            return view.LastUsedAt is { } used
                ? $"{created} · {DiscoverFriendsViewModel.RelativeTime(DateTimeOffset.Now - used, used, Loc.T("Member.0051"))}"
                : Loc.F("Member.0052", created);
        }
    }

    public string AccessibleText => Loc.F("Member.0053", Label, DetailText);

    /// <summary>The list item's UI Automation name.</summary>
    public override string ToString() => AccessibleText;

    public string RevokeText => IsConfirmingRevoke ? Loc.T("Member.0054") : Loc.T("Member.0055");

    public string RevokeAccessibleName => IsConfirmingRevoke ? Loc.F("Member.0056", Label) : Loc.F("Member.0057", Label);

    public ICommand RevokeCommand { get; }

    public ICommand CancelRevokeCommand { get; }

    /// <summary>First click arms the revoke; the second one sends it.</summary>
    public bool IsConfirmingRevoke
    {
        get => isConfirmingRevoke;
        private set
        {
            if (SetProperty(ref isConfirmingRevoke, value))
            {
                OnPropertyChanged(nameof(RevokeText));
                OnPropertyChanged(nameof(RevokeAccessibleName));
            }
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                owner.RaiseBusy();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    internal void Update(ReceiverCredentialView fresh)
    {
        var wasRevoked = IsRevoked;
        view = fresh;
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(AccessibleText));
        if (wasRevoked != IsRevoked)
        {
            OnPropertyChanged(nameof(IsRevoked));
            IsConfirmingRevoke = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    internal void CancelRevoke()
    {
        if (!IsBusy)
        {
            IsConfirmingRevoke = false;
            Error = null;
        }
    }

    private async Task RevokeAsync()
    {
        if (!IsConfirmingRevoke)
        {
            Error = null;
            IsConfirmingRevoke = true;
            return;
        }

        IsBusy = true;
        try
        {
            Error = await owner.RevokeAsync(this);
            if (Error is null)
            {
                IsConfirmingRevoke = false;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
