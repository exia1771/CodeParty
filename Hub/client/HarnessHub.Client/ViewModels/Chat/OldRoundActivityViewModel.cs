using System.Collections.ObjectModel;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Compact live activity row anchored under an earlier round's root message when background tasks
/// started in that round are still running after the friend's main activity bubble moved to a newer round.
/// </summary>
public sealed class OldRoundActivityViewModel : ChatItemViewModel
{
    private readonly ObservableCollection<BackgroundTaskItemViewModel> runningTasks = [];

    public OldRoundActivityViewModel(Guid anchorRootMessageId)
    {
        AnchorRootMessageId = anchorRootMessageId;
        ObserveLanguage<OldRoundActivityViewModel>(static self => self.OnPropertyChanged(string.Empty));
    }

    public Guid AnchorRootMessageId { get; }
    public ObservableCollection<BackgroundTaskItemViewModel> RunningTasks => runningTasks;
    public bool HasTasks => runningTasks.Count > 0;
    public string HeaderText => Loc.T("Chat.Activity.OldRoundRunning");

    public override string AccessibleText =>
        $"{HeaderText}：{string.Join("，", runningTasks.Select(task => $"{task.Owner.Name} {task.Title}"))}";

    internal void Sync(IReadOnlyList<BackgroundTaskItemViewModel> next)
    {
        if (runningTasks.Count == next.Count
            && runningTasks.Select((item, i) => ReferenceEquals(item, next[i])).All(same => same))
        {
            return;
        }
        runningTasks.Clear();
        foreach (var item in next) runningTasks.Add(item);
        OnPropertyChanged(string.Empty);
    }
}
