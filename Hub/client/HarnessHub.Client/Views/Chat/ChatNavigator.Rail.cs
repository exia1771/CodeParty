using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatNavigator
{
    private const int MaxSlots = 11;
    private const int MaxPreviewBodyLength = 1200;
    private int pageStart;
    private int viewportBucket;
    private int pageSize;
    private int selected = -1;
    private bool grouped = true;
    private bool canGroup;
    private bool browsingPage;
    private bool activated;
    private int jumpsInProgress;
    private bool pageDirty = true;
    private bool selectionDirty;
    private Button? previewButton;
    private MarkerTarget? SelectedTarget => selected >= 0 ? markerBuckets[selected].Current : null;

    private void ResetSelection()
    {
        selected = -1;
        pageStart = 0;
        viewportBucket = 0;
        browsingPage = activated = false;
        viewportChanged = true;
        markerBuckets.Clear();
        Markers.Children.Clear();
        HidePreview();
        Rail.Visibility = Visibility.Collapsed;
    }

    private void ResetPageLayout()
    {
        pageDirty = true;
        pageSize = 0;
    }

    private void RestoreSelection(MarkerTarget? anchor)
    {
        selected = -1;
        if (anchor is null) return;
        for (var i = 0; i < markerBuckets.Count; i++)
        {
            var bucket = markerBuckets[i];
            var position = bucket.Targets.FindIndex(target => anchor.Id is { } id ? target.Id == id
                : ReferenceEquals(target.LocalItem, anchor.LocalItem));
            if (position < 0) continue;
            bucket.Position = position;
            selected = i;
            return;
        }
        activated = false;
        viewportChanged = true;
    }

    private void FollowViewport(int first, int last)
    {
        if (first < 0 || markerBuckets.Count == 0) return;
        if (activated && SelectedTarget is { } current && current.Index >= first && current.Index <= last) return;
        activated = false;

        // Locate the newest visible target, including the last matching item within a group.
        var lo = 0;
        var hi = markerBuckets.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (markerBuckets[mid].Targets[0].Index <= last) lo = mid + 1;
            else hi = mid;
        }
        var next = lo - 1;
        if (next >= 0)
        {
            var bucket = markerBuckets[next];
            var position = bucket.Targets.FindLastIndex(item => item.Index <= last);
            if (bucket.Targets[position].Index < first) next = -1;
            else if (selected == next && bucket.Position == position) return;
            else bucket.Position = position;
        }
        viewportBucket = next >= 0 ? next : Math.Min(lo, markerBuckets.Count - 1);
        selected = next;
        selectionDirty = true;
        if (!browsingPage && !Rail.IsMouseOver && !Rail.IsKeyboardFocusWithin)
            RevealBucket(viewportBucket);
    }

    private void RevealBucket(int index)
    {
        if (pageSize <= 0 || index < 0 || index >= pageStart && index < pageStart + pageSize) return;
        SetPage(index - pageSize / 2);
    }

    private void SetPage(int first)
    {
        var start = Math.Clamp(first, 0, Math.Max(0, markerBuckets.Count - pageSize));
        if (start == pageStart) return;
        pageStart = start;
        pageDirty = true;
    }

    private void RenderPage()
    {
        if (!pageDirty && !selectionDirty) return;
        if (pageSize == 0)
        {
            var pitch = ActualHeight <= 420 ? 28d : 30d;
            var slots = Math.Min(MaxSlots, (int)((ActualHeight - 14) / pitch));
            if (slots < 1 || markerBuckets.Count == 0)
            {
                HidePreview();
                Rail.Visibility = Visibility.Collapsed;
                Markers.Children.Clear();
                return;
            }
            Rail.Visibility = Visibility.Visible;
            ModeButton.Height = Earlier.Height = Later.Height = pitch;
            ModeButton.Visibility = canGroup && slots >= 4 ? Visibility.Visible : Visibility.Collapsed;
            if (ModeButton.Visibility == Visibility.Visible) slots--;
            var paged = markerBuckets.Count > slots && slots >= 3;
            Earlier.Visibility = Later.Visibility = paged ? Visibility.Visible : Visibility.Collapsed;
            pageSize = Math.Min(markerBuckets.Count, Math.Max(1, slots - (paged ? 2 : 0)));
            Markers.Height = pageSize * pitch;
            SetPage(pageStart);
            if (!browsingPage) RevealBucket(selected >= 0 ? selected : viewportBucket);
        }
        var step = Markers.Height / pageSize;
        if (pageDirty)
        {
            HidePreview();
            while (Markers.Children.Count > pageSize) Markers.Children.RemoveAt(Markers.Children.Count - 1);
            for (var i = 0; i < pageSize; i++)
            {
                if (i == Markers.Children.Count)
                {
                    var created = new Button { Style = (Style)FindResource("MessageMarkerButton") };
                    created.Click += OnMarkerClick;
                    created.MouseEnter += OnMarkerEnter;
                    created.MouseLeave += OnMarkerLeave;
                    created.GotKeyboardFocus += OnMarkerEnter;
                    created.LostKeyboardFocus += OnMarkerLeave;
                    Markers.Children.Add(created);
                }
                var button = (Button)Markers.Children[i];
                button.Height = step;
                button.Content = markerBuckets[pageStart + i];
                Canvas.SetTop(button, i * step);
                if (button.IsKeyboardFocused || button.IsMouseOver) ShowPreview(button);
            }
            Earlier.IsEnabled = pageStart > 0;
            Later.IsEnabled = pageStart + pageSize < markerBuckets.Count;
            pageDirty = false;
        }
        selectionDirty = false;
        for (var i = 0; i < pageSize; i++)
        {
            var button = (Button)Markers.Children[i];
            var bucket = markerBuckets[pageStart + i];
            var current = selected == pageStart + i;
            button.SetResourceReference(ForegroundProperty, current ? "Brush.OnAccent" : bucket.BrushKey);
            if (current) button.SetResourceReference(BackgroundProperty, bucket.BrushKey);
            else button.ClearValue(BackgroundProperty);
            var prefix = Loc.T(bucket.IsMine ? "Chat.0568" : "Chat.0569");
            AutomationProperties.SetName(button, bucket.HasMore
                ? Loc.F("Chat.0570", prefix, bucket.Targets.Count, bucket.Current.Description)
                : prefix + bucket.Current.Description);
            AutomationProperties.SetItemStatus(button, current ? Loc.T("Chat.0571") : "");
        }
    }

    private void OnMarkerEnter(object sender, RoutedEventArgs args) => ShowPreview((Button)sender);

    private void ShowPreview(Button button)
    {
        var bucket = (MarkerBucket)button.Content;
        previewButton = button;
        UpdatePreviewMaxWidth();
        PreviewKind.SetResourceReference(TextBlock.ForegroundProperty, bucket.BrushKey);
        var target = bucket.Current;
        PreviewKind.Text = Loc.T("Chat.Navigator." + target.Kind);
        var message = target.LocalItem;
        var author = message is { IsMine: false } ? $"{message.AuthorName} · " : "";
        PreviewAuthor.Text = author;
        PreviewAuthor.Visibility = author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewMeta.Text = message is not null ? message.TimeText : target.RemoteTime ?? target.Description;
        var body = message is not null ? PreviewBodyOf(message) : target.RemoteBody ?? "";
        PreviewText.Text = body;
        PreviewMarquee.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewMarquee.Reset();
        Preview.Visibility = Visibility.Visible;
        PositionPreview();
    }

    private void PositionPreview()
    {
        if (previewButton is not { } button || Preview.Visibility != Visibility.Visible) return;
        // The page arrows are symmetric. Only the grouping button shifts the marker stack up.
        var modeHeight = ModeButton.Visibility == Visibility.Visible ? ModeButton.Height : 0;
        var idealY = Canvas.GetTop(button) + button.Height / 2 - (Markers.Height + modeHeight) / 2;
        var height = Preview.ActualHeight > 0 ? Preview.ActualHeight : Preview.DesiredSize.Height;
        if (ActualHeight > 0 && height > 0)
        {
            var limit = Math.Max(0, (ActualHeight - height) / 2);
            idealY = Math.Clamp(idealY, -limit, limit);
        }
        PreviewPosition.Y = idealY;
    }

    private static string PreviewBodyOf(MessageItemViewModel message)
    {
        var raw = message.HasDisplayBody ? message.DisplayBody : message.Body;
        var normalized = NormalizePreviewBody(raw);
        return normalized.Length > 0 ? normalized : message.ListPreviewLine;
    }

    internal static string NormalizePreviewBody(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var trimmed = text.Trim();
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxPreviewBodyLength + 1));
        var blankLines = 0;
        var lineSpaces = 0;
        var truncated = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '\r')
            {
                if (i + 1 < trimmed.Length && trimmed[i + 1] == '\n') i++;
                ch = '\n';
            }
            if (ch == '\n')
            {
                if (builder.Length == 0) continue;
                builder.Length -= lineSpaces;
                lineSpaces = 0;
                if (++blankLines > 2) continue;
                if (builder.Length >= MaxPreviewBodyLength) { truncated = true; break; }
                builder.Append('\n');
                continue;
            }
            blankLines = 0;
            if (builder.Length >= MaxPreviewBodyLength) { truncated = true; break; }
            builder.Append(ch);
            lineSpaces = ch is ' ' or '\t' ? lineSpaces + 1 : 0;
        }
        if (lineSpaces > 0) builder.Length -= lineSpaces;
        while (builder.Length > 0 && builder[^1] == '\n') builder.Length--;
        if (truncated && builder.Length > 0) builder.Append('\u2026');
        return builder.ToString();
    }

    private void OnMarkerLeave(object sender, RoutedEventArgs args) => HidePreview();

    private void HidePreview()
    {
        previewButton = null;
        PreviewMarquee.Reset();
        Preview.Visibility = Visibility.Collapsed;
        PreviewAuthor.Text = PreviewMeta.Text = "";
        PreviewAuthor.Visibility = Visibility.Collapsed;
        PreviewText.Text = "";
    }

    private void OnPageClick(object sender, RoutedEventArgs args)
    {
        browsingPage = true;
        SetPage(pageStart + (sender == Earlier ? -1 : 1) * Math.Max(1, pageSize - 1));
        RenderPage();
    }

    private void OnRailWheel(object sender, MouseWheelEventArgs args)
    {
        if (pageSize == 0 || pageSize == markerBuckets.Count) return;
        browsingPage = true;
        SetPage(pageStart - Math.Sign(args.Delta) * Math.Min(3, pageSize));
        RenderPage();
        args.Handled = true;
    }

    private void OnToggleGrouping(object sender, RoutedEventArgs args)
    {
        grouped = !grouped;
        browsingPage = false;
        ModeButton.Tag = grouped ? null : "Separate";
        markersDirty = true;
        Schedule();
    }

    private void OnMarkerClick(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        var index = pageStart + Markers.Children.IndexOf(button);
        var bucket = markerBuckets[index];
        Navigate(index, activated && index == selected && bucket.HasMore ? (bucket.Position + 1) % bucket.Targets.Count : bucket.Position);
    }

    private void OnRailKeyDown(object sender, KeyEventArgs args)
    {
        if (args.OriginalSource is not Button button || button.Content is not MarkerBucket bucket) return;
        var index = pageStart + Markers.Children.IndexOf(button);
        if (args.Key is Key.Left or Key.Right && bucket.HasMore)
        {
            var delta = args.Key == Key.Left ? -1 : 1;
            Navigate(index, (bucket.Position + delta + bucket.Targets.Count) % bucket.Targets.Count);
        }
        else
        {
            var target = args.Key switch
            {
                Key.Up => index - 1,
                Key.Down => index + 1,
                Key.Home => 0,
                Key.End => markerBuckets.Count - 1,
                _ => -1,
            };
            if (target < 0 || target >= markerBuckets.Count) return;
            browsingPage = true;
            RevealBucket(target);
            RenderPage();
            Markers.Children[target - pageStart].Focus();
        }
        args.Handled = true;
    }

    private async void Navigate(int index, int position)
    {
        browsingPage = false;
        activated = true;
        selected = index;
        var bucket = markerBuckets[index];
        bucket.Position = position;
        selectionDirty = true;
        RenderPage();
        HidePreview();
        var target = bucket.Current;
        jumpsInProgress++;
        try
        {
            if (target.LocalItem is { } item)
                await JumpToLocalAsync(item);
            else if (target.Id is { } id && FindAncestor<ChatView>(this) is { } view)
                await view.NavigateReplyCueAsync(id);
        }
        catch (OperationCanceledException) { }
        finally
        {
            jumpsInProgress--;
            if (jumpsInProgress == 0 && viewportChanged) Schedule();
        }
    }
}
