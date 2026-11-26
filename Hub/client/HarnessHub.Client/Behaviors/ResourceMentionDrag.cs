using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Resources;

namespace HarnessHub.Client.Behaviors;

/// <summary>Copies a file-tree path into a composer as a resource mention, without moving files.</summary>
public static class ResourceMentionDrag
{
    private const string PathFormat = "HarnessHub.ResourceMention.Path";

    public static readonly DependencyProperty SourcePathProperty = DependencyProperty.RegisterAttached(
        "SourcePath", typeof(string), typeof(ResourceMentionDrag), new PropertyMetadata(null, SourceChanged));

    public static string? GetSourcePath(DependencyObject element) => (string?)element.GetValue(SourcePathProperty);

    public static void SetSourcePath(DependencyObject element, string? value) => element.SetValue(SourcePathProperty, value);

    public static readonly DependencyProperty FolderProperty = DependencyProperty.RegisterAttached(
        "Folder", typeof(string), typeof(ResourceMentionDrag), new PropertyMetadata(null, FolderChanged));

    public static string? GetFolder(DependencyObject element) => (string?)element.GetValue(FolderProperty);

    public static void SetFolder(DependencyObject element, string? value) => element.SetValue(FolderProperty, value);

    private static readonly DependencyProperty OriginProperty = DependencyProperty.RegisterAttached(
        "Origin", typeof(Point?), typeof(ResourceMentionDrag));

    private static void SourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not FrameworkElement row)
        {
            return;
        }

        row.PreviewMouseLeftButtonDown -= OnMouseDown;
        row.PreviewMouseMove -= OnMouseMove;
        row.PreviewMouseLeftButtonUp -= OnMouseUp;
        row.LostMouseCapture -= OnLostMouseCapture;
        row.Unloaded -= OnUnloaded;
        CancelDrag(row);
        if (args.NewValue is string { Length: > 0 })
        {
            row.PreviewMouseLeftButtonDown += OnMouseDown;
            row.PreviewMouseMove += OnMouseMove;
            row.PreviewMouseLeftButtonUp += OnMouseUp;
            row.LostMouseCapture += OnLostMouseCapture;
            row.Unloaded += OnUnloaded;
        }
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (sender is not FrameworkElement row)
        {
            return;
        }

        CancelDrag(row);
        if (args.ClickCount == 1)
        {
            row.SetValue(OriginProperty, args.GetPosition(row));
            // Keep receiving moves if a quick gesture leaves this short row before the next
            // mouse event. Release before entering WPF's native drag/drop loop below.
            var captured = row.CaptureMouse();
            if (!captured)
            {
                row.ClearValue(OriginProperty);
            }
        }
    }

    private static void OnMouseUp(object sender, MouseButtonEventArgs args)
    {
        CancelDrag((FrameworkElement)sender);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs args) => CancelDrag((FrameworkElement)sender);

    private static void OnLostMouseCapture(object sender, MouseEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, sender))
        {
            ((FrameworkElement)sender).ClearValue(OriginProperty);
        }
    }

    private static void CancelDrag(FrameworkElement row)
    {
        row.ClearValue(OriginProperty);
        if (row.IsMouseCaptured)
        {
            row.ReleaseMouseCapture();
        }
    }

    private static void OnMouseMove(object sender, MouseEventArgs args)
    {
        if (sender is not FrameworkElement row || args.LeftButton != MouseButtonState.Pressed
            || row.GetValue(OriginProperty) is not Point origin || GetSourcePath(row) is not { Length: > 0 } path)
        {
            return;
        }

        var position = args.GetPosition(row);
        if (Math.Abs(position.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (row.DataContext is FileNodeViewModel { IsDirectory: true })
        {
            path = path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        }

        var data = new DataObject();
        data.SetData(PathFormat, path);
        CancelDrag(row);
        DragDrop.DoDragDrop(row, data, DragDropEffects.Copy);
        args.Handled = true;
    }

    private static void FolderChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not TextBox composer)
        {
            return;
        }

        composer.PreviewDragEnter -= OnDragEnterOrOver;
        composer.PreviewDragOver -= OnDragEnterOrOver;
        composer.PreviewDrop -= OnDrop;
        if (args.NewValue is string { Length: > 0 })
        {
            composer.AllowDrop = true;
            // A quick drop may only enter the target before the button is released. Accept
            // the custom format immediately, before TextBox's default text-only handler.
            composer.PreviewDragEnter += OnDragEnterOrOver;
            composer.PreviewDragOver += OnDragEnterOrOver;
            composer.PreviewDrop += OnDrop;
        }
    }

    private static void OnDragEnterOrOver(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(PathFormat))
        {
            return;
        }

        args.Effects = TryRelativePath((TextBox)sender, args.Data) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private static void OnDrop(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(PathFormat))
        {
            return;
        }

        args.Handled = true;
        var composer = (TextBox)sender;
        if (TryRelativePath(composer, args.Data) is not { } relative)
        {
            args.Effects = DragDropEffects.None;
            return;
        }

        var caret = composer.GetCharacterIndexFromPoint(args.GetPosition(composer), snapToText: true);
        composer.Select(Math.Max(0, caret), 0);
        MentionPicker.InsertResource(composer, relative);
        args.Effects = DragDropEffects.Copy;
    }

    private static string? TryRelativePath(TextBox composer, IDataObject data)
    {
        if (!composer.IsEnabled || composer.IsReadOnly || ChatInput.GetIsComposing(composer) || GetFolder(composer) is not { Length: > 0 } folder
            || data.GetData(PathFormat) is not string { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            folder = Path.GetFullPath(WorkspaceIndex.MapWslPath(folder));
            path = Path.GetFullPath(path);
            if (WorkspaceIndex.IsPrivatePath(path) || WorkspaceIndex.IsPrivatePath(folder))
            {
                return null;
            }
            var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || relative == ".")
            {
                return null;
            }

            return Path.EndsInDirectorySeparator(path) ? relative.TrimEnd('/') + "/" : relative;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

}
