using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// View model for the unified bottom-left composer model &amp; reasoning-effort popup.
/// Each member shows its own model, reasoning effort and speed. The selected member drives
/// the shared searchable catalog. Escape discards local edits across all rows. Other dismissals save them.
/// </summary>
public sealed class ModelPickerPopupViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private readonly List<ModelPickerMemberItem> trackedItems = [];
    private readonly HashSet<CatalogTarget> requestedCatalogs = [];
    private ConversationBranchesViewModel? observedBranches;
    private ModelPickerMemberItem? selectedMember;
    private RouteModelPickerViewModel? observedPicker;
    private string searchQuery = string.Empty;
    private string? lastCatalogSignature;
    private bool applying;
    private bool refreshing;
    private bool refreshCatalogOnSelection;
    private CatalogTarget? catalogTarget;
    private bool catalogRefreshed;
    private string? catalogRefreshError;
    private string? catalogVersionAtRefresh;
    private bool disposed;

    public ModelPickerPopupViewModel(GroupViewModel group)
    {
        this.group = group;
        ClearSearchCommand = new RelayCommand(() => SearchQuery = string.Empty, () => HasSearchQuery);
        RefreshCatalogCommand = new RelayCommand(() => _ = RefreshCatalogAsync(),
            () => !disposed && !applying && !refreshing && ActivePicker is { HasRoute: true });
        CycleSpeedCommand = new RelayCommand(CycleSpeed,
            () => !disposed && !applying && ActivePicker?.CanPick == true && HasServiceTiers);

        group.PropertyChanged += OnGroupPropertyChanged;
        group.RouteModelPickersInvalidated += OnPickersInvalidated;
        AttachBranches(group.Branches);
        SyncMembers();
    }

    public ObservableCollection<ModelPickerMemberItem> Members { get; } = [];
    public ObservableCollection<ModelProviderGroup> ProviderGroups { get; } = [];
    public ObservableCollection<ModelEffortStepItem> EffortSteps { get; } = [];

    public ICommand ClearSearchCommand { get; }
    public ICommand RefreshCatalogCommand { get; }
    public bool IsRefreshingCatalog => refreshing;
    public string RefreshCatalogToolTip => refreshing ? Loc.T("Chat.0342")
        : catalogRefreshError is { } error ? error
        : catalogRefreshed ? Loc.F("Chat.0343", ActivePicker?.Choices.Count ?? 0)
        : Loc.T("Chat.0344");

    internal void SetPopupOpen(bool value)
    {
        refreshCatalogOnSelection = value;
        if (value) RefreshSelectedCatalog();
        else ClearCatalogRefreshState();
    }

    private void RefreshSelectedCatalog()
    {
        if (refreshCatalogOnSelection && ActivePicker is { SupportsOnDemandCatalog: true, Settings.ConnectorId: not null })
            _ = RefreshCatalogAsync(automatic: true);
    }

    private async Task RefreshCatalogAsync(bool automatic = false)
    {
        if (disposed || ActivePicker is not { HasRoute: true } picker || refreshing || applying) return;
        var target = new CatalogTarget(picker, picker.MembershipId, picker.BranchId, picker.Settings?.ConnectorId, picker.CatalogConnection);
        if (!requestedCatalogs.Add(target) && automatic && !picker.IsCatalogReadPending) return;
        catalogTarget = target;
        refreshing = true;
        catalogRefreshed = false;
        catalogRefreshError = null;
        catalogVersionAtRefresh = picker.Settings?.Catalog?.Version;
        RaiseCatalogRefreshState();
        try
        {
            var error = await picker.RefreshCatalogAsync(automatic);
            if (!disposed && ReferenceEquals(catalogTarget, target) && target.Matches(ActivePicker))
            {
                catalogRefreshError = error;
                catalogRefreshed = error is null;
            }
        }
        finally
        {
            if (ReferenceEquals(catalogTarget, target))
            {
                refreshing = false;
                if (!disposed) RaiseCatalogRefreshState();
            }
        }
    }

    private void ClearCatalogRefreshState()
    {
        catalogTarget = null;
        refreshing = false;
        catalogRefreshed = false;
        catalogRefreshError = null;
        catalogVersionAtRefresh = null;
    }

    private void RaiseCatalogRefreshState()
    {
        OnPropertyChanged(nameof(IsRefreshingCatalog));
        OnPropertyChanged(nameof(RefreshCatalogToolTip));
        OnPropertyChanged(nameof(CatalogRefreshError));
        OnPropertyChanged(nameof(HasCatalogRefreshError));
        OnPropertyChanged(nameof(ActiveDisabledReason));
        OnPropertyChanged(nameof(HasDisabledReason));
        OnPropertyChanged(nameof(EmptyCatalogText));
        CommandManager.InvalidateRequerySuggested();
    }
    public ICommand CycleSpeedCommand { get; }

    public string HeaderTitle => Loc.T("Chat.0345");
    public string BranchTitleText => group.HeaderTitle;

    public ModelPickerMemberItem? SelectedMember
    {
        get => selectedMember;
        set
        {
            if (ReferenceEquals(selectedMember, value)) return;
            ClearCatalogRefreshState();
            if (selectedMember is not null) selectedMember.IsSelected = false;
            if (observedPicker is not null)
            {
                observedPicker.PropertyChanged -= OnActivePickerChanged;
            }
            selectedMember = value;
            if (selectedMember is not null) selectedMember.IsSelected = true;
            observedPicker = selectedMember?.Picker;
            if (observedPicker is not null)
            {
                observedPicker.PropertyChanged += OnActivePickerChanged;
            }
            WatchEditedPickers();
            lastCatalogSignature = null;
            OnPropertyChanged();
            RaiseActiveState(forceRebuild: true);
            OnPropertyChanged(nameof(IsRefreshingCatalog));
            RefreshSelectedCatalog();
        }
    }

    public string SearchQuery
    {
        get => searchQuery;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(searchQuery, next, StringComparison.Ordinal)) return;
            searchQuery = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSearchQuery));
            RebuildProviderGroups(force: true);
            OnPropertyChanged(nameof(HasVisibleGroups));
            OnPropertyChanged(nameof(EmptyCatalogText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public string? CatalogRefreshError => catalogRefreshError;
    public bool HasCatalogRefreshError => !string.IsNullOrEmpty(catalogRefreshError);

    public RouteModelPickerViewModel? ActivePicker => selectedMember?.Picker;

    public string ActiveStateText
    {
        get
        {
            if (ActivePicker is not { } picker) return string.Empty;
            var runtimeModel = ResolveBranchRuntimeModel(SelectedMember);
            if (IsNativeDefaultStatusActive(picker))
            {
                var offline = picker.Settings!.Online ? string.Empty : Loc.T("Chat.0349");
                if (ModelPickerMemberItem.ReportedModelLabel(runtimeModel) is not null)
                {
                    return runtimeModel!.Basis switch
                    {
                        ModelBasis.Effective => Loc.F("Chat.0350", offline),
                        _ => Loc.F("Chat.0351", offline)
                    };
                }
                return offline + (ModelPickerMemberItem.CachedDefault(picker) is not null
                    ? Loc.T("Chat.0352") : Loc.T("Chat.0353"));
            }
            if (HasRuntimeMismatch(picker, runtimeModel, out var desiredLabel, out var actualLabel))
            {
                if (picker.Error is null && !picker.IsSubmitting && !picker.IsWaitingForIdle
                    && picker.Settings?.Receipt?.State is not ("failed" or "pending" or "applying"))
                {
                    return Loc.F("Chat.0354", desiredLabel, actualLabel);
                }
                return Loc.F("Chat.0355", picker.StateText, actualLabel);
            }
            return picker.StateText;
        }
    }
    public string ActiveTone
    {
        get
        {
            if (ActivePicker is not { } picker) return "idle";
            var runtimeModel = ResolveBranchRuntimeModel(SelectedMember);
            if (IsNativeDefaultStatusActive(picker))
            {
                return picker.Settings!.Online
                    && runtimeModel is { Basis: ModelBasis.Effective }
                    && ModelPickerMemberItem.ReportedModelLabel(runtimeModel) is not null
                    ? "ok"
                    : "idle";
            }
            if (HasRuntimeMismatch(picker, runtimeModel, out _, out _))
            {
                return picker.IsSubmitting || picker.IsWaitingForIdle || picker.Settings?.Receipt?.State is "pending" or "applying"
                    ? "pending"
                    : "fail";
            }
            return picker.Tone;
        }
    }
    internal static bool IsNativeDefaultStatusActive(RouteModelPickerViewModel picker) =>
        picker.Error is null
        && !picker.IsSubmitting
        && !picker.IsWaitingForIdle
        && !picker.SessionInactive
        && picker.Settings is { Effective.Source: RouteModelSources.NativeDefault } settings
        && settings.Receipt?.State is not ("failed" or "pending" or "applying");

    internal RuntimeModel? ResolveBranchRuntimeModel(ModelPickerMemberItem? item) =>
        item is null ? null : ResolveBranchRuntimeModel(item.Member, item.Picker);

    private RuntimeModel? ResolveBranchRuntimeModel(MemberViewModel member, RouteModelPickerViewModel picker) =>
        ResolveBranchRuntime(member, picker)?.Model;

    private ReceiverRuntime? ResolveBranchRuntime(MemberViewModel member, RouteModelPickerViewModel picker)
    {
        if (picker.SessionInactive) return null;
        if (group.Branches is { IsSupported: true } branches)
        {
            if (branches.ViewedBranchId is { } viewed && picker.BranchId is { } pickerBranch && pickerBranch != viewed)
                return null;
            if (branches.HasSessionSnapshot
                && branches.ModelSessionStatus(picker.BranchId ?? branches.ViewedBranchId, picker.MembershipId).Active == false)
                return null;
        }
        return member.Receiver.IsLive ? member.Receiver.Runtime : null;
    }
    public string? ActiveDisabledReason => catalogRefreshError ?? ActivePicker?.DisabledReason;
    public bool HasDisabledReason => catalogRefreshError is not null || (HasCatalogModels && !string.IsNullOrEmpty(ActiveDisabledReason));
    public bool IsActiveLoading => ActivePicker is { IsLoading: true, Settings: null };
    public bool IsSubmitting => ActivePicker?.IsSubmitting == true;
    public string? ActiveError => ActivePicker?.Error;
    public bool HasError => !string.IsNullOrEmpty(ActiveError);
    public string? OperationErrorText
    {
        get
        {
            if (ActivePicker is not { } picker) return null;
            if (!string.IsNullOrEmpty(picker.Error)) return picker.Error;
            return picker.Settings?.Receipt?.State == "failed" ? picker.StateText : null;
        }
    }
    public bool HasOperationError => !string.IsNullOrEmpty(OperationErrorText);
    public bool HasCatalogModels => ActivePicker is { Choices.Count: > 0 };
    public bool HasVisibleGroups => ProviderGroups.Count > 0;
    private static RuntimeModel? PreviewModel(RouteModelPickerViewModel picker, RuntimeModel? actual) =>
        actual is { Basis: ModelBasis.Configured or ModelBasis.Effective, Id: { Length: > 0 } } ? actual
        : ModelPickerMemberItem.CachedDefault(picker) is { } cached
            ? new RuntimeModel { Id = cached.ModelId, Provider = cached.Provider, Basis = ModelBasis.Configured }
            : actual;

    // An inherited native model is a preview, not a draft or a saved override.
    private RouteModelChoice? InheritedModelChoice => InheritedChoice(SelectedMember);

    private RouteModelChoice? InheritedChoice(ModelPickerMemberItem? item)
    {
        if (item?.Picker is not { Settings.Effective: { Source: RouteModelSources.NativeDefault, ModelId: null } } picker
            || PreviewModel(picker, ResolveBranchRuntimeModel(item)) is not { } model)
            return null;
        return picker.Choices.FirstOrDefault(choice => MatchesRuntimeModel(picker, choice, model, false));
    }

    private RouteModelChoice? NativeModelChoice => ActivePicker is { DraftModelId: null } ? InheritedModelChoice : null;

    private string? ResolveNativeEffort(RouteModelChoice choice) =>
        SelectedMember is { } item ? ResolveNativeEffort(item, choice) : null;

    private string? ResolveNativeEffort(ModelPickerMemberItem item, RouteModelChoice choice)
    {
        var runtime = ResolveBranchRuntime(item.Member, item.Picker);
        var raw = MatchesRuntimeModel(item.Picker, choice, runtime?.Model, false)
            && runtime?.Reasoning is { Basis: ReasoningBasis.Configured or ReasoningBasis.Effective, EffortRaw: { } observed }
            ? observed : null;
        if (raw is null && ModelPickerMemberItem.CachedDefault(item.Picker) is { } cached
            && MatchesRuntimeModel(item.Picker, choice, new RuntimeModel
                { Id = cached.ModelId, Provider = cached.Provider, Basis = ModelBasis.Configured }, false))
            raw = cached.ReasoningEffort;
        if (raw is null) return null;
        var value = raw.Trim();
        // DSH reports the name of its empty (provider-default) option, rather than
        // an empty string; prefer a literal catalog value if the harness has one.
        var exact = choice.Efforts.FirstOrDefault(e => string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.Value;
        if (value.Equals("Provider default", StringComparison.OrdinalIgnoreCase) || value.Equals("Default", StringComparison.OrdinalIgnoreCase))
            return choice.Efforts.FirstOrDefault(e => e.Value == string.Empty)?.Value;
        return null;
    }

    private string? NativeEffort => NativeModelChoice is { } choice ? ResolveNativeEffort(choice) : null;
    private IReadOnlyList<RouteEffortChoice> ActiveEffortChoices =>
        SelectedMember is { } item ? EffortChoices(item, NativeModelChoice) : [];

    private IReadOnlyList<RouteEffortChoice> EffortChoices(ModelPickerMemberItem item, RouteModelChoice? native)
    {
        if (native is null) return item.Picker.DraftEffortChoices;
        var effort = ResolveNativeEffort(item, native);
        return native.Efforts.Select(e => new RouteEffortChoice(e.Value, e.Value == effort)).ToArray();
    }

    internal ModelPickerRowState Describe(ModelPickerMemberItem item)
    {
        var picker = item.Picker;
        var native = picker.DraftModelId is null ? InheritedChoice(item) : null;
        var speed = picker.GetServiceTierChoices(native).FirstOrDefault(mode => mode.IsSelected);
        return new ModelPickerRowState(item, native,
            EffortChoices(item, native), speed, picker.CanPick);
    }

    private bool ActivateRow(ModelPickerMemberItem item)
    {
        if (disposed || !Members.Contains(item)) return false;
        var before = item.Row;
        SelectedMember = item; // Can synchronously refresh the receiver and its catalog.
        return ReferenceEquals(item, SelectedMember) && item.Row.SameScale(before);
    }

    internal void SelectRowEffort(ModelPickerMemberItem item, string value)
    {
        if (ActivateRow(item)) SelectEffort(value);
    }

    internal void CycleRowSpeed(ModelPickerMemberItem item)
    {
        if (ActivateRow(item) && CycleSpeedCommand.CanExecute(null)) CycleSpeed();
    }

    public string EffortText => RouteModelPickerViewModel.EffortName(ActivePicker?.DraftEffort ?? NativeEffort);
    public string EffortTitle => EffortTitleName(ActivePicker?.DraftEffort ?? NativeEffort);
    internal static string EffortTitleName(string? value)
    {
        if (value is null) return Loc.T("Chat.0823");
        if (IsNoneEffort(value)) return Loc.T("Chat.0824");
        if (IsDefaultEffort(value)) return Loc.T("Chat.0822");
        return TryEffortStrengthRank(value, out var rank)
            ? rank switch
            {
                0 => Loc.T("Chat.0815"),
                1 => Loc.T("Chat.0816"),
                2 => Loc.T("Chat.0817"),
                3 => Loc.T("Chat.0818"),
                4 => Loc.T("Chat.0819"),
                5 => Loc.T("Chat.0820"),
                _ => Loc.T("Chat.0821")
            }
            : value;
    }

    internal static bool IsNoneEffort(string? value) =>
        string.Equals(value?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDefaultEffort(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized)
            || normalized.Equals("default", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("provider default", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryEffortStrengthRank(string? value, out int rank)
    {
        rank = value?.Trim().ToLowerInvariant() switch
        {
            "minimal" => 0,
            "low" => 1,
            "medium" => 2,
            "high" => 3,
            "xhigh" => 4,
            "max" => 5,
            "ultra" => 6,
            _ => -1
        };
        return rank >= 0;
    }

    public bool HasEfforts => EffortSteps.Count > 0;
    public bool CanPickEffort => !applying && ActivePicker?.CanPick == true && ActiveEffortChoices.Count > 0;
    private IReadOnlyList<RouteServiceTierChoice> ActiveServiceTierChoices =>
        ActivePicker?.GetServiceTierChoices(NativeModelChoice) ?? [];
    public bool HasServiceTiers => ActiveServiceTierChoices.Count > 0;
    private RouteServiceTierChoice? SelectedSpeed => ActiveServiceTierChoices.FirstOrDefault(choice => choice.IsSelected);
    public string SpeedTitle => SelectedSpeed?.DisplayName ?? Loc.T("Chat.0356");
    public string SpeedIcon => ModelSpeedPresentation.Icon(SelectedSpeed?.Value);

    public bool IsAccelerated => SpeedIcon is "LightningFast" or "LightningUltrafast";
    public string SpeedToolTip => SelectedSpeed?.Description ?? Loc.T("Chat.0357");
    public string SpeedButtonName => Loc.F("Chat.0358", SpeedTitle);
    public bool IsApplyingAll => applying;
    public int DraftCount => Members.Count(item => item.Picker.HasDraft);
    public int ReadyDraftCount => Members.Count(item => item.Picker.CanApply);
    public bool CanApply => !disposed && !applying && ReadyDraftCount > 0;
    public bool HasDraft => DraftCount > 0;
    public int SelectedEffortIndex => EffortSteps.ToList().FindIndex(step => step.IsCurrent);
    public string EmptyCatalogText
    {
        get
        {
            if (SelectedMember is null || ActivePicker is not { } picker) return Loc.T("Chat.0372");
            if (IsRefreshingCatalog && !HasCatalogModels) return Loc.T("Chat.0342");
            if (picker.IsLoading && picker.Settings is null) return Loc.T("Chat.0373");
            if (picker.Choices.Count > 0 && ProviderGroups.Count == 0) return Loc.F("Chat.0374", SearchQuery.Trim());
            if (catalogRefreshed && picker.Choices.Count == 0) return Loc.T("Chat.0375");
            return picker.DisabledReason ?? Loc.T("Chat.0376");
        }
    }

    public string EffortSummaryHint => ActivePicker switch
    {
        null => string.Empty,
        _ when CanPickEffort => string.Empty,
        { DisabledReason: { } reason } when ActiveEffortChoices.Count > 0 => reason,
        { DraftModelId: null } when NativeModelChoice is null => Loc.T("Chat.0377"),
        _ => Loc.T("Chat.0378")
    };

    public void StepEffort(int delta)
    {
        if (disposed || !CanPickEffort || EffortSteps.Count <= 1) return;
        var current = -1;
        for (var i = 0; i < EffortSteps.Count; i++)
        {
            if (EffortSteps[i].IsCurrent)
            {
                current = i;
                break;
            }
        }
        var target = current < 0
            ? (delta >= 0 ? 0 : EffortSteps.Count - 1)
            : Math.Clamp(current + delta, 0, EffortSteps.Count - 1);
        if (target == current || target < 0 || target >= EffortSteps.Count) return;
        SelectEffort(EffortSteps[target].Value);
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        if (args.PropertyName == nameof(GroupViewModel.Branches))
        {
            AttachBranches(group.Branches);
            SyncMembers();
            return;
        }
        if (args.PropertyName is nameof(GroupViewModel.HeaderTitle) or nameof(GroupViewModel.Name))
        {
            OnPropertyChanged(nameof(BranchTitleText));
        }
        if (args.PropertyName is nameof(GroupViewModel.Members)
            or nameof(GroupViewModel.DirectFriend)
            or nameof(GroupViewModel.DirectPeer)
            or nameof(GroupViewModel.ModelPicker)
            or nameof(GroupViewModel.HasModelPicker)
            or null or "")
        {
            SyncMembers();
        }
    }

    private void OnPickersInvalidated()
    {
        if (!disposed) SyncMembers();
    }

    private void AttachBranches(ConversationBranchesViewModel? branches)
    {
        if (ReferenceEquals(observedBranches, branches)) return;
        if (observedBranches is not null)
        {
            observedBranches.PropertyChanged -= OnBranchesPropertyChanged;
            observedBranches.SessionStateChanged -= OnBranchSessionsChanged;
        }
        observedBranches = branches;
        if (observedBranches is not null)
        {
            observedBranches.PropertyChanged += OnBranchesPropertyChanged;
            observedBranches.SessionStateChanged += OnBranchSessionsChanged;
        }
    }

    private void OnBranchSessionsChanged()
    {
        if (disposed) return;
        foreach (var item in trackedItems) item.NotifyRuntimeScopeChanged();
        lastCatalogSignature = null;
        RaiseActiveState(forceRebuild: true);
    }

    private void OnBranchesPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        if (args.PropertyName is nameof(ConversationBranchesViewModel.ViewedBranchId)
            or nameof(ConversationBranchesViewModel.ActiveTitle)
            or nameof(ConversationBranchesViewModel.ViewedBranch)
            or nameof(ConversationBranchesViewModel.IsSupported))
        {
            OnPropertyChanged(nameof(BranchTitleText));
            foreach (var item in trackedItems) item.NotifyRuntimeScopeChanged();
            lastCatalogSignature = null;
            RaiseActiveState(forceRebuild: true);
        }
    }

    private void OnActivePickerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed || !ReferenceEquals(sender, ActivePicker)) return;
        if (args.PropertyName is nameof(RouteModelPickerViewModel.Error) or nameof(RouteModelPickerViewModel.StateText))
        {
            OnPropertyChanged(nameof(OperationErrorText));
            OnPropertyChanged(nameof(HasOperationError));
            return;
        }
        if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.Settings) or nameof(RouteModelPickerViewModel.DraftEffortChoices))
        {
            if (catalogTarget is { } target && !target.Matches(ActivePicker))
            {
                ClearCatalogRefreshState();
                OnPropertyChanged(nameof(IsRefreshingCatalog));
            }
            if (catalogRefreshError is not null && ActivePicker?.Settings?.Catalog is { Models.Count: > 0 } catalog
                && catalog.Version != catalogVersionAtRefresh)
                catalogRefreshError = null;
            RaiseActiveState(forceRebuild: false);
            if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.Settings))
                RefreshSelectedCatalog();
        }
    }

    private void OnMemberEditStateChanged()
    {
        if (disposed) return;
        WatchEditedPickers();
        RaiseBatchState();
        OnPropertyChanged(nameof(ActiveStateText));
        OnPropertyChanged(nameof(ActiveTone));
        OnPropertyChanged(nameof(ActiveError));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(OperationErrorText));
        OnPropertyChanged(nameof(HasOperationError));
    }

    private void OnMemberRuntimeChanged(ModelPickerMemberItem item)
    {
        if (disposed || !ReferenceEquals(item, SelectedMember)) return;
        RaiseActiveState(forceRebuild: false);
    }

    private void WatchEditedPickers()
    {
        // Keep the staged and submitted rows fresh even when their friend is no longer selected. The
        // picker itself coalesces reads and stops its timer when the window closes.
        foreach (var item in Members.ToArray())
            item.Picker.IsMenuOpen = ReferenceEquals(item, SelectedMember) || item.HasDraft || item.HasSavedResult;
    }

    private void SyncMembers()
    {
        if (disposed) return;
        var previousMembership = selectedMember?.Picker.MembershipId;
        var previousAgent = selectedMember?.Member.AgentId;
        var routes = group.GetRouteModelPickers();

        // The picker owns the route draft. A refreshed MemberViewModel/avatar is not a new route and
        // must not trigger ResetDraft on the same picker.
        var remaining = trackedItems.ToList();

        var nextItems = new List<ModelPickerMemberItem>(routes.Count);
        foreach (var (member, picker) in routes)
        {
            if (remaining.FirstOrDefault(item => ReferenceEquals(item.Picker, picker)) is { } reused)
            {
                remaining.Remove(reused);
                reused.UpdateMember(member);
                nextItems.Add(reused);
            }
            else
            {
                var created = new ModelPickerMemberItem(member, picker, this);
                // A receiver replacement is not permission to silently retarget a draft. Keep its old
                // text visible as a reminder, but require a new explicit selection against the new catalog.
                if (remaining.FirstOrDefault(item => item.UnappliedTargetSummary is not null && item.Picker.MembershipId == picker.MembershipId
                    && item.Picker.BranchId == picker.BranchId)?.UnappliedTargetSummary is { } previousSummary)
                    created.RecordInvalidatedDraft(previousSummary);
                created.EditStateChanged += OnMemberEditStateChanged;
                created.RuntimeChanged += OnMemberRuntimeChanged;
                trackedItems.Add(created);
                nextItems.Add(created);
            }
        }

        foreach (var stale in remaining)
        {
            stale.EditStateChanged -= OnMemberEditStateChanged;
            stale.RuntimeChanged -= OnMemberRuntimeChanged;
            stale.Picker.ResetDraft();
            stale.Picker.IsMenuOpen = false;
            stale.Dispose();
            trackedItems.Remove(stale);
        }

        var changed = Members.Count != nextItems.Count || !Members.SequenceEqual(nextItems);
        if (changed)
        {
            Members.Clear();
            foreach (var item in nextItems) Members.Add(item);
        }

        var match = nextItems.FirstOrDefault(item => ReferenceEquals(item, selectedMember))
            ?? (previousMembership is { } mId ? nextItems.FirstOrDefault(item => item.Picker.MembershipId == mId) : null)
            ?? (previousAgent is { } aId ? nextItems.FirstOrDefault(item => item.Member.AgentId == aId) : null)
            ?? nextItems.FirstOrDefault();

        if (!ReferenceEquals(match, selectedMember))
        {
            SelectedMember = match;
        }
        else if (changed)
        {
            RaiseActiveState(forceRebuild: true);
        }
        RaiseBatchState();
    }

    private void RaiseActiveState(bool forceRebuild)
    {
        RebuildProviderGroups(forceRebuild);
        RefreshEffortSteps();
        foreach (var name in new[]
        {
            nameof(ActivePicker), nameof(ActiveStateText), nameof(ActiveTone),
            nameof(ActiveDisabledReason), nameof(HasDisabledReason),
            nameof(CatalogRefreshError), nameof(HasCatalogRefreshError),
            nameof(RefreshCatalogToolTip),
            nameof(OperationErrorText), nameof(HasOperationError),
            nameof(IsActiveLoading), nameof(IsSubmitting), nameof(ActiveError), nameof(HasError),
            nameof(HasCatalogModels), nameof(HasVisibleGroups), nameof(EmptyCatalogText),
            nameof(EffortText), nameof(EffortTitle), nameof(HasEfforts), nameof(CanPickEffort), nameof(EffortSummaryHint),
            nameof(SelectedEffortIndex),
            nameof(HasServiceTiers), nameof(SpeedTitle), nameof(SpeedIcon), nameof(SpeedToolTip), nameof(SpeedButtonName),
            nameof(IsAccelerated)
        })
        {
            OnPropertyChanged(name);
        }
        RaiseBatchState();
    }

    private void RaiseBatchState()
    {
        foreach (var name in new[] { nameof(IsApplyingAll), nameof(DraftCount), nameof(ReadyDraftCount),
            nameof(HasDraft), nameof(CanApply) })
            OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
    }

    private void RebuildProviderGroups(bool force)
    {
        if (ActivePicker is not { } picker)
        {
            if (ProviderGroups.Count > 0) ProviderGroups.Clear();
            lastCatalogSignature = null;
            return;
        }

        var query = SearchQuery.Trim();
        var runtimeModel = ResolveBranchRuntimeModel(SelectedMember);
        var preview = PreviewModel(picker, runtimeModel);
        var signature = $"{applying}|{BuildCatalogSignature(picker, query, runtimeModel)}|{preview}";
        if (!force && string.Equals(signature, lastCatalogSignature, StringComparison.Ordinal)) return;
        lastCatalogSignature = signature;

        var normalized = SearchKey(query);
        var groups = picker.Choices.Select(choice =>
        {
            var reportedName = MatchesRuntimeModel(picker, choice, runtimeModel, false) ? runtimeModel?.DisplayName?.Trim() : null;
            var title = !string.IsNullOrWhiteSpace(reportedName) && reportedName != choice.ModelId
                ? reportedName : ModelLabel.PickerTitle(choice.ModelId);
            return (Choice: choice, Title: title);
        }).Where(option => query.Length == 0 || MatchesQuery(option.Choice, option.Title, query, normalized))
          .GroupBy(option => option.Choice.Provider?.Trim() ?? string.Empty).ToArray();

        ProviderGroups.Clear();
        foreach (var group in groups)
        {
            var options = group.Select(option =>
            {
                var choice = option.Choice;
                return new ModelOptionItem(choice, option.Title,
                    ModelPickerRowState.ResolveBrand(choice.Provider, choice.ModelId, SelectedMember?.Member.HarnessName),
                    !applying && picker.CanPick,
                    !choice.IsCurrentModel && IsDraftModel(picker, choice.Provider, choice.ModelId),
                    IsAppliedModel(picker, choice, runtimeModel),
                    IsHighlightedModel(picker, choice, preview),
                    new RelayCommand(() => SelectModel(choice), () => !applying && ActivePicker is { CanPick: true }));
            }).ToArray();
            ProviderGroups.Add(new ModelProviderGroup(group.Key, groups.Length > 1 && group.Key.Length > 0, options));
        }
    }

    private static bool IsAppliedModel(RouteModelPickerViewModel picker, RouteModelChoice choice, RuntimeModel? runtimeModel)
    {
        // An unstarted session has only saved intent ("已保存，将在会话启动时使用"), never an applied model.
        if (picker.SessionInactive) return false;

        // If the receiver reports an actual running Effective model that disagrees with the configured
        // selection, only the actual running model may carry the 已生效 badge.
        if (HasRuntimeMismatch(picker, runtimeModel, out _, out _))
            return MatchesEffectiveRuntimeModel(picker, choice, runtimeModel);

        // NativeDefault (even with state="applied", ModelId=null receipt) only proves inheritance;
        // only a receiver-reported Effective runtime model may show 已生效.
        if (picker.Settings?.Effective.Source == RouteModelSources.NativeDefault
            || picker.Settings?.Effective.ModelId is null)
            return MatchesEffectiveRuntimeModel(picker, choice, runtimeModel);

        if (picker.Settings?.Receipt is { State: "applied", ModelId: { } receiptModel } receipt)
        {
            return receipt.Provider is not null
                ? receipt.Provider == choice.Provider && receiptModel == choice.ModelId
                : receiptModel == picker.Settings.Effective.ModelId
                    ? choice.IsCurrentModel
                    : choice.Provider is null && receiptModel == choice.ModelId;
        }
        if (picker.Settings?.AppliedReceipt is { State: "applied", ModelId: { } appliedModel } applied)
        {
            return applied.Provider is not null
                ? applied.Provider == choice.Provider && appliedModel == choice.ModelId
                : appliedModel == picker.Settings.Effective.ModelId
                    ? choice.IsCurrentModel
                    : choice.Provider is null && appliedModel == choice.ModelId;
        }
        // Without a confirmed non-null model receipt, only a receiver-reported Effective runtime model may show 已生效;
        // Configured or Unknown models must never be marked as effective.
        return MatchesEffectiveRuntimeModel(picker, choice, runtimeModel);
    }

    internal static bool HasRuntimeMismatch(RouteModelPickerViewModel picker, RuntimeModel? runtimeModel, out string desiredLabel, out string actualLabel)
    {
        desiredLabel = string.Empty;
        actualLabel = string.Empty;
        if (picker.SessionInactive || picker.Settings is not { Online: true, Effective.ModelId: { } desiredId } settings)
            return false;
        if (runtimeModel is not { Basis: ModelBasis.Effective } || string.IsNullOrWhiteSpace(runtimeModel.Id))
            return false;
        var runtimeId = runtimeModel.Id.Trim();
        var sameId = string.Equals(desiredId, runtimeId, StringComparison.Ordinal);
        var sameProvider = string.IsNullOrWhiteSpace(runtimeModel.Provider)
            || string.IsNullOrWhiteSpace(settings.Effective.Provider)
            || string.Equals(settings.Effective.Provider.Trim(), runtimeModel.Provider.Trim(), StringComparison.Ordinal);
        if (sameId && sameProvider) return false;
        desiredLabel = ModelLabel.Of(settings.Effective.Provider, desiredId);
        actualLabel = ModelLabel.Of(runtimeModel.Provider, runtimeId);
        return true;
    }

    private static bool MatchesRuntimeModel(RouteModelPickerViewModel picker, RouteModelChoice choice, RuntimeModel? runtimeModel, bool requireEffective)
    {
        if (runtimeModel is null || string.IsNullOrWhiteSpace(runtimeModel.Id))
            return false;
        if (requireEffective)
        {
            if (runtimeModel.Basis != ModelBasis.Effective) return false;
        }
        else if (runtimeModel.Basis is not (ModelBasis.Effective or ModelBasis.Configured))
        {
            return false;
        }
        var modelId = runtimeModel.Id.Trim();
        if (!string.Equals(choice.ModelId, modelId, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(runtimeModel.Provider))
        {
            if (string.Equals(choice.Provider, runtimeModel.Provider.Trim(), StringComparison.Ordinal)) return true;
            // Some native catalogs omit the provider even though runtime reports one.
            // Fall back only to a unique, unqualified model row.
            return choice.Provider is null && picker.Choices.Count(c => c.ModelId == modelId) == 1;
        }
        if (choice.Provider is null) return true;
        return !picker.Choices.Any(c => c.Provider is null && string.Equals(c.ModelId, modelId, StringComparison.Ordinal))
            && picker.Choices.Count(c => string.Equals(c.ModelId, modelId, StringComparison.Ordinal)) == 1;
    }

    private static bool MatchesEffectiveRuntimeModel(RouteModelPickerViewModel picker, RouteModelChoice choice, RuntimeModel? runtimeModel) =>
        MatchesRuntimeModel(picker, choice, runtimeModel, requireEffective: true);

    private static bool IsDraftModel(RouteModelPickerViewModel picker, string? provider, string modelId) =>
        picker.HasDraft && picker.DraftModelId == modelId && picker.DraftProvider == provider;

    private static bool IsHighlightedModel(RouteModelPickerViewModel picker, RouteModelChoice choice, RuntimeModel? runtimeModel) =>
        picker.DraftModelId is not null
            ? picker.DraftModelId == choice.ModelId && picker.DraftProvider == choice.Provider
            : MatchesRuntimeModel(picker, choice, runtimeModel, requireEffective: false);

    private static string BuildCatalogSignature(RouteModelPickerViewModel picker, string query, RuntimeModel? runtimeModel)
    {
        var eff = picker.Settings?.Effective;
        var applied = picker.Settings?.AppliedReceipt;
        var choices = string.Join('|', picker.Choices.Select(c => $"{c.Provider}\t{c.ModelId}\t{c.IsCurrentModel}\t{string.Join(',', c.Efforts.Select(e => e.Value))}"));
        var rt = runtimeModel is null ? string.Empty : $"{runtimeModel.Provider}|{runtimeModel.Id}|{runtimeModel.DisplayName}|{runtimeModel.Basis}";
        return $"{picker.MembershipId:N}|{picker.BranchId:N}|{picker.Settings?.ConnectorId:N}|{picker.CanPick}|{query}|{eff?.Source}|{eff?.Provider}|{eff?.ModelId}|{picker.DraftProvider}|{picker.DraftModelId}|{picker.Settings?.Receipt?.State}|{applied?.Provider}|{applied?.ModelId}|{rt}|{choices}";
    }

    private static string SearchKey(string text) =>
        new(text.Where(c => c is not (' ' or '-' or '_' or '.')).ToArray());

    private static bool MatchesQuery(RouteModelChoice choice, string title, string query, string normalized) =>
        choice.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || normalized.Length > 0 && (SearchKey(choice.ModelId).Contains(normalized, StringComparison.OrdinalIgnoreCase)
            || SearchKey(title).Contains(normalized, StringComparison.OrdinalIgnoreCase));

    private void RefreshEffortSteps()
    {
        if (ActivePicker is not { } picker)
        {
            if (EffortSteps.Count > 0) EffortSteps.Clear();
            return;
        }

        var steps = ActiveEffortChoices;
        var enabled = !applying && picker.CanPick && steps.Count > 0;
        if (EffortSteps.Count == steps.Count && EffortSteps.Zip(steps)
            .All(pair => pair.First.Value == pair.Second.Value && pair.First.DisplayName == pair.Second.DisplayName))
        {
            for (var index = 0; index < steps.Count; index++)
                EffortSteps[index].SetSelection(steps[index].IsCurrent, enabled);
            return;
        }

        EffortSteps.Clear();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            EffortSteps.Add(new ModelEffortStepItem(
                i,
                steps.Count,
                step.Value,
                step.DisplayName,
                step.IsCurrent,
                enabled,
                new RelayCommand(() => SelectEffort(step.Value), () => CanPickEffort)));
        }
    }

    private void SelectModel(RouteModelChoice choice)
    {
        if (disposed || applying || ActivePicker is not { CanPick: true } picker) return;
        var membership = picker.MembershipId;
        var branch = picker.BranchId;
        var connector = picker.Settings?.ConnectorId;
        if (!IsCurrentTarget(picker, membership, branch, connector)) return;

        string? effort = null;
        if (choice.Efforts.Count > 0)
        {
            var appliedEffort = picker.AppliedSelection is { } applied && applied.Provider == choice.Provider
                && applied.ModelId == choice.ModelId ? applied.ReasoningEffort : null;
            var currentEffort = picker.DraftEffort ?? NativeEffort;
            effort = (appliedEffort is not null && choice.Efforts.Any(e => e.Value == appliedEffort) ? appliedEffort : null)
                ?? (currentEffort is not null && choice.Efforts.Any(e => e.Value == currentEffort) ? currentEffort : null)
                ?? choice.Efforts.FirstOrDefault(e => e.Value == string.Empty)?.Value
                ?? choice.Efforts.FirstOrDefault(e => string.Equals(e.Value, "medium", StringComparison.OrdinalIgnoreCase))?.Value
                ?? choice.Efforts[0].Value;
        }
        picker.SetDraftModel(choice.Provider, choice.ModelId, effort);
    }

    private void SelectEffort(string value)
    {
        if (disposed || !CanPickEffort || ActivePicker is not { } picker || !ActiveEffortChoices.Any(step => step.Value == value)) return;
        var membership = picker.MembershipId;
        var branch = picker.BranchId;
        var connector = picker.Settings?.ConnectorId;
        if (!IsCurrentTarget(picker, membership, branch, connector)) return;
        if (NativeModelChoice is { } native)
        {
            if (value != ResolveNativeEffort(native)) picker.SetDraftModel(native.Provider, native.ModelId, value);
        }
        else picker.SetDraftEffort(value);
    }

    private void CycleSpeed()
    {
        if (disposed || applying || ActivePicker is not { CanPick: true } picker) return;
        // Keep the inherited preview as the baseline even after a speed-only draft
        // is staged, so cycling back to the native default can clear that draft.
        var inherited = InheritedModelChoice;
        picker.CycleDraftServiceTier(inherited, inherited is null ? null : ResolveNativeEffort(inherited));
    }

    internal async Task SaveAsync()
    {
        if (disposed || applying) return;
        var edited = Members.Where(item => item.Picker.HasDraft).ToArray();
        if (edited.Length == 0) return;
        applying = true;
        try
        {
            await Task.WhenAll(edited.Select(SaveMemberAsync));
        }
        finally
        {
            applying = false;
            if (!disposed) RaiseActiveState(forceRebuild: true);
        }

        async Task SaveMemberAsync(ModelPickerMemberItem item)
        {
            var picker = item.Picker;
            var draft = picker.CaptureDraft();
            if (draft is not null) item.BeginSaving(draft);
            if (!picker.IsNewBranch) group.ObserveModelChange(picker, item.Name);
            var result = await picker.SavePopupDraftAsync(draft, item.Member.IsBusy);
            if (disposed || !trackedItems.Contains(item)) return;
            if (draft is not null && result.Saved && picker.MatchesTarget(draft))
                item.RecordSaved(draft, result.SavedRevision!.Value);
            item.EndSaving(draft);
            RaiseBatchState();
        }
    }

    private bool IsCurrentTarget(RouteModelPickerViewModel picker, Guid? membership, Guid? branch, Guid? connector) =>
        !disposed && ReferenceEquals(ActivePicker, picker)
        && picker.MembershipId == membership
        && picker.BranchId == branch
        && picker.Settings?.ConnectorId == connector;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SetPopupOpen(false);
        group.PropertyChanged -= OnGroupPropertyChanged;
        group.RouteModelPickersInvalidated -= OnPickersInvalidated;
        AttachBranches(null);
        if (observedPicker is not null) observedPicker.PropertyChanged -= OnActivePickerChanged;
        foreach (var item in trackedItems)
        {
            item.EditStateChanged -= OnMemberEditStateChanged;
            item.RuntimeChanged -= OnMemberRuntimeChanged;
            item.Picker.ResetDraft();
            item.Picker.IsMenuOpen = false;
            item.Dispose();
        }
        trackedItems.Clear();
        Members.Clear();
        ProviderGroups.Clear();
        EffortSteps.Clear();
    }

    private sealed record CatalogTarget(RouteModelPickerViewModel Picker, Guid? Membership, Guid? Branch, Guid? Connector, long Connection)
    {
        public bool Matches(RouteModelPickerViewModel? picker) => ReferenceEquals(Picker, picker)
            && Picker.MembershipId == Membership && Picker.BranchId == Branch
            && (Connector is null || Connector == Picker.Settings?.ConnectorId)
            && Picker.CatalogConnection == Connection;
    }
}

