using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

/// <summary>Unified team-shared MCP & Skill catalog plus legacy receiver-local read-only fallback.</summary>
public sealed class ExtensionCatalogViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private bool opened, loading;
    private long epoch;
    private long dataRevision;
    private string? error;
    private string? skillImportError;
    private Guid? teamId;
    private DateTimeOffset? lastRefreshed;
    private bool hasRefreshed;
    private readonly List<SharedMcpEditorViewModel> editors = [];
    private readonly List<SharedSkillEditorViewModel> skillEditors = [];

    public ExtensionCatalogViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => CanRefresh);
        NewMcpCommand = new RelayCommand(() => OpenEditor(null), () => teamId is not null && !loading);
        NewSkillCommand = new RelayCommand(() =>
        {
            if (SupportsUnifiedExtensions) OpenSharedSkillEditor(null);
            else OpenSkillEditor();
        }, () => teamId is not null && !loading);
        AddSkillCommand = new RelayCommand(OpenSkillEditor, () => teamId is not null && !loading);
        DismissErrorCommand = new RelayCommand(() => Error = null);
        DismissSkillImportErrorCommand = new RelayCommand(() => SkillImportError = null);
        ObserveLanguage(nameof(SkillPrimaryActionText), nameof(RefreshText), nameof(LastRefreshedText));
    }

    public ObservableCollection<ExtensionCatalogSource> Sources { get; } = [];
    public ObservableCollection<SharedMcpItem> SharedMcps { get; } = [];
    public ObservableCollection<SharedSkillItem> SharedSkills { get; } = [];
    /// <summary>Legacy queued receiver skill requests (read-only fallback / migration view).</summary>
    public ObservableCollection<ReceiverSkillRequestItem> SkillRequests { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand NewMcpCommand { get; }
    public ICommand NewSkillCommand { get; }
    public ICommand AddSkillCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand DismissSkillImportErrorCommand { get; }

    public event Action<SharedMcpEditorViewModel>? EditorRequested;
    public event Action<SharedSkillEditorViewModel>? SharedSkillEditorRequested;
    public event Action<AddSkillViewModel>? SkillEditorRequested;
    public event Action? CatalogChanged;

    public Guid? TeamId => teamId;
    public bool SupportsUnifiedExtensions => gateway.SupportsUnifiedExtensions;
    public bool ShowsLegacySkillFallback => !SupportsUnifiedExtensions;
    public bool HasLegacySkillRequests => SkillRequests.Count > 0;
    public bool ShowsLegacySkillSection => HasLegacySkillRequests || ShowsLegacySkillFallback;
    public string SkillPrimaryActionText => SupportsUnifiedExtensions ? Loc.T("Settings.0060") : Loc.T("Settings.0001");
    public int SkillDisplayCount => SupportsUnifiedExtensions ? SharedSkills.Count : SkillRequests.Count;

    public bool IsSharedEmpty => !loading && SharedMcps.Count == 0 && Error is null;
    public bool IsSharedSkillEmpty => SupportsUnifiedExtensions && !loading && SharedSkills.Count == 0 && Error is null;
    public bool IsSkillEmpty => !SupportsUnifiedExtensions && !loading && SkillRequests.Count == 0 && Error is null;
    public bool IsLoading => loading && Sources.Count == 0 && SharedMcps.Count == 0 && SharedSkills.Count == 0;
    public bool IsRefreshing => loading;
    public string RefreshText => loading ? Loc.T("Settings.0003") : Loc.T("Common.Refresh");
    public string LastRefreshedText => lastRefreshed is { } value ? Loc.F("Settings.0061", value.ToLocalTime()) : "";
    public bool HasRefreshed => hasRefreshed;
    public bool CanRefresh => opened && !loading;
    public bool IsEmpty => !loading && Sources.Count == 0 && Error is null;

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                Changed();
            }
        }
    }
    public bool HasError => Error is not null;

    /// <summary>
    /// A rejected file drop. Kept apart from catalog load errors so the list, empty state and
    /// retry affordances stay available while the user corrects the dropped item.
    /// </summary>
    public string? SkillImportError
    {
        get => skillImportError;
        private set
        {
            if (SetProperty(ref skillImportError, value)) OnPropertyChanged(nameof(HasSkillImportError));
        }
    }
    public bool HasSkillImportError => SkillImportError is not null;

    public IReadOnlyList<ExtensionReferenceViewModel> EnabledReferences()
    {
        var list = new List<ExtensionReferenceViewModel>(SharedMcps.Count + SharedSkills.Count);
        foreach (var item in SharedMcps)
            if (item.View.IsEnabled) list.Add(ExtensionReferenceViewModel.FromMcp(item.View));
        foreach (var item in SharedSkills)
            if (item.View.Enabled) list.Add(ExtensionReferenceViewModel.FromSkill(item.View));
        return list;
    }

    public async Task OpenAsync()
    {
        opened = true;
        Changed();
        await RefreshAsync();
    }

    public void Close() { opened = false; epoch++; loading = false; Changed(); }

    public async Task RefreshAsync()
    {
        if (!opened || loading) return;
        var owner = epoch;
        loading = true;
        Changed();
        try
        {
            var team = await resolveTeam();
            if (!Current(owner)) return;
            if (teamId != team)
            {
                teamId = team;
                SharedMcps.Clear();
                SharedSkills.Clear();
                Sources.Clear();
                SkillRequests.Clear();
                lastRefreshed = null;
                hasRefreshed = false;
            }
            var shared = team is { } sharedTeam ? (await gateway.AdminAsync(admin => admin.GetSharedMcpsAsync(sharedTeam))).Entries : [];
            if (!Current(owner)) return;

            IReadOnlyList<SharedSkillView> skills = [];
            if (team is { } skillTeam && SupportsUnifiedExtensions)
            {
                try
                {
                    skills = (await gateway.AdminAsync(admin => admin.GetSharedSkillsAsync(skillTeam))).Entries;
                    if (!Current(owner)) return;
                }
                catch (NotSupportedException)
                {
                    skills = [];
                }
            }

            var agents = team is { } agentTeam ? (await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(agentTeam))).Agents : [];
            if (!Current(owner)) return;
            var activeAgentIds = agents.Where(agent => !agent.Archived).Select(agent => agent.AgentId).ToHashSet();

            var connectors = team is { } id ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(id))).Connectors : [];
            if (!Current(owner)) return;
            var active = connectors.Where(item => item.RevokedAt is null && activeAgentIds.Contains(item.AgentId)).ToArray();
            var sharedIds = shared.Select(item => item.ExtensionId).ToHashSet(StringComparer.Ordinal);
            var values = new List<ExtensionCatalogSource>();
            var failures = new List<string>();
            foreach (var connector in active)
            {
                var previous = Sources.FirstOrDefault(source => source.ConnectorId == connector.ConnectorId);
                ReceiverExtensionsView? view = null;
                string? readError = null;
                try
                {
                    view = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connector.ConnectorId));
                    if (!Current(owner)) return;
                }
                catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.NotFound)
                {
                    if (!Current(owner)) return;
                    continue;
                }
                catch (Exception exception)
                {
                    if (!Current(owner)) return;
                    readError = UiError.From(exception).Message;
                    view = previous?.View;
                    failures.Add($"{connector.AgentName ?? Loc.T("Ui.0046")}：{readError}");
                }
                var previousRequests = previous?.SkillRequests.Select(item => item.View).ToArray() ?? Array.Empty<ReceiverSkillRequestView>();
                IReadOnlyList<ReceiverSkillRequestView> requests = previousRequests;
                try
                {
                    requests = (await gateway.AdminAsync(admin => admin.GetReceiverSkillRequestsAsync(connector.ConnectorId))).Requests;
                    if (!Current(owner)) return;
                }
                catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.NotFound)
                {
                    if (!Current(owner)) return;
                    if (readError is null) continue;
                }
                catch (Exception)
                {
                    if (!Current(owner)) return;
                }
                values.Add(new ExtensionCatalogSource(connector.ConnectorId, connector.AgentName ?? Loc.T("Ui.0046"),
                    connector.HarnessName ?? connector.EntryType, view, sharedIds, requests, readError));
            }
            Sources.Clear();
            foreach (var item in values) Sources.Add(item);
            ApplyShared(shared);
            ApplySharedSkills(skills);
            RebuildSkillRequests();
            if (failures.Count == 0)
            {
                lastRefreshed = DateTimeOffset.Now;
                hasRefreshed = true;
                Error = null;
            }
            else
            {
                Error = Loc.T("Settings.0062") + string.Join("；", failures);
            }
            dataRevision++;
            CatalogChanged?.Invoke();
        }
        catch (Exception exception)
        {
            if (Current(owner)) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (Current(owner)) { loading = false; Changed(); }
        }
    }

    private bool Current(long owner) => opened && epoch == owner;

    private void Changed()
    {
        foreach (var name in new[]
        {
            nameof(SupportsUnifiedExtensions), nameof(ShowsLegacySkillFallback), nameof(HasLegacySkillRequests),
            nameof(ShowsLegacySkillSection), nameof(SkillPrimaryActionText), nameof(SkillDisplayCount),
            nameof(IsLoading), nameof(IsEmpty), nameof(IsSharedEmpty), nameof(IsSharedSkillEmpty),
            nameof(IsSkillEmpty), nameof(IsRefreshing), nameof(RefreshText), nameof(LastRefreshedText),
            nameof(HasRefreshed), nameof(CanRefresh)
        })
        {
            OnPropertyChanged(name);
        }
        CommandManager.InvalidateRequerySuggested();
    }

    public void OpenEditor(SharedMcpItem? item)
    {
        if (teamId is not { } team) return;
        var editor = editors.FirstOrDefault(candidate => candidate.TeamId == team && candidate.McpId == item?.View.McpId);
        if (editor is null)
        {
            var saveStartedAt = 0L;
            editor = new SharedMcpEditorViewModel(gateway, team, item?.View, value =>
            {
                if (teamId != value.TeamId) return;
                var superseded = dataRevision != saveStartedAt;
                if (loading) { epoch++; loading = false; }
                if (!superseded)
                {
                    dataRevision++;
                    var row = SharedMcps.FirstOrDefault(existing => existing.View.McpId == value.McpId);
                    if (row is null) SharedMcps.Add(new SharedMcpItem(this, value)); else row.Update(value);
                    UpdateAvailability();
                    CatalogChanged?.Invoke();
                }
                Changed();
                if (superseded) _ = RefreshAsync();
            });
            editor.SaveStarted += () => saveStartedAt = dataRevision;
            editors.Add(editor);
            var current = editor;
            editor.WindowClosed += () => editors.Remove(current);
        }
        EditorRequested?.Invoke(editor);
    }

    public void OpenSharedSkillEditor(SharedSkillItem? item)
    {
        if (teamId is not { } team) return;
        SkillImportError = null;
        var editor = skillEditors.FirstOrDefault(candidate => candidate.TeamId == team && candidate.SkillId == item?.View.SkillId);
        if (editor is null)
        {
            editor = CreateSkillEditor(team, item?.View);
            TrackSkillEditor(editor);
        }
        SharedSkillEditorRequested?.Invoke(editor);
    }

    /// <summary>
    /// Imports one dropped folder, ZIP / tar.gz / tgz archive, or SKILL.md into a fresh
    /// "New / Import Skill" draft. A dropped folder imports the full bundle; a dropped SKILL.md
    /// imports only that file. The draft is never saved automatically, and an existing new-skill
    /// draft is never reused, so a drop cannot overwrite what the user is editing.
    /// </summary>
    public bool ImportDroppedSkill(IReadOnlyList<string> paths)
    {
        SkillImportError = null;
        if (paths.Count == 0) return false;
        if (paths.Count > 1) { SkillImportError = Loc.T("Settings.0587"); return false; }
        var path = paths[0];
        string? folder = null, file = null, archive = null;
        if (Directory.Exists(path))
        {
            folder = path;
        }
        else if (File.Exists(path))
        {
            if (string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                file = path;
            else if (IsSkillArchive(path)) archive = path;
            else { SkillImportError = Loc.T("Settings.0588"); return false; }
        }
        else
        {
            SkillImportError = Loc.T("Settings.0590");
            return false;
        }

        if (teamId is not { } team)
        {
            SkillImportError = Loc.T("Settings.0589");
            return false;
        }

        var editor = CreateSkillEditor(team, null);
        if (folder is not null) editor.ImportDirectory(folder);
        else if (file is not null) editor.ImportSkillFile(file);
        else editor.ImportArchive(archive!);
        if (editor.Error is { } message)
        {
            SkillImportError = message;
            return false;
        }

        TrackSkillEditor(editor);
        SharedSkillEditorRequested?.Invoke(editor);
        return true;
    }

    private static bool IsSkillArchive(string path) =>
        path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

    private SharedSkillEditorViewModel CreateSkillEditor(Guid team, SharedSkillView? view)
    {
        var saveStartedAt = 0L;
        var editor = new SharedSkillEditorViewModel(gateway, team, view, value =>
        {
            if (teamId != value.TeamId) return;
            var superseded = dataRevision != saveStartedAt;
            if (loading) { epoch++; loading = false; }
            if (!superseded)
            {
                dataRevision++;
                var row = SharedSkills.FirstOrDefault(existing => existing.View.SkillId == value.SkillId);
                if (row is null) SharedSkills.Add(new SharedSkillItem(this, value)); else row.Update(value);
                CatalogChanged?.Invoke();
            }
            Changed();
            if (superseded) _ = RefreshAsync();
        });
        editor.SaveStarted += () => saveStartedAt = dataRevision;
        return editor;
    }

    private void TrackSkillEditor(SharedSkillEditorViewModel editor)
    {
        skillEditors.Add(editor);
        editor.WindowClosed += () => skillEditors.Remove(editor);
    }

    private void OpenSkillEditor()
    {
        if (teamId is not { } team) return;
        SkillEditorRequested?.Invoke(new AddSkillViewModel(gateway, team, OnSkillSubmitted));
    }

    private void OnSkillSubmitted(ReceiverSkillRequestView value)
    {
        var source = Sources.FirstOrDefault(candidate => candidate.ConnectorId == value.ConnectorId);
        var item = new ReceiverSkillRequestItem(value.ConnectorId, source?.Name ?? Loc.T("Ui.0046"), value);
        if (source is null)
        {
            SkillRequests.Insert(0, item);
            Changed();
        }
        else
        {
            source.AddSkillRequest(item);
            RebuildSkillRequests();
        }
        dataRevision++;
    }

    private void ApplyShared(IReadOnlyList<SharedMcpView> entries)
    {
        foreach (var stale in SharedMcps.Where(item => entries.All(value => value.McpId != item.View.McpId)).ToArray()) SharedMcps.Remove(stale);
        foreach (var value in entries)
        {
            var row = SharedMcps.FirstOrDefault(item => item.View.McpId == value.McpId);
            if (row is null) SharedMcps.Add(new SharedMcpItem(this, value)); else row.Update(value);
        }
        UpdateAvailability();
    }

    private void ApplySharedSkills(IReadOnlyList<SharedSkillView> entries)
    {
        foreach (var stale in SharedSkills.Where(item => entries.All(value => value.SkillId != item.View.SkillId)).ToArray()) SharedSkills.Remove(stale);
        foreach (var value in entries)
        {
            var row = SharedSkills.FirstOrDefault(item => item.View.SkillId == value.SkillId);
            if (row is null) SharedSkills.Add(new SharedSkillItem(this, value)); else row.Update(value);
        }
    }

    private void RebuildSkillRequests()
    {
        SkillRequests.Clear();
        foreach (var source in Sources)
            foreach (var request in source.SkillRequests)
                SkillRequests.Add(request);
        Changed();
    }

    private void UpdateAvailability()
    {
        foreach (var row in SharedMcps) row.AvailableReceivers = Sources.Count(source => source.Provides(row.View.ExtensionId));
    }

    internal async Task SetMcpEnabledAsync(SharedMcpItem item, bool enabled)
    {
        if (item.IsBusy || !SupportsUnifiedExtensions) return;
        var view = item.View;
        item.Error = null;
        item.SetBusy(true);
        try
        {
            var result = await gateway.AdminAsync(admin => admin.SetSharedMcpEnabledAsync(
                view.McpId,
                new SetSharedMcpEnabledCommand { ExpectedVersion = view.Version, Enabled = enabled },
                new CommandOptions { IdempotencyKey = "shared-mcp-toggle-" + Guid.NewGuid().ToString("N") }));
            item.Update(result.Data);
            dataRevision++;
            CatalogChanged?.Invoke();
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            item.Error = failure.IsVersionConflict ? Loc.T("Settings.0063") : failure.Message;
            if (failure.IsVersionConflict) _ = RefreshAsync();
        }
        finally
        {
            item.SetBusy(false);
        }
    }

    internal async Task DeleteAsync(SharedMcpItem item)
    {
        if (item.IsBusy) return;
        if (!item.IsConfirmingDelete) { item.BeginConfirmation(); return; }
        var view = item.View;
        item.SetBusy(true);
        try
        {
            await gateway.AdminAsync(admin => admin.DeleteSharedMcpAsync(view.McpId, new DeleteSharedMcpCommand { ExpectedVersion = view.Version }, new CommandOptions { IdempotencyKey = item.DeleteKey }));
            epoch++;
            loading = false;
            SharedMcps.Remove(item);
            dataRevision++;
            UpdateAvailability();
            CatalogChanged?.Invoke();
            Changed();
        }
        catch (Exception exception) { item.Error = UiError.From(exception).Message; }
        finally { item.SetBusy(false); }
    }

    internal async Task SetSkillEnabledAsync(SharedSkillItem item, bool enabled)
    {
        if (item.IsBusy || !SupportsUnifiedExtensions) return;
        var view = item.View;
        item.Error = null;
        item.SetBusy(true);
        try
        {
            var result = await gateway.AdminAsync(admin => admin.SetSharedSkillEnabledAsync(
                view.SkillId,
                new SetSharedSkillEnabledCommand { ExpectedVersion = view.Version, Enabled = enabled },
                new CommandOptions { IdempotencyKey = "shared-skill-toggle-" + Guid.NewGuid().ToString("N") }));
            item.Update(result.Data);
            dataRevision++;
            CatalogChanged?.Invoke();
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            item.Error = failure.IsVersionConflict ? Loc.T("Settings.0064") : failure.Message;
            if (failure.IsVersionConflict) _ = RefreshAsync();
        }
        finally
        {
            item.SetBusy(false);
        }
    }

    internal async Task DeleteSkillAsync(SharedSkillItem item)
    {
        if (item.IsBusy) return;
        if (!item.IsConfirmingDelete) { item.BeginConfirmation(); return; }
        var view = item.View;
        item.SetBusy(true);
        try
        {
            await gateway.AdminAsync(admin => admin.DeleteSharedSkillAsync(
                view.SkillId,
                new DeleteSharedSkillCommand { ExpectedVersion = view.Version },
                new CommandOptions { IdempotencyKey = item.DeleteKey }));
            epoch++;
            loading = false;
            SharedSkills.Remove(item);
            dataRevision++;
            CatalogChanged?.Invoke();
            Changed();
        }
        catch (Exception exception) { item.Error = UiError.From(exception).Message; }
        finally { item.SetBusy(false); }
    }
}

