using System.Runtime.CompilerServices;
using System.Windows;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Gives an element (and everything inside it) a local palette: <c>ScopedPalette.Key="Palette.Mine"</c> looks up a
/// ResourceDictionary resource of that key in the current theme and copies its brushes into the element's own
/// resources, so DynamicResource / SetResourceReference lookups beneath it (Markdown, code, tables, mentions, links)
/// resolve to the scoped colors. It follows theme changes; clearing the key restores the inherited palette.
/// Used for the filled "我" bubble, whose white text needs inverted colors inside.
/// </summary>
public static class ScopedPalette
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(ScopedPalette), new PropertyMetadata(null, OnKeyChanged));

    /// <summary>Holds the looked-up dictionary through a resource reference, so a theme swap re-runs the copy.</summary>
    private static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(object), typeof(ScopedPalette), new PropertyMetadata(null, OnSourceChanged));

    /// <summary>
    /// Every filled bubble used to build its own copy on each IsMine change. A palette dictionary is
    /// immutable once loaded, so one copy per theme palette can be shared by all of them (P7).
    /// </summary>
    private static readonly ConditionalWeakTable<ResourceDictionary, ResourceDictionary> Copies = new();
    private static readonly ResourceDictionary Empty = new();

    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    private static void OnKeyChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        if (args.NewValue is string key && key.Length > 0)
        {
            element.SetResourceReference(SourceProperty, key);
        }
        else
        {
            element.ClearValue(SourceProperty);
            Apply(element, null);
        }
    }

    private static void OnSourceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is FrameworkElement element)
        {
            Apply(element, args.NewValue as ResourceDictionary);
        }
    }

    private static void Apply(FrameworkElement element, ResourceDictionary? palette)
    {
        // A shared dictionary per palette: replacing Resources makes every dynamic reference underneath re-resolve,
        // without rebuilding dozens of brush entries for each message bubble.
        element.Resources = palette is null ? Empty : Copies.GetValue(palette, source =>
        {
            var local = new ResourceDictionary();
            foreach (var key in source.Keys)
            {
                local[key] = source[key];
            }

            return local;
        });
    }
}
