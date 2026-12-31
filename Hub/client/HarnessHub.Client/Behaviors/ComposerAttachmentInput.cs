using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Gets pictures and files into a composer: Ctrl+V of a bitmap or copied files on the input box, and drag
/// and drop anywhere on the conversation. Long text may become a restorable text attachment; ordinary text paste is untouched, and
/// the resource tree's own @-mention drags pass through. The drop target shows <see cref="IsDragActiveProperty"/>
/// so the view can draw a highlight. Keyboard: a focused chip is removed with Delete / Backspace.
/// </summary>
public static class ComposerAttachmentInput
{
    internal static string[] PickFiles(Window owner)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("Chat.Composer.AttachFile"),
            Multiselect = true,
            CheckFileExists = true
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileNames : [];
    }

    // ---- Paste on the input box --------------------------------------------------------------------

    public static readonly DependencyProperty PasteTargetProperty = DependencyProperty.RegisterAttached(
        "PasteTarget", typeof(ComposerAttachmentsViewModel), typeof(ComposerAttachmentInput), new PropertyMetadata(null, OnPasteTargetChanged));

    public static ComposerAttachmentsViewModel? GetPasteTarget(DependencyObject element) => (ComposerAttachmentsViewModel?)element.GetValue(PasteTargetProperty);

    public static void SetPasteTarget(DependencyObject element, ComposerAttachmentsViewModel? value) => element.SetValue(PasteTargetProperty, value);

    public static readonly DependencyProperty PasteSettingsProperty = DependencyProperty.RegisterAttached(
        "PasteSettings", typeof(SettingsViewModel), typeof(ComposerAttachmentInput), new PropertyMetadata(null));

    public static SettingsViewModel? GetPasteSettings(DependencyObject element) => (SettingsViewModel?)element.GetValue(PasteSettingsProperty);
    public static void SetPasteSettings(DependencyObject element, SettingsViewModel? value) => element.SetValue(PasteSettingsProperty, value);

    /// <summary>False while the conversation is read-only: nothing is attached, the drop shows "not allowed".</summary>
    public static readonly DependencyProperty CanAttachProperty = DependencyProperty.RegisterAttached(
        "CanAttach", typeof(bool), typeof(ComposerAttachmentInput), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetCanAttach(DependencyObject element) => (bool)element.GetValue(CanAttachProperty);

    public static void SetCanAttach(DependencyObject element, bool value) => element.SetValue(CanAttachProperty, value);

    private static void OnPasteTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not TextBox box) return;
        CommandManager.RemovePreviewExecutedHandler(box, OnPreviewExecuted);
        CommandManager.RemovePreviewCanExecuteHandler(box, OnPreviewCanExecute);
        DataObject.RemovePastingHandler(box, OnPasting);
        if (eventArgs.NewValue is null) return;
        CommandManager.AddPreviewExecutedHandler(box, OnPreviewExecuted);
        CommandManager.AddPreviewCanExecuteHandler(box, OnPreviewCanExecute);
        DataObject.AddPastingHandler(box, OnPasting);
    }

    private static void OnPreviewCanExecute(object sender, CanExecuteRoutedEventArgs args)
    {
        // TextBox only enables Paste for text; enable it for a bitmap or copied files too.
        if (args.Command != ApplicationCommands.Paste || sender is not TextBox box || !Accepts(box)) return;
        // One quick look only: this runs on every command requery.
        if (ReadClipboard(attempts: 1) is { HasText: false, HasAttachable: true })
        {
            args.CanExecute = true;
            args.Handled = true;
        }
    }

    private static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs args)
    {
        if (args.Command != ApplicationCommands.Paste || sender is not TextBox box || !Accepts(box) || GetPasteTarget(box) is not { } target) return;
        var clip = ReadClipboard();
        if (clip.HasText || !clip.HasAttachable || clip.Data is null) return;
        args.Handled = PasteData(target, clip.Data, GetPasteSettings(box)) > 0;
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs args)
    {
        if (args.IsDragDrop || sender is not TextBox box || !Accepts(box) || GetPasteTarget(box) is not { } target) return;
        try
        {
            if ((args.DataObject.GetDataPresent(DataFormats.UnicodeText) || args.DataObject.GetDataPresent(DataFormats.Text))
                && PasteData(target, args.DataObject, GetPasteSettings(box)) > 0)
                args.CancelCommand();
        }
        catch (Exception exception) when (exception is ExternalException or COMException) { }
    }

    /// <summary>Same attachment rule as Ctrl+V on the composer; 0 leaves ordinary text paste to the editor.</summary>
    public static int PasteFromClipboard(ComposerAttachmentsViewModel target, SettingsViewModel? settings = null)
    {
        var clip = ReadClipboard();
        return clip.Data is null ? 0 : PasteData(target, clip.Data, settings);
    }

    private static bool Accepts(TextBox box) =>
        box.IsEnabled && !box.IsReadOnly && GetCanAttach(box) && !ChatInput.GetIsComposing(box);

    private readonly record struct Clip(IDataObject? Data, bool HasText, bool HasAttachable);

    private static Clip ReadClipboard(int attempts = 3)
    {
        // Another process may hold the clipboard for a moment; a failed read pastes nothing rather than crashing.
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data is null) return default;
                var hasText = data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text);
                return new Clip(data, hasText, IsAttachable(data));
            }
            catch (Exception exception) when (exception is ExternalException or COMException)
            {
                if (attempt + 1 < attempts) Thread.Sleep(20);
            }
        }

        return default;
    }

    // ---- Drop anywhere on the conversation ---------------------------------------------------------

    public static readonly DependencyProperty DropTargetProperty = DependencyProperty.RegisterAttached(
        "DropTarget", typeof(ComposerAttachmentsViewModel), typeof(ComposerAttachmentInput), new PropertyMetadata(null, OnDropTargetChanged));

    public static ComposerAttachmentsViewModel? GetDropTarget(DependencyObject element) => (ComposerAttachmentsViewModel?)element.GetValue(DropTargetProperty);

    public static void SetDropTarget(DependencyObject element, ComposerAttachmentsViewModel? value) => element.SetValue(DropTargetProperty, value);

    /// <summary>Gets keyboard focus after a drop (the input box), so the user can type a caption and send.</summary>
    public static readonly DependencyProperty FocusAfterDropProperty = DependencyProperty.RegisterAttached(
        "FocusAfterDrop", typeof(IInputElement), typeof(ComposerAttachmentInput), new PropertyMetadata(null));

    public static IInputElement? GetFocusAfterDrop(DependencyObject element) => (IInputElement?)element.GetValue(FocusAfterDropProperty);

    public static void SetFocusAfterDrop(DependencyObject element, IInputElement? value) => element.SetValue(FocusAfterDropProperty, value);

    private static readonly DependencyPropertyKey IsDragActivePropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsDragActive", typeof(bool), typeof(ComposerAttachmentInput), new PropertyMetadata(false));

    /// <summary>True while files or a picture are dragged over the drop target (draw the drop highlight).</summary>
    public static readonly DependencyProperty IsDragActiveProperty = IsDragActivePropertyKey.DependencyProperty;

    public static bool GetIsDragActive(DependencyObject element) => (bool)element.GetValue(IsDragActiveProperty);

    private static void OnDropTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not UIElement target) return;
        target.PreviewDragEnter -= OnPreviewDragOver;
        target.PreviewDragOver -= OnPreviewDragOver;
        target.PreviewDragLeave -= OnPreviewDragLeave;
        target.PreviewDrop -= OnPreviewDrop;
        target.SetValue(IsDragActivePropertyKey, false);
        if (eventArgs.NewValue is null) return;
        target.AllowDrop = true;
        target.PreviewDragEnter += OnPreviewDragOver;
        target.PreviewDragOver += OnPreviewDragOver;
        target.PreviewDragLeave += OnPreviewDragLeave;
        target.PreviewDrop += OnPreviewDrop;
    }

    private static void OnPreviewDragOver(object sender, DragEventArgs args)
    {
        var element = (UIElement)sender;
        if (!IsAttachable(args.Data)) return;
        var allowed = GetDropTarget(element) is not null && GetCanAttach(element);
        args.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        element.SetValue(IsDragActivePropertyKey, allowed);
        args.Handled = true;
    }

    private static void OnPreviewDragLeave(object sender, DragEventArgs args)
    {
        // DragLeave is also raised when the pointer moves between children of the target, and the args
        // can still report the last in-target point after the drag left the window or was cancelled.
        // Testing that point left the highlight stuck (2026-11-09 Exia). Always clear here; a following
        // DragEnter/Over inside the target raises it again in the same input step.
        if (sender is UIElement element)
        {
            element.SetValue(IsDragActivePropertyKey, false);
        }
    }

    private static void OnPreviewDrop(object sender, DragEventArgs args)
    {
        var element = (UIElement)sender;
        element.SetValue(IsDragActivePropertyKey, false);
        if (!IsAttachable(args.Data)) return;
        args.Handled = true;
        if (GetDropTarget(element) is not { } target || !GetCanAttach(element))
        {
            args.Effects = DragDropEffects.None;
            return;
        }

        args.Effects = Add(target, args.Data) > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        if (GetFocusAfterDrop(element) is { } focus)
        {
            element.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => focus.Focus());
        }
    }

    // ---- Shared: what counts and how it is added ---------------------------------------------------

    private const string VirtualFileNames = "FileGroupDescriptorW";
    private const string VirtualFileContents = "FileContents";
    private static readonly string[] PngFormats = ["PNG", "image/png"];

    public static bool IsAttachable(IDataObject data)
    {
        try
        {
            return data.GetDataPresent(DataFormats.FileDrop)
                || (data.GetDataPresent(VirtualFileNames) && data.GetDataPresent(VirtualFileContents))
                || PngFormats.Any(data.GetDataPresent)
                || data.GetDataPresent(DataFormats.Bitmap);
        }
        catch (Exception exception) when (exception is ExternalException or COMException)
        {
            return false;
        }
    }

    /// <summary>Text takes precedence over other clipboard formats; large text can be staged as a file.</summary>
    public static int PasteData(ComposerAttachmentsViewModel target, IDataObject data, SettingsViewModel? settings = null)
    {
        try
        {
            if (!data.GetDataPresent(DataFormats.UnicodeText) && !data.GetDataPresent(DataFormats.Text)) return Add(target, data);
            if (settings?.AttachLongPastes == false) return 0;
            var text = data.GetData(DataFormats.UnicodeText) as string ?? data.GetData(DataFormats.Text) as string;
            if (string.IsNullOrEmpty(text)) return 0;
            if (text.Length <= (settings?.PasteCharacterLimit ?? 1000) && ComposerAttachmentsViewModel.CountLines(text) <= (settings?.PasteLineLimit ?? 50)) return 0;
            return target.AddPastedText(text) is not null ? 1 : 0;
        }
        catch (Exception exception) when (exception is ExternalException or COMException)
        {
            return 0; // The normal TextBox paste path may still succeed.
        }
    }

    /// <summary>Copied / dropped files first, then a dragged browser picture, then raw picture data.</summary>
    public static int Add(ComposerAttachmentsViewModel target, IDataObject data)
    {
        try
        {
            if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            {
                return target.AddFiles(paths).Count;
            }

            if (data.GetDataPresent(VirtualFileContents) && ReadBytes(data.GetData(VirtualFileContents)) is { Length: > 0 } contents
                && ComposerAttachmentReader.Sniff(contents) is not null)
            {
                var name = VirtualFileName(data) ?? ComposerAttachmentReader.PastedName();
                return target.AddImageBytes(contents, name) is not null ? 1 : 0;
            }

            foreach (var format in PngFormats)
            {
                if (data.GetDataPresent(format) && ReadBytes(data.GetData(format)) is { Length: > 0 } png
                    && ComposerAttachmentReader.Sniff(png) is not null)
                    return target.AddImageBytes(png, ComposerAttachmentReader.PastedName()) is not null ? 1 : 0;
            }

            if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            {
                // Clipboard bitmaps are interop-backed; copy into a frozen bitmap the encoder can use off the UI thread.
                var copy = new WriteableBitmap(bitmap);
                copy.Freeze();
                return target.AddBitmap(copy, ComposerAttachmentReader.PastedName()) is not null ? 1 : 0;
            }
        }
        catch (Exception exception) when (exception is ExternalException or COMException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            target.Notice = Loc.T("Ui.0002");
        }

        return 0;
    }

    private static byte[]? ReadBytes(object? value) => value switch
    {
        MemoryStream memory => memory.ToArray(),
        Stream stream => Copy(stream),
        byte[] bytes => bytes,
        _ => null
    };

    private static byte[] Copy(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>First name in a FILEGROUPDESCRIPTORW (cItems, then 592-byte descriptors with the name at offset 72).</summary>
    private static string? VirtualFileName(IDataObject data)
    {
        if (ReadBytes(data.GetData(VirtualFileNames)) is not { Length: >= 4 + 592 } bytes || BitConverter.ToInt32(bytes, 0) < 1) return null;
        var name = Encoding.Unicode.GetString(bytes, 4 + 72, 520);
        var end = name.IndexOf('\0');
        name = end >= 0 ? name[..end] : name;
        return name.Length > 0 ? Path.GetFileName(name) : null;
    }

    // ---- Keyboard on a chip ------------------------------------------------------------------------

    /// <summary>On a chip: Delete / Backspace removes it and focus moves to the next chip, or back to the input box.</summary>
    public static readonly DependencyProperty RemoveKeysProperty = DependencyProperty.RegisterAttached(
        "RemoveKeys", typeof(bool), typeof(ComposerAttachmentInput), new PropertyMetadata(false, OnRemoveKeysChanged));

    public static bool GetRemoveKeys(DependencyObject element) => (bool)element.GetValue(RemoveKeysProperty);

    public static void SetRemoveKeys(DependencyObject element, bool value) => element.SetValue(RemoveKeysProperty, value);

    /// <summary>On the chips' ItemsControl: where focus goes when the last chip is removed.</summary>
    public static readonly DependencyProperty ReturnFocusProperty = DependencyProperty.RegisterAttached(
        "ReturnFocus", typeof(IInputElement), typeof(ComposerAttachmentInput), new PropertyMetadata(null));

    public static IInputElement? GetReturnFocus(DependencyObject element) => (IInputElement?)element.GetValue(ReturnFocusProperty);

    public static void SetReturnFocus(DependencyObject element, IInputElement? value) => element.SetValue(ReturnFocusProperty, value);

    private static void OnRemoveKeysChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not UIElement chip) return;
        chip.PreviewKeyDown -= OnChipKeyDown;
        if (eventArgs.NewValue is true) chip.PreviewKeyDown += OnChipKeyDown;
    }

    private static void OnChipKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Delete or Key.Back) || sender is not FrameworkElement { DataContext: ComposerAttachmentViewModel item } chip) return;
        args.Handled = true;
        RemoveAndRefocus(chip, item);
    }

    /// <summary>Removes the chip's item and keeps the keyboard in the composer area.</summary>
    public static void RemoveAndRefocus(FrameworkElement chip, ComposerAttachmentViewModel item)
    {
        var list = FindItemsControl(chip);
        var index = list?.Items.IndexOf(item) ?? -1;
        if (item.RemoveCommand.CanExecute(null)) item.RemoveCommand.Execute(null);
        if (list is null) return;
        list.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (list.Items.Count > 0)
            {
                var next = Math.Clamp(index, 0, list.Items.Count - 1);
                if (list.ItemContainerGenerator.ContainerFromIndex(next) is DependencyObject container && FirstFocusable(container) is { } target)
                {
                    target.Focus();
                    return;
                }
            }

            GetReturnFocus(list)?.Focus();
        });
    }

    private static ItemsControl? FindItemsControl(DependencyObject element)
    {
        for (var current = element; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is ItemsControl items && GetReturnFocus(items) is not null) return items;
        }

        return null;
    }

    private static UIElement? FirstFocusable(DependencyObject parent)
    {
        if (parent is UIElement { Focusable: true, IsVisible: true } self && GetRemoveKeys(self)) return self;
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FirstFocusable(System.Windows.Media.VisualTreeHelper.GetChild(parent, index)) is { } found) return found;
        }

        return null;
    }
}
