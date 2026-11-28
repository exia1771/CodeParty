using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>A sanitized SVG converted to a frozen WPF drawing, with its intrinsic display size.</summary>
public sealed record SvgPicture(DrawingImage Image, double Width, double Height, string? Title, int Shapes);

/// <summary>
/// A deliberately small SVG subset converted to native WPF geometry. Only shapes, groups,
/// transforms, solid paints and in-document gradients are understood. Scripts, styles,
/// animation, events, foreign content, images, <c>use</c> and every external reference are
/// ignored; nothing is fetched, evaluated or instantiated from the markup. Malformed or
/// oversized input returns null so the caller can show the source as code instead.
/// </summary>
public static partial class SvgDrawing
{
    public const int MaxElements = 2000;
    public const int MaxSourceLength = 200_000;
    public const double MaxCanvas = 4096;
    private const int MaxPathChars = 400_000;
    private const int MaxTextChars = 4000;
    private const int MaxDepth = 48;
    private const double MaxCoordinate = 1e7;

    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "defs", "symbol", "clippath", "mask", "pattern", "marker", "lineargradient", "radialgradient", "stop",
        "title", "desc", "metadata", "style", "script", "foreignobject", "image", "use", "filter", "animate",
        "animatemotion", "animatetransform", "set", "view", "cursor", "font", "font-face", "iframe", "video",
        "audio", "canvas", "object", "embed"
    };

    public static SvgPicture? FromSource(string source, Color ink, out string? error)
    {
        error = null;
        if (source.Length > MaxSourceLength)
        {
            error = Loc.T("Ui.0003");
            return null;
        }
        // The HTML parser has no loader, scripting or DTD processing; it only builds a DOM.
        var document = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(source);
        var root = document.All.FirstOrDefault(element => element.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            error = Loc.T("Ui.0004");
            return null;
        }
        return FromElement(root, ink, out error);
    }

    public static SvgPicture? FromElement(IElement root, Color ink, out string? error)
    {
        try
        {
            var picture = new Builder(root, ink).Build();
            error = null;
            return picture;
        }
        catch (SvgLimitException exception)
        {
            error = exception.Message;
            return null;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or OverflowException)
        {
            error = Loc.T("Chat.0029");
            return null;
        }
    }

    private sealed class SvgLimitException(string message) : Exception(message);

    private sealed record Paint(
        string Fill, string Stroke, double StrokeWidth, double FillOpacity, double StrokeOpacity, FillRule FillRule,
        PenLineCap Cap, PenLineJoin Join, double MiterLimit, string? Dash, double DashOffset, double FontSize,
        string Anchor, bool Bold, Color Current, bool Hidden);

    private sealed class Builder(IElement root, Color ink)
    {
        private readonly Dictionary<string, IElement> _gradients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Brush?> _brushes = new(StringComparer.Ordinal);
        private int _pathChars;
        private int _textChars;
        private int _shapes;
        private double _width;
        private double _height;

        public SvgPicture Build()
        {
            var count = 0;
            var pending = new Stack<IElement>();
            pending.Push(root);
            while (pending.TryPop(out var element))
            {
                if (++count > MaxElements) throw new SvgLimitException(Loc.F("Ui.0005", MaxElements));
                var name = element.LocalName.ToLowerInvariant();
                if (name is "lineargradient" or "radialgradient" && Attr(element, "id") is { Length: > 0 } id) _gradients.TryAdd(id, element);
                foreach (var child in element.Children) pending.Push(child);
            }

            var viewBox = ViewBox(Attr(root, "viewBox"));
            var width = Length(Attr(root, "width"));
            var height = Length(Attr(root, "height"));
            if (width is null && height is null)
            {
                width = viewBox?.Width ?? 300;
                height = viewBox?.Height ?? 150;
            }
            else if (width is null) width = viewBox is { } box ? height!.Value * box.Width / box.Height : 300;
            else if (height is null) height = viewBox is { } box ? width.Value * box.Height / box.Width : 150;
            if (!(width > 0) || !(height > 0) || !double.IsFinite(width.Value) || !double.IsFinite(height.Value))
                throw new SvgLimitException(Loc.T("Ui.0006"));

            var matrix = viewBox is { } view ? ViewBoxMatrix(view, width.Value, height.Value, Attr(root, "preserveAspectRatio")) : Matrix.Identity;
            var scale = Math.Min(1, MaxCanvas / Math.Max(width.Value, height.Value));
            if (scale < 1) matrix.Scale(scale, scale);
            _width = width.Value * scale;
            _height = height.Value * scale;

            var paint = new Paint("currentColor", "none", 1, 1, 1, FillRule.Nonzero, PenLineCap.Flat, PenLineJoin.Miter, 4,
                null, 0, 16, "start", false, ink, false);
            paint = Inherit(paint, root);
            var content = new DrawingGroup { Transform = new MatrixTransform(matrix) };
            foreach (var child in root.Children) Render(child, paint, content, 1);

            var outer = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, _width, _height)) };
            // Fix the image bounds to the declared viewport rather than the drawn content.
            outer.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, _width, _height))));
            outer.Children.Add(content);
            var image = new DrawingImage(outer);
            image.Freeze();
            var title = Attr(root, "aria-label") ?? root.Children.FirstOrDefault(child => child.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.TextContent;
            title = string.IsNullOrWhiteSpace(title) ? null : Collapse(title);
            if (title is { Length: > 80 }) title = title[..80];
            return new SvgPicture(image, _width, _height, title, _shapes);
        }

        private void Render(IElement element, Paint parent, DrawingGroup target, int depth)
        {
            if (depth > MaxDepth) return;
            var name = element.LocalName.ToLowerInvariant();
            if (Ignored.Contains(name)) return;
            if (Prop(element, "display")?.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) == true) return;
            var paint = Inherit(parent, element);
            Drawing? drawing;
            switch (name)
            {
                case "g" or "a" or "switch" or "svg":
                    var group = new DrawingGroup();
                    if (name == "svg")
                    {
                        var x = Length(Attr(element, "x")) ?? 0;
                        var y = Length(Attr(element, "y")) ?? 0;
                        if (x != 0 || y != 0) group.Transform = new TranslateTransform(x, y);
                    }
                    foreach (var child in element.Children) Render(child, paint, group, depth + 1);
                    drawing = group.Children.Count > 0 ? group : null;
                    break;
                case "path":
                    var data = Attr(element, "d") ?? string.Empty;
                    _pathChars += data.Length;
                    if (_pathChars > MaxPathChars) throw new SvgLimitException(Loc.T("Ui.0007"));
                    drawing = Shape(ParsePath(data, paint.FillRule), paint);
                    break;
                case "rect":
                    var rectWidth = Length(Attr(element, "width")) ?? 0;
                    var rectHeight = Length(Attr(element, "height")) ?? 0;
                    if (!(rectWidth > 0 && rectHeight > 0)) return;
                    var rx = Length(Attr(element, "rx"));
                    var ry = Length(Attr(element, "ry"));
                    var radiusX = Math.Clamp(rx ?? ry ?? 0, 0, rectWidth / 2);
                    var radiusY = Math.Clamp(ry ?? rx ?? 0, 0, rectHeight / 2);
                    drawing = Shape(new RectangleGeometry(new Rect(Length(Attr(element, "x")) ?? 0, Length(Attr(element, "y")) ?? 0, rectWidth, rectHeight), radiusX, radiusY), paint);
                    break;
                case "circle":
                    var r = Length(Attr(element, "r")) ?? 0;
                    if (!(r > 0)) return;
                    drawing = Shape(new EllipseGeometry(new Point(Length(Attr(element, "cx")) ?? 0, Length(Attr(element, "cy")) ?? 0), r, r), paint);
                    break;
                case "ellipse":
                    var erx = Length(Attr(element, "rx")) ?? 0;
                    var ery = Length(Attr(element, "ry")) ?? 0;
                    if (!(erx > 0 && ery > 0)) return;
                    drawing = Shape(new EllipseGeometry(new Point(Length(Attr(element, "cx")) ?? 0, Length(Attr(element, "cy")) ?? 0), erx, ery), paint);
                    break;
                case "line":
                    drawing = Shape(new LineGeometry(new Point(Length(Attr(element, "x1")) ?? 0, Length(Attr(element, "y1")) ?? 0),
                        new Point(Length(Attr(element, "x2")) ?? 0, Length(Attr(element, "y2")) ?? 0)), paint with { Fill = "none" });
                    break;
                case "polyline" or "polygon":
                    drawing = Shape(Poly(Attr(element, "points") ?? string.Empty, name == "polygon", paint.FillRule), paint);
                    break;
                case "text":
                    drawing = Text(element, paint);
                    break;
                default:
                    return;
            }
            if (drawing is null) return;
            var transform = ParseTransform(Attr(element, "transform"));
            var opacity = Fraction(Prop(element, "opacity")) ?? 1;
            if (transform is not null || opacity < 1)
            {
                var wrapper = new DrawingGroup { Opacity = opacity };
                if (transform is { } matrix) wrapper.Transform = new MatrixTransform(matrix);
                wrapper.Children.Add(drawing);
                drawing = wrapper;
            }
            target.Children.Add(drawing);
        }

        private Drawing? Shape(Geometry? geometry, Paint paint)
        {
            if (geometry is null || paint.Hidden) return null;
            var fill = BrushFor(paint.Fill, paint.FillOpacity, paint.Current);
            Pen? pen = null;
            if (paint.StrokeWidth > 0 && BrushFor(paint.Stroke, paint.StrokeOpacity, paint.Current) is { } strokeBrush)
            {
                pen = new Pen(strokeBrush, paint.StrokeWidth)
                {
                    StartLineCap = paint.Cap, EndLineCap = paint.Cap, DashCap = paint.Cap,
                    LineJoin = paint.Join, MiterLimit = Math.Max(1, paint.MiterLimit)
                };
                if (Dashes(paint.Dash) is { } dashes)
                    pen.DashStyle = new DashStyle(dashes.Select(value => value / paint.StrokeWidth), paint.DashOffset / paint.StrokeWidth);
            }
            if (fill is null && pen is null) return null;
            _shapes++;
            return new GeometryDrawing(fill, pen, geometry);
        }

        private Drawing? Text(IElement element, Paint paint)
        {
            var text = Collapse(element.TextContent);
            if (text.Length == 0) return null;
            if (text.Length > 500) text = text[..500];
            _textChars += text.Length;
            if (_textChars > MaxTextChars) throw new SvgLimitException(Loc.T("Ui.0008"));
            var x = FirstNumber(Attr(element, "x")) ?? 0;
            var y = FirstNumber(Attr(element, "y")) ?? 0;
            var size = Math.Clamp(paint.FontSize, 1, 512);
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, paint.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                size, Brushes.Black, 1.0);
            var offset = paint.Anchor switch { "middle" => formatted.WidthIncludingTrailingWhitespace / 2, "end" => formatted.WidthIncludingTrailingWhitespace, _ => 0 };
            return Shape(formatted.BuildGeometry(new Point(x - offset, y - formatted.Baseline)), paint);
        }

        private Paint Inherit(Paint parent, IElement element)
        {
            var paint = parent;
            if (Prop(element, "color") is { } color && RichText.TryParseCssColor(color, out var current)) paint = paint with { Current = current };
            if (Prop(element, "fill") is { } fill && IsPaint(fill)) paint = paint with { Fill = fill.Trim() };
            if (Prop(element, "stroke") is { } stroke && IsPaint(stroke)) paint = paint with { Stroke = stroke.Trim() };
            if (Length(Prop(element, "stroke-width")) is { } width && width >= 0) paint = paint with { StrokeWidth = width };
            if (Fraction(Prop(element, "fill-opacity")) is { } fillOpacity) paint = paint with { FillOpacity = fillOpacity };
            if (Fraction(Prop(element, "stroke-opacity")) is { } strokeOpacity) paint = paint with { StrokeOpacity = strokeOpacity };
            switch (Prop(element, "fill-rule")?.Trim().ToLowerInvariant())
            {
                case "evenodd": paint = paint with { FillRule = FillRule.EvenOdd }; break;
                case "nonzero": paint = paint with { FillRule = FillRule.Nonzero }; break;
            }
            switch (Prop(element, "stroke-linecap")?.Trim().ToLowerInvariant())
            {
                case "round": paint = paint with { Cap = PenLineCap.Round }; break;
                case "square": paint = paint with { Cap = PenLineCap.Square }; break;
                case "butt": paint = paint with { Cap = PenLineCap.Flat }; break;
            }
            switch (Prop(element, "stroke-linejoin")?.Trim().ToLowerInvariant())
            {
                case "round": paint = paint with { Join = PenLineJoin.Round }; break;
                case "bevel": paint = paint with { Join = PenLineJoin.Bevel }; break;
                case "miter": paint = paint with { Join = PenLineJoin.Miter }; break;
            }
            if (Number(Prop(element, "stroke-miterlimit")) is { } miter && miter >= 1) paint = paint with { MiterLimit = miter };
            if (Prop(element, "stroke-dasharray") is { } dash) paint = paint with { Dash = dash };
            if (Length(Prop(element, "stroke-dashoffset")) is { } dashOffset) paint = paint with { DashOffset = dashOffset };
            if (Length(Prop(element, "font-size")) is { } fontSize && fontSize > 0) paint = paint with { FontSize = fontSize };
            if (Prop(element, "text-anchor")?.Trim().ToLowerInvariant() is ("start" or "middle" or "end") and var anchor) paint = paint with { Anchor = anchor };
            if (Prop(element, "font-weight")?.Trim().ToLowerInvariant() is { } weight)
                paint = paint with { Bold = weight is "bold" or "bolder" || int.TryParse(weight, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) && numeric >= 600 };
            switch (Prop(element, "visibility")?.Trim().ToLowerInvariant())
            {
                case "hidden" or "collapse": paint = paint with { Hidden = true }; break;
                case "visible": paint = paint with { Hidden = false }; break;
            }
            return paint;
        }

        private static bool IsPaint(string value)
        {
            var trimmed = value.Trim();
            return trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("url(", StringComparison.OrdinalIgnoreCase) || RichText.TryParseCssColor(trimmed, out _);
        }

        private Brush? BrushFor(string value, double opacity, Color current)
        {
            if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
            if (value.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) return Solid(current, opacity);
            if (value.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            {
                var close = value.IndexOf(')');
                if (close < 0) return null;
                var reference = value[4..close].Trim().Trim('"', '\'');
                // Only same-document fragment references; any URL with a scheme or path is ignored.
                if (reference.StartsWith('#') && Gradient(reference[1..]) is { } gradient)
                {
                    if (opacity >= 1) return gradient;
                    var faded = gradient.Clone();
                    faded.Opacity = opacity;
                    return faded;
                }
                var fallback = value[(close + 1)..].Trim();
                return fallback.Length > 0 && !fallback.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ? BrushFor(fallback, opacity, current) : null;
            }
            return RichText.TryParseCssColor(value, out var color) ? Solid(color, opacity) : null;
        }

        private static SolidColorBrush Solid(Color color, double opacity)
            => new(Color.FromArgb((byte)Math.Round(color.A * Math.Clamp(opacity, 0, 1)), color.R, color.G, color.B));

        private Brush? Gradient(string id)
        {
            if (_brushes.TryGetValue(id, out var cached)) return cached;
            _brushes[id] = null;
            if (!_gradients.TryGetValue(id, out var element)) return null;
            var stops = new GradientStopCollection();
            var last = 0d;
            foreach (var stop in element.Children.Where(child => child.LocalName.Equals("stop", StringComparison.OrdinalIgnoreCase)).Take(64))
            {
                var offsetText = Attr(stop, "offset")?.Trim() ?? "0";
                var offset = offsetText.EndsWith('%') ? (Number(offsetText[..^1]) ?? 0) / 100 : Number(offsetText) ?? 0;
                offset = Math.Max(last, Math.Clamp(offset, 0, 1));
                last = offset;
                var color = RichText.TryParseCssColor(Prop(stop, "stop-color"), out var parsed) ? parsed : Colors.Black;
                var alpha = Fraction(Prop(stop, "stop-opacity")) ?? 1;
                stops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B), offset));
            }
            if (stops.Count == 0) return null;
            var userSpace = Attr(element, "gradientUnits")?.Trim() == "userSpaceOnUse";
            var spread = Attr(element, "spreadMethod")?.Trim() switch
            {
                "reflect" => GradientSpreadMethod.Reflect,
                "repeat" => GradientSpreadMethod.Repeat,
                _ => GradientSpreadMethod.Pad
            };
            double Coordinate(string name, double fallback, double extent)
            {
                var text = Attr(element, name)?.Trim();
                if (string.IsNullOrEmpty(text)) return fallback;
                if (text.EndsWith('%')) return (Number(text[..^1]) ?? fallback * 100) / 100 * (userSpace ? extent : 1);
                return Number(text) ?? fallback;
            }
            GradientBrush brush;
            if (element.LocalName.Equals("radialGradient", StringComparison.OrdinalIgnoreCase))
            {
                var cx = Coordinate("cx", userSpace ? _width / 2 : 0.5, _width);
                var cy = Coordinate("cy", userSpace ? _height / 2 : 0.5, _height);
                var radius = Coordinate("r", userSpace ? Math.Min(_width, _height) / 2 : 0.5, Math.Min(_width, _height));
                brush = new RadialGradientBrush(stops)
                {
                    Center = new Point(cx, cy),
                    GradientOrigin = new Point(Coordinate("fx", cx, _width), Coordinate("fy", cy, _height)),
                    RadiusX = radius, RadiusY = radius
                };
            }
            else
            {
                brush = new LinearGradientBrush(stops)
                {
                    StartPoint = new Point(Coordinate("x1", 0, _width), Coordinate("y1", 0, _height)),
                    EndPoint = new Point(Coordinate("x2", userSpace ? _width : 1, _width), Coordinate("y2", 0, _height))
                };
            }
            brush.MappingMode = userSpace ? BrushMappingMode.Absolute : BrushMappingMode.RelativeToBoundingBox;
            brush.SpreadMethod = spread;
            if (ParseTransform(Attr(element, "gradientTransform")) is { } transform)
            {
                if (userSpace) brush.Transform = new MatrixTransform(transform);
                else brush.RelativeTransform = new MatrixTransform(transform);
            }
            _brushes[id] = brush;
            return brush;
        }
    }

    private static string? Attr(IElement element, string name)
    {
        foreach (var attribute in element.Attributes)
            if (attribute.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase) || attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return attribute.Value;
        return null;
    }

    /// <summary>A presentation property: an inline style declaration wins over the attribute. No selectors or sheets.</summary>
    private static string? Prop(IElement element, string name)
    {
        string? result = null;
        if (Attr(element, "style") is { } style)
            foreach (var declaration in style.Split(';'))
            {
                var colon = declaration.IndexOf(':');
                if (colon < 0 || !declaration[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var value = declaration[(colon + 1)..].Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                if (value.Length > 0) result = value;
            }
        result ??= Attr(element, name);
        return result is null || result.Trim().Equals("inherit", StringComparison.OrdinalIgnoreCase) ? null : result;
    }

    private static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^\s*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)\s*(px|pt|pc|mm|cm|in|em|ex)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LengthPattern();

    [GeneratedRegex(@"(matrix|translate|scale|rotate|skewX|skewY)\s*\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransformPattern();

    private static double? Number(string? text)
        => text is not null && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) && Math.Abs(value) <= MaxCoordinate ? value : null;

    private static double? Fraction(string? text)
    {
        if (text is null) return null;
        var trimmed = text.Trim();
        var value = trimmed.EndsWith('%') ? Number(trimmed[..^1]) / 100 : Number(trimmed);
        return value is { } fraction ? Math.Clamp(fraction, 0, 1) : null;
    }

    private static double? Length(string? text)
    {
        if (text is null) return null;
        var match = LengthPattern().Match(text);
        if (!match.Success || Number(match.Groups[1].Value) is not { } value) return null;
        return match.Groups[2].Value.ToLowerInvariant() switch
        {
            "pt" => value * 4 / 3,
            "pc" => value * 16,
            "mm" => value * 96 / 25.4,
            "cm" => value * 96 / 2.54,
            "in" => value * 96,
            "em" => value * 16,
            "ex" => value * 8,
            _ => value
        };
    }

    private static double? FirstNumber(string? text)
    {
        if (text is null) return null;
        var position = 0;
        return TryNumber(text, ref position, out var value) ? value : null;
    }

    private static IEnumerable<double>? Dashes(string? text)
    {
        if (text is null || text.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var values = new List<double>();
        var position = 0;
        while (values.Count < 64 && TryNumber(text, ref position, out var value))
        {
            if (value < 0) return null;
            values.Add(value);
        }
        if (values.Count == 0 || values.All(value => value == 0)) return null;
        if (values.Count % 2 == 1) values.AddRange(values);
        return values;
    }

    private static Rect? ViewBox(string? text)
    {
        if (text is null) return null;
        var values = new double[4];
        var position = 0;
        for (var i = 0; i < 4; i++)
            if (!TryNumber(text, ref position, out values[i])) return null;
        return values[2] > 0 && values[3] > 0 ? new Rect(values[0], values[1], values[2], values[3]) : null;
    }

    private static Matrix ViewBoxMatrix(Rect box, double width, double height, string? aspect)
    {
        var parts = (aspect ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != "defer").ToArray();
        var align = parts.FirstOrDefault() ?? "xMidYMid";
        var slice = parts.Length > 1 && parts[1].Equals("slice", StringComparison.OrdinalIgnoreCase);
        var scaleX = width / box.Width;
        var scaleY = height / box.Height;
        if (align.Equals("none", StringComparison.OrdinalIgnoreCase))
            return new Matrix(scaleX, 0, 0, scaleY, -box.X * scaleX, -box.Y * scaleY);
        var scale = slice ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);
        var spareX = width - box.Width * scale;
        var spareY = height - box.Height * scale;
        var dx = align.Contains("xMid", StringComparison.OrdinalIgnoreCase) ? spareX / 2 : align.Contains("xMax", StringComparison.OrdinalIgnoreCase) ? spareX : 0;
        var dy = align.Contains("YMid", StringComparison.OrdinalIgnoreCase) ? spareY / 2 : align.Contains("YMax", StringComparison.OrdinalIgnoreCase) ? spareY : 0;
        return new Matrix(scale, 0, 0, scale, -box.X * scale + dx, -box.Y * scale + dy);
    }

    private static Matrix? ParseTransform(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var total = Matrix.Identity;
        var any = false;
        foreach (Match match in TransformPattern().Matches(text))
        {
            var values = new List<double>();
            var position = 0;
            var arguments = match.Groups[2].Value;
            while (values.Count < 6 && TryNumber(arguments, ref position, out var value)) values.Add(value);
            Matrix step;
            switch (match.Groups[1].Value.ToLowerInvariant())
            {
                case "matrix" when values.Count == 6:
                    step = new Matrix(values[0], values[1], values[2], values[3], values[4], values[5]);
                    break;
                case "translate" when values.Count >= 1:
                    step = new Matrix(1, 0, 0, 1, values[0], values.Count > 1 ? values[1] : 0);
                    break;
                case "scale" when values.Count >= 1:
                    step = new Matrix(values[0], 0, 0, values.Count > 1 ? values[1] : values[0], 0, 0);
                    break;
                case "rotate" when values.Count >= 1:
                    step = Matrix.Identity;
                    if (values.Count >= 3) step.RotateAt(values[0], values[1], values[2]);
                    else step.Rotate(values[0]);
                    break;
                case "skewx" when values.Count >= 1:
                    step = new Matrix(1, 0, Math.Tan(values[0] * Math.PI / 180), 1, 0, 0);
                    break;
                case "skewy" when values.Count >= 1:
                    step = new Matrix(1, Math.Tan(values[0] * Math.PI / 180), 0, 1, 0, 0);
                    break;
                default:
                    continue;
            }
            // "A B" applies B first; WPF multiplies row vectors, so B * A.
            total = Matrix.Multiply(step, total);
            any = true;
        }
        if (!any) return null;
        return double.IsFinite(total.M11) && double.IsFinite(total.M12) && double.IsFinite(total.M21) &&
            double.IsFinite(total.M22) && double.IsFinite(total.OffsetX) && double.IsFinite(total.OffsetY) ? total : null;
    }

    private static void SkipSeparators(string text, ref int position)
    {
        while (position < text.Length && (char.IsWhiteSpace(text[position]) || text[position] == ',')) position++;
    }

    private static bool TryNumber(string text, ref int position, out double value)
    {
        value = 0;
        SkipSeparators(text, ref position);
        var start = position;
        if (position < text.Length && text[position] is '+' or '-') position++;
        var digits = 0;
        while (position < text.Length && char.IsAsciiDigit(text[position])) { position++; digits++; }
        if (position < text.Length && text[position] == '.')
        {
            position++;
            while (position < text.Length && char.IsAsciiDigit(text[position])) { position++; digits++; }
        }
        if (digits == 0)
        {
            position = start;
            return false;
        }
        if (position < text.Length && text[position] is 'e' or 'E')
        {
            var exponent = position + 1;
            if (exponent < text.Length && text[exponent] is '+' or '-') exponent++;
            if (exponent < text.Length && char.IsAsciiDigit(text[exponent]))
            {
                position = exponent;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
            }
        }
        if (Number(text[start..position]) is not { } parsed)
        {
            position = start;
            return false;
        }
        value = parsed;
        return true;
    }

    private static bool TryFlag(string text, ref int position, out bool flag)
    {
        flag = false;
        SkipSeparators(text, ref position);
        if (position >= text.Length || text[position] is not ('0' or '1')) return false;
        flag = text[position] == '1';
        position++;
        return true;
    }

    private static Geometry? Poly(string points, bool closed, FillRule rule)
    {
        var values = new List<Point>();
        var position = 0;
        while (TryNumber(points, ref position, out var x) && TryNumber(points, ref position, out var y)) values.Add(new Point(x, y));
        if (values.Count < 2) return null;
        var figure = new PathFigure { StartPoint = values[0], IsClosed = closed, IsFilled = true };
        figure.Segments.Add(new PolyLineSegment(values.Skip(1), true));
        var geometry = new PathGeometry { FillRule = rule };
        geometry.Figures.Add(figure);
        return geometry;
    }

    /// <summary>SVG path data; on the first error the path is rendered up to that point, as browsers do.</summary>
    internal static PathGeometry ParsePath(string data, FillRule rule)
    {
        var geometry = new PathGeometry { FillRule = rule };
        PathFigure? figure = null;
        var current = new Point();
        var start = new Point();
        var lastControl = new Point();
        var previous = ' ';
        var command = ' ';
        var position = 0;
        while (true)
        {
            SkipSeparators(data, ref position);
            if (position >= data.Length) break;
            var c = data[position];
            if (char.IsAsciiLetter(c))
            {
                command = c;
                position++;
            }
            else if (command == ' ' || char.ToUpperInvariant(command) == 'Z') break;
            var relative = char.IsLower(command);
            var origin = relative ? current : new Point();
            var upper = char.ToUpperInvariant(command);

            void Ensure()
            {
                if (figure is not null) return;
                figure = new PathFigure { StartPoint = current, IsFilled = true };
                geometry.Figures.Add(figure);
            }

            bool ReadPoint(out Point point)
            {
                point = default;
                if (!TryNumber(data, ref position, out var x) || !TryNumber(data, ref position, out var y)) return false;
                point = new Point(origin.X + x, origin.Y + y);
                return true;
            }

            switch (upper)
            {
                case 'M':
                    if (!ReadPoint(out var moveTo)) return geometry;
                    figure = new PathFigure { StartPoint = moveTo, IsFilled = true };
                    geometry.Figures.Add(figure);
                    current = start = moveTo;
                    // Further coordinate pairs after a moveto are implicit linetos.
                    command = relative ? 'l' : 'L';
                    break;
                case 'Z':
                    if (figure is not null) figure.IsClosed = true;
                    figure = null;
                    current = start;
                    break;
                case 'L':
                    if (!ReadPoint(out var lineTo)) return geometry;
                    Ensure();
                    figure!.Segments.Add(new LineSegment(lineTo, true));
                    current = lineTo;
                    break;
                case 'H':
                    if (!TryNumber(data, ref position, out var hx)) return geometry;
                    Ensure();
                    current = new Point(relative ? current.X + hx : hx, current.Y);
                    figure!.Segments.Add(new LineSegment(current, true));
                    break;
                case 'V':
                    if (!TryNumber(data, ref position, out var vy)) return geometry;
                    Ensure();
                    current = new Point(current.X, relative ? current.Y + vy : vy);
                    figure!.Segments.Add(new LineSegment(current, true));
                    break;
                case 'C':
                    if (!ReadPoint(out var c1) || !ReadPoint(out var c2) || !ReadPoint(out var cubicEnd)) return geometry;
                    Ensure();
                    figure!.Segments.Add(new BezierSegment(c1, c2, cubicEnd, true));
                    lastControl = c2;
                    current = cubicEnd;
                    break;
                case 'S':
                    var reflected = previous is 'C' or 'S' ? new Point(2 * current.X - lastControl.X, 2 * current.Y - lastControl.Y) : current;
                    if (!ReadPoint(out var s2) || !ReadPoint(out var smoothEnd)) return geometry;
                    Ensure();
                    figure!.Segments.Add(new BezierSegment(reflected, s2, smoothEnd, true));
                    lastControl = s2;
                    current = smoothEnd;
                    break;
                case 'Q':
                    if (!ReadPoint(out var q1) || !ReadPoint(out var quadEnd)) return geometry;
                    Ensure();
                    figure!.Segments.Add(new QuadraticBezierSegment(q1, quadEnd, true));
                    lastControl = q1;
                    current = quadEnd;
                    break;
                case 'T':
                    var quadControl = previous is 'Q' or 'T' ? new Point(2 * current.X - lastControl.X, 2 * current.Y - lastControl.Y) : current;
                    if (!ReadPoint(out var smoothQuadEnd)) return geometry;
                    Ensure();
                    figure!.Segments.Add(new QuadraticBezierSegment(quadControl, smoothQuadEnd, true));
                    lastControl = quadControl;
                    current = smoothQuadEnd;
                    break;
                case 'A':
                    if (!TryNumber(data, ref position, out var rx) || !TryNumber(data, ref position, out var ry) ||
                        !TryNumber(data, ref position, out var rotation) || !TryFlag(data, ref position, out var large) ||
                        !TryFlag(data, ref position, out var sweep) || !ReadPoint(out var arcEnd)) return geometry;
                    Ensure();
                    figure!.Segments.Add(rx == 0 || ry == 0
                        ? new LineSegment(arcEnd, true)
                        : new ArcSegment(arcEnd, new Size(Math.Abs(rx), Math.Abs(ry)), rotation, large,
                            sweep ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true));
                    current = arcEnd;
                    break;
                default:
                    return geometry;
            }
            previous = upper;
        }
        return geometry;
    }
}
