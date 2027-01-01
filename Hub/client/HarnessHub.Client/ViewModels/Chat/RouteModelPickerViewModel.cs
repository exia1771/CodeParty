using HarnessHub.Client.Presentation;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// The direct chat's "模型 · 思考级别" pill next to Send (receiver-route-model-settings.md §4): a model / effort
/// override for this conversation only, or "跟随好友设置". It shows the effective selection with its source and
/// the receiver's real receipt — never "已生效" before the receipt matches the current intent. A request
/// never changes the pill optimistically; late answers for another friend / route are dropped.
/// </summary>
public sealed class RouteModelPickerViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SwitchPollInterval = TimeSpan.FromMilliseconds(400);
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly string? routeMemberName;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private Guid? membershipId;
    private Guid? branchId;
    private long epoch;
    private long readSerial;
    private bool reading;
    private PendingRead? pendingRead;
    private CancellationTokenSource? readCancellation;
    private (Guid? Connector, long Connection, Task<string?> Task)? catalogRead;
    private RouteModelSettingsView? view;
    private IReadOnlyList<RouteModelChoice>? cachedChoices;
    private (bool? Active, bool HasStarted) branchSession;
    private bool isLoading;
    private bool isSubmitting;
    private bool submittingSpeedOnly;
    private bool isMenuOpen;
    private bool paused;
    private string? error;
    private (RouteRequestIdentity Intent, string Key)? attempt;
    private (Guid Connector, long Revision)? queuedSwitch;
    private (Guid? Connector, RouteModelReceipt Receipt)? lastApplied;
    private string? draftProvider;
    private string? draftModelId;
    private string? draftEffort;
    private string? draftServiceTier;
    private bool inheritedSpeedOnly;
    private Guid? draftConnectorId;
    private long connectorGeneration;
    private long draftConnectorGeneration;
    private long draftGeneration;

    private sealed class PendingRead(long owner)
    {
        public long Owner { get; } = owner;
        public bool RefreshCatalog { get; set; }
        public bool ForceCatalog { get; set; }
        public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record RouteRequestIdentity(Guid Membership, Guid? Branch, Guid Connector, string CatalogVersion,
        long RouteRevision, string? Provider, string? Model, string? Effort, string? ServiceTier);

    public RouteModelPickerViewModel(ServiceGateway gateway, Guid projectId, Dispatcher? dispatcher = null, string? routeMemberName = null)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.routeMemberName = routeMemberName;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher ?? Dispatcher.CurrentDispatcher) { Interval = PollInterval };
        timer.Tick += (_, _) => _ = RefreshAsync();
        ClearCommand = new RelayCommand(() => _ = ClearAsync(), () => CanClear);
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
        ResetDraftCommand = new RelayCommand(ResetDraft, () => HasDraft);
    }

    public ICommand ClearCommand { get; }

    /// <summary>Commits the in-window draft selection; the request only goes out on Apply.</summary>
    public ICommand ApplyCommand { get; }

    /// <summary>Reverts the draft back to the current effective selection.</summary>
    public ICommand ResetDraftCommand { get; }

    // A first-message draft has no branch yet. Never submit its choices to the active route.
    internal Action? NewBranchSelectionChanged { get; init; }
    internal bool IsNewBranch => NewBranchSelectionChanged is not null;
    internal RequestRouteModelOverrideCommand? NewBranchModel { get; private set; }
    private RouteModelSettingsView? newBranchPreview;

    public RouteModelSettingsView? Settings => view;
    public Guid? MembershipId => membershipId;
    public Guid? BranchId => branchId;
    public string ScopeDescription => routeMemberName is null ? Loc.T("Chat.0420")
        : Loc.F("Chat.0421", routeMemberName);
    public string MenuAccessibleName => routeMemberName is null ? Loc.T("Chat.0422") : Loc.F("Chat.0423", routeMemberName);
    public string ClearScopeDescription => routeMemberName is null ? Loc.T("Chat.0424")
        : Loc.F("Chat.0425", routeMemberName);

    /// <summary>The direct chat has a friend with a membership: the pill is shown.</summary>
    public bool HasRoute => membershipId is not null;

    public bool IsLoading { get => isLoading; private set { if (SetProperty(ref isLoading, value)) Raise(); } }

    public bool IsSubmitting { get => isSubmitting; private set { if (SetProperty(ref isSubmitting, value)) Raise(); } }

    public string? Error { get => error; private set { if (SetProperty(ref error, value)) Raise(); } }

    /// <summary>Choosing a model needs the receiver online, declaring route overrides, with a catalog.</summary>
    public bool CanPick => view is { Supported: true, Online: true, Catalog: { Models.Count: > 0 }, ConnectorId: not null }
        && HasRoute && !lifetime.IsCancellationRequested && !IsSubmitting;

    /// <summary>Clearing is allowed offline too (the receiver inherits on its next sync).</summary>
    public bool CanClear => view is { Override: not null, ConnectorId: not null } && HasRoute && !lifetime.IsCancellationRequested && !IsSubmitting;

    /// <summary>The pill does something: pick, clear, or at least explain (always clickable once there is a route).</summary>
    public bool IsEnabled => HasRoute;

    /// <summary>Why choosing is unavailable; shown in the menu and the tooltip.</summary>
    public string? DisabledReason => view switch
    {
        null when IsLoading => Loc.T("Chat.0426"),
        null => Error is null ? Loc.T("Chat.0427") : null,
        { ConnectorId: null } => Loc.T("Chat.0428"),
        { Supported: false } => Loc.T("Chat.0429"),
        { Online: false } => Loc.T("Chat.0430") + (view.Override is not null ? Loc.T("Chat.0431") : string.Empty),
        { Catalog: null } or { Catalog.Models.Count: 0 } => Loc.T("Chat.0376"),
        _ => null
    };

    /// <summary>
    /// The catalog; the model and effort in effect are marked (2026-11-07 user: “点开的界面里高亮现在使用的模型和思考级别”),
    /// whether they come from this conversation's override or the friend's setting.
    /// </summary>
    public IReadOnlyList<RouteModelChoice> Choices => cachedChoices ??= view?.Catalog?.Models.Select(model => new RouteModelChoice(
        model.Provider,
        model.ModelId,
        OrderEfforts(model.ReasoningEfforts, effort => effort)
            .Select(effort => new RouteEffortChoice(effort, IsEffective(model.Provider, model.ModelId) && view.Effective.ReasoningEffort == effort)).ToArray(),
        IsEffective(model.Provider, model.ModelId))).ToArray() ?? [];

    private bool IsEffective(string? provider, string modelId) => view?.Effective is { ModelId: { } model } effective
        && model == modelId && effective.Provider == provider;

    private bool IsCurrent(string? provider, string modelId, string? effort, string? serviceTier) => view?.Override is { } current
        && current.ModelId == modelId && current.Provider == provider && current.ReasoningEffort == effort
        && current.ServiceTier == serviceTier;

    private ReceiverModelOption? FindModel(string? provider, string? modelId) => view?.Catalog?.Models
        .FirstOrDefault(model => model.Provider == provider && model.ModelId == modelId);

    public bool IsOverride => view?.Effective.Source == RouteModelSources.Override;

    /// <summary>"gpt-5 · 高" — the effective selection, or what is known while loading.</summary>
    public string PillText => view?.Effective is { } effective
        ? effective.ModelId is { } model ? $"{ModelLabel.Of(effective.Provider, model)} · {EffortName(effective.ReasoningEffort)}" : Loc.T("Chat.0432")
        : Loc.T("Chat.0433");

    // 2026-11-07 用户：模型名长了胶囊放不下，看不见思考级别和全名，拆开。胶囊分成“模型”和“思考级别”两段，各有菜单。

    /// <summary>The effective model id alone — the pill shows no provider (2026-11-07 user); tooltips and menus keep it.</summary>
    public string ModelText => view?.Effective is { } effective ? effective.ModelId ?? Loc.T("Chat.0434") : Loc.T("Chat.0433");

    /// <summary>"provider · model" in full, for tooltips and the effort menu.</summary>
    public string ModelLabelText => view?.Effective is { ModelId: { } model } effective ? ModelLabel.Of(effective.Provider, model) : ModelText;

    /// <summary>The effort segment shows once a model is in effect and it has (or reports) an effort.</summary>
    public bool ShowsEffort => view?.Effective is { ModelId: not null } effective && (effective.ReasoningEffort is not null || EffortChoices.Count > 0);

    public string EffortText => EffortName(view?.Effective.ReasoningEffort);

    /// <summary>The efforts the catalog lists for the effective model, marked against the effective effort.</summary>
    public IReadOnlyList<RouteEffortChoice> EffortChoices => view?.Effective is { ModelId: { } model } effective
        && view.Catalog?.Models.FirstOrDefault(item => item.ModelId == model && item.Provider == effective.Provider) is { } entry
        ? OrderEfforts(entry.ReasoningEfforts, effort => effort).Select(effort => new RouteEffortChoice(effort, effort == effective.ReasoningEffort)).ToArray()
        : [];

    public bool CanPickEffort => CanPick && EffortChoices.Count > 0;

    public string EffortAccessibleName => Loc.F("Chat.0435", EffortText, ModelLabelText);

    public string EffortToolTipText => Loc.F("Chat.0436", EffortText, ModelLabelText)
        + (DisabledReason ?? (CanPickEffort ? Loc.T("Chat.0437") : Loc.T("Chat.0438")));

    /// <summary>Keeps the effective model and switches only its effort (an override for this conversation).</summary>
    public Task SelectEffortAsync(string effort) => view?.Effective is { ModelId: { } model } effective && effort != effective.ReasoningEffort
        ? SelectAsync(effective.Provider, model, effort)
        : Task.CompletedTask;

    /// <summary>The model the draft currently targets (null while the draft follows the effective selection).</summary>
    public string? DraftModelId => draftModelId ?? view?.Effective.ModelId;

    public string? DraftProvider => draftModelId is not null ? draftProvider : view?.Effective.Provider;

    /// <summary>The effort the draft currently targets (null while the draft follows the effective selection).</summary>
    public string? DraftEffort => draftModelId is not null ? draftEffort : view?.Effective.ReasoningEffort;

    /// <summary>The requested speed. Null leaves the speed under the receiver's defaults.</summary>
    public string? DraftServiceTier => draftModelId is not null ? draftServiceTier : view?.Effective.ServiceTier;

    private IReadOnlyList<string> DraftServiceTiers => ModelSpeedPresentation.AvailableModes(FindModel(DraftProvider, DraftModelId));

    public bool HasServiceTiers => view?.Supported == true && DraftServiceTiers.Count > 0;

    public bool CanPickServiceTier => CanPick && HasServiceTiers;

    /// <summary>The current speed is confirmed by a matching applied receipt, rather than the saved intent.</summary>
    public string? ConfirmedServiceTier
    {
        get
        {
            if (view is not { Effective: { ModelId: { } model } effective, Receipt: { State: "applied", ServiceTier: { } tier } receipt }
                || receipt.RouteRevision != view.RouteRevision || receipt.Provider != effective.Provider || receipt.ModelId != model
                || receipt.ReasoningEffort != effective.ReasoningEffort
                || (effective.ServiceTier is { } desired && desired != tier)
                || !ModelSpeedPresentation.AvailableModes(FindModel(effective.Provider, model)).Contains(tier))
                return null;
            return tier;
        }
    }

    internal string? ActiveServiceTier(RuntimeModel? runtimeModel)
    {
        if (view is not { Online: true, Receipt: { State: "applied" } receipt } ||
            receipt.RouteRevision != view.RouteRevision || receipt.ModelId != view.Effective.ModelId ||
            receipt.Provider != view.Effective.Provider || receipt.ReasoningEffort != view.Effective.ReasoningEffort)
            return null;
        if (view.Effective.ServiceTier is not null || receipt.ServiceTier is not null)
            return ConfirmedServiceTier;

        var model = view.Effective.ModelId is { } selectedModel
            ? FindModel(view.Effective.Provider, selectedModel)
            : runtimeModel is { Basis: ModelBasis.Effective, Id: { } nativeModel }
                ? FindModel(runtimeModel.Provider, nativeModel)
                : null;
        return model?.DefaultServiceTier is { } inherited && ModelSpeedPresentation.AvailableModes(model).Contains(inherited)
            ? inherited : null;
    }

    public IReadOnlyList<RouteServiceTierChoice> ServiceTierChoices => GetServiceTierChoices();

    // Inherit the same native model the popup previews when there is no saved model.
    // Resolving that preview must not create a draft or imply an applied receipt.
    private ReceiverModelOption? SpeedTarget(RouteModelChoice? inheritedModel) =>
        DraftModelId is { } modelId ? FindModel(DraftProvider, modelId)
        : view?.Effective.Source == RouteModelSources.NativeDefault && inheritedModel is { } inherited
            ? FindModel(inherited.Provider, inherited.ModelId) : null;

    internal IReadOnlyList<RouteServiceTierChoice> GetServiceTierChoices(RouteModelChoice? inheritedModel = null)
    {
        if (view?.Supported != true || SpeedTarget(inheritedModel) is not { } model) return [];
        var modes = ModelSpeedPresentation.AvailableModes(model);
        var confirmed = IsEffective(model.Provider, model.ModelId) ? ConfirmedServiceTier : null;
        var selected = DraftServiceTier ?? confirmed ?? CatalogDefaultSpeed(model, modes);
        return modes.Select(mode => new RouteServiceTierChoice(mode, ModelSpeedPresentation.Name(mode),
            ModelSpeedPresentation.Describe(model, view?.Catalog?.SpeedBilling, mode), mode == selected, mode == confirmed)).ToArray();
    }

    private static string CatalogDefaultSpeed(ReceiverModelOption model, IReadOnlyList<string> modes) =>
        model.DefaultServiceTier is { } mode && modes.Contains(mode) ? mode : ModelServiceTiers.Standard;

    /// <summary>True when the in-window draft differs from the saved selection, or explicitly retries a failed one.</summary>
    public bool HasDraft => draftModelId is { } model && (!DraftConnectorCurrent
        || !IsCurrent(draftProvider, model, draftEffort, draftServiceTier) || EffectiveReceipt?.State == "failed");

    /// <summary>The draft differs from what is applied, so Apply can be enabled.</summary>
    public bool CanApply => CanPick && HasDraft && DraftConnectorCurrent
        && HasAvailableDraftSelection && HasAvailableDraftSpeed;

    private bool DraftConnectorCurrent => draftConnectorId == view?.ConnectorId && draftConnectorGeneration == connectorGeneration;
    private bool HasAvailableDraftSpeed => draftServiceTier is null || DraftServiceTiers.Contains(draftServiceTier);
    private bool HasAvailableDraftSelection => draftModelId is { } model
        && FindModel(draftProvider, model) is { } entry
        && ModelSelection.Allowed(entry, draftEffort);
    internal long DraftGeneration => draftGeneration;

    public bool CanPickDraftEffort => CanPick && DraftEffortChoices.Count > 0;

    /// <summary>
    /// The effective effort list for the draft model (the model being staged, not necessarily applied),
    /// ordered low → ultra, marked against the draft selection.
    /// </summary>
    public IReadOnlyList<RouteEffortChoice> DraftEffortChoices
    {
        get
        {
            var modelId = DraftModelId;
            var provider = DraftProvider;
            if (modelId is null) return [];
            var entry = view?.Catalog?.Models.FirstOrDefault(item => item.ModelId == modelId && item.Provider == provider);
            if (entry is null) return [];
            return OrderEfforts(entry.ReasoningEfforts, effort => effort)
                .Select(effort => new RouteEffortChoice(effort, effort == DraftEffort)).ToArray();
        }
    }

    /// <summary>Index of the draft effort within <see cref="DraftEffortChoices"/>; -1 when none is selected.</summary>
    public int SelectedEffortIndex
    {
        get
        {
            var choices = DraftEffortChoices;
            for (var i = 0; i < choices.Count; i++)
            {
                if (choices[i].IsCurrent) return i;
            }
            return -1;
        }
    }

    /// <summary>Human summary of the draft vs applied state, for the footer under the Apply button.</summary>
    public string PendingSummary
    {
        get
        {
            if (!HasDraft) return string.Empty;
            return Loc.F("Chat.0439", DraftTargetSummary);
        }
    }

    internal string DraftTargetSummary => DraftModelId is { } id
        ? $"{ModelLabel.Of(DraftProvider, id)} · {EffortName(DraftEffort)}"
          + (DraftServiceTier is { } mode ? $" · {ModelSpeedPresentation.Name(mode)}" : string.Empty)
        : string.Empty;

    /// <summary>Tooltip for the Apply button: why it is enabled or disabled.</summary>
    public string ApplyButtonToolTip => !HasDraft
        ? Loc.T("Chat.0440")
        : CanApply
            ? Loc.T("Chat.0441")
            : !DraftConnectorCurrent ? Loc.T("Chat.0442")
                : !HasAvailableDraftSelection ? Loc.T("Chat.0443")
                    : !HasAvailableDraftSpeed ? Loc.T("Chat.0444")
                        : DisabledReason ?? Loc.T("Chat.0445");

    /// <summary>Stages a model (and its chosen effort) into the draft without submitting.</summary>
    public void SetDraftModel(string? provider, string modelId, string? effort)
    {
        if (!CanPick) return;
        // A model or provider switch follows the new entry's native default (or restores the currently applied
        // speed when switching back to the running model). Selecting the same model or editing its effort keeps
        // an explicit speed if that exact catalog entry still offers it.
        var previousTier = DraftServiceTier;
        var appliedTier = AppliedSelection is { } applied && applied.Provider == provider && applied.ModelId == modelId
            ? applied.ServiceTier : null;
        var availableModes = ModelSpeedPresentation.AvailableModes(FindModel(provider, modelId));
        draftServiceTier = DraftProvider == provider && DraftModelId == modelId && previousTier is not null
            && availableModes.Contains(previousTier)
            ? previousTier
            : appliedTier is not null && availableModes.Contains(appliedTier)
                ? appliedTier
                : null;
        draftProvider = provider;
        draftModelId = modelId;
        draftEffort = effort;
        inheritedSpeedOnly = false;
        TouchDraft();
    }

    /// <summary>Stages an effort into the draft (keeping the current draft or effective model) without submitting.</summary>
    public void SetDraftEffort(string effort)
    {
        if (!CanPick || !DraftEffortChoices.Any(choice => choice.Value == effort)) return;
        if (draftModelId is null)
        {
            if (DraftModelId is { } model) SetDraftModel(DraftProvider, model, effort);
            return;
        }
        draftEffort = effort;
        inheritedSpeedOnly = false;
        TouchDraft();
    }

    internal void SetDraftServiceTier(string mode, RouteModelChoice? inheritedModel = null, string? inheritedEffort = null)
    {
        if (!CanPick || SpeedTarget(inheritedModel) is not { } model) return;
        var modes = ModelSpeedPresentation.AvailableModes(model);
        if (!modes.Contains(mode)) return;

        var isCurrentModel = IsEffective(model.Provider, model.ModelId);
        var isInheritedModel = view?.Effective.Source == RouteModelSources.NativeDefault
            && inheritedModel is { } inherited && inherited.Provider == model.Provider && inherited.ModelId == model.ModelId;
        var savedSpeed = isCurrentModel ? view?.Effective.ServiceTier : null;
        var originalSpeed = savedSpeed ?? (isCurrentModel ? ConfirmedServiceTier : null) ?? CatalogDefaultSpeed(model, modes);
        var effort = DraftModelId is null ? inheritedEffort : DraftEffort;
        if (mode == originalSpeed && (isCurrentModel && effort == view?.Effective.ReasoningEffort
            || isInheritedModel && effort == inheritedEffort))
        {
            ResetDraft();
            return;
        }

        draftProvider = model.Provider;
        draftEffort = effort;
        draftModelId = model.ModelId;
        // A full cycle restores the previous intent, including following a receiver default.
        draftServiceTier = mode == originalSpeed ? savedSpeed : mode;
        inheritedSpeedOnly = isInheritedModel && effort == inheritedEffort;
        TouchDraft();
    }

    internal void CycleDraftServiceTier(RouteModelChoice? inheritedModel = null, string? inheritedEffort = null)
    {
        if (!CanPick) return;
        var choices = GetServiceTierChoices(inheritedModel);
        for (var index = 0; index < choices.Count; index++)
        {
            if (!choices[index].IsSelected) continue;
            SetDraftServiceTier(choices[(index + 1) % choices.Count].Value, inheritedModel, inheritedEffort);
            return;
        }
        // A catalog change can remove the current draft choice.
        if (choices.Count > 0) SetDraftServiceTier(choices[0].Value, inheritedModel, inheritedEffort);
    }

    /// <summary>Commits the staged model, effort and speed together.</summary>
    public async Task ApplyAsync(bool waitForIdle = false)
    {
        if (CaptureDraft() is { } snapshot) await ApplyDraftAsync(snapshot, waitForIdle);
    }

    private bool IsSpeedOnlyDraft => inheritedSpeedOnly || (AppliedSelection is { ModelId: not null } applied
        ? applied.Provider == draftProvider && applied.ModelId == draftModelId && applied.ReasoningEffort == draftEffort
            && applied.ServiceTier != NormalizedDraftServiceTier
        : view?.Effective is { ModelId: not null } current && current.Provider == draftProvider
            && current.ModelId == draftModelId && current.ReasoningEffort == draftEffort && current.ServiceTier != draftServiceTier);

    // Capture the whole per-friend CAS target before refreshing the catalog or sending a request.
    internal RouteModelDraftSnapshot? CaptureDraft() => HasDraft && draftModelId is { } model
        && membershipId is { } membership && view is { ConnectorId: { } connector, Catalog: { } catalog }
        && DraftConnectorCurrent
        ? new RouteModelDraftSnapshot(projectId, membership, branchId, connector, catalog.Version, view.RouteRevision,
            connectorGeneration, draftGeneration, draftProvider, model, draftEffort, draftServiceTier, NormalizedDraftServiceTier, IsSpeedOnlyDraft)
        : null;

    internal bool IsDraftCurrent(RouteModelDraftSnapshot snapshot) => CanApply && snapshot == CaptureDraft();
    internal bool MatchesTarget(RouteModelDraftSnapshot snapshot) => projectId == snapshot.ProjectId
        && membershipId == snapshot.MembershipId && branchId == snapshot.BranchId && view?.ConnectorId == snapshot.ConnectorId
        && connectorGeneration == snapshot.ConnectorGeneration;

    internal async Task<RouteModelSaveResult> ApplyDraftAsync(RouteModelDraftSnapshot snapshot, bool waitForIdle)
    {
        if (!IsDraftCurrent(snapshot))
            return new(null, CanApply ? Loc.T("Chat.0386") : ApplyButtonToolTip);

        var result = await RequestAsync(snapshot.Provider, snapshot.ModelId, snapshot.ReasoningEffort,
            snapshot.ServiceTier, waitForIdle, snapshot.SpeedOnly);
        // A failed save keeps the draft (and the idempotency attempt) for retry. Never clear a newer draft.
        if (result.Saved && draftGeneration == snapshot.DraftGeneration && MatchesTarget(snapshot))
            ResetDraft();
        return result;
    }

    // The popup may be reopened while this request is pending. Own the immutable draft here
    // and retire it synchronously, so neither a second close nor a later branch can submit it.
    internal async Task<RouteModelSaveResult> SavePopupDraftAsync(RouteModelDraftSnapshot? draft, bool memberBusy)
    {
        if (draft is null || !IsDraftCurrent(draft))
        {
            var problem = CanApply ? Loc.T("Chat.0386") : ApplyButtonToolTip;
            ResetDraft();
            Error = problem;
            return new(null, problem);
        }

        if (IsNewBranch) return await ApplyDraftAsync(draft, waitForIdle: false);

        var owner = epoch;
        var connection = gateway.Generation;
        var cancelling = IsCancellingPendingSwitch;
        submittingSpeedOnly = draft.SpeedOnly;
        IsSubmitting = true;
        ResetDraft();
        try
        {
            await RefreshAsync();
            if (!Current(owner) || connection != gateway.Generation) return new(null, Loc.T("Chat.0459"));
            if (!MatchesTarget(draft))
            {
                Error = Loc.T("Chat.0442");
                return new(null, Error);
            }
            if (view is not { Supported: true, Online: true, Catalog: { } catalog } current
                || current.RouteRevision != draft.RouteRevision || catalog.Version != draft.CatalogVersion)
            {
                Error = DisabledReason ?? Loc.T("Chat.0386");
                return new(null, Error);
            }
            var waitForIdle = !cancelling && !SessionInactive && (current.ReceiverBusy ?? memberBusy);
            return await RequestAsync(draft.Provider, draft.ModelId, draft.ReasoningEffort, draft.ServiceTier, waitForIdle, draft.SpeedOnly);
        }
        finally
        {
            if (Current(owner)) IsSubmitting = false;
        }
    }

    /// <summary>Drops the draft, returning the window to the applied/effective selection.</summary>
    public void ResetDraft()
    {
        if (draftModelId is null && draftProvider is null && draftEffort is null && draftServiceTier is null) return;
        draftProvider = null;
        draftModelId = null;
        draftEffort = null;
        draftServiceTier = null;
        inheritedSpeedOnly = false;
        draftConnectorId = null;
        draftGeneration++;
        RaiseDraft();
    }

    private void TouchDraft()
    {
        // Explicit editing against the currently visible catalog is required after a receiver rebind.
        draftConnectorId = view?.ConnectorId;
        draftConnectorGeneration = connectorGeneration;
        draftGeneration++;
        if (ClearSatisfiedDraft()) return;
        RaiseDraft();
    }

    private bool ClearSatisfiedDraft()
    {
        if (draftModelId is not { } model || !DraftConnectorCurrent
            || !IsCurrent(draftProvider, model, draftEffort, draftServiceTier) || EffectiveReceipt?.State == "failed")
            return false;
        // Returning to the already-saved override (or seeing it saved elsewhere) is no longer a draft.
        // Do not let those old fields become a new dirty selection after a later settings refresh.
        ResetDraft();
        return true;
    }

    private void RaiseDraft()
    {
        foreach (var name in new[]
        {
            nameof(DraftModelId), nameof(DraftProvider), nameof(DraftEffort), nameof(HasDraft), nameof(CanApply),
            nameof(DraftEffortChoices), nameof(SelectedEffortIndex), nameof(CanPickDraftEffort), nameof(PendingSummary), nameof(ApplyButtonToolTip),
            nameof(DraftServiceTier), nameof(HasServiceTiers), nameof(CanPickServiceTier), nameof(ServiceTierChoices), nameof(DraftGeneration)
        })
        {
            OnPropertyChanged(name);
        }
        CommandManager.InvalidateRequerySuggested();
    }

    public string SourceText => view?.Effective.Source switch
    {
        RouteModelSources.Override => Loc.T("Chat.0446"),
        RouteModelSources.Connector => Loc.T("Chat.0447"),
        RouteModelSources.NativeDefault => string.Empty,
        _ => string.Empty
    };

    /// <summary>The receipt in words; null receipt is "等待确认" only when there is an intent to confirm.</summary>
    public string StateText
    {
        get
        {
            if (Error is { } failure) return failure;
            if (IsSubmitting) return SuppressSwitchProgress ? Loc.T("Chat.0448") : Loc.T("Chat.0449");
            if (view is null) return IsLoading ? Loc.T("Common.Loading") : Loc.T("Chat.0389");
            var offline = view.Online ? string.Empty : Loc.T("Chat.0349");
            if (IsWaitingForIdle) return offline + Loc.T("Chat.0450");
            if (IsNewBranch && view.Override is not null) return offline + Loc.T("Chat.NewBranchSelected");
            if (SessionInactive && EffectiveReceipt?.State != "failed")
            {
                if (branchSession.HasStarted) return offline + Loc.T("Chat.0353");
                return offline + (view.RouteRevision > 0 ? Loc.T("Chat.0451") : Loc.T("Chat.0452"));
            }
            if (EffectiveReceipt is not { } receipt)
                return view.Effective.Source switch
                {
                    RouteModelSources.NativeDefault => offline + Loc.T("Chat.0353"),
                    RouteModelSources.Override => offline + Loc.T(view.SessionActive is null ? "Chat.0449" : "Chat.0400"),
                    _ => offline + Loc.T("Chat.0453")
                };
            return offline + receipt.State switch
            {
                "applied" => Loc.T("Chat.0399"),
                "applying" => Loc.T("Chat.0449"),
                "pending" => Loc.T(view.SessionActive is null ? "Chat.0449" : "Settings.0208"),
                "failed" => Loc.T("Chat.0454") + FailureName(receipt.ErrorCode),
                _ => Loc.T("Chat.0453")
            };
        }
    }

    /// <summary>ok / pending / fail / idle; the text says the same.</summary>
    public string Tone => Error is not null ? "fail" : IsSubmitting ? "pending"
        : SessionInactive && EffectiveReceipt?.State != "failed" ? "idle"
        : EffectiveReceipt?.State switch
        {
            "applied" => "ok",
            "failed" => "fail",
            null when view?.Effective.Source == RouteModelSources.NativeDefault => "idle",
            null when view is null => "idle",
            _ => "pending"
        };

    private RouteModelReceipt? EffectiveReceipt => view?.Receipt is { } receipt
        && (receipt.State != "applied" || view.Effective.ServiceTier is null || ConfirmedServiceTier is not null)
        ? receipt : null;

    public bool IsPending => Tone == "pending";
    internal bool SessionInactive => IsNewBranch || (view?.SessionActive ?? branchSession.Active) == false;
    private bool HasQueuedSwitch => view is { ConnectorId: { } connector } current && queuedSwitch is { } queued
        && queued.Connector == connector && (current.RouteRevision == queued.Revision ||
            IsSubmitting && current.RouteRevision == queued.Revision - 1);
    // ReceiverBusy covers every conversation on the connector, including ordinary
    // work on a clone's initial configuration. Only a queued request or a
    // deferred receipt establishes that this route is waiting for idle.
    public bool IsWaitingForIdle => !SessionInactive &&
        (EffectiveReceipt?.State == "deferred" || HasQueuedSwitch && EffectiveReceipt?.State is null or "pending");
    public string? PendingModelSwitchTip => !lifetime.IsCancellationRequested && IsWaitingForIdle
        ? (view?.Online == false ? Loc.T("Chat.0349") : string.Empty) + Loc.T("Chat.0450")
        : null;
    internal RouteModelReceipt? AppliedSelection => view?.AppliedReceipt is { State: "applied" } serverApplied
        ? serverApplied
        : lastApplied is { } cached && cached.Connector == view?.ConnectorId ? cached.Receipt : null;
    private string? NormalizedDraftServiceTier
    {
        get
        {
            var tier = DraftServiceTier;
            if (tier is not null && AppliedSelection is { ServiceTier: null } applied
                && applied.Provider == DraftProvider && applied.ModelId == DraftModelId
                && applied.ReasoningEffort == DraftEffort
                && FindModel(DraftProvider, DraftModelId) is { } model
                && tier == CatalogDefaultSpeed(model, DraftServiceTiers))
                return null;
            return tier;
        }
    }
    public bool IsCancellingPendingSwitch => IsWaitingForIdle && HasDraft && AppliedSelection is { } applied
        && applied.Provider == DraftProvider
        && applied.ModelId == DraftModelId
        && applied.ReasoningEffort == DraftEffort
        && applied.ServiceTier == NormalizedDraftServiceTier;
    private bool SuppressSwitchProgress => IsSubmitting && submittingSpeedOnly || SessionInactive || HasQueuedSwitch || IsWaitingForIdle;
    // Older Hub versions omit session_active. Keep their progress indication
    // while current sessions with no receipt continue polling without an animation.
    public bool IsSwitchingModel => !lifetime.IsCancellationRequested && Error is null && !SuppressSwitchProgress && (IsSubmitting
        || view is { Online: true, RouteRevision: > 0 } && (EffectiveReceipt?.State == "applying"
            || view.SessionActive is null && EffectiveReceipt?.State is null or "pending"));
    public string? ModelChangeProblem => !lifetime.IsCancellationRequested && !IsSubmitting
        && (Error is not null || EffectiveReceipt?.State == "failed")
        ? StateText : null;

    public string AccessibleName => Loc.F("Chat.0455", PillText) + (SourceText.Length > 0 ? $"，{SourceText}" : string.Empty) + $"，{StateText}";

    public string ToolTipText => $"{PillText}" + (SourceText.Length > 0 ? $"（{SourceText}）" : string.Empty) + $"\n{StateText}"
        + (DisabledReason is { } reason ? $"\n{reason}" : "\n" + ScopeDescription);

    public bool IsMenuOpen
    {
        get => isMenuOpen;
        set
        {
            if (!SetProperty(ref isMenuOpen, value)) return;
            if (value) _ = RefreshAsync();
            UpdateTimer();
        }
    }

    /// <summary>Background / suspended conversations stop polling.</summary>
    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        if (value) CancelReads();
        else if (HasRoute) _ = RefreshAsync();
        UpdateTimer();
    }

    // Older Hub services omit session_active from the model response. The branch
    // list already identifies routes with no session to configure.
    internal void SetBranchSessionStatus((bool? Active, bool HasStarted) value)
    {
        var previous = branchSession;
        if (previous == value) return;
        branchSession = value;
        if (view?.SessionActive is null && previous.Active != value.Active) Raise();
        else if (SessionInactive && previous.HasStarted != value.HasStarted)
        {
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    /// <summary>The direct friend's membership; a change drops everything known about the previous route.</summary>
    public void SetRoute(Guid? membership)
    {
        if (membershipId == membership) return;
        membershipId = membership;
        epoch++;
        CancelReads();
        attempt = null;
        queuedSwitch = null;
        lastApplied = null;
        branchSession = default;
        view = null;
        cachedChoices = null;
        IsSubmitting = false;
        Error = null;
        ResetDraft();
        OnPropertyChanged(nameof(HasRoute));
        OnPropertyChanged(nameof(MembershipId));
        OnPropertyChanged(nameof(IsEnabled));
        Raise();
        if (membership is not null) _ = RefreshAsync();
    }

    /// <summary>The branch shown by this window; changing it discards in-flight reads and pending choices.</summary>
    public void SetBranch(Guid? branch)
    {
        if (branchId == branch) return;
        branchId = branch;
        epoch++;
        CancelReads();
        attempt = null;
        queuedSwitch = null;
        lastApplied = null;
        branchSession = default;
        view = null;
        cachedChoices = null;
        IsSubmitting = false;
        Error = null;
        ResetDraft();
        Raise();
        if (membershipId is not null) _ = RefreshAsync();
    }

    /// <summary>One read at a time, with one merged follow-up. Each caller waits for its own batch, not future polling.</summary>
    public Task RefreshAsync() => QueueRead(refreshCatalog: false);

    internal bool SupportsOnDemandCatalog => gateway.SupportsOnDemandModelCatalog;
    internal long CatalogConnection => gateway.Generation;
    internal bool IsCatalogReadPending => catalogRead is { Task.IsCompleted: false } read
        && read.Connector == view?.ConnectorId && read.Connection == CatalogConnection;

    internal Task<string?> RefreshCatalogAsync(bool automatic = false)
    {
        if (IsCatalogReadPending && catalogRead is { } read) return read.Task;
        var connector = view?.ConnectorId;
        var connection = CatalogConnection;
        var task = QueueRead(refreshCatalog: true, forceCatalog: !automatic || !gateway.SupportsFriendCatalogRefresh);
        catalogRead = (connector, connection, task);
        return task;
    }

    private Task<string?> QueueRead(bool refreshCatalog, bool forceCatalog = false)
    {
        if (!HasRoute || paused || lifetime.IsCancellationRequested)
            return Task.FromResult<string?>(refreshCatalog ? Loc.T("Chat.0456") : null);
        var batch = pendingRead ??= new PendingRead(epoch);
        batch.RefreshCatalog |= refreshCatalog;
        batch.ForceCatalog |= forceCatalog;
        if (!reading)
        {
            reading = true;
            _ = ReadBatchAsync();
        }
        return batch.Completion.Task;
    }

    private async Task ReadBatchAsync()
    {
        var batch = pendingRead;
        pendingRead = null;
        if (batch is null) { reading = false; return; }
        var owner = batch.Owner;
        var serial = ++readSerial;
        var connection = gateway.Generation;
        string? refreshError = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        readCancellation = cancellation;
        try
        {
            if (!Current(owner) || paused || membershipId is not { } membership) return;
            IsLoading = view is null;
            var branch = branchId;
            var read = await gateway.AdminAsync(connection, cancellation.Token, async admin =>
            {
                // The picker can outlive a lease. Check the Hub's current snapshot,
                // not a freshness flag retained by the previous popup.
                if (!batch.ForceCatalog)
                {
                    var saved = IsNewBranch
                        ? await admin.GetNewBranchModelSettingsAsync(projectId, membership, false, cancellation.Token)
                        : await admin.GetRouteModelSettingsAsync(projectId, membership, branch, cancellation.Token);
                    if (!batch.RefreshCatalog || saved is { Online: true, CatalogFresh: true, Catalog: not null })
                        return saved;
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                return IsNewBranch
                    ? await admin.GetNewBranchModelSettingsAsync(projectId, membership, true, cancellation.Token)
                    : await admin.RefreshRouteModelCatalogAsync(projectId, membership, branch, cancellation.Token);
            });
            if (!Current(owner) || cancellation.IsCancellationRequested || serial != readSerial || gateway.Generation != connection) return;
            Apply(read);
            if (Error is not null && !IsSubmitting) Error = null;
        }
        catch (OperationCanceledException) { refreshError = Loc.T("Chat.0457"); }
        catch (Exception exception)
        {
            if (batch.RefreshCatalog) refreshError = DescribeCatalogRefreshError(exception);
            else if (Current(owner) && !cancellation.IsCancellationRequested && serial == readSerial && view is null)
                Error = Describe(exception);
        }
        finally
        {
            if (Current(owner) && serial == readSerial) IsLoading = false;
            if (ReferenceEquals(readCancellation, cancellation)) readCancellation = null;
            batch.Completion.TrySetResult(cancellation.IsCancellationRequested ? Loc.T("Chat.0457") : refreshError);
            if (pendingRead is not null)
            {
                // Give input/rendering a turn between batches, even for a fast service under continuous polling.
                _ = timer.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = ReadBatchAsync()));
            }
            else reading = false;
        }
    }

    private void CancelReads()
    {
        readSerial++;
        catalogRead = null;
        readCancellation?.Cancel();
        pendingRead?.Completion.TrySetResult(Loc.T("Chat.0457"));
        pendingRead = null;
        IsLoading = false;
    }

    public Task SelectAsync(string modelId, string? effort) => SelectAsync(null, modelId, effort);

    /// <summary>Switches this conversation to (provider, model); provider is null when the harness reports none.</summary>
    public Task SelectAsync(string? provider, string modelId, string? effort)
    {
        if (!CanPick) return Task.CompletedTask;
        var tier = IsEffective(provider, modelId) && view?.Effective.ServiceTier is { } current
            && ModelSpeedPresentation.AvailableModes(FindModel(provider, modelId)).Contains(current) ? current : null;
        return IsCurrent(provider, modelId, effort, tier) ? Task.CompletedTask : RequestAsync(provider, modelId, effort, tier);
    }

    public Task ClearAsync() => CanClear ? RequestAsync(null, null, null, null) : Task.CompletedTask;

    private async Task<RouteModelSaveResult> RequestAsync(string? provider, string? modelId, string? effort, string? serviceTier,
        bool waitForIdle = false, bool speedOnly = false)
    {
        if (view is not { ConnectorId: { } connector } current || membershipId is not { } membership)
            return new(null, Loc.T("Chat.0458"));
        var owner = epoch;
        var receiverGeneration = connectorGeneration;
        var branch = branchId;
        var catalogVersion = current.Catalog?.Version ?? string.Empty;
        if (NewBranchSelectionChanged is { } changed)
        {
            NewBranchModel = modelId is null ? null : new RequestRouteModelOverrideCommand
            {
                MembershipId = membership, ExpectedConnectorId = connector, ExpectedCatalogVersion = catalogVersion,
                ExpectedRouteRevision = 0, Provider = provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = serviceTier
            };
            changed();
            Error = null;
            Apply(newBranchPreview!);
            return new(view!.RouteRevision, null);
        }
        var intent = new RouteRequestIdentity(membership, branch, connector, catalogVersion, current.RouteRevision,
            provider, modelId, effort, serviceTier);
        if (attempt is not { } previous || previous.Intent != intent) attempt = (intent, $"route-model-{Guid.NewGuid():N}");
        var key = attempt.Value.Key;
        var previousQueue = queuedSwitch;
        queuedSwitch = waitForIdle && !speedOnly ? (connector, current.RouteRevision + 1) : null;
        submittingSpeedOnly = speedOnly;
        IsSubmitting = true;
        Error = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestRouteModelOverrideAsync(projectId,
                new RequestRouteModelOverrideCommand
                {
                    MembershipId = membership,
                    BranchId = branch,
                    ExpectedConnectorId = connector,
                    ExpectedCatalogVersion = catalogVersion,
                    ExpectedRouteRevision = current.RouteRevision,
                    Provider = provider,
                    ModelId = modelId,
                    ReasoningEffort = effort,
                    ServiceTier = serviceTier
                },
                new CommandOptions { IdempotencyKey = key }));
            if (!Current(owner) || view?.ConnectorId != connector || connectorGeneration != receiverGeneration)
                return new(null, Loc.T("Chat.0459"));
            if (result.Data.ProjectId != projectId || result.Data.MembershipId != membership
                || branch is { } targetBranch && result.Data.BranchId is { } returnedBranch && targetBranch != returnedBranch
                || result.Data.ConnectorId != connector || result.Data.RouteRevision != current.RouteRevision + 1)
            {
                queuedSwitch = previousQueue;
                var failure = Loc.T("Chat.0460");
                Error = failure;
                _ = RefreshAfterErrorAsync(owner, connector, receiverGeneration);
                return new(null, failure);
            }
            attempt = null;
            readSerial++;
            // A receipt event can arrive before this command response. Keep the newer read of the same revision.
            if (view?.ConnectorId != result.Data.ConnectorId || view?.RouteRevision != result.Data.RouteRevision || view?.Receipt is null)
                Apply(result.Data);
            if (view is { Online: true } && EffectiveReceipt?.State is not ("applied" or "failed"))
                _ = RefreshAsync();
            return new(result.Data.RouteRevision, null);
        }
        catch (Exception exception)
        {
            if (!Current(owner) || view?.ConnectorId != connector || connectorGeneration != receiverGeneration)
                return new(null, Loc.T("Chat.0461"));
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            queuedSwitch = previousQueue;
            var failure = Describe(exception);
            Error = failure;
            _ = RefreshAfterErrorAsync(owner, connector, receiverGeneration);
            return new(null, failure);
        }
        finally
        {
            if (Current(owner)) IsSubmitting = false;
        }
    }

    private async Task RefreshAfterErrorAsync(long owner, Guid connector, long receiverGeneration)
    {
        var message = Error;
        await RefreshAsync();
        if (Current(owner) && view?.ConnectorId == connector && connectorGeneration == receiverGeneration
            && Error is null && message is not null) Error = message;
    }

    private void Apply(RouteModelSettingsView read)
    {
        if (read.ProjectId != projectId || read.MembershipId != membershipId ||
            branchId is { } selectedBranch && read.BranchId is { } returnedBranch && returnedBranch != selectedBranch) return;
        if (IsNewBranch)
        {
            newBranchPreview = read;
            if (NewBranchModel is { } model && model.ExpectedConnectorId == read.ConnectorId
                && model.ExpectedCatalogVersion == read.Catalog?.Version)
            {
                read = read with
                {
                    Override = new RouteModelOverrideView
                    {
                        ProjectId = projectId, MembershipId = model.MembershipId, Revision = 0,
                        Provider = model.Provider, ModelId = model.ModelId, ReasoningEffort = model.ReasoningEffort,
                        ServiceTier = model.ServiceTier
                    },
                    Effective = new RouteModelEffectiveSelection
                    {
                        Source = RouteModelSources.Override, Provider = model.Provider, ModelId = model.ModelId,
                        ReasoningEffort = model.ReasoningEffort, ServiceTier = model.ServiceTier
                    }
                };
            }
        }
        if (view is { } known && read.ConnectorId == known.ConnectorId && read.RouteRevision < known.RouteRevision) return;
        if (view is { } previous && previous.ConnectorId != read.ConnectorId)
        {
            connectorGeneration++;
            attempt = null;
            queuedSwitch = null;
        }
        view = read;
        cachedChoices = null;
        if (read.AppliedReceipt is { State: "applied" } serverApplied)
            lastApplied = (read.ConnectorId, serverApplied);
        else if (read.Receipt is { State: "applied" } currentApplied)
            lastApplied = (read.ConnectorId, currentApplied);
        else if (lastApplied?.Connector != read.ConnectorId)
            lastApplied = null;
        if (queuedSwitch is { } queued && (read.ConnectorId != queued.Connector || read.RouteRevision > queued.Revision
            || EffectiveReceipt?.State is "applying" or "applied" or "failed"))
            queuedSwitch = null;
        if (!IsSubmitting) ClearSatisfiedDraft();
        Raise();
    }

    private bool Current(long owner) => owner == epoch && !lifetime.IsCancellationRequested;

    private void UpdateTimer()
    {
        var run = !paused && HasRoute && !lifetime.IsCancellationRequested && (IsMenuOpen || IsPending);
        var interval = !IsSubmitting && IsSwitchingModel ? SwitchPollInterval : PollInterval;
        if (timer.Interval != interval) timer.Interval = interval;
        if (run && !timer.IsEnabled) timer.Start();
        else if (!run && timer.IsEnabled) timer.Stop();
    }

    private void Raise()
    {
        foreach (var name in new[] { nameof(Settings), nameof(CanPick), nameof(CanClear), nameof(DisabledReason), nameof(Choices), nameof(IsOverride),
            nameof(PillText), nameof(ModelText), nameof(ModelLabelText), nameof(ShowsEffort), nameof(EffortText),
            nameof(EffortChoices), nameof(CanPickEffort), nameof(EffortAccessibleName), nameof(EffortToolTipText), nameof(SourceText), nameof(StateText), nameof(Tone), nameof(IsPending), nameof(AccessibleName), nameof(ToolTipText),
            nameof(DraftModelId), nameof(DraftProvider), nameof(DraftEffort), nameof(HasDraft), nameof(CanApply),
            nameof(DraftEffortChoices), nameof(SelectedEffortIndex), nameof(PendingSummary), nameof(ApplyButtonToolTip),
            nameof(DraftServiceTier), nameof(HasServiceTiers), nameof(CanPickServiceTier), nameof(ServiceTierChoices), nameof(ConfirmedServiceTier),
            nameof(ModelChangeProblem), nameof(IsSwitchingModel), nameof(IsWaitingForIdle), nameof(PendingModelSwitchTip), nameof(IsCancellingPendingSwitch) })
            OnPropertyChanged(name);
        UpdateTimer();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>English label for a reasoning-effort value; the value itself is already English in the catalog.</summary>
    public static string EffortName(string? value) => value switch
    {
        null => "No level",
        "" => "Default",
        _ => value
    };

    /// <summary>
    /// Canonical strength order for reasoning-effort values, low → ultra (receiver-route-model-settings.md §2;
    /// the receiver's standard vocabulary is minimal / low / medium / high / xhigh / max / ultra / none).
    /// Unknown values keep their catalog order as a stable fallback.
    /// </summary>
    public static int EffortRank(string? value) => value switch
    {
        "minimal" => 0,
        "low" => 1,
        "medium" => 2,
        "high" => 3,
        "xhigh" => 4,
        "max" => 5,
        "ultra" => 6,
        "none" => 100,
        "" => 101,
        _ => 200
    };

    /// <summary>Orders effort values by strength (low → ultra), stable for unknown values.</summary>
    public static IReadOnlyList<T> OrderEfforts<T>(IEnumerable<T> efforts, Func<T, string?> value) =>
        efforts.OrderBy(item => EffortRank(value(item))).ToArray();

    private static string FailureName(string? code) => code switch
    {
        "unsupported" => Loc.T("Chat.0462"),
        "native_rejected" => Loc.T("Chat.0463"),
        "unconfirmed" => Loc.T("Chat.0464"),
        "catalog_changed" => Loc.T("Chat.0465"),
        _ => Loc.T("Chat.0466")
    };

    internal static string DescribeCatalogRefreshError(Exception exception)
    {
        if (exception is HarnessHubBusinessException business)
        {
            if (business.Code == BusinessErrorCodes.UnsupportedCapability)
                return Loc.T("Chat.0467");
            return business.Details?.GetValueOrDefault("catalog_refresh") switch
            {
                "offline" => Loc.T("Chat.0468"),
                "timeout" => Loc.T("Chat.0469"),
                "config_invalid" => Loc.T("Chat.0470"),
                _ => Describe(business)
            };
        }
        return Describe(exception);
    }

    private static string Describe(Exception exception) => exception is HarnessHubBusinessException business ? business.Code switch
    {
        BusinessErrorCodes.VersionConflict => Loc.T("Chat.0471"),
        BusinessErrorCodes.UnsupportedCapability => Loc.T("Chat.0472"),
        BusinessErrorCodes.ResourceBusy => Loc.T("Chat.0473"),
        BusinessErrorCodes.ParticipationConflict => Loc.T("Chat.0474"),
        BusinessErrorCodes.ValidationError => Loc.T("Chat.0475"),
        BusinessErrorCodes.NotFound => Loc.T("Chat.0476"),
        _ => UiError.From(exception).Message
    } : UiError.From(exception).Message;

    public void Dispose()
    {
        lifetime.Cancel();
        CancelReads();
        epoch++;
        timer.Stop();
        Raise();
    }
}

internal sealed record RouteModelDraftSnapshot(Guid ProjectId, Guid MembershipId, Guid? BranchId, Guid ConnectorId,
    string CatalogVersion, long RouteRevision, long ConnectorGeneration, long DraftGeneration, string? Provider, string ModelId,
    string? ReasoningEffort, string? DraftServiceTier, string? ServiceTier, bool SpeedOnly);

internal sealed record RouteModelSaveResult(long? SavedRevision, string? Failure)
{
    public bool Saved => SavedRevision is not null && Failure is null;
}

public sealed record RouteEffortChoice(string Value, bool IsCurrent)
{
    public string DisplayName => RouteModelPickerViewModel.EffortName(Value);
}

public sealed record RouteServiceTierChoice(string Value, string DisplayName, string Description, bool IsSelected, bool IsConfirmed);

public sealed record RouteModelChoice(string? Provider, string ModelId, IReadOnlyList<RouteEffortChoice> Efforts, bool IsCurrentModel)
{
    /// <summary>"provider · model", or the model alone when the harness reports no provider.</summary>
    public string Label => ModelLabel.Of(Provider, ModelId);
}
