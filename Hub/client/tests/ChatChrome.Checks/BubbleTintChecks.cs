using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class BubbleTintChecks
{
    public static void Run(string? screenshots)
    {
        var friendA = new MemberViewModel("合成好友甲", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.Parse("11111111-1111-4111-8111-111111111111"),
            MembershipId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
        };
        var friendB = new MemberViewModel("合成好友乙", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.Parse("22222222-2222-4222-8222-222222222222"),
            MembershipId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")
        };
        var group = new GroupViewModel("合成底纹群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friendA, friendB], new Channel());
        var now = DateTimeOffset.Now;
        var first = Append(group, new MessageItemViewModel(friendA,
            "好友甲第一段：正文 [示例链接](https://example.test/a) 以及 @合成好友乙。", now));
        var firstContinuation = Append(group, new MessageItemViewModel(friendA, "好友甲第二段延续。", now.AddSeconds(10)));
        var friendBMessage = Append(group, new MessageItemViewModel(friendB,
            "好友乙正文：**重点**、`code` 与 [乙链接](https://example.test/b)。", now.AddSeconds(20)));
        var mine = Append(group, new MessageItemViewModel(null, "我的消息保持自己的浅绿底。", now.AddSeconds(30)));
        var laterFriendA = Append(group, new MessageItemViewModel(friendA, "好友甲稍后再次发言。", now.AddSeconds(40)));
        var closingMine = Append(group, new MessageItemViewModel(null, "我的收尾消息。", now.AddSeconds(50)));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = view,
            Width = 820,
            Height = 680,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Synthetic friend bubble tint — no user data"
        };
        window.Show();
        var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") };
        var highContrast = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml") };
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            list.ScrollIntoView(first);
            list.UpdateLayout();
            Drain();

            var bubbleA1 = BubbleFor(list, first);
            var bubbleA2 = BubbleFor(list, firstContinuation);
            var bubbleB = BubbleFor(list, friendBMessage);
            var bubbleMine = BubbleFor(list, mine);
            var bubbleA3 = BubbleFor(list, laterFriendA);
            var bubbleMine2 = BubbleFor(list, closingMine);
            var lightBase = ColorOf(view, "Brush.Bubble.Other");
            var lightText = ColorOf(view, "Brush.Text");
            var lightMention = ColorOf(view, "Brush.MentionText");
            var lightMine = ColorOf(view, "Brush.Bubble.Mine");
            var colorA1 = RequireSolid(bubbleA1, "friend A first bubble");
            var colorA2 = RequireSolid(bubbleA2, "friend A continuation bubble");
            var colorB = RequireSolid(bubbleB, "friend B bubble");
            var colorA3 = RequireSolid(bubbleA3, "friend A later bubble");
            var colorMine = RequireSolid(bubbleMine, "mine bubble");
            var colorMine2 = RequireSolid(bubbleMine2, "mine continuation bubble");

            Assert(colorA1.A == 255 && colorA1 != lightBase && colorB != lightBase && colorB != colorA1,
                "light friend bubbles did not receive distinct opaque pale tints");
            Assert(colorA1 == colorA2 && colorA1 == colorA3,
                "same friend's bubbles did not keep a stable tint across groups and continuations");
            Assert(colorMine == lightMine && colorMine2 == lightMine,
                "my own bubbles lost the mine background");
            Assert(MaxChannelDelta(colorA1, lightBase) is > 2 and <= 40
                && MaxChannelDelta(colorB, lightBase) is > 2 and <= 40,
                $"light friend tint was not pale (A={colorA1}, B={colorB}, base={lightBase})");
            AssertReadable(view, bubbleA1, first, colorA1, lightText, lightMention, "light");
            Save(window, screenshots, "bubble-tint-light.png");

            // Dark theme: tints recompute around the dark bubble base and keep text/link/selection legible.
            Application.Current.Resources.MergedDictionaries.Add(dark);
            Drain();
            WaitFor(() => RequireSolid(BubbleFor(list, first), "friend A dark bubble") != colorA1, "dark theme tint update");
            var darkBase = ColorOf(view, "Brush.Bubble.Other");
            var darkText = ColorOf(view, "Brush.Text");
            var darkMention = ColorOf(view, "Brush.MentionText");
            var darkMine = ColorOf(view, "Brush.Bubble.Mine");
            var darkA1 = RequireSolid(BubbleFor(list, first), "friend A dark bubble");
            var darkA2 = RequireSolid(BubbleFor(list, firstContinuation), "friend A dark continuation");
            var darkB = RequireSolid(BubbleFor(list, friendBMessage), "friend B dark bubble");
            var darkA3 = RequireSolid(BubbleFor(list, laterFriendA), "friend A later dark bubble");
            Assert(darkA1.A == 255 && darkA1 != darkBase && darkB != darkBase && darkB != darkA1
                && darkA1 == darkA2 && darkA1 == darkA3,
                $"dark theme friend tints were not distinct, stable and different from the base bubble " +
                $"(A1={darkA1}, A2={darkA2}, A3={darkA3}, B={darkB}, base={darkBase})");
            Assert(MaxChannelDelta(darkA1, darkBase) is > 2 and <= 30
                && MaxChannelDelta(darkB, darkBase) is > 2 and <= 30,
                $"dark friend tint was not subtle (A={darkA1}, B={darkB}, base={darkBase})");
            Assert(RequireSolid(BubbleFor(list, mine), "mine dark bubble") == darkMine,
                "dark theme mine bubble background drifted");
            AssertReadable(view, BubbleFor(list, first), first, darkA1, darkText, darkMention, "dark");
            AssertReadable(view, BubbleFor(list, friendBMessage), friendBMessage, darkB, darkText, darkMention, "dark");
            Save(window, screenshots, "bubble-tint-dark.png");

            // High contrast falls back to the system bubble brush without identity tint.
            Application.Current.Resources.MergedDictionaries.Add(highContrast);
            Drain();
            WaitFor(() => RequireSolid(BubbleFor(list, first), "friend A high contrast bubble") != darkA1, "high contrast tint update");
            var highContrastBase = ColorOf(view, "Brush.Bubble.Other");
            var highContrastA = RequireSolid(BubbleFor(list, first), "friend A high contrast bubble");
            var highContrastB = RequireSolid(BubbleFor(list, friendBMessage), "friend B high contrast bubble");
            Assert(highContrastA == highContrastBase && highContrastB == highContrastBase,
                "high contrast did not fall back to the system bubble brush");
            Save(window, screenshots, "bubble-tint-highcontrast.png");

            Application.Current.Resources.MergedDictionaries.Remove(highContrast);
            Drain();
            Application.Current.Resources.MergedDictionaries.Remove(dark);
            Drain();
            WaitFor(() => RequireSolid(BubbleFor(list, first), "friend A restored light bubble") == colorA1, "light theme tint restore");
            Assert(RequireSolid(BubbleFor(list, friendBMessage), "friend B restored light bubble") == colorB,
                "friend tint was not stable after switching themes back");

            // A fresh ChatView with the same authors produces the same stable tints.
            var secondView = new ChatView { DataContext = new ChatFixture(group) };
            var secondWindow = new Window
            {
                Content = secondView,
                Width = 820,
                Height = 680,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            secondWindow.Show();
            try
            {
                var secondHistory = (ChatHistoryHost)secondView.FindName("MessageHistory");
                ChatSwitchCoverChecks.WaitReady(secondHistory);
                var secondList = secondHistory.ActiveList!;
                Assert(RequireSolid(BubbleFor(secondList, first), "reopened friend A bubble") == colorA1
                    && RequireSolid(BubbleFor(secondList, friendBMessage), "reopened friend B bubble") == colorB,
                    "friend tint changed after reloading the same conversation");
            }
            finally
            {
                secondWindow.Close();
            }
            Console.WriteLine("PASS: stable pale friend bubble tints, distinct authors, light/dark/high-contrast readability for text, links and selection, and reload stability");
        }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(highContrast);
            Application.Current.Resources.MergedDictionaries.Remove(dark);
            window.Close();
            Drain();
        }
    }

    private static MessageItemViewModel Append(GroupViewModel group, MessageItemViewModel message)
    {
        message.MessageId = Guid.NewGuid();
        group.Append(message);
        return message;
    }

    private static Border BubbleFor(ListBox list, MessageItemViewModel message)
    {
        list.ScrollIntoView(message);
        list.UpdateLayout();
        Drain();
        var container = list.ItemContainerGenerator.ContainerFromItem(message) as DependencyObject
            ?? throw new InvalidOperationException("message row was not realized");
        return Descendants<Border>(container).Single(border => border.Name == "Bubble");
    }

    private static void AssertReadable(ChatView view, Border bubble, MessageItemViewModel message, Color background,
        Color text, Color mention, string theme)
    {
        var body = Descendants<SelectableMessage>(bubble).FirstOrDefault()
            ?? throw new InvalidOperationException($"{theme}: message body missing");
        var link = WaitForFirstLink(body);
        Assert(Contrast(text, background) >= 4.5,
            $"{theme}: body text contrast too low ({Contrast(text, background):0.00})");
        Assert(Contrast(mention, background) >= 4.5,
            $"{theme}: mention/link color contrast too low ({Contrast(mention, background):0.00})");
        var linkBrush = link.Foreground as SolidColorBrush
            ?? throw new InvalidOperationException($"{theme}: link foreground was not a solid brush");
        Assert(linkBrush.Color == mention && Contrast(linkBrush.Color, background) >= 4.5,
            $"{theme}: rendered link color lost contrast on the tinted bubble ({linkBrush.Color} on {background})");
        var selectionBrush = (body.SelectionBrush as SolidColorBrush)?.Color
            ?? throw new InvalidOperationException($"{theme}: selection brush missing");
        var opacity = body.SelectionOpacity;
        if (!double.IsFinite(opacity) || opacity <= 0) opacity = 0.4;
        var selection = Composite(selectionBrush, background, Math.Clamp(opacity, 0, 1));
        Assert(Contrast(selection, background) >= 1.4,
            $"{theme}: selection highlight blends into the tinted bubble ({Contrast(selection, background):0.00})");
        Assert(Contrast(text, selection) >= 4.5,
            $"{theme}: selected text contrast too low ({Contrast(text, selection):0.00}, opacity={opacity:0.00})");
    }

    private static Hyperlink WaitForFirstLink(SelectableMessage body)
    {
        Hyperlink? link = null;
        WaitFor(() => (link = FindLink(body.Document)) is not null, "markdown link render");
        return link!;
    }

    private static Hyperlink? FindLink(FlowDocument document)
    {
        foreach (var block in document.Blocks)
        {
            if (block is Paragraph paragraph && FindLink(paragraph.Inlines) is { } found) return found;
        }
        return null;
    }

    private static Hyperlink? FindLink(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Hyperlink hyperlink) return hyperlink;
            if (inline is Span span && FindLink(span.Inlines) is { } nested) return nested;
        }
        return null;
    }

    private static Color RequireSolid(Border bubble, string label) =>
        bubble.Background is SolidColorBrush solid
            ? solid.Color
            : throw new InvalidOperationException($"{label}: bubble background was not a solid brush");

    private static Color ColorOf(FrameworkElement element, string key) =>
        element.FindResource(key) is SolidColorBrush solid
            ? solid.Color
            : throw new InvalidOperationException($"{key} was not a solid brush");

    private static int MaxChannelDelta(Color a, Color b) =>
        Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    private static Color Composite(Color foreground, Color background, double alpha) => Color.FromArgb(
        255,
        (byte)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
        (byte)Math.Round(foreground.G * alpha + background.G * (1 - alpha)),
        (byte)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));

    private static double Contrast(Color a, Color b)
    {
        var first = Luminance(a);
        var second = Luminance(b);
        if (first < second) (first, second) = (second, first);
        return (first + 0.05) / (second + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var normalized = value / 255.0;
            return normalized <= 0.03928 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static void WaitFor(Func<bool> predicate, string label)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Timed out waiting for " + label);
            Drain();
            Thread.Sleep(10);
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
