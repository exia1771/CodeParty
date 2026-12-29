using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

// The normal recycling panel discards its pool when the picker replaces
// ItemsSource on every open. Retain only detached containers, never the old items.
public sealed class ModelPickerList : ListBox
{
    private readonly Queue<ListBoxItem> rows = new();

    protected override DependencyObject GetContainerForItemOverride() =>
        rows.TryDequeue(out var row) ? row : base.GetContainerForItemOverride();

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        base.ClearContainerForItemOverride(element, item);
        var row = (ListBoxItem)element;
        row.Content = null;
        rows.Enqueue(row);
    }
}

public partial class ModelPickerPopupView : UserControl
{
    public static readonly DependencyProperty FillsHostProperty = DependencyProperty.Register(
        nameof(FillsHost), typeof(bool), typeof(ModelPickerPopupView),
        new PropertyMetadata(false, (target, _) => ((ModelPickerPopupView)target).ApplyHostMode()));
    public static readonly DependencyProperty IsNarrowProperty = DependencyProperty.Register(
        nameof(IsNarrow), typeof(bool), typeof(ModelPickerPopupView));
    public static readonly DependencyProperty SearchWidthProperty = DependencyProperty.Register(
        nameof(SearchWidth), typeof(double), typeof(ModelPickerPopupView), new PropertyMetadata(180d));

    private const double DefaultWidth = 840;
    private const double DefaultHeight = 500;
    private const double MinimumWidth = 720;
    private const double MinimumHeight = 380;
    private readonly EffortTonePlayer player = new();
    private ListCollectionView? members;
    private FrameworkElement? menuAnchor;
    private ModelPickerMemberItem? menuItem;
    private ModelPickerRowState? choiceScale;
    private ModelPickerPopupViewModel? Model => DataContext as ModelPickerPopupViewModel;

