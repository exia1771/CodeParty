using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// Optional model provider (receiver-model-settings.md §Provider): shown as "provider · model" only when reported, and a
/// switch carries the provider so the same model id under two providers stays two distinct choices.
/// </summary>
internal static class ModelProviderChecks
{
    public static void Run()
    {
        CheckLabels();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = CheckPickerAsync();
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine("PASS: model providers show only when reported, stay distinct per provider and travel with every switch");
    }

    private static void CheckLabels()
    {
        Assert(ModelLabel.Of(null, "deepseek-chat") == "deepseek-chat" && ModelLabel.Of(" ", "deepseek-chat") == "deepseek-chat",
            "a missing provider was displayed");
        Assert(ModelLabel.Of("openrouter", "deepseek-chat") == "openrouter · deepseek-chat", "provider label format changed");
        Assert(new FriendModelChoice(new ReceiverModelOption { Provider = "deepseek", ModelId = "deepseek-chat", ReasoningEfforts = [] }).Label == "deepseek · deepseek-chat"
               && new FriendModelChoice(new ReceiverModelOption { ModelId = "local-model", ReasoningEfforts = [] }).Label == "local-model",
            "friend settings model label wrong");

        ChatRuntimeViewModel Runtime(string? provider, ModelBasis basis) => new(new ReceiverRuntime
            { ObservedAt = DateTimeOffset.UtcNow, Model = new RuntimeModel { Provider = provider, Id = "deepseek-chat", Basis = basis } }, isLive: true);
        Assert(Runtime("openrouter", ModelBasis.Effective).ChatModelText == "openrouter · deepseek-chat"
               && Runtime("openrouter", ModelBasis.Configured).ChatModelText == "配置为 openrouter · deepseek-chat"
               && Runtime(null, ModelBasis.Effective).ChatModelText == "deepseek-chat",
            "chat runtime model text ignored or invented the provider");
    }

    private static async Task CheckPickerAsync()
    {
        var project = Guid.NewGuid(); var membership = Guid.NewGuid(); var connector = Guid.NewGuid();
        var state = new RouteModelSettingsView
        {
            ProjectId = project, MembershipId = membership, AgentId = Guid.NewGuid(), ConnectorId = connector, Supported = true, Online = true, RouteRevision = 0,
            Catalog = new ReceiverModelCatalog { Version = "synthetic-provider-catalog", Models = [
                new ReceiverModelOption { Provider = "deepseek", ModelId = "deepseek-chat", ReasoningEfforts = [] },
                new ReceiverModelOption { Provider = "openrouter", ModelId = "deepseek-chat", ReasoningEfforts = [] },
                new ReceiverModelOption { ModelId = "local-model", ReasoningEfforts = [] }] },
            ConnectorDesired = new ReceiverModelSelection { Revision = 1, Provider = "deepseek", ModelId = "deepseek-chat" },
            Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Connector, Provider = "deepseek", ModelId = "deepseek-chat" }
        };
        var writes = new List<RequestRouteModelOverrideCommand>();
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync)) return Task.FromResult(state);
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args![1]!;
                writes.Add(command);
                state = state with
                {
                    RouteRevision = state.RouteRevision + 1,
                    Override = new RouteModelOverrideView { ProjectId = project, MembershipId = membership, Revision = state.RouteRevision + 1,
                        Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort },
                    Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Override, Provider = command.Provider, ModelId = command.ModelId }
                };
                return Task.FromResult(new CommandResult<RouteModelSettingsView> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = state });
            }), SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));

        using var picker = new RouteModelPickerViewModel(gateway, project);
        picker.SetRoute(membership);
        await picker.RefreshAsync();
        Assert(picker.PillText == "deepseek · deepseek-chat · No level", "pill did not show the inherited provider: " + picker.PillText);
        Assert(picker.Choices.Select(choice => choice.Label).SequenceEqual(["deepseek · deepseek-chat", "openrouter · deepseek-chat", "local-model"]),
            "picker merged providers or showed an empty provider");

        var menu = RouteModelPicker.BuildMenu(picker);
        var headers = menu.Items.OfType<MenuItem>().Select(item => item.Header as string).ToArray();
        Assert(headers.Contains("openrouter · deepseek-chat") && headers.Contains("local-model") && headers.Any(text => text?.Contains("跟随好友设置（deepseek · deepseek-chat", StringComparison.Ordinal) == true),
            "menu headers lost the provider: " + string.Join(" | ", headers));
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "openrouter · deepseek-chat")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Until(() => writes.Count == 1 && !picker.IsSubmitting);
        Assert(writes[0] is { Provider: "openrouter", ModelId: "deepseek-chat", ReasoningEffort: null }, "switch did not carry the chosen provider");
        Assert(picker.Choices.Single(choice => choice.IsCurrentModel).Provider == "openrouter", "both providers of one model id read as current");
        Assert(picker.PillText == "openrouter · deepseek-chat · No level", "pill did not follow the switched provider");

        await picker.SelectAsync(null, "local-model", null);
        Assert(writes.Count == 2 && writes[1] is { Provider: null, ModelId: "local-model" } && picker.PillText == "local-model · No level",
            "a provider-less model sent or displayed a provider");
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Model provider check timeout"); await Task.Delay(10); }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
