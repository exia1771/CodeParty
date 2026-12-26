using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Views.Settings;

/// <summary>The same theme choices in the quick flyout and the full settings window.</summary>
public partial class ThemeSelector : UserControl
{
    public static readonly DependencyProperty ShowPreviewsProperty = DependencyProperty.Register(
        nameof(ShowPreviews), typeof(bool), typeof(ThemeSelector),
        new PropertyMetadata(false, (d, _) => ((ThemeSelector)d).ArrangeChoices()));

    public bool ShowPreviews
    {
        get => (bool)GetValue(ShowPreviewsProperty);
        set => SetValue(ShowPreviewsProperty, value);
    }

    public ThemeSelector() => InitializeComponent();

    private void ArrangeChoices()
    {
        Choices.Children.Remove(SystemOption);
        Choices.Children.Insert(ShowPreviews ? 2 : 0, SystemOption);
        if (!ShowPreviews) return;
        LightOption.Tag = Thumbnails.Light;
        DarkOption.Tag = Thumbnails.Dark;
        SystemOption.Tag = Thumbnails.System;
    }

    // Fixed examples of both palettes, independent of the user's active resources and chat data.
    private static class Thumbnails
    {
        public static readonly DrawingImage Light = Render(false);
        public static readonly DrawingImage Dark = Render(true);
        public static readonly DrawingImage System = Render(null);

        private static DrawingImage Render(bool? dark)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, 200, 108), 7, 7));
                Draw(dc, dark == true);
                if (dark == null)
                {
                    dc.PushClip(Geometry.Parse("M 124 0 H 200 V 108 H 76 Z"));
                    Draw(dc, true);
                    dc.Pop();
                }
                dc.Pop();
            }
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static void Draw(DrawingContext dc, bool dark)
        {
            SolidColorBrush Ink(uint light, uint night)
            {
                uint rgb = dark ? night : light;
                return new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            }
            void Box(Brush b, int x, int y, int w, int h, int r = 0) =>
                dc.DrawRoundedRectangle(b, null, new Rect(x, y, w, h), r, r);
            void Circle(Brush b, int x, int y, int r) => dc.DrawEllipse(b, null, new Point(x, y), r, r);

            var edge = Ink(0xDFE6DD, 0x3A4941);
            var muted = Ink(0xA8B6AD, 0x718379);
            var accent = Ink(0x286653, 0x76AD99);
            var lilac = Ink(0xB197C4, 0xA893BC);
            var jade = Ink(0x8FBAAA, 0x70A294);
            Box(Ink(0xFAFBF9, 0x1D211E), 0, 0, 200, 108);
            Box(Ink(0xEDF0EB, 0x171D1B), 0, 0, 26, 108);
            Box(edge, 26, 0, 1, 108);
            Box(edge, 27, 19, 173, 1);
            Box(Ink(0x3166C8, 0x3166C8), 7, 6, 12, 12, 4);
            var white = new Pen(Brushes.White, 1.15);
            dc.DrawGeometry(null, white, Geometry.Parse("M 11 10 L 9 12 11 14 M 15 10 L 17 12 15 14 M 14 9 L 12 15"));
            Box(edge, 4, 24, 18, 17, 4);
            Box(accent, 4, 28, 2, 9, 1);
            Circle(lilac, 13, 32, 5);
            Circle(jade, 13, 51, 5);
            Circle(Ink(0xEBB893, 0xBA866A), 13, 69, 5);
            Box(muted, 8, 98, 10, 3, 1);
            Box(Ink(0x45564D, 0xC8DAD0), 37, 8, 33, 4, 2);
            for (int x = 178; x <= 188; x += 5) Circle(muted, x, 10, 1);
            Circle(lilac, 43, 34, 5);
            Box(Ink(0xF1E7F3, 0x473D50), 53, 27, 84, 14, 5);
            Box(lilac, 59, 33, 43, 3, 1);
            Box(lilac, 105, 33, 16, 3, 1);
            Circle(jade, 43, 52, 5);
            Box(Ink(0xE7F3F2, 0x335851), 53, 45, 105, 14, 5);
            Box(jade, 59, 51, 25, 3, 1);
            Box(jade, 87, 51, 56, 3, 1);
            Box(Ink(0xE3F0E9, 0x203A30), 122, 63, 66, 13, 5);
            Box(jade, 130, 68, 49, 3, 1);
            dc.DrawRoundedRectangle(Ink(0xFFFFFF, 0x252B26), new Pen(edge, 1), new Rect(37, 83, 151, 19), 6, 6);
            Box(edge, 43, 91, 16, 4, 2);
            Circle(muted, 65, 93, 2);
            Circle(muted, 72, 93, 2);
            Box(accent, 173, 87, 11, 11, 3);
            dc.DrawGeometry(null, white, Geometry.Parse("M 178.5 95.5 V 90.5 M 176 93 L 178.5 90.5 181 93"));
        }
    }
}
