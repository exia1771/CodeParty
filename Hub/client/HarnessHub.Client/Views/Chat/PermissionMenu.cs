using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Two common modes, with application problems shown beside the affected mode.</summary>
public static class PermissionMenu
{
    public sealed record Scope(FrameworkElement Target, FrameworkElement? HostElement,
        INotifyPropertyChanged? Owner, Func<bool> IsCurrent);

    public static Scope CreateScope(FrameworkElement target, GroupViewModel group)
    {
        var context = target.DataContext;
        var (owner, hostElement) = FindHost(target);
        return new Scope(target, hostElement, owner as INotifyPropertyChanged, () => target.IsLoaded && target.IsVisible
            && ReferenceEquals(target.DataContext, context) && ReferenceEquals(FindHost(target).Owner, owner)
            && (owner is null || ReferenceEquals(owner.SelectedGroup, group)));
    }

    private static (IChatHost? Owner, FrameworkElement? Element) FindHost(DependencyObject target)
    {
        for (DependencyObject? node = target; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is FrameworkElement { DataContext: IChatHost owner } element) return (owner, element);
        return (null, null);
    }
    private static readonly DependencyProperty ObserverProperty = DependencyProperty.RegisterAttached(
        "Observer", typeof(MenuObserver), typeof(PermissionMenu));
    private static readonly (string Mode, string Label)[] Modes =
    [
        (ReceiverPermissionModes.WorkspaceWrite, Loc.T("Settings.0194")),
        (ReceiverPermissionModes.FullAccess, Loc.T("Settings.0195"))
    ];

