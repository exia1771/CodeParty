using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>
/// 2026-11-08 Exia：“这个 emoji 没颜色，没灵魂”. WPF draws Segoe UI Emoji as single-colour outlines because it ignores the
/// font's colour layers. This reads them itself — COLR v0 layer records with CPAL palette 0, which Segoe UI Emoji keeps
/// next to its newer COLR v1 data — and paints each emoji as stacked, filled glyph outlines. Emoji sequences (skin tones,
/// ZWJ professions, keycaps) are joined with the font's own <c>ccmp</c> substitutions. No third-party dependency.
/// Text is never replaced: callers keep the characters and only paint the colour version over their position.
/// Where a sequence cannot be formed (flags are not in the Windows font at all) nothing is returned and the
/// outline glyph stays.
/// </summary>
internal static class ColorEmoji
{
    private static readonly Lazy<EmojiFont?> Font = new(EmojiFont.TryLoad, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Dictionary<string, EmojiGlyph?> Cache = new(StringComparer.Ordinal);

    public static bool IsAvailable => Font.Value is not null;

    /// <summary>Reads the font tables off the UI thread (about 12 MB) so the first emoji on screen does not stall it.</summary>
    public static void Prewarm() => _ = Task.Run(() => Font.Value);

    /// <summary>The user-perceived characters in <paramref name="text"/> that have a colour rendering.</summary>
    public static IReadOnlyList<(int Start, int Length, EmojiGlyph Glyph)> Find(string? text)
    {
        if (string.IsNullOrEmpty(text) || !MayContainEmoji(text) || Font.Value is null) return [];
        var found = new List<(int, int, EmojiGlyph)>();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = (string)elements.Current;
            if (Get(element) is { } glyph) found.Add((elements.ElementIndex, element.Length, glyph));
        }
        return found;
    }

    /// <summary>The colour rendering of one text element (grapheme cluster), or null.</summary>
    public static EmojiGlyph? Get(string element)
    {
        if (!IsCandidate(element) || Font.Value is not { } font) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(element, out var cached)) return cached;
            var glyph = font.Render(element);
            if (Cache.Count < 4096) Cache[element] = glyph;
            return glyph;
        }
    }

    /// <summary>
    /// Paints <paramref name="glyph"/> at its native size for <paramref name="fontSize"/> (the same size as the outline glyph
    /// it covers), centred in the character cell. The em box may be taller than a tight line; it is never shrunk to fit.
    /// </summary>
    public static void Draw(DrawingContext drawing, EmojiGlyph glyph, Rect cell, double fontSize)
    {
        var height = glyph.HeightEm * fontSize;
        var width = glyph.WidthEm * fontSize;
        var x = cell.Width > 0 ? cell.Left + (cell.Width - width) / 2 : cell.Left;
        var y = cell.Top + (cell.Height - height) / 2;
        drawing.DrawImage(glyph.Image, new Rect(x, y, width, height));
    }

    /// <summary>Cheap pre-check matching <see cref="IsCandidate"/>: supplementary planes, selectors/keycaps, or default-emoji symbols.</summary>
    internal static bool MayContainEmoji(string text)
    {
        foreach (var ch in text)
            if (char.IsHighSurrogate(ch) || ch is '\uFE0F' or '\u20E3' || DefaultEmojiPresentation(ch)) return true;
        return false;
    }

    internal static bool MayContainEmojiOrSelector(string text)
    {
        foreach (var ch in text)
            if (char.IsHighSurrogate(ch) || ch is >= ' ' and <= '㌀' || ch == '©' || ch == '®' || ch == '\uFE0F') return true;
        return false;
    }

    private static bool IsCandidate(string element)
    {
        if (element.Length == 0 || element.Contains('︎')) return false; // FE0E asks for text presentation
        if (char.IsSurrogate(element[0]) && !char.IsSurrogatePair(element, 0)) return false;
        int first = char.IsSurrogatePair(element, 0) ? char.ConvertToUtf32(element, 0) : element[0];
        var emojiStyle = element.Contains('️');
        if (element.Contains('⃣')) return true; // keycap 1️⃣
        if (first < 0x80) return false;
        return first >= 0x1F000 || emojiStyle || DefaultEmojiPresentation(first);
    }

    /// <summary>Unicode Emoji_Presentation=Yes characters below U+1F000 (shown as emoji without FE0F).</summary>
    private static bool DefaultEmojiPresentation(int code) => code is
        0x231A or 0x231B or (>= 0x23E9 and <= 0x23EC) or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or 0x2614 or 0x2615 or
        (>= 0x2648 and <= 0x2653) or 0x267F or 0x2693 or 0x26A1 or 0x26AA or 0x26AB or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or
        0x26CE or 0x26D4 or 0x26EA or 0x26F2 or 0x26F3 or 0x26F5 or 0x26FA or 0x26FD or 0x2705 or 0x270A or 0x270B or 0x2728 or
        0x274C or 0x274E or (>= 0x2753 and <= 0x2755) or 0x2757 or (>= 0x2795 and <= 0x2797) or 0x27B0 or 0x27BF or 0x2B1B or
        0x2B1C or 0x2B50 or 0x2B55;
}

