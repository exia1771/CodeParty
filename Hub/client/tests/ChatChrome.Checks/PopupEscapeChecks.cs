using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;

internal static class PopupEscapeChecks
{
    public static void Run()
    {
        using var fixture = Phase1MainWindowFixture.Open();
        var main = fixture.Window;
        Press(fixture.ChatView);
        Assert(main.IsVisible, "Escape closed the main chat window");

        fixture.Shell.OpenUsageDashboardCommand.Execute(null);
        Phase1MainWindowFixture.Drain();
        var dashboard = Application.Current.Windows.OfType<UsageDashboardWindow>().Single();
        var dashboardControl = (UIElement)dashboard.FindName("TimePresetSelector");
        KeyEventHandler consumeEscape = (_, args) => args.Handled = args.Key == Key.Escape;
        dashboardControl.KeyDown += consumeEscape;
        Press(dashboardControl);
        Assert(dashboard.IsVisible, "the window closed after its child handled Escape");
        dashboardControl.KeyDown -= consumeEscape;
        Press(dashboardControl);
        Assert(!dashboard.IsVisible, "Escape did not close the usage dashboard");

        var members = ActivityOverflowWindow.Open(main, fixture.Shell, fixture.Group, fixture.ChatView.ActivityLayout!);
        Press(members);
        Assert(!members.IsVisible, "Escape outside the members content did not close its window");

        fixture.Shell.PopOutCommand.Execute(fixture.Group);
        Phase1MainWindowFixture.Drain();
        var popOut = main.OpenChatWindows.Single();
        Press((UIElement)popOut.FindName("Chat"));
        Phase1MainWindowFixture.Drain();
        Assert(popOut.IsClosed && main.IsVisible, "Escape did not close only the popped-out chat");
        Console.WriteLine("PASS: Escape closes the usage dashboard, members window and popped-out chat, after child shortcuts");
    }

    internal static void Press(UIElement target)
    {
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(key);
        if (key.Handled) return;
        key.RoutedEvent = Keyboard.KeyDownEvent;
        target.RaiseEvent(key);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