/// <summary>One independently editable friend in the model picker.</summary>
public sealed class ModelPickerMemberItem : ObservableObject, IDisposable, IModelEffortEditor
{
    void IModelEffortEditor.SelectEffort(string value) => Owner.SelectRowEffort(this, value);
    void IModelEffortEditor.CycleSpeed() => Owner.CycleRowSpeed(this);

    internal ModelPickerPopupViewModel Owner { get; }
    private ModelPickerRowState? row;
    public ModelPickerRowState Row => row ??= Owner.Describe(this);

    private void RefreshRow()
    {
        row = null;
        OnPropertyChanged(nameof(Row));
    }
    private bool isSelected;
    private RouteModelDraftSnapshot? savingDraft;
    private RouteModelDraftSnapshot? savedDraft;
    private long? savedRevision;
    private (Guid? Membership, Guid? Branch, long Generation, string Summary)? invalidatedDraft;

    internal ModelPickerMemberItem(MemberViewModel member, RouteModelPickerViewModel picker, ModelPickerPopupViewModel owner)
    {
        Owner = owner;
        Member = member;
        Picker = picker;
        Picker.PropertyChanged += OnPickerChanged;
        Member.PropertyChanged += OnMemberChanged;
    }

    private RuntimeModel? CurrentRuntimeModel => Owner.ResolveBranchRuntimeModel(this);

