using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class ComposerExperienceChecks
{
    public static void Run(string? screenshots = null)
    {
        CheckNarrowGeometry(screenshots);
        CheckDraftIsolation();
        CheckExtensionChipKeyboard(screenshots);
        CheckAttachmentRemovalFocus(screenshots);
        CheckBlockedSendFeedback(screenshots);
        CheckSecondWindowDoesNotStealFocus(screenshots);
        CheckEmojiPrecheck();
        Console.WriteLine("PASS: narrow toolbar, per-conversation drafts, keyboard chip removal, attachment focus, blocked-send reason, and two-window focus");
    }

    private static void CheckEmojiPrecheck()
    {
        Assert(!ColorEmoji.MayContainEmoji("这是合成中文输出的长稿段落。\n第二行，普通中文标点。")
            && ColorEmoji.MayContainEmoji("👍🏻") && ColorEmoji.MayContainEmoji("1️⃣") && ColorEmoji.MayContainEmoji("❤️"),
            "colour emoji pre-check classified ordinary CJK punctuation as emoji");
    }

    private static void CheckNarrowGeometry(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成输入区", "", [Colors.Teal], [member], new Channel());
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 420, 620);
        try
        {
            Drain();
            var composer = (TextBox)view.FindName("Composer");
            var input = (FrameworkElement)view.FindName("InputField");
            var left = (FrameworkElement)view.FindName("ComposerLeftSlot");
            var actions = (FrameworkElement)view.FindName("ComposerActions");
            var send = (Button)view.FindName("SendButton");
            var permissions = (Button)view.FindName("SessionPermissionsButton");
            permissions.Visibility = Visibility.Visible;
            Drain();
            var inputBounds = Bounds(input, view);
            var leftBounds = Bounds(left, view);
            var actionsBounds = Bounds(actions, view);
            var sendBounds = Bounds(send, view);
            var permissionBounds = Bounds(permissions, view);
            Console.WriteLine($"COMPOSER_NARROW input={inputBounds} left={leftBounds} actions={actionsBounds} send={sendBounds} permissions={permissionBounds} composer={composer.ActualWidth:0}x{composer.ActualHeight:0}");
            Assert(leftBounds.Right <= actionsBounds.Left + .5 && inputBounds.Left <= leftBounds.Left + .5
                && inputBounds.Right >= actionsBounds.Right - .5 && inputBounds.Bottom >= leftBounds.Bottom - .5
                && permissionBounds.Left >= inputBounds.Left - .5 && permissionBounds.Right <= actionsBounds.Left + .5
                && sendBounds.Right <= inputBounds.Right + .5,
                "narrow composer toolbar/action bounds overlap or escape the input card");
            if (screenshots is not null) Save(window, screenshots, "composer-narrow-420.png");
        }
        finally { window.Close(); }
    }

    private static void CheckDraftIsolation()
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var first = new GroupViewModel("草稿甲", "", [Colors.Teal], [member], new Channel());
        var second = new GroupViewModel("草稿乙", "", [Colors.SteelBlue], [member], new Channel());
        var fixture = new ChatFixture(first);
        var view = new ChatView { DataContext = fixture };
        var window = Show(view, 760, 620);
        try
        {
            Drain();
            var composer = (TextBox)view.FindName("Composer");
            first.Draft = "第一会话草稿";
            second.Draft = "第二会话草稿";
            fixture.SelectedGroup = second;
            Drain();
            Assert(composer.Text == "第二会话草稿", $"switching to the second conversation showed '{composer.Text}'");
            fixture.SelectedGroup = first;
            Drain();
            Assert(composer.Text == "第一会话草稿", $"switching back showed '{composer.Text}'");
        }
        finally { window.Close(); }
    }

    private static void CheckExtensionChipKeyboard(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("扩展键盘", "", [Colors.Teal], [member], new Channel());
        var extension = new ExtensionReferenceViewModel("mcp", Guid.NewGuid(), 1, new string('a', 64), "search", "合成检索");
        Assert(group.AddExtensionReference(extension), "could not stage a synthetic extension chip");
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 620);
        try
        {
            Drain();
            var composer = (TextBox)view.FindName("Composer");
            var refs = (ItemsControl)view.FindName("ComposerExtensionRefs");
            Drain();
            var chip = Descendants<Button>(refs).Single(button => button.Name == "ExtensionChip");
            FocusManager.SetFocusedElement(window, chip);
            chip.Focus();
            Drain();
            if (screenshots is not null) Save((FrameworkElement)window.Content, screenshots, "composer-extension-keyboard.png");
            chip.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(chip), 0, Key.Delete)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(group.ExtensionReferences.Count == 0 && composer.IsKeyboardFocused,
                "Delete on an extension chip did not remove it and return focus to the composer");
        }
        finally { window.Close(); }
    }

    private static void CheckAttachmentRemovalFocus(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("附件焦点", "", [Colors.Teal], [member], new Channel());
        var path = Path.Combine(Path.GetTempPath(), "harnesshub-composer-focus.txt");
        File.WriteAllText(path, "synthetic attachment");
        try
        {
            group.Composer.AddFiles([path]);
            Wait(() => group.Composer.Items.Count == 1 && group.Composer.Items[0].IsReady);
            var view = new ChatView { DataContext = new ChatFixture(group) };
            var window = Show(view, 760, 620);
            window.Activate();
            try
            {
                Drain();
                var composer = (TextBox)view.FindName("Composer");
                var attachments = (ItemsControl)view.FindName("ComposerAttachments");
                Drain();
                var remove = Descendants<Button>(attachments).Single(button => button.Name == "RemoveButton");
                if (screenshots is not null) Save((FrameworkElement)window.Content, screenshots, "composer-attachment-removal.png");
                ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(remove)
                    .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
                Drain();
                Wait(() => group.Composer.Items.Count == 0);
                Assert(composer.IsKeyboardFocused, "removing an attachment with the pointer left focus outside the composer");
            }
            finally { window.Close(); }
        }
        finally { File.Delete(path); }
    }

    private static void CheckBlockedSendFeedback(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("阻挡发送", "", [Colors.Teal], [member], new Channel());
        group.Draft = "等待附件的正文";
        var blockedItem = new ComposerAttachmentViewModel("blocked.txt", false, _ => { });
        blockedItem.Fail("synthetic attachment failure");
        group.Composer.Items.Add(blockedItem);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 620);
        window.Activate();
        try
        {
                Drain();
                var composer = (TextBox)view.FindName("Composer");
                var send = (Button)view.FindName("SendButton");
                var reason = group.Composer.SendBlockReason;
                Assert(!string.IsNullOrWhiteSpace(reason) && Equals(send.ToolTip, reason),
                    $"disabled send did not expose its attachment reason (reason='{reason}', tip='{send.ToolTip}')");
                composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer), 0, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Drain();
                Assert(group.Composer.Notice == reason && group.Items.Count == 0,
                    "Enter on a blocked send stayed silent or sent an incomplete message");
                if (screenshots is not null) Save((FrameworkElement)window.Content, screenshots, "composer-blocked-send.png");
            }
        finally { window.Close(); }
    }

    private static void CheckSecondWindowDoesNotStealFocus(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("双窗焦点", "", [Colors.Teal], [member], new Channel());
        var source = new MessageItemViewModel(member, "可引用消息", DateTimeOffset.Now) { MessageId = Guid.NewGuid() };
        group.Append(source);
        var first = new ChatView { DataContext = new ChatFixture(group) };
        var second = new ChatView { DataContext = new ChatFixture(group) };
        var firstWindow = Show(first, 760, 620);
        firstWindow.Activate();
        var secondWindow = new Window { Content = second, Width = 640, Height = 620, ShowActivated = false, ShowInTaskbar = false };
        secondWindow.Show();
        try
        {
            Drain();
            var secondSend = (Button)second.FindName("SendButton");
            FocusManager.SetFocusedElement(secondWindow, secondSend);
            secondSend.Focus();
            Drain();
            group.QuoteCommand.Execute(source);
            Drain();
            Assert(!second.IsKeyboardFocusWithin && ReferenceEquals(FocusManager.GetFocusedElement(secondWindow), secondSend),
                "a background chat view stole focus when another window inserted a quote");
            if (screenshots is not null)
            {
                Save((FrameworkElement)firstWindow.Content, screenshots, "composer-two-window-main.png");
                Save((FrameworkElement)secondWindow.Content, screenshots, "composer-two-window-secondary.png");
            }
        }
        finally { secondWindow.Close(); firstWindow.Close(); }
    }

    private static Rect Bounds(FrameworkElement element, Visual root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(new Point(), element.RenderSize));

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        return window;
    }

    private static void Save(FrameworkElement content, string folder, string name)
    {
        System.IO.Directory.CreateDirectory(folder);
        Thread.Sleep(350);
        Drain();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        using var file = System.IO.File.Create(System.IO.Path.Combine(folder, name));
        new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(bitmap) } }.Save(file);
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

    private static void Wait(Func<bool> condition)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("composer check timed out");
            Thread.Sleep(20);
            Drain();
        }
    }

    private static void Drain() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
}