    public static ContextMenu BuildSessionMenu(BranchPermissionSettingsViewModel model, Scope? scope = null, Action? openBrowserSites = null)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.FontFamilyProperty, "Font.Menu");
        menu.SetResourceReference(System.Windows.Controls.Control.FontSizeProperty, "Size.Menu");
        AutomationProperties.SetName(menu, Loc.T("Settings.0243"));
        void Populate() => PopulateSession(menu, model, scope, openBrowserSites);
        Observe(menu, model, Populate, () => Fingerprint(model), scope);
        Populate();
        return menu;
    }

    private static void Observe(ContextMenu menu, BranchPermissionSettingsViewModel model, Action populate, Func<string> fingerprint, Scope? scope)
    {
        (menu.GetValue(ObserverProperty) as MenuObserver)?.Detach();
        var observer = new MenuObserver(menu, model, populate, fingerprint, scope);
        menu.SetValue(ObserverProperty, observer);
    }

    private sealed class MenuObserver
    {
        private readonly ContextMenu menu;
        private readonly BranchPermissionSettingsViewModel model;
        private readonly Action populate;
        private readonly Func<string> fingerprint;
        private string presentation;
        private readonly Scope? scope;
        private bool observing;
        private bool detached;

        public MenuObserver(ContextMenu menu, BranchPermissionSettingsViewModel model, Action populate, Func<string> fingerprint, Scope? scope)
        {
            this.menu = menu;
            this.model = model;
            this.populate = populate;
            this.fingerprint = fingerprint;
            this.scope = scope;
            presentation = fingerprint();
            menu.Opened += Opened;
            menu.Closed += Closed;
            // A reused menu can already be open when its observer is replaced.
            if (menu.IsOpen) Opened(menu, new RoutedEventArgs());
        }

        private void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (detached || CloseIfStale()) return;
            var next = fingerprint();
            if (next == presentation) return;
            presentation = next;
            populate();
        }
        private void Opened(object? sender, RoutedEventArgs args)
        {
            // A replaced observer may still be in the current Opened event route.
            if (detached || observing || CloseIfStale()) return;
            observing = true;
            model.PropertyChanged += Changed;
            if (scope is { } captured)
            {
                if (captured.Owner is { } owner) PropertyChangedEventManager.AddHandler(owner, OwnerChanged, nameof(IChatHost.SelectedGroup));
                captured.Target.DataContextChanged += TargetChanged;
                captured.Target.IsVisibleChanged += TargetChanged;
                captured.Target.Unloaded += TargetUnloaded;
                if (captured.HostElement is { } host && !ReferenceEquals(host, captured.Target)) host.DataContextChanged += TargetChanged;
            }
            model.OpenMenu();
        }
        private void Closed(object? sender, RoutedEventArgs args)
        {
            if (!observing) return;
            observing = false;
            model.PropertyChanged -= Changed;
            if (scope is { } captured)
            {
                if (captured.Owner is { } owner) PropertyChangedEventManager.RemoveHandler(owner, OwnerChanged, nameof(IChatHost.SelectedGroup));
                captured.Target.DataContextChanged -= TargetChanged;
                captured.Target.IsVisibleChanged -= TargetChanged;
                captured.Target.Unloaded -= TargetUnloaded;
                if (captured.HostElement is { } host && !ReferenceEquals(host, captured.Target)) host.DataContextChanged -= TargetChanged;
            }
            model.CloseMenu();
        }
        private bool CloseIfStale()
        {
            if (detached) return false;
            if (scope?.IsCurrent() != false) return false;
            menu.IsOpen = false;
            return true;
        }
        private void OwnerChanged(object? sender, PropertyChangedEventArgs args) => CloseIfStale();
        private void TargetChanged(object sender, DependencyPropertyChangedEventArgs args) => CloseIfStale();
        private void TargetUnloaded(object sender, RoutedEventArgs args) { if (!detached) menu.IsOpen = false; }
        public void Detach()
        {
            if (detached) return;
            detached = true;
            Closed(menu, new RoutedEventArgs());
            menu.Opened -= Opened;
            menu.Closed -= Closed;
        }
    }

    private static string Fingerprint(BranchPermissionSettingsViewModel model) => JsonSerializer.Serialize(new
    {
        model.BranchId, Version = model.Settings?.Version, model.SelectedMode, model.ChoiceIdentity, model.SelectionHint, model.CanEdit,
        States = Modes.Select(mode => model.ChoiceStateFor(mode.Mode)).ToArray(),
        Problems = Modes.Select(mode => model.ProblemFor(mode.Mode)).ToArray()
    });

    private static void PopulateSession(ItemsControl menu, BranchPermissionSettingsViewModel model, Scope? scope, Action? openBrowserSites = null)
    {
        menu.Items.Clear();
        foreach (var (mode, label) in Modes) menu.Items.Add(Choice(model, mode, label, scope));
        if (openBrowserSites is not null)
        {
            menu.Items.Add(new Separator());
            var sitesItem = new MenuItem
            {
                Header = Loc.T("Preview.0266"),
                Icon = new Controls.HubIcon { Kind = "Globe", Width = 14, Height = 14 }
            };
            AutomationProperties.SetName(sitesItem, Loc.T("Preview.0295"));
            sitesItem.Click += (_, _) => openBrowserSites();
            menu.Items.Add(sitesItem);
        }
    }

    private static MenuItem Choice(BranchPermissionSettingsViewModel model, string mode, string label, Scope? scope)
    {
        var selected = model.SelectedMode == mode;
        var state = model.ChoiceStateFor(mode);
        var item = new MenuItem { Header = label, IsChecked = selected, IsEnabled = model.CanEdit, InputGestureText = state ?? string.Empty };
        var help = model.SelectionHint;
        if (model.ProblemFor(mode) is { } problem)
        {
            var warning = new Border { Width = 16, Height = 18, Margin = new Thickness(7, 0, 0, 0), Background = Brushes.Transparent, ToolTip = problem };
            var mark = new TextBlock { Text = "!", FontSize = 15, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
            mark.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
            warning.Child = mark;
            ToolTipService.SetShowOnDisabled(warning, true);
            AutomationProperties.SetName(warning, Loc.T("Chat.0730"));
            AutomationProperties.SetHelpText(warning, problem);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Tag = label };
            header.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(warning);
            item.Header = header;
            // Disabled menu entries also expose the same reason to pointer and keyboard users.
            help = string.IsNullOrEmpty(help) ? problem : help + "\n" + problem;
        }
        item.ToolTip = help;
        ToolTipService.SetShowOnDisabled(item, true);
        AutomationProperties.SetHelpText(item, help ?? string.Empty);
        if (selected)
        {
            item.FontWeight = FontWeights.SemiBold;
            item.SetResourceReference(Control.ForegroundProperty, "Brush.AccentStrong");
        }
        AutomationProperties.SetName(item, label + (selected ? Loc.T("Chat.0731") : string.Empty) + (state is null ? string.Empty : "，" + state));
        var key = $"branch-permissions-{Guid.NewGuid():N}";
        var select = model.CaptureSelection(mode, key, () => scope?.IsCurrent() != false);
        item.Click += (_, _) =>
        {
            if (model.CanEdit && scope?.IsCurrent() != false) _ = select();
        };
        return item;
    }
}
