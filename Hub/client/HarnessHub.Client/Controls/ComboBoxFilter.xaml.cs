using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>Filters generated drop-down rows while keeping the selected value and shared font list intact.</summary>
public partial class ComboBoxFilter : UserControl
{
    public static readonly DependencyProperty IsFilterEnabledProperty = DependencyProperty.RegisterAttached(
        "IsFilterEnabled", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetIsFilterEnabled(DependencyObject element) => (bool)element.GetValue(IsFilterEnabledProperty);
    public static void SetIsFilterEnabled(DependencyObject element, bool value) => element.SetValue(IsFilterEnabledProperty, value);

    public static readonly DependencyProperty IsCandidateProperty = DependencyProperty.RegisterAttached(
        "IsCandidate", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetIsCandidate(DependencyObject element) => (bool)element.GetValue(IsCandidateProperty);
    public static void SetIsCandidate(DependencyObject element, bool value) => element.SetValue(IsCandidateProperty, value);

    private static readonly DependencyPropertyKey HasNoMatchesPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "HasNoMatches", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static readonly DependencyProperty HasNoMatchesProperty = HasNoMatchesPropertyKey.DependencyProperty;
    public static bool GetHasNoMatches(DependencyObject element) => (bool)element.GetValue(HasNoMatchesProperty);

    private static readonly DependencyPropertyKey IsDropDownAbovePropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsDropDownAbove", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static readonly DependencyProperty IsDropDownAboveProperty = IsDropDownAbovePropertyKey.DependencyProperty;
    public static bool GetIsDropDownAbove(DependencyObject element) => (bool)element.GetValue(IsDropDownAboveProperty);

    private readonly List<ComboBoxItem> matches = [];
    private readonly HashSet<ComboBoxItem> hidden = [];
    private ComboBox owner = null!;
    private ComboBoxItem? candidate;
    private FrameworkElement? dropDownFrame;
    private bool composing;

    public ComboBoxFilter() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        owner = (ComboBox)DataContext;
        FontSearchBox.TextChanged += OnTextChanged;
        TextCompositionManager.AddPreviewTextInputStartHandler(FontSearchBox, OnComposition);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(FontSearchBox, OnComposition);
        TextCompositionManager.AddPreviewTextInputHandler(FontSearchBox, OnCompositionEnd);
        owner.PreviewGotKeyboardFocus += KeepSearchFocus;
        owner.ItemContainerGenerator.StatusChanged += OnContainersChanged;
        owner.DropDownOpened += OnOpened;
        owner.DropDownClosed += OnClosed;
        InputManager.Current.PreProcessInput += OnInput;
        if (owner.IsDropDownOpen) OnOpened(owner, EventArgs.Empty);
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        composing = false;
        if (dropDownFrame is null
            && owner.Template.FindName("PART_Popup", owner) is Popup { Child: FrameworkElement frame })
        {
            dropDownFrame = frame;
            frame.LayoutUpdated += OnPopupLayoutUpdated;
        }
        OnPopupLayoutUpdated(sender, args);
        Filter();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsLoaded && owner.IsDropDownOpen) FontSearchBox.Focus();
        });
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (dropDownFrame is { } frame)
        {
            frame.LayoutUpdated -= OnPopupLayoutUpdated;
            dropDownFrame = null;
            owner.SetValue(IsDropDownAbovePropertyKey, false);
        }
        ResetFilter();
        FontSearchBox.Clear();
    }

    private void OnPopupLayoutUpdated(object? sender, EventArgs args)
    {
        if (dropDownFrame is not { } frame || PresentationSource.FromVisual(frame) is null
            || PresentationSource.FromVisual(owner) is null) return;

        var isAbove = frame.PointToScreen(new Point()).Y < owner.PointToScreen(new Point()).Y;
        if (GetIsDropDownAbove(owner) != isAbove) owner.SetValue(IsDropDownAbovePropertyKey, isAbove);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        InputManager.Current.PreProcessInput -= OnInput;
        owner.DropDownOpened -= OnOpened;
        owner.DropDownClosed -= OnClosed;
        owner.PreviewGotKeyboardFocus -= KeepSearchFocus;
        owner.ItemContainerGenerator.StatusChanged -= OnContainersChanged;
        FontSearchBox.TextChanged -= OnTextChanged;
        TextCompositionManager.RemovePreviewTextInputStartHandler(FontSearchBox, OnComposition);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(FontSearchBox, OnComposition);
        TextCompositionManager.RemovePreviewTextInputHandler(FontSearchBox, OnCompositionEnd);
        OnClosed(owner, EventArgs.Empty);
    }

    private void ResetFilter()
    {
        composing = false;
        SetCandidate(null);
        foreach (var item in hidden) item.ClearValue(VisibilityProperty);
        hidden.Clear();
        matches.Clear();
        owner.SetValue(HasNoMatchesPropertyKey, false);
    }

    private void KeepSearchFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (FontSearchBox.IsKeyboardFocused && args.NewFocus is ComboBoxItem) args.Handled = true;
    }

    private void OnContainersChanged(object? sender, EventArgs args)
    {
        if (owner.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated) Filter();
    }

    private void OnComposition(object sender, TextCompositionEventArgs args) =>
        composing = args.TextComposition.CompositionText.Length > 0;

    private void OnCompositionEnd(object sender, TextCompositionEventArgs args)
    {
        if (!composing) return;
        composing = false;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () => { if (IsLoaded) Filter(); });
    }

    private void OnTextChanged(object sender, TextChangedEventArgs args)
    {
        if (!composing) Filter();
    }

    private void Filter()
    {
        if (!owner.IsDropDownOpen) return;
        var query = FontSearchBox.Text.Trim();
        var systemLabel = Loc.T("Settings.FontSystemDefault");
        matches.Clear();
        for (var i = 0; i < owner.Items.Count; i++)
        {
            if (owner.ItemContainerGenerator.ContainerFromIndex(i) is not ComboBoxItem { Content: string name } row)
                continue;

            var label = name.Length == 0 ? systemLabel : name;
            if (!label.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            {
                if (hidden.Add(row)) row.Visibility = Visibility.Collapsed;
                continue;
            }

            if (hidden.Remove(row)) row.ClearValue(VisibilityProperty);
            matches.Add(row);
        }

        owner.SetValue(HasNoMatchesPropertyKey, matches.Count == 0);
        SetCandidate(query.Length == 0 ? matches.Find(row => row.IsSelected) : null);
        if (candidate is null) matches.FirstOrDefault()?.BringIntoView();
    }

    private void SetCandidate(ComboBoxItem? next)
    {
        candidate?.ClearValue(IsCandidateProperty);
        candidate = next;
        if (next is null) return;
        SetIsCandidate(next, true);
        next.BringIntoView();
    }

    private void OnInput(object sender, PreProcessInputEventArgs args)
    {
        if (args.StagingItem.Input is not KeyEventArgs key || key.RoutedEvent != Keyboard.PreviewKeyDownEvent
            || key.Handled || !owner.IsDropDownOpen || !FontSearchBox.IsKeyboardFocused
            || composing || key.Key == Key.ImeProcessed || Keyboard.Modifiers != ModifierKeys.None)
            return;

        switch (key.Key)
        {
            case Key.Down:
            case Key.Up:
                key.Handled = true;
                if (matches.Count == 0) return;
                var step = key.Key == Key.Down ? 1 : -1;
                var index = candidate is null ? (step > 0 ? -1 : matches.Count) : matches.IndexOf(candidate);
                SetCandidate(matches[Math.Clamp(index + step, 0, matches.Count - 1)]);
                return;
            case Key.Enter:
                key.Handled = true;
                if ((candidate ?? matches.FirstOrDefault()) is not { } choice) return;
                owner.SetCurrentValue(Selector.SelectedIndexProperty, owner.ItemContainerGenerator.IndexFromContainer(choice));
                break;
            case Key.Escape:
                key.Handled = true;
                break;
            default:
                return;
        }
        owner.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        owner.Focus();
    }
}
