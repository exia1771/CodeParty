using System.Windows;
using System.Windows.Input;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Runs a command on a left double-click (e.g. open a conversation in its own window). The
/// parameter defaults to the element's DataContext. Pair it with a keyboard path such as a
/// context menu item; a double-click alone is not reachable by keyboard.
/// </summary>
public static class DoubleClick
{
    public static readonly DependencyProperty CommandProperty = DependencyProperty.RegisterAttached(
        "Command",
        typeof(ICommand),
        typeof(DoubleClick),
        new PropertyMetadata(null, OnCommandChanged));

    public static ICommand? GetCommand(DependencyObject element) => (ICommand?)element.GetValue(CommandProperty);

    public static void SetCommand(DependencyObject element, ICommand? value) => element.SetValue(CommandProperty, value);

    /// <summary>Optional; without it the element's DataContext is passed.</summary>
    public static readonly DependencyProperty ParameterProperty = DependencyProperty.RegisterAttached(
        "Parameter",
        typeof(object),
        typeof(DoubleClick),
        new PropertyMetadata(null));

    public static object? GetParameter(DependencyObject element) => element.GetValue(ParameterProperty);

    public static void SetParameter(DependencyObject element, object? value) => element.SetValue(ParameterProperty, value);

    private static void OnCommandChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not UIElement target)
        {
            return;
        }

        target.PreviewMouseLeftButtonDown -= OnMouseDown;
        if (eventArgs.NewValue is not null)
        {
            target.PreviewMouseLeftButtonDown += OnMouseDown;
        }
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs eventArgs)
    {
        if (eventArgs.ClickCount != 2 || sender is not FrameworkElement element || GetCommand(element) is not { } command)
        {
            return;
        }

        var parameter = DependencyPropertyHelper.GetValueSource(element, ParameterProperty).BaseValueSource == BaseValueSource.Default
            ? element.DataContext
            : GetParameter(element);
        if (command.CanExecute(parameter))
        {
            command.Execute(parameter);
            eventArgs.Handled = true;
        }
    }
}
