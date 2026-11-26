using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class MemberModelMenuChecks
{
    public static void Run(string? screenshots = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = CheckAsync(screenshots);
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine("PASS: member model menu shares route choices, loads while open, fences group/member/private identities, preserves receipts and blocks stale/disposed choices");
    }

    private static async Task CheckAsync(string? screenshots)
    {
        var groupId = Guid.NewGuid(); var directId = Guid.NewGuid();
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var directMember = Guid.NewGuid(); var connector = Guid.NewGuid();
        var states = new Dictionary<(Guid Project, Guid Member), RouteModelSettingsView>();
        foreach (var route in new[] { (groupId, first), (groupId, second), (directId, directMember) })
            states[route] = new RouteModelSettingsView { ProjectId = route.Item1, MembershipId = route.Item2,
                AgentId = Guid.NewGuid(), ConnectorId = connector, Supported = true, Online = true, RouteRevision = 0,
                Catalog = new ReceiverModelCatalog { Version = "synthetic-catalog", Models = [
                    new ReceiverModelOption { ModelId = "synthetic-pro", ReasoningEfforts = ["low", "high"] },
                    new ReceiverModelOption { ModelId = "synthetic-mini", ReasoningEfforts = [] }] },
                Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault } };
        var writes = new List<(Guid Project, RequestRouteModelOverrideCommand Command)>();
        TaskCompletionSource<RouteModelSettingsView>? pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) => {
                var project = (Guid)args![0]!;
                if (method.Name == nameof(IAdminService.GetRouteModelSettingsAsync))
                {
                    var member = (Guid)args[1]!;
                    return project == groupId && member == first && pending is { } held ? held.Task
                        : Task.FromResult(states[(project, member)] with { BranchId = (Guid?)args[2] });
                }
                if (method.Name != nameof(IAdminService.RequestRouteModelOverrideAsync)) throw new NotSupportedException(method.Name);
                var command = (RequestRouteModelOverrideCommand)args[1]!;
                writes.Add((project, command));
                var state = states[(project, command.MembershipId)];
                var revision = state.RouteRevision + 1;
                state = state with { BranchId = command.BranchId, RouteRevision = revision, Receipt = null,
                    Override = command.ModelId is null ? null : new RouteModelOverrideView { ProjectId = project,
                        MembershipId = command.MembershipId, Revision = revision, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort },
                    Effective = new RouteModelEffectiveSelection { Source = command.ModelId is null ? RouteModelSources.NativeDefault : RouteModelSources.Override,
                        ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort } };
                states[(project, command.MembershipId)] = state;
                return Task.FromResult(new CommandResult<RouteModelSettingsView> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = state });
            }), SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        using var picker = new RouteModelPickerViewModel(gateway, groupId, routeMemberName: "合成好友甲");
        using var other = new RouteModelPickerViewModel(gateway, groupId, routeMemberName: "合成好友乙");
        using var direct = new RouteModelPickerViewModel(gateway, directId);
        picker.SetRoute(first); other.SetRoute(second); direct.SetRoute(directMember);
        var target = new Button { Content = "合成头像" };
        var window = new Window { Content = target, Width = 360, Height = 180, ShowActivated = false, ShowInTaskbar = false };
        var menu = new ContextMenu { PlacementTarget = target };
        var entry = RouteModelPicker.AddMemberMenu(menu, picker);
        window.Show(); menu.IsOpen = true; entry.IsSubmenuOpen = true;
        try
        {
            Assert(AutomationProperties.GetName(entry).Contains("本群「合成好友甲」", StringComparison.Ordinal), "avatar menu scope missing");
            Assert(Text(entry).Any(text => text.Contains("不影响私聊", StringComparison.Ordinal)), "private-chat scope leaked into group menu");
            Assert(Text(entry).Any(text => text.Contains("本群当前分支", StringComparison.Ordinal)), "model menu did not describe its branch scope");
            var load = pending; pending = null; load.SetResult(states[(groupId, first)]);
            await Until(() => entry.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "synthetic-pro")));
            if (screenshots is not null)
            {
                var snapshotMenu = RouteModelPicker.BuildMenu(picker);
                snapshotMenu.PlacementTarget = target;
                snapshotMenu.IsOpen = true;
                await Task.Delay(100);
                snapshotMenu.UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(snapshotMenu);
                var width = snapshotMenu.ActualWidth; var height = snapshotMenu.ActualHeight;
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                    context.DrawRectangle(new VisualBrush(snapshotMenu), null, new Rect(0, 0, width, height));
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi.DpiScaleX), (int)Math.Ceiling(height * dpi.DpiScaleY),
                    96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(screenshots, "group-member-model-menu.png"));
                encoder.Save(file);
                snapshotMenu.IsOpen = false;
            }
            var high = entry.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-pro")).Items.OfType<MenuItem>().Single(item => Equals(item.Header, "思考级别：high"));
            high.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Until(() => writes.Count == 1 && !picker.IsSubmitting);
            Assert(writes[0].Project == groupId && writes[0].Command is { ModelId: "synthetic-pro", ReasoningEffort: "high", ExpectedRouteRevision: 0 }
                && writes[0].Command.MembershipId == first && writes[0].Command.ExpectedConnectorId == connector, "selection targeted another route");
            Assert(states[(groupId, second)].Override is null && states[(directId, directMember)].Override is null, "group selection changed another member/private chat");
            Assert(picker.StateText == "切换中…" && picker.Tone == "pending", "selection forged an applied receipt");
            states[(groupId, first)] = states[(groupId, first)] with { Online = false };
            await picker.RefreshAsync();
            Assert(!picker.CanPick && picker.CanClear, "offline route cannot clear its override");
            entry.Items.OfType<MenuItem>().Single(item => item.Header is string value && value.StartsWith("跟随好友设置", StringComparison.Ordinal)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Until(() => writes.Count == 2 && !picker.IsSubmitting);
            Assert(writes[1].Project == groupId && writes[1].Command.MembershipId == first && writes[1].Command.ModelId is null, "clear changed wrong route");
            // A menu opened for one membership must not send into a replacement route.
            picker.SetRoute(second); await picker.RefreshAsync();
            high.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(writes.Count == 2, "stale menu selected the newly bound member");
            var stale = RouteModelPicker.BuildMenu(other).Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-mini"));
            other.Dispose(); stale.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(writes.Count == 2 && !other.CanPick, "disposed member menu submitted a request");
            var branchA = Guid.NewGuid(); var branchB = Guid.NewGuid();
            picker.SetBranch(branchA); await picker.RefreshAsync();
            var branchChoice = RouteModelPicker.BuildMenu(picker).Items.OfType<MenuItem>().Single(item => Equals(item.Header, "synthetic-mini"));
            picker.SetBranch(branchB); await picker.RefreshAsync();
            branchChoice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert(writes.Count == 2, "stale branch menu selected the newly viewed branch");
            await picker.SelectAsync(null, "synthetic-mini", null);
            Assert(writes.Count == 3 && writes[2].Command.BranchId == branchB, "selection did not target the viewed branch");
        }
        finally { menu.IsOpen = false; window.Close(); }
    }

    private static IEnumerable<string> Text(ItemsControl menu) => menu.Items.OfType<MenuItem>().Select(item => item.Header is TextBlock block ? block.Text : item.Header?.ToString() ?? "");
    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Member model menu timeout"); await Task.Delay(10); }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
