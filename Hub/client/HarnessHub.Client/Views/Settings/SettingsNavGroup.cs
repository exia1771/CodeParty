using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Settings;

/// <summary>A navigation group that reveals matching child pages during search.</summary>
public sealed class SettingsNavGroup : Expander
{
    public static readonly DependencyProperty IsFilteringProperty = DependencyProperty.Register(
        nameof(IsFiltering), typeof(bool), typeof(SettingsNavGroup),
        new PropertyMetadata(false, (group, _) => group.CoerceValue(IsExpandedProperty)));

    static SettingsNavGroup() => IsExpandedProperty.OverrideMetadata(typeof(SettingsNavGroup),
        new FrameworkPropertyMetadata(true, null,
            (group, value) => ((SettingsNavGroup)group).IsFiltering || (bool)value));

    public bool IsFiltering
    {
        get => (bool)GetValue(IsFilteringProperty);
        set => SetValue(IsFilteringProperty, value);
    }
}
