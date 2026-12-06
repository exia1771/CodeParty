using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using Inline = System.Windows.Documents.Inline;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Friend-controlled display components inside a message: SVG pictures, media cards,
/// progress meters, GitHub-style callouts and collapsible details. Every one is built from
/// our own WPF elements; the message source never names a type, loads a resource or runs code.
/// </summary>
public static partial class RichText
{
    private const double SvgMaxDisplay = 640;

    private static readonly Dictionary<string, (SvgPicture? Picture, string? Error)> SvgCache = new(StringComparer.Ordinal);

    private static bool IsSvgInfo(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return false;
        var word = info.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return word.Equals("svg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHtmlFenceInfo(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return false;
        var word = info.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return word.Equals("html", StringComparison.OrdinalIgnoreCase)
            || word.Equals("htm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryAddHtmlCardBlock(BlockCollection blocks, string source, int key, MarkdownRender markdown)
    {
        if (!WebArtifactPackage.IsCompleteHtmlDocument(source)) return false;
        if (!markdown.InlineWebCards.TryGetValue(key, out var card))
        {
            card = ViewModels.Chat.MessageAttachmentViewModel.CreateInlineHtmlDocument(source);
            markdown.InlineWebCards[key] = card;
        }

        var gallery = new Views.Chat.AttachmentGallery
        {
            Attachments = [card],
            Margin = new Thickness(0)
        };
        blocks.Add(new BlockUIContainer(gallery) { Margin = new Thickness(0, 4, 0, 8) });
        return true;
    }

    private static string? HtmlLanguage(IElement? element)
    {
        if (element?.GetAttribute("class") is not { } classes) return null;
        foreach (var name in classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.StartsWith("language-", StringComparison.OrdinalIgnoreCase)) return name["language-".Length..];
            if (name.StartsWith("lang-", StringComparison.OrdinalIgnoreCase)) return name["lang-".Length..];
        }
        return null;
    }

    private static Color SvgInk()
        => Application.Current?.TryFindResource("Brush.Svg.Ink") is SolidColorBrush { Color: var color } ? color : Colors.Black;

    /// <summary>Parsed pictures are frozen and shared; the cache is bounded and keyed by ink and source.</summary>
    private static (SvgPicture? Picture, string? Error) LoadSvg(string source, Func<Color, (SvgPicture?, string?)> parse)
    {
        var ink = SvgInk();
        var key = ink + "\n" + source;
        if (SvgCache.TryGetValue(key, out var cached)) return cached;
        if (SvgCache.Count >= 48) SvgCache.Clear();
        var result = parse(ink);
        SvgCache[key] = result;
        return result;
    }

    private static bool TryAddSvgBlock(BlockCollection blocks, string source, out string? error)
    {
        var (picture, failure) = LoadSvg(source, ink => (SvgDrawing.FromSource(source, ink, out var reason), reason));
        error = failure ?? (picture is null ? Loc.T("Chat.0029") : null);
        if (picture is null) return false;
        blocks.Add(CodeHeader("SVG", source, Loc.T("Chat.0030")));
        blocks.Add(new BlockUIContainer(SvgView(picture, block: true)) { Margin = new Thickness(0, 0, 0, 7) });
        return true;
    }

    private static Inline SvgInline(IElement element)
    {
        var source = element.OuterHtml;
        var (picture, _) = LoadSvg(source, ink => (SvgDrawing.FromElement(element, ink, out var reason), reason));
        if (picture is null)
        {
            // Show what was sent rather than an empty space; it is plain monospace text.
            return Code(source.Length > 4000 ? source[..4000] + "…" : source, null);
        }
        return new InlineUIContainer(SvgView(picture, block: false))
        {
            BaselineAlignment = picture.Height <= 32 ? BaselineAlignment.Center : BaselineAlignment.Baseline
        };
    }

    /// <summary>An opaque canvas so authored colors stay readable in every theme; the image only scales down.</summary>
    private static FrameworkElement SvgView(SvgPicture picture, bool block)
    {
        var image = new Image
        {
            Source = picture.Image,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            MaxWidth = Math.Min(picture.Width, SvgMaxDisplay),
            MaxHeight = Math.Min(picture.Height, SvgMaxDisplay),
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var small = picture.Width <= 48 && picture.Height <= 48;
        var canvas = new Border
        {
            Child = image,
            Padding = small ? new Thickness(2) : new Thickness(8),
            BorderThickness = new Thickness(1),
            CornerRadius = block ? new CornerRadius(0, 0, 6, 6) : new CornerRadius(small ? 3 : 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = block ? new Thickness(0) : new Thickness(1, 1, 1, 1)
        };
        canvas.SetResourceReference(Border.BackgroundProperty, "Brush.Svg.Canvas");
        canvas.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var name = picture.Title is { } title ? Loc.F("Chat.0031", title) : Loc.T("Chat.0032");
        AutomationProperties.SetName(canvas, name);
        AutomationProperties.SetName(image, name);
        return canvas;
    }

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".webm", ".mov", ".m4v", ".mkv", ".avi", ".wmv" };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".ogg", ".oga", ".m4a", ".flac", ".aac", ".opus", ".wma" };

    internal static bool? IsVideoMedia(string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || destination.Any(char.IsControl)) return null;
        var path = destination;
        if (Uri.TryCreate(destination, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") path = uri.AbsolutePath;
        else
        {
            var cut = path.IndexOfAny(['?', '#']);
            if (cut >= 0) path = path[..cut];
        }
        string extension;
        try { extension = Path.GetExtension(DecodeDestination(path, true)); }
        catch (ArgumentException) { return null; }
        return VideoExtensions.Contains(extension) ? true : AudioExtensions.Contains(extension) ? false : null;
    }

    /// <summary>"视频" / "音频" when the destination names a media file by extension, otherwise null.</summary>
    internal static string? MediaKind(string? destination) => IsVideoMedia(destination) switch
    {
        true => Loc.T("Chat.0033"),
        false => Loc.T("Chat.0034"),
        null => null
    };

    private static string MediaName(string destination)
    {
        var path = destination;
        if (Uri.TryCreate(destination, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") path = uri.AbsolutePath;
        path = DecodeDestination(path, true).TrimEnd('/', '\\');
        var slash = path.LastIndexOfAny(['/', '\\']);
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.Length == 0 ? Loc.T("Chat.0035") : name;
    }

    private static string? HtmlMediaSource(IElement element)
        => element.GetAttribute("src") is { Length: > 0 } source ? source
            : element.Children.FirstOrDefault(child => child.LocalName == "source" && child.GetAttribute("src") is { Length: > 0 })?.GetAttribute("src");

    private static Inline HtmlMediaCard(IElement element, Dictionary<string, List<Token>> tokens)
    {
        var source = HtmlMediaSource(element);
        var isVideo = element.LocalName == "video";
        var file = source is not null && tokens.TryGetValue("u:" + source, out var files) ? files.FirstOrDefault().FullPath : null;
        var title = element.GetAttribute("title") ?? element.GetAttribute("aria-label");
        return MediaCard(source, isVideo, file, title);
    }

    private static string MarkdownPlainText(ContainerInline container)
    {
        var text = new System.Text.StringBuilder();
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal: text.Append(literal.Content.ToString()); break;
                case CodeInline code: text.Append(code.Content); break;
                case HtmlEntityInline entity: text.Append(entity.Transcoded.ToString()); break;
                case ContainerInline nested: text.Append(MarkdownPlainText(nested)); break;
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// A compact card for a video or audio file. Playback is handed to the default program
    /// for a verified local file, or the browser for an http(s) address; nothing is decoded
    /// or streamed inside the app. An unresolved source keeps the button disabled.
    /// </summary>
    private static Inline MediaCard(string? destination, bool isVideo, string? fullPath, string? label)
    {
        var kind = isVideo ? Loc.T("Chat.0033") : Loc.T("Chat.0034");
        Uri? web = null;
        if (destination is not null && TryWebUri(destination, out var parsed) && parsed!.Scheme is "http" or "https") web = parsed;
        var fileName = fullPath is not null ? Path.GetFileName(fullPath) : destination is not null ? MediaName(destination) : Loc.T("Chat.0035");
        var name = string.IsNullOrWhiteSpace(label) ? fileName : label.Trim();
        if (name.Length > 120) name = name[..120];

        var icon = new HubIcon { Kind = isVideo ? "Play" : "Activity", Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(Control.ForegroundProperty, "Brush.Accent");
        var title = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var detail = new TextBlock
        {
            Text = web is not null ? Loc.F("Chat.0036", kind) : name != fileName ? $"{kind} · {fileName}" : kind,
            FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        var text = new StackPanel { Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(detail);

        var play = new Button
        {
            Content = Loc.T("Chat.0037"), Padding = new Thickness(10, 2, 10, 2), VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = fullPath is not null || web is not null
        };
        if (fullPath is null && web is null)
        {
            // Only an unplayable card needs a reason; a resolved path is already the visible title.
            play.ToolTip = Loc.T("Chat.0038");
            System.Windows.Automation.AutomationProperties.SetHelpText(play, Loc.T("Chat.0038"));
        }
        ToolTipService.SetShowOnDisabled(play, true);
        play.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        AutomationProperties.SetName(play, Loc.F("Chat.0039", name));
        play.Click += (_, _) =>
        {
            if (fullPath is not null)
            {
                WorkspaceIndex.OpenWithDefaultApp(fullPath);
                return;
            }
            if (web is null) return;
            try { Process.Start(new ProcessStartInfo(web.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(play, Dock.Right);
        row.Children.Add(icon);
        row.Children.Add(play);
        row.Children.Add(text);
        var card = new Border
        {
            Child = row, Padding = new Thickness(9, 6, 5, 6), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 2, 0, 2), MinWidth = 180
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Sunken");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        AutomationProperties.SetName(card, $"{kind} {name}");
        if (fullPath is not null) card.ContextMenu = FileContextMenu(fullPath);
        return new InlineUIContainer(card) { BaselineAlignment = BaselineAlignment.Center };
    }

    private static readonly ControlTemplate MeterTemplate = CreateMeterTemplate();

    private static ControlTemplate CreateMeterTemplate()
    {
        var template = new ControlTemplate(typeof(ProgressBar));
        var root = new FrameworkElementFactory(typeof(Grid));
        var track = new FrameworkElementFactory(typeof(Border), "PART_Track");
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        track.SetResourceReference(Border.BackgroundProperty, "Brush.Meter.Track");
        track.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var indicator = new FrameworkElementFactory(typeof(Border), "PART_Indicator");
        indicator.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        indicator.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        indicator.SetResourceReference(Border.BackgroundProperty, "Brush.Meter.Fill");
        root.AppendChild(track);
        root.AppendChild(indicator);
        template.VisualTree = root;
        template.Seal();
        return template;
    }

    /// <summary>
    /// &lt;progress value max&gt; / &lt;meter value min max&gt; as a static bar with its percentage
    /// in text. A missing or invalid value is shown as "进度未知", never as an empty or full bar.
    /// </summary>
    private static Inline ProgressInline(IElement element)
    {
        static double? Read(IElement source, string name)
            => double.TryParse(source.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
        var meter = element.LocalName == "meter";
        var minimum = meter ? Read(element, "min") ?? 0 : 0;
        var maximum = Read(element, "max") ?? 1;
        var value = Read(element, "value");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 1, 0) };
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        string name;
        if (value is { } current && maximum > minimum)
        {
            var ratio = Math.Clamp((current - minimum) / (maximum - minimum), 0, 1);
            var bar = new ProgressBar
            {
                Minimum = 0, Maximum = 1, Value = ratio, Width = 150, Height = 8, Template = MeterTemplate,
                IsIndeterminate = false, VerticalAlignment = VerticalAlignment.Center, Focusable = false
            };
            label.Text = Math.Round(ratio * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "%";
            label.Margin = new Thickness(7, 0, 0, 0);
            name = Loc.F("Chat.0040", label.Text);
            AutomationProperties.SetName(bar, name);
            panel.Children.Add(bar);
        }
        else
        {
            label.Text = Loc.T("Chat.0041");
            name = label.Text;
        }
        panel.Children.Add(label);
        AutomationProperties.SetName(panel, name);
        return new InlineUIContainer(panel) { BaselineAlignment = BaselineAlignment.Center };
    }

    [GeneratedRegex(@"^\s*\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CalloutMarker();

    private static Section CalloutSection(string kind)
    {
        var (key, label, glyph) = kind.ToUpperInvariant() switch
        {
            "TIP" => ("Tip", Loc.T("Chat.0042"), "Sparkle"),
            "IMPORTANT" => ("Important", Loc.T("Chat.0043"), "Flag"),
            "WARNING" => ("Warning", Loc.T("Chat.0044"), "Shield"),
            "CAUTION" => ("Caution", Loc.T("Chat.0045"), "Stop"),
            _ => ("Note", Loc.T("Chat.0046"), "Chat")
        };
        var section = new Section { Padding = new Thickness(10, 6, 10, 2), Margin = new Thickness(0, 4, 0, 8), BorderThickness = new Thickness(3, 0, 0, 0) };
        SetThemeResource(section, Block.BorderBrushProperty, $"Brush.Callout.{key}");
        SetThemeResource(section, TextElement.BackgroundProperty, $"Brush.Callout.{key}Soft");
        SetThemeResource(section, TextElement.ForegroundProperty, "Brush.Callout.Text");
        var title = new Paragraph { Margin = new Thickness(0, 0, 0, 4), FontWeight = FontWeights.SemiBold };
        SetThemeResource(title, TextElement.ForegroundProperty, $"Brush.Callout.{key}");
        var icon = new HubIcon { Kind = glyph, Width = 15, Height = 15, Margin = new Thickness(0, 0, 5, 0) };
        icon.SetResourceReference(Control.ForegroundProperty, $"Brush.Callout.{key}");
        title.Inlines.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
        title.Inlines.Add(new Run(label));
        section.Blocks.Add(title);
        return section;
    }

    /// <summary>A quote whose first line is exactly "[!NOTE]" (or TIP/IMPORTANT/WARNING/CAUTION), as on GitHub.</summary>
    private static (string Kind, Markdig.Syntax.Inlines.Inline? Remainder)? MarkdownCallout(QuoteBlock quote, string source)
    {
        if (quote.Count == 0 || quote[0] is not ParagraphBlock { Inline: { } inline } paragraph) return null;
        var start = paragraph.Span.Start;
        if (start < 0 || start >= source.Length) return null;
        var end = source.IndexOf('\n', start);
        var match = CalloutMarker().Match(source[start..(end < 0 ? source.Length : end)]);
        if (!match.Success) return null;
        var cursor = inline.FirstChild;
        while (cursor is not null and not LineBreakInline) cursor = cursor.NextSibling;
        return (match.Groups[1].Value, cursor?.NextSibling);
    }

    private static (string Kind, IElement Marker, INode[] Remainder)? HtmlCallout(IElement quote)
    {
        if (quote.ChildNodes.FirstOrDefault(node => node is IElement || node is IText text && !IsHtmlSpace(text.Data)) is not IElement { LocalName: "p" } paragraph)
            return null;
        var nodes = paragraph.ChildNodes.ToArray();
        var lineBreak = Array.FindIndex(nodes, node => node is IElement { LocalName: "br" });
        var head = lineBreak < 0 ? nodes : nodes[..lineBreak];
        if (head.Any(node => node is not IText)) return null;
        var match = CalloutMarker().Match(string.Concat(head.Select(node => ((IText)node).Data)));
        if (!match.Success) return null;
        return (match.Groups[1].Value, paragraph, lineBreak < 0 ? [] : nodes[(lineBreak + 1)..]);
    }

    private static Section RenderHtmlCallout(IElement quote, (string Kind, IElement Marker, INode[] Remainder) callout,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens, string brush, bool inQuote = true)
    {
        var section = CalloutSection(callout.Kind);
        if (callout.Remainder.Any(IsHtmlContent))
        {
            var paragraph = MarkdownParagraph();
            RenderHtmlInlines(callout.Remainder, paragraph.Inlines, tokens, brush, inQuote: inQuote);
            section.Blocks.Add(paragraph);
        }
        var after = quote.ChildNodes.SkipWhile(node => node != callout.Marker).Skip(1).Where(IsHtmlFlowContent).ToArray();
        if (after.Length > 0) RenderHtmlBlocks(after, section.Blocks, markdown, tokens, brush, inQuote);
        return section;
    }

    /// <summary>
    /// &lt;details&gt;/&lt;summary&gt; as a toggle header followed by native, selectable content.
    /// Collapsed content is not laid out; the open state survives re-rendering of the same message.
    /// </summary>
    private static Section RenderHtmlDetails(IElement element, MarkdownRender markdown, Dictionary<string, List<Token>> tokens, string brush,
        bool inQuote = false)
    {
        var key = markdown.Html!.Keys[element];
        var summary = element.Children.FirstOrDefault(child => child.LocalName == "summary");
        var title = summary is null ? string.Empty : HtmlText(HtmlCodeText(summary)).Trim();
        if (title.Length == 0) title = Loc.T("Chat.0047");
        if (title.Length > 200) title = title[..200];
        var expanded = markdown.ExpandedDetails.TryGetValue(key, out var stored) ? stored : element.HasAttribute("open");
        var section = new Section { Margin = new Thickness(0, 2, 0, 8) };
        ApplyHtmlColors(element, section);

        var chevron = new HubIcon { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        chevron.SetResourceReference(Control.ForegroundProperty, "Brush.TextMuted");
        var label = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(chevron, Dock.Left);
        header.Children.Add(chevron);
        header.Children.Add(label);
        var toggle = new ToggleButton
        {
            Content = header, IsChecked = expanded, HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 3, 10, 3)
        };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, Loc.T("Chat.0048"));

        var body = new Section { Padding = new Thickness(12, 2, 0, 0), Margin = new Thickness(9, 3, 0, 0), BorderThickness = new Thickness(2, 0, 0, 0) };
        SetThemeResource(body, Block.BorderBrushProperty, "Brush.Border");
        var detailsThemeOwner = SelectableMessage.CurrentThemeTarget;
        section.Blocks.Add(new BlockUIContainer(toggle) { Margin = new Thickness(0) });
        void Update()
        {
            using var _ = SelectableMessage.UseThemeTarget(detailsThemeOwner);
            chevron.Kind = expanded ? "ChevronDown" : "ChevronRight";
            body.Blocks.Clear();
            if (body.Parent is not null) section.Blocks.Remove(body);
            if (!expanded) return;
            AddHtmlPaged(element, body.Blocks, markdown, tokens, brush, summary, inQuote);
            if (body.Blocks.Count > 0) section.Blocks.Add(body);
        }
        Update();
        toggle.Checked += (_, _) => { expanded = true; markdown.ExpandedDetails[key] = true; Update(); };
        toggle.Unchecked += (_, _) => { expanded = false; markdown.ExpandedDetails[key] = false; Update(); };
        return section;
    }
}