public sealed class ExtensionCatalogSource(Guid connectorId, string name, string harness, ReceiverExtensionsView? view,
    IReadOnlySet<string>? sharedIds = null, IReadOnlyList<ReceiverSkillRequestView>? requests = null, string? readError = null) : ObservableObject
{
    private readonly ObservableCollection<ReceiverSkillRequestItem> skillRequests =
        new(requests?.Select(item => new ReceiverSkillRequestItem(connectorId, name, item)) ?? Enumerable.Empty<ReceiverSkillRequestItem>());
    public Guid ConnectorId => connectorId;
    public string Name => name;
    public string Harness => harness;
    public ReceiverExtensionsView? View => view;
    public string? ReadError => readError;
    public bool HasReadError => readError is not null;
    public IReadOnlyList<ExtensionChoice> Entries => view?.Catalog?.Entries.Where(item => sharedIds?.Contains(item.ExtensionId) != true).Select(item => new ExtensionChoice(item)).ToArray() ?? [];
    public ObservableCollection<ReceiverSkillRequestItem> SkillRequests => skillRequests;
    public bool HasSkillRequests => skillRequests.Count > 0;
    public bool Provides(string id) => view is { Online: true, Catalog: { } catalog } && catalog.Entries.Any(item => item.ExtensionId == id);
    public bool IsOffline => view is { Online: false };
    public bool IsStale => IsOffline || HasReadError;
    public double ContentOpacity => IsStale ? 0.55 : 1.0;
    public string Status => HasReadError
        ? view?.Catalog is null ? Loc.T("Settings.0065") : Loc.T("Settings.0066")
        : view?.Catalog is null ? Loc.T("Settings.0067")
        : !view.Online ? Loc.T("Settings.0068")
        : !view.Catalog.ExclusiveSelection ? Loc.T("Settings.0069")
        : Loc.F("Settings.0070", Entries.Count);
    public string ReadErrorText => readError ?? "";
    internal void AddSkillRequest(ReceiverSkillRequestItem item)
    {
        var existing = skillRequests.FirstOrDefault(candidate => candidate.RequestId == item.RequestId);
        if (existing is not null) skillRequests.Remove(existing);
        skillRequests.Insert(0, item);
        OnPropertyChanged(nameof(HasSkillRequests));
    }
}

