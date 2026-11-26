using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

internal static class LinkGeometryChecks
{
    public static async Task RunAsync(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "几何测试", "folder with spaces"));
        File.WriteAllText(Path.Combine(directory.FullName, "lookup-handler.cs"), "fixed synthetic source");
        foreach (var width in new[] { 280d, 520d })
        {
            var message = new SelectableMessage();
            var container = new StackPanel { Children = { message } };
            var window = new Window
            {
                Content = container, Width = width + 24, Height = 420, ShowActivated = false, ShowInTaskbar = false,
                FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui")
            };
            window.Show();
            try
            {
                RichText.SetFolder(message, folder);
                RichText.SetText(message, "前文 before @\"几何测试/folder with spaces/lookup-handler.cs\" 后文 suffix 与可换行文字。\n`inline code` 仍保持代码样式。");
                message.InvalidateMeasure();
                window.UpdateLayout();
                var paragraph = (Paragraph)message.Document.Blocks.FirstBlock;
                Assert(!paragraph.Inlines.OfType<Hyperlink>().Any(), "fixture must capture the initial layout before file discovery");
                var before = Capture(paragraph);
                var beforeText = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
                var beforeSize = message.RenderSize;
                var until = DateTime.UtcNow.AddSeconds(5);
                while (!paragraph.Inlines.OfType<Hyperlink>().Any() && DateTime.UtcNow < until) await Task.Delay(10);
                Assert(paragraph.Inlines.OfType<Hyperlink>().Any(), "fixture file link was not discovered");
                window.UpdateLayout();
                var after = Capture(paragraph);
                var afterText = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
                Assert(before.Length == after.Length && beforeText == afterText, "link conversion changed the visible text");
                var drift = before.Zip(after, (a, b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y))).Max();
                Console.WriteLine($"Link geometry width={width:F0}: async_character_drift_px={drift:F2}, height_change_px={message.ActualHeight - beforeSize.Height:F2}");
                Assert(drift < 0.5 && Math.Abs(message.ActualHeight - beforeSize.Height) < 0.5,
                    "async link discovery moved characters or changed line wrapping");
                var link = paragraph.Inlines.OfType<Hyperlink>().Single();
                var linkRun = (Run)link.Inlines.FirstInline;
                Assert(Equals(linkRun.FontFamily, message.FontFamily) && linkRun.FontWeight == message.FontWeight,
                    "ordinary links changed the body's effective typeface or weight");

                // Cache detachment must not temporarily replace the original UI font with the
                // system font, nor change metrics when the same native document is attached again.
                var document = message.Document;
                container.Children.Remove(message);
                await Task.Delay(30);
                Assert(Equals(message.FontFamily, Application.Current.FindResource("Font.Ui")), "detached message lost its UI typeface");
                container.Children.Add(message);
                await Task.Delay(60);
                window.UpdateLayout();
                var restored = Capture(paragraph);
                var restoredDrift = after.Zip(restored, (a, b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y))).Max();
                Assert(ReferenceEquals(message.Document, document) && restoredDrift < 0.5,
                    "reattaching a cached document moved its linked characters");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS: ordinary-link and suffix character geometry across async discovery and cached detach/reattach");
    }

    public static Rect[] Capture(Paragraph paragraph)
    {
        var result = new List<Rect>();
        var cursor = paragraph.ContentStart;
        while (cursor.CompareTo(paragraph.ContentEnd) < 0)
        {
            if (cursor.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var length = cursor.GetTextRunLength(LogicalDirection.Forward);
                for (var index = 0; index < length; index++)
                    result.Add(cursor.GetPositionAtOffset(index)!.GetCharacterRect(LogicalDirection.Forward));
                cursor = cursor.GetPositionAtOffset(length)!;
            }
            else cursor = cursor.GetNextContextPosition(LogicalDirection.Forward)!;
        }
        return result.ToArray();
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
