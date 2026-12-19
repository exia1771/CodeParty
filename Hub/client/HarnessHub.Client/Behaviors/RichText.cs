using System.Collections;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Native Markdown for selectable message bodies; lightweight inline formatting for TextBlocks.
/// A path (relative to the group's folder, "@相对/路径", a Windows path or a WSL "/mnt/x/…" path)
/// that names an existing file becomes a link: click opens it with the default program, the
/// context menu shows it in Explorer or copies the path. No HTML or XAML is executed.
/// </summary>
public static partial class RichText
{
    private static readonly DependencyPropertyKey IsPreparingPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsPreparing", typeof(bool), typeof(RichText), new PropertyMetadata(false, OnIsPreparingChanged));
    public static readonly DependencyProperty IsPreparingProperty = IsPreparingPropertyKey.DependencyProperty;
    public static bool GetIsPreparing(DependencyObject element) => (bool)element.GetValue(IsPreparingProperty);
    private static void SetPreparing(FrameworkElement target, bool value)
    {
        target.SetValue(IsPreparingPropertyKey, value);
        target.InvalidateMeasure();
    }

    private static void OnIsPreparingChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) return;
        for (DependencyObject? current = owner; current is not null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is ChatHistoryHost host)
            {
                host.NotifyContentPrepared();
                return;
            }
        }
    }
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text",
        typeof(string),
        typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    /// <summary>User-authored chat text keeps its literal markup; mentions and real workspace paths remain usable.</summary>
    public static readonly DependencyProperty IsPlainTextProperty = DependencyProperty.RegisterAttached(
        "IsPlainText", typeof(bool), typeof(RichText), new PropertyMetadata(false, OnTextChanged));

    public static bool GetIsPlainText(DependencyObject element) => (bool)element.GetValue(IsPlainTextProperty);

    public static void SetIsPlainText(DependencyObject element, bool value) => element.SetValue(IsPlainTextProperty, value);

    /// <summary>The group's friends, so "@名字 with spaces" is highlighted as one mention.</summary>
    public static readonly DependencyProperty NamesProperty = DependencyProperty.RegisterAttached(
        "Names",
        typeof(IEnumerable),
        typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static IEnumerable? GetNames(DependencyObject element) => (IEnumerable?)element.GetValue(NamesProperty);

    public static void SetNames(DependencyObject element, IEnumerable? value) => element.SetValue(NamesProperty, value);

    /// <summary>
    /// The user's own “@名字” (GroupViewModel.UserSelfName: the call name set in 全部设置 → 我, else “用户”), highlighted like a
    /// friend's mention (2026-11-07 user: “怎么让好友称呼我，这样就能让好友@我了”).
    /// </summary>
    public static readonly DependencyProperty SelfNameProperty = DependencyProperty.RegisterAttached(
        "SelfName",
        typeof(string),
        typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetSelfName(DependencyObject element) => (string?)element.GetValue(SelfNameProperty);

    public static void SetSelfName(DependencyObject element, string? value) => element.SetValue(SelfNameProperty, value);

    /// <summary>The group's folder; paths in the text that exist under it become links.</summary>
    public static readonly DependencyProperty FolderProperty = DependencyProperty.RegisterAttached(
        "Folder",
        typeof(string),
        typeof(RichText),
        new PropertyMetadata(null, OnTextChanged));

    public static string? GetFolder(DependencyObject element) => (string?)element.GetValue(FolderProperty);

    public static void SetFolder(DependencyObject element, string? value) => element.SetValue(FolderProperty, value);

    /// <summary>Resource key of the mention color; a bubble on an accent background uses a lighter one.</summary>
    public static readonly DependencyProperty MentionBrushKeyProperty = DependencyProperty.RegisterAttached(
        "MentionBrushKey",
        typeof(string),
        typeof(RichText),
        new PropertyMetadata("Brush.MentionText", OnTextChanged));

    public static string GetMentionBrushKey(DependencyObject element) => (string)element.GetValue(MentionBrushKeyProperty);

    public static void SetMentionBrushKey(DependencyObject element, string value) => element.SetValue(MentionBrushKeyProperty, value);

    [GeneratedRegex(@"`[^`\r\n]+`")]
    private static partial Regex CodePattern();

    /// <summary>
    /// Something shaped like a path: an optional "@", then a Windows drive, "./", "../", "/mnt/x/" or
    /// nothing, then segments of word characters, dots and dashes. Whether it is a real file is
    /// decided afterwards against the group's folder, so ordinary words never light up.
    /// </summary>
    [GeneratedRegex("(?<![\\w@/\\\\.-])@?(?:\"[^\"\\r\\n]+\"|(?:[A-Za-z]:[\\\\/]|\\.{1,2}[\\\\/]|/mnt/[a-zA-Z]/|\\\\\\\\[^\\\\/\\s]+[\\\\/]|/)?[\\w.\\-~()+]+(?:[\\\\/][\\w.\\-~()+]+)*[\\\\/]?(?::\\d+(?::\\d+)?)?)", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    private static readonly DependencyProperty RenderVersionProperty = DependencyProperty.RegisterAttached(
        "RenderVersion", typeof(int), typeof(RichText), new PropertyMetadata(0));

    private static readonly DependencyProperty RenderStateProperty = DependencyProperty.RegisterAttached(
        "RenderState", typeof(RenderState), typeof(RichText), new PropertyMetadata(null));

    private sealed record RenderRequest(string Text, string? Folder, string Brush, IReadOnlyList<string> Names, bool IsPlainText)
    {
        public bool SameAs(RenderRequest? other) => other is not null && Text == other.Text && Folder == other.Folder &&
            Brush == other.Brush && IsPlainText == other.IsPlainText && Names.SequenceEqual(other.Names, StringComparer.Ordinal);
    }

    private sealed class RenderState
    {
        public DispatcherOperation? Pending;
        public CancellationTokenSource? Probe;
        public RenderRequest? Request;
        public string? AppliedText;
        public string? AppliedBrush;
        public List<Token>? AppliedTokens;
        public bool Enriched;
        public bool Unloaded;
        public MarkdownRender? Markdown;
        public DispatcherOperation? Progress;
        public IEnumerator<int>? Chunks;
        public int DiagnosticEpoch;
        public bool DiagnosticPending, DiagnosticWaitingFirst;
    }

    private enum TokenKind
    {
        Mention,
        Code,
        File
    }

    private readonly record struct Token(int Start, int Length, TokenKind Kind, string? FullPath);

    private static void OnTextChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not (TextBlock or SelectableMessage) || element is not FrameworkElement target)
        {
            return;
        }

        if (target.GetValue(RenderStateProperty) is not RenderState state)
        {
            state = new RenderState();
            target.SetValue(RenderStateProperty, state);
            target.Loaded += OnLoaded;
            target.Unloaded += OnUnloaded;
            target.IsVisibleChanged += OnVisibilityChanged;
            if (target is SelectableMessage) CommandManager.AddPreviewExecutedHandler(target, OnPreviewExecuted);
        }
        ScheduleRender(target, state);
    }

    private static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs args)
    {
        // Ctrl+A must include the tail even if the next background append has not run yet.
        if (args.Command != ApplicationCommands.SelectAll || sender is not SelectableMessage body ||
            body.GetValue(RenderStateProperty) is not RenderState { Request.IsPlainText: true, Chunks: { } chunks }) return;
        using var hold = ChatScroll.HoldContentUpdate(body);
        body.AppendDocumentContent(() => { while (chunks.MoveNext()) { } });
    }

    private static void OnLoaded(object sender, RoutedEventArgs args)
    {
        var target = (FrameworkElement)sender;
        var state = (RenderState)target.GetValue(RenderStateProperty);
        state.Unloaded = false;
        ScheduleRender(target, state);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs args)
    {
        var target = (FrameworkElement)sender;
        var state = (RenderState)target.GetValue(RenderStateProperty);
        state.Unloaded = true;
        CancelRender(target, state);
    }

    private static void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var target = (FrameworkElement)sender;
        var state = (RenderState)target.GetValue(RenderStateProperty);
        if (args.NewValue is true)
        {
            // A recycled container can become visible before its Loaded notification.
            state.Unloaded = false;
            ScheduleRender(target, state);
        }
        else if (target.IsLoaded) CancelRender(target, state);
    }

    private static void CancelRender(FrameworkElement target, RenderState state)
    {
        StopLongRenderDiagnostic(state);
        state.Pending?.Abort();
        state.Pending = null;
        state.Probe?.Cancel();
        state.Probe?.Dispose();
        state.Probe = null;
        state.Progress?.Abort();
        state.Progress = null;
        state.Chunks?.Dispose();
        state.Chunks = null;
        SetPreparing(target, false);
        target.SetValue(RenderVersionProperty, (int)target.GetValue(RenderVersionProperty) + 1);
    }

    private static void ScheduleRender(FrameworkElement target, RenderState state)
    {
        if (state.Unloaded || state.Pending is not null || target.Dispatcher.HasShutdownStarted) return;
        // XAML updates text, members, folder and bubble color in one binding pass. Build one
        // document after that pass, rather than rebuilding once for every attached property.
        state.Pending = target.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            state.Pending = null;
            if (!state.Unloaded && (!target.IsLoaded || target.IsVisible)) StartRender(target, state);
        });
    }

    internal static void EnsureRendered(FrameworkElement target)
    {
        if (target.GetValue(RenderStateProperty) is not RenderState { Pending: not null } state ||
            state.Unloaded || (target.IsLoaded && !target.IsVisible)) return;
        // Templates can be instantiated during Render, after this turn's DataBind work ran.
        // Flush that bubble's coalesced bindings before its first measure; otherwise an empty
        // document claims the entire width and a later formatting pass changes its geometry.
        state.Pending.Abort();
        state.Pending = null;
        StartRender(target, state);
    }

    private static void StartRender(FrameworkElement target, RenderState state)
    {
        var text = GetText(target) ?? string.Empty;
        // Most recycled rows contain no mentions. HTML entities can decode to '@'.
        var names = text.Contains('@') || text.Contains('&')
            ? MentionText.NamesOf(GetNames(target)).Concat(GetSelfName(target) is { Length: > 0 } self ? [self] : Array.Empty<string>())
                .Distinct(StringComparer.Ordinal).OrderByDescending(name => name.Length)
                .ThenBy(name => name, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        var request = new RenderRequest(text, GetFolder(target), GetMentionBrushKey(target), names, GetIsPlainText(target));
        if (request.SameAs(state.Request) && (state.Enriched || state.Probe is not null)) return;

        CancelRender(target, state);
        var version = (int)target.GetValue(RenderVersionProperty);
        if (state.Request?.IsPlainText != request.IsPlainText)
        {
            state.Markdown = null;
            state.AppliedTokens = null;
            state.AppliedText = null;
        }
        var previousRequest = state.Request;
        state.Request = request;
        state.Enriched = false;
        if (target is SelectableMessage message && !request.IsPlainText)
        {
            StartMarkdown(message, state, request, version);
            return;
        }
        var tokens = ParseTokensCore(request.Text, request.Names, null, false, literal: request.IsPlainText);
        if (target is SelectableMessage plain && request.IsPlainText &&
            request.Text.Length > ProgressiveFirstCharacters && state.AppliedText != request.Text)
        {
            var selection = previousRequest is { IsPlainText: true } && previousRequest.Text == request.Text
                ? plain.CaptureSelectionOffsets() : ((int Start, int End, int Revision)?)null;
            StartLongPlainText(plain, state, request, tokens, version, selection);
            return;
        }
        ApplyTokens(target, state, request, tokens);
        EnrichIfNeeded(target, state, request, version);
    }

    private static void StartLongPlainText(SelectableMessage plain, RenderState state, RenderRequest request,
        List<Token> tokens, int version, (int Start, int End, int Revision)? selection)
    {
        // Keep the first page synchronous: an empty paragraph would change the virtualized
        // row height while navigation is trying to bring the message into view.
        StartLongRenderDiagnostic(state);
        state.Probe = new CancellationTokenSource();
        state.AppliedText = null;
        plain.ReplaceInlines(_ => { }, preserveSelection: false);
        state.Chunks = TextSteps(plain.Inlines, request.Text, tokens, request.Brush, allowLinks: true).GetEnumerator();
        RunChunk(plain, state, request, () =>
        {
            state.AppliedText = request.Text;
            state.AppliedBrush = request.Brush;
            state.AppliedTokens = tokens;
            StopLongRenderDiagnostic(state, completed: true);
            EnrichIfNeeded(plain, state, request, version);
        }, version, state.Probe.Token, first: true, selection);
    }

    private static void EnrichIfNeeded(FrameworkElement target, RenderState state, RenderRequest request, int version)
    {
        if (CanSkipFileProbe(request))
        {
            state.Probe?.Dispose();
            state.Probe = null;
            state.Enriched = true;
            return;
        }

        state.Probe ??= new CancellationTokenSource();
        _ = EnrichAsync(new WeakReference<FrameworkElement>(target), state, request, version, state.Probe.Token);
    }

    private static bool CanSkipFileProbe(RenderRequest request) =>
        request.Text.Length == 0 ||
        // ResolveFile needs an explicit @, a separator or an extension. Leave
        // escaped Markdown destinations and HTML entities to the normal probe.
        request.Text.AsSpan().IndexOfAny("@/\\.%&") < 0 ||
        (string.IsNullOrWhiteSpace(request.Folder) &&
         !request.Text.Contains('\\') &&
         !request.Text.Contains('/') &&
         !request.Text.Contains("%5c", StringComparison.OrdinalIgnoreCase) &&
         !request.Text.Contains("%2f", StringComparison.OrdinalIgnoreCase));

    private static async Task EnrichAsync(WeakReference<FrameworkElement> reference, RenderState state,
        RenderRequest request, int version, CancellationToken cancellationToken)
    {
        try
        {
            // Stop obsolete work between path candidates, before posting any dispatcher work.
            var tokens = await Task.Run(() => ParseTokensCore(request.Text, request.Names,
                WorkspaceIndex.For(request.Folder), true, cancellationToken, literal: request.IsPlainText), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!reference.TryGetTarget(out var target) || target.Dispatcher.HasShutdownStarted) return;
            await target.Dispatcher.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || state.Unloaded ||
                    (int)target.GetValue(RenderVersionProperty) != version) return;
                ApplyTokens(target, state, request, tokens);
                state.Enriched = true;
                state.Probe?.Dispose();
                state.Probe = null;
            }, DispatcherPriority.Background, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A recycled or hidden bubble no longer needs the file-discovery result.
        }
    }

    private static void ReplaceInlines(FrameworkElement target, Action<InlineCollection> render, bool preserveSelection, string? sourceHint = null)
    {
        if (target is SelectableMessage selectable)
        {
            selectable.ReplaceInlines(render, preserveSelection, sourceHint);
        }
        else if (target is TextBlock textBlock)
        {
            textBlock.Inlines.Clear();
            render(textBlock.Inlines);
        }
    }

    private static void ApplyTokens(FrameworkElement target, RenderState state, RenderRequest request, List<Token> tokens)
    {
        if (state.AppliedText == request.Text && state.AppliedBrush == request.Brush &&
            state.AppliedTokens is { } previous && previous.SequenceEqual(tokens)) return;

        var text = request.Text;
        var preserveSelection = state.AppliedText == text;

        ReplaceInlines(target, inlines =>
        {
            var position = 0;
            foreach (var token in tokens)
            {
                if (token.Start > position)
                {
                    inlines.Add(new Run(text[position..token.Start]));
                }

                var value = text.Substring(token.Start, token.Length);
                inlines.Add(token.Kind switch
                {
                    TokenKind.Code => Code(value[1..^1], token.FullPath),
                    TokenKind.File => FileLink(value, token.FullPath!, GetMentionBrushKey(target)),
                    _ => Mention(value, GetMentionBrushKey(target))
                });
                position = token.Start + token.Length;
            }

            if (position < text.Length)
            {
                inlines.Add(new Run(text[position..]));
            }
        }, preserveSelection, text);
        state.AppliedText = text;
        state.AppliedBrush = request.Brush;
        state.AppliedTokens = tokens;
    }

    private static List<Token> ParseTokens(string text, IReadOnlyList<string> names, WorkspaceIndex? index)
        => ParseTokensCore(text, names, index, true);

    private static List<Token> ParseTokensCore(string text, IReadOnlyList<string> names, WorkspaceIndex? index, bool resolveFiles,
        CancellationToken cancellationToken = default, bool literal = false)
    {
        // Code spans first; mentions and paths are only looked for in the text between them.
        var tokens = new List<Token>();
        if (literal)
        {
            AddInline(tokens, text, 0, text.Length, names, index, resolveFiles, cancellationToken);
            return tokens;
        }
        var position = 0;
        foreach (Match code in CodePattern().Matches(text))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddInline(tokens, text, position, code.Index, names, index, resolveFiles, cancellationToken);
            // `path/in/code.cs` stays monospace but opens like any other path.
            var inner = text.Substring(code.Index + 1, code.Length - 2);
            tokens.Add(new Token(code.Index, code.Length, TokenKind.Code, resolveFiles ? ResolveFile(index, inner) : null));
            position = code.Index + code.Length;
        }

        AddInline(tokens, text, position, text.Length, names, index, resolveFiles, cancellationToken);

        return tokens;
    }

    private static void AddInline(List<Token> tokens, string text, int from, int to, IReadOnlyList<string> names, WorkspaceIndex? index, bool resolveFiles,
        CancellationToken cancellationToken, bool allowMentions = true, bool checkQuotedLines = true)
    {
        if (to <= from)
        {
            return;
        }

        var segment = text[from..to];
        var mentions = allowMentions && names.Count != 0 && segment.Contains('@')
            ? MentionText.Find(segment, names, fallback: false, ignoreQuotedLines: false)
                .Where(span => !checkQuotedLines || !HarnessHub.Contracts.Queries.SelfMention.IsQuotedLineAt(text, from + span.Start))
                .Select(span => new Token(from + span.Start, span.Length, TokenKind.Mention, null))
                .ToList()
            : [];
        tokens.AddRange(mentions);

        if (!resolveFiles)
        {
            return;
        }

        foreach (Match match in PathPattern().Matches(segment))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = from + match.Index;
            if (mentions.Any(mention => start < mention.Start + mention.Length && mention.Start < start + match.Length))
            {
                continue;
            }

            var (offset, length, fullPath) = ResolveMatch(index, match.Value, cancellationToken);
            if (fullPath is not null)
            {
                tokens.Add(new Token(start + offset, length, TokenKind.File, fullPath));
            }
        }

        tokens.Sort((left, right) => left.Start.CompareTo(right.Start));
    }

    /// <summary>
    /// Checks a candidate; the returned span excludes trailing punctuation that was never part of the
    /// path. Chinese prose glued to a path ("看看client/AGENTS.md吧") is split at the script boundaries
    /// and the longest piece that names a file wins, so Chinese file names still work.
    /// </summary>
    private static (int Start, int Length, string? FullPath) ResolveMatch(WorkspaceIndex? index, string candidate,
        CancellationToken cancellationToken = default)
    {
        // Quotes delimit a path with spaces; preserve them until ResolveFile strips the pair.
        var trimmed = candidate.EndsWith('"') && (candidate.StartsWith('"') || candidate.StartsWith("@\"", StringComparison.Ordinal))
            ? candidate
            : candidate.TrimEnd('.', ',', ';', ':', '!', '?', '，', '。', '；', '：', '！', '？', '、', ')', ']', '}', '>', '\'', '"', '》', '）');
        if (trimmed.Length == 0)
        {
            return (0, 0, null);
        }

        if (ResolveFile(index, trimmed) is { } whole)
        {
            return (0, trimmed.Length, whole);
        }

        // Boundaries between ASCII and other scripts, at most a handful, longest span first.
        var boundaries = new List<int> { 0 };
        for (var i = 1; i < trimmed.Length && boundaries.Count < 8; i++)
        {
            if (char.IsAscii(trimmed[i - 1]) != char.IsAscii(trimmed[i]))
            {
                boundaries.Add(i);
            }
        }

        boundaries.Add(trimmed.Length);
        if (boundaries.Count <= 2)
        {
            return (0, trimmed.Length, null);
        }

        var spans = new List<(int Start, int End)>();
        for (var a = 0; a < boundaries.Count - 1; a++)
        {
            for (var b = a + 1; b < boundaries.Count; b++)
            {
                if (a != 0 || b != boundaries.Count - 1)
                {
                    spans.Add((boundaries[a], boundaries[b]));
                }
            }
        }

        foreach (var (start, end) in spans.OrderByDescending(span => span.End - span.Start))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var piece = trimmed[start..end];
            if (piece.Contains('/') || piece.Contains('\\') || Path.GetExtension(piece).Length > 1)
            {
                if (ResolveFile(index, piece) is { } found)
                {
                    return (start, end - start, found);
                }
            }
        }

        return (0, trimmed.Length, null);
    }

    /// <summary>The full path when <paramref name="candidate"/> names an existing file; "@" and a ":line[:col]" suffix are allowed.</summary>
    private static string? ResolveFile(WorkspaceIndex? index, string candidate)
    {
        var explicitMention = candidate.StartsWith('@');
        var value = explicitMention ? candidate[1..] : candidate;
        if (value.StartsWith('"') && value.EndsWith('"') && value.Length > 1)
        {
            value = value[1..^1];
        }

        value = LineSuffix().Replace(value, string.Empty);
        if (value.Length == 0 || WorkspaceIndex.IsPrivatePath(value) || value.All(c => c is '.' or '/' or '\\'))
        {
            return null;
        }

        // A lone word needs a file extension; "the" or "e.g" should not even be looked up.
        var hasPathSeparator = value.Contains('/') || value.Contains('\\');
        if (!explicitMention && !hasPathSeparator && (value.LastIndexOf('.') <= 0 || Path.GetExtension(value) is { Length: < 2 }))
        {
            return null;
        }

        value = WorkspaceIndex.MapWslPath(value);
        if (index is not null && index.FileExists(value, out var fullPath))
        {
            return fullPath;
        }

        // Direct chats have no group folder. Existing local absolute paths are still useful
        // links and do not require the user to associate a folder first.
        try
        {
            if (Path.IsPathFullyQualified(value) && !WorkspaceIndex.IsPrivatePath(Path.GetFullPath(value)) && File.Exists(value))
            {
                return Path.GetFullPath(value);
            }

            if (index is not null && (explicitMention || hasPathSeparator))
            {
                var directory = Path.GetFullPath(Path.Combine(index.Root, value.Replace('/', '\\')));
                var relative = Path.GetRelativePath(index.Root, directory);
                if (!WorkspaceIndex.IsPrivatePath(directory) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal) && !Path.IsPathRooted(relative) && Directory.Exists(directory))
                {
                    return directory;
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return null;
    }

    [GeneratedRegex(@":\d+(?::\d+)?$")]
    private static partial Regex LineSuffix();

    private static void SetThemeResource(TextElement element, DependencyProperty property, string resourceKey)
    {
        if (SelectableMessage.CurrentThemeTarget is { } owner)
        {
            owner.BindThemeResource(element, property, resourceKey);
            return;
        }
        element.SetResourceReference(property, resourceKey);
    }

    /// <summary>A mention differs only by color and weight; no background (the user found the chip look heavy).</summary>
    private static Inline Mention(string text, string brushKey)
    {
        var run = new Run(text) { FontWeight = FontWeights.SemiBold };

        // One font for "@" and the name so the pair reads as one word.
        SetThemeResource(run, TextElement.FontFamilyProperty, "Font.Mention");
        SetThemeResource(run, TextElement.ForegroundProperty, brushKey);
        return run;
    }

    private static Inline Code(string text, string? fullPath)
    {
        var run = new Run(text);
        SetThemeResource(run, TextElement.FontFamilyProperty, "Font.Code");
        SetThemeResource(run, TextElement.BackgroundProperty, "Brush.Surface.Sunken");
        SetThemeResource(run, TextElement.ForegroundProperty, "Brush.Text");
        return fullPath is null ? run : Link(run, fullPath, null);
    }

    /// <summary>Keep the original glyph metrics when asynchronous discovery makes a path clickable.</summary>
    private static Inline FileLink(string text, string fullPath, string brushKey)
    {
        var run = new Run(text);
        return Link(run, fullPath, brushKey);
    }

    private static Hyperlink Link(Run run, string fullPath, string? brushKey)
    {
        var link = new Hyperlink(run)
        {
            TextDecorations = null,
            Cursor = Cursors.Hand,
            Focusable = true
        };
        // The path is long and not useful as a hover card; the file name stays in UIA.
        System.Windows.Automation.AutomationProperties.SetHelpText(link, Loc.T("Chat.0056"));
        if (brushKey is not null)
        {
            SetThemeResource(link, TextElement.ForegroundProperty, brushKey);
        }
        else
        {
            link.Foreground = run.Foreground;
            SetThemeResource(link, TextElement.ForegroundProperty, "Brush.Text");
        }

        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        link.Click += (_, _) => WorkspaceIndex.OpenWithDefaultApp(fullPath);
        link.ContextMenu = FileContextMenu(fullPath);
        System.Windows.Automation.AutomationProperties.SetName(link, Loc.F("Chat.0057", Path.GetFileName(fullPath)));
        return link;
    }

    /// <summary>The same three actions as a file in the 群资源 tree.</summary>
    public static ContextMenu FileContextMenu(string fullPath)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item(Loc.T("Chat.0058"), () => WorkspaceIndex.OpenWithDefaultApp(fullPath)));
        menu.Items.Add(Item(Loc.T("Chat.0059"), () => WorkspaceIndex.RevealInExplorer(fullPath)));
        menu.Items.Add(Item(Loc.T("Chat.0060"), () => Presentation.ClipboardText.TrySet(fullPath)));
        return menu;

        static MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }
    }
}
