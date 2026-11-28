using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Resources;

/// <summary>Transient native preview. Remote files are never saved or handed to a shell.</summary>
public sealed class RemoteFilePreviewWindow : Window
{
    public RemoteFilePreviewWindow(string path, byte[] bytes)
    {
        Title = Loc.T("Preview.0194");
        Width = 860; Height = 640; MinWidth = 380; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // Same caption buttons as the other windows instead of the classic title bar (2026-11-08).
        SetResourceReference(StyleProperty, "HubWindow");
        SetResourceReference(BackgroundProperty, "Brush.Surface.ReadingSolid");
        SetResourceReference(ForegroundProperty, "Brush.Text");
        var panel = new DockPanel { Margin = new Thickness(18) };
        var location = new TextBox { Text = path, IsReadOnly = true, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        location.SetResourceReference(ForegroundProperty, "Brush.TextMuted");
        System.Windows.Automation.AutomationProperties.SetName(location, Loc.T("Preview.0195"));
        DockPanel.SetDock(location, Dock.Top); panel.Children.Add(location);
        panel.Children.Add(CreatePreview(bytes));
        Content = panel;
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { Close(); args.Handled = true; } };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private static UIElement CreatePreview(byte[] bytes)
    {
        if (TryImageSize(bytes, out var width, out var height))
        {
            if (width <= 0 || height <= 0 || width > 32_000 || height > 32_000 || (long)width * height > 16_000_000)
                return Notice(Loc.T("Preview.0196"));
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = Math.Min(width, 1600); bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
                return new ScrollViewer { Content = new Image { Source = bitmap, Stretch = Stretch.Uniform,
                    MaxWidth = 1600, MaxHeight = 1600 }, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            }
            catch (Exception exception) when (exception is IOException or NotSupportedException or ArgumentException or InvalidOperationException)
            { return Notice(Loc.T("Preview.0197")); }
        }
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Notice(Loc.T("Preview.0198")); }
        if (text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
            return Notice(Loc.T("Preview.0199"));
        var textbox = new TextBox { Text = text.TrimStart('\uFEFF'), IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 14,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        textbox.SetResourceReference(ForegroundProperty, "Brush.Text");
        System.Windows.Automation.AutomationProperties.SetName(textbox, Loc.T("Preview.0200"));
        return textbox;
    }

    private static TextBlock Notice(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        block.SetResourceReference(ForegroundProperty, "Brush.TextMuted");
        return block;
    }

    // Only inert raster signatures enter the decoder; SVG, HTML and arbitrary extensions never do.
    private static bool TryImageSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length >= 24 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..20]); height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..24]); return true;
        }
        if (bytes.Length >= 10 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..8]); height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..10]);
            if (!ValidGifFrames(bytes, width, height)) width = height = 0;
            return true;
        }
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8) return false;
        for (var offset = 2; offset + 4 < bytes.Length;)
        {
            if (bytes[offset++] != 0xff) return false;
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset + 2 >= bytes.Length) break;
            var marker = bytes[offset++];
            if (marker is 0xd8 or 0xd9 or 0x01 || marker is >= 0xd0 and <= 0xd7) continue;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
            if (length < 2 || offset + length > bytes.Length) return false;
            if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
            {
                if (length < 7) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2)); return true;
            }
            if (marker == 0xda) break;
            offset += length;
        }
        return false;
    }

    private static bool ValidGifFrames(ReadOnlySpan<byte> bytes, int width, int height)
    {
        if (bytes.Length < 13) return false;
        var offset = 13 + ((bytes[10] & 0x80) == 0 ? 0 : 3 * (1 << ((bytes[10] & 7) + 1)));
        long totalPixels = 0;
        var frames = 0;
        while (offset < bytes.Length)
        {
            var marker = bytes[offset++];
            if (marker == 0x3b) return frames > 0;
            if (marker == 0x21) { if (offset >= bytes.Length) return false; offset++; }
            else if (marker == 0x2c)
            {
                if (offset + 9 > bytes.Length) return false;
                var x = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
                var y = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset + 2, 2));
                var frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset + 4, 2));
                var frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset + 6, 2));
                if (frameWidth == 0 || frameHeight == 0 || x + frameWidth > width || y + frameHeight > height
                    || ++frames > 256 || (totalPixels += (long)frameWidth * frameHeight) > 16_000_000) return false;
                var packed = bytes[offset + 8]; offset += 9;
                if ((packed & 0x80) != 0) offset += 3 * (1 << ((packed & 7) + 1));
                if (offset >= bytes.Length) return false;
                offset++; // LZW minimum code size.
            }
            else return false;
            while (true)
            {
                if (offset >= bytes.Length) return false;
                var length = bytes[offset++];
                if (length == 0) break;
                if (offset + length > bytes.Length) return false;
                offset += length;
            }
        }
        return false;
    }
}
