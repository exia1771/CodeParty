using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Views.Settings;
using static Phase1MainWindowFixture;

internal static class SettingsHeaderChecks
{
    public static void Invoke(Button button)
    {
        if (!button.IsVisible || !button.IsEnabled)
            throw new InvalidOperationException($"Cannot invoke {button.Name} in the settings header");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    // Use each suite's real view model and populated rows. A localized header must
    // stay attached to the list, even if its actions wrap to a second line.
    public static void Check(AllSettingsWindow window, FrameworkElement scope, string? output, string page,
        string cardName, string headerName, string bodyName, string[] buttons, Action? refresh = null)
    {
        var width = window.Width;
        var language = AppLocalization.Current.Choice;
        FrameworkElement Part(string id) => scope.FindName(id) as FrameworkElement
            ?? throw new InvalidOperationException($"Missing {page} element {id}");
        try
        {
            window.Width = 560;
            foreach (var locale in new[] { LanguageChoice.ZhCn, LanguageChoice.EnUs })
            {
                AppLocalization.Current.Apply(locale);
                Drain();
                refresh?.Invoke();
                ((ScrollViewer)window.FindName("ContentScroll")).ScrollToTop();
                window.UpdateLayout();
                Drain();
                var card = Part(cardName);
                var header = Part(headerName);
                var body = Part(bodyName);
                if (!card.IsVisible || !card.IsAncestorOf(header) || !header.IsVisible ||
                    !card.IsAncestorOf(body) || !body.IsVisible ||
                    header.TranslatePoint(new Point(0, header.ActualHeight), card).Y >
                    body.TranslatePoint(new Point(), card).Y + 1)
                    throw new InvalidOperationException($"{page} header must be in the same card and above its content");
                if (Math.Abs(window.ActualWidth - 560) > 1 ||
                    card.TranslatePoint(new Point(card.ActualWidth, 0), window).X > window.ActualWidth + 1)
                    throw new InvalidOperationException($"{page} card exceeds the narrow window");
                foreach (var name in buttons)
                {
                    var button = Part(name);
                    var pos = button.TranslatePoint(new Point(), header);
                    if (!button.IsVisible || !header.IsAncestorOf(button) || string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))
                        || button.ActualWidth < 20 || pos.X < -1 || pos.Y < -1
                        || pos.X + button.ActualWidth > header.ActualWidth + 1 || pos.Y + button.ActualHeight > header.ActualHeight + 1)
                        throw new InvalidOperationException($"{page} {name} missing or clipped in {locale}");
                }
                var suffix = locale == LanguageChoice.ZhCn ? "zh" : "en";
                SaveElement(window, output, $"{page}-560-{suffix}.png");
            }
        }
        finally
        {
            window.Width = width;
            AppLocalization.Current.Apply(language);
            Drain();
        }
    }
}
