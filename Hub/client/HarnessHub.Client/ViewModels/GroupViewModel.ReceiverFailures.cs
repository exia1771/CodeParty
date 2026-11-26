using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    public ReceiverEventFailuresViewModel ReceiverFailures { get; } = new();
}
