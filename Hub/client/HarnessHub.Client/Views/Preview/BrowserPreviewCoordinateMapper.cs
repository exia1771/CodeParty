namespace HarnessHub.Client.Views.Preview;

/// <summary>Rendered rectangle of the browser frame inside its host surface, in DIPs.</summary>
internal readonly record struct BrowserPreviewContentRect(double X, double Y, double Width, double Height);

/// <summary>Mapped pointer coordinates in the remote browser's logical layout viewport.</summary>
internal readonly record struct BrowserPreviewViewportPoint(double X, double Y, bool IsInsideContent);

/// <summary>
/// Converts WPF pointer coordinates in Fit (<c>Uniform</c> centered with letterboxing) or <c>1:1</c> scroll mode
/// into logical browser <c>viewport</c> coordinates, accounting for congestion downscaling when frame pixels differ from viewport size.
/// </summary>
internal static class BrowserPreviewCoordinateMapper
{
    /// <summary>Computes the centered <c>Stretch.Uniform</c> display box inside <paramref name="containerWidth"/> x <paramref name="containerHeight"/>.</summary>
    public static BrowserPreviewContentRect ComputeFitContentRect(
        double containerWidth,
        double containerHeight,
        double contentWidth,
        double contentHeight)
    {
        if (containerWidth <= 0 || containerHeight <= 0 || contentWidth <= 0 || contentHeight <= 0)
            return default;

        var scale = Math.Min(containerWidth / contentWidth, containerHeight / contentHeight);
        var drawWidth = contentWidth * scale;
        var drawHeight = contentHeight * scale;
        var offsetX = (containerWidth - drawWidth) * 0.5;
        var offsetY = (containerHeight - drawHeight) * 0.5;
        return new BrowserPreviewContentRect(offsetX, offsetY, drawWidth, drawHeight);
    }

    /// <summary>Maps a pointer position in a <c>Stretch.Uniform</c> container into logical browser <c>viewport</c> coordinates.</summary>
    public static bool TryMapFitPoint(
        double pointerX,
        double pointerY,
        double containerWidth,
        double containerHeight,
        double frameWidth,
        double frameHeight,
        double viewportWidth,
        double viewportHeight,
        bool clampOutsideToBounds,
        out BrowserPreviewViewportPoint mapped)
    {
        var aspectWidth = frameWidth > 0 ? frameWidth : viewportWidth;
        var aspectHeight = frameHeight > 0 ? frameHeight : viewportHeight;
        var rect = ComputeFitContentRect(containerWidth, containerHeight, aspectWidth, aspectHeight);
        return TryMapContentRectPoint(pointerX, pointerY, rect, viewportWidth, viewportHeight, clampOutsideToBounds, out mapped);
    }

    /// <summary>Maps a pointer position relative to an actual-size (<c>Stretch.None</c>) image surface into logical browser <c>viewport</c> coordinates.</summary>
    public static bool TryMapActualSizePoint(
        double pointerXOnImage,
        double pointerYOnImage,
        double renderedImageWidth,
        double renderedImageHeight,
        double viewportWidth,
        double viewportHeight,
        bool clampOutsideToBounds,
        out BrowserPreviewViewportPoint mapped)
    {
        var rect = new BrowserPreviewContentRect(0, 0, renderedImageWidth, renderedImageHeight);
        return TryMapContentRectPoint(pointerXOnImage, pointerYOnImage, rect, viewportWidth, viewportHeight, clampOutsideToBounds, out mapped);
    }

    /// <summary>Maps a pointer position inside a scrolled <c>1:1</c> viewport (adding scroll offsets) into logical browser <c>viewport</c> coordinates.</summary>
    public static bool TryMapScrolledPoint(
        double viewportPointerX,
        double viewportPointerY,
        double horizontalOffset,
        double verticalOffset,
        double renderedImageWidth,
        double renderedImageHeight,
        double viewportWidth,
        double viewportHeight,
        bool clampOutsideToBounds,
        out BrowserPreviewViewportPoint mapped) =>
        TryMapActualSizePoint(
            viewportPointerX + horizontalOffset,
            viewportPointerY + verticalOffset,
            renderedImageWidth,
            renderedImageHeight,
            viewportWidth,
            viewportHeight,
            clampOutsideToBounds,
            out mapped);

    /// <summary>Maps a pointer position relative to a known displayed <paramref name="contentRect"/> into logical <c>viewport</c> coordinates.</summary>
    public static bool TryMapContentRectPoint(
        double pointerX,
        double pointerY,
        BrowserPreviewContentRect contentRect,
        double viewportWidth,
        double viewportHeight,
        bool clampOutsideToBounds,
        out BrowserPreviewViewportPoint mapped)
    {
        if (contentRect.Width <= 0 || contentRect.Height <= 0 || viewportWidth <= 0 || viewportHeight <= 0 ||
            double.IsNaN(pointerX) || double.IsNaN(pointerY))
        {
            mapped = default;
            return false;
        }

        var u = (pointerX - contentRect.X) / contentRect.Width;
        var v = (pointerY - contentRect.Y) / contentRect.Height;
        var inside = u >= 0d && u <= 1d && v >= 0d && v <= 1d;
        if (!inside && !clampOutsideToBounds)
        {
            mapped = default;
            return false;
        }

        var clampedU = Math.Clamp(u, 0d, 1d);
        var clampedV = Math.Clamp(v, 0d, 1d);
        var maxX = viewportWidth > 1d ? viewportWidth - 1d : viewportWidth;
        var maxY = viewportHeight > 1d ? viewportHeight - 1d : viewportHeight;
        var vx = Math.Clamp(Math.Round(clampedU * viewportWidth, 2), 0d, maxX);
        var vy = Math.Clamp(Math.Round(clampedV * viewportHeight, 2), 0d, maxY);
        mapped = new BrowserPreviewViewportPoint(vx, vy, inside);
        return true;
    }
}
