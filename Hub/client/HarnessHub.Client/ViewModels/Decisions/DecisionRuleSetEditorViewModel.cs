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
    public string AgentNames => view.AdditionalAgents is not { Count: > 0 }
        ? DecisionText.AgentName(view)
        : string.Join(Loc.T("Decision.Multi.Separator"), DecisionText.Targets(view).Select(agent => agent.AgentDisplayName ?? Loc.T("Decision.0090")));
    public string AgentName => view.AdditionalAgents is not { Count: > 0 }
        ? DecisionText.AgentName(view)
        : string.Join(Loc.T("Decision.Multi.Separator"), DecisionText.Targets(view).Select(agent =>
        {
            var name = agent.AgentDisplayName ?? Loc.T("Decision.0090");
            return DecisionText.IsAvailable(agent.AgentState) ? name : $"{name} ({DecisionText.StateLabel(agent.AgentState)})";
        }));
    public bool IsAvailable => DecisionText.AllAvailable(view);
    public string StateText => view.AdditionalAgents is { Count: > 0 } && !IsAvailable
        ? DecisionText.Targets(view).Any(a => DecisionText.IsAvailable(a.AgentState))
            ? Loc.T("Decision.Multi.Partial") : Loc.T("Decision.0089")
        : DecisionText.StateLabel(view.AgentState);
    public string StateGlyph => DecisionText.StateGlyph(IsAvailable ? "available" : "unknown");
    public string AccessibleName => Loc.F("Decision.0067", TaskText, AgentName, StateText);
}