public sealed class SharedMcpItem : ObservableObject
{
    private readonly ExtensionCatalogViewModel owner;
    private bool busy, confirming;
    private string? error;
    private int available;
    public SharedMcpItem(ExtensionCatalogViewModel owner, SharedMcpView view)
    {
        this.owner = owner;
        View = view;
        EditCommand = new RelayCommand(() => owner.OpenEditor(this), () => !busy);
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteAsync(this), () => !busy);
        CancelDeleteCommand = new RelayCommand(() => { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }, () => !busy);
    }
    public SharedMcpView View { get; private set; }
    public string Name => View.DisplayName;
    public string? Description => View.Description;
    public string Transport => View.Mcp.Transport == "http" ? "HTTP" : Loc.T("Settings.0071");
    public bool IsEnabled
    {
        get => View.IsEnabled;
        set
        {
            if (value == View.IsEnabled) return;
            _ = owner.SetMcpEnabledAsync(this, value);
            OnPropertyChanged();
        }
    }
    public bool CanToggle => !busy && owner.SupportsUnifiedExtensions;
    public string StatusText => View.IsEnabled ? Loc.T("Settings.0072") : Loc.T("Settings.0073");
    public string Availability => !View.IsEnabled ? Loc.T("Settings.0074")
        : available == 0 ? Loc.T("Settings.0075") : Loc.F("Settings.0076", available);
    public int AvailableReceivers { get => available; set { if (SetProperty(ref available, value)) OnPropertyChanged(nameof(Availability)); } }
    public string DeleteKey { get; private set; } = "shared-mcp-delete-" + Guid.NewGuid().ToString("N");
    public bool IsBusy => busy;
    public bool IsConfirmingDelete => confirming;
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    internal void BeginConfirmation() { confirming = true; Error = null; DeleteKey = "shared-mcp-delete-" + Guid.NewGuid().ToString("N"); OnPropertyChanged(nameof(IsConfirmingDelete)); }
    internal void SetBusy(bool value) { busy = value; OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(CanToggle)); CommandManager.InvalidateRequerySuggested(); }
    public void Update(SharedMcpView value)
    {
        if (value.Version < View.Version) return;
        if (value.Version != View.Version) { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }
        View = value;
        foreach (var name in new[] { nameof(Name), nameof(Description), nameof(Transport), nameof(IsEnabled), nameof(CanToggle), nameof(StatusText), nameof(Availability) })
            OnPropertyChanged(name);
    }
}

