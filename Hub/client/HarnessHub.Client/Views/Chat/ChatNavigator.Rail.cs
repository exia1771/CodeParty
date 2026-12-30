using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatNavigator
{
    private const int MaxSlots = 11;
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
        EndEditing();
        HidePreview();
        Pager.Visibility = Visibility.Collapsed;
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
        if (SelectedTarget is { } current && current.Index >= first && current.Index <= last) return;
        activated = false;

        // Buckets are ordered by chat row. Find the first bucket intersecting the viewport.
        var lo = 0;
        var hi = markerBuckets.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (markerBuckets[mid].Targets[^1].Index < first) lo = mid + 1;
            else hi = mid;
        }
        viewportBucket = Math.Min(lo, markerBuckets.Count - 1);
        if (lo < markerBuckets.Count && markerBuckets[lo].Targets[0].Index <= last)
        {
            selected = lo;
            var bucket = markerBuckets[lo];
            bucket.Position = bucket.Targets.FindIndex(item => item.Index >= first);
        }
        else selected = -1;
        selectionDirty = true;
        if (PositionEditor.IsVisible) EndEditing();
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
            // Park the pager below the rail if placing it beside a marker would cover the reading column.
            var docked = grouped && canGroup && (ActualWidth - ChatView.GetColumnWidth(this)) / 2 < 188;
            var reserve = docked ? 40 : 0;
            Rail.Margin = new Thickness(0, 0, 0, reserve);
            Pager.VerticalAlignment = docked ? VerticalAlignment.Bottom : VerticalAlignment.Center;
            Pager.Margin = docked ? new Thickness(0, 0, 0, 3) : new Thickness(0, 0, 64, 0);
            var slots = Math.Min(MaxSlots, (int)((ActualHeight - reserve - 14) / pitch));
            if (slots < 1 || markerBuckets.Count == 0)
            {
                Rail.Visibility = Pager.Visibility = Visibility.Collapsed;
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
                if (button.IsKeyboardFocused || button.IsMouseOver) ShowPreview((MarkerBucket)button.Content);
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

        var slot = selected - pageStart;
        if (slot < 0 || slot >= pageSize || !markerBuckets[selected].HasMore)
        {
            Pager.Visibility = Visibility.Collapsed;
            EndEditing();
            return;
        }
        var active = markerBuckets[selected];
        Pager.Visibility = Visibility.Visible;
        Pager.SetResourceReference(TextElement.ForegroundProperty, active.BrushKey);
        PagerPosition.Y = Pager.VerticalAlignment == VerticalAlignment.Bottom ? 0
            : (slot + .5 - pageSize / 2d) * step - (ModeButton.IsVisible ? step / 2 : 0);
        PositionButton.Content = $"{active.Position + 1} / {active.Targets.Count}";
        PositionButton.ToolTip = Loc.F("Chat.Navigator.Position", active.Position + 1, active.Targets.Count);
    }

    private void OnMarkerEnter(object sender, RoutedEventArgs args) => ShowPreview((MarkerBucket)((Button)sender).Content);

    private void ShowPreview(MarkerBucket bucket)
    {
        PreviewKind.SetResourceReference(TextBlock.ForegroundProperty, bucket.BrushKey);
        PreviewKind.Text = Loc.T("Chat.Navigator." + bucket.Current.Kind);
        PreviewText.Text = bucket.Current.Description;
        Preview.Visibility = Visibility.Visible;
    }

    private void OnMarkerLeave(object sender, RoutedEventArgs args) => HidePreview();

    private void HidePreview()
    {
        Preview.Visibility = Visibility.Collapsed;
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

    private void OnStepClick(object sender, RoutedEventArgs args) => Step(sender == Previous ? -1 : 1);

    private void Step(int delta)
    {
        if (selected < 0) return;
        var bucket = markerBuckets[selected];
        Navigate(selected, (bucket.Position + delta + bucket.Targets.Count) % bucket.Targets.Count);
    }

    private void OnRailKeyDown(object sender, KeyEventArgs args)
    {
        if (args.OriginalSource is not Button button || button.Content is not MarkerBucket bucket) return;
        var index = pageStart + Markers.Children.IndexOf(button);
        if (args.Key is Key.Left or Key.Right && bucket.HasMore)
        {
            selected = index;
            Step(args.Key == Key.Left ? -1 : 1);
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

    private void OnEditPosition(object sender, RoutedEventArgs args)
    {
        PositionEditor.Text = (markerBuckets[selected].Position + 1).ToString();
        PositionButton.Visibility = Visibility.Collapsed;
        PositionEditor.Visibility = Visibility.Visible;
        PositionEditor.Focus();
        PositionEditor.SelectAll();
    }

    private void OnPositionLostFocus(object sender, KeyboardFocusChangedEventArgs args) => EndEditing();

    private void EndEditing()
    {
        PositionEditor.Visibility = Visibility.Collapsed;
        PositionButton.Visibility = Visibility.Visible;
    }

    private void OnPagerKeyDown(object sender, KeyEventArgs args)
    {
        if (PositionEditor.IsVisible)
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            if (args.Key == Key.Enter)
            {
                if (!int.TryParse(PositionEditor.Text, out var n) || n <= 0 || n > markerBuckets[selected].Targets.Count)
                {
                    PositionEditor.SelectAll();
                    args.Handled = true;
                    return;
                }
                Navigate(selected, n - 1);
            }
            EndEditing();
            PositionButton.Focus();
        }
        else if (args.Key is Key.Left or Key.Right) Step(args.Key == Key.Left ? -1 : 1);
        else return;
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
        }
    }
}
