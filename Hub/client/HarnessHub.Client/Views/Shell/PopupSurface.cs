using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HarnessHub.Client.Views.Shell;

/// <summary>In-window dialogs can stack (branch manager → clone), including in a detached chat.</summary>
public class PopupSurface : UserControl
{
    private static readonly DependencyProperty TopProperty = DependencyProperty.RegisterAttached(
        "Top", typeof(PopupSurface), typeof(PopupSurface));
    private PopupSurface? previous;
    private IInputElement? returnFocus;
    private SurfaceAdorner? adorner;

    public Window? Owner { get; private set; }
    public bool IsOpen => Owner is not null;
    public event CancelEventHandler? Closing;
    public event EventHandler? Closed;

    public PopupSurface()
    {
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(this, KeyboardNavigationMode.Cycle);
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(this, true);
    }

    internal static T? Find<T>(Window owner) where T : PopupSurface
    {
        for (var item = (PopupSurface?)owner.GetValue(TopProperty); item is not null; item = item.previous)
            if (item is T surface) return surface;
        return null;
    }

    protected void ShowSurface(Window? owner)
    {
        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;
        if (owner is not { IsLoaded: true })
        {
            Closed?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (Owner != owner)
        {
            Detach();
            returnFocus = FocusManager.GetFocusedElement(owner);
            previous = Find<PopupSurface>(owner);
            if (previous is not null) previous.IsEnabled = false;
            Owner = owner;
            owner.SetValue(TopProperty, this);
            owner.Closed += OnOwnerClosed;
            if (owner.FindName("PopupLayers") is Grid layers)
                layers.Children.Add(this);
            else
            {
                // Member/detail windows have a regular WPF content presenter. Leave the
                // content attached, so opening a dialog never unloads the conversation.
                owner.Content ??= new Grid();
                var root = (FrameworkElement)owner.Content;
                owner.UpdateLayout();
                adorner = new SurfaceAdorner(root, this);
                adorner.Attach();
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Owner == owner && IsVisible && IsEnabled && !IsKeyboardFocusWithin)
                MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        });
    }

    public void Close()
    {
        if (!IsOpen) return;
        var args = new CancelEventArgs();
        Closing?.Invoke(this, args);
        if (!args.Cancel) Finish();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => Finish();

    private void Finish()
    {
        if (!IsOpen) return;
        Detach();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void Detach()
    {
        if (Owner is not { } owner) return;
        // A conversation can disappear while its child dialog is still open.
        while (Find<PopupSurface>(owner) is { } child && child != this) child.Finish();
        Owner = null;
        owner.Closed -= OnOwnerClosed;
        if (adorner is not null)
        {
            adorner.Remove();
            adorner = null;
        }
        else if (Parent is Grid layers) layers.Children.Remove(this);
        if (previous is not null) previous.IsEnabled = true;
        owner.SetValue(TopProperty, previous);
        previous = null;
        if (owner.IsActive && returnFocus is UIElement { IsVisible: true, IsEnabled: true } target
            && Window.GetWindow(target) == owner) target.Focus();
        returnFocus = null;
    }

    private sealed class SurfaceAdorner : Adorner
    {
        private readonly VisualCollection children;

        internal SurfaceAdorner(FrameworkElement root, PopupSurface surface) : base(root)
        {
            children = new VisualCollection(this) { surface };
            root.Loaded += OnRootLoaded;
        }

        // A live palette change can replace a secondary window's entire template,
        // including its AdornerDecorator. Follow the original content to the new layer.
        private void OnRootLoaded(object sender, RoutedEventArgs e) => Attach();

        internal void Attach()
        {
            var layer = AdornerLayer.GetAdornerLayer(AdornedElement);
            if (layer is null || VisualTreeHelper.GetParent(this) == layer) return;
            (VisualTreeHelper.GetParent(this) as AdornerLayer)?.Remove(this);
            layer.Add(this);
        }

        internal void Remove()
        {
            ((FrameworkElement)AdornedElement).Loaded -= OnRootLoaded;
            (VisualTreeHelper.GetParent(this) as AdornerLayer)?.Remove(this);
            children.Clear();
        }

        protected override int VisualChildrenCount => children.Count;
        protected override Visual GetVisualChild(int index) => children[index];

        protected override Size MeasureOverride(Size constraint)
        {
            var size = AdornedElement.RenderSize;
            foreach (UIElement child in children) child.Measure(size);
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (UIElement child in children) child.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }
}
