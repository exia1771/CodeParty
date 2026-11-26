using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

/// <summary>
/// See-through previews for screenshots. RenderTargetBitmap cannot capture the DWM acrylic, so the rendered element
/// (whose see-through surfaces are translucent) is composited over a synthetic, already-blurred colourful desktop with
/// an acrylic-like luminosity tint. This approximates the desktop look; it does not replace a real desktop check.
/// </summary>
internal static class LiquidPreview
{
    public static void Save(FrameworkElement element, string directory, string name, bool dark)
    {
        element.UpdateLayout();
        var width = element.ActualWidth + element.Margin.Left + element.Margin.Right;
        var height = element.ActualHeight + element.Margin.Top + element.Margin.Bottom;
        if (width < 1 || height < 1) return;
        var content = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        if (element is Window) content.Render(element);
        else
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                    null, new Rect(element.Margin.Left, element.Margin.Top, element.ActualWidth, element.ActualHeight));
            }
            content.Render(visual);
        }

        var composed = new DrawingVisual();
        using (var context = composed.RenderOpen())
        {
            var area = new Rect(0, 0, width, height);
            context.DrawRectangle(new SolidColorBrush(dark ? Color.FromRgb(0x1D, 0x22, 0x2A) : Color.FromRgb(0xD9, 0xE2, 0xEC)), null, area);
            Blob(context, area, .15, .12, .55, dark ? "#7A3A6FB0" : "#B07FB8F0");
            Blob(context, area, .9, .3, .5, dark ? "#7A7A3F86" : "#A0F2A7C8");
            Blob(context, area, .25, .62, .5, dark ? "#6A2F7A62" : "#A098DDBF");
            Blob(context, area, .85, .86, .45, dark ? "#6A8A6A2E" : "#A0F7D49A");
            // DWM acrylic luminosity / tint (TRANSIENTWINDOW is fairly milky).
            context.DrawRectangle(new SolidColorBrush(dark ? Color.FromArgb(0x99, 0x20, 0x20, 0x20) : Color.FromArgb(0x8C, 0xF3, 0xF3, 0xF3)), null, area);
            context.DrawImage(content, area);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(composed);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static void Blob(DrawingContext context, Rect area, double x, double y, double radius, string color)
    {
        var tint = (Color)ColorConverter.ConvertFromString(color);
        var brush = new RadialGradientBrush(tint, Color.FromArgb(0, tint.R, tint.G, tint.B));
        var r = Math.Max(area.Width, area.Height) * radius;
        context.DrawEllipse(brush, null, new Point(area.Width * x, area.Height * y), r, r);
    }
}
