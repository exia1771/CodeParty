using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>Native, selectable message text. Only locally constructed document elements are displayed.</summary>
public sealed class SelectableMessage : RichTextBox
{
    public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
        nameof(LineHeight), typeof(double), typeof(SelectableMessage),
        new PropertyMetadata(21d, (owner, args) => ((SelectableMessage)owner).Document.LineHeight = (double)args.NewValue));

    public double LineHeight
    {
        get => (double)GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(SelectableMessage),
        new PropertyMetadata(null, (owner, args) =>
        {
            var value = (string?)args.NewValue ?? string.Empty;
            ((SelectableMessage)owner).ReplaceInlines(inlines => inlines.Add(new Run(value)), false, value);
        }));

    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private Point _mouseDown;
    private bool _selecting;
    private Hyperlink? _pressedLink;
    private TextPointer? _linkSelectionStart;
    private WidthCache? _widthCache;
    private (Span Span, InlineMessageBox Box)[] _inlineBoxes = [];
    private (TextPointer Start, TextPointer End, EmojiGlyph Glyph)[] _emoji = [];
    private static readonly FontFamily EmojiFontFamily = new("Segoe UI Emoji");
    private bool _hasUnsupportedPresentationSelector;
    private readonly EmojiLayer _emojiLayer;
    private bool _changingDocument;
    private int _selectionRevision;
    private ContextMenu? _selectionMenu;
    [ThreadStatic]
    private static SelectableMessage? s_themeTarget;
    private sealed class ThemeBinding(WeakReference<TextElement> element, DependencyProperty property, string key, object? lastApplied)
    {
        public WeakReference<TextElement> Element { get; } = element;
        public DependencyProperty Property { get; } = property;
        public string Key { get; } = key;
        public object? LastApplied { get; set; } = lastApplied;
    }

    private readonly List<ThemeBinding> _themeBindings = [];
    private readonly Dictionary<string, object?> _themeCache = new(StringComparer.Ordinal);
    internal int SelectionRevision => _selectionRevision;

    static SelectableMessage() => ColorEmoji.Prewarm();

    private static void OnThemeSentinelChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        if (!Equals(args.OldValue, args.NewValue)) ((SelectableMessage)owner).RefreshThemeResources();
    }

    private static readonly DependencyProperty InlineBoxContrastProperty = DependencyProperty.Register(
        "InlineBoxContrast", typeof(bool), typeof(SelectableMessage),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeSentinelChanged));
    private static readonly DependencyProperty InlineBoxFillProperty = DependencyProperty.Register(
        "InlineBoxFill", typeof(Brush), typeof(SelectableMessage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeSentinelChanged));
    private static readonly DependencyProperty InlineBoxBorderProperty = DependencyProperty.Register(
        "InlineBoxBorder", typeof(Brush), typeof(SelectableMessage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeSentinelChanged));
    private static readonly DependencyProperty ThemeTextSentinelProperty = DependencyProperty.Register(
        "ThemeTextSentinel", typeof(Brush), typeof(SelectableMessage), new PropertyMetadata(null, OnThemeSentinelChanged));
    private static readonly DependencyProperty ThemeMentionSentinelProperty = DependencyProperty.Register(
        "ThemeMentionSentinel", typeof(Brush), typeof(SelectableMessage), new PropertyMetadata(null, OnThemeSentinelChanged));

    private sealed record WidthCache(double Width, double PixelsPerDip, string Culture, object? CodeFont, object? MentionFont);

    // Texts above this length are laid out at the available width instead of measuring an
    // unwrapped natural width (P7: long single paragraphs made recycling and scrolling janky).
    private const int LongTextNoNaturalWidth = 4096;

    public SelectableMessage()
    {
        // The colour emoji layer is this control's own last visual child, so it moves, fades and clips with the bubble
        // (an adorner lagged behind the new-message slide-in: 2026-11-08 Exia “先在靠下的位置出现，然后再居中”).
        _emojiLayer = new EmojiLayer(this);
        AddVisualChild(_emojiLayer);
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        IsDocumentEnabled = true;
        DataContextChanged += OnDataContextChanged;
        IsUndoEnabled = false;
        AcceptsReturn = false;
        AllowDrop = false;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(StyleProperty, "SelectableMessage");
        SetResourceReference(SelectionBrushProperty, "Brush.Accent");
        SetResourceReference(InlineBoxContrastProperty, SystemParameters.HighContrastKey);
        SetResourceReference(InlineBoxFillProperty, "Brush.Surface.Sunken");
        SetResourceReference(InlineBoxBorderProperty, "Brush.Border");
        SetResourceReference(ThemeTextSentinelProperty, "Brush.Text");
        SetResourceReference(ThemeMentionSentinelProperty, "Brush.MentionText");
        Document = new FlowDocument(new Paragraph { Margin = new Thickness(0) })
        {
            PagePadding = new Thickness(0),
            LineHeight = 21
        };
        TextChanged += (_, _) =>
        {
            _widthCache = null;
            _inlineBoxes = InlineBoxes(Document.Blocks).ToArray();
            InvalidateVisual();
            _emojiLayer.InvalidateVisual();
        };
        SelectionChanged += (_, _) => { if (!_changingDocument) _selectionRevision++; };
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
            (_, args) => { Presentation.ClipboardText.TrySet(Selection.Text); args.Handled = true; },
            (_, args) => { args.CanExecute = !Selection.IsEmpty; args.Handled = true; }));
        // The selection menu is built on open (P9); without a selection the containing item's
        // message menu opens instead. Ctrl+A still selects all.
        System.Windows.Automation.AutomationProperties.SetHelpText(this, Loc.T("Chat.0061"));
    }

    internal InlineCollection Inlines => SingleParagraph().Inlines;

    internal (int Start, int End, int Revision) CaptureSelectionOffsets() =>
        (DocumentTextOffset(Selection.Start), DocumentTextOffset(Selection.End), _selectionRevision);

    internal void RestoreSelectionOffsets(int start, int end)
    {
        // An unfocused empty caret is not a user selection. Restoring it asks RichTextBox to bring its caret into view,
        // which can scroll the enclosing conversation even while this body is cached outside the viewport.
        if (start == end && !IsKeyboardFocusWithin) return;
        if (DocumentTextOffset(Selection.Start) == start && DocumentTextOffset(Selection.End) == end) return;
        var from = AtDocumentTextOffset(start);
        var to = AtDocumentTextOffset(end);
        if (Selection.Start.CompareTo(from) == 0 && Selection.End.CompareTo(to) == 0) return;
        var previous = _changingDocument;
        _changingDocument = true;
        try { Selection.Select(from, to); }
        finally { _changingDocument = previous; }
    }

    internal static SelectableMessage? CurrentThemeTarget => s_themeTarget;

    internal static ThemeScope UseThemeTarget(SelectableMessage? target) => new(target);

    internal readonly struct ThemeScope : IDisposable
    {
        private readonly SelectableMessage? _previous;

        internal ThemeScope(SelectableMessage? target)
        {
            _previous = s_themeTarget;
            if (target is not null) s_themeTarget = target;
        }

        public void Dispose() => s_themeTarget = _previous;
    }

    internal void BindThemeResource(TextElement element, DependencyProperty property, string key)
    {
        var value = ResolveThemeResource(key);
        if (value is not null) element.SetValue(property, value);
        _themeBindings.Add(new ThemeBinding(new WeakReference<TextElement>(element), property, key, value));
    }

    private object? ResolveThemeResource(string key)
    {
        if (_themeCache.TryGetValue(key, out var cached)) return cached;
        var resolved = TryFindResource(key);
        _themeCache[key] = resolved;
        return resolved;
    }

    private void RefreshThemeResources()
    {
        _themeCache.Clear();
        if (_themeBindings.Count == 0) return;
        var began = false;
        var previous = _changingDocument;
        try
        {
            for (var i = _themeBindings.Count - 1; i >= 0; i--)
            {
                var binding = _themeBindings[i];
                if (!binding.Element.TryGetTarget(out var element))
                {
                    _themeBindings.RemoveAt(i);
                    continue;
                }
                // Preserve explicit CSS styles (ClearValue before Style) and local overrides
                // such as MarkEmoji's Transparent foreground or Segoe UI Emoji font.
                if (!Equals(element.ReadLocalValue(binding.Property), binding.LastApplied))
                {
                    _themeBindings.RemoveAt(i);
                    continue;
                }
                var value = ResolveThemeResource(binding.Key);
                if (Equals(binding.LastApplied, value)) continue;
                if (!began)
                {
                    _changingDocument = true;
                    BeginChange();
                    began = true;
                }
                if (value is null) element.ClearValue(binding.Property);
                else element.SetValue(binding.Property, value);
                binding.LastApplied = value;
            }
        }
        finally
        {
            if (began)
            {
                EndChange();
                _changingDocument = previous;
            }
        }
    }

    /// <summary>Append semantic content without detaching existing pointers, selection, links or search location markers.</summary>
    internal void AppendDocumentContent(Action append)
    {
        var selected = !Selection.IsEmpty || IsKeyboardFocusWithin ? CaptureSelectionOffsets() : ((int Start, int End, int Revision)?)null;
        var from = Document.ContentEnd.GetPositionAtOffset(-1, LogicalDirection.Backward) ?? Document.ContentStart;
        var previousTarget = s_themeTarget;
        s_themeTarget = this;
        _changingDocument = true;
        BeginChange();
        try
        {
            append();
            MarkEmoji(from);
            if (selected is { } saved) RestoreSelectionOffsets(saved.Start, saved.End);
        }
        finally { EndChange(); _changingDocument = false; s_themeTarget = previousTarget; }
        InvalidateMeasure();
    }

    internal void ReplaceInlines(Action<InlineCollection> render, bool preserveSelection, string? sourceHint = null)
    {
        if (Document.Blocks.Count != 1 || Document.Blocks.FirstBlock is not Paragraph paragraph)
        {
            ReplaceBlocks(blocks =>
            {
                var replacement = new Paragraph { Margin = new Thickness(0) };
                render(replacement.Inlines);
                blocks.Add(replacement);
            }, preserveSelection, sourceHint);
            return;
        }
        var start = preserveSelection ? DocumentTextOffset(Selection.Start) : 0;
        var end = preserveSelection ? DocumentTextOffset(Selection.End) : 0;
        CancelLinkGesture();
        _themeBindings.Clear();
        var previousTarget = s_themeTarget;
        s_themeTarget = this;
        _changingDocument = true;
        BeginChange();
        try
        {
            paragraph.Inlines.Clear();
            // A recycled one-paragraph document may previously have been a styled HTML
            // heading. Plain text must inherit the current message's font and alignment.
            var values = paragraph.GetLocalValueEnumerator();
            var properties = new List<DependencyProperty>();
            while (values.MoveNext()) if (!values.Current.Property.ReadOnly) properties.Add(values.Current.Property);
            foreach (var property in properties) paragraph.ClearValue(property);
            paragraph.Margin = new Thickness(0);
            render(paragraph.Inlines);
            MarkEmoji(sourceHint: sourceHint);
            if (preserveSelection)
            {
                RestoreSelectionOffsets(start, end);
            }
            else if (!Selection.IsEmpty)
            {
                Selection.Select(Document.ContentStart, Document.ContentStart);
            }
        }
        finally { EndChange(); _changingDocument = false; s_themeTarget = previousTarget; }
    }

    internal void ReplaceBlocks(Action<BlockCollection> render, bool preserveSelection, string? sourceHint = null)
    {
        // TextRange accounts for paragraph, list and table separators as well as text runs.
        // Its plain-text offsets survive new Span/Hyperlink wrappers and new block instances.
        var start = preserveSelection ? DocumentTextOffset(Selection.Start) : 0;
        var end = preserveSelection ? DocumentTextOffset(Selection.End) : 0;
        CancelLinkGesture();
        _themeBindings.Clear();
        var previousTarget = s_themeTarget;
        s_themeTarget = this;
        _changingDocument = true;
        BeginChange();
        try
        {
            Document.Blocks.Clear();
            render(Document.Blocks);
            if (Document.Blocks.Count == 0) Document.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
            MarkEmoji(sourceHint: sourceHint);
            if (preserveSelection)
            {
                RestoreSelectionOffsets(start, end);
            }
            else if (!Selection.IsEmpty)
            {
                Selection.Select(Document.ContentStart, Document.ContentStart);
            }
        }
        finally { EndChange(); _changingDocument = false; s_themeTarget = previousTarget; }
        InvalidateMeasure();
    }

    /// <summary>
    /// Colour emoji (2026-11-08 Exia：“这个 emoji 没颜色，没灵魂”): the characters stay in the document — selection, copy,
    /// search offsets and width measurement are unchanged — but are made transparent, and <see cref="EmojiLayer"/> (this
    /// control's last visual child) paints their colour drawing above the document. Above, not underneath: paragraph,
    /// table-cell and code-block backgrounds are drawn by the document over this control's own rendering and would hide it.
    /// </summary>
    private void MarkEmoji(TextPointer? appendedFrom = null, string? sourceHint = null)
    {
        if (appendedFrom is null && sourceHint is not null && !sourceHint.Contains('&') &&
            !ColorEmoji.MayContainEmojiOrSelector(sourceHint))
        {
            _emoji = [];
            _hasUnsupportedPresentationSelector = false;
            return;
        }
        var found = new List<(TextPointer, TextPointer, EmojiGlyph)>();
        var hasUnmatchedSelector = false;
        if (appendedFrom is not null) found.AddRange(_emoji);
        for (var pointer = appendedFrom ?? Document.ContentStart; pointer is not null; pointer = pointer.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
            var text = pointer.GetTextInRun(LogicalDirection.Forward);
            var emoji = ColorEmoji.Find(text);
            var emojiIndex = 0;
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] != '\uFE0F') continue;
                while (emojiIndex < emoji.Count && emoji[emojiIndex].Item1 + emoji[emojiIndex].Item2 <= index) emojiIndex++;
                if (emojiIndex < emoji.Count && emoji[emojiIndex].Item1 <= index) continue;
                hasUnmatchedSelector = true;
                break;
            }
            if (emoji.Count == 0) continue;
            foreach (var (start, length, glyph) in emoji)
            {
                if (pointer.GetPositionAtOffset(start) is not { } from || from.GetPositionAtOffset(length) is not { } to) continue;
                found.Add((from, to, glyph));
            }
        }
        foreach (var (from, to, _) in found.Skip(appendedFrom is null ? 0 : _emoji.Length))
        {
            var range = new TextRange(from, to);
            range.ApplyPropertyValue(TextElement.FontFamilyProperty, EmojiFontFamily);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, Brushes.Transparent);
        }
        _hasUnsupportedPresentationSelector = (appendedFrom is not null && _hasUnsupportedPresentationSelector)
            || hasUnmatchedSelector;
        _emoji = found.ToArray();
    }

    // The template's root stays child 0; the colour emoji layer is drawn after it, i.e. above the document text.
    protected override int VisualChildrenCount => base.VisualChildrenCount + 1;

    protected override Visual GetVisualChild(int index) =>
        index < base.VisualChildrenCount ? base.GetVisualChild(index) : _emojiLayer;

    private void DrawEmoji(DrawingContext drawingContext)
    {
        if (_emoji.Length == 0 || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        foreach (var (start, end, glyph) in _emoji)
        {
            if (!start.HasValidLayout || !end.HasValidLayout) continue;
            // Font changes reflow the existing document without re-marking its emoji.
            var size = start.Parent is TextElement element ? element.FontSize : FontSize;
            var leading = start.GetCharacterRect(LogicalDirection.Forward);
            var trailing = end.GetCharacterRect(LogicalDirection.Backward);
            if (leading.IsEmpty || trailing.IsEmpty) continue;
            // Fonts of different heights report different tops on one line: compare by vertical overlap.
            var middle = (trailing.Top + trailing.Bottom) / 2;
            var sameLine = middle >= leading.Top && middle <= leading.Bottom;
            var width = sameLine && trailing.Left > leading.Left ? trailing.Left - leading.Left : glyph.WidthEm * size;
            ColorEmoji.Draw(drawingContext, glyph, new Rect(leading.Left, leading.Top, width, leading.Height), size);
        }
        drawingContext.Pop();
    }

    /// <summary>Paints the owner's colour emoji above its document. Never hit-tested: selection, links and menus stay the document's.</summary>
    private sealed class EmojiLayer : FrameworkElement
    {
        private readonly SelectableMessage owner;

        public EmojiLayer(SelectableMessage owner)
        {
            this.owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
        }

        protected override void OnRender(DrawingContext drawingContext) => owner.DrawEmoji(drawingContext);
    }

    private Paragraph SingleParagraph()
    {
        if (Document.Blocks.Count == 1 && Document.Blocks.FirstBlock is Paragraph paragraph) return paragraph;
        Document.Blocks.Clear();
        paragraph = new Paragraph { Margin = new Thickness(0) };
        Document.Blocks.Add(paragraph);
        return paragraph;
    }

    private void CancelLinkGesture()
    {
        // Async formatting may replace a captured link's Run. Cancel that gesture before its
        // TextPointer is detached; the user can start another drag against the new document.
        _pressedLink = null;
        _linkSelectionStart = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var diagnostic = RichText.BeginLongMeasureDiagnostic(this);
        try
        {
        RichText.EnsureRendered(this);
        ConfigurePresentationSelectorFallback();
        // The full source is known before parsing/appending finishes. In particular, its first exact 4096-character
        // semantic chunk must not pay for an unwrapped FormattedText just because later characters are still pending.
        if ((RichText.GetText(this) ?? Text)?.Length > LongTextNoNaturalWidth)
        {
            if (double.IsPositiveInfinity(constraint.Width)) constraint.Width = Math.Min(MaxWidth, 680);
            return base.MeasureOverride(constraint);
        }
        if (Document.Blocks.Count != 1 || Document.Blocks.FirstBlock is not Paragraph paragraph || paragraph.TextAlignment != TextAlignment.Left)
        {
            // Lists and tables need a page width to wrap against. Their natural width must
            // never grow the surrounding message beyond the conversation's available space.
            if (double.IsPositiveInfinity(constraint.Width)) constraint.Width = Math.Min(MaxWidth, 680);
            return base.MeasureOverride(constraint);
        }
        // RichTextBox fills the available page width even for a two-character message.
        // Bound the native document by its unwrapped text width, while allowing long text to
        // use the actual available width and retain native FlowDocument line wrapping.
        // A long paragraph skips the natural-width measurement: laying out 20k characters
        // unwrapped on every recycle is far more expensive than wrapping at the available width (P7).
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var culture = CultureInfo.CurrentUICulture;
        var codeFont = TryFindResource("Font.Code");
        var mentionFont = TryFindResource("Font.Mention");
        if (_widthCache is not { } cached || cached.PixelsPerDip != pixelsPerDip || cached.Culture != culture.Name ||
            !Equals(cached.CodeFont, codeFont) || !Equals(cached.MentionFont, mentionFont))
        {
            // A single Run already supplies the complete typeface. Avoid splitting
            // and restyling its text on every newly realized history row.
            var single = paragraph.Inlines.FirstInline is Run { NextInline: null } only ? only : null;
            var runs = single is null ? Runs(paragraph.Inlines).ToArray() : Array.Empty<Run>();
            if ((single?.Text.Length ?? runs.Sum(run => run.Text.Length)) > LongTextNoNaturalWidth)
            {
                if (double.IsPositiveInfinity(constraint.Width)) constraint.Width = Math.Min(MaxWidth, 680);
                return base.MeasureOverride(constraint);
            }
            var text = single?.Text ?? string.Concat(runs.Select(run => run.Text));
            var width = 0d;
            if (text.Length > 0)
            {
                var font = single is null ? new Typeface(FontFamily, FontStyle, FontWeight, FontStretch)
                    : new Typeface(single.FontFamily, single.FontStyle, single.FontWeight, single.FontStretch);
                var formatted = new FormattedText(text, culture, FlowDirection, font, single?.FontSize ?? FontSize, Foreground, pixelsPerDip);
                var offset = 0;
                foreach (var run in runs)
                {
                    if (run.Text.Length > 0)
                    {
                        formatted.SetFontFamily(run.FontFamily, offset, run.Text.Length);
                        formatted.SetFontSize(run.FontSize, offset, run.Text.Length);
                        formatted.SetFontWeight(run.FontWeight, offset, run.Text.Length);
                        formatted.SetFontStyle(run.FontStyle, offset, run.Text.Length);
                        formatted.SetFontStretch(run.FontStretch, offset, run.Text.Length);
                    }
                    offset += run.Text.Length;
                }
                width = formatted.WidthIncludingTrailingWhitespace;
            }
            if (single is null) width += InlineSpacingWidth(paragraph.Inlines);
            _widthCache = cached = new WidthCache(width, pixelsPerDip, culture.Name, codeFont, mentionFont);
        }
        if (cached.Width > 0)
        {
            var inset = Padding.Left + Padding.Right + BorderThickness.Left + BorderThickness.Right
                + Document.PagePadding.Left + Document.PagePadding.Right;
            // At fractional DPI the bubble can round the measured width down on its next layout pass.
            // Reserve one physical pixel for that rounding, never exceeding the available column.
            var naturalWidth = Math.Ceiling(cached.Width + inset) + 1 / pixelsPerDip;
            constraint.Width = Math.Min(constraint.Width, naturalWidth);
        }
        return base.MeasureOverride(constraint);
        }
        finally { RichText.EndLongMeasureDiagnostic(diagnostic); }
    }

    private void ConfigurePresentationSelectorFallback()
    {
        var pageWidth = double.NaN;
        if (_hasUnsupportedPresentationSelector)
        {
            // PTS can fail fast while replaying a wrapped line with an unsupported VS16 sequence.
            // Preserve its characters and native selection/search, and scroll this exceptional
            // document inside the bubble rather than asking PTS to break the unsafe line.
            var textLength = new TextRange(Document.ContentStart, Document.ContentEnd).Text.Length;
            var width = 64d;
            var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            for (var pointer = Document.ContentStart; pointer is not null && pointer.CompareTo(Document.ContentEnd) < 0;
                 pointer = pointer.GetNextContextPosition(LogicalDirection.Forward))
            {
                if (pointer.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
                var text = pointer.GetTextInRun(LogicalDirection.Forward);
                var element = pointer.Parent as TextElement;
                var size = element?.FontSize ?? FontSize;
                // Sum unwrapped run widths as a conservative document-wide bound. Measuring at
                // the control font alone underestimates Markdown headings and styled HTML runs.
                if (textLength > LongTextNoNaturalWidth)
                    width += text.Length * size * 2;
                else
                {
                    var typeface = new Typeface(element?.FontFamily ?? FontFamily,
                        element?.FontStyle ?? FontStyle, element?.FontWeight ?? FontWeight,
                        element?.FontStretch ?? FontStretch);
                    width += new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection,
                        typeface, size, Foreground, pixelsPerDip).WidthIncludingTrailingWhitespace;
                }
            }
            pageWidth = Math.Clamp(Math.Ceiling(width), 1, 1_000_000);
        }
        if (!Document.PageWidth.Equals(pageWidth)) Document.PageWidth = pageWidth;
        HorizontalScrollBarVisibility = _hasUnsupportedPresentationSelector ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        var diagnostic = RichText.BeginLongMeasureDiagnostic(this);
        try
        {
        var result = base.ArrangeOverride(arrangeBounds);
        if (_inlineBoxes.Length > 0) InvalidateVisual();
        _emojiLayer.Arrange(new Rect(result));
        if (_emoji.Length > 0) _emojiLayer.InvalidateVisual();
        return result;
        }
        finally { RichText.EndLongArrangeDiagnostic(diagnostic); }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_inlineBoxes.Length == 0 || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        var contrast = (bool)GetValue(InlineBoxContrastProperty);
        foreach (var (span, box) in _inlineBoxes) box.Draw(drawingContext, this, span, contrast);
        drawingContext.Pop();
    }

    private static double InlineSpacingWidth(InlineCollection inlines)
    {
        var width = 0d;
        foreach (var inline in inlines)
        {
            if (inline is InlineUIContainer { Child: InlineMessageSpacer spacer }) width += spacer.Width;
            else if (inline is InlineUIContainer { Child: FrameworkElement embedded })
            {
                // SVG pictures, media cards and meters are part of the line's natural width;
                // otherwise a short caption would squeeze the picture down to the caption's width.
                embedded.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                width += embedded.DesiredSize.Width;
            }
            else if (inline is Span span) width += InlineSpacingWidth(span.Inlines);
        }
        return width;
    }

    private static IEnumerable<(Span Span, InlineMessageBox Box)> InlineBoxes(BlockCollection blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Paragraph paragraph:
                    foreach (var box in InlineBoxes(paragraph.Inlines)) yield return box;
                    break;
                case Section section:
                    foreach (var box in InlineBoxes(section.Blocks)) yield return box;
                    break;
                case System.Windows.Documents.List list:
                    foreach (var item in list.ListItems)
                        foreach (var box in InlineBoxes(item.Blocks)) yield return box;
                    break;
                case Table table:
                    foreach (var rows in table.RowGroups)
                        foreach (var row in rows.Rows)
                            foreach (var cell in row.Cells)
                                foreach (var box in InlineBoxes(cell.Blocks)) yield return box;
                    break;
            }
        }
    }

    private static IEnumerable<(Span Span, InlineMessageBox Box)> InlineBoxes(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is not Span span) continue;
            if (RichText.GetInlineBox(span) is { } box) yield return (span, box);
            foreach (var nested in InlineBoxes(span.Inlines)) yield return nested;
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs args)
    {
        if (args.Property == FontFamilyProperty || args.Property == FontSizeProperty ||
            args.Property == FontWeightProperty || args.Property == FontStyleProperty ||
            args.Property == FontStretchProperty || args.Property == FlowDirectionProperty ||
            args.Property == LanguageProperty)
        {
            _widthCache = null;
        }
        base.OnPropertyChanged(args);
    }

    private static IEnumerable<Run> Runs(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) yield return run;
            else if (inline is LineBreak) yield return new Run("\n");
            else if (inline is Span span)
            {
                foreach (var nested in Runs(span.Inlines)) yield return nested;
            }
        }
    }

    private int DocumentTextOffset(TextPointer pointer)
        => new TextRange(Document.ContentStart, pointer).Text.Length;

    private TextPointer AtDocumentTextOffset(int offset)
    {
        if (offset == 0) return Document.ContentStart;
        // A selection can include the last paragraph terminator. ContentEnd preserves that
        // terminator, whereas GetInsertionPosition would clamp it to the last text caret.
        if (offset >= DocumentTextOffset(Document.ContentEnd)) return Document.ContentEnd;
        // Search positions by their textual prefix, rather than reusing old structural
        // symbol offsets: formatting adds symbols without adding selectable characters.
        var start = Document.ContentStart;
        var low = 0;
        var high = start.GetOffsetToPosition(Document.ContentEnd);
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var candidate = start.GetPositionAtOffset(middle)!;
            if (DocumentTextOffset(candidate) < offset) low = middle + 1;
            else high = middle;
        }
        // Select normalizes the endpoints itself. Forcing an insertion position here can
        // cross a paragraph boundary and add/remove its CRLF from the copied selection.
        return start.GetPositionAtOffset(low)!;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        // Under VirtualizationMode="Recycling", containers are reused across messages; clear prior
        // text selection and selection menus so an unselected recycled bubble never inherits them.
        if (args.OldValue is null || ReferenceEquals(args.OldValue, args.NewValue))
        {
            return;
        }

        ClearSelectionState();
        if (ReferenceEquals(ContextMenu, _selectionMenu) && _selectionMenu is not null)
        {
            _selectionMenu.IsOpen = false;
            ClearValue(ContextMenuProperty);
        }

        _selectionMenu = null;
    }

    private void ClearSelectionState()
    {
        CancelLinkGesture();
        _mouseDown = default;
        _selecting = false;
        if (!Selection.IsEmpty)
        {
            Selection.Select(Document.ContentStart, Document.ContentStart);
            _selectionRevision++;
        }
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs args)
    {
        if (!Selection.IsEmpty)
        {
            var menu = SelectionMenu();
            _selectionMenu = menu;
            ContextMenu = menu;
            OpenMenu(menu, args, Selection.Start);
            return;
        }

        var keyboard = args.CursorLeft == -1;
        var link = LinkFrom(args.OriginalSource as DependencyObject)
            ?? (keyboard ? LinkFrom(Keyboard.FocusedElement as DependencyObject) : LinkAt(Mouse.GetPosition(this)));
        if (link?.ContextMenu is { } fileMenu)
        {
            OpenMenu(fileMenu, args, link.ContentStart);
            return;
        }

        // Suppress the RichTextBox default edit menu, and let the containing item own it.
        var parent = VisualTreeHelper.GetParent(this);
        while (parent is not null)
        {
            if (parent is FrameworkElement { ContextMenu: { } menu } owner)
            {
                if (_selectionMenu is { IsOpen: true } openSelection)
                {
                    openSelection.IsOpen = false;
                }

                menu.PlacementTarget = owner;
                menu.Placement = keyboard ? PlacementMode.RelativePoint : PlacementMode.MousePoint;
                menu.PlacementRectangle = keyboard && Selection.Start.GetCharacterRect(LogicalDirection.Forward) is { IsEmpty: false } rect
                    ? new Rect(TranslatePoint(rect.BottomLeft, owner), rect.Size)
                    : Rect.Empty;
                menu.IsOpen = true;
                args.Handled = true;
                return;
            }
            parent = VisualTreeHelper.GetParent(parent);
        }
        base.OnContextMenuOpening(args);
    }

    /// <summary>
    /// With a selection: 复制选中文字 / 回复 / 引用 / 复制全部 / 复制 Markdown 源文 (P9). The message menu's
    /// reply, quote and copy commands live on the owning group, reached through the bubble's Tag.
    /// </summary>
    private ContextMenu SelectionMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = Loc.T("Chat.0062"), Command = ApplicationCommands.Copy, CommandTarget = this });
        var message = DataContext as MessageItemViewModel;
        var group = OwningGroup();
        if (message is { ShowsReplyAction: true } && group?.ReplyCommand is { } reply)
        {
            menu.Items.Add(new MenuItem { Header = Loc.T("Chat.0063"), Command = reply, CommandParameter = message });
        }

        if (message is { HasBody: true } && group?.QuoteCommand is { } quote)
        {
            menu.Items.Add(new MenuItem { Header = Loc.T("Chat.0809"), Command = quote, CommandParameter = message });
        }

        if (group?.CopyCommand is { } copy)
        {
            menu.Items.Add(new MenuItem { Header = Loc.T("Chat.0064"), Command = copy, CommandParameter = message });
        }

        if (!RichText.GetIsPlainText(this) || group?.CopyCommand is null)
        {
            var copySource = new MenuItem { Header = Loc.T(RichText.GetIsPlainText(this) ? "Chat.0064" : "Chat.0065") };
            copySource.Click += (_, _) => Presentation.ClipboardText.TrySet(RichText.GetText(this) ?? Text ?? string.Empty);
            menu.Items.Add(copySource);
        }
        return menu;
    }

    private GroupViewModel? OwningGroup()
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is FrameworkElement { Tag: GroupViewModel group }) return group;
            if (parent is ChatHistoryHost { SelectedGroup: { } hostGroup }) return hostGroup;
            if (parent is FrameworkElement { DataContext: GroupViewModel dataGroup }) return dataGroup;
        }

        return null;
    }

    private void OpenMenu(ContextMenu menu, ContextMenuEventArgs args, TextPointer anchor)
    {
        menu.PlacementTarget = this;
        menu.Placement = args.CursorLeft == -1 ? PlacementMode.RelativePoint : PlacementMode.MousePoint;
        menu.PlacementRectangle = args.CursorLeft == -1
            ? anchor.GetCharacterRect(LogicalDirection.Forward)
            : Rect.Empty;
        menu.IsOpen = true;
        args.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs args)
    {
        // The message itself has no scroll viewport. Keep wheel navigation with the enclosing
        // conversation (or the topic's bounded root-message viewer).
        if (VisualTreeHelper.GetParent(this) is UIElement parent)
        {
            parent.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = parent
            });
            args.Handled = true;
            return;
        }
        base.OnMouseWheel(args);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        _mouseDown = args.GetPosition(this);
        _selecting = false;
        _pressedLink = LinkAt(_mouseDown);
        if (_pressedLink is not null)
        {
            // Own this gesture so a path supports both ordinary click and drag-to-select.
            // Hyperlink's built-in mouse capture would otherwise turn the drag into a click.
            Focus();
            _linkSelectionStart = GetPositionFromPoint(_mouseDown, snapToText: true);
            if (_linkSelectionStart is not null)
            {
                Selection.Select(_linkSelectionStart, _linkSelectionStart);
                CaptureMouse();
                args.Handled = true;
            }
        }
        base.OnPreviewMouseLeftButtonDown(args);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs args)
    {
        var position = args.GetPosition(this);
        if (args.LeftButton == MouseButtonState.Pressed &&
            (Math.Abs(position.X - _mouseDown.X) > SystemParameters.MinimumHorizontalDragDistance ||
             Math.Abs(position.Y - _mouseDown.Y) > SystemParameters.MinimumVerticalDragDistance))
        {
            _selecting = true;
        }
        if (_pressedLink is not null && _linkSelectionStart is not null && args.LeftButton == MouseButtonState.Pressed)
        {
            var end = GetPositionFromPoint(position, snapToText: true);
            if (end is not null)
            {
                Selection.Select(_linkSelectionStart, end);
            }
            args.Handled = true;
        }
        base.OnPreviewMouseMove(args);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        var link = _pressedLink;
        if (link is not null)
        {
            var shouldOpen = !_selecting && LinkAt(args.GetPosition(this)) == link;
            _pressedLink = null;
            _linkSelectionStart = null;
            ReleaseMouseCapture();
            args.Handled = true;
            if (shouldOpen)
            {
                link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, link));
            }
        }
        base.OnPreviewMouseLeftButtonUp(args);
    }

    protected override void OnLostMouseCapture(MouseEventArgs args)
    {
        _pressedLink = null;
        _linkSelectionStart = null;
        base.OnLostMouseCapture(args);
    }

    private Hyperlink? LinkAt(Point point)
        => LinkFrom(GetPositionFromPoint(point, snapToText: false)?.Parent);

    private static Hyperlink? LinkFrom(DependencyObject? source)
    {
        while (source is FrameworkContentElement content)
        {
            if (content is Hyperlink link)
            {
                return link;
            }
            source = content.Parent;
        }
        return null;
    }
}
