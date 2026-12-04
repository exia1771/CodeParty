using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

internal static class MentionPickerRefreshChecks
{
    public static void Run()
    {
        var saved = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            CheckExpiredCatalogJoinsExistingLoad();
            CheckFailureDoesNotRefreshItself();
            CheckSynchronousAndColdCatalog();
            CheckSupersededCatalog();
            CheckClosedPickerIgnoresLateLoad();
            Console.WriteLine("PASS: expired extension picker coalescing, failed/null load, synchronous and cold results, generation fencing and closed picker");
        }
        finally { SynchronizationContext.SetSynchronizationContext(saved); }
    }

    private static void CheckExpiredCatalogJoinsExistingLoad()
    {
        using var f = new Fixture();
        var old = Item("合成旧扩展", 1);
        var fresh = Item("合成新扩展", 2, old.Id);
        f.Group.SetAvailableExtensions([old]);
        f.Clock.Advance();
        var completion = Pending();
        var calls = 0;
        f.Group.LoadAvailableExtensions = () => { calls++; return completion.Task; };

        // The original stack overflow occurs when an expired, previously loaded
        // directory joins an in-flight request that returned synchronously.
        var existingLoad = f.Group.EnsureExtensionsLoadedAsync(forceRefresh: true);
        f.Type("@合成");
        Assert(calls == 1, "the picker did not join the existing extension request");
        f.Type("@合成新");
        completion.SetResult([fresh]);
        WaitFor(() => existingLoad.IsCompleted && f.Items.Any(item => item.Extension?.Version == 2),
            "updated query after asynchronous extension load");
        Assert(calls == 1 && f.Items.All(item => item.Extension?.Version != 1)
            && !f.Group.NeedsExtensionsRefresh, "stale result or duplicate extension load");
    }

    private static void CheckFailureDoesNotRefreshItself()
    {
        foreach (var mode in new[] { "absent", "sync-throw", "completed-error", "async-error" })
        {
            using var f = new Fixture();
            var old = Item("合成旧扩展", 1);
            f.Group.SetAvailableExtensions([old]);
            f.Group.AddExtensionReference(old);
            f.Group.Draft = "合成未发送内容";
            f.Clock.Advance();
            var pending = Pending();
            var calls = 0;
            if (mode != "absent")
                f.Group.LoadAvailableExtensions = () =>
                {
                    calls++;
                    return mode switch
                    {
                        "sync-throw" => throw new InvalidOperationException("synthetic offline"),
                        "completed-error" => Task.FromException<IReadOnlyList<ExtensionReferenceViewModel>>(new InvalidOperationException("synthetic offline")),
                        _ => pending.Task
                    };
                };
            f.Type("@合成");
            Assert(f.Items.Any(item => item.Extension?.Id == old.Id), "failed read lost last-known directory");
            if (mode == "async-error") pending.SetException(new InvalidOperationException("synthetic offline"));
            PumpFor(100);
            var after = calls;
            PumpFor(250);
            Assert(calls == after && calls <= 5, "failure recursively refreshed or entered a retry loop: " + mode);
            Assert(f.Group.ExtensionReferences.Single().Id == old.Id
                && f.Group.Draft == "合成未发送内容" && string.IsNullOrWhiteSpace(f.Group.Composer.Notice),
                "temporary read failure destroyed draft/chip or marked it stale");
        }
    }

    private static void CheckSynchronousAndColdCatalog()
    {
        using (var f = new Fixture())
        {
            var item = Item("同步合成", 1);
            var calls = 0;
            f.Group.LoadAvailableExtensions = () => { calls++; return Task.FromResult<IReadOnlyList<ExtensionReferenceViewModel>>([item]); };
            f.Type("@同步");
            WaitFor(() => f.Items.Any(candidate => candidate.Extension?.Id == item.Id), "synchronous catalog completion");
            Assert(calls == 1 && f.Group.ExtensionsLoaded, "synchronous load reentered the picker");
        }
        using (var f = new Fixture())
        {
            var completion = Pending();
            var item = Item("冷启动合成", 1);
            f.Group.LoadAvailableExtensions = () => completion.Task;
            f.Type("@冷启动");
            Assert(!MentionPicker.GetIsOpen(f.Composer), "cold empty result rendered a popup");
            completion.SetResult([item]);
            WaitFor(() => MentionPicker.GetIsOpen(f.Composer) && f.Items.Any(candidate => candidate.Extension?.Id == item.Id),
                "cold no-friend match after loading");
        }
    }

    private static void CheckSupersededCatalog()
    {
        using var f = new Fixture();
        var old = Pending();
        var newer = Pending();
        var calls = 0;
        f.Group.LoadAvailableExtensions = () => ++calls == 1 ? old.Task : newer.Task;
        var olderLoad = f.Group.EnsureExtensionsLoadedAsync();
        var newerLoad = f.Group.EnsureExtensionsLoadedAsync(forceRefresh: true);
        var selected = Item("新代次", 2);
        newer.SetResult([selected]);
        WaitFor(() => newerLoad.IsCompleted && f.Group.AvailableExtensions.Any(item => item.Id == selected.Id), "force refreshed directory");
        old.SetResult([Item("旧代次", 1)]);
        WaitFor(() => olderLoad.IsCompleted, "older directory completion");
        Assert(f.Group.AvailableExtensions.Single().Id == selected.Id, "late old generation overwrote new catalog");

        var disabled = Pending();
        f.Group.LoadAvailableExtensions = () => disabled.Task;
        var pending = f.Group.EnsureExtensionsLoadedAsync(forceRefresh: true);
        f.Group.SupportsLocalExtensionMentions = false;
        f.Group.SupportsUnifiedExtensions = false;
        disabled.SetResult([Item("旧 Hub 不应显示", 3)]);
        WaitFor(() => pending.IsCompleted, "disabled catalog completion");
        Assert(f.Group.AvailableExtensions.Count == 0 && !f.Group.ExtensionsLoaded,
            "a late refresh populated an unsupported Hub");
    }

    private static void CheckClosedPickerIgnoresLateLoad()
    {
        using var f = new Fixture();
        var completion = Pending();
        f.Group.LoadAvailableExtensions = () => completion.Task;
        f.Type("@关闭");
        f.Window.Close();
        completion.SetResult([Item("关闭后晚到", 1)]);
        PumpFor(200);
        Assert(!MentionPicker.GetIsOpen(f.Composer), "late completion reopened the unloaded picker");
    }

    private static TaskCompletionSource<IReadOnlyList<ExtensionReferenceViewModel>> Pending() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ExtensionReferenceViewModel Item(string name, int version, Guid? id = null)
    {
        var identity = id ?? Guid.NewGuid();
        return new("mcp", identity, version, new string('a', 64), $"shared-mcp-{identity:N}-v{version}", name, "合成说明");
    }

    private sealed class Fixture : IDisposable
    {
        public TestClock Clock { get; } = new();
        public GroupViewModel Group { get; }
        public TextBox Composer { get; } = new();
        public Window Window { get; }

        public Fixture()
        {
            var friend = new MemberViewModel("普通好友", "", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", [])
                { AgentId = Guid.NewGuid() };
            Group = new GroupViewModel("合成检查", "", [Colors.Teal, Colors.SteelBlue], [friend], new Channel(), Clock)
                { SupportsUnifiedExtensions = true, SupportsLocalExtensionMentions = true };
            MentionPicker.SetBranchSource(Composer, Group);
            MentionPicker.SetMembers(Composer, Group.MentionMembers);
            Window = new Window { Content = Composer, Width = 560, Height = 360, ShowInTaskbar = false, ShowActivated = false };
            Window.Show();
            Drain();
        }

        public IReadOnlyList<MentionCandidate> Items
        {
            get
            {
                var property = (DependencyProperty)typeof(MentionPicker).GetField("StateProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                var state = Composer.GetValue(property)!;
                var list = (ListBox)state.GetType().GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(state)!;
                return list.ItemsSource?.Cast<MentionCandidate>().ToArray() ?? [];
            }
        }

        public void Type(string text)
        {
            Composer.SelectAll();
            Composer.SelectedText = text;
            Composer.Select(text.Length, 0);
            Drain();
        }

        public void Dispose()
        {
            if (Window.IsLoaded) Window.Close();
            Drain();
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now += TimeSpan.FromSeconds(20);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private static void WaitFor(Func<bool> condition, string label)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Assert(condition(), "timed out: " + label);
    }

    private static void PumpFor(int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(5); }
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
