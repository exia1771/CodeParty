using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels.Members;

internal sealed record BrowserSiteMemberChoice(Guid MembershipId, string DisplayName, string? Subtitle = null)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Subtitle) ? DisplayName : $"{DisplayName} · {Subtitle}";
}

internal interface IBrowserSitesSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    bool IsSupported { get; }
    Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId, CancellationToken cancellationToken);
    Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(Guid projectId, SetBrowserSitesCommand command, CommandOptions options, CancellationToken cancellationToken);
}

internal sealed class GatewayBrowserSitesSource(ServiceGateway gateway) : IBrowserSitesSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool IsSupported => gateway.SupportsBrowserInteractive;

    public Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.GetBrowserSitesAsync(projectId, membershipId, branchId, cancellationToken));

    public Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(Guid projectId, SetBrowserSitesCommand command, CommandOptions options, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.SetBrowserSitesAsync(projectId, command, options, cancellationToken));
}

internal sealed class BrowserSiteRowViewModel : ObservableObject
{
    private readonly Action changed;
    private readonly Action<BrowserSiteRowViewModel> remove;
    private int index;
    private string origin;
    private string resourceOriginsText;

    internal BrowserSiteRowViewModel(int index, string origin, string resourceOriginsText, Action changed, Action<BrowserSiteRowViewModel> remove)
    {
        this.index = index;
        this.origin = origin;
        this.resourceOriginsText = resourceOriginsText;
        this.changed = changed;
        this.remove = remove;
        RemoveCommand = new RelayCommand(() => this.remove(this));
    }

    public ICommand RemoveCommand { get; }

    public int Index
    {
        get => index;
        internal set
        {
            if (SetProperty(ref index, value))
            {
                OnPropertyChanged(nameof(HeaderLabel));
                OnPropertyChanged(nameof(OriginAutomationName));
            }
        }
    }

    public string HeaderLabel => $"#{index} · {Loc.T("Preview.0272")}";

    public string OriginAutomationName => $"{Loc.T("Preview.0272")} #{index}";

    public string Origin
    {
        get => origin;
        set
        {
            if (SetProperty(ref origin, value)) changed();
        }
    }

    public string ResourceOriginsText
    {
        get => resourceOriginsText;
        set
        {
            if (SetProperty(ref resourceOriginsText, value)) changed();
        }
    }
}

internal sealed class BrowserSitesViewModel : ObservableObject, IDisposable
{
    private static readonly char[] ResourceOriginSeparators = ['\r', '\n', ',', ';', ' ', '\t'];

    private readonly IBrowserSitesSource source;
    private readonly Guid projectId;
    private readonly Guid? branchId;
    private readonly string conversationName;
    private readonly Func<bool> scopeIsCurrent;
    private readonly long connectionGeneration;
    private readonly CancellationTokenSource lifetime = new();

    private BrowserSiteMemberChoice? selectedMember;
    private BrowserSiteAuthorizationSetView? view;
    private string? loadedFingerprint;
    private bool suppressMemberLoad;
    private bool isBusy;
    private bool isSaving;
    private bool needsReload;
    private bool disposed;
    private string? feedback;
    private string? error;
    private (string Fingerprint, string Key)? saveAttempt;

    internal BrowserSitesViewModel(
        IBrowserSitesSource source,
        Guid projectId,
        Guid? branchId,
        string conversationName,
        IReadOnlyList<BrowserSiteMemberChoice> memberChoices,
        Guid? initialMembershipId,
        Func<bool> scopeIsCurrent)
    {
        this.source = source;
        this.projectId = projectId;
        this.branchId = branchId;
        this.conversationName = conversationName;
        this.scopeIsCurrent = scopeIsCurrent;
        connectionGeneration = source.Generation;

        MemberChoices = memberChoices
            .Where(item => item.MembershipId != Guid.Empty)
            .DistinctBy(item => item.MembershipId)
            .ToArray();

        selectedMember = initialMembershipId is { } targetId
            ? MemberChoices.FirstOrDefault(item => item.MembershipId == targetId) ?? MemberChoices.FirstOrDefault()
            : MemberChoices.FirstOrDefault();

        Rows = [];
        Rows.CollectionChanged += OnRowsCollectionChanged;
        PropertyChangedEventManager.AddHandler(AppLocalization.Current, OnLocalizationChanged, string.Empty);

        ReloadCommand = new RelayCommand(() => _ = LoadAsync(), () => CanReload);
        AddSiteCommand = new RelayCommand(AddSite, () => CanAddSite);
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
    }

    internal (object ScopeIdentity, Guid ProjectId, Guid? BranchId, long Generation) ScopeKey =>
        (source.ScopeIdentity, projectId, branchId, connectionGeneration);