/// <summary>A friend suggestion in the rule editor; unavailable bound friends already used by a row stay listed, marked.</summary>
public sealed record DecisionAgentChoice(Guid AgentId, string Label, bool IsAvailable, string? MatchName = null)
{
    public string Initial => System.Globalization.StringInfo.GetNextTextElement(Label);
    public System.Windows.Media.Color StartColor => Data.ContractMapping.MemberPalette(AgentId)[0];
    public System.Windows.Media.Color EndColor => Data.ContractMapping.MemberPalette(AgentId)[1];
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
        bool allowFreeTextTarget = true,
        bool allowMultiple = false)
    {
        Title = title;
        this.hasName = hasName;
        this.allowFreeTextTarget = allowFreeTextTarget;
        AllowMultiple = allowMultiple;
        name = initialName ?? string.Empty;
        this.submit = submit;
        CandidateNote = allowFreeTextTarget ? candidateNote : Loc.T("Decision.0173");
        var ambiguous = candidates.GroupBy(c => c.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = candidates.Select(option =>
        {
            var label = option.IsTemporary ? Loc.F("Decision.0068", option.DisplayName) : option.DisplayName;
            if (ambiguous.Contains(option.DisplayName.Trim())) label += $" · {option.AgentId.ToString("N")[..6]}";
            return new DecisionAgentChoice(option.AgentId, label, true, option.DisplayName);
        }).ToList();
        var byId = choices.ToDictionary(choice => choice.AgentId);
        foreach (var agent in rules.SelectMany(DecisionText.Targets))
        {
            if (byId.ContainsKey(agent.AgentId)) continue;
            var name = agent.AgentDisplayName ?? Loc.T("Decision.0090");
            var choice = new DecisionAgentChoice(agent.AgentId, $"{name} ({DecisionText.StateLabel(agent.AgentState)})", false);
            choices.Add(choice);
            byId.Add(agent.AgentId, choice);
        }

        Choices = choices;
        foreach (var rule in rules)
        {
            var targets = DecisionText.Targets(rule).Select(a => byId[a.AgentId]).ToArray();
            Rows.Add(new DecisionRuleEditRow(this, rule.Id, rule.TaskText, targets, rule.TargetText ?? rule.AgentDisplayName));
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
    public bool AllowMultiple { get; }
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
    public event Action<DecisionRuleEditRow?>? RowRemoved;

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
        var index = Rows.IndexOf(row);
        if (index < 0) return;
        Rows.RemoveAt(index);
        Changed();
        RowRemoved?.Invoke(Rows.Count == 0 ? null : Rows[Math.Min(index, Rows.Count - 1)]);
    }

    private void AddRow()
    {
        var row = new DecisionRuleEditRow(this, Guid.Empty, string.Empty, [], null);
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
                drafts.Add(new DecisionRuleDraft
                {
                    Id = row.Id, TaskText = task, AgentId = agent.AgentId,
                    AdditionalAgentIds = row.SelectedAgents.Count > 1
                        ? row.SelectedAgents.Skip(1).Select(a => a.AgentId).ToArray() : null
                });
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

/// <summary>One task binds to distinct friends by ID, or to one legacy text hint.</summary>
public sealed class DecisionRuleEditRow : ObservableObject
{
    private readonly DecisionRuleSetEditorViewModel owner;
    private readonly List<DecisionAgentChoice> selected;
    private readonly HashSet<Guid> retained;
    private string taskText;
    private string agentInputText;

    internal DecisionRuleEditRow(DecisionRuleSetEditorViewModel owner, Guid id, string taskText,
        DecisionAgentChoice[] targets, string? initialInputText)
    {
        this.owner = owner;
        Id = id;
        this.taskText = taskText;
        selected = [.. targets];
        retained = targets.Where(a => !a.IsAvailable).Select(a => a.AgentId).ToHashSet();
        agentInputText = SelectedAgent?.Label ?? initialInputText ?? string.Empty;
        RemoveCommand = new RelayCommand(() => owner.Remove(this), () => owner.CanEdit);
    }

    public Guid Id { get; }
    public bool SupportsSuggestions => owner.AllowFreeTextTarget;
    public bool AllowMultiple => owner.AllowMultiple;
    public IReadOnlyList<DecisionAgentChoice> Choices => owner.Choices;
    public IEnumerable<DecisionAgentChoice> Options => Choices.Where(c => c.IsAvailable || retained.Contains(c.AgentId));
    public IReadOnlyList<DecisionAgentChoice> SelectedAgents => selected;
    public IEnumerable<DecisionAgentChoice> Chips => IsUnboundFreeText
        ? [new DecisionAgentChoice(Guid.Empty, agentInputText, false)]
        : selected.Take(3);
    public string MoreText => selected.Count > 3 ? $"+{selected.Count - 3}" : string.Empty;
    public string SelectionText => selected.Count > 0
        ? string.Join(Loc.T("Decision.Multi.Separator"), selected.Select(a => a.Label)) : agentInputText;
    public ICommand RemoveCommand { get; }
    public string TaskText
    {
        get => taskText;
        set
        {
            if (!SetProperty(ref taskText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(RemoveName));
            owner.RowChanged();
        }
    }

    // Older desktops bind a single agent and a text field. The first ID stays in that wire slot.
    public DecisionAgentChoice? SelectedAgent
    {
        get => selected.FirstOrDefault();
        set
        {
            if (SelectedAgent == value) return;
            selected.Clear();
            if (value is not null) selected.Add(value);
            SelectionChanged(value?.Label ?? agentInputText);
        }
    }

    public string AgentInputText
    {
        get => agentInputText;
        set
        {
            var next = value ?? string.Empty;
            if (agentInputText == next) return;
            selected.Clear();
            SelectionChanged(next);
        }
    }

    internal void SetSelected(DecisionAgentChoice agent, bool include)
    {
        if (!AllowMultiple || !owner.CanEdit) return;
        if (include)
        {
            if (selected.Any(a => a.AgentId == agent.AgentId) || !Options.Contains(agent)) return;
            selected.Add(agent);
        }
        else if (selected.RemoveAll(a => a.AgentId == agent.AgentId) == 0) return;
        SelectionChanged(SelectedAgent?.Label ?? string.Empty);
    }

    public bool IsUnavailable => selected.Any(agent => !agent.IsAvailable);
    public bool IsUnboundFreeText => selected.Count == 0 && !string.IsNullOrWhiteSpace(agentInputText);
    public bool ShowsRowHint => IsUnavailable || (owner.AllowFreeTextTarget && IsUnboundFreeText);
    public string RowHintText => IsUnavailable
        ? Loc.T(selected.Count > 1 ? "Decision.Multi.Unavailable" : "Decision.0165")
        : IsUnboundFreeText
            ? (owner.AllowFreeTextTarget ? Loc.T("Decision.0172") : Loc.T("Decision.0173"))
            : string.Empty;
    public string RemoveName => string.IsNullOrWhiteSpace(taskText) ? Loc.T("Decision.0077") : Loc.F("Decision.0078", taskText);

    private void SelectionChanged(string input)
    {
        var textChanged = agentInputText != input;
        agentInputText = input;
        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(SelectedAgents));
        OnPropertyChanged(nameof(Chips));
        OnPropertyChanged(nameof(MoreText));
        OnPropertyChanged(nameof(SelectionText));
        if (textChanged) OnPropertyChanged(nameof(AgentInputText));
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(IsUnboundFreeText));
        OnPropertyChanged(nameof(ShowsRowHint));
        OnPropertyChanged(nameof(RowHintText));
        owner.RowChanged();
    }
}