    internal void NotifyRuntimeScopeChanged()
    {
        RefreshRow();
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(MemberToolTip));
        OnPropertyChanged(nameof(AccessibleName));
        RaiseEditState();
    }

    public MemberViewModel Member { get; private set; }
    public RouteModelPickerViewModel Picker { get; }
    public string Name => Member.Name;
    internal event Action? EditStateChanged;
    internal event Action<ModelPickerMemberItem>? RuntimeChanged;

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }

    public string Subtitle => FormatModel(includeEffort: true);
    internal string ModelName => FormatModel(includeEffort: false);

    private string FormatModel(bool includeEffort)
    {
        var model = Picker.HasDraft ? Picker.DraftModelId : Picker.Settings?.Effective.ModelId;
        var effort = Picker.HasDraft ? Picker.DraftEffort : Picker.Settings?.Effective.ReasoningEffort;
        if (model is null && CurrentRuntimeModel is { } actual && ReportedModelLabel(actual) is not null)
        {
            model = string.IsNullOrWhiteSpace(actual.Id) ? actual.DisplayName : actual.Id;
            if (Member.Receiver.Runtime?.Reasoning is { Basis: ReasoningBasis.Effective or ReasoningBasis.Configured } reasoning)
                effort = reasoning.EffortRaw;
        }
        if (model is null && CachedDefault(Picker) is { } cached)
        {
            model = cached.ModelId;
            effort = cached.ReasoningEffort;
        }
        if (model is null) return IsOffline ? Loc.T("Settings.0220") : ModelStatus;
        // Preserve the provider when two catalog entries share a model ID.
        if (Picker.Settings?.Catalog?.Models.Count(option => option.ModelId == model) > 1)
        {
            var provider = Picker.DraftModelId is not null ? Picker.DraftProvider
                : CurrentRuntimeModel?.Provider ?? CachedDefault(Picker)?.Provider;
            model = ModelLabel.Of(provider, model);
        }
        if (!includeEffort) return model;
        var suffix = effort is null ? string.Empty : $" · {RouteModelPickerViewModel.EffortName(effort)}";
        return (IsOffline ? Loc.T("Chat.0393") : string.Empty) + model + suffix;
    }

    private string? SelectedSpeed => Picker.DraftServiceTier ?? (Picker.HasDraft ? null : Picker.ConfirmedServiceTier);
    public bool IsAccelerated => SelectedSpeed is ModelServiceTiers.Fast or ModelServiceTiers.Ultrafast;
    public string MemberToolTip => $"{Name} · {Subtitle}\n" +
        (HasInvalidatedDraft ? EditHint : Picker.ModelChangeProblem ??
            (ModelPickerPopupViewModel.HasRuntimeMismatch(Picker, CurrentRuntimeModel, out _, out _) ? ModelStatus + "\n" : string.Empty)
            + Loc.T(Picker.IsNewBranch ? "Chat.NewBranchModel" : "Chat.ModelAutoSave"));

    private string ModelStatus => Picker switch
    {
        { Settings: null, IsLoading: true } => Loc.T("Common.Loading"),
        { Settings: null, Error: not null } => Loc.T("Chat.0388"),
        { Settings: null } => Loc.T("Chat.0389"),
        { Settings.ConnectorId: null } => Loc.T("Chat.0390"),
        { Settings.Supported: false } when CachedDefault(Picker) is null => Loc.T("Chat.0391"),
        { Settings.Effective.ModelId: { } modelId } when Picker.Settings is { } settings =>
            ModelPickerPopupViewModel.HasRuntimeMismatch(Picker, CurrentRuntimeModel, out var desiredLabel, out var actualLabel)
                ? Loc.F("Chat.0392", actualLabel, desiredLabel)
                : (settings.Online ? string.Empty : Loc.T("Chat.0393")) + ModelLabel.Of(settings.Effective.Provider, modelId),
        _ when ReportedModelLabel(CurrentRuntimeModel) is null && CachedDefault(Picker) is { } cached =>
            (Picker.Settings?.Online == false ? Loc.T("Chat.0393") : string.Empty) + ModelLabel.Of(cached.Provider, cached.ModelId) + Loc.T("Chat.0394"),
        { Settings.Online: false } => Loc.T("Settings.0220"),
        _ => FormatReportedNativeModel(CurrentRuntimeModel)
    };

    internal static ReceiverNativeModelDefault? CachedDefault(RouteModelPickerViewModel picker) =>
        picker.Settings is { Effective.Source: RouteModelSources.NativeDefault, Catalog.NativeDefault: { } cached } ? cached : null;

    internal static string? ReportedModelLabel(RuntimeModel? model)
    {
        if (model is null) return null;
        var name = !string.IsNullOrWhiteSpace(model.Id) ? model.Id.Trim()
            : !string.IsNullOrWhiteSpace(model.DisplayName) ? model.DisplayName.Trim()
            : null;
        return name is null ? null : ModelLabel.Of(model.Provider, name);
    }

    internal static string FormatReportedNativeModel(RuntimeModel? model)
    {
        if (ReportedModelLabel(model) is not { } label) return Loc.T("Chat.0395");
        return model!.Basis switch
        {
            ModelBasis.Effective or ModelBasis.Configured => label,
            _ => Loc.F("Usage.0029", label)
        };
    }

    public string StatusTone => Picker.Tone;
    public bool IsOffline => Picker.Settings is { Online: false };
    public bool HasPendingModelSwitch => Picker.IsWaitingForIdle;
    public string? AvatarConnectionText => ActivityRowViewModel.CombineConnectionText(Member.ConnectionText, Picker.PendingModelSwitchTip);
    public bool HasConfirmedAcceleration => Picker.ConfirmedServiceTier is ModelServiceTiers.Fast or ModelServiceTiers.Ultrafast;
    public string SpeedIcon => ModelSpeedPresentation.Icon(SelectedSpeed);

    public bool HasDraft => Picker.HasDraft;
    public bool HasSavedResult => savedDraft is { } saved && MatchesRoute(saved)
        && savedRevision == Picker.Settings?.RouteRevision;
    private bool HasInvalidatedDraft => invalidatedDraft is { } stale && stale.Membership == Picker.MembershipId
        && stale.Branch == Picker.BranchId && stale.Generation == Picker.DraftGeneration;
    internal string? UnappliedTargetSummary => HasDraft ? Picker.DraftTargetSummary
        : HasInvalidatedDraft ? invalidatedDraft!.Value.Summary : null;
    private bool IsSaving => savingDraft is { } saving && MatchesRoute(saving);
    public bool HasEditBadge => IsSaving || HasDraft || HasSavedResult || HasInvalidatedDraft;

    public string EditBadgeText => IsSaving ? Loc.T("Settings.0197") : HasDraft ? Loc.T("Chat.0396") : HasInvalidatedDraft ? Loc.T("Chat.0397") : !HasSavedResult ? string.Empty
        : Picker.Tone == "fail" ? Loc.T("Settings.0201")
        : ModelPickerPopupViewModel.HasRuntimeMismatch(Picker, CurrentRuntimeModel, out _, out _) ? Loc.T("Chat.0398")
        : ModelPickerPopupViewModel.IsNativeDefaultStatusActive(Picker)
            ? (CurrentRuntimeModel is { Basis: ModelBasis.Effective } && ReportedModelLabel(CurrentRuntimeModel) is not null ? Loc.T("Chat.0399") : Loc.T("Chat.0400"))
        : Picker.Tone == "ok" ? Loc.T("Chat.0399")
        : Picker.IsWaitingForIdle ? Loc.T("Chat.0401")
        : Picker.SessionInactive ? Loc.T("Chat.0402")
        : Loc.T("Chat.0403");

    public string EditBadgeTone => IsSaving ? "pending" : HasDraft ? "pending" : HasInvalidatedDraft ? "fail"
        : !HasSavedResult ? "idle"
        : ModelPickerPopupViewModel.HasRuntimeMismatch(Picker, CurrentRuntimeModel, out _, out _) ? "fail"
        : ModelPickerPopupViewModel.IsNativeDefaultStatusActive(Picker)
            ? (CurrentRuntimeModel is { Basis: ModelBasis.Effective } && ReportedModelLabel(CurrentRuntimeModel) is not null ? "ok" : "idle")
        : Picker.Tone;

    public string EditDetail => IsSaving ? Picker.DraftTargetSummary
        : HasDraft ? Picker.DraftTargetSummary
        : HasInvalidatedDraft ? Loc.F("Chat.0404", invalidatedDraft!.Value.Summary)
        : string.Empty;

    public string EditHint
    {
        get
        {
            if (IsSaving) return Loc.F("Chat.0405", Picker.DraftTargetSummary);
            if (HasDraft) return Picker.PendingSummary
                + (!Picker.CanApply ? $"\n{Picker.ApplyButtonToolTip}" : string.Empty);
            if (HasInvalidatedDraft) return Loc.F("Chat.0407", invalidatedDraft!.Value.Summary);
            if (!HasSavedResult || savedDraft is not { } saved) return string.Empty;
            var tier = saved.ServiceTier is { } mode ? $" · {ModelSpeedPresentation.Name(mode)}" : string.Empty;
            var status = ModelPickerPopupViewModel.HasRuntimeMismatch(Picker, CurrentRuntimeModel, out var desired, out var actual)
                ? Loc.F("Chat.0354", desired, actual)
                : Picker.StateText;
            return Loc.F("Chat.0408", ModelLabel.Of(saved.Provider, saved.ModelId), RouteModelPickerViewModel.EffortName(saved.ReasoningEffort), tier, status);
        }
    }

    public string AccessibleName => $"{Name}，{Subtitle}，{Picker.StateText}"
        + (HasConfirmedAcceleration ? $"，{ModelSpeedPresentation.Name(Picker.ConfirmedServiceTier)}" : string.Empty)
        + (HasEditBadge ? $"，{EditBadgeText}，{EditHint}" : string.Empty);

    internal void BeginSaving(RouteModelDraftSnapshot snapshot)
    {
        savingDraft = snapshot;
        RaiseEditState();
    }

    internal void UpdateMember(MemberViewModel member)
    {
        if (ReferenceEquals(Member, member)) return;
        Member.PropertyChanged -= OnMemberChanged;
        Member = member;
        Member.PropertyChanged += OnMemberChanged;
        OnPropertyChanged(nameof(Member));
        OnMemberChanged(this, new PropertyChangedEventArgs(null));
    }

    internal void RecordInvalidatedDraft(string summary)
    {
        invalidatedDraft = (Picker.MembershipId, Picker.BranchId, Picker.DraftGeneration, summary);
        RaiseEditState();
    }

    internal void RecordSaved(RouteModelDraftSnapshot snapshot, long revision)
    {
        savedDraft = snapshot;
        savedRevision = revision;
        RaiseEditState();
    }

    internal void EndSaving(RouteModelDraftSnapshot? snapshot)
    {
        if (savingDraft is null || savingDraft != snapshot) return;
        savingDraft = null;
        RaiseEditState();
    }

    private bool MatchesRoute(RouteModelDraftSnapshot snapshot) => Picker.MatchesTarget(snapshot);

    private void RaiseEditState()
    {
        foreach (var name in new[] { nameof(HasDraft), nameof(HasSavedResult), nameof(HasEditBadge),
            nameof(EditBadgeText), nameof(EditBadgeTone), nameof(EditDetail), nameof(EditHint), nameof(AccessibleName) })
            OnPropertyChanged(name);
        EditStateChanged?.Invoke();
    }

    private void OnPickerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.DraftEffortChoices))
            RefreshRow();
        if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.Settings)
            or nameof(RouteModelPickerViewModel.IsWaitingForIdle)
            or nameof(RouteModelPickerViewModel.DraftGeneration)
            or nameof(RouteModelPickerViewModel.PendingModelSwitchTip)
            or nameof(RouteModelPickerViewModel.StateText))
        {
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(MemberToolTip));
            OnPropertyChanged(nameof(StatusTone));
            OnPropertyChanged(nameof(IsOffline));
            OnPropertyChanged(nameof(HasPendingModelSwitch));
            OnPropertyChanged(nameof(AvatarConnectionText));
            OnPropertyChanged(nameof(HasConfirmedAcceleration));
            OnPropertyChanged(nameof(IsAccelerated));
            OnPropertyChanged(nameof(SpeedIcon));
            OnPropertyChanged(nameof(AccessibleName));
        }
        if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.Settings)
            or nameof(RouteModelPickerViewModel.StateText) or nameof(RouteModelPickerViewModel.PendingSummary)
            or nameof(RouteModelPickerViewModel.DraftGeneration))
            RaiseEditState();
    }

    private void OnMemberChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MemberViewModel.Name) or nameof(MemberViewModel.HarnessName) or nameof(MemberViewModel.ConnectionText)
            or nameof(MemberViewModel.Receiver) or nameof(MemberViewModel.ChatRuntime) or null or "")
        {
            RefreshRow();
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(MemberToolTip));
            OnPropertyChanged(nameof(AvatarConnectionText));
            OnPropertyChanged(nameof(AccessibleName));
            RaiseEditState();
            RuntimeChanged?.Invoke(this);
        }
    }

    public void Dispose()
    {
        Picker.PropertyChanged -= OnPickerChanged;
        Member.PropertyChanged -= OnMemberChanged;
    }
}

