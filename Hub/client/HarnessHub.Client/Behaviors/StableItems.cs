using System.Collections;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.Behaviors;

/// <summary>An item that keeps its on-screen row across refreshes when a newer snapshot carries the same key.</summary>
public interface IStableItem
{
    string StableKey { get; }

    /// <summary>Takes over view state (expanded, …) from the row it replaces.</summary>
    void CarryFrom(object previous) { }

    /// <summary>For <see cref="StableItems.InPlaceSourceProperty"/>: the previous row shows exactly the same, so it is kept as it is.</summary>
    bool SameContent(object previous) => false;
}

/// <summary>
/// <c>StableItems.Source="{Binding Rows}"</c> on an ItemsControl, in place of ItemsSource, for read models that are rebuilt
/// immutably on every poll. Rows are matched by <see cref="IStableItem.StableKey"/>: a matched row keeps its container and its
/// visual tree (the item template is applied through a <see cref="ContentPresenter"/>, which reuses the tree when only the
/// content changes), so a refresh updates values in place: gauges glide from the old value instead of refilling from zero,
/// running animations and scroll offsets stay, and nothing is rebuilt for a frame (2026-11-07 user: 全景刷新闪屏).
/// New keys are inserted, gone keys removed, moves are moves. Item containers' DataContext is the slot; the template content's
/// DataContext is the item itself, so bindings and code inside the template are unchanged.
/// </summary>
public static class StableItems
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(IEnumerable), typeof(StableItems), new PropertyMetadata(null, OnSourceChanged));

    public static IEnumerable? GetSource(DependencyObject element) => (IEnumerable?)element.GetValue(SourceProperty);
    public static void SetSource(DependencyObject element, IEnumerable? value) => element.SetValue(SourceProperty, value);

    /// <summary>
    /// For lists whose item containers bind to the item itself (ListBoxItem styles, event setters): the items stay the
    /// ItemsSource. A row whose key and content are unchanged keeps its old instance and container; a changed row is
    /// replaced alone; new and gone rows are inserted / removed. Nothing is reset, so the scroll offset and the realized rows stay.
    /// </summary>
    public static readonly DependencyProperty InPlaceSourceProperty = DependencyProperty.RegisterAttached(
        "InPlaceSource", typeof(IEnumerable), typeof(StableItems), new PropertyMetadata(null, OnInPlaceSourceChanged));

    public static IEnumerable? GetInPlaceSource(DependencyObject element) => (IEnumerable?)element.GetValue(InPlaceSourceProperty);
    public static void SetInPlaceSource(DependencyObject element, IEnumerable? value) => element.SetValue(InPlaceSourceProperty, value);

    private static readonly DependencyProperty RowsProperty = DependencyProperty.RegisterAttached(
        "Rows", typeof(ObservableCollection<object>), typeof(StableItems));

    private static void OnInPlaceSourceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ItemsControl items) return;
        if (items.GetValue(RowsProperty) is not ObservableCollection<object> rows)
        {
            rows = [];
            items.SetValue(RowsProperty, rows);
            items.ItemsSource = rows;
        }
        var next = (args.NewValue as IEnumerable)?.Cast<object>().ToArray() ?? [];
        for (var index = 0; index < next.Length; index++)
        {
            var item = next[index];
            var key = KeyOf(item, index);
            var found = -1;
            for (var at = index; at < rows.Count; at++)
            {
                if (KeyOf(rows[at], at) == key) { found = at; break; }
            }
            if (found < 0) { rows.Insert(index, item); continue; }
            if (found != index) rows.Move(found, index);
            var existing = rows[index];
            if (!ReferenceEquals(existing, item) && !(item is IStableItem stable && existing.GetType() == item.GetType() && stable.SameContent(existing)))
                rows[index] = item;
        }
        while (rows.Count > next.Length) rows.RemoveAt(rows.Count - 1);
    }

    private static readonly DependencyProperty SlotsProperty = DependencyProperty.RegisterAttached(
        "Slots", typeof(ObservableCollection<StableSlot>), typeof(StableItems));

    private static readonly DependencyProperty InnerTemplateProperty = DependencyProperty.RegisterAttached(
        "InnerTemplate", typeof(DataTemplate), typeof(StableItems));

    private static void OnSourceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ItemsControl items) return;
        if (items.GetValue(SlotsProperty) is not ObservableCollection<StableSlot> slots)
        {
            slots = [];
            items.SetValue(SlotsProperty, slots);
            items.ItemsSource = slots;
        }
        Wrap(items);
        Sync(slots, (args.NewValue as IEnumerable)?.Cast<object>().ToArray() ?? []);
    }

    /// <summary>Applies the declared item template to the slot's item through a ContentPresenter (once; the template may be set after Source).</summary>
    private static void Wrap(ItemsControl items)
    {
        var declared = items.ItemTemplate;
        if (declared is null || ReferenceEquals(declared, items.GetValue(InnerTemplateProperty)) || declared.VisualTree?.Type == typeof(StableSlotPresenter))
        {
            if (declared is null) items.Dispatcher.BeginInvoke(() => { if (items.ItemTemplate is not null) Wrap(items); });
            return;
        }
        items.SetValue(InnerTemplateProperty, declared);
        var presenter = new FrameworkElementFactory(typeof(StableSlotPresenter));
        presenter.SetBinding(ContentPresenter.ContentProperty, new Binding(nameof(StableSlot.Item)));
        presenter.SetValue(ContentPresenter.ContentTemplateProperty, declared);
        var wrapper = new DataTemplate(typeof(StableSlot)) { VisualTree = presenter };
        wrapper.Seal();
        items.ItemTemplate = wrapper;
    }

    internal static void Sync(ObservableCollection<StableSlot> slots, IReadOnlyList<object> next)
    {
        for (var index = 0; index < next.Count; index++)
        {
            var item = next[index];
            var key = KeyOf(item, index);
            var found = -1;
            for (var at = index; at < slots.Count; at++)
            {
                if (slots[at].Key == key) { found = at; break; }
            }
            if (found < 0)
            {
                slots.Insert(index, new StableSlot(key, item));
                continue;
            }
            if (found != index) slots.Move(found, index);
            var slot = slots[index];
            if (!ReferenceEquals(slot.Item, item))
            {
                if (item is IStableItem stable && slot.Item.GetType() == item.GetType()) stable.CarryFrom(slot.Item);
                slot.Item = item;
            }
        }
        while (slots.Count > next.Count) slots.RemoveAt(slots.Count - 1);
    }

    private static string KeyOf(object item, int index) => item is IStableItem stable ? item.GetType().Name + "|" + stable.StableKey : "#" + index;
}

/// <summary>Holds one keyed row; only <see cref="Item"/> changes on refresh.</summary>
public sealed class StableSlot(string key, object item) : ObservableObject
{
    private object item = item;

    public string Key { get; } = key;

    public object Item
    {
        get => item;
        set => SetProperty(ref item, value);
    }
}

/// <summary>Marks the wrapper so a re-applied style or template is not wrapped twice.</summary>
public sealed class StableSlotPresenter : ContentPresenter;