    public ModelPickerPopupView()
    {
        InitializeComponent();
        ApplyHostMode();
        ResizeEdges.SizeCommitted += () =>
        {
            if (ShellLayoutStore.Shared is { } store)
                _ = store.SaveModelPickerSizeAsync(CardRoot.Width, CardRoot.Height);
        };
        DataContextChanged += ChangeContext;
        CardRoot.SizeChanged += (_, _) =>
        {
            IsNarrow = CardRoot.ActualWidth < 620;
            SearchWidth = Math.Clamp(CardRoot.ActualWidth - (FillsHost ? 228 : 192), 76, 212);
            PositionMenu();
        };
        MemberList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (menuAnchor is not null && e.VerticalChange != 0) CloseMenu(false);
        }));
        Unloaded += (_, _) =>
        {
            CloseMenu(false);
            player.Dispose();
        };
    }

    public bool FillsHost
    {
        get => (bool)GetValue(FillsHostProperty);
        set => SetValue(FillsHostProperty, value);
    }

    public bool IsNarrow
    {
        get => (bool)GetValue(IsNarrowProperty);
        private set => SetValue(IsNarrowProperty, value);
    }

    public double SearchWidth
    {
        get => (double)GetValue(SearchWidthProperty);
        private set => SetValue(SearchWidthProperty, value);
    }

    internal event Action? CancelRequested;
    public FrameworkElement PopupCard => CardRoot;

    public void FocusDefault()
    {
        if (!IsVisible) return;
        CloseMenu(false);
        FriendSearch.Clear();
        if (Model?.SelectedMember is { } item) MemberList.ScrollIntoView(item);
        FriendSearch.Focus();
    }

    public void ApplyHostBounds(double hostWidth, double hostHeight)
    {
        if (FillsHost) return;
        // Only a deliberate drag updates the preference. A small chat window temporarily
        // limits the surface, without replacing the size on the user's larger display.
        var saved = ShellLayoutStore.Shared?.ModelPickerSize;
        var availableWidth = hostWidth > 0 ? Math.Max(1, hostWidth - 32) : double.PositiveInfinity;
        var availableHeight = hostHeight > 0 ? Math.Max(1, hostHeight - 32) : double.PositiveInfinity;
        CardRoot.MinWidth = Math.Min(MinimumWidth, availableWidth);
        CardRoot.MinHeight = Math.Min(MinimumHeight, availableHeight);
        CardRoot.MaxWidth = availableWidth;
        CardRoot.MaxHeight = availableHeight;
        CardRoot.Width = Math.Clamp(saved?.Width ?? DefaultWidth, CardRoot.MinWidth, availableWidth);
        var height = Math.Min(DefaultHeight, 120 + (Model?.Members.Count ?? 5) * 76);
        CardRoot.Height = Math.Clamp(saved?.Height ?? height, CardRoot.MinHeight, availableHeight);
    }

    private void ApplyHostMode()
    {
        CardRoot.Margin = new Thickness(FillsHost ? 0 : 12);
        CardRoot.MinWidth = CardRoot.MinHeight = 0;
        CardRoot.MaxWidth = CardRoot.MaxHeight = double.PositiveInfinity;
        CardRoot.Width = FillsHost ? double.NaN : DefaultWidth;
        CardRoot.Height = FillsHost ? double.NaN : DefaultHeight;
        if (FillsHost) Paper.Effect = null;
        else Paper.SetResourceReference(EffectProperty, "Effect.Floating");
    }

    private void ChangeContext(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.OldValue is ModelPickerPopupViewModel old) old.PropertyChanged -= ModelChanged;
        CloseMenu(false);
        player.Dispose();
        AudioError.Visibility = Visibility.Collapsed;
        members = null;
        MemberList.ItemsSource = null;
        FriendSearch.Clear();
        if (Model is not { } model) return;
        members = new ListCollectionView(model.Members)
        {
            Filter = entry => entry is ModelPickerMemberItem item
                && item.Name.Contains(FriendSearch.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)
        };
        MemberList.ItemsSource = members;
        model.PropertyChanged += ModelChanged;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelPickerPopupViewModel.SelectedMember))
        {
            if (menuItem is not null && !ReferenceEquals(Model?.SelectedMember, menuItem)) CloseMenu(false);
            CatalogScroll.ScrollToTop();
        }
        if (e.PropertyName == nameof(ModelPickerPopupViewModel.SearchQuery)) CatalogScroll.ScrollToTop();
        if (menuItem is not null && e.PropertyName == nameof(ModelPickerPopupViewModel.HasVisibleGroups))
            PositionMenu();
    }

    private void FilterChanged(object sender, TextChangedEventArgs args)
    {
        ClearFriend.Visibility = FriendSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        members?.Refresh();
    }

    private void ClearFriendClick(object sender, RoutedEventArgs e)
    {
        FriendSearch.Clear();
        FriendSearch.Focus();
    }

    private void OnRowSelected(object sender, SelectionChangedEventArgs args)
    {
        if (MemberList.SelectedItem is ModelPickerMemberItem item && Model is { } model)
            model.SelectedMember = item;
    }

    private void OnFriendKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter) || MemberList.Items.Count == 0) return;
        e.Handled = true;
        var first = string.IsNullOrWhiteSpace(FriendSearch.Text) && Model?.SelectedMember is { } selected
            && MemberList.Items.Contains(selected) ? selected : MemberList.Items[0];
        MemberList.ScrollIntoView(first);
        MemberList.UpdateLayout();
        if (MemberList.ItemContainerGenerator.ContainerFromItem(first) is not ListBoxItem row) return;
        var button = FindFirstFocusableButton(row);
        if (button is null) return;
        if (e.Key == Key.Enter) ChangeModelClick(button, e);
        else button.Focus();
    }

    private void ChangeModelClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ModelPickerMemberItem item } button || Model is not { } model) return;
        if (ReferenceEquals(button, menuAnchor)) { CloseMenu(true); return; }
        CloseMenu(false);
        model.SearchQuery = string.Empty;
        model.SelectedMember = item;
        menuItem = item;
        menuAnchor = button;
        CatalogCard.Visibility = Visibility.Visible;
        CatalogScroll.ScrollToTop();
        PositionMenu();
        SearchBox.Focus();
    }

    private void ModelOptionClick(object sender, RoutedEventArgs args)
    {
        // Button.Click precedes ICommand.Execute. Keep the current target stable until the command finishes.
        var anchor = menuAnchor;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ReferenceEquals(anchor, menuAnchor)) CloseMenu(true);
        });
    }

    internal void ShowLevels(ModelPickerMemberItem item, Button anchor)
    {
        if (Model is not { } model || !item.Row.CanPick || !item.Row.HasEfforts) return;
        CloseMenu(false);
        model.SelectedMember = item;
        menuItem = item;
        menuAnchor = anchor;
        Button? current = null;
        foreach (var option in item.Row.Efforts)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = ModelPickerRowState.Label(option.Value), HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(new TextBlock { Text = option.DisplayName, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button
            {
                Style = (Style)FindResource("FlatChoice"), Content = stack,
                MinWidth = 58, Padding = new Thickness(8, 6, 8, 6), ToolTip = option.DisplayName
            };
            AutomationProperties.SetName(button, option.DisplayName);
            if (option.IsCurrent)
            {
                button.SetResourceReference(ForegroundProperty, "Brush.AccentStrong");
                button.FontWeight = FontWeights.Bold;
                current = button;
            }
            button.Click += (_, _) =>
            {
                CloseMenu(true);
                model.SelectRowEffort(item, option.Value);
            };
            ChoicePanel.Children.Add(button);
        }
        choiceScale = item.Row;
        item.PropertyChanged += ChoiceChanged;
        ChoiceCard.Visibility = Visibility.Visible;
        PositionMenu();
        (current ?? ChoicePanel.Children[0]).Focus();
    }

    private void ChoiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelPickerMemberItem.Row) && menuItem is { } item &&
            (!item.Row.CanPick || !item.Row.SameScale(choiceScale) || item.Row.SelectedIndex != choiceScale?.SelectedIndex))
            CloseMenu(true);
    }

    private void PositionMenu()
    {
        if (menuAnchor is not { IsVisible: true } anchor || LayoutRoot.ActualWidth < 1) return;
        var point = anchor.TranslatePoint(new Point(), LayoutRoot);
        bool catalog = CatalogCard.Visibility == Visibility.Visible;
        var card = catalog ? CatalogCard : ChoiceCard;
        var width = Math.Min(LayoutRoot.ActualWidth - 8, catalog ? 304 : Math.Min(525, ChoicePanel.Children.Count * 78 + 18));
        var above = point.Y - 6;
        var below = LayoutRoot.ActualHeight - point.Y - anchor.ActualHeight - 6;
        card.Width = Math.Max(1, width);
        card.MaxHeight = Math.Min(LayoutRoot.ActualHeight, Math.Max(130, Math.Max(above, below)));
        card.Measure(new Size(card.Width, card.MaxHeight));
        var height = card.DesiredSize.Height;
        Canvas.SetLeft(card, Math.Clamp(catalog ? point.X : point.X - width / 2, 0, Math.Max(0, LayoutRoot.ActualWidth - width)));
        var top = below >= height || below >= above ? point.Y + anchor.ActualHeight + 3 : point.Y - height - 3;
        Canvas.SetTop(card, Math.Clamp(top, 0, Math.Max(0, LayoutRoot.ActualHeight - height)));
    }

    private void CloseMenu(bool restore)
    {
        var anchor = menuAnchor;
        menuAnchor = null;
        if (menuItem is not null) menuItem.PropertyChanged -= ChoiceChanged;
        choiceScale = null;
        menuItem = null;
        if (restore && anchor is { IsVisible: true }) anchor.Focus();
        ChoiceCard.Visibility = CatalogCard.Visibility = Visibility.Collapsed;
        ChoicePanel.Children.Clear();
    }

    internal bool TryDismissMenu()
    {
        if (menuAnchor is null) return false;
        CloseMenu(true);
        return true;
    }

    private void OnPreviewPress(object sender, MouseButtonEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        if (menuAnchor is not null && !ModelPickerPopupHost.IsWithin(CatalogCard, source)
            && !ModelPickerPopupHost.IsWithin(ChoiceCard, source) && !ModelPickerPopupHost.IsWithin(menuAnchor, source))
            args.Handled = TryDismissMenu();
    }

    private void PlayClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ModelEffortTrack { Tone: { } tone } track }) return;
        try
        {
            AudioError.Visibility = Visibility.Collapsed;
            player.Play(tone);
            track.Note.Pulse();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            AudioError.Text = Loc.T("Chat.ModelPicker.PlayError");
            AudioError.Visibility = Visibility.Visible;
        }
    }

    private void OnPopupPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.OemQuestion && Keyboard.Modifiers == ModifierKeys.None && menuAnchor is null && !FriendSearch.IsKeyboardFocused)
        {
            FriendSearch.Focus();
            FriendSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (MoveHandle.IsDragging) { MoveHandle.CancelDrag(); return; }
        if (Mouse.Captured is DependencyObject captured && FindAncestor<ModelEffortTrack>(captured)?.CancelDrag() == true) return;
        if (!TryDismissMenu()) CancelRequested?.Invoke();
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!FillsHost || e.ChangedButton != MouseButton.Left || e.ClickCount != 1
            || FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null
            || FindAncestor<TextBox>(e.OriginalSource as DependencyObject) is not null) return;
        if (Window.GetWindow(this) is Window { WindowState: WindowState.Normal } window)
        {
            try { window.DragMove(); e.Handled = true; }
            catch (InvalidOperationException) { /* The button was released before DragMove. */ }
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter)) return;
        var first = FindFirstFocusableButton(ProviderGroupsList);
        if (first is null) return;
        if (e.Key == Key.Enter && first.Command?.CanExecute(null) == true)
        {
            first.Command.Execute(null);
            CloseMenu(true);
        }
        else first.Focus();
        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private static Button? FindFirstFocusableButton(DependencyObject root)
    {
        if (root is Button { IsEnabled: true, Focusable: true, IsVisible: true } self) return self;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindFirstFocusableButton(VisualTreeHelper.GetChild(root, i)) is { } nested) return nested;
        return null;
    }
}
