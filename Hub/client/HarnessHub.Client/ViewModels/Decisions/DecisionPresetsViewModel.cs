using System.Collections.ObjectModel;
using System.Windows.Data;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>
/// 全部设置 → Decision API → 预设: the team's named presets (each a simple task → friend rule set). The page only lists
/// existing presets (name, rule count, unusable rows) and expands one read-only; 新建 / 编辑 open the rule-set window,
/// and delete asks for confirmation on the card. Group chats copy a preset with 「从预设导入」, so editing a preset
/// later does not change groups that already imported it.
/// </summary>
public sealed class DecisionPresetsViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private readonly List<DecisionRuleSetEditorViewModel> editors = [];
    private readonly Dictionary<DecisionRuleSetEditorViewModel, Guid?> editorTargets = [];
    private DecisionPresetCatalogView? catalog;
    private Guid? teamId;
    private bool opened, loading;
    private long epoch;
    private string? error;
    private string filterText = string.Empty;
    private ListCollectionView? filteredItems;

    public DecisionPresetsViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        NewCommand = new RelayCommand(() => OpenEditor(null, null), () => catalog is not null && !loading);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => opened && !loading && IsSupported);
        DismissErrorCommand = new RelayCommand(() => Error = null);
    }

    public ObservableCollection<DecisionPresetItem> Items { get; } = [];

    // Keep the catalog and its editable/expanded rows intact. Only this page filters the view.
    public ListCollectionView FilteredItems => filteredItems ??= new ListCollectionView(Items)
    {
        Filter = row => ((DecisionPresetItem)row).Name.Contains(filterText.Trim(), StringComparison.OrdinalIgnoreCase)
    };

    public string FilterText
    {
        get => filterText;
        set
        {
            if (!SetProperty(ref filterText, value)) return;
            filteredItems?.Refresh();
            OnPropertyChanged(nameof(ShowsNoMatches));
        }
    }

    public bool ShowsNoMatches => IsSupported && !loading && !HasError && Items.Count > 0
        && !string.IsNullOrWhiteSpace(filterText) && FilteredItems.IsEmpty;

    public ICommand NewCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public event Action<DecisionRuleSetEditorViewModel>? EditorRequested;

    public bool IsSupported => gateway.SupportsDecisionApi;
    public bool IsUnsupported => !IsSupported;
    public string UnsupportedText => DecisionText.UnsupportedNotice;
    public bool ShowsNoTeam => IsSupported && opened && !loading && teamId is null && Error is null;
    public bool IsLoading => loading && catalog is null;
    public bool IsEmpty => IsSupported && !loading && catalog is not null && Items.Count == 0;

    public string? Error
    {
        get => error;
        private set
        {
            if (!SetProperty(ref error, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ShowsNoMatches));
        }
    }

    public bool HasError => Error is not null;

    internal ServiceGateway Gateway => gateway;
    internal Guid? TeamId => teamId;

    public async Task OpenAsync()
    {
        opened = true;
        Changed();
        await RefreshAsync();
    }

    public void Close()
    {
        opened = false;
        epoch++;
        loading = false;
        CancelAllConfirmations();
        FilterText = string.Empty;
        Changed();
    }

    public void OnConnectionChanged()
    {
        Changed();
        if (opened && IsSupported) _ = RefreshAsync();
    }

    public void Reset()
    {
        epoch++;
        loading = false;
        catalog = null;
        teamId = null;
        FilterText = string.Empty;
        Items.Clear();
        Error = null;
        Changed();
    }

    public async Task RefreshAsync()
    {
        if (!opened || loading) return;
        if (!IsSupported)
        {
            Changed();
            return;
        }

        var owner = ++epoch;
        loading = true;
        Changed();
        try
        {
            var team = await resolveTeam();
            if (owner != epoch) return;
            if (team != teamId)
            {
                if (teamId is not null) FilterText = string.Empty;
                teamId = team;
                catalog = null;
                Items.Clear();
            }

            if (team is not { } id)
            {
                Error = null;
                return;
            }

            var value = await gateway.AdminAsync(admin => admin.GetDecisionPresetsAsync(id));
            if (owner != epoch || teamId != value.TeamId) return;
            ApplyCatalog(value);
            Error = null;
            foreach (var item in Items.Where(item => item.IsExpanded)) _ = item.LoadDetailAsync(force: true);
        }
        catch (Exception exception)
        {
            if (owner == epoch) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (owner == epoch)
            {
                loading = false;
                Changed();
            }
        }
    }

    internal void ApplyCatalog(DecisionPresetCatalogView value)
    {
        catalog = value;
        foreach (var stale in Items.Where(item => value.Presets.All(preset => preset.PresetId != item.PresetId)).ToArray())
        {
            Items.Remove(stale);
        }

        for (var index = 0; index < value.Presets.Count; index++)
        {
            var summary = value.Presets[index];
            var row = Items.FirstOrDefault(item => item.PresetId == summary.PresetId);
            if (row is null)
            {
                Items.Insert(Math.Min(index, Items.Count), new DecisionPresetItem(this, summary));
            }
            else
            {
                row.Update(summary);
                var current = Items.IndexOf(row);
                if (current != index && index < Items.Count) Items.Move(current, index);
            }
        }

        CatalogChanged();
    }

    private void CatalogChanged()
    {
        // An in-place rename can move a row into or out of the filtered view.
        if (!string.IsNullOrWhiteSpace(filterText)) filteredItems?.Refresh();
        Changed();
    }

    /// <summary>A saved preset: refresh its card from the returned detail, then re-read the catalog for ordering.</summary>
    private void ApplySaved(DecisionPresetView value)
    {
        if (teamId != value.TeamId) return;
        var summary = new DecisionPresetSummary
        {
            PresetId = value.PresetId,
            Name = value.Name,
            Version = value.Version,
            RuleCount = value.Rules.Count,
            InvalidRuleCount = value.Rules.Count(rule => !DecisionText.AllAvailable(rule))
        };
        var row = Items.FirstOrDefault(item => item.PresetId == value.PresetId);
        if (row is null)
        {
            row = new DecisionPresetItem(this, summary);
            Items.Add(row);
        }
        else
        {
            row.Update(summary);
        }

        row.ApplyDetail(value);
        CatalogChanged();
        _ = RefreshAsync();
    }

    internal void OpenEditor(DecisionPresetItem? item, DecisionPresetView? detail)
    {
        if (teamId is not { } team || catalog is null) return;
        var target = item?.PresetId;
        var editor = editors.FirstOrDefault(candidate => editorTargets.GetValueOrDefault(candidate) == target);
        if (editor is null)
        {
            var version = detail?.Version ?? 0;
            var allowFreeText = gateway.SupportsDecisionRuleTargets;
            var multi = gateway.SupportsDecisionRuleMultiTargets;
            editor = new DecisionRuleSetEditorViewModel(
                item is null ? Loc.T("Decision.0020") : Loc.F("Decision.0021", item.Name),
                hasName: true,
                detail?.Name ?? string.Empty,
                detail?.Rules ?? [],
                detail?.Candidates ?? catalog.Candidates,
                multi ? Loc.T("Decision.Multi.PresetHelp") : allowFreeText ? Loc.T("Decision.0174") : Loc.T("Decision.0022"),
                async (name, rules, key) =>
                {
                    var command = new SaveDecisionPresetCommand { PresetId = target, ExpectedVersion = version, Name = name!, Rules = rules };
                    var result = await gateway.AdminAsync(admin => admin.SaveDecisionPresetAsync(team, command, new CommandOptions { IdempotencyKey = key }));
                    ApplySaved(result.Data);
                },
                allowFreeTextTarget: allowFreeText, allowMultiple: multi);
            editors.Add(editor);
            editorTargets[editor] = target;
            var current = editor;
            editor.WindowClosed += () =>
            {
                editors.Remove(current);
                editorTargets.Remove(current);
            };
        }

        EditorRequested?.Invoke(editor);
    }

    internal async Task DeleteAsync(DecisionPresetItem item)
    {
        if (teamId is not { } team || item.IsBusy) return;
        if (!item.IsConfirmingDelete)
        {
            CancelAllConfirmations(except: item);
            item.BeginConfirmation();
            return;
        }

        var targetId = item.PresetId;
        item.SetBusy(true);
        item.Error = null;
        Error = null;
        try
        {
            var command = new DeleteDecisionPresetCommand { ExpectedVersion = item.Version };
            var result = await gateway.AdminAsync(admin => admin.DeleteDecisionPresetAsync(team, targetId, command, new CommandOptions { IdempotencyKey = item.DeleteKey }));
            ApplyCatalog(result.Data);
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            if (failure.IsVersionConflict)
            {
                var conflictMessage = Loc.T("Decision.0023");
                item.CancelConfirmation();
                item.SetBusy(false);
                await RefreshAsync();
                var refreshed = Items.FirstOrDefault(candidate => candidate.PresetId == targetId);
                if (refreshed is not null) refreshed.Error = conflictMessage;
                else Error = conflictMessage;
            }
            else
            {
                item.Error = failure.Message;
            }
        }
        finally
        {
            item.SetBusy(false);
        }
    }

    private void CancelAllConfirmations(DecisionPresetItem? except = null)
    {
        foreach (var item in Items)
        {
            if (!ReferenceEquals(item, except)) item.CancelConfirmation();
        }
    }

    private void Changed()
    {
        foreach (var name in new[] { nameof(IsSupported), nameof(IsUnsupported), nameof(ShowsNoTeam), nameof(IsLoading), nameof(IsEmpty), nameof(ShowsNoMatches) })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>One preset card: summary always shown; rules read lazily when expanded; 编辑 / 删除 on the card.</summary>
public sealed class DecisionPresetItem : ObservableObject
{
    private readonly DecisionPresetsViewModel owner;
    private DecisionPresetSummary summary;
    private DecisionPresetView? detail;
    private bool expanded, busy, loadingDetail, confirming;
    private string? error;

    public DecisionPresetItem(DecisionPresetsViewModel owner, DecisionPresetSummary summary)
    {
        this.owner = owner;
        this.summary = summary;
        EditCommand = new RelayCommand(() => _ = EditAsync(), () => !busy);
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteAsync(this), () => !busy);
        CancelDeleteCommand = new RelayCommand(CancelConfirmation, () => !busy);
    }

    public Guid PresetId => summary.PresetId;
    public string Name => summary.Name;
    public int Version => summary.Version;
    public string CountText => summary.InvalidRuleCount > 0
        ? Loc.F("Decision.0024", summary.RuleCount, summary.InvalidRuleCount)
        : Loc.F("Decision.0025", summary.RuleCount);
    public bool HasInvalid => summary.InvalidRuleCount > 0;
    public ObservableCollection<DecisionRuleRow> Rules { get; } = [];
    public bool HasNoRules => detail is not null && Rules.Count == 0;
    public bool IsLoadingDetail => loadingDetail;
    public bool IsBusy => busy;
    public bool IsConfirmingDelete => confirming;
    public string DeleteKey { get; private set; } = NewDeleteKey();
    public string HeaderAccessibleName => Loc.F("Decision.0026", Name, CountText, (expanded ? Loc.T("Settings.0100") : Loc.T("Settings.0101")));
    public string EditAccessibleName => Loc.F("Decision.0027", Name);
    public string DeleteAccessibleName => Loc.F("Decision.0028", Name);
    public string DeleteConfirmationText => Loc.F("Decision.0186", Name);
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (!SetProperty(ref expanded, value)) return;
            OnPropertyChanged(nameof(HeaderAccessibleName));
            if (value) _ = LoadDetailAsync(force: detail is null || detail.Version != summary.Version);
        }
    }

    internal async Task LoadDetailAsync(bool force)
    {
        if (owner.TeamId is not { } team || loadingDetail || (!force && detail is not null)) return;
        loadingDetail = true;
        OnPropertyChanged(nameof(IsLoadingDetail));
        try
        {
            var value = await owner.Gateway.AdminAsync(admin => admin.GetDecisionPresetAsync(team, PresetId));
            ApplyDetail(value);
            Error = null;
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            loadingDetail = false;
            OnPropertyChanged(nameof(IsLoadingDetail));
        }
    }

    internal void ApplyDetail(DecisionPresetView value)
    {
        if (detail is not null && value.Version < detail.Version) return;
        detail = value;
        Rules.Clear();
        foreach (var rule in value.Rules) Rules.Add(new DecisionRuleRow(rule));
        OnPropertyChanged(nameof(HasNoRules));
    }

    internal void Update(DecisionPresetSummary value)
    {
        if (value.Version < summary.Version) return;
        if (value.Version != summary.Version)
        {
            confirming = false;
            OnPropertyChanged(nameof(IsConfirmingDelete));
        }

        summary = value;
        foreach (var name in new[] { nameof(Name), nameof(Version), nameof(CountText), nameof(HasInvalid), nameof(HeaderAccessibleName), nameof(EditAccessibleName), nameof(DeleteAccessibleName), nameof(DeleteConfirmationText) })
        {
            OnPropertyChanged(name);
        }
    }

    internal void BeginConfirmation()
    {
        confirming = true;
        Error = null;
        DeleteKey = NewDeleteKey();
        OnPropertyChanged(nameof(IsConfirmingDelete));
        OnPropertyChanged(nameof(DeleteConfirmationText));
    }

    internal void CancelConfirmation()
    {
        if (!confirming) return;
        confirming = false;
        OnPropertyChanged(nameof(IsConfirmingDelete));
    }

    internal void SetBusy(bool value)
    {
        busy = value;
        OnPropertyChanged(nameof(IsBusy));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The editor always starts from the latest detail (rules, candidates and version).</summary>
    private async Task EditAsync()
    {
        await LoadDetailAsync(force: true);
        if (detail is not null) owner.OpenEditor(this, detail);
    }

    private static string NewDeleteKey() => "decision-preset-delete-" + Guid.NewGuid().ToString("N");
}
