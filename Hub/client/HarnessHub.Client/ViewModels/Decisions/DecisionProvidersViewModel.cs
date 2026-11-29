using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>
/// 全部设置 → Decision API → Provider: the tenant's provider catalog. Only one provider is active at a time; the switch
/// is one server transaction (<see cref="SetActiveDecisionProviderCommand"/>) that returns the whole catalog, so this
/// page never stops one and starts another in two calls. Creating and editing happen in a separate window; deleting asks
/// for inline confirmation on the card when the connected Hub advertises <see cref="DecisionContract.ProviderDeleteCapability"/>.
/// </summary>
public sealed class DecisionProvidersViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly List<DecisionProviderEditorViewModel> editors = [];
    private DecisionProviderCatalogView? catalog;
    private bool opened, loading, switching, deleting;
    private long epoch, mutationEpoch, connectionGeneration;
    private string? error;

    public DecisionProvidersViewModel(ServiceGateway gateway)
    {
        this.gateway = gateway;
        connectionGeneration = gateway.Generation;
        NewCommand = new RelayCommand(() => OpenEditor(null), () => catalog is { Types.Count: > 0 } && !loading && !IsBusy);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => opened && !loading && !IsBusy && IsSupported);
        DeactivateAllCommand = new RelayCommand(() => _ = SetActiveAsync(null), () => catalog?.ActiveProviderId is not null && !IsBusy);
        DismissErrorCommand = new RelayCommand(() => Error = null);
        ShowTypePickerCommand = new RelayCommand(() => IsChoosingType = !IsChoosingType, () => catalog is { Types.Count: > 0 } && !loading && !IsBusy);
        ChooseTypeCommand = new RelayCommand(parameter =>
        {
            if (parameter is not DecisionProviderTypeView type) return;
            IsChoosingType = false;
            OpenEditor(null, type);
        });
        CancelTypePickerCommand = new RelayCommand(() => IsChoosingType = false);
    }

    public ObservableCollection<DecisionProviderItem> Items { get; } = [];
    public ICommand NewCommand { get; }

    /// <summary>「新建 Provider」：先展开类型选择（列表只来自服务端目录里实际注册的类型），选中后打开编辑窗口。</summary>
    public ICommand ShowTypePickerCommand { get; }
    public ICommand ChooseTypeCommand { get; }
    public ICommand CancelTypePickerCommand { get; }

    /// <summary>服务端当前注册的 Provider 类型（不在客户端补充或虚构）。</summary>
    public IReadOnlyList<DecisionProviderTypeView> ProviderTypes => catalog?.Types ?? [];

    public bool IsChoosingType
    {
        get => choosingType;
        private set => SetProperty(ref choosingType, value);
    }

    private bool choosingType;
    public ICommand RefreshCommand { get; }
    public ICommand DeactivateAllCommand { get; }
    public ICommand DismissErrorCommand { get; }

    /// <summary>Raised when a create / edit window should be shown (or brought to the front).</summary>
    public event Action<DecisionProviderEditorViewModel>? EditorRequested;

    public bool IsSupported => gateway.SupportsDecisionApi;
    public bool SupportsProviderDelete => gateway.SupportsDecisionProviderDelete;
    public bool IsUnsupported => !IsSupported;
    public string UnsupportedText => DecisionText.UnsupportedNotice;
    public bool IsLoading => loading && catalog is null;
    public bool IsEmpty => IsSupported && !loading && catalog is not null && Items.Count == 0;
    public bool HasActive => catalog?.ActiveProviderId is not null;
    public string ActiveSummary => catalog?.ActiveProviderId is { } id && Items.FirstOrDefault(item => item.ProviderId == id) is { } active
        ? Loc.F("Decision.0063", active.Name)
        : Loc.T("Decision.0064");
    public bool IsSwitching => switching;
    public bool IsBusy => switching || deleting;

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => Error is not null;

    internal int CatalogVersion => catalog?.Version ?? 0;
    internal IReadOnlyList<DecisionProviderTypeView> Types => catalog?.Types ?? [];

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
        IsChoosingType = false;
        CancelAllConfirmations();
        Changed();
    }

    public void OnConnectionChanged()
    {
        var currentGeneration = gateway.Generation;
        if (currentGeneration != connectionGeneration)
        {
            epoch++;
            mutationEpoch++;
            connectionGeneration = currentGeneration;
            loading = false;
            switching = false;
            deleting = false;
        }
        CancelAllConfirmations();
        foreach (var item in Items) item.Refresh();
        Changed();
        if (opened && IsSupported) _ = RefreshAsync();
    }

    public void Reset()
    {
        epoch++;
        mutationEpoch++;
        connectionGeneration = gateway.Generation;
        loading = false;
        switching = false;
        deleting = false;
        IsChoosingType = false;
        catalog = null;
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

        var generation = gateway.Generation;
        var owner = ++epoch;
        connectionGeneration = generation;
        loading = true;
        Changed();
        try
        {
            var value = await gateway.AdminAsync(admin => admin.GetDecisionProviderCatalogAsync());
            if (owner != epoch || gateway.Generation != generation) return;
            Apply(value);
            Error = null;
        }
        catch (Exception exception)
        {
            if (owner == epoch && gateway.Generation == generation) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (owner == epoch && gateway.Generation == generation)
            {
                loading = false;
                Changed();
            }
        }
    }

    /// <summary>Applies a catalog returned by any read or write; an older version never replaces a newer one.</summary>
    internal void Apply(DecisionProviderCatalogView value)
    {
        if (catalog is not null && value.Version < catalog.Version) return;
        var versionChanged = catalog is not null && value.Version != catalog.Version;
        catalog = value;
        foreach (var stale in Items.Where(item => value.Providers.All(provider => provider.ProviderId != item.ProviderId)).ToArray())
        {
            Items.Remove(stale);
        }

        for (var index = 0; index < value.Providers.Count; index++)
        {
            var provider = value.Providers[index];
            var type = value.Types.FirstOrDefault(candidate => candidate.TypeKey == provider.TypeKey);
            var active = value.ActiveProviderId == provider.ProviderId;
            var row = Items.FirstOrDefault(item => item.ProviderId == provider.ProviderId);
            if (row is null)
            {
                Items.Insert(Math.Min(index, Items.Count), new DecisionProviderItem(this, provider, type, active));
            }
            else
            {
                if (versionChanged) row.CancelConfirmation();
                row.Update(provider, type, active);
                var current = Items.IndexOf(row);
                if (current != index && index < Items.Count) Items.Move(current, index);
            }
        }

        Changed();
    }

    internal async Task SetActiveAsync(Guid? providerId)
    {
        if (catalog is null || IsBusy) return;
        CancelAllConfirmations();
        var generation = gateway.Generation;
        var mutation = ++mutationEpoch;
        connectionGeneration = generation;
        switching = true;
        Error = null;
        foreach (var item in Items) item.Refresh();
        Changed();
        bool IsSameGeneration() => gateway.Generation == generation && mutationEpoch == mutation;
        try
        {
            var command = new SetActiveDecisionProviderCommand { ProviderId = providerId, ExpectedVersion = catalog.Version };
            var result = await gateway.AdminAsync(admin => admin.SetActiveDecisionProviderAsync(
                command, new CommandOptions { IdempotencyKey = "decision-provider-active-" + Guid.NewGuid().ToString("N") }));
            if (!IsSameGeneration()) return;
            Apply(result.Data);
        }
        catch (Exception exception)
        {
            if (!IsSameGeneration()) return;
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict ? Loc.T("Decision.0065") : failure.Message;
            switching = false;
            if (failure.IsVersionConflict) await RefreshAsync();
        }
        finally
        {
            if (IsSameGeneration())
            {
                switching = false;
                foreach (var item in Items) item.Refresh();
                Changed();
            }
        }
    }

    internal async Task DeleteAsync(DecisionProviderItem item)
    {
        if (catalog is null || IsBusy || item.IsBusy || !Items.Contains(item)) return;
        if (!SupportsProviderDelete)
        {
            item.CancelConfirmation();
            item.Error = Loc.T("Decision.0185");
            return;
        }

        if (!item.IsConfirmingDelete)
        {
            CancelAllConfirmations(except: item);
            item.BeginConfirmation();
            return;
        }

        var targetId = item.ProviderId;
        var generation = gateway.Generation;
        var mutation = ++mutationEpoch;
        connectionGeneration = generation;
        deleting = true;
        item.SetBusy(true);
        item.Error = null;
        Error = null;
        foreach (var row in Items) row.Refresh();
        Changed();
        bool IsSameGeneration() => gateway.Generation == generation && mutationEpoch == mutation;
        try
        {
            var command = new DeleteDecisionProviderCommand
            {
                ProviderId = targetId,
                ExpectedVersion = catalog.Version
            };
            var result = await gateway.AdminAsync(admin => admin.DeleteDecisionProviderAsync(
                command, new CommandOptions { IdempotencyKey = item.DeleteKey }));
            if (!IsSameGeneration()) return;
            Apply(result.Data);
        }
        catch (Exception exception)
        {
            if (!IsSameGeneration()) return;
            var failure = UiError.From(exception);
            if (exception is NotSupportedException
                || string.Equals(failure.Code, BusinessErrorCodes.UnsupportedCapability, StringComparison.Ordinal))
            {
                item.CancelConfirmation();
                item.Error = Loc.T("Decision.0185");
            }
            else if (failure.IsVersionConflict)
            {
                var conflictMessage = Loc.T("Decision.0184");
                item.CancelConfirmation();
                deleting = false;
                item.SetBusy(false);
                await RefreshAsync();
                if (!IsSameGeneration()) return;
                var refreshed = Items.FirstOrDefault(candidate => candidate.ProviderId == targetId);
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
            if (IsSameGeneration())
            {
                deleting = false;
                item.SetBusy(false);
                foreach (var row in Items) row.Refresh();
                Changed();
            }
        }
    }

    internal void OpenEditor(DecisionProviderItem? item, DecisionProviderTypeView? initialType = null)
    {
        if (catalog is null || IsBusy) return;
        var editor = editors.FirstOrDefault(candidate => candidate.ProviderId == item?.ProviderId);
        if (editor is null)
        {
            editor = new DecisionProviderEditorViewModel(gateway, catalog.Types, item?.View, () => CatalogVersion, Apply);
            editors.Add(editor);
            var current = editor;
            editor.WindowClosed += () => editors.Remove(current);
        }

        // 新建时按类型选择入口预选类型；同一类型重复选择不重建已填写的字段。
        if (item is null && initialType is not null)
        {
            var match = editor.Types.FirstOrDefault(type => type.TypeKey == initialType.TypeKey);
            if (match is not null && editor.SelectedType?.TypeKey != match.TypeKey) editor.SelectedType = match;
        }

        EditorRequested?.Invoke(editor);
    }

    private void CancelAllConfirmations(DecisionProviderItem? except = null)
    {
        foreach (var item in Items)
        {
            if (!ReferenceEquals(item, except)) item.CancelConfirmation();
        }
    }

    private void Changed()
    {
        foreach (var name in new[]
                 {
                     nameof(IsSupported), nameof(SupportsProviderDelete), nameof(IsUnsupported), nameof(IsLoading), nameof(IsEmpty),
                     nameof(HasActive), nameof(ActiveSummary), nameof(IsSwitching), nameof(IsBusy), nameof(ProviderTypes)
                 })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>One provider card: name, type, experimental tag, status, single-active switch, edit and inline delete confirmation.</summary>
public sealed class DecisionProviderItem : ObservableObject
{
    private readonly DecisionProvidersViewModel owner;
    private DecisionProviderTypeView? type;
    private bool active, busy, confirming;
    private string? error;

    public DecisionProviderItem(DecisionProvidersViewModel owner, DecisionProviderView view, DecisionProviderTypeView? type, bool active)
    {
        this.owner = owner;
        View = view;
        this.type = type;
        this.active = active;
        EditCommand = new RelayCommand(() => owner.OpenEditor(this), () => CanInteract);
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteAsync(this), () => owner.SupportsProviderDelete && CanInteract);
        CancelDeleteCommand = new RelayCommand(CancelConfirmation, () => !busy);
    }

    public DecisionProviderView View { get; private set; }
    public Guid ProviderId => View.ProviderId;
    public string Name => View.Name;
    public string TypeName => type?.DisplayName ?? View.TypeKey;
    public bool IsExperimental => type?.Experimental == true;
    public string ProxyText => DecisionText.ProxyModeLabel(View.ProxyMode);
    public string StatusText => active ? Loc.T("Settings.0080") : Loc.T("Decision.0064");
    public string AccessibleName => $"{Name}，{TypeName}{(IsExperimental ? Loc.T("Decision.0066") : "")}，{StatusText}";
    public string DeleteAccessibleName => Loc.F("Decision.0180", Name);
    public string ConfirmDeleteAccessibleName => Loc.F("Decision.0183", Name);
    public string DeleteConfirmationText => active ? Loc.F("Decision.0182", Name) : Loc.F("Decision.0181", Name);
    public bool IsBusy => busy;
    public bool CanInteract => !owner.IsBusy && !busy;
    public bool IsConfirmingDelete => confirming;
    public bool ShowsDeleteButton => owner.SupportsProviderDelete && !confirming;
    public string DeleteKey { get; private set; } = NewDeleteKey();
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    /// <summary>The toggle shows the server state; changing it asks the service to switch and then re-reads the result.</summary>
    public bool IsActive
    {
        get => active;
        set
        {
            if (value == active) return;
            _ = owner.SetActiveAsync(value ? ProviderId : null);
            // Keep showing the confirmed state until the service answers.
            OnPropertyChanged();
        }
    }

    internal void Update(DecisionProviderView view, DecisionProviderTypeView? providerType, bool isActive)
    {
        View = view;
        type = providerType;
        active = isActive;
        Refresh();
    }

    internal void BeginConfirmation()
    {
        confirming = true;
        Error = null;
        DeleteKey = NewDeleteKey();
        OnPropertyChanged(nameof(IsConfirmingDelete));
        OnPropertyChanged(nameof(ShowsDeleteButton));
        OnPropertyChanged(nameof(DeleteConfirmationText));
    }

    internal void CancelConfirmation()
    {
        if (!confirming) return;
        confirming = false;
        OnPropertyChanged(nameof(IsConfirmingDelete));
        OnPropertyChanged(nameof(ShowsDeleteButton));
    }

    internal void SetBusy(bool value)
    {
        if (busy == value) return;
        busy = value;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanInteract));
        CommandManager.InvalidateRequerySuggested();
    }

    internal void Refresh()
    {
        foreach (var name in new[]
                 {
                     nameof(Name), nameof(TypeName), nameof(IsExperimental), nameof(ProxyText), nameof(StatusText), nameof(AccessibleName),
                     nameof(DeleteAccessibleName), nameof(ConfirmDeleteAccessibleName), nameof(DeleteConfirmationText),
                     nameof(IsActive), nameof(CanInteract), nameof(IsConfirmingDelete), nameof(ShowsDeleteButton)
                 })
        {
            OnPropertyChanged(name);
        }
    }

    private static string NewDeleteKey() => "decision-provider-delete-" + Guid.NewGuid().ToString("N");
}