public sealed class SharedSkillItem : ObservableObject
{
    private readonly ExtensionCatalogViewModel owner;
    private bool busy, confirming;
    private string? error;

    public SharedSkillItem(ExtensionCatalogViewModel owner, SharedSkillView view)
    {
        this.owner = owner;
        View = view;
        EditCommand = new RelayCommand(() => owner.OpenSharedSkillEditor(this), () => !busy);
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteSkillAsync(this), () => !busy);
        CancelDeleteCommand = new RelayCommand(() => { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }, () => !busy);
    }

    public SharedSkillView View { get; private set; }
    public string Name => View.DisplayName;
    public string? Description => View.Description;
    public string FileCountText => Loc.F("Settings.0077", View.FileCount, SharedSkillEditorViewModel.FormatBytes(View.TotalBytes));
    public bool IsEnabled
    {
        get => View.Enabled;
        set
        {
            if (value == View.Enabled) return;
            _ = owner.SetSkillEnabledAsync(this, value);
            OnPropertyChanged();
        }
    }
    public bool CanToggle => !busy && owner.SupportsUnifiedExtensions;
    public string StatusText => View.Enabled ? Loc.F("Settings.0078", View.Version) : Loc.F("Settings.0079", View.Version);
    public string AccessibleName => $"{Name}，{(View.Enabled ? Loc.T("Settings.0080") : Loc.T("Settings.0073"))}，{FileCountText}";
    public string DeleteKey { get; private set; } = "shared-skill-delete-" + Guid.NewGuid().ToString("N");
    public bool IsBusy => busy;
    public bool IsConfirmingDelete => confirming;
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    internal void BeginConfirmation() { confirming = true; Error = null; DeleteKey = "shared-skill-delete-" + Guid.NewGuid().ToString("N"); OnPropertyChanged(nameof(IsConfirmingDelete)); }
    internal void SetBusy(bool value) { busy = value; OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(CanToggle)); CommandManager.InvalidateRequerySuggested(); }

    public void Update(SharedSkillView value)
    {
        if (value.Version < View.Version) return;
        if (value.Version != View.Version) { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }
        View = value;
        foreach (var name in new[] { nameof(Name), nameof(Description), nameof(FileCountText), nameof(IsEnabled), nameof(CanToggle), nameof(StatusText), nameof(AccessibleName) })
            OnPropertyChanged(name);
    }
}

