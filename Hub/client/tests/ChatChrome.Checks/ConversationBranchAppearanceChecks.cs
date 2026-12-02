using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Chat;

internal static partial class ConversationBranchChecks
{
    // Use the actual branch window and the production AppearanceManager. Palette-only snapshots
    // miss the backdrop that HubWindowChrome installs after SourceInitialized.
    public static void CheckSurfaceModes(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("Synthetic branch surfaces", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        ContextMenu? menu = null;
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch surface rows");
                Drain();
                var row = Descendants<Border>(branchWindow).First(item => item.Name == "Row"
                    && item.DataContext is ConversationBranchItemViewModel { IsViewed: false });
                CheckSolid();
                Save(branchWindow, screenshots, $"branch-solid-{theme}.png");

                // 2026-11-10 Exia: the scrollbar sat on top of the rows' rename / delete buttons. It now has its own column.
                var height = branchWindow.Height;
                branchWindow.Height = 420;
                Drain();
                var list = (ListBox)branchWindow.FindName("BranchList");
                var bar = Descendants<ScrollBar>(list).First(item => item.Orientation == Orientation.Vertical);
                var barLeft = bar.TranslatePoint(new Point(), list).X;
                Assert(bar.IsVisible && Descendants<Border>(list).Where(item => item.Name == "Row" && item.IsVisible)
                        .All(item => item.TranslatePoint(new Point(item.ActualWidth, 0), list).X <= barLeft + .5),
                    "the branch list scrollbar overlaps the rows");
                Save(branchWindow, screenshots, $"branch-scroll-{theme}.png");
                branchWindow.Height = height;
                Drain();

                menu = chat.BuildBranchMenu(branches);
                menu.PlacementTarget = (FrameworkElement)chat.FindName("ConversationHeading");
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
                Drain();
                Assert(menu.Background is SolidColorBrush { Color.A: 255 }
                    && Descendants<Border>(menu).Any(border => Equals(border.Background, menu.Background)),
                    "branch quick list does not paint its opaque ordinary surface");
                SaveElement(menu, screenshots, $"branch-menu-{theme}.png");
                menu.IsOpen = false;

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                Drain();
                if (appearance.SeeThroughActive)
                {
                    Assert(branchWindow.Background is SolidColorBrush { Color.A: 0 }
                        && row.Background is LinearGradientBrush && row.BorderBrush is LinearGradientBrush,
                        "branch surfaces did not opt into see-through glass");
                }
                else CheckSolid();

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                Drain();
                CheckSolid();
                Assert(Descendants<Border>(branchWindow).Contains(row), "appearance changes rebuilt the branch row");
                branchWindow.Close();

                // A window opened after turning see-through off must also start opaque.
                branchWindow = chat.OpenBranches()!;
                Drain();
                Assert(branchWindow.Background is SolidColorBrush { Color.A: 255 }, "a reopened branch window restored a translucent backdrop");
                branchWindow.Close();

                void CheckSolid()
                {
                    Assert(branchWindow.Background is SolidColorBrush { Color.A: 255 }
                        && branchWindow.Template.FindName("WindowSurface", branchWindow) is Border { Background: SolidColorBrush { Color.A: 255 } },
                        "branch window still has a translucent backdrop with see-through off");
                    Assert(row.Background is SolidColorBrush { Color.A: 255 } && row.BorderBrush is SolidColorBrush { Color.A: 255 },
                        "ordinary branch rows do not have an opaque card and a flat border");
                    if (row is LiquidBorder liquid)
                        Assert(new[] { liquid.Sheen, liquid.Lens, liquid.Caustic, liquid.InnerRim }
                            .All(brush => brush is SolidColorBrush { Color.A: 0 }), "ordinary branch row retains glass highlights");
                }
            }
            Console.WriteLine("PASS: real branch windows and quick lists stay opaque in light/dark ordinary mode; existing and reopened windows restore after see-through toggles");
        }
        finally
        {
            if (menu is not null) menu.IsOpen = false;
            window.Close();
        }
    }

    /// <summary>See-through branch window preview over a synthetic desktop (RenderTargetBitmap cannot capture DWM acrylic).</summary>
    public static void LiquidPreviewRun(string directory)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var group = new GroupViewModel("Synthetic branch preview", "Synthetic data", [Colors.CadetBlue, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 900, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        var appearance = new AppearanceManager(window);
        window.Show();
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                var branches = group.Branches!;
                var branchWindow = chat.OpenBranches()!;
                branchWindow.Height = 760;
                WaitFor(() => branches.IsListLoaded && branches.Branches.Count == 5, "branch preview rows");
                Drain();
                LiquidPreview.Save(branchWindow, directory, $"branches-{theme.ToString().ToLowerInvariant()}.png", theme == ThemeChoice.Dark);
                branchWindow.Close();
            }
        }
        finally
        {
            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            window.Close();
        }
    }
}
