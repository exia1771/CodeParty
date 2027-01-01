using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Settings;

internal static class SettingsControlChecks
{
    internal static void CheckPicker(ComboBox box)
    {
        if (Window.GetWindow(box) is not AllSettingsWindow) return;
        var popup = (Popup)box.Template.FindName("PART_Popup", box);
        var rows = Program.Descendants<ComboBoxItem>(popup.Child).Where(row => row.IsVisible).ToArray();
        Require(rows.Length > 0, $"{box.Name} has no visible options");
        if (box.IsEditable && box.SelectedIndex < 0)
            Require(rows.All(row => !row.IsSelected), "custom text must not claim a matching suggestion");
        else
            Require(rows.Any(row => row.IsSelected), $"{box.Name} did not show its saved selection");
        foreach (var row in rows)
        {
            Require(row.Template == box.FindResource("PickerOption")
                && row.Template.FindName("SelectedCheck", row) is FrameworkElement mark
                && mark.Visibility == (row.IsSelected ? Visibility.Visible : Visibility.Hidden),
                $"{box.Name} did not reserve the check mark slot on every row");
        }
    }

    internal static void CheckSwitch(CheckBox toggle)
    {
        var window = Window.GetWindow(toggle)!;
        var settings = ((MainWindowViewModel)window.DataContext).Settings;
        var provider = (IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!;
        var pill = (Grid)toggle.Template.FindName("SwitchPill", toggle);
        var thumb = (ToggleSwitchThumb)toggle.Template.FindName("Thumb", toggle);
        var active = (Border)toggle.Template.FindName("TrackOn", toggle);
        var original = toggle.IsChecked;
        var initial = thumb.Progress;
        var bounds = new Rect(pill.TranslatePoint(default, window), pill.RenderSize);
        void CheckPosition()
        {
            Require(new Rect(pill.TranslatePoint(default, window), pill.RenderSize) == bounds,
                "Toggling the switch moved its input area");
            Require(Math.Abs(thumb.RenderTransform.Value.OffsetX - 18 * thumb.Progress) < .01
                && Math.Abs(active.Opacity - thumb.Progress) < .01, "Track and thumb did not move together");
        }

        try
        {
            Motion.SetUserReduced(false);
            provider.Toggle();
            if (!Motion.IsReduced)
            {
                var timer = Stopwatch.StartNew();
                while (thumb.Progress == initial && timer.Elapsed < TimeSpan.FromSeconds(3))
                {
                    Phase1MainWindowFixture.Drain();
                    Thread.Sleep(4);
                }
                Require(thumb.Progress is > 0 and < 1, "No intermediate switch position was rendered");
                CheckPosition();
            }
            var beforeReverse = thumb.Progress;
            provider.Toggle();
            Require(Motion.IsReduced || Math.Abs(thumb.Progress - beforeReverse) < .01,
                "Reversing the switch restarted its animation from an endpoint");
            Motion.SetUserReduced(true);
            Require(toggle.IsChecked == original && thumb.Progress == initial && !thumb.HasAnimatedProperties,
                "Reduced motion did not finish the reversed transition");
            CheckPosition();
            provider.Toggle();
            Require(thumb.Progress == 1 - initial && !thumb.HasAnimatedProperties,
                "Reduced motion still animated a fresh toggle");
            CheckPosition();
        }
        finally
        {
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, original);
            Motion.SetUserReduced(settings.IsReducedMotion);
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
