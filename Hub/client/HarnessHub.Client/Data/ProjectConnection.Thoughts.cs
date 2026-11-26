using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Data;

public sealed partial class ProjectConnection
{
    /// <summary>Clearing historical message thoughts releases any legacy view models still on screen.</summary>
    public void ForgetThoughts(Guid agentId)
    {
        var timeline = group.Items.OfType<MessageItemViewModel>();
        var replies = group.InlineThreads.SelectMany(thread => thread.Replies.OfType<MessageItemViewModel>().Append(thread.Root));
        foreach (var message in timeline.Concat(replies).Where(message => message.Author?.AgentId == agentId))
        {
            message.Thought = null;
        }
    }
}