/// <summary>One provider section inside the right pane's model catalog.</summary>
public sealed class ModelProviderGroup(string header, bool hasHeader, IReadOnlyList<ModelOptionItem> models)
{
    public string Header { get; } = header;
    public bool HasHeader { get; } = hasHeader;
    public IReadOnlyList<ModelOptionItem> Models { get; } = models;
}

/// <summary>One selectable model row inside a provider section.</summary>
public sealed class ModelOptionItem(RouteModelChoice choice, string title, string brand, bool isEnabled, bool isSelected, bool isApplied, bool isHighlighted, ICommand selectCommand)
{
    public RouteModelChoice Choice { get; } = choice;
    public string Title { get; } = title;
    public bool HasSubtitle => Title != ModelId;
    public string Brand { get; } = brand;
    public string ModelId => Choice.ModelId;
    public string Label => Choice.Label;
    /// <summary>Draft pre-selection (in-window, not yet submitted).</summary>
    public bool IsSelected { get; } = isSelected;
    /// <summary>The model currently in effect (applied).</summary>
    public bool IsApplied { get; } = isApplied;
    /// <summary>The single active row highlighted in the list: current model on open, moving to the draft choice once pre-selected.</summary>
    public bool IsHighlighted { get; } = isHighlighted;
    public bool IsEnabled { get; } = isEnabled;
    public ICommand SelectCommand { get; } = selectCommand;
    public string AccessibleName => Loc.F("Chat.0409", Choice.Label) + (IsApplied ? Loc.T("Chat.0410") : IsSelected ? Loc.T("Chat.0411") : string.Empty);
}

/// <summary>One discrete stop along the catalog-driven reasoning effort bar (ordered low → ultra).</summary>
public sealed class ModelEffortStepItem(int index, int count, string value, string displayName, bool isCurrent, bool isEnabled,
    ICommand selectCommand)
    : ObservableObject
{
    private bool current = isCurrent;
    private bool enabled = isEnabled;

    public int Index { get; } = index;
    public int Count { get; } = count;
    public string Value { get; } = value;
    public string DisplayName { get; } = displayName;
    public bool IsCurrent => current;
    public bool IsEnabled => enabled;
    public ICommand SelectCommand { get; } = selectCommand;

    internal void SetSelection(bool selected, bool canSelect)
    {
        if (SetProperty(ref current, selected, nameof(IsCurrent))) OnPropertyChanged(nameof(AccessibleName));
        SetProperty(ref enabled, canSelect, nameof(IsEnabled));
    }
    public string AccessibleName => Loc.F("Chat.0412", DisplayName) + (IsCurrent ? Loc.T("Chat.0413") : string.Empty);
}
