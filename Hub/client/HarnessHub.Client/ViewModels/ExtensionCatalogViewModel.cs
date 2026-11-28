using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;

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

    public event Action<SharedMcpEditorViewModel>? EditorRequested;
    public event Action<SharedSkillEditorViewModel>? SharedSkillEditorRequested;
    public event Action<AddSkillViewModel>? SkillEditorRequested;
    public event Action? CatalogChanged;

    public Guid? TeamId => teamId;
    public bool SupportsUnifiedExtensions => gateway.SupportsUnifiedExtensions;
    public bool ShowsLegacySkillFallback => !SupportsUnifiedExtensions;
    public bool HasLegacySkillRequests => SkillRequests.Count > 0;
    public bool ShowsLegacySkillSection => HasLegacySkillRequests || ShowsLegacySkillFallback;
    public string SkillPrimaryActionText => SupportsUnifiedExtensions ? "新建 / 导入 Skill" : "添加 Skill";
    public int SkillDisplayCount => SupportsUnifiedExtensions ? SharedSkills.Count : SkillRequests.Count;

    public bool IsSharedEmpty => !loading && SharedMcps.Count == 0 && Error is null;
    public bool IsSharedSkillEmpty => SupportsUnifiedExtensions && !loading && SharedSkills.Count == 0 && Error is null;
    public bool IsSkillEmpty => !SupportsUnifiedExtensions && !loading && SkillRequests.Count == 0 && Error is null;
    public bool IsLoading => loading && Sources.Count == 0 && SharedMcps.Count == 0 && SharedSkills.Count == 0;
    public bool IsRefreshing => loading;
    public string RefreshText => loading ? "刷新中…" : "刷新";
    public string LastRefreshedText => lastRefreshed is { } value ? $"更新于 {value.ToLocalTime():HH:mm}" : "";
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

            var connectors = team is { } id ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(id))).Connectors : [];
            if (!Current(owner)) return;
            var active = connectors.Where(item => item.RevokedAt is null).ToArray();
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
                catch (Exception exception)
                {
                    if (!Current(owner)) return;
                    readError = UiError.From(exception).Message;
                    view = previous?.View;
                    failures.Add($"{connector.AgentName ?? "好友"}：{readError}");
                }
                var previousRequests = previous?.SkillRequests.Select(item => item.View).ToArray() ?? Array.Empty<ReceiverSkillRequestView>();
                IReadOnlyList<ReceiverSkillRequestView> requests = previousRequests;
                try
                {
                    requests = (await gateway.AdminAsync(admin => admin.GetReceiverSkillRequestsAsync(connector.ConnectorId))).Requests;
                    if (!Current(owner)) return;
                }
                catch (Exception)
                {
                    if (!Current(owner)) return;
                }
                values.Add(new ExtensionCatalogSource(connector.ConnectorId, connector.AgentName ?? "好友",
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
                Error = "部分接收端目录读取失败：" + string.Join("；", failures);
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
        var editor = skillEditors.FirstOrDefault(candidate => candidate.TeamId == team && candidate.SkillId == item?.View.SkillId);
        if (editor is null)
        {
            var saveStartedAt = 0L;
            editor = new SharedSkillEditorViewModel(gateway, team, item?.View, value =>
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
            skillEditors.Add(editor);
            var current = editor;
            editor.WindowClosed += () => skillEditors.Remove(current);
        }
        SharedSkillEditorRequested?.Invoke(editor);
    }

    private void OpenSkillEditor()
    {
        if (teamId is not { } team) return;
        SkillEditorRequested?.Invoke(new AddSkillViewModel(gateway, team, OnSkillSubmitted));
    }

    private void OnSkillSubmitted(ReceiverSkillRequestView value)
    {
        var source = Sources.FirstOrDefault(candidate => candidate.ConnectorId == value.ConnectorId);
        var item = new ReceiverSkillRequestItem(value.ConnectorId, source?.Name ?? "好友", value);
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
            item.Error = failure.IsVersionConflict ? "MCP 定义刚刚有更新，已刷新。" : failure.Message;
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
            item.Error = failure.IsVersionConflict ? "Skill 定义刚刚有更新，已刷新。" : failure.Message;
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
        ? view?.Catalog is null ? "读取失败 · 没有可用的上次目录" : "读取失败 · 上次目录"
        : view?.Catalog is null ? "尚未提供扩展目录"
        : !view.Online ? "离线 · 上次目录"
        : !view.Catalog.ExclusiveSelection ? "仅提供目录（无隔离注册）"
        : $"{Entries.Count} 项本地扩展";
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
    public string Transport => View.Mcp.Transport == "http" ? "HTTP" : "本机程序";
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
    public string StatusText => View.IsEnabled ? "已启用 · 按需加载" : "已停用";
    public string Availability => !View.IsEnabled ? "已停用（不进入 @ 候选与按需目录）"
        : available == 0 ? "已启用 · 首次实际需求时由接收端按需准备" : $"已启用 · {available} 个接收端已同步目录";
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
    public string FileCountText => $"{View.FileCount} 文件 · {SharedSkillEditorViewModel.FormatBytes(View.TotalBytes)}";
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
    public string StatusText => View.Enabled ? $"已启用 · v{View.Version}" : $"已停用 · v{View.Version}";
    public string AccessibleName => $"{Name}，{(View.Enabled ? "已启用" : "已停用")}，{FileCountText}";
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
    public string DisplayName => string.IsNullOrWhiteSpace(view.DisplayName) ? "未命名 Skill" : view.DisplayName!;
    public ReceiverSkillRequestView View => view;
    public string Status => view.Status;
    public bool IsPending => view.Status == ReceiverSkillRequestStatuses.Pending;
    public bool IsSaved => view.Status == ReceiverSkillRequestStatuses.Saved;
    public bool IsFailed => view.Status == ReceiverSkillRequestStatuses.Failed;
    public bool IsUnsupported => view.Status == ReceiverSkillRequestStatuses.Unsupported;
    public string StatusText => view.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => "已发送，待同步",
        ReceiverSkillRequestStatuses.Saved => "接收端已保存",
        ReceiverSkillRequestStatuses.Failed => "同步失败",
        ReceiverSkillRequestStatuses.Unsupported => "接收端不支持",
        _ => "状态未知"
    };
    public string Detail => view.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => "已发送到 Hub，等待接收端上线后同步；尚未导入。",
        ReceiverSkillRequestStatuses.Saved => "接收端报告已保存文件，等待它出现在扩展目录。",
        ReceiverSkillRequestStatuses.Failed => string.IsNullOrWhiteSpace(view.Error) ? "接收端报告同步失败。" : $"接收端报告失败：{view.Error}",
        ReceiverSkillRequestStatuses.Unsupported => string.IsNullOrWhiteSpace(view.Error) ? "接收端不支持在这个位置添加 Skill。" : $"接收端不支持：{view.Error}",
        _ => $"接收端报告了未知状态：{view.Status}"
    };
    public string AccessibleName => $"{DisplayName}，{StatusText}，接收端 {ReceiverName}";
    public string CreatedText => $"发送于 {view.CreatedAt.ToLocalTime():MM-dd HH:mm}";
}
