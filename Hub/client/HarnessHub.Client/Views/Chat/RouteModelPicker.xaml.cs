using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.ComponentModel;
using System.Text.Json;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The direct chat's compact model pill. The menu is rebuilt each time it opens from the current settings, so it
/// never shows a stale catalog; a choice only sends the request — the pill changes when the service says so.
/// </summary>
public partial class RouteModelPicker : UserControl
{
    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(RouteModelPickerViewModel), typeof(RouteModelPicker), new PropertyMetadata(null));

    public RouteModelPicker() => InitializeComponent();

    /// <summary>
    /// Narrow composers show the icon, state glyph and the effort value only; the tooltips and UIA names still
    /// carry the full model and effort.
    /// </summary>
    public bool IsCompact
    {
        get => PillText.Visibility != Visibility.Visible;
        set
        {
            var visibility = value ? Visibility.Collapsed : Visibility.Visible;
            PillText.Visibility = visibility;
            EffortLabel.Visibility = visibility;
            EffortChevron.Visibility = visibility;
            ModelChevron.Visibility = visibility;
        }
    }

    /// <summary>
    /// The model name takes its full width (2026-11-07 user: “model 显示宽度自适应吧，显示全名”) up to what the composer
    /// can spare; the chat sets this from its width so a very long name trims instead of pushing Send away.
    /// </summary>
    public double ModelMaxWidth
    {
        get => ModelText.MaxWidth;
        set => ModelText.MaxWidth = Math.Max(60, value);
    }

    public RouteModelPickerViewModel? Model
    {
        get => (RouteModelPickerViewModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    /// <summary>The menu the pill opened last (for checks and keyboard focus); null while closed.</summary>
    public ContextMenu? OpenMenu { get; private set; }

    private void OnPillClick(object sender, RoutedEventArgs args) => ShowMenu();

    private void OnEffortClick(object sender, RoutedEventArgs args) => ShowEffortMenu();

    public ContextMenu? ShowMenu() => Model is { } model ? Show(BuildMenu(model), Pill) : null;

    /// <summary>The effort segment's menu: only the efforts of the model in effect.</summary>
    public ContextMenu? ShowEffortMenu() => Model is { } model ? Show(BuildEffortMenu(model), EffortPill) : null;

    private ContextMenu Show(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Top;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(OpenMenu, menu)) OpenMenu = null;
        };
        OpenMenu = menu;
        menu.IsOpen = true;
        return menu;
    }

    /// <summary>Builds the menu from the current settings: models with their efforts, then "跟随好友设置".</summary>
    public static ContextMenu BuildMenu(RouteModelPickerViewModel model) => Build(model, model.MenuAccessibleName, 240, PopulateMenu);

    /// <summary>Builds the effort menu: the effective model's efforts, the current one checked.</summary>
    public static ContextMenu BuildEffortMenu(RouteModelPickerViewModel model) => Build(model, Loc.F("Chat.0734", model.ModelLabelText), 180, PopulateEffortMenu);

    private static ContextMenu Build(RouteModelPickerViewModel model, string name, double minWidth, Action<ItemsControl, RouteModelPickerViewModel> populate)
    {
        var menu = new ContextMenu { MinWidth = minWidth };
        menu.SetResourceReference(FontFamilyProperty, "Font.Menu");
        menu.SetResourceReference(System.Windows.Controls.Control.FontSizeProperty, "Size.Menu");
        AutomationProperties.SetName(menu, name);
        populate(menu, model);
        var fingerprint = Fingerprint(model);
        void Refresh(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(RouteModelPickerViewModel.Settings) || Fingerprint(model) == fingerprint) return;
            fingerprint = Fingerprint(model);
            populate(menu, model);
        }
        menu.Opened += (_, _) => { model.PropertyChanged += Refresh; model.IsMenuOpen = true; };
        menu.Closed += (_, _) => { model.PropertyChanged -= Refresh; model.IsMenuOpen = false; };
        return menu;
    }

    /// <summary>Avatar menus use the same route catalog, effort choices and receipts as the direct-chat pill.</summary>
    public static MenuItem AddMemberMenu(ContextMenu menu, RouteModelPickerViewModel model)
    {
        var item = new MenuItem { Header = Loc.T("Chat.0345") };
        AutomationProperties.SetName(item, model.MenuAccessibleName);
        PopulateMenu(item, model);
        var fingerprint = Fingerprint(model);
        void Refresh(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(RouteModelPickerViewModel.Settings) || Fingerprint(model) == fingerprint) return;
            fingerprint = Fingerprint(model);
            PopulateMenu(item, model);
        }
        item.SubmenuOpened += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, item)) return;
            model.PropertyChanged -= Refresh;
            model.PropertyChanged += Refresh;
            PopulateMenu(item, model);
            model.IsMenuOpen = true;
        };
        item.SubmenuClosed += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, item)) return;
            model.PropertyChanged -= Refresh;
            model.IsMenuOpen = false;
        };
        menu.Items.Add(item);
        return item;
    }

    private static string Fingerprint(RouteModelPickerViewModel model) => JsonSerializer.Serialize(new {
        model.MembershipId, model.BranchId, model.CanPick, model.CanClear, model.PillText, model.SourceText, model.StateText,
        model.DisabledReason, model.Choices, ConnectorDesired = model.Settings?.ConnectorDesired });

    private static void PopulateMenu(ItemsControl menu, RouteModelPickerViewModel model)
    {
        menu.Items.Clear();
        var membership = model.MembershipId;
        var branch = model.BranchId;
        var connector = model.Settings?.ConnectorId;
        bool Current() => model.MembershipId == membership && model.BranchId == branch && model.Settings?.ConnectorId == connector;
        menu.Items.Add(Info(model.ScopeDescription));
        menu.Items.Add(Info(Loc.F("Chat.0735", model.PillText) + (model.SourceText.Length > 0 ? $"（{model.SourceText}）" : string.Empty)));
        menu.Items.Add(Info(Loc.T("Chat.0736") + model.StateText));
        if (model.DisabledReason is { } reason) menu.Items.Add(Info(reason));
        if (model.Choices.Count > 0) menu.Items.Add(new Separator());
        foreach (var choice in model.Choices)
        {
            var item = new MenuItem { Header = choice.Label, IsChecked = choice.IsCurrentModel, IsEnabled = model.CanPick };
            if (choice.IsCurrentModel) HighlightHeader(item);
            AutomationProperties.SetName(item, Loc.F("Chat.0409", choice.Label) + (choice.IsCurrentModel ? (model.IsOverride ? Loc.T("Chat.0737") : Loc.T("Chat.0410")) : string.Empty));
            var provider = choice.Provider;
            if (choice.Efforts.Count == 0)
            {
                var modelId = choice.ModelId;
                item.Click += (_, _) => { if (Current()) _ = model.SelectAsync(provider, modelId, null); };
            }
            else
            {
                foreach (var effort in choice.Efforts)
                {
                    var modelId = choice.ModelId;
                    var value = effort.Value;
                    var sub = new MenuItem { Header = Loc.T("Chat.0738") + effort.DisplayName, IsChecked = effort.IsCurrent };
                    if (effort.IsCurrent) Highlight(sub);
                    AutomationProperties.SetName(sub, Loc.F("Chat.0739", choice.Label, effort.DisplayName) + (effort.IsCurrent ? Loc.T("Chat.0413") : string.Empty));
                    sub.Click += (_, _) => { if (Current()) _ = model.SelectAsync(provider, modelId, value); };
                    item.Items.Add(sub);
                }
            }

            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var desired = model.Settings?.ConnectorDesired is { } friend
            ? $"{HarnessHub.Client.Presentation.ModelLabel.Of(friend.Provider, friend.ModelId)} · {RouteModelPickerViewModel.EffortName(friend.ReasoningEffort)}"
            : Loc.T("Chat.0740");
        var follow = new MenuItem
        {
            Header = Loc.F("Chat.0741", desired),
            IsChecked = !model.IsOverride && model.Settings is not null,
            IsEnabled = model.CanClear
        };
        AutomationProperties.SetName(follow, Loc.F("Chat.0742", desired));
        ToolTipService.SetShowOnDisabled(follow, true);
        follow.ToolTip = model.CanClear ? model.ClearScopeDescription : Loc.T("Chat.0743");
        follow.Click += (_, _) => { if (Current()) _ = model.ClearAsync(); };
        menu.Items.Add(follow);
    }

    private static void PopulateEffortMenu(ItemsControl menu, RouteModelPickerViewModel model)
    {
        menu.Items.Clear();
        var membership = model.MembershipId;
        var branch = model.BranchId;
        var connector = model.Settings?.ConnectorId;
        bool Current() => model.MembershipId == membership && model.BranchId == branch && model.Settings?.ConnectorId == connector;
        menu.Items.Add(Info(Loc.F("Chat.0744", model.ModelLabelText)));
        if (model.DisabledReason is { } reason) menu.Items.Add(Info(reason));
        else if (model.EffortChoices.Count == 0) menu.Items.Add(Info(Loc.T("Chat.0438")));
        if (model.EffortChoices.Count > 0) menu.Items.Add(new Separator());
        foreach (var effort in model.EffortChoices)
        {
            var value = effort.Value;
            var item = new MenuItem { Header = effort.DisplayName, IsChecked = effort.IsCurrent, IsEnabled = model.CanPickEffort };
            if (effort.IsCurrent) Highlight(item);
            AutomationProperties.SetName(item, Loc.F("Member.0289", effort.DisplayName) + (effort.IsCurrent ? Loc.T("Chat.0413") : string.Empty));
            item.Click += (_, _) => { if (Current()) _ = model.SelectEffortAsync(value); };
            menu.Items.Add(item);
        }
    }

    /// <summary>The effort in use (a leaf item): checked, semibold and in the accent color, so it stands out at a glance.</summary>
    private static void Highlight(MenuItem item)
    {
        item.FontWeight = FontWeights.SemiBold;
        item.SetResourceReference(ForegroundProperty, "Brush.AccentStrong");
    }

    /// <summary>
    /// The model in use: only its header text is semibold / accent. Font weight and foreground set on the item itself
    /// would be inherited by every effort in its submenu (2026-11-07 user: “思考模式错误的全高亮了”).
    /// </summary>
    private static void HighlightHeader(MenuItem item)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding());
        text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentStrong");
        item.HeaderTemplate = new DataTemplate { VisualTree = text };
    }

    private static MenuItem Info(string text) => new()
    {
        Header = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 },
        IsEnabled = false
    };
}
