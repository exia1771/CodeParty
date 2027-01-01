using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HarnessHub.Client.Views.Settings;

public partial class SettingsEditorCardResources : ResourceDictionary
{
    public SettingsEditorCardResources() => InitializeComponent();
}

public sealed class SettingsEditorCard : ContentControl
{
    public static readonly DependencyProperty FieldIconProperty = DependencyProperty.RegisterAttached(
        "FieldIcon", typeof(string), typeof(SettingsEditorCard), new PropertyMetadata(string.Empty));

    public static string GetFieldIcon(DependencyObject target) => (string)target.GetValue(FieldIconProperty);
    public static void SetFieldIcon(DependencyObject target, string value) => target.SetValue(FieldIconProperty, value);

    public static readonly DependencyProperty SaveCommandProperty = DependencyProperty.Register(
        nameof(SaveCommand), typeof(ICommand), typeof(SettingsEditorCard));
    public static readonly DependencyProperty SaveLabelProperty = DependencyProperty.Register(
        nameof(SaveLabel), typeof(string), typeof(SettingsEditorCard));
    public static readonly DependencyProperty SaveOnEnterProperty = DependencyProperty.Register(
        nameof(SaveOnEnter), typeof(bool), typeof(SettingsEditorCard));
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(
        nameof(IsBusy), typeof(bool), typeof(SettingsEditorCard));

    public ICommand SaveCommand { get => (ICommand)GetValue(SaveCommandProperty); set => SetValue(SaveCommandProperty, value); }
    public string SaveLabel { get => (string)GetValue(SaveLabelProperty); set => SetValue(SaveLabelProperty, value); }
    public bool SaveOnEnter { get => (bool)GetValue(SaveOnEnterProperty); set => SetValue(SaveOnEnterProperty, value); }
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
}