/// <summary>A frozen colour drawing of one emoji; sizes are in em units of the font size it is drawn at.</summary>
internal sealed record EmojiGlyph(DrawingImage Image, double WidthEm, double HeightEm);

/// <summary>The parts of Segoe UI Emoji needed to paint colour emoji: cmap, COLR v0, CPAL palette 0 and GSUB ccmp.</summary>
internal sealed class EmojiFont
{
    private const double EmSize = 100;
    private readonly GlyphTypeface typeface;
    private readonly Dictionary<int, ushort> cmap;
    private readonly ushort[] baseGlyphs;
    private readonly ushort[] firstLayer;
    private readonly ushort[] layerCount;
    private readonly ushort[] layerGlyphs;
    private readonly ushort[] layerPalette;
    private readonly Brush[] palette;
    private readonly byte[] gsub;
    private readonly int[] lookups;

    private EmojiFont(GlyphTypeface typeface, byte[] data, Dictionary<string, int> tables)
    {
        this.typeface = typeface;
        cmap = ReadCmap(data, tables["cmap"]);

        var colr = tables["COLR"];
        int baseCount = U16(data, colr + 2), baseOffset = colr + (int)U32(data, colr + 4);
        int layerOffset = colr + (int)U32(data, colr + 8), layers = U16(data, colr + 12);
        baseGlyphs = new ushort[baseCount];
        firstLayer = new ushort[baseCount];
        layerCount = new ushort[baseCount];
        for (var i = 0; i < baseCount; i++)
        {
            var record = baseOffset + i * 6;
            baseGlyphs[i] = U16(data, record);
            firstLayer[i] = U16(data, record + 2);
            layerCount[i] = U16(data, record + 4);
        }
        layerGlyphs = new ushort[layers];
        layerPalette = new ushort[layers];
        for (var i = 0; i < layers; i++)
        {
            layerGlyphs[i] = U16(data, layerOffset + i * 4);
            layerPalette[i] = U16(data, layerOffset + i * 4 + 2);
        }

        var cpal = tables["CPAL"];
        int entries = U16(data, cpal + 2), records = cpal + (int)U32(data, cpal + 8), first = U16(data, cpal + 12);
        palette = new Brush[entries];
        for (var i = 0; i < entries; i++)
        {
            var color = records + (first + i) * 4; // BGRA
            var brush = new SolidColorBrush(Color.FromArgb(data[color + 3], data[color + 2], data[color + 1], data[color]));
            brush.Freeze();
            palette[i] = brush;
        }

        if (tables.TryGetValue("GSUB", out var gsubOffset))
        {
            var length = tables.TryGetValue("GSUB:length", out var size) ? size : data.Length - gsubOffset;
            gsub = data.AsSpan(gsubOffset, length).ToArray();
            lookups = ReadCcmpLookups(gsub);
        }
        else
        {
            gsub = [];
            lookups = [];
        }
    }

