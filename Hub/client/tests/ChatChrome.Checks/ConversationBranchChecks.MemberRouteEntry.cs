using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    /// <summary>
    /// Entry-level review for the member hover card route configuration (2026-12-18): one snapshot is enough to show
    /// the inherited model / effort before any turn, and an isolated model configuration event updates the card
    /// without waiting for a receiver runtime report.
    /// </summary>
    internal static void RunMemberRouteEntryReview(bool verifyModelEvent)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        const string friendName = "小岚";
        var membership = hub.Membership(friendName);
        hub.SetRouteModelCatalog(membership, new ReceiverModelCatalog
        {
            Version = "synthetic-native-default",
            Models = [],
            NativeDefault = new ReceiverNativeModelDefault { ModelId = "synthetic-inherited", ReasoningEffort = "high" }
        });

        var snapshotReads = 0;
        var queries = SearchChecksProxy.Make<IQueryService>((method, args) =>
        {
            if (method.Name == nameof(IQueryService.GetSnapshotAsync)) Interlocked.Increment(ref snapshotReads);
            return method.Invoke(hub.Queries, args)!;
        });
        var gateway = new ServiceGateway(queries, hub.Commands, hub.Admin, hub.Events);
        var group = new GroupViewModel("Synthetic model card entry", "", [], [], new ProjectMessageChannel(gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Assert(group.Members.Count == 0, "fixture prefilled the members before the first snapshot");
        Pump(connection.StartAsync());
        var member = group.Members.Single(item => item.Name == friendName);
        WaitFor(() => member.RuntimeCard.ModelText.Contains("synthetic-inherited", StringComparison.Ordinal),
            "configured model to appear on the first real conversation load");
        Assert(!member.HasChatRuntime, "fixture produced an unexpected runtime report");
        Assert(member.RuntimeCard.ReasoningBadgeText.Contains("high", StringComparison.Ordinal), "native default effort missing");
        Assert(Volatile.Read(ref snapshotReads) == 1, $"expected one initial snapshot, got {snapshotReads}");
        Console.WriteLine("PASS: ProjectConnection opens with one snapshot and displays the native default model and effort before any turn");

        if (!verifyModelEvent) return;
        hub.SetRouteModelCatalog(membership, new ReceiverModelCatalog
        {
            Version = "synthetic-updated-config",
            Models = [new ReceiverModelOption { ModelId = "synthetic-configured", ReasoningEfforts = ["medium"] }]
        }, initialEffort: "medium");
        Assert(!member.RuntimeCard.ModelText.Contains("synthetic-configured", StringComparison.Ordinal), "fixture bypassed the model event");
        hub.EmitModelUpdate(hub.Active, requested: true);
        WaitFor(() => member.RuntimeCard.ModelText.Contains("synthetic-configured", StringComparison.Ordinal),
            "configured model to update after an isolated model override event", milliseconds: 5000);
        Assert(member.RuntimeCard.ReasoningBadgeText.Contains("medium", StringComparison.Ordinal), "updated configured effort missing");
        Console.WriteLine("PASS: a model-settings event updates the first-turn card before a receiver runtime report");
    }
}
