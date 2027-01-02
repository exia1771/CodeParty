using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>
/// The group's own Decision rules (shown in group settings). Rules are saved per group; eligibility is projected for the
/// branch being viewed, so a temporary friend of another branch shows "不在当前分支" instead of being rebound. The list
/// is read-only; editing opens the rule-set window and importing opens the preset import window.
/// </summary>
public sealed class DecisionProjectRulesViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Guid? teamId;
    private readonly Func<Guid?> branchId;
    private readonly Func<Guid, bool>? isInGroup;
    private DecisionProjectRulesView? view;
    private DecisionRuleSetEditorViewModel? editor;
    private DecisionImportViewModel? importer;
    private bool loading;
    private long epoch;
    private string? error, notice;

    public DecisionProjectRulesViewModel(ServiceGateway gateway, Guid projectId, Guid? teamId, string groupName, Func<Guid?> branchId,
        Func<Guid, bool>? isInGroup = null)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.teamId = teamId;
        this.branchId = branchId;
        this.isInGroup = isInGroup;
        GroupName = groupName;
        EditCommand = new RelayCommand(OpenEditor, () => view is not null && !loading);
        ImportCommand = new RelayCommand(OpenImport, () => view is not null && !loading && teamId is not null);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !loading);
    }

    public Guid ProjectId => projectId;
    public string GroupName { get; }
    public string Title => Loc.F("Decision.0029", GroupName);
    public ObservableCollection<DecisionRuleRow> Rules { get; } = [];
    public ICommand EditCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand RefreshCommand { get; }
    public event Action<DecisionRuleSetEditorViewModel>? EditorRequested;
    public event Action<DecisionImportViewModel>? ImportRequested;
    public event Action? WindowClosed;

    public bool IsLoading => loading && view is null;
    public string SummaryText => view is null
        ? IsLoading ? Loc.T("Common.Loading") : string.Empty
        : Loc.F("Decision.0025", Rules.Count);
    public string? AvailabilityWarning
    {
        get
        {
            var count = Rules.Count(rule => !rule.IsAvailable);
            return count == 0 ? null : Loc.F("Decision.Group.AvailabilityWarning", count);
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    /// <summary>Result of the last import or save, e.g. "已导入 3 条，跳过 1 条".</summary>
    public string? Notice
    {
        get => notice;
        private set => SetProperty(ref notice, value);
    }

    internal int Version => view?.Version ?? 0;

    public void Closed()
    {
        epoch++;
        WindowClosed?.Invoke();
    }

    public async Task RefreshAsync()
    {
        if (loading) return;
        if (branchId() is not { } branch)
        {
            Error = Loc.T("Decision.0032");
            return;
        }

        var owner = ++epoch;
        loading = true;
        Changed();
        try
        {
            var value = await gateway.AdminAsync(admin => admin.GetDecisionProjectRulesAsync(projectId, branch));
            if (owner != epoch) return;
            Apply(value, allowSameVersion: true);
            Error = null;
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

    /// <summary>A project event announced a newer rules version (SSE carries no content): re-read if it is newer.</summary>
    public void OnRulesChanged(int version)
    {
        if (version > Version) _ = RefreshAsync();
    }

    private void Apply(DecisionProjectRulesView value, bool allowSameVersion)
    {
        if (view is not null && (value.Version < view.Version || (!allowSameVersion && value.Version == view.Version && value.BranchId == view.BranchId)))
        {
            return;
        }

        view = value;
        Rules.Clear();
        foreach (var rule in value.Rules) Rules.Add(new DecisionRuleRow(rule));
        Changed();
    }

    private void OpenEditor()
    {
        if (view is not { } current) return;
        if (editor is not null)
        {
            EditorRequested?.Invoke(editor);
            return;
        }

        var version = current.Version;
        var branch = current.BranchId;
        var allowFreeText = gateway.SupportsDecisionRuleTargets;
        var multi = gateway.SupportsDecisionRuleMultiTargets;
        editor = new DecisionRuleSetEditorViewModel(
            Loc.F("Decision.0033", GroupName),
            hasName: false,
            null,
            current.Rules,
            current.Candidates,
            multi ? Loc.T("Decision.Multi.GroupHelp") : allowFreeText ? Loc.T("Decision.0175") : Loc.T("Decision.0034"),
            async (_, rules, key) =>
            {
                var command = new SaveDecisionProjectRulesCommand { BranchId = branch, ExpectedVersion = version, Rules = rules };
                var result = await gateway.AdminAsync(admin => admin.SaveDecisionProjectRulesAsync(projectId, command, new CommandOptions { IdempotencyKey = key }));
                Apply(result.Data, allowSameVersion: true);
                Notice = Loc.T("Decision.0035");
            },
            allowFreeTextTarget: allowFreeText, allowMultiple: multi);
        editor.WindowClosed += () => editor = null;
        EditorRequested?.Invoke(editor);
    }

    private void OpenImport()
    {
        if (teamId is not { } team || view is null) return;
        if (importer is null)
        {
            importer = new DecisionImportViewModel(gateway, team, projectId, () => view?.BranchId, () => Version, result =>
            {
                Apply(result.Rules, allowSameVersion: true);
                Notice = Loc.F("Decision.0036", result.ImportedCount, result.SkippedCount);
            }, () => view?.Candidates, isInGroup);
            importer.WindowClosed += () => importer = null;
        }

        ImportRequested?.Invoke(importer);
    }

    private void Changed()
    {
        foreach (var name in new[] { nameof(IsLoading), nameof(SummaryText), nameof(AvailabilityWarning) })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>
/// 「从预设导入」: choose a named preset and copy its rules into this group. merge (default) keeps the group's existing
/// mapping for a task with the same name and only adds missing rows; replace overwrites the whole set and must be
/// confirmed. The service performs the import atomically and reports imported / skipped counts.
/// </summary>
public sealed class DecisionImportViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid teamId;
    private readonly Guid projectId;
    private readonly Func<Guid?> branchId;
    private readonly Func<int> rulesVersion;
    private readonly Action<DecisionPresetImportResult> imported;
    private readonly Func<IReadOnlyList<DecisionAgentOption>?>? branchCandidates;
    private readonly Func<Guid, bool>? isInGroup;
    private DecisionPresetSummary? selected;
    private DecisionPresetView? preview;
    private int previewUnavailableCount;
    private bool loading, busy, replace, replaceConfirmed, done;
    private string? error, result;
    private string importKey = NewKey();
    private long previewEpoch;

    public DecisionImportViewModel(ServiceGateway gateway, Guid teamId, Guid projectId, Func<Guid?> branchId, Func<int> rulesVersion,
        Action<DecisionPresetImportResult> imported,
        Func<IReadOnlyList<DecisionAgentOption>?>? branchCandidates = null,
        Func<Guid, bool>? isInGroup = null)
    {
        this.gateway = gateway;
        this.teamId = teamId;
        this.projectId = projectId;
        this.branchId = branchId;
        this.rulesVersion = rulesVersion;
        this.imported = imported;
        this.branchCandidates = branchCandidates;
        this.isInGroup = isInGroup;
        ImportCommand = new RelayCommand(() => _ = ImportAsync(), () => CanImport);
    }

    public string Title => Loc.T("Decision.0037");
    public ObservableCollection<DecisionPresetSummary> Presets { get; } = [];
    public ObservableCollection<DecisionRuleRow> PreviewRules { get; } = [];
    public ICommand ImportCommand { get; }
    public event Action? WindowClosed;

    public bool IsLoading => loading;
    public bool IsBusy => busy;
    public bool HasNoPresets => !loading && Presets.Count == 0 && Error is null;
    public bool ShowsOptions => !loading && !done && Presets.Count > 0;
    public bool IsDone => done;
    public bool CanImport => !busy && !loading && !done && selected is not null && (!replace || replaceConfirmed);
    public string ImportText => busy ? Loc.T("Decision.0038") : replace ? Loc.T("Decision.0039") : Loc.T("Decision.0040");

    public DecisionPresetSummary? SelectedPreset
    {
        get => selected;
        set
        {
            if (!SetProperty(ref selected, value)) return;
            importKey = NewKey();
            OnPropertyChanged(nameof(PreviewText));
            _ = LoadPreviewAsync();
            Changed();
        }
    }

    public string PreviewText => selected is null
        ? Loc.T("Decision.0041")
        : preview is not null && preview.PresetId == selected.PresetId
            ? previewUnavailableCount > 0
                ? Loc.F("Decision.0042", selected.Name, preview.Rules.Count, previewUnavailableCount)
                : Loc.F("Decision.0043", selected.Name, preview.Rules.Count)
            : selected.InvalidRuleCount > 0
                ? Loc.F("Decision.0044", selected.Name, selected.RuleCount, selected.InvalidRuleCount)
                : Loc.F("Decision.0045", selected.Name, selected.RuleCount);

    public bool IsMerge
    {
        get => !replace;
        set
        {
            if (value && replace)
            {
                replace = false;
                ModeChanged();
            }
        }
    }

    public bool IsReplace
    {
        get => replace;
        set
        {
            if (value && !replace)
            {
                replace = true;
                ModeChanged();
            }
        }
    }

    /// <summary>replace overwrites every rule of this group; the import stays disabled until this is ticked.</summary>
    public bool IsReplaceConfirmed
    {
        get => replaceConfirmed;
        set
        {
            if (SetProperty(ref replaceConfirmed, value)) Changed();
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public string? Result
    {
        get => result;
        private set => SetProperty(ref result, value);
    }

    public async Task LoadAsync()
    {
        if (loading) return;
        loading = true;
        Changed();
        try
        {
            var catalog = await gateway.AdminAsync(admin => admin.GetDecisionPresetsAsync(teamId));
            var keep = selected?.PresetId;
            Presets.Clear();
            foreach (var preset in catalog.Presets) Presets.Add(preset);
            SelectedPreset = Presets.FirstOrDefault(preset => preset.PresetId == keep) ?? Presets.FirstOrDefault();
            Error = null;
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            loading = false;
            Changed();
        }
    }

    public void Closed() => WindowClosed?.Invoke();

    private async Task LoadPreviewAsync()
    {
        var owner = ++previewEpoch;
        PreviewRules.Clear();
        preview = null;
        previewUnavailableCount = 0;
        if (selected is not { } summary) return;
        try
        {
            var value = await gateway.AdminAsync(admin => admin.GetDecisionPresetAsync(teamId, summary.PresetId));
            if (owner != previewEpoch) return;
            preview = value;
            var availableInBranch = branchCandidates?.Invoke()?.Select(option => option.AgentId).ToHashSet();
            string ProjectState(Guid id, string state) =>
                DecisionText.IsAvailable(state) && availableInBranch is not null && !availableInBranch.Contains(id)
                    ? isInGroup?.Invoke(id) == true ? "not_in_branch" : "not_in_project"
                    : state;
            foreach (var rule in value.Rules)
            {
                var projected = rule with
                {
                    AgentState = ProjectState(rule.AgentId, rule.AgentState),
                    AdditionalAgents = rule.AdditionalAgents?.Select(agent =>
                        agent with { AgentState = ProjectState(agent.AgentId, agent.AgentState) }).ToArray()
                };
                if (!DecisionText.AllAvailable(projected)) previewUnavailableCount++;
                PreviewRules.Add(new DecisionRuleRow(projected));
            }

            OnPropertyChanged(nameof(PreviewText));
        }
        catch (Exception exception)
        {
            if (owner == previewEpoch) Error = UiError.From(exception).Message;
        }
    }

    private async Task ImportAsync()
    {
        if (selected is not { } summary || branchId() is not { } branch) return;
        Error = null;
        busy = true;
        Changed();
        try
        {
            var command = new ImportDecisionPresetCommand
            {
                BranchId = branch,
                PresetId = summary.PresetId,
                ExpectedPresetVersion = preview?.PresetId == summary.PresetId ? preview.Version : summary.Version,
                ExpectedVersion = rulesVersion(),
                Mode = replace ? "replace" : "merge"
            };
            var key = importKey;
            var value = await gateway.AdminAsync(admin => admin.ImportDecisionPresetAsync(projectId, command, new CommandOptions { IdempotencyKey = key }));
            imported(value.Data);
            Result = value.Data.SkippedCount > 0 && !replace
                ? Loc.F("Decision.0046", value.Data.ImportedCount, value.Data.SkippedCount)
                : Loc.F("Decision.0036", value.Data.ImportedCount, value.Data.SkippedCount);
            done = true;
        }
        catch (Exception exception)
        {
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict
                ? Loc.T("Decision.0047")
                : failure.Message;
            if (!failure.Retryable) importKey = NewKey();
        }
        finally
        {
            busy = false;
            Changed();
        }
    }

    private void ModeChanged()
    {
        replaceConfirmed = false;
        importKey = NewKey();
        OnPropertyChanged(nameof(IsMerge));
        OnPropertyChanged(nameof(IsReplace));
        OnPropertyChanged(nameof(IsReplaceConfirmed));
        Changed();
    }

    private void Changed()
    {
        foreach (var name in new[] { nameof(IsLoading), nameof(IsBusy), nameof(HasNoPresets), nameof(ShowsOptions), nameof(IsDone), nameof(CanImport), nameof(ImportText) })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private static string NewKey() => "decision-preset-import-" + Guid.NewGuid().ToString("N");
}
