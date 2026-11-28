using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

public enum TaskTone
{
    Active,
    Review,
    Blocked,
    Done,
    Cancelled
}

/// <summary>A task that lives in the conversation as a small expandable card.</summary>
public sealed class TaskCardViewModel : ChatItemViewModel
{
    private bool isExpanded;
    private MemberViewModel? owner;
    private string stateText;
    private TaskTone tone;
    private string nextStep;
    private string? goal;
    private IReadOnlyList<string> acceptance = [];
    private string? artifactText;
    private string? reviewText;
    private string? reportSummary;
    private IReadOnlyList<string> openItems = [];
    private string? approvalText;
    private IReadOnlyList<RunRecordViewModel> runRecords = [];
    private bool detailsRequested;
    private bool isLoadingDetails;
    private int detailsLoadId;
    private string? ownerName;

    public TaskCardViewModel(string title, MemberViewModel? owner, string stateText, TaskTone tone, string nextStep, DateTimeOffset createdAt)
    {
        Title = title;
        this.owner = owner;
        this.stateText = stateText;
        this.tone = tone;
        this.nextStep = nextStep;
        CreatedAt = createdAt;
        TimeText = createdAt.ToLocalTime().ToString("HH:mm");
        ToggleCommand = new RelayCommand(Toggle);
    }

    /// <summary>Service identity; null for demo cards.</summary>
    public Guid? TaskId { get; init; }

    public bool IsServiceTask => TaskId is not null;

    /// <summary>Last applied task version; unchanged versions are not re-applied.</summary>
    public int Version { get; set; }

    public string Title { get; }

    public DateTimeOffset CreatedAt { get; }

    public MemberViewModel? Owner => owner;

    /// <summary>Owner name from the service, used when the owner is not (or no longer) a listed member.</summary>
    public string? OwnerName
    {
        get => ownerName;
        init => ownerName = value;
    }

    /// <summary>Just the name beside the avatar; no role-like label (用户：不好看).</summary>
    public string OwnerText => Owner is not null ? Owner.Name
        : ownerName is not null ? ownerName
        : Loc.T("Chat.0488");

    public string StateText => stateText;

    public TaskTone Tone => tone;

    public string NextStep => nextStep;

    public string TimeText { get; }

    public string? Goal
    {
        get => goal;
        set { if (SetProperty(ref goal, value)) { OnPropertyChanged(nameof(GoalSummary)); OnPropertyChanged(nameof(DescriptionText)); } }
    }
    public string GoalSummary => OneLine(Goal ?? Loc.T("Chat.0489"));
    public string ResultSummary => OneLine(ReportSummary ?? ArtifactText ?? Loc.T("Chat.0490"));
    public string DescriptionText => string.Join("\n\n", new[] { Goal, Acceptance.Count > 0 ? Loc.T("Chat.0491") + string.Join("\n", Acceptance.Select(item => "- " + item)) : null }.Where(item => !string.IsNullOrWhiteSpace(item)));
    public string ResultText => string.Join("\n\n", new[] { ReportSummary, ArtifactText, OpenItems.Count > 0 ? Loc.T("Chat.0492") + string.Join("\n", OpenItems.Select(item => "- " + item)) : null }.Where(item => !string.IsNullOrWhiteSpace(item)));
    private static string OneLine(string text) => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public IReadOnlyList<string> Acceptance
    {
        get => acceptance;
        set => SetProperty(ref acceptance, value);
    }

    public string? ArtifactText
    {
        get => artifactText;
        set { if (SetProperty(ref artifactText, value)) { OnPropertyChanged(nameof(ResultSummary)); OnPropertyChanged(nameof(ResultText)); } }
    }

    public string? ReviewText
    {
        get => reviewText;
        set => SetProperty(ref reviewText, value);
    }

    /// <summary>The executor's report on the current result; null before any result.</summary>
    public string? ReportSummary
    {
        get => reportSummary;
        set
        {
            if (SetProperty(ref reportSummary, value))
            {
                OnPropertyChanged(nameof(HasReport));
                { OnPropertyChanged(nameof(ResultSummary)); OnPropertyChanged(nameof(ResultText)); }
            }
        }
    }

