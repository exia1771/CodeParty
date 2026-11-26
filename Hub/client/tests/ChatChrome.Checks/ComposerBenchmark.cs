using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Repeatable composer measurement (`--composer-perf`): 20k-character drafts with plain text,
/// 30 mentions or emoji, 200 edits and 200 caret moves each. It prints p50/p95 per key and the
/// longest rendered-frame gap; the P7 budget is p95 ≤ 16 ms and no gap above 50 ms.
/// Synthetic content only — never user data.
/// </summary>
internal static class ComposerBenchmark
{
    private const int Keys = 200;

    public static int Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var run = RunAsync();
        _ = run.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        return run.GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync()
    {
        var group = CreateGroup();
        var fixture = new ChatFixture(group);
        var view = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = view, Width = 1000, Height = 800, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic composer performance — no user data"
        };
        window.Show();
        var failures = 0;
        try
        {
            await Task.Delay(800);
            var composer = (TextBox?)view.FindName("Composer") ?? throw new InvalidOperationException("composer not found");
            composer.Focus();
            foreach (var (name, text) in Scenarios())
            {
                composer.Text = text;
                composer.CaretIndex = text.Length;
                await FlushAsync(composer, DispatcherPriority.Render);
                await FlushAsync(composer, DispatcherPriority.Loaded);
                await Task.Delay(300);
                // Warm up the first layout of the 20k document; only typing frames are measured.
                for (var index = 0; index < 5; index++)
                {
                    composer.SelectedText = "字";
                    composer.CaretIndex = composer.Text.Length;
                    await FlushAsync(composer, DispatcherPriority.Render);
                }

                var gaps = new List<double>();
                var last = Stopwatch.GetTimestamp();
                EventHandler render = (_, _) =>
                {
                    var now = Stopwatch.GetTimestamp();
                    gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
                    last = now;
                };
                CompositionTarget.Rendering += render;

                var keys = new List<double>(Keys);
                var worstKey = 0;
                for (var index = 0; index < Keys; index++)
                {
                    var watch = Stopwatch.StartNew();
                    composer.SelectedText = "字";
                    composer.CaretIndex = composer.Text.Length;
                    await FlushAsync(composer, DispatcherPriority.Render);
                    keys.Add(watch.Elapsed.TotalMilliseconds);
                    if (keys[^1] > keys[worstKey]) worstKey = index;
                }

                var carets = new List<double>(Keys);
                for (var index = 0; index < Keys; index++)
                {
                    var watch = Stopwatch.StartNew();
                    composer.CaretIndex = index * 97 % Math.Max(1, composer.Text.Length);
                    await FlushAsync(composer, DispatcherPriority.Render);
                    carets.Add(watch.Elapsed.TotalMilliseconds);
                }

                CompositionTarget.Rendering -= render;
                var keyP95 = Percentile(keys, 0.95);
                var caretP95 = Percentile(carets, 0.95);
                var longest = gaps.DefaultIfEmpty(0).Max();
                // Keep the hard frame budget separate from the percentile: an isolated stall
                // must remain a failed measurement even when p95 is otherwise healthy.
                var ok = keyP95 <= 16 && caretP95 <= 16 && longest <= 50
                    && keys.Max() <= 50 && carets.Max() <= 50;
                if (!ok) failures++;
                Console.WriteLine($"composer={name} chars={text.Length} keys={Keys} " +
                    $"key_p50={Percentile(keys, 0.50):F2} key_p95={keyP95:F2} key_max={keys.Max():F2} " +
                    $"caret_p95={caretP95:F2} caret_max={carets.Max():F2} worst_key={worstKey} longest_frame_gap_ms={longest:F2} frames={gaps.Count} {(ok ? "PASS" : "FAIL")}");
            }
        }
        finally
        {
            window.Close();
        }

        return failures == 0 ? 0 : 1;
    }

    private static IEnumerable<(string Name, string Text)> Scenarios()
    {
        const string sentence = "固定合成的输入压力测试，包含中文、数字 12345 和标点。";
        var plain = Build(sentence, 20_000);
        yield return ("plain", plain);

        var mention = "@固定测试好友 ";
        var mentions = BuildMentions(sentence, mention, 20_000, 30);
        yield return ("mentions", mentions);

        var emoji = BuildEmoji(sentence, 20_000, 200);
        yield return ("emoji", emoji);
    }

    private static string Build(string sentence, int length)
    {
        var builder = new System.Text.StringBuilder(length + sentence.Length);
        while (builder.Length < length) builder.Append(sentence);
        return builder.ToString(0, length);
    }

    private static string BuildMentions(string sentence, string mention, int length, int count)
    {
        var builder = new System.Text.StringBuilder(length + mention.Length * count);
        var every = length / count;
        var next = every;
        while (builder.Length < length)
        {
            if (builder.Length >= next)
            {
                builder.Append(mention);
                next += every;
            }
            else
            {
                builder.Append(sentence);
            }
        }

        return builder.ToString(0, Math.Min(builder.Length, length + mention.Length * count));
    }

    private static string BuildEmoji(string sentence, int length, int count)
    {
        var builder = new System.Text.StringBuilder(length + count * 2);
        var every = length / count;
        var next = every;
        while (builder.Length < length)
        {
            if (builder.Length >= next)
            {
                builder.Append("😀");
                next += every;
            }
            else
            {
                builder.Append(sentence);
            }
        }

        return builder.ToString(0, Math.Min(builder.Length, length + count * 2));
    }

    private static GroupViewModel CreateGroup()
    {
        var author = new MemberViewModel("固定测试好友", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("固定测试输入性能", "合成内容", [Colors.Teal, Colors.SteelBlue], [author], new Channel());
        group.Append(new MessageItemViewModel(null, "固定合成消息，仅用于让输入框挂载。", DateTimeOffset.Now));
        return group;
    }

    private static async Task FlushAsync(DispatcherObject target, DispatcherPriority priority) =>
        await target.Dispatcher.InvokeAsync(() => { }, priority);

    private static double Percentile(List<double> values, double percentile)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return 0;
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
