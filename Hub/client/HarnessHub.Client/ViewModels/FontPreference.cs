using System.Windows.Media;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels;

public sealed class FontPreference : ObservableObject
{
    public const int MaximumSize = 24;

    // Keep symbol fonts out of text fallback chains (including the FlowDocument emoji path).
    private static readonly Lazy<string[]> Installed = new(() => Fonts.SystemFontFamilies
        .Select(font => font.Source)
        .Where(name => name is not ("Segoe UI Emoji" or "Segoe UI Symbol" or "Segoe Fluent Icons" or "Segoe MDL2 Assets")
            && !name.StartsWith('@') && !name.Contains(','))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)
        .Prepend(string.Empty).ToArray());

    private readonly string labelKey;
    private string family = string.Empty;
    private string chineseFamily = string.Empty;
    private readonly Dictionary<string, FontFamily> resolvedByBase = new(StringComparer.Ordinal);
    private (string Chinese, string Latin) resolvedFor;
    private double size;

    public FontPreference(string labelKey, double defaultSize, bool showsComposerToggle = false)
    {
        this.labelKey = labelKey;
        size = defaultSize;
        // Keep the chat body's fractional default selectable in the same seven-row list.
        SizePresets = [12, 13, 14, defaultSize == 14.5 ? defaultSize : 15, 16, 18, MaximumSize];
        ShowsComposerToggle = showsComposerToggle;
        ResetSize = new RelayCommand(() => Size = defaultSize);
        ObserveLanguage(nameof(Label), nameof(SizeLabel), nameof(ResetLabel), nameof(ChineseLabel), nameof(EnglishLabel));
    }

    public IReadOnlyList<double> SizePresets { get; }
    public bool ShowsComposerToggle { get; }

    public string Label => Loc.T(labelKey);
    public string ChineseLabel => $"{Label} · {Loc.T("Settings.ChineseFont")}";
    public string EnglishLabel => $"{Label} · {Loc.T("Settings.EnglishFont")}";
    public string SizeLabel => Loc.F("Settings.FontSize", Label, MaximumSize);
    public string ResetLabel => Loc.F("Settings.FontReset", Label);
    public RelayCommand ResetSize { get; }
    public IReadOnlyList<string> Families => Installed.Value;

    // Family retains the original preference key for Latin text.
    public string Family
    {
        get => family;
        set => SetFamily(ref family, value, nameof(Family));
    }

    public string ChineseFamily
    {
        get => chineseFamily;
        set => SetFamily(ref chineseFamily, value, nameof(ChineseFamily));
    }

    private void SetFamily(ref string field, string? value, string property)
    {
        if (value is not null) SetProperty(ref field, value.Length == 0 || Families.Contains(value) ? value : string.Empty, property);
    }

    internal FontFamily Resolve(FontFamily ui)
    {
        if (ChineseFamily.Length == 0 && Family.Length == 0) return ui;
        var key = (ChineseFamily, Family);
        if (resolvedFor != key)
        {
            resolvedByBase.Clear();
            resolvedFor = key;
        }
        if (resolvedByBase.TryGetValue(ui.Source, out var cached)) return cached;
        string Target(string name) => name.Length == 0 ? ui.Source : $"{name}, {ui.Source}";
        // WPF maps each character before doing glyph fallback. Han, CJK punctuation and
        // full-width forms must win even when the Latin font contains Chinese glyphs.
        var font = new FontFamily();
        font.FamilyMaps.Add(new FontFamilyMap
        {
            Unicode = "2E80-2FDF,3000-303F,3100-312F,31A0-31BF,31C0-31EF,3400-4DBF,4E00-9FFF,F900-FAFF,FE10-FE1F,FE30-FE4F,FF00-FFEF,20000-2FA1F,30000-323AF",
            Target = Target(ChineseFamily)
        });
        font.FamilyMaps.Add(new FontFamilyMap { Target = Target(Family) });
        resolvedByBase[ui.Source] = font;
        return font;
    }

    public double Size
    {
        get => size;
        set { if (value >= 8 && double.IsFinite(value)) SetProperty(ref size, Math.Min(value, MaximumSize)); }
    }

    public void Restore(string? savedFamily, double? savedSize, string? savedChineseFamily = null)
    {
        Family = savedFamily ?? string.Empty;
        // A missing key means a legacy single selection. An explicit empty key means system.
        ChineseFamily = savedChineseFamily ?? Family;
        if (savedSize is { } px) Size = px;
    }
}