    public bool HasReport => ReportSummary is not null;

    /// <summary>What the executor said is not done yet.</summary>
    public IReadOnlyList<string> OpenItems
    {
        get => openItems;
        set
        {
            if (SetProperty(ref openItems, value))
            {
                OnPropertyChanged(nameof(HasOpenItems));
            }
        }
    }

    public bool HasOpenItems => OpenItems.Count > 0;

    /// <summary>Latest execution go-ahead, for groups that ask for one; null otherwise.</summary>
    public string? ApprovalText
    {
        get => approvalText;
        set => SetProperty(ref approvalText, value);
    }

    /// <summary>Every attempt at this legacy task, newest first, with its final (or latest) report.</summary>
    public IReadOnlyList<RunRecordViewModel> RunRecords
    {
        get => runRecords;
        set
        {
            if (SetProperty(ref runRecords, value))
            {
                OnPropertyChanged(nameof(HasRunRecords));
            }
        }
    }

    public bool HasRunRecords => RunRecords.Count > 0;

    public bool IsLoadingDetails
    {
        get => isLoadingDetails;
        set
        {
            if (SetProperty(ref isLoadingDetails, value) && !value)
            {
                // Acceptance / open items arrive with the details; the full texts depend on them.
                OnPropertyChanged(nameof(DescriptionText));
                OnPropertyChanged(nameof(ResultText));
            }
        }
    }

    /// <summary>
    /// Fetches description, acceptance, artifact and review on first expand (real tasks only) and
    /// returns how to apply them; results of a superseded load are dropped.
    /// </summary>
    public Func<TaskCardViewModel, Task<Action>>? DetailsLoader { get; init; }

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ToggleText));
                OnPropertyChanged(nameof(AccessibleText));
            }
        }
    }

    public string ToggleText => IsExpanded ? Loc.T("Chat.0324") : Loc.T("Chat.0493");

    public ICommand ToggleCommand { get; }

    /// <summary>Spoken form: a bare name would be read without saying what it means.</summary>
    private string OwnerSpoken => Owner is null && ownerName is null ? OwnerText : Loc.F("Chat.0494", OwnerText);

    public override string AccessibleText => Loc.F("Chat.0495", Title, StateText, OwnerSpoken, (IsExpanded ? Loc.T("Settings.0100") : Loc.T("Settings.0101")), NextStep);

    /// <summary>Applies the latest state from the service without rebuilding the card.</summary>
    public void Update(MemberViewModel? newOwner, string? newOwnerName, string newStateText, TaskTone newTone, string newNextStep)
    {
        owner = newOwner;
        ownerName = newOwnerName;
        stateText = newStateText;
        tone = newTone;
        nextStep = newNextStep;
        detailsRequested = false;
        OnPropertyChanged(string.Empty);
        if (IsExpanded)
        {
            _ = LoadDetailsAsync();
        }
    }

    /// <summary>
    /// Something shown in the details changed without a new task version (a review verdict, an
    /// execution go-ahead): re-read them now if expanded, otherwise on the next expand.
    /// </summary>
    public void RefreshDetails()
    {
        detailsRequested = false;
        if (IsExpanded)
        {
            _ = LoadDetailsAsync();
        }
    }

    private void Toggle()
    {
        IsExpanded = !IsExpanded;
        if (IsExpanded)
        {
            _ = LoadDetailsAsync();
        }
    }

    private async Task LoadDetailsAsync()
    {
        if (detailsRequested || DetailsLoader is null)
        {
            return;
        }

        detailsRequested = true;
        IsLoadingDetails = true;
        var loadId = ++detailsLoadId;
        try
        {
            var apply = await DetailsLoader(this);
            if (loadId == detailsLoadId)
            {
                apply();
            }
        }
        catch (Exception)
        {
            // The card keeps its summary; expanding again retries.
            detailsRequested = false;
        }
        finally
        {
            IsLoadingDetails = false;
        }
    }
}