    public static EmojiFont? TryLoad()
    {
        try
        {
            var family = new FontFamily("Segoe UI Emoji");
            if (!new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var glyphs) ||
                !glyphs.Win32FamilyNames.Values.Any(name => string.Equals(name, "Segoe UI Emoji", StringComparison.OrdinalIgnoreCase)))
                return null;
            byte[] data;
            using (var stream = glyphs.GetFontStream())
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                data = copy.ToArray();
            }
            var tables = new Dictionary<string, int>(StringComparer.Ordinal);
            int count = U16(data, 4);
            for (var i = 0; i < count; i++)
            {
                var record = 12 + i * 16;
                var tag = System.Text.Encoding.ASCII.GetString(data, record, 4);
                tables[tag] = (int)U32(data, record + 8);
                if (tag == "GSUB") tables["GSUB:length"] = (int)U32(data, record + 12);
            }
            if (!tables.ContainsKey("cmap") || !tables.ContainsKey("COLR") || !tables.ContainsKey("CPAL")) return null;
            return new EmojiFont(glyphs, data, tables);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Shapes one grapheme cluster and paints it; null unless every resulting glyph has colour layers.</summary>
    public EmojiGlyph? Render(string element)
    {
        var glyphs = new List<ushort>();
        for (var index = 0; index < element.Length; index += char.IsSurrogatePair(element, index) ? 2 : 1)
        {
            if (char.IsSurrogate(element[index]) && !char.IsSurrogatePair(element, index)) return null;
            var code = char.ConvertToUtf32(element, index);
            if (code == 0xFE0F) continue; // the font's ligatures are keyed without the emoji variation selector
            if (!cmap.TryGetValue(code, out var glyph) || glyph == 0) return null;
            glyphs.Add(glyph);
        }
        Shape(glyphs);
        if (glyphs.Count == 0 || glyphs.Any(glyph => Array.BinarySearch(baseGlyphs, glyph) < 0)) return null;

        var group = new DrawingGroup();
        var x = 0d;
        foreach (var glyph in glyphs)
        {
            var record = Array.BinarySearch(baseGlyphs, glyph);
            var layers = new DrawingGroup { Transform = x == 0 ? null : new TranslateTransform(x, 0) };
            for (var layer = firstLayer[record]; layer < firstLayer[record] + layerCount[record]; layer++)
            {
                var outline = typeface.GetGlyphOutline(layerGlyphs[layer], EmSize, EmSize);
                if (outline.IsEmpty()) continue;
                var index = layerPalette[layer];
                var fill = index < palette.Length ? palette[index] : Brushes.Black; // 0xFFFF: text colour, rare in this font
                layers.Children.Add(new GeometryDrawing(fill, null, outline));
            }
            group.Children.Add(layers);
            x += (typeface.AdvanceWidths.TryGetValue(glyph, out var advance) ? advance : 1) * EmSize;
        }

        // A fixed em box (ascent + descent) so every emoji lines up the same way in a text line.
        var ascent = typeface.Baseline;
        var height = typeface.Height;
        var box = new Rect(0, -ascent * EmSize, Math.Max(1, x), height * EmSize);
        group.ClipGeometry = new RectangleGeometry(box);
        group.Children.Insert(0, new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(box)));
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return new EmojiGlyph(image, box.Width / EmSize, height);
    }

    // ---- GSUB (only what Segoe UI Emoji's ccmp uses: single, ligature, chained context format 3) ----------

    private void Shape(List<ushort> glyphs)
    {
        if (glyphs.Count < 2) return;
        foreach (var lookup in lookups)
        {
            var position = 0;
            while (position < glyphs.Count)
            {
                var end = Apply(lookup, glyphs, position, depth: 0);
                position = end > position ? end : position + 1;
            }
        }
    }

    /// <summary>Applies one lookup at a position; returns the position after the matched input, or -1.</summary>
    private int Apply(int lookupIndex, List<ushort> glyphs, int position, int depth)
    {
        if (depth > 8 || position >= glyphs.Count) return -1;
        var list = U16(gsub, 8);
        if (lookupIndex >= U16(gsub, list)) return -1;
        var lookup = list + U16(gsub, list + 2 + lookupIndex * 2);
        var type = U16(gsub, lookup);
        var subtables = U16(gsub, lookup + 4);
        for (var s = 0; s < subtables; s++)
        {
            var subtable = lookup + U16(gsub, lookup + 6 + s * 2);
            var kind = type;
            if (type == 7)
            {
                kind = U16(gsub, subtable + 2);
                subtable += (int)U32(gsub, subtable + 4);
            }
            var format = U16(gsub, subtable);
            switch (kind)
            {
                case 1:
                {
                    var coverage = Coverage(subtable + U16(gsub, subtable + 2), glyphs[position]);
                    if (coverage < 0) continue;
                    glyphs[position] = format == 1
                        ? (ushort)(glyphs[position] + (short)U16(gsub, subtable + 4))
                        : U16(gsub, subtable + 6 + coverage * 2);
                    return position + 1;
                }
                case 4:
                {
                    var coverage = Coverage(subtable + U16(gsub, subtable + 2), glyphs[position]);
                    if (coverage < 0) continue;
                    var set = subtable + U16(gsub, subtable + 6 + coverage * 2);
                    for (var l = 0; l < U16(gsub, set); l++)
                    {
                        var ligature = set + U16(gsub, set + 2 + l * 2);
                        var components = U16(gsub, ligature + 2);
                        if (position + components > glyphs.Count) continue;
                        var match = true;
                        for (var c = 1; c < components && match; c++) match = glyphs[position + c] == U16(gsub, ligature + 2 + c * 2);
                        if (!match) continue;
                        glyphs[position] = U16(gsub, ligature);
                        glyphs.RemoveRange(position + 1, components - 1);
                        return position + 1;
                    }
                    continue;
                }
                case 6 when format == 3:
                {
                    var offset = subtable + 2;
                    int back = U16(gsub, offset), backAt = offset + 2;
                    offset += 2 + back * 2;
                    int input = U16(gsub, offset), inputAt = offset + 2;
                    offset += 2 + input * 2;
                    int ahead = U16(gsub, offset), aheadAt = offset + 2;
                    offset += 2 + ahead * 2;
                    int records = U16(gsub, offset), recordsAt = offset + 2;
                    if (position - back < 0 || position + input + ahead > glyphs.Count) continue;
                    var match = true;
                    for (var k = 0; k < input && match; k++) match = Coverage(subtable + U16(gsub, inputAt + k * 2), glyphs[position + k]) >= 0;
                    for (var k = 0; k < back && match; k++) match = Coverage(subtable + U16(gsub, backAt + k * 2), glyphs[position - 1 - k]) >= 0;
                    for (var k = 0; k < ahead && match; k++) match = Coverage(subtable + U16(gsub, aheadAt + k * 2), glyphs[position + input + k]) >= 0;
                    if (!match) continue;
                    var end = position + input;
                    for (var r = 0; r < records; r++)
                    {
                        var before = glyphs.Count;
                        Apply(U16(gsub, recordsAt + r * 4 + 2), glyphs, position + U16(gsub, recordsAt + r * 4), depth + 1);
                        end += glyphs.Count - before;
                    }
                    return end;
                }
            }
        }
        return -1;
    }

    private int Coverage(int table, ushort glyph)
    {
        var format = U16(gsub, table);
        int low = 0, high = U16(gsub, table + 2) - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (format == 1)
            {
                var value = U16(gsub, table + 4 + middle * 2);
                if (value == glyph) return middle;
                if (value < glyph) low = middle + 1; else high = middle - 1;
            }
            else
            {
                var range = table + 4 + middle * 6;
                ushort start = U16(gsub, range), end = U16(gsub, range + 2);
                if (glyph < start) high = middle - 1;
                else if (glyph > end) low = middle + 1;
                else return U16(gsub, range + 4) + glyph - start;
            }
        }
        return -1;
    }

    private static int[] ReadCcmpLookups(byte[] gsub)
    {
        var features = U16(gsub, 6);
        var indices = new SortedSet<int>();
        for (var i = 0; i < U16(gsub, features); i++)
        {
            var record = features + 2 + i * 6;
            if (System.Text.Encoding.ASCII.GetString(gsub, record, 4) != "ccmp") continue;
            var feature = features + U16(gsub, record + 4);
            for (var k = 0; k < U16(gsub, feature + 2); k++) indices.Add(U16(gsub, feature + 4 + k * 2));
        }
        return indices.ToArray();
    }

    private static Dictionary<int, ushort> ReadCmap(byte[] data, int cmap)
    {
        var map = new Dictionary<int, ushort>();
        for (var i = 0; i < U16(data, cmap + 2); i++)
        {
            var record = cmap + 4 + i * 8;
            var table = cmap + (int)U32(data, record + 4);
            if (U16(data, table) != 12) continue;
            var groups = (int)U32(data, table + 12);
            for (var g = 0; g < groups; g++)
            {
                var group = table + 16 + g * 12;
                long start = U32(data, group), end = U32(data, group + 4), glyph = U32(data, group + 8);
                if (end - start > 0x10000) continue;
                for (var code = start; code <= end; code++) map[(int)code] = (ushort)(glyph + code - start);
            }
            return map;
        }
        return map;
    }

    private static ushort U16(byte[] data, int offset) => (ushort)(data[offset] << 8 | data[offset + 1]);

    private static uint U32(byte[] data, int offset) => (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);
}
