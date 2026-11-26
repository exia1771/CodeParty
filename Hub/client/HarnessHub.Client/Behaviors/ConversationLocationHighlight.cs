using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HarnessHub.Client.Behaviors;

/// <summary>A transient location marker owned by the requesting window, never by a shared message.</summary>
public static class ConversationLocationHighlight
{
    private static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached(
        "Active", typeof(Location), typeof(ConversationLocationHighlight), new PropertyMetadata(null));

    public static void Clear(FrameworkElement source)
    {
        if (Window.GetWindow(source) is { } window && window.GetValue(ActiveProperty) is Location active)
            active.Remove();
    }

    public static void Show(ListBox list, FrameworkElement container, object item)
    {
        Clear(list);
        if (Window.GetWindow(list) is not { } window || !list.IsLoaded || !container.IsLoaded ||
            !ReferenceEquals(container.DataContext, item) || AdornerLayer.GetAdornerLayer(list) is not { } layer) return;
        var location = new Location(window, list, container, item, layer);
        window.SetValue(ActiveProperty, location);
        location.Start();
    }

    private sealed class Location(Window window, ListBox list, FrameworkElement container, object item, AdornerLayer layer)
    {
        private readonly LocationAdorner adorner = new(list, container);
        private readonly DispatcherTimer timer = new(DispatcherPriority.Background, list.Dispatcher)
            { Interval = TimeSpan.FromSeconds(3) };
        private readonly DependencyPropertyDescriptor sourceDescriptor = DependencyPropertyDescriptor.FromProperty(
            ItemsControl.ItemsSourceProperty, typeof(ListBox)) ?? throw new InvalidOperationException("Missing items source descriptor");
        private bool removed;

        public void Start()
        {
            layer.Add(adorner);
            container.DataContextChanged += OnContextChanged;
            container.Unloaded += OnUnloaded;
            list.Unloaded += OnUnloaded;
            list.DataContextChanged += OnListContextChanged;
            list.LayoutUpdated += OnLayoutUpdated;
            ((INotifyCollectionChanged)list.Items).CollectionChanged += OnItemsChanged;
            sourceDescriptor.AddValueChanged(list, OnSourceChanged);
            window.Closed += OnClosed;
            timer.Tick += OnElapsed;
            timer.Start();
            if (!Motion.IsReduced)
            {
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(400))
                    { BeginTime = TimeSpan.FromMilliseconds(2600), FillBehavior = FillBehavior.HoldEnd };
                adorner.BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        public void Remove()
        {
            if (removed) return;
            removed = true;
            timer.Stop();
            timer.Tick -= OnElapsed;
            container.DataContextChanged -= OnContextChanged;
            container.Unloaded -= OnUnloaded;
            list.Unloaded -= OnUnloaded;
            list.DataContextChanged -= OnListContextChanged;
            list.LayoutUpdated -= OnLayoutUpdated;
            ((INotifyCollectionChanged)list.Items).CollectionChanged -= OnItemsChanged;
            sourceDescriptor.RemoveValueChanged(list, OnSourceChanged);
            window.Closed -= OnClosed;
            adorner.BeginAnimation(UIElement.OpacityProperty, null);
            layer.Remove(adorner);
            if (ReferenceEquals(window.GetValue(ActiveProperty), this)) window.ClearValue(ActiveProperty);
        }

        private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (!ReferenceEquals(container.DataContext, item)) Remove();
        }
        private void OnListContextChanged(object sender, DependencyPropertyChangedEventArgs args) => Remove();
        private void OnSourceChanged(object? sender, EventArgs args) => Remove();
        private void OnUnloaded(object sender, RoutedEventArgs args) => Remove();
        private void OnClosed(object? sender, EventArgs args) => Remove();
        private void OnElapsed(object? sender, EventArgs args) => Remove();
        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset || !list.Items.Contains(item)) Remove();
        }
        private void OnLayoutUpdated(object? sender, EventArgs args) => adorner.UpdateGeometry();
    }

    private sealed class LocationAdorner : Adorner
    {
        public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
            nameof(Accent), typeof(Brush), typeof(LocationAdorner), new FrameworkPropertyMetadata(
                SystemColors.HighlightBrush, FrameworkPropertyMetadataOptions.AffectsRender));
        private readonly FrameworkElement container;
        private readonly ListBox list;
        private Rect target;
        private Rect clip;

        public LocationAdorner(ListBox list, FrameworkElement container) : base(list)
        {
            this.list = list;
            this.container = container;
            IsHitTestVisible = false;
            Focusable = false;
            SetResourceReference(AccentProperty, "Brush.Accent");
            UpdateGeometry();
        }

        public void UpdateGeometry()
        {
            if (!list.IsLoaded || !container.IsLoaded) return;
            var nextTarget = new Rect(container.TranslatePoint(default, list), container.RenderSize);
            var viewport = FindViewport(list);
            var nextClip = viewport is null ? new Rect(list.RenderSize) :
                new Rect(viewport.TranslatePoint(default, list), viewport.RenderSize);
            if (target == nextTarget && clip == nextClip) return;
            target = nextTarget;
            clip = nextClip;
            InvalidateVisual();
        }

        public Brush Accent => (Brush)GetValue(AccentProperty);

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (!container.IsVisible || !container.IsLoaded || container.ActualWidth <= 3 || container.ActualHeight <= 3) return;
            drawingContext.PushClip(new RectangleGeometry(clip));
            // A light tint locates the row without framing it or obscuring its text/selection.
            drawingContext.PushOpacity(0.12);
            drawingContext.DrawRoundedRectangle(SystemParameters.HighContrast ? SystemColors.HighlightBrush : Accent,
                null, target, 10, 10);
            drawingContext.Pop();
            drawingContext.Pop();
        }

        private static ScrollContentPresenter? FindViewport(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is ScrollContentPresenter viewport) return viewport;
                if (FindViewport(child) is { } descendant) return descendant;
            }
            return null;
        }
    }
}
