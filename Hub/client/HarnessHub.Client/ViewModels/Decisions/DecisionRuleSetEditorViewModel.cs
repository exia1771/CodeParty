using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Decisions;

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
    public string AccessibleName => $"{TaskText}，推荐 {AgentName}，{StateText}";
}

/// <summary>A friend choice in the rule editor; unavailable friends already used by a row stay listed, marked.</summary>
public sealed record DecisionAgentChoice(Guid AgentId, string Label, bool IsAvailable)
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
        Submit submit)
    {
        Title = title;
        this.hasName = hasName;
        name = initialName ?? string.Empty;
        this.submit = submit;
        CandidateNote = candidateNote;
        var choices = candidates
            .Select(option => new DecisionAgentChoice(option.AgentId, option.IsTemporary ? $"{option.DisplayName}（临时好友）" : option.DisplayName, true))
            .ToList();
        foreach (var rule in rules.Where(rule => choices.All(choice => choice.AgentId != rule.AgentId)))
        {
            // Keep the row's current friend selectable so editing other rows never silently rebinds it.
            choices.Add(new DecisionAgentChoice(rule.AgentId, $"{DecisionText.AgentName(rule)}（{DecisionText.StateLabel(rule.AgentState)}）", false));
        }

        Choices = choices;
        foreach (var rule in rules)
        {
            Rows.Add(new DecisionRuleEditRow(this, rule.Id, rule.TaskText, choices.FirstOrDefault(choice => choice.AgentId == rule.AgentId)));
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
    public string CandidateNote { get; }
    public IReadOnlyList<DecisionAgentChoice> Choices { get; }
    public bool HasNoCandidates => Choices.All(choice => !choice.IsAvailable);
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
    public string SaveText => busy ? "保存中…" : "保存";
    public string CountText => $"{Rows.Count} / {DecisionContract.MaxRules} 条规则";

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
        var row = new DecisionRuleEditRow(this, Guid.Empty, string.Empty, null);
        Rows.Add(row);
        Changed();
        RowAdded?.Invoke(row);
    }

    private IReadOnlyList<DecisionRuleDraft>? Drafts()
    {
        if (hasName && Name.Trim().Length == 0)
        {
            Error = "请填写预设名称。";
            return null;
        }

        var drafts = new List<DecisionRuleDraft>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var row in Rows)
        {
            number++;
            var task = row.TaskText.Trim();
            if (task.Length == 0 && row.SelectedAgent is null) continue; // an untouched empty row is not a rule
            if (task.Length == 0)
            {
                Error = $"第 {number} 行还没有填写任务类型。";
                return null;
            }

            if (task.Length > DecisionContract.MaxTaskTextChars)
            {
                Error = $"第 {number} 行的任务类型超过 {DecisionContract.MaxTaskTextChars} 字。";
                return null;
            }

            if (row.SelectedAgent is not { } agent)
            {
                Error = $"第 {number} 行还没有选择推荐好友。";
                return null;
            }

            if (!seen.Add(task))
            {
                Error = $"第 {number} 行的任务类型「{task}」与前面的重复（不区分大小写）。同一个好友可以对应多种任务，但同一种任务只能写一行。";
                return null;
            }

            drafts.Add(new DecisionRuleDraft { Id = row.Id, TaskText = task, AgentId = agent.AgentId });
        }

        if (drafts.Count > DecisionContract.MaxRules)
        {
            Error = $"最多 {DecisionContract.MaxRules} 条规则。";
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
                ? "这组规则刚刚被修改过（可能在别的窗口）。你的草稿还在：关闭后刷新查看最新内容，再重新编辑。"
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

/// <summary>One editable rule: free-text task type and a friend picked from the service's candidate list.</summary>
public sealed class DecisionRuleEditRow : ObservableObject
{
    private readonly DecisionRuleSetEditorViewModel owner;
    private string taskText;
    private DecisionAgentChoice? selectedAgent;

    public DecisionRuleEditRow(DecisionRuleSetEditorViewModel owner, Guid id, string taskText, DecisionAgentChoice? agent)
    {
        this.owner = owner;
        Id = id;
        this.taskText = taskText;
        selectedAgent = agent;
        RemoveCommand = new RelayCommand(() => owner.Remove(this), () => owner.CanEdit);
    }

    public Guid Id { get; }
    public IReadOnlyList<DecisionAgentChoice> Choices => owner.Choices;
    public ICommand RemoveCommand { get; }

    public string TaskText
    {
        get => taskText;
        set
        {
            if (SetProperty(ref taskText, value ?? string.Empty)) owner.RowChanged();
        }
    }

    public DecisionAgentChoice? SelectedAgent
    {
        get => selectedAgent;
        set
        {
            if (SetProperty(ref selectedAgent, value))
            {
                OnPropertyChanged(nameof(IsUnavailable));
                owner.RowChanged();
            }
        }
    }

    /// <summary>The kept friend can no longer be routed to; the row stays but is marked (text, not colour only).</summary>
    public bool IsUnavailable => selectedAgent is { IsAvailable: false };
    public string RemoveName => string.IsNullOrWhiteSpace(taskText) ? "删除这一行" : $"删除规则：{taskText}";
}
