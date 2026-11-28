using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class ComposerReviewChecks
{
    public static void Run(string? screenshots = null)
    {
        var composer = new TextBox();
        ChatInput.SetSendCommand(composer, new RelayCommand(_ => { }));
        var composingKey = (DependencyPropertyKey)typeof(ChatInput)
            .GetField("IsComposingPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        composer.SetValue(composingKey, true);
        ChatInput.SetSendCommand(composer, null);
        Assert(!ChatInput.GetIsComposing(composer), "detaching the send command left the composer in a stale composition");

        foreach (var palette in new[] { "Light", "Dark", "HighContrast" }) CheckAccentFocus(palette);
        CheckComposerScrollbar();
        CheckComposerEmptyAlignmentAndHitArea(screenshots);
        CheckChatLayoutAndActions();
        Console.WriteLine("PASS: detached composer clears its composition state; accent keyboard underline contrasts in Light/Dark/HighContrast");
    }

    private static void CheckChatLayoutAndActions()
    {
        var member = new MemberViewModel("合成长名字" + new string('长', 30), "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var channel = new Channel();
        var group = new GroupViewModel("合成审查回归", "", [Colors.Teal], [member], channel);
        var root = new MessageItemViewModel(member, string.Concat(Enumerable.Repeat("合成的长正文用于验证有限宽度省略。", 20)), DateTimeOffset.Now)
        {
            MessageId = Guid.NewGuid(), ReplyCount = 23,
            ContextBranchText = "引用分支：" + new string('长', 80)
        };
        group.Append(root);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 760, Height = 640, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var card = (FrameworkElement)chat.FindName("StickyRoot");
            foreach (var width in new[] { 1100d, 760d, 560d, 480d })
            {
                window.Width = width;
                Drain();
                // Resizing the history correctly recomputes its pinned state; present the fixture after it settles.
                card.DataContext = root;
                card.Visibility = Visibility.Visible;
                Drain();
                var jump = (Button)chat.FindName("StickyJump");
                var parts = Descendants<TextBlock>(jump).ToArray();
                var body = parts.Single(item => item.Text == root.BodyLine);
                var summary = parts.Single(item => item.Text == "· " + root.ThreadSummary);
                Assert(card.ActualWidth <= chat.ChatColumnWidth + 1 && body.ActualWidth > 0,
                    $"pinned reply exceeds the reading column or loses its body at {width}");
                Assert(summary.TranslatePoint(new Point(summary.ActualWidth, 0), jump).X <= jump.ActualWidth + 1,
                    $"reply count is outside the pinned reply at {width}");
                Assert(body.TextTrimming == TextTrimming.CharacterEllipsis && body.ActualWidth <= 380,
                    $"long pinned body is not constrained for trimming at {width}");
                var list = history.ActiveList!;
                list.ScrollIntoView(root);
                Drain();
                var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(root);
                var refs = Descendants<FrameworkElement>(row).Single(item => item.Name == "BranchRefs");
                var text = Descendants<TextBlock>(refs).Single();
                Assert(text.ActualWidth > 0 && text.TextTrimming == TextTrimming.CharacterEllipsis
                    && text.TranslatePoint(new Point(text.ActualWidth, 0), refs).X <= refs.ActualWidth + 1
                    && refs.ActualWidth <= chat.ChatColumnWidth,
                    $"branch references escape their constrained bubble at {width}");
            }

            var composer = (TextBox)chat.FindName("Composer");
            group.ReplyTarget = root;
            Drain();
            var cancel = (Button)chat.FindName("CancelReplyButton");
            InvokeFocused(cancel);
            Assert(group.ReplyTarget is null, "cancel reply did not clear its target");
            AssertComposerFocus("cancel reply");

            // The isolated group has no server branch list; expose this fixture row to exercise its real button.
            ((UIElement)chat.FindName("ComposerBranchArea")).Visibility = Visibility.Visible;
            group.BranchNotice = "合成分支提示";
            Drain();
            InvokeFocused((Button)chat.FindName("DismissBranchNoticeButton"));
            Assert(group.BranchNotice is null, "dismiss branch notice did not clear it");
            AssertComposerFocus("dismiss branch notice");

            group.Draft = "合成发送正文";
            Drain();
            var send = (Button)chat.FindName("SendButton");
            Assert(send.Focusable && send.IsTabStop, "send button lost keyboard access");
            InvokeFocused(send);
            Assert(channel.Sent == 1 && group.Draft.Length == 0 && !send.IsEnabled, "send did not clear and disable the draft action");
            AssertComposerFocus("send");
            Console.WriteLine("PASS: constrained pinned reply/count and branch text down to a 480-DIP window; reply/notice/send Invoke restores composer logical focus");

            void InvokeFocused(Button button)
            {
                Assert(button.Focusable && button.IsVisible && button.IsEnabled, "composer action is not keyboard accessible");
                FocusManager.SetFocusedElement(window, button);
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }

            void AssertComposerFocus(string action) => Assert(ReferenceEquals(FocusManager.GetFocusedElement(window), composer),
                $"{action} left logical focus outside the composer");
        }
        finally { window.Close(); }
    }

    private static void CheckComposerScrollbar()
    {
        var composer = new TextBox
        {
            Style = (Style)Application.Current.FindResource("ComposerTextBox"),
            Width = 360, Height = 120, VerticalContentAlignment = VerticalAlignment.Stretch,
            Text = string.Join("\n", Enumerable.Range(0, 30).Select(index => $"Synthetic draft line {index}: wrapping text with room to read."))
        };
        var window = new Window { Content = composer, Width = 420, Height = 200, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            Drain();
            var host = (ScrollViewer)composer.Template.FindName("PART_ContentHost", composer);
            var content = (ScrollContentPresenter)host.Template.FindName("PART_ScrollContentPresenter", host);
            var bar = (System.Windows.Controls.Primitives.ScrollBar)host.Template.FindName("PART_VerticalScrollBar", host);
            var contentRight = content.TranslatePoint(new Point(content.ActualWidth, 0), composer).X;
            var barLeft = bar.TranslatePoint(new Point(), composer).X;
            Assert(composer.Padding.Left >= 10 && composer.Padding.Top >= 6 && composer.Padding.Right >= 10,
                "composer lost its enlarged inner padding");
            Assert(bar.IsVisible && host.ScrollableHeight > 0 && barLeft - contentRight >= 7.5,
                $"draft scrollbar overlaps the text viewport (content ends {contentRight:0.#}, bar starts {barLeft:0.#})");
            Assert(bar.TranslatePoint(new Point(bar.ActualWidth, 0), composer).X <= composer.ActualWidth - 9.5,
                "draft scrollbar escaped the right inner padding");
            host.ScrollToVerticalOffset(host.ScrollableHeight);
            Drain();
            Assert(host.VerticalOffset > 0, "the separate scrollbar layout cannot scroll a long draft");
            composer.Text = "Short synthetic draft";
            Drain();
            Assert(!bar.IsVisible && host.ScrollableHeight == 0, "short draft kept an unnecessary scrollbar");
            Console.WriteLine("PASS: composer has 10x6 inner padding and an independently reserved scrollbar with 8-DIP text gap");
        }
        finally { window.Close(); }
    }

    private static void CheckComposerEmptyAlignmentAndHitArea(string? screenshots)
    {
        var member = new MemberViewModel("Synthetic input", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("Synthetic input area", "", [Colors.Teal], [member], new Channel());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 760, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            Drain();
            var composer = (TextBox)chat.FindName("Composer");
            var placeholder = (FrameworkElement)chat.FindName("ComposerPlaceholder");
            var input = (FrameworkElement)chat.FindName("InputField");
            var icon = (Button)chat.FindName("SessionPermissionsButton");
            icon.Visibility = Visibility.Visible; // Expose the toolbar geometry without a server permission fixture.
            var grip = (System.Windows.Controls.Primitives.Thumb)chat.FindName("ComposerResizeGrip");
            grip.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, -120));
            Drain();
            composer.Select(0, 0);
            composer.UpdateLayout();
            var caret = composer.GetRectFromCharacterIndex(0, true);
            Assert(!caret.IsEmpty, "empty composer has no measured caret position");
            var caretPoint = composer.TranslatePoint(caret.TopLeft, input);
            var hintPoint = placeholder.TranslatePoint(new Point(), input);
            Assert(Math.Abs(caretPoint.X - hintPoint.X) < 1,
                $"empty caret does not align with placeholder (caret={caretPoint.X:0.#}, hint={hintPoint.X:0.#})");
            var iconCentre = icon.TranslatePoint(new Point(icon.ActualWidth / 2, 0), input);
            var textTop = composer.TranslatePoint(new Point(), input);
            var textBottom = composer.TranslatePoint(new Point(composer.ActualWidth, composer.ActualHeight), input);
            Assert(caretPoint.X <= iconCentre.X && textBottom.Y <= iconCentre.Y + 1,
                "the text area excludes the space above the left icon or overlaps its toolbar row");
            var hitPoint = input.TranslatePoint(new Point(iconCentre.X, textTop.Y + composer.ActualHeight / 2), chat);
            var hit = chat.InputHitTest(hitPoint) as DependencyObject;
            Assert(hit is not null && (ReferenceEquals(hit, composer) || composer.IsAncestorOf(hit)),
                "blank text area directly above the toolbar icon does not receive text-box input");
            Save("composer-empty-aligned.png");
            group.Draft = string.Join("\n", Enumerable.Range(1, 7).Select(index =>
                $"Synthetic draft {index}: this full text area extends above the toolbar."));
            Drain();
            Save("composer-full-text-area.png");
            Console.WriteLine($"INPUT GEOMETRY caretX={caretPoint.X:0.#}, placeholderX={hintPoint.X:0.#}, iconCentreX={iconCentre.X:0.#}");
            Console.WriteLine("PASS: empty caret aligns with placeholder; blank space above left toolbar icon belongs to composer");

            void Save(string name)
            {
                if (screenshots is null) return;
                System.IO.Directory.CreateDirectory(screenshots);
                Thread.Sleep(400);
                Drain();
                var content = (FrameworkElement)window.Content;
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                using var file = System.IO.File.Create(System.IO.Path.Combine(screenshots, name));
                new System.Windows.Media.Imaging.PngBitmapEncoder
                {
                    Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(bitmap) }
                }.Save(file);
            }
        }
        finally { window.Close(); }
    }

    private sealed class Channel : IMessageChannel
    {
        public int Sent;
        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent++;
            return Task.FromResult(new SendOutcome(SendState.Received));
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void CheckAccentFocus(string palette)
    {
        var accentButton = new Button { Style = (Style)Application.Current.FindResource("AccentButton") };
        var iconButton = new Button { Style = (Style)Application.Current.FindResource("IconButton") };
        var accentMarker = new Control { Style = accentButton.FocusVisualStyle, Width = 40, Height = 40 };
        var iconMarker = new Control { Style = iconButton.FocusVisualStyle, Width = 36, Height = 36 };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(accentButton);
        panel.Children.Add(iconButton);
        panel.Children.Add(accentMarker);
        panel.Children.Add(iconMarker);
        var window = new Window { Content = panel, Width = 240, Height = 120, ShowActivated = false, ShowInTaskbar = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
        });
        try
        {
            window.Show();
            Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var face = (Border)accentButton.Template.FindName("Face", accentButton);
            accentMarker.ApplyTemplate();
            iconMarker.ApplyTemplate();
            var accentRing = (Border)VisualTreeHelper.GetChild(accentMarker, 0);
            var iconRing = (Border)VisualTreeHelper.GetChild(iconMarker, 0);
            var observe = typeof(FocusCue).GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var source = PresentationSource.FromVisual(window);

            // Tab enables keyboard focus ring.
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(accentRing.IsVisible && iconRing.IsVisible, "keyboard navigation hid its focus cue");

            // Mouse click disables keyboard focus ring; pressing Esc afterwards must NOT turn it back on.
            observe.Invoke(FocusCue.Current, [new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent }]);
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(!accentRing.IsVisible && !iconRing.IsVisible, "mouse click followed by Esc unexpectedly triggered keyboard focus cue");

            // Alt disables keyboard focus cue.
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.LeftAlt)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(!accentRing.IsVisible, "mouse/Alt input retained a keyboard focus cue");

            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.LeftAlt)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(!accentRing.IsVisible, "Alt retained an earlier keyboard navigation focus cue");

            // Tab / Shift+Tab navigation restores the full-outline focus ring (never a bottom underline).
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Tab)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(accentRing.IsVisible && iconRing.IsVisible, "Tab did not show focus rings");
            // Esc during keyboard navigation preserves keyboard mode without showing any bottom underline.
            observe.Invoke(FocusCue.Current, [new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }]);
            Drain();
            Assert(accentRing.IsVisible && iconRing.IsVisible, "Esc during keyboard navigation cleared keyboard mode");

            foreach (var (name, ring) in new[] { ("FocusRing.OnAccent", accentRing), ("FocusRing", iconRing) })
            {
                Assert(double.IsNaN(ring.Height) && ring.VerticalAlignment == VerticalAlignment.Stretch
                    && ring.BorderThickness is { Left: > 0, Top: > 0, Right: > 0, Bottom: > 0 }
                    && Equals(ring.Background, Brushes.Transparent),
                    $"{name} must be a full outline ring, not a bottom underline (height={ring.Height}, vAlign={ring.VerticalAlignment}, thickness={ring.BorderThickness})");
            }

            var foreground = ((SolidColorBrush)accentRing.BorderBrush).Color;
            var background = ((SolidColorBrush)face.Background).Color;
            var a = Luminance(foreground);
            var b = Luminance(background);
            Assert((Math.Max(a, b) + .05) / (Math.Min(a, b) + .05) >= 3,
                $"{palette} accent focus outline lacks contrast against its button face");
        }
        finally { window.Close(); }
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte component)
        {
            var value = component / 255d;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