/// <summary>One queued legacy receiver skill request. Pending means the Hub sent it, not that it is imported.</summary>
public sealed class ReceiverSkillRequestItem(Guid connectorId, string receiverName, ReceiverSkillRequestView view)
{
    public Guid RequestId => view.RequestId;
    public Guid ConnectorId => connectorId;
    public string ReceiverName => receiverName;
    public string Path => view.Path;
    public string? Description => view.Description;
    public string DisplayName => string.IsNullOrWhiteSpace(view.DisplayName) ? Loc.T("Settings.0081") : view.DisplayName!;
    public ReceiverSkillRequestView View => view;
    public string Status => view.Status;
    public bool IsPending => view.Status == ReceiverSkillRequestStatuses.Pending;
    public bool IsSaved => view.Status == ReceiverSkillRequestStatuses.Saved;
    public bool IsFailed => view.Status == ReceiverSkillRequestStatuses.Failed;
    public bool IsUnsupported => view.Status == ReceiverSkillRequestStatuses.Unsupported;
    public string StatusText => view.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => Loc.T("Settings.0082"),
        ReceiverSkillRequestStatuses.Saved => Loc.T("Settings.0083"),
        ReceiverSkillRequestStatuses.Failed => Loc.T("Settings.0014"),
        ReceiverSkillRequestStatuses.Unsupported => Loc.T("Settings.0015"),
        _ => Loc.T("Usage.0037")
    };
    public string Detail => view.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => Loc.T("Settings.0084"),
        ReceiverSkillRequestStatuses.Saved => Loc.T("Settings.0085"),
        ReceiverSkillRequestStatuses.Failed => string.IsNullOrWhiteSpace(view.Error) ? Loc.T("Settings.0086") : Loc.F("Settings.0087", view.Error),
        ReceiverSkillRequestStatuses.Unsupported => string.IsNullOrWhiteSpace(view.Error) ? Loc.T("Settings.0021") : Loc.F("Settings.0088", view.Error),
        _ => Loc.F("Settings.0023", view.Status)
    };
    public string AccessibleName => Loc.F("Settings.0089", DisplayName, StatusText, ReceiverName);
    public string CreatedText => Loc.F("Settings.0090", view.CreatedAt.ToLocalTime());
}
