using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Decisions;

/// <summary>A read-only rule row (preset card / group rules list): task → friend with a text + icon eligibility state.</summary>
public sealed class DecisionRuleRow(DecisionRuleView view)
{
    public DecisionRuleView View => view;
    public string TaskText => view.TaskText;
    public string AgentName => DecisionText.AgentName(view);
    public bool IsAvailable => DecisionText.IsAvailable(view.AgentState);
    public string StateText => DecisionText.StateLabel(view.AgentState);
    public string StateGlyph => DecisionText.StateGlyph(view.AgentState);
    public string AccessibleName => Loc.F("Decision.0067", TaskText, AgentName, StateText);
}

/// <summary>A friend suggestion in the rule editor; unavailable bound friends already used by a row stay listed, marked.</summary>
public sealed record DecisionAgentChoice(Guid AgentId, string Label, bool IsAvailable, string? MatchName = null)
{
    public override string ToString() => Label;
}

/// <summary>
/// The rule-set edit window shared by a named preset (with a name) and a group's own rules. All adding, editing and
/// removing of rows happens here, never inline in a list. Submitting is delegated to the owner, which knows which
/// RPC and which version to use; this window only validates and keeps the draft until the service accepts it.
/// </summary>
public sealed class DecisionRuleSetEditorViewModel : ObservableObject
{
    public delegate Task Submit(string? name, IReadOnlyList<DecisionRuleDraft> rules, string idempotencyKey);

    private readonly Submit submit;
    private readonly bool hasName;
    private readonly bool allowFreeTextTarget;
    private string name;
    private string? error;
    private bool busy, confirmDiscard, allowClose, dirty;
    private string saveKey = NewKey();

    public DecisionRuleSetEditorViewModel(
        string title,
        bool hasName,
        string? initialName,
        IReadOnlyList<DecisionRuleView> rules,
        IReadOnlyList<DecisionAgentOption> candidates,
        string candidateNote,
        Submit submit,
        bool allowFreeTextTarget = true)
    {
        Title = title;
        this.hasName = hasName;
        this.allowFreeTextTarget = allowFreeTextTarget;
        name = initialName ?? string.Empty;
        this.submit = submit;
        CandidateNote = allowFreeTextTarget ? candidateNote : Loc.T("Decision.0173");
        var choices = candidates
            .Select(option => new DecisionAgentChoice(
                option.AgentId,
                option.IsTemporary ? Loc.F("Decision.0068", option.DisplayName) : option.DisplayName,
                true,
                option.DisplayName))
            .ToList();
        foreach (var rule in rules.Where(rule => rule.AgentId != Guid.Empty && choices.All(choice => choice.AgentId != rule.AgentId)))
        {
            // Keep the row's current bound friend selectable so editing other rows never silently rebinds it.
            choices.Add(new DecisionAgentChoice(rule.AgentId, $"{DecisionText.AgentName(rule)}（{DecisionText.StateLabel(rule.AgentState)}）", false));
        }

        Choices = choices;
        foreach (var rule in rules)
        {
            if (rule.AgentId == Guid.Empty)
            {
                Rows.Add(new DecisionRuleEditRow(this, rule.Id, rule.TaskText, null, rule.TargetText ?? rule.AgentDisplayName ?? string.Empty));
            }
            else
            {
                var matched = choices.FirstOrDefault(choice => choice.AgentId == rule.AgentId);
                Rows.Add(new DecisionRuleEditRow(this, rule.Id, rule.TaskText, matched, matched?.Label ?? DecisionText.AgentName(rule)));
            }
        }

        AddRowCommand = new RelayCommand(AddRow, () => !busy && Rows.Count < DecisionContract.MaxRules);
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        DiscardCommand = new RelayCommand(() => { allowClose = true; CloseRequested?.Invoke(); });
        KeepEditingCommand = new RelayCommand(() => ConfirmDiscard = false);
        if (Rows.Count == 0) AddRow();
        dirty = false;
    }

    public string Title { get; }
    public bool HasName => hasName;
    public bool AllowFreeTextTarget => allowFreeTextTarget;
    public string CandidateNote { get; }
    public IReadOnlyList<DecisionAgentChoice> Choices { get; }
    public bool HasNoCandidates => Choices.All(choice => !choice.IsAvailable);
    public string NoCandidatesText => allowFreeTextTarget ? Loc.T("Decision.0171") : Loc.T("Decision.0161");
    public ObservableCollection<DecisionRuleEditRow> Rows { get; } = [];
    public ICommand AddRowCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand KeepEditingCommand { get; }
    public event Action? CloseRequested;
    public event Action? WindowClosed;

