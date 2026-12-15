using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;

internal static class ChatLinkSwitchChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = CheckAsync();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task CheckAsync()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "HarnessHub-LinkSwitch-" + Guid.NewGuid().ToString("N")));
        var file = Path.Combine(folder.FullName, "sample-source.cs");
        File.WriteAllText(file, "fixed synthetic source");
        try
        {
            foreach (var width in new[] { 420d, 760d })
            {
                var a = Group("固定链接会话");
                var b = Group("固定另一会话");
                var message = new MessageItemViewModel(null, $"请查看 {file} 后再继续。\n代码路径 `{file}` 仍保持代码字体。", DateTimeOffset.Now);
                a.Append(message);
                b.Append(new MessageItemViewModel(null, "另一会话的固定合成文字", DateTimeOffset.Now));
                var fixture = new ChatFixture(a);
                var view = new ChatView { DataContext = fixture };
                var window = new Window
                {
                    Content = view, Width = width, Height = 640, ShowActivated = false, ShowInTaskbar = false,
                    FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui")
                };
                window.Show();
                try
                {
                    var history = (ChatHistoryHost)view.FindName("MessageHistory");
                    await Until(() => !history.IsPreparing);
                    var body = Descendants<SelectableMessage>(history.ActiveList!).Single(control => control.Name == "BodyText");
                    var paragraph = (Paragraph)body.Document.Blocks.FirstBlock;
                    await Until(() => paragraph.Inlines.OfType<Hyperlink>().Count() == 2);
                    window.UpdateLayout();
                    var document = body.Document;
                    var before = Coordinates(paragraph);
                    var text = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
                    for (var repeat = 0; repeat < 3; repeat++)
                    {
                        fixture.SelectedGroup = b;
                        await Until(() => !history.IsPreparing);
                        fixture.SelectedGroup = a;
                        await Until(() => !history.IsPreparing);
                        await Task.Delay(50);
                        window.UpdateLayout();
                        var current = Descendants<SelectableMessage>(history.ActiveList!).Single(control => control.Name == "BodyText");
                        Assert(ReferenceEquals(current, body) && ReferenceEquals(current.Document, document), "link switch discarded its native document");
                        var after = Coordinates(paragraph);
                        Assert(after.Length == before.Length && new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text == text,
                            "switch changed the linked text");
                        var drift = before.Zip(after, (left, right) => Math.Max(Math.Abs(left.X - right.X), Math.Abs(left.Y - right.Y))).Max();
                        Assert(drift < 0.5, "cached chat switch moved link or suffix characters");
                    }
                    var links = paragraph.Inlines.OfType<Hyperlink>().ToArray();
                    Assert(Equals(((Run)links[0].Inlines.FirstInline).FontFamily, body.FontFamily), "ordinary link changed the body font");
                    Assert(Equals(((Run)links[1].Inlines.FirstInline).FontFamily, body.FontFamily), "literal outgoing path acquired Markdown code font");
                    Assert(text.Contains($"`{file}`", StringComparison.Ordinal), "literal outgoing path lost its backticks");
                    Console.WriteLine($"PASS: real ChatView link geometry, width={width:F0}, three cached returns, character_drift_px=0.00");
                }
                finally { window.Close(); }
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static Point[] Coordinates(Paragraph paragraph)
    {
        var result = new List<Point>();
        var cursor = paragraph.ContentStart;
        while (cursor.CompareTo(paragraph.ContentEnd) < 0)
        {
            if (cursor.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var count = cursor.GetTextRunLength(LogicalDirection.Forward);
                for (var index = 0; index < count; index++)
                    result.Add(cursor.GetPositionAtOffset(index)!.GetCharacterRect(LogicalDirection.Forward).TopLeft);
                cursor = cursor.GetPositionAtOffset(count)!;
            }
            else cursor = cursor.GetNextContextPosition(LogicalDirection.Forward)!;
        }
        return result.ToArray();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static GroupViewModel Group(string name) => new(name, "固定合成测试", [Colors.Teal, Colors.SteelBlue], [], new Channel());

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert(ready(), "link geometry fixture did not finish loading");
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
