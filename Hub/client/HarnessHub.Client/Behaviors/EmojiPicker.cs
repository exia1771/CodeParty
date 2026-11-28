using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// 2026-11-08 Exia：“聊天气泡和输入区域顺带支持下 emoji”. A composer button opens a small emoji panel above it; choosing an
/// emoji inserts it at the caret (replacing the selection) and keeps the panel open for more. Esc or clicking elsewhere
/// closes it and focus returns to the composer. Nothing is inserted while an IME composition is in progress.
/// WPF draws emoji from Segoe UI Emoji as single-colour outlines (it has no colour-font layers); see Font.Ui.
/// </summary>
public static class EmojiPicker
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(TextBox), typeof(EmojiPicker), new PropertyMetadata(null, OnTargetChanged));

    public static TextBox? GetTarget(DependencyObject element) => (TextBox?)element.GetValue(TargetProperty);

    public static void SetTarget(DependencyObject element, TextBox? value) => element.SetValue(TargetProperty, value);

    private static readonly DependencyProperty PopupProperty = DependencyProperty.RegisterAttached(
        "Popup", typeof(Popup), typeof(EmojiPicker), new PropertyMetadata(null));

    /// <summary>The open panel of a picker button, if any (checks and automation).</summary>
    public static Popup? GetPopup(DependencyObject element) => (Popup?)element.GetValue(PopupProperty);

    internal sealed record Category(string Name, string Icon, string[] Items);

    /// <summary>Recently chosen emoji, newest first, for this app session only (not stored on disk).</summary>
    private static readonly List<string> Recent = [];
    private const int RecentLimit = 16;

    internal static readonly Category[] Categories =
    [
        new(Loc.T("Chat.0002"), "😀", Split("😀 😃 😄 😁 😆 😅 🤣 😂 🙂 🙃 😉 😊 😇 🥰 😍 🤩 😘 😋 😛 😜 🤪 😝 🤗 🤭 🤫 🤔 🤐 😐 😑 😶 😏 😒 🙄 😬 😌 😔 😪 😴 😷 🤒 🤕 🤯 🥳 😎 🤓 🧐 😕 😟 🙁 😮 😯 😲 😳 🥺 😦 😧 😨 😰 😥 😢 😭 😱 😖 😣 😞 😓 😩 😫 🥱 😤 😡 😠 🤬 😈 💀 💩 🤡 👻 👽 🤖")),
        new(Loc.T("Chat.0003"), "👍", Split("👍 👎 👌 ✌️ 🤞 🤟 🤘 🤙 👈 👉 👆 👇 ☝️ ✋ 🤚 🖐️ 🖖 👋 🤝 🙏 👏 🙌 👐 🤲 💪 ✍️ 🫡 🙇 🙋 🤷 🤦 🙆 🙅")),
        new(Loc.T("Chat.0004"), "❤️", Split("❤️ 🧡 💛 💚 💙 💜 🖤 🤍 💔 ❣️ 💕 💞 💓 💗 💖 💘 💝 ✨ ⭐ 🌟 💫 🔥 💯 ✅ ❌ ⚠️ ❓ ❗ 💡 🎉 🎊 🎁 🏆 🥇 👀 💤 💢 💦")),
        new(Loc.T("Chat.0005"), "💻", Split("💻 🖥️ ⌨️ 🖱️ 📱 📝 📌 📎 📁 📂 📊 📈 📉 🗂️ 🔍 🔧 🔨 ⚙️ 🧪 🐛 🚀 📦 🔒 🔑 ⏰ ⌛ 📅 📣 💬 🧠 ☕ 🍵 🍕 🍔 🍰 🍺")),
        new(Loc.T("Chat.0006"), "🐱", Split("🐱 🐶 🐭 🐹 🐰 🦊 🐻 🐼 🐨 🐯 🦁 🐮 🐷 🐸 🐵 🐔 🐧 🐦 🐤 🦄 🐝 🐟 🐳 🐬 🐙 🌸 🌹 🌻 🍀 🌈 ☀️ 🌙 ⛅ ❄️ 🌊 🍎 🍓 🍉"))
    ];

    private static string[] Split(string items) => items.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static void OnTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not ButtonBase button) return;
        button.Click -= OnButtonClick;
        if (args.NewValue is TextBox) button.Click += OnButtonClick;
    }

    private static void OnButtonClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ButtonBase button || GetTarget(button) is not { } target) return;
        if (GetPopup(button) is { IsOpen: true } open)
        {
            open.IsOpen = false;
            return;
        }

        var popup = GetPopup(button) ?? Create(button, target);
        popup.Child = BuildPanel(popup, target);
        popup.IsOpen = true;
        // Keyboard users land on the first emoji; arrows move inside the grid.
        popup.Child.Dispatcher.BeginInvoke(() => FirstEmoji(popup.Child)?.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private static Popup Create(ButtonBase button, TextBox target)
    {
        var popup = new Popup
        {
            PlacementTarget = button, Placement = PlacementMode.Top, StaysOpen = false, AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None, Focusable = false
        };
        popup.Closed += (_, _) =>
        {
            if (target.IsEnabled && target.IsVisible) target.Focus();
        };
        button.SetValue(PopupProperty, popup);
        return popup;
    }

    private static FrameworkElement BuildPanel(Popup popup, TextBox target)
    {
        var grid = new WrapPanel { Width = 8 * 34 };
        KeyboardNavigation.SetDirectionalNavigation(grid, KeyboardNavigationMode.Cycle);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var title = new TextBlock { FontSize = 12, Margin = new Thickness(4, 0, 0, 4) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        var shown = Recent.Count > 0 ? new Category(Loc.T("Chat.0007"), "🕘", Recent.ToArray()) : Categories[0];

        void Show(Category category)
        {
            shown = category;
            title.Text = category.Name;
            grid.Children.Clear();
            foreach (var emoji in category.Items) grid.Children.Add(EmojiButton(emoji, () => Insert(target, emoji)));
            foreach (var tab in tabs.Children.OfType<ToggleButton>()) tab.IsChecked = Equals(tab.Tag, category.Name);
        }

        var categories = Recent.Count > 0 ? [new Category(Loc.T("Chat.0007"), "🕘", Recent.ToArray()), .. Categories] : Categories;
        foreach (var category in categories)
        {
            var tab = new ToggleButton
            {
                Content = Face(category.Icon, 18), Tag = category.Name, Width = 34, Height = 30, FontSize = 16, Padding = new Thickness(0),
                ToolTip = category.Name, Cursor = Cursors.Hand
            };
            tab.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
            tab.SetResourceReference(Control.FontFamilyProperty, "Font.Ui");
            AutomationProperties.SetName(tab, Loc.T("Chat.0008") + category.Name);
            var current = category;
            tab.Click += (_, _) => Show(current);
            tabs.Children.Add(tab);
        }
        Show(shown);

        var scroll = new ScrollViewer
        {
            Content = grid, MaxHeight = 6 * 34, Width = grid.Width + SystemParameters.VerticalScrollBarWidth, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        var body = new StackPanel();
        body.Children.Add(tabs);
        body.Children.Add(title);
        body.Children.Add(scroll);
        var card = new Border
        {
            Child = body, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(8),
            Margin = new Thickness(8), Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.18 }
        };
        // A popup is its own visual tree: it does not inherit the window's Font.Ui (Chinese labels would show as boxes).
        card.SetResourceReference(TextElement.FontFamilyProperty, "Font.Ui");
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        AutomationProperties.SetName(card, Loc.T("Chat.0009"));
        card.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            popup.IsOpen = false;
            args.Handled = true;
        };
        return card;
    }

    private static Button EmojiButton(string emoji, Action insert)
    {
        var button = new Button
        {
            Content = Face(emoji, 22), Tag = emoji, Width = 34, Height = 34, FontSize = 19, Padding = new Thickness(0), Cursor = Cursors.Hand,
            ToolTip = emoji
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
        button.SetResourceReference(Control.FontFamilyProperty, "Font.Ui");
        button.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        AutomationProperties.SetName(button, emoji);
        button.Click += (_, _) => insert();
        return button;
    }

    /// <summary>The colour drawing when the font has one (HarnessHub.Client.Controls.ColorEmoji), else the outline text.</summary>
    private static object Face(string emoji, double size) => Controls.ColorEmoji.Get(emoji) is { } glyph
        ? new Image { Source = glyph.Image, Height = size * glyph.HeightEm, Width = size * glyph.WidthEm, Stretch = Stretch.Uniform, SnapsToDevicePixels = true }
        : emoji;

    private static Button? FirstEmoji(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is Button { Parent: WrapPanel } button) return button;
            if (FirstEmoji(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>Puts <paramref name="emoji"/> at the caret, replacing any selection, and remembers it as recent.</summary>
    public static bool Insert(TextBox target, string emoji)
    {
        if (!target.IsEnabled || target.IsReadOnly || ChatInput.GetIsComposing(target) || string.IsNullOrEmpty(emoji)) return false;
        var text = target.Text ?? string.Empty;
        var start = Math.Clamp(target.SelectionStart, 0, text.Length);
        var length = Math.Clamp(target.SelectionLength, 0, text.Length - start);
        if (target.MaxLength > 0 && text.Length - length + emoji.Length > target.MaxLength) return false;
        // SelectedText keeps the TextBox undo stack (Ctrl+Z removes the emoji) instead of replacing the whole text.
        target.Select(start, length);
        target.SelectedText = emoji;
        target.Select(start + emoji.Length, 0);
        target.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        Recent.Remove(emoji);
        Recent.Insert(0, emoji);
        if (Recent.Count > RecentLimit) Recent.RemoveAt(Recent.Count - 1);
        return true;
    }
}
