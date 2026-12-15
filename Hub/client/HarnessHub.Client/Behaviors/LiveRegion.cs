using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Makes text a live region: screen readers announce its text whenever it changes to something
/// non-empty (errors, "已复制", connection notices), without moving focus. Polite by default;
/// <see cref="IsAssertiveProperty"/> interrupts for problems that block the user.
/// </summary>
public static class LiveRegion
{
    public static readonly DependencyProperty IsLiveProperty = DependencyProperty.RegisterAttached(
        "IsLive",
        typeof(bool),
        typeof(LiveRegion),
        new PropertyMetadata(false, OnIsLiveChanged));

    public static bool GetIsLive(DependencyObject element) => (bool)element.GetValue(IsLiveProperty);

    public static void SetIsLive(DependencyObject element, bool value) => element.SetValue(IsLiveProperty, value);

    public static readonly DependencyProperty IsAssertiveProperty = DependencyProperty.RegisterAttached(
        "IsAssertive",
        typeof(bool),
        typeof(LiveRegion),
        new PropertyMetadata(false));

    public static bool GetIsAssertive(DependencyObject element) => (bool)element.GetValue(IsAssertiveProperty);

    public static void SetIsAssertive(DependencyObject element, bool value) => element.SetValue(IsAssertiveProperty, value);

    private static readonly DependencyProperty IsSubscribedProperty = DependencyProperty.RegisterAttached(
        "IsSubscribed",
        typeof(bool),
        typeof(LiveRegion),
        new PropertyMetadata(false));

    private static readonly DependencyPropertyDescriptor TextDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

    private static readonly DependencyPropertyDescriptor TextBoxDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBox.TextProperty, typeof(TextBox));

    internal static event Action<FrameworkElement>? AnnouncedForTesting;

    private static void OnIsLiveChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not FrameworkElement text || (element is not TextBlock && element is not TextBox))
        {
            return;
        }

        text.Loaded -= OnLoaded;
        text.Unloaded -= OnUnloaded;

        if (eventArgs.NewValue is true)
        {
            AutomationProperties.SetLiveSetting(text, GetIsAssertive(text) ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
            text.Loaded += OnLoaded;
            text.Unloaded += OnUnloaded;
            if (text.IsLoaded)
            {
                Subscribe(text);
            }
        }
        else
        {
            Unsubscribe(text);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement text && GetIsLive(text))
        {
            Subscribe(text);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement text)
        {
            Unsubscribe(text);
        }
    }

    private static void Subscribe(FrameworkElement text)
    {
        if ((bool)text.GetValue(IsSubscribedProperty))
        {
            return;
        }

        AutomationProperties.SetLiveSetting(text, GetIsAssertive(text) ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        (text is TextBox ? TextBoxDescriptor : TextDescriptor).AddValueChanged(text, OnTextChanged);
        text.SetValue(IsSubscribedProperty, true);
    }

    private static void Unsubscribe(FrameworkElement text)
    {
        if (!(bool)text.GetValue(IsSubscribedProperty))
        {
            return;
        }

        (text is TextBox ? TextBoxDescriptor : TextDescriptor).RemoveValueChanged(text, OnTextChanged);
        text.ClearValue(IsSubscribedProperty);
    }

    private static void OnTextChanged(object? sender, EventArgs eventArgs)
    {
        if (sender is not FrameworkElement text
            || !(sender is TextBlock { Text.Length: > 0 } or TextBox { Text.Length: > 0 })
            || !text.IsLoaded
            || IsInHiddenSubtree(text))
        {
            return;
        }

        // The setting may have been flipped to assertive after the element was attached.
        AutomationProperties.SetLiveSetting(text, GetIsAssertive(text) ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        var peer = UIElementAutomationPeer.FromElement(text) ?? UIElementAutomationPeer.CreatePeerForElement(text);
        if (peer is not null)
        {
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            AnnouncedForTesting?.Invoke(text);
        }
    }

    // Check only Visibility.Hidden up the ancestor chain: switched-away cached history lists keep Loaded with
    // Visibility.Hidden, whereas visible-page alerts often use Visibility.Collapsed that binds after Text.
    private static bool IsInHiddenSubtree(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualParent(current))
        {
            if (current is UIElement ui && ui.Visibility == Visibility.Hidden)
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? VisualParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element),
        _ => LogicalTreeHelper.GetParent(element)
    };
}
