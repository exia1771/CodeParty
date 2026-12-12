using System.Windows.Media;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels;

public sealed class FontPreference : ObservableObject
{
    // Keep symbol fonts out of text fallback chains (including the FlowDocument emoji path).
    private static readonly Lazy<string[]> Installed = new(() => Fonts.SystemFontFamilies
        .Select(font => font.Source)
        .Where(name => name is not ("Segoe UI Emoji" or "Segoe UI Symbol" or "Segoe Fluent Icons" or "Segoe MDL2 Assets")
            && !name.StartsWith('@') && !name.Contains(','))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)
        .Prepend(string.Empty).ToArray());

    private readonly string labelKey;
    private string family = string.Empty;
    private double size;

    public FontPreference(string labelKey, double defaultSize)
    {
        this.labelKey = labelKey;
        size = defaultSize;
        ResetSize = new RelayCommand(() => Size = defaultSize);
        ObserveLanguage(nameof(Label), nameof(SizeLabel), nameof(ResetLabel));
    }

    public string Label => Loc.T(labelKey);
    public string SizeLabel => Loc.F("Settings.FontSize", Label);
    public string ResetLabel => Loc.F("Settings.FontReset", Label);
    public RelayCommand ResetSize { get; }
    public IReadOnlyList<string> Families => Installed.Value;

    public string Family
    {
        get => family;
        set
        {
            if (value is not null) SetProperty(ref family, value.Length == 0 || Families.Contains(value) ? value : string.Empty);
        }
    }

    public double Size
    {
        get => size;
        set { if (value is >= 8 and <= 72) SetProperty(ref size, value); }
    }

    public void Restore(string? savedFamily, double? savedSize)
    {
        Family = savedFamily ?? string.Empty;
        if (savedSize is { } px) Size = px;
    }
}
