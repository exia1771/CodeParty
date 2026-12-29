using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

// A CollectionView shared by two pickers would filter both and invalidate the other selection.
public sealed class PickerListViewConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        new ListCollectionView(value as IList ?? ((IEnumerable)value).Cast<object>().ToArray());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

// A symbol face (for example Bookshelf Symbol 7) replaces the letters of its own name with pictograms.
public sealed class FontPreviewConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string { Length: > 0 } name) return Application.Current.FindResource("Font.Ui");
        var face = new Typeface(name);
        return face.TryGetGlyphTypeface(out var glyphs) && glyphs.Symbol
            ? Application.Current.FindResource("Font.Ui") : face.FontFamily;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Filters labeled choices independently of the currently realized rows.</summary>
public partial class ComboBoxFilter : UserControl
{
    public static readonly DependencyProperty IsFilterEnabledProperty = DependencyProperty.RegisterAttached(
        "IsFilterEnabled", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetIsFilterEnabled(DependencyObject element) => (bool)element.GetValue(IsFilterEnabledProperty);
    public static void SetIsFilterEnabled(DependencyObject element, bool value) => element.SetValue(IsFilterEnabledProperty, value);

    public static readonly DependencyProperty SearchHintProperty = DependencyProperty.RegisterAttached(
        "SearchHint", typeof(string), typeof(ComboBoxFilter));

    public static string? GetSearchHint(DependencyObject element) => (string?)element.GetValue(SearchHintProperty);
    public static void SetSearchHint(DependencyObject element, string? value) => element.SetValue(SearchHintProperty, value);

    public static readonly DependencyProperty IsFontPickerProperty = DependencyProperty.RegisterAttached(
        "IsFontPicker", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetIsFontPicker(DependencyObject element) => (bool)element.GetValue(IsFontPickerProperty);
    public static void SetIsFontPicker(DependencyObject element, bool value) => element.SetValue(IsFontPickerProperty, value);

    public static readonly DependencyProperty IsCandidateProperty = DependencyProperty.RegisterAttached(
        "IsCandidate", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetIsCandidate(DependencyObject element) => (bool)element.GetValue(IsCandidateProperty);
    public static void SetIsCandidate(DependencyObject element, bool value) => element.SetValue(IsCandidateProperty, value);

    private static readonly DependencyPropertyKey HasNoMatchesPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "HasNoMatches", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static readonly DependencyProperty HasNoMatchesProperty = HasNoMatchesPropertyKey.DependencyProperty;
    public static bool GetHasNoMatches(DependencyObject element) => (bool)element.GetValue(HasNoMatchesProperty);

    public static readonly DependencyProperty HideSelectionProperty = DependencyProperty.RegisterAttached(
        "HideSelection", typeof(bool), typeof(ComboBoxFilter), new PropertyMetadata(false));

    public static bool GetHideSelection(DependencyObject element) => (bool)element.GetValue(HideSelectionProperty);

    private int candidateIndex = -1;
    private ComboBox owner = null!;
    private ComboBoxItem? candidate;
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
        if (FontSearchBox.Text.Length > 0) FontSearchBox.Clear();
        else Filter();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsLoaded && owner.IsDropDownOpen) FontSearchBox.Focus();
        });
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        ResetFilter();
        FontSearchBox.Clear();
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
        SetCandidate(-1);
        if (owner.Items.Filter is not null) owner.Items.Filter = null;
        owner.ClearValue(HideSelectionProperty);
        owner.SetValue(HasNoMatchesPropertyKey, false);
    }

    private void KeepSearchFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (FontSearchBox.IsKeyboardFocused && args.NewFocus is ComboBoxItem) args.Handled = true;
    }

    private void OnContainersChanged(object? sender, EventArgs args)
    {
        if (owner.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated) UpdateCandidateRow();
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
        var emptyLabel = GetIsFontPicker(owner) ? Loc.T("Settings.FontSystemDefault") : string.Empty;
        bool Matches(object item) => (item.ToString() is { Length: > 0 } name ? name : emptyLabel)
            .Contains(query, StringComparison.CurrentCultureIgnoreCase);

        // Keep the saved selection in the view even when it does not match. Only hide its row,
        // otherwise ComboBox clears SelectedItem and writes back through the two-way binding.
        var selected = owner.SelectedItem;
        var hide = selected is not null && !Matches(selected);
        owner.SetValue(HideSelectionProperty, hide);
        if (query.Length > 0)
            owner.Items.Filter = item => Equals(item, selected) || Matches(item);
        else if (owner.Items.Filter is not null)
            owner.Items.Filter = null;

        owner.SetValue(HasNoMatchesPropertyKey, owner.Items.Count == (hide ? 1 : 0));
        SetCandidate(query.Length == 0 ? owner.SelectedIndex : -1);
        if (candidateIndex < 0 && owner.Template.FindName("DropScroll", owner) is ScrollViewer scroll)
            scroll.ScrollToTop();
    }

    private void SetCandidate(int index)
    {
        candidateIndex = index;
        if (index >= 0 && owner.Template.FindName("ItemsPresenter", owner) is ItemsPresenter presenter
            && VisualTreeHelper.GetChildrenCount(presenter) > 0
            && VisualTreeHelper.GetChild(presenter, 0) is VirtualizingPanel panel)
            panel.BringIndexIntoViewPublic(index);
        UpdateCandidateRow();
    }

    private void UpdateCandidateRow()
    {
        var next = candidateIndex < 0 ? null : owner.ItemContainerGenerator.ContainerFromIndex(candidateIndex) as ComboBoxItem;
        if (candidate == next) return;
        candidate?.ClearValue(IsCandidateProperty);
        candidate = next;
        if (next is not null) SetIsCandidate(next, true);
    }

    private int NextIndex(int step)
    {
        var index = candidateIndex < 0 && step < 0 ? owner.Items.Count - 1 : candidateIndex + step;
        if (GetHideSelection(owner) && index == owner.SelectedIndex) index += step;
        return index >= 0 && index < owner.Items.Count ? index : candidateIndex;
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
                SetCandidate(NextIndex(key.Key == Key.Down ? 1 : -1));
                return;
            case Key.Enter:
                key.Handled = true;
                var index = candidateIndex < 0 ? NextIndex(1) : candidateIndex;
                if (index < 0) return;
                owner.SetCurrentValue(Selector.SelectedIndexProperty, index);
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