    /// <summary>Raised after a row is added so the view can focus its task box.</summary>
    public event Action<DecisionRuleEditRow>? RowAdded;

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value ?? string.Empty)) Changed();
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public bool IsBusy => busy;
    public bool CanEdit => !busy;
    public bool CanSave => !busy && (!hasName || Name.Trim().Length > 0);
    public string SaveText => busy ? Loc.T("Settings.0177") : Loc.T("Common.Save");
    public string CountText => Loc.F("Decision.0069", Rows.Count, DecisionContract.MaxRules);

    public bool ConfirmDiscard
    {
        get => confirmDiscard;
        private set => SetProperty(ref confirmDiscard, value);
    }

    public bool TryClose()
    {
        if (busy) return false;
        if (allowClose || !dirty) return true;
        ConfirmDiscard = true;
        return false;
    }

    public void Closed() => WindowClosed?.Invoke();

    internal void RowChanged() => Changed();

    internal void Remove(DecisionRuleEditRow row)
    {
        if (busy) return;
        Rows.Remove(row);
        Changed();
    }

    private void AddRow()
    {
        var row = new DecisionRuleEditRow(this, Guid.Empty, string.Empty, null, string.Empty);
        Rows.Add(row);
        Changed();
        RowAdded?.Invoke(row);
    }

    private DecisionAgentChoice? MatchUniqueAvailableChoice(string targetText)
    {
        var matches = Choices
            .Where(choice => choice.IsAvailable && (
                string.Equals(choice.Label.Trim(), targetText, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(choice.MatchName) &&
                 string.Equals(choice.MatchName.Trim(), targetText, StringComparison.OrdinalIgnoreCase))))
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private IReadOnlyList<DecisionRuleDraft>? Drafts()
    {
        if (hasName && Name.Trim().Length == 0)
        {
            Error = Loc.T("Decision.0070");
            return null;
        }

        var drafts = new List<DecisionRuleDraft>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var row in Rows)
        {
            number++;
            var task = row.TaskText.Trim();
            var targetText = row.AgentInputText.Trim();
            if (task.Length == 0 && row.SelectedAgent is null && targetText.Length == 0) continue; // an untouched empty row is not a rule
            if (task.Length == 0)
            {
                Error = Loc.F("Decision.0071", number);
                return null;
            }

            if (task.Length > DecisionContract.MaxTaskTextChars)
            {
                Error = Loc.F("Decision.0072", number, DecisionContract.MaxTaskTextChars);
                return null;
            }

            if (!seen.Add(task))
            {
                Error = Loc.F("Decision.0074", number, task);
                return null;
            }

            if (row.SelectedAgent is { } agent)
            {
                drafts.Add(new DecisionRuleDraft { Id = row.Id, TaskText = task, AgentId = agent.AgentId });
                continue;
            }

            if (targetText.Length == 0)
            {
                Error = Loc.F("Decision.0073", number);
                return null;
            }

            if (targetText.Length > DecisionContract.MaxTargetTextChars)
            {
                Error = Loc.F("Decision.0168", number, DecisionContract.MaxTargetTextChars);
                return null;
            }

            if (allowFreeTextTarget)
            {
                drafts.Add(new DecisionRuleDraft { Id = row.Id, TaskText = task, AgentId = Guid.Empty, TargetText = targetText });
            }
            else if (MatchUniqueAvailableChoice(targetText) is { } matched)
            {
                drafts.Add(new DecisionRuleDraft { Id = row.Id, TaskText = task, AgentId = matched.AgentId });
            }
            else
            {
                Error = Loc.F("Decision.0169", number);
                return null;
            }
        }

        if (drafts.Count > DecisionContract.MaxRules)
        {
            Error = Loc.F("Decision.0075", DecisionContract.MaxRules);
            return null;
        }

        return drafts;
    }

    private async Task SaveAsync()
    {
        Error = null;
        if (Drafts() is not { } drafts) return;
        busy = true;
        Changed(markDirty: false);
        try
        {
            await submit(hasName ? Name.Trim() : null, drafts, saveKey);
            dirty = false;
            allowClose = true;
            busy = false;
            CloseRequested?.Invoke();
        }
        catch (Exception exception)
        {
            var failure = Data.UiError.From(exception);
            Error = failure.IsVersionConflict
                ? Loc.T("Decision.0076")
                : failure.Message;
            if (!failure.Retryable) saveKey = NewKey();
        }
        finally
        {
            busy = false;
            Changed(markDirty: false);
        }
    }

    private void Changed(bool markDirty = true)
    {
        if (markDirty)
        {
            dirty = true;
            ConfirmDiscard = false;
            saveKey = NewKey();
        }

        foreach (var property in new[] { nameof(IsBusy), nameof(CanEdit), nameof(CanSave), nameof(SaveText), nameof(CountText) })
        {
            OnPropertyChanged(property);
        }

        CommandManager.InvalidateRequerySuggested();
    }

    private static string NewKey() => "decision-rules-save-" + Guid.NewGuid().ToString("N");
}