    public IReadOnlyList<BrowserSiteMemberChoice> MemberChoices { get; }
    public ObservableCollection<BrowserSiteRowViewModel> Rows { get; }
    public ICommand ReloadCommand { get; }
    public ICommand AddSiteCommand { get; }
    public ICommand SaveCommand { get; }

    public string Title => string.IsNullOrWhiteSpace(conversationName)
        ? Loc.T("Preview.0264")
        : $"{Loc.T("Preview.0264")} · {conversationName}";

    public string ConversationName => conversationName;
    public bool IsSupported => source.IsSupported;
    public bool HasMembers => MemberChoices.Count > 0;
    public bool HasMultipleMembers => MemberChoices.Count > 1;
    public bool HasSingleMember => MemberChoices.Count == 1;
    public string SingleMemberDisplay => MemberChoices.Count == 1 ? MemberChoices[0].DisplayLabel : string.Empty;
    public string LimitsLeadText => Loc.F("Preview.0268", BrowserSiteLimits.MaxResourceOriginsPerSite, BrowserSiteLimits.MaxSites);

    public BrowserSiteMemberChoice? SelectedMember
    {
        get => selectedMember;
        set
        {
            if (SetProperty(ref selectedMember, value) && !suppressMemberLoad && !disposed)
            {
                view = null;
                loadedFingerprint = null;
                needsReload = false;
                Error = null;
                Feedback = null;
                ReplaceRows([]);
                NotifyComputedState();
                _ = LoadAsync();
            }
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value)) NotifyComputedState();
        }
    }

    public bool IsSaving
    {
        get => isSaving;
        private set
        {
            if (SetProperty(ref isSaving, value)) OnPropertyChanged(nameof(CanClose));
        }
    }

    public string? Feedback
    {
        get => feedback;
        private set
        {
            if (SetProperty(ref feedback, value)) OnPropertyChanged(nameof(ShowLifecycleNote));
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value)) OnPropertyChanged(nameof(ShowLifecycleNote));
        }
    }

    public bool HasLoadedView => view is not null;
    public string RevisionLabel => view is null ? string.Empty : Loc.F("Preview.0290", view.Revision);
    public string SiteCountText => Loc.F("Preview.0291", Rows.Count, BrowserSiteLimits.MaxSites);
    public bool CanClose => !IsSaving;
    public bool CanEdit => IsSupported && !IsBusy && HasLoadedView && SelectedMember is not null && !needsReload && IsCurrent;
    public bool CanSwitchMember => !IsBusy && HasMultipleMembers && IsCurrent;
    public bool CanReload => IsSupported && !IsBusy && SelectedMember is not null && IsCurrent;
    public bool CanAddSite => CanEdit && Rows.Count < BrowserSiteLimits.MaxSites;
    public bool ShowUnsupportedBanner => !IsSupported;
    public bool ShowEmptyState => IsSupported && HasMembers && Rows.Count == 0 && !IsBusy;
    public bool ShowNoMembersBanner => IsSupported && !HasMembers;
    public bool ShowLifecycleNote => string.IsNullOrWhiteSpace(Error) && string.IsNullOrWhiteSpace(Feedback) && IsSupported;

    public bool HasChanges
    {
        get
        {
            if (view is null || loadedFingerprint is null) return false;
            var currentFingerprint = BuildRawFingerprint();
            if (!string.Equals(currentFingerprint, loadedFingerprint, StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }
    }

    public bool CanSave => CanEdit && HasChanges;

    private bool IsCurrent => !disposed && source.Generation == connectionGeneration && scopeIsCurrent();

    internal async Task SelectMemberAsync(Guid membershipId)
    {
        var match = MemberChoices.FirstOrDefault(item => item.MembershipId == membershipId);
        if (match is null) return;
        if (selectedMember?.MembershipId == membershipId)
        {
            if (view is null && !IsBusy) await LoadAsync();
            return;
        }

        suppressMemberLoad = true;
        SelectedMember = match;
        suppressMemberLoad = false;
        view = null;
        loadedFingerprint = null;
        needsReload = false;
        Error = null;
        Feedback = null;
        ReplaceRows([]);
        NotifyComputedState();
        await LoadAsync();
    }

    internal async Task LoadAsync()
    {
        if (!IsSupported || SelectedMember is not { } member) return;
        if (!Begin(Loc.T("Preview.0278"))) return;

        var cancellation = lifetime.Token;
        try
        {
            var fetched = await source.GetBrowserSitesAsync(projectId, member.MembershipId, branchId, cancellation);
            if (!CheckScope() || SelectedMember?.MembershipId != fetched.MembershipId) return;
            ApplyLoadedView(fetched);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception exception)
        {
            if (!disposed) Error = UiError.From(exception).Message;
        }
        finally
        {
            Feedback = null;
            IsBusy = false;
        }
    }

    internal void AddSite()
    {
        if (!CanAddSite) return;
        Error = null;
        Feedback = null;
        Rows.Add(new BrowserSiteRowViewModel(
            Rows.Count + 1,
            string.Empty,
            string.Empty,
            OnRowEdited,
            RemoveRow));
        NotifyComputedState();
    }

    internal void RemoveRow(BrowserSiteRowViewModel row)
    {
        if (!CanEdit) return;
        Error = null;
        Feedback = null;
        Rows.Remove(row);
        ReindexRows();
        NotifyComputedState();
    }

    internal async Task<bool> SaveAsync()
    {
        if (!CanSave || view is not { } currentView || SelectedMember is not { } member) return false;
        if (!TryBuildValidatedSites(out var normalizedSites, out var validationError))
        {
            Error = validationError;
            Feedback = null;
            return false;
        }

        if (!Begin(Loc.T("Preview.0279"))) return false;
        IsSaving = true;

        var command = new SetBrowserSitesCommand
        {
            MembershipId = member.MembershipId,
            ExpectedRevision = currentView.Revision,
            BranchId = branchId,
            Sites = normalizedSites
        };
        var attemptFingerprint = JsonSerializer.Serialize(command, HarnessJson.Options);
        if (saveAttempt is not { } prior || !string.Equals(prior.Fingerprint, attemptFingerprint, StringComparison.Ordinal))
        {
            saveAttempt = (attemptFingerprint, $"browser-sites-{Guid.NewGuid():N}");
        }
        var idempotencyKey = saveAttempt.Value.Key;

        try
        {
            var result = await source.SetBrowserSitesAsync(
                projectId,
                command,
                new CommandOptions { IdempotencyKey = idempotencyKey },
                lifetime.Token);
            saveAttempt = null;
            if (!CheckScope() || SelectedMember?.MembershipId != result.Data.MembershipId) return false;

            ApplyLoadedView(result.Data);
            Feedback = normalizedSites.Count == 0 ? Loc.T("Preview.0296") : Loc.T("Preview.0280");
            return true;
        }
        catch (OperationCanceledException) when (disposed)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (disposed) return false;
            var failure = UiError.From(exception);
            if (failure.IsVersionConflict)
            {
                needsReload = true;
                saveAttempt = null;
                Error = TryExtractLatestVersion(exception, out var latestRevision)
                    ? Loc.F("Preview.0281", latestRevision)
                    : failure.Message;
            }
            else
            {
                Error = failure.Message;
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

    internal bool TryBuildValidatedSites(out IReadOnlyList<BrowserSiteAuthorization> normalizedSites, out string? errorMessage)
    {
        normalizedSites = [];
        errorMessage = null;

        if (Rows.Count > BrowserSiteLimits.MaxSites)
        {
            errorMessage = Loc.F("Preview.0288", BrowserSiteLimits.MaxSites);
            return false;
        }

        var result = new List<BrowserSiteAuthorization>(Rows.Count);
        var seenSites = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            var rawOrigin = row.Origin.Trim();
            if (string.IsNullOrEmpty(rawOrigin))
            {
                errorMessage = Loc.F("Preview.0284", i + 1);
                return false;
            }

            if (rawOrigin.Length > BrowserSiteLimits.MaxOriginLength)
            {
                errorMessage = Loc.F("Preview.0286", rawOrigin, BrowserSiteLimits.MaxOriginLength);
                return false;
            }

            if (!TryNormalizeStructuralOrigin(rawOrigin, out var normalizedOrigin) || normalizedOrigin is null)
            {
                errorMessage = Loc.F("Preview.0285", rawOrigin);
                return false;
            }

            if (!seenSites.Add(normalizedOrigin))
            {
                errorMessage = Loc.F("Preview.0287", normalizedOrigin);
                return false;
            }

            var resourceTokens = row.ResourceOriginsText.Split(ResourceOriginSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var resources = new List<string>();
            var seenResources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawResource in resourceTokens)
            {
                if (rawResource.Length > BrowserSiteLimits.MaxOriginLength)
                {
                    errorMessage = Loc.F("Preview.0286", rawResource, BrowserSiteLimits.MaxOriginLength);
                    return false;
                }

                if (!TryNormalizeStructuralOrigin(rawResource, out var normalizedResource) || normalizedResource is null)
                {
                    errorMessage = Loc.F("Preview.0285", rawResource);
                    return false;
                }

                if (!string.Equals(normalizedResource, normalizedOrigin, StringComparison.Ordinal) &&
                    seenResources.Add(normalizedResource))
                {
                    if (resources.Count >= BrowserSiteLimits.MaxResourceOriginsPerSite)
                    {
                        errorMessage = Loc.F("Preview.0289", normalizedOrigin, BrowserSiteLimits.MaxResourceOriginsPerSite);
                        return false;
                    }
                    resources.Add(normalizedResource);
                }
            }

            result.Add(new BrowserSiteAuthorization
            {
                Origin = normalizedOrigin,
                ResourceOrigins = resources
            });
        }

        normalizedSites = result;
        return true;
    }

    internal static bool TryNormalizeStructuralOrigin(string? origin, out string? normalizedOrigin)
    {
        normalizedOrigin = null;
        if (string.IsNullOrEmpty(origin) || origin.Length > BrowserSiteLimits.MaxOriginLength ||
            origin.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            origin.Contains('\\', StringComparison.Ordinal) ||
            origin.Contains('?', StringComparison.Ordinal) ||
            origin.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/")
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        if (uri.Port is <= 0 or > 65535)
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return false;
        }

        var rawHost = (string.IsNullOrEmpty(uri.IdnHost) ? uri.Host : uri.IdnHost).ToLowerInvariant();
        if (string.IsNullOrEmpty(rawHost) || rawHost.EndsWith('.'))
        {
            return false;
        }

        var formattedHost = uri.HostNameType == UriHostNameType.IPv6 && !rawHost.StartsWith('[')
            ? $"[{rawHost}]"
            : rawHost;
        var candidate = uri.IsDefaultPort ? $"{scheme}://{formattedHost}" : $"{scheme}://{formattedHost}:{uri.Port}";
        if (candidate.Length > BrowserSiteLimits.MaxOriginLength)
        {
            return false;
        }

        normalizedOrigin = candidate;
        return true;
    }

    private void ApplyLoadedView(BrowserSiteAuthorizationSetView loaded)
    {
        view = loaded;
        needsReload = false;
        saveAttempt = null;
        ReplaceRows(loaded.Sites);
        loadedFingerprint = BuildRawFingerprint();
        Error = null;
        NotifyComputedState();
    }

    private void ReplaceRows(IReadOnlyList<BrowserSiteAuthorization> sites)
    {
        var items = new List<BrowserSiteRowViewModel>(sites.Count);
        for (var i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            var resourceText = site.ResourceOrigins is { Count: > 0 }
                ? string.Join(Environment.NewLine, site.ResourceOrigins)
                : string.Empty;
            items.Add(new BrowserSiteRowViewModel(i + 1, site.Origin, resourceText, OnRowEdited, RemoveRow));
        }

        Rows.Clear();
        foreach (var item in items) Rows.Add(item);
    }

    private string BuildRawFingerprint() => JsonSerializer.Serialize(
        Rows.Select(row => new
        {
            Origin = row.Origin.Trim(),
            Resources = row.ResourceOriginsText.Split(ResourceOriginSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        }).ToArray(),
        HarnessJson.Options);

    private void ReindexRows()
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            Rows[i].Index = i + 1;
        }
    }

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(SiteCountText));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void OnRowEdited()
    {
        if (!needsReload) Error = null;
        Feedback = null;
        NotifyComputedState();
    }

    private void NotifyComputedState()
    {
        OnPropertyChanged(nameof(HasLoadedView));
        OnPropertyChanged(nameof(RevisionLabel));
        OnPropertyChanged(nameof(SiteCountText));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanSwitchMember));
        OnPropertyChanged(nameof(CanReload));
        OnPropertyChanged(nameof(CanAddSite));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowUnsupportedBanner));
        OnPropertyChanged(nameof(ShowNoMembersBanner));
        OnPropertyChanged(nameof(ShowLifecycleNote));
        CommandManager.InvalidateRequerySuggested();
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
        if (!disposed) Error = Loc.T("Preview.0282");
        return false;
    }

    private static bool TryExtractLatestVersion(Exception exception, out long latestVersion)
    {
        var current = exception is AggregateException { InnerException: { } inner } ? inner : exception;
        if (current is HarnessHubBusinessException { Details: { } details } &&
            details.TryGetValue("latest_version", out var raw) &&
            raw is not null)
        {
            switch (raw)
            {
                case long l:
                    latestVersion = l;
                    return true;
                case int i:
                    latestVersion = i;
                    return true;
                case JsonElement el when el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var jl):
                    latestVersion = jl;
                    return true;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                    latestVersion = parsed;
                    return true;
            }
        }

        latestVersion = 0;
        return false;
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(LimitsLeadText));
        OnPropertyChanged(nameof(RevisionLabel));
        OnPropertyChanged(nameof(SiteCountText));
        foreach (var row in Rows)
        {
            row.Index = row.Index;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        PropertyChangedEventManager.RemoveHandler(AppLocalization.Current, OnLocalizationChanged, string.Empty);
        Rows.CollectionChanged -= OnRowsCollectionChanged;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
