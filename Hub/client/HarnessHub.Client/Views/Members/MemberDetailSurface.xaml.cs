using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Views.Shell;

namespace HarnessHub.Client.Views.Members;

public partial class MemberDetailSurface : PopupSurface
{
    internal PopupCardPlacement Placement { get; }

    internal MemberDetailSurface()
    {
        InitializeComponent();
        Detail.CloseRequested += Close;
        Loaded += OnFirstLoaded;
        Detail.HeaderMove.Visibility = Visibility.Visible;
        var layout = new PopupCardLayout(new Size(348, 320), () => new Size(602, 640),
            () => ShellLayoutStore.Shared?.Current.MemberDetailPopup,
            bounds => _ = ShellLayoutStore.Shared?.UpdateAsync(state => state with { MemberDetailPopup = bounds }));
        Placement = new PopupCardPlacement(this, Workspace, Card, layout, Detail.HeaderMove);
        Placement.EnableResetOnDoubleClick();
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnFirstLoaded;
        if (Owner?.IsActive == true) Detail.FocusFirst();
    }

    internal static void Sync(Window owner, bool open, Action clearSelection)
    {
        var current = Find<MemberDetailSurface>(owner);
        if (!open)
        {
            if (current?.DataContext == owner.DataContext) current?.Close();
            return;
        }
        if (current is not null && current.DataContext == owner.DataContext)
        {
            current.Detail.FocusFirst();
            return;
        }

        var surface = new MemberDetailSurface();
        surface.Closed += (_, _) => clearSelection();
        surface.Open(owner, owner.DataContext);
    }

    internal void Open(Window owner, object context)
    {
        Find<MemberDetailSurface>(owner)?.Close();
        DataContext = context;
        ShowSurface(owner);
        if (IsOpen) Detail.FocusFirst();
    }

    private void OnDetailKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || args.Handled) return;
        args.Handled = true;
        if (!args.IsRepeat && !Placement.TryCancel() && !Detail.DismissChild()) Close();
    }

    private void OnBackgroundClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && (source == Card || Card.IsAncestorOf(source))) return;
        args.Handled = true;
        Close();
    }
}
