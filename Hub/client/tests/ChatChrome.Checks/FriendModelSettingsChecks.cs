using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class FriendModelSettingsChecks
{
    public static void Run(string? screenshots)
    {
        CheckSelectors(screenshots);
        CheckApplyDisablesImmediately();
        CheckRealReceiptsAndStaleReads();
        CheckConnectorAndFriendFences();
        CheckRetryAndOffline();
        CheckDefaultConnectorAndNativeDefaultLoaded();
        Console.WriteLine("PASS: friend model selectors, explicit connector identity, receipt states, deferred application and late-result fences");
    }

    private static void CheckSelectors(string? screenshots)
    {
        using var f = new Fixture(twoConnectors: true);
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        Assert(f.Model.SelectedConnector is null && f.Reads == 0 && !f.Model.CanApply,
            "multiple connectors were implicitly selected or queried");
        f.Model.SelectedConnector = f.Model.Connectors[0];
        Until(() => f.Model.Models.Count == 3 && !f.Model.IsLoading);
        Assert(f.Requests.Count == 0 && !f.Model.CanApply, "loading issued a model command or silently selected a model");
        var panel = new FriendModelSettingsPanel { DataContext = f.Model };
        var window = new Window { Content = panel, Width = 490, Height = 650, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic friend model settings check" };
        window.Show();
        try
        {
            Drain();
            var model = (ComboBox)panel.FindName("ModelPicker");
            var effort = (ComboBox)panel.FindName("EffortPicker");
            Assert(new ComboBoxAutomationPeer(model).GetName() == "好友模型" && model.Focusable,
                "model selector lost its accessible name or keyboard navigation");
            Assert(new ComboBoxAutomationPeer(effort).GetName() == "好友思考级别", "effort selector lost its accessible name");
            model.SelectedIndex = 0;
            Drain();
            Assert(f.Model.SelectedModel?.ModelId == "synthetic-a" && f.Model.Efforts.Select(item => item.Value).SequenceEqual(["", "low"]),
                "native model selection did not update its allowed effort list");
            Assert(f.Model.SelectedEffort?.Value == "" && f.Model.SelectedEffort.DisplayName == "提供方默认", "empty effort lost its native default meaning");
            model.SelectedIndex = 1;
            Drain();
            Assert(f.Model.Efforts.Select(item => item.Value).SequenceEqual(["high", "max"]) && f.Model.SelectedEffort?.Value == "high",
                "changing model retained an effort outside the new model's allowed list");
            model.SelectedIndex = 2;
            Drain();
            Assert(f.Model.SelectedEffort is null && f.Model.HasNoAdjustableEffort && !effort.IsVisible && f.Model.CanApply,
                "model with no adjustable effort did not produce null or kept the effort picker visible");
            model.SelectedIndex = 1;
            Drain();
            if (screenshots is not null)
            {
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(panel);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(screenshots, "friend-model-settings.png"));
                encoder.Save(stream);
            }
        }
        finally { window.Close(); }
        Assert(f.Requests.Count == 0, "editing selectors submitted before pressing apply");
    }

    private static void CheckApplyDisablesImmediately()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-b", "high");
        var panel = new FriendModelSettingsPanel { DataContext = f.Model };
        var window = new Window { Content = panel, Width = 490, Height = 650, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic model submission check" };
        window.Show();
        try
        {
            Drain();
            var button = (Button)panel.FindName("ApplyModelButton");
            Assert(button.IsEnabled, "a valid new model choice was disabled");
            f.BlockSubmit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var submit = f.Model.ApplyAsync();
            Assert(f.Model.IsSubmitting && !f.Model.CanApply, "submission did not synchronously close the duplicate-submit gate");
            Drain();
            Assert(!button.IsEnabled, "the actual apply button stayed enabled during submission");
            Wait(f.Model.ApplyAsync());
            Until(() => f.Requests.Count == 1);
            f.View = f.View with { Revision = 1, Desired = new ReceiverModelSelection
                { Revision = 1, ModelId = "synthetic-b", ReasoningEffort = "high" }, Receipt = null };
            f.BlockSubmit.SetResult(Result(f.View));
            Wait(submit);
            Drain();
            Assert(!f.Model.IsSubmitting && !button.IsEnabled, "request acceptance re-enabled a duplicate pending choice");
            Wait(f.Model.ApplyAsync());
            Assert(f.Requests.Count == 1, "the pending selection was submitted twice");
            f.View = f.View with { Receipt = Receipt(f.View, "deferred", 0, 1) };
            Wait(f.Model.RefreshAsync());
            Assert(!f.Model.CanApply, "a deferred selection was offered for duplicate submission");
            f.View = f.View with { Receipt = Receipt(f.View, "applied", 1, 0) };
            Wait(f.Model.RefreshAsync());
            Assert(!f.Model.CanApply, "an already applied selection was offered for duplicate submission");
            Select(f, "synthetic-a", "low");
            Assert(f.Model.CanApply, "a different valid choice could not replace the current selection");
            Select(f, "synthetic-b", "high");
            f.View = f.View with { Receipt = Receipt(f.View, "failed", 0, 1) with { ErrorCode = "native_rejected" } };
            Wait(f.Model.RefreshAsync());
            Assert(f.Model.CanApply, "a failed selection could not be retried");
        }
        finally { f.BlockSubmit?.TrySetResult(Result(f.View)); window.Close(); }
    }

    private static void CheckRealReceiptsAndStaleReads()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-b", "max");
        var blocked = new TaskCompletionSource<ReceiverModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.NextRead = blocked;
        var oldRead = f.Model.RefreshAsync();
        Until(() => f.PendingReadStarted);
        Wait(f.Model.ApplyAsync());
        Assert(f.Requests.Single().Command.ModelId == "synthetic-b" && f.Requests[0].Command.ReasoningEffort == "max", "wrong selection submitted");
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "request acceptance was treated as native application");
        blocked.SetResult(f.View with { Revision = 0, Desired = null });
        Wait(oldRead);
        Assert(f.Model.RequestedText.Contains("synthetic-b", StringComparison.Ordinal), "a pre-submit read replaced the accepted revision");
        f.View = f.View with { Receipt = Receipt(f.View, "deferred", applied: 1, pending: 2) };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("回复结束后", StringComparison.Ordinal) && f.Model.Status.Contains("等待 2", StringComparison.Ordinal), "deferred receipt hid partial progress");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) with { Revision = 0 } };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "old receipt confirmed the current request");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) with { ModelId = "synthetic-a" } };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "mismatched model receipt was accepted");
        f.View = f.View with { Receipt = Receipt(f.View, "applied", applied: 3, pending: 0) };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("已确认", StringComparison.Ordinal), "matching complete native receipt was not shown");
        f.View = f.View with { ReceiverInstanceId = Guid.NewGuid(), Receipt = null };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.Status.Contains("已确认", StringComparison.Ordinal), "new instance inherited the previous instance's success");
        f.View = f.View with { Receipt = Receipt(f.View, "failed", applied: 1, pending: 2) with { ErrorCode = "native_rejected" } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Status.Contains("应用失败", StringComparison.Ordinal) && f.Model.Status.Contains("已应用 1", StringComparison.Ordinal), "failure was hidden or presented as rollback");
        f.View = f.View with { Catalog = new ReceiverModelCatalog { Version = "withdrawn", Models = [] },
            Receipt = Receipt(f.View, "failed", applied: 1, pending: 2) with { ErrorCode = "catalog_changed" } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Models.Count == 0 && !f.Model.CanApply
            && f.Model.Status.Contains("应用失败", StringComparison.Ordinal)
            && f.Model.Status.Contains("允许目录已更新", StringComparison.Ordinal)
            && f.Model.Status.Contains("已应用 1", StringComparison.Ordinal)
            && f.Model.Status.Contains("等待 2", StringComparison.Ordinal),
            "withdrawing the catalog hid its matching failed receipt or partial application counts");
    }

    private static void CheckConnectorAndFriendFences()
    {
        using var f = new Fixture(twoConnectors: true);
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        f.Model.SelectedConnector = f.Model.Connectors[0];
        Until(() => f.Model.Models.Count > 0);
        Select(f, "synthetic-a", "low");
        f.BlockSubmit = new TaskCompletionSource<CommandResult<ReceiverModelSettingsView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submit = f.Model.ApplyAsync();
        Until(() => f.Requests.Count == 1);
        f.Model.SelectedConnector = f.Model.Connectors[1];
        Until(() => f.Model.Models.Count > 0 && !f.Model.IsLoading);
        var second = f.Model.SelectedConnector!.ConnectorId;
        f.BlockSubmit.SetResult(Result(f.View with { Desired = new ReceiverModelSelection { Revision = 99, ModelId = "SYNTHETIC_OLD_CONNECTOR", ReasoningEffort = "low" }, Revision = 99 }));
        Wait(submit);
        Assert(f.Model.SelectedConnector.ConnectorId == second && !f.Model.RequestedText.Contains("SYNTHETIC_OLD_CONNECTOR", StringComparison.Ordinal),
            "late submit from the old connector entered the newly selected connector");
        f.NextRead = new TaskCompletionSource<ReceiverModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.PendingReadStarted = false;
        var oldQuery = f.Model.RefreshAsync();
        Until(() => f.PendingReadStarted);
        var delayed = f.LastBlockedRead!;
        f.Model.Close();
        Wait(f.Model.OpenAsync(f.OtherAgent, f.Team));
        Until(() => f.Model.Models.Count > 0);
        delayed.SetResult(f.View with { Desired = new ReceiverModelSelection { Revision = 100, ModelId = "SYNTHETIC_OLD_FRIEND" }, Revision = 100 });
        Wait(oldQuery);
        Assert(f.Model.SelectedConnector?.Connector.AgentId == f.OtherAgent && !f.Model.RequestedText.Contains("SYNTHETIC_OLD_FRIEND", StringComparison.Ordinal),
            "old friend's query entered the newly opened friend");
    }

    private static void CheckRetryAndOffline()
    {
        using var f = new Fixture();
        Open(f);
        Select(f, "synthetic-no-effort", null);
        f.FailSubmit = true;
        Wait(f.Model.ApplyAsync());
        Assert(f.Model.Error is not null && !f.Model.CanApply, "failed transport falsely confirmed submission or left stale online state writable");
        Wait(f.Model.RefreshAsync());
        Wait(f.Model.ApplyAsync());
        Assert(f.Requests.Count == 2 && f.Requests[0].Key == f.Requests[1].Key && f.Requests[1].Command.ReasoningEffort is null,
            "retry duplicated a request key or no-effort model did not submit null");
        f.View = f.View with { Online = false };
        Wait(f.Model.RefreshAsync());
        Assert(!f.Model.CanApply && f.Model.Status.Contains("离线", StringComparison.Ordinal), "offline receiver remained writable");
        f.View = f.View with { Online = true, Catalog = new ReceiverModelCatalog { Version = "changed", Models = [] } };
        Wait(f.Model.RefreshAsync());
        Assert(f.Model.Models.Count == 0 && f.Model.SelectedModel is null && !f.Model.CanApply, "removed model stayed selectable after catalog refresh");
    }

    private static void CheckDefaultConnectorAndNativeDefaultLoaded()
    {
        var team = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var c1 = new ConnectorView { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http", HarnessName = "Codex", DisplayName = "备选端", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        var c2 = new ConnectorView { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http", HarnessName = "Claude", DisplayName = "主力工作机", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        var catalog1 = new ReceiverModelCatalog
        {
            Version = "c1-v1",
            NativeDefault = new ReceiverNativeModelDefault { ModelId = "claude-sonnet", ReasoningEffort = "default" },
            Models =
            [
                new() { Provider = "anthropic", ModelId = "claude-sonnet", ReasoningEfforts = ["", "low", "high"] },
                new() { Provider = "anthropic", ModelId = "claude-opus", ReasoningEfforts = ["high"] }
            ]
        };
        var catalog2NoNative = new ReceiverModelCatalog
        {
            Version = "c2-v1",
            NativeDefault = null,
            Models =
            [
                new() { Provider = "openai", ModelId = "gpt-5", ReasoningEfforts = ["low", "medium", "high"] },
                new() { Provider = "openai", ModelId = "gpt-5-mini", ReasoningEfforts = [] }
            ]
        };
        var catalog2WithNative = catalog2NoNative with
        {
            NativeDefault = new ReceiverNativeModelDefault { Provider = "openai", ModelId = "gpt-5", ReasoningEffort = "medium" }
        };
        var c2ReturnsNative = false;

        var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult { Connectors = [c1, c2] });
            if (method.Name == nameof(IAdminService.GetReceiverModelSettingsAsync))
            {
                var id = (Guid)args![0]!;
                return Task.FromResult(id == c1.ConnectorId
                    ? new ReceiverModelSettingsView { ConnectorId = c1.ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true, Catalog = catalog1 }
                    : new ReceiverModelSettingsView { ConnectorId = c2.ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true, Catalog = c2ReturnsNative ? catalog2WithNative : catalog2NoNative });
            }
            throw new NotSupportedException(method.Name);
        });
        var gateway = new ServiceGateway(
            ModelSettingsServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ModelSettingsServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            admin,
            ModelSettingsServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)));
        var model = new FriendModelSettingsViewModel(gateway);
        var originalChoice = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            Wait(model.OpenAsync(agent, team, c2.ConnectorId));
            Until(() => model.SelectedConnector?.ConnectorId == c2.ConnectorId && !model.IsLoading && model.Models.Count == 2);
            Assert(model.Connectors[0].ConnectorId == c2.ConnectorId && model.Connectors[0].IsDefault
                && model.Connectors[0].DisplayName.Contains("默认", StringComparison.Ordinal),
                "default connector was not prioritized/labeled in FriendModelSettings");
            Assert(model.SelectedModel is null, "missing NativeDefault should keep model unselected until reported");

            // Same Catalog.Version later arrives with NativeDefault -> populates model & effort immediately.
            c2ReturnsNative = true;
            Wait(model.RefreshAsync());
            Assert(model.SelectedModel?.ModelId == "gpt-5" && model.SelectedEffort?.Value == "medium"
                && model.RequestedText.Contains("openai · gpt-5", StringComparison.Ordinal)
                && model.RequestedText.Contains("medium", StringComparison.Ordinal),
                $"same-version NativeDefault update was not loaded (model={model.SelectedModel?.ModelId}, effort={model.SelectedEffort?.Value}, requested={model.RequestedText})");

            // Switching default connector immediately switches SelectedConnector and matches null-provider + "default" effort.
            model.SetDefaultConnectorId(c1.ConnectorId, selectIfPresent: true);
            Until(() => model.SelectedConnector?.ConnectorId == c1.ConnectorId && !model.IsLoading && model.Models.Count == 2);
            Assert(model.SelectedModel?.ModelId == "claude-sonnet" && model.SelectedModel.Provider == "anthropic"
                && model.SelectedEffort?.Value == "",
                $"switching default connector failed null-provider unique match or default effort normalization (model={model.SelectedModel?.ModelId}, effort='{model.SelectedEffort?.Value}')");

            var panel = new FriendModelSettingsPanel { DataContext = model };
            var window = new Window { Content = panel, Width = 360, Height = 560, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                Drain();
                var modelCombo = (ComboBox)panel.FindName("ModelPicker");
                var effortCombo = (ComboBox)panel.FindName("EffortPicker");
                Assert(modelCombo.SelectedItem is FriendModelChoice { ModelId: "claude-sonnet" }
                    && effortCombo.SelectedItem is FriendEffortChoice { Value: "" },
                    "FriendModelSettingsPanel ComboBoxes did not bind default receiver's loaded model and effort");

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(model.Connectors.First(c => c.ConnectorId == c1.ConnectorId).DisplayName.Contains("(Default)", StringComparison.Ordinal)
                    && model.RequestedText.StartsWith("Receiver default:", StringComparison.Ordinal),
                    $"English localization broken for default connector / native default text: '{model.RequestedText}'");
            }
            finally { window.Close(); }
        }
        finally
        {
            model.Close();
            AppLocalization.Current.Apply(originalChoice);
        }
    }

    private static void Open(Fixture f)
    {
        Wait(f.Model.OpenAsync(f.Agent, f.Team));
        Until(() => f.Model.Models.Count == 3 && !f.Model.IsLoading);
    }

    private static void Select(Fixture f, string model, string? effort)
    {
        f.Model.SelectedModel = f.Model.Models.Single(item => item.ModelId == model);
        f.Model.SelectedEffort = f.Model.Efforts.FirstOrDefault(item => item.Value == effort);
    }

    private static ReceiverModelReceipt Receipt(ReceiverModelSettingsView view, string state, int applied, int pending) => new()
    { Revision = view.Revision, ModelId = view.Desired!.ModelId, ReasoningEffort = view.Desired.ReasoningEffort, State = state, AppliedRoutes = applied, PendingRoutes = pending };
    private static CommandResult<ReceiverModelSettingsView> Result(ReceiverModelSettingsView view) => new()
    { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = view };
    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Synthetic model settings check timed out.");
            Drain();
            Thread.Sleep(1);
        }
    }
    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Fixture : IDisposable
    {
        public Guid Team { get; } = Guid.NewGuid();
        public Guid Agent { get; } = Guid.NewGuid();
        public Guid OtherAgent { get; } = Guid.NewGuid();
        public FriendModelSettingsViewModel Model { get; }
        public ReceiverModelSettingsView View;
        public int Reads;
        public bool PendingReadStarted;
        public bool FailSubmit;
        public TaskCompletionSource<ReceiverModelSettingsView>? NextRead;
        public TaskCompletionSource<ReceiverModelSettingsView>? LastBlockedRead;
        public TaskCompletionSource<CommandResult<ReceiverModelSettingsView>>? BlockSubmit;
        public List<(RequestReceiverModelSettingsCommand Command, string Key)> Requests { get; } = [];

        public Fixture(bool twoConnectors = false)
        {
            var connectors = new List<ConnectorView> { Connector(Agent), Connector(OtherAgent) };
            if (twoConnectors) connectors.Insert(1, Connector(Agent));
            View = new ReceiverModelSettingsView { ConnectorId = connectors[0].ConnectorId, ReceiverInstanceId = Guid.NewGuid(), Online = true,
                Catalog = new ReceiverModelCatalog { Version = "synthetic-catalog", Models = [
                    new() { ModelId = "synthetic-a", ReasoningEfforts = ["", "low"] },
                    new() { ModelId = "synthetic-b", ReasoningEfforts = ["high", "max"] },
                    new() { ModelId = "synthetic-no-effort", ReasoningEfforts = [] }] } };
            var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync)) return Task.FromResult(new ConnectorsResult { Connectors = connectors });
                if (method.Name == nameof(IAdminService.GetReceiverModelSettingsAsync))
                {
                    Interlocked.Increment(ref Reads);
                    if (NextRead is { } read)
                    {
                        NextRead = null; LastBlockedRead = read; PendingReadStarted = true;
                        return read.Task;
                    }
                    return Task.FromResult(View with { ConnectorId = (Guid)args![0]! });
                }
                if (method.Name == nameof(IAdminService.RequestReceiverModelSettingsAsync))
                {
                    var command = (RequestReceiverModelSettingsCommand)args![1]!;
                    Requests.Add((command, ((CommandOptions)args[2]!).IdempotencyKey));
                    if (BlockSubmit is { } pending) return pending.Task;
                    if (FailSubmit) { FailSubmit = false; return Task.FromException<CommandResult<ReceiverModelSettingsView>>(new IOException("SYNTHETIC_FIXED_FAILURE")); }
                    View = View with { Revision = View.Revision + 1, Desired = new ReceiverModelSelection { Revision = View.Revision + 1,
                        ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort }, Receipt = null };
                    return Task.FromResult(Result(View with { ConnectorId = (Guid)args[0]! }));
                }
                throw new NotSupportedException(method.Name);
            });
            Model = new FriendModelSettingsViewModel(new ServiceGateway(
                ModelSettingsServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
                ModelSettingsServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
                ModelSettingsServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name))));
        }
        private static ConnectorView Connector(Guid agent) => new() { ConnectorId = Guid.NewGuid(), AgentId = agent, EntryType = "http",
            HarnessName = "Synthetic", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 };
        public void Dispose() => Model.Close();
    }
}

public class ModelSettingsServiceProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, ModelSettingsServiceProxy>();
        ((ModelSettingsServiceProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
