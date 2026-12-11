using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Data;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Drag the composer card's top edge to make the text area taller (2026-11-07 user: “增强一下输入区域，允许拖拽改变高度，
/// 现在的作为最低高度”). The original look is the minimum: without a chosen height the text area starts at one line and
/// grows with the text up to <see cref="DefaultMaxHeight"/>; with one it never gets shorter than the chosen height and
/// grows to it before scrolling. At most half the chat's height, so the timeline always keeps room. Double-clicking
/// the grip restores the original. The choice is remembered (<see cref="ShellLayoutStore"/>) for every chat window.
/// </summary>
public partial class ChatView
{
    /// <summary>The composer text box style's own limits (Themes/Controls.xaml ComposerTextBox).</summary>
    public const double DefaultMinHeight = 24, DefaultMaxHeight = 160;
    private const double AttachmentRowHeight = 74; // One thumbnail and its margins.

    private double? composerHeight;

    /// <summary>The chosen text-area height, or null for the original growing one-line box.</summary>
    public double? ComposerHeight => composerHeight;

    private void InitializeComposerResize()
    {
        ComposerResizeGrip.DragDelta += OnComposerResizeDelta;
        ComposerResizeGrip.DragCompleted += (_, _) => SaveComposerHeight();
        ComposerResizeGrip.MouseDoubleClick += (_, args) =>
        {
            SetComposerHeight(null);
            SaveComposerHeight();
            args.Handled = true;
        };
        Loaded += (_, _) => SetComposerHeight(ShellLayoutStore.Shared?.Current.ComposerHeight);
        SizeChanged += (_, _) => SetComposerHeight(composerHeight);
        InputField.SizeChanged += (_, _) => SetComposerHeight(composerHeight);
        BarSessionNotice.SizeChanged += (_, _) => SetComposerHeight(composerHeight);
    }

    private double MinEffectiveHeight() => Math.Max(DefaultMinHeight,
        Math.Ceiling(Composer.FontSize * 1.25 + Composer.Padding.Top + Composer.Padding.Bottom));

    private void OnComposerResizeDelta(object sender, DragDeltaEventArgs args)
    {
        // The grip sits on the top edge: dragging up (negative change) makes the box taller.
        var start = composerHeight ?? Math.Max(MinEffectiveHeight(), Composer.ActualHeight);
        SetComposerHeight(start - args.VerticalChange);
    }

    /// <summary>
    /// Applies a height, clamped between the original one-line box and half the chat; at the minimum it is the original.
    /// The inline reply line, chips, notices and the activity pills share that half (2026-11-16 定稿：附加行一并纳入高度预算).
    /// </summary>
    internal void SetComposerHeight(double? height)
    {
        var floor = MinEffectiveHeight();
        var attachmentHeight = ComposerAttachmentsStrip.IsVisible ? ComposerAttachmentsStrip.ActualHeight : 0;
        var otherRows = Math.Max(0, InputField.ActualHeight - Composer.ActualHeight - attachmentHeight)
            + (BarSessionNotice.IsVisible ? BarSessionNotice.ActualHeight + BarSessionNotice.Margin.Bottom : 0);
        var budget = ActualHeight > 0 ? ActualHeight * 0.5 : double.PositiveInfinity;
        // Single-line horizontal attachments keep a compact row budget without shrinking the draft box.
        var attachmentLimit = Math.Max(AttachmentRowHeight, budget - otherRows - floor);
        ComposerAttachmentsStrip.MaxHeight = attachmentLimit;
        var max = Math.Max(floor, budget - otherRows - Math.Min(attachmentHeight, attachmentLimit));
        composerHeight = height is { } value && value > floor + 0.5 ? Math.Min(value, max) : null;
        if (composerHeight is { } chosen)
        {
            Composer.MinHeight = chosen;
            Composer.MaxHeight = Math.Max(chosen, Math.Min(DefaultMaxHeight, max));
            Composer.VerticalContentAlignment = VerticalAlignment.Stretch;
            ComposerPlaceholder.VerticalAlignment = VerticalAlignment.Top;
        }
        else
        {
            Composer.ClearValue(MinHeightProperty);
            Composer.MaxHeight = Math.Max(floor, Math.Min(DefaultMaxHeight, max));
            Composer.ClearValue(VerticalContentAlignmentProperty);
            ComposerPlaceholder.VerticalAlignment = VerticalAlignment.Center;
        }
    }

    private void SaveComposerHeight()
    {
        var height = composerHeight;
        _ = ShellLayoutStore.Shared?.UpdateAsync(preferences => preferences with { ComposerHeight = height });
    }
}
