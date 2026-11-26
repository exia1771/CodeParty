using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

/// <summary>Team-shared MCP definitions and the receivers' extension / skill request state.</summary>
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
    public ExtensionCatalogViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway; this.resolveTeam = resolveTeam;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => CanRefresh);
        NewMcpCommand = new RelayCommand(() => OpenEditor(null), () => teamId is not null && !loading);
        AddSkillCommand = new RelayCommand(OpenSkillEditor, () => teamId is not null && !loading);
        DismissErrorCommand = new RelayCommand(() => Error = null);
    }
    public ObservableCollection<ExtensionCatalogSource> Sources { get; } = [];
    public ObservableCollection<SharedMcpItem> SharedMcps { get; } = [];
    /// <summary>Flattened skill requests of every receiver, newest sync first; pending is not imported.</summary>
    public ObservableCollection<ReceiverSkillRequestItem> SkillRequests { get; } = [];
    public ICommand RefreshCommand { get; }
    public ICommand NewMcpCommand { get; }
    public ICommand AddSkillCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public event Action<SharedMcpEditorViewModel>? EditorRequested;
    public event Action<AddSkillViewModel>? SkillEditorRequested;
    public bool IsSharedEmpty => !loading && SharedMcps.Count == 0 && Error is null;
    public bool IsSkillEmpty => !loading && SkillRequests.Count == 0 && Error is null;
    public bool IsLoading => loading && Sources.Count == 0;
    /// <summary>True while the only refresh in flight; keeps old data on screen.</summary>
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
        var owner = epoch; loading = true; Changed();
        try
        {
            var team = await resolveTeam();
            if (!Current(owner)) return;
            if (teamId != team)
            {
                teamId = team;
                SharedMcps.Clear();
                Sources.Clear();
                SkillRequests.Clear();
                lastRefreshed = null;
                hasRefreshed = false;
            }
            var shared = team is { } sharedTeam ? (await gateway.AdminAsync(admin => admin.GetSharedMcpsAsync(sharedTeam))).Entries : [];
            if (!Current(owner)) return;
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
                    // Keep this receiver's last successful catalog instead of replacing it with an
                    // empty "not provided" card and claiming a fully successful refresh.
                    readError = UiError.From(exception).Message;
                    view = previous?.View;
                    failures.Add($"{connector.AgentName ?? "好友"}：{readError}");
                }
                var previousRequests = previous?.SkillRequests
                    .Select(item => item.View).ToArray() ?? Array.Empty<ReceiverSkillRequestView>();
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
            Sources.Clear(); foreach (var item in values) Sources.Add(item);
            ApplyShared(shared);
            RebuildSkillRequests();
            if (failures.Count == 0)
            {
                lastRefreshed = DateTimeOffset.Now; hasRefreshed = true;
                Error = null;
            }
            else
            {
                // The rest of the page is current, but at least one receiver kept its previous
                // catalog; do not move "更新于" forward or clear the partial-failure bar.
                Error = "部分接收端目录读取失败：" + string.Join("；", failures);
            }
            dataRevision++;
        }
        catch (Exception exception)
        {
            // Keep the last successful Sources / SharedMcps on screen; the error bar explains the failure.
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
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsSharedEmpty));
        OnPropertyChanged(nameof(IsSkillEmpty));
        OnPropertyChanged(nameof(IsRefreshing));
        OnPropertyChanged(nameof(RefreshText));
        OnPropertyChanged(nameof(LastRefreshedText));
        OnPropertyChanged(nameof(HasRefreshed));
        OnPropertyChanged(nameof(CanRefresh));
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
                // A refresh that started before this save may finish after it. If it has already
                // replaced the page state, do not write the older save response over it; reread.
                var superseded = dataRevision != saveStartedAt;
                if (loading) { epoch++; loading = false; }
                if (!superseded)
                {
                    dataRevision++;
                    var row = SharedMcps.FirstOrDefault(existing => existing.View.McpId == value.McpId);
                    if (row is null) SharedMcps.Add(new SharedMcpItem(this, value)); else row.Update(value);
                    UpdateAvailability();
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
            OnPropertyChanged(nameof(IsSkillEmpty));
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
    private void RebuildSkillRequests()
    {
        SkillRequests.Clear();
        foreach (var source in Sources)
            foreach (var request in source.SkillRequests)
                SkillRequests.Add(request);
        OnPropertyChanged(nameof(IsSkillEmpty));
    }
    private void UpdateAvailability()
    {
        foreach (var row in SharedMcps) row.AvailableReceivers = Sources.Count(source => source.Provides(row.View.ExtensionId));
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
            epoch++; loading = false;
            SharedMcps.Remove(item);
            dataRevision++;
            UpdateAvailability();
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
    /// <summary>An offline receiver still shows its last catalog, faded; text status says why.</summary>
    public bool IsOffline => view is { Online: false };
    public bool IsStale => IsOffline || HasReadError;
    public double ContentOpacity => IsStale ? 0.55 : 1.0;
    public string Status => HasReadError
        ? view?.Catalog is null ? "读取失败 · 没有可用的上次目录" : "读取失败 · 上次目录"
        : view?.Catalog is null ? "尚未提供扩展目录"
        : !view.Online ? "离线 · 上次目录"
        : !view.Catalog.ExclusiveSelection ? "尚不支持会话独立导入"
        : $"{Entries.Count} 项本地扩展 · 可按会话导入";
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
    private bool busy, confirming;
    private string? error;
    private int available;
    public SharedMcpItem(ExtensionCatalogViewModel owner, SharedMcpView view)
    {
        View = view;
        EditCommand = new RelayCommand(() => owner.OpenEditor(this), () => !busy);
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteAsync(this), () => !busy);
        CancelDeleteCommand = new RelayCommand(() => { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }, () => !busy);
    }
    public SharedMcpView View { get; private set; }
    public string Name => View.DisplayName;
    public string? Description => View.Description;
    public string Transport => View.Mcp.Transport == "http" ? "HTTP" : "本机程序";
    public string Availability => available == 0 ? "等待接收端同步" : $"{available} 个接收端已同步";
    public int AvailableReceivers { get => available; set { if (SetProperty(ref available, value)) OnPropertyChanged(nameof(Availability)); } }
    public string DeleteKey { get; private set; } = "shared-mcp-delete-" + Guid.NewGuid().ToString("N");
    public bool IsBusy => busy;
    public bool IsConfirmingDelete => confirming;
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    internal void BeginConfirmation() { confirming = true; Error = null; DeleteKey = "shared-mcp-delete-" + Guid.NewGuid().ToString("N"); OnPropertyChanged(nameof(IsConfirmingDelete)); }
    internal void SetBusy(bool value) { busy = value; OnPropertyChanged(nameof(IsBusy)); CommandManager.InvalidateRequerySuggested(); }
    public void Update(SharedMcpView value)
    {
        if (value.Version < View.Version) return;
        if (value.Version != View.Version) { confirming = false; OnPropertyChanged(nameof(IsConfirmingDelete)); }
        View = value;
        foreach (var name in new[] { nameof(Name), nameof(Description), nameof(Transport), nameof(Availability) }) OnPropertyChanged(name);
    }
}

/// <summary>One queued receiver skill request. Pending means the Hub sent it, not that it is imported.</summary>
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