/// <summary>One editable rule: multiline task description and an editable friend field with candidate suggestions.</summary>
public sealed class DecisionRuleEditRow : ObservableObject
{
    private readonly DecisionRuleSetEditorViewModel owner;
    private string taskText;
    private DecisionAgentChoice? selectedAgent;
    private string agentInputText;
    private bool suppressTextSync;

    public DecisionRuleEditRow(DecisionRuleSetEditorViewModel owner, Guid id, string taskText, DecisionAgentChoice? agent, string? initialInputText = null)
    {
        this.owner = owner;
        Id = id;
        this.taskText = taskText;
        selectedAgent = agent;
        agentInputText = initialInputText ?? agent?.Label ?? string.Empty;
        RemoveCommand = new RelayCommand(() => owner.Remove(this), () => owner.CanEdit);
    }

    public Guid Id { get; }
    public bool SupportsSuggestions => owner.AllowFreeTextTarget;
    public IReadOnlyList<DecisionAgentChoice> Choices => owner.Choices;
    public ICommand RemoveCommand { get; }

    public string TaskText
    {
        get => taskText;
        set
        {
            if (SetProperty(ref taskText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(RemoveName));
                owner.RowChanged();
            }
        }
    }

    public DecisionAgentChoice? SelectedAgent
    {
        get => selectedAgent;
        set
        {
            if (!SetProperty(ref selectedAgent, value)) return;
            if (value is not null && !string.Equals(agentInputText, value.Label, StringComparison.Ordinal))
            {
                suppressTextSync = true;
                try
                {
                    agentInputText = value.Label;
                    OnPropertyChanged(nameof(AgentInputText));
                }
                finally
                {
                    suppressTextSync = false;
                }
            }

            NotifyHintChanged();
            owner.RowChanged();
        }
    }

    public string AgentInputText
    {
        get => agentInputText;
        set
        {
            if (suppressTextSync) return;
            var next = value ?? string.Empty;
            if (!SetProperty(ref agentInputText, next)) return;
            if (selectedAgent is not null && !string.Equals(next, selectedAgent.Label, StringComparison.Ordinal))
            {
                selectedAgent = null;
                OnPropertyChanged(nameof(SelectedAgent));
            }

            NotifyHintChanged();
            owner.RowChanged();
        }
    }

    /// <summary>The kept bound friend can no longer be routed to; the row stays but is marked (text, not colour only).</summary>
    public bool IsUnavailable => selectedAgent is { IsAvailable: false };

    /// <summary>Free-text target not explicitly bound to a dropdown candidate.</summary>
    public bool IsUnboundFreeText => selectedAgent is null && !string.IsNullOrWhiteSpace(agentInputText);

    public bool ShowsRowHint => IsUnavailable || (owner.AllowFreeTextTarget && IsUnboundFreeText);

    public string RowHintText => IsUnavailable
        ? Loc.T("Decision.0165")
        : IsUnboundFreeText
            ? (owner.AllowFreeTextTarget ? Loc.T("Decision.0172") : Loc.T("Decision.0173"))
            : string.Empty;

    public string RemoveName => string.IsNullOrWhiteSpace(taskText) ? Loc.T("Decision.0077") : Loc.F("Decision.0078", taskText);

    private void NotifyHintChanged()
    {
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(IsUnboundFreeText));
        OnPropertyChanged(nameof(ShowsRowHint));
        OnPropertyChanged(nameof(RowHintText));
    }
}
