using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.Localization;

/// <summary>
/// Runtime localization store for the WPF desktop client and host. Supports instant switching
/// between Simplified Chinese (zh-CN) and English (en-US), plus Follow System (zh* -> zh-CN, else en-US).
/// </summary>
public sealed class AppLocalization : ObservableObject
{
    private static readonly Assembly ClientAssembly = typeof(AppLocalization).Assembly;
    private static readonly IReadOnlyDictionary<string, string> ZhStrings = LoadCatalog("Strings.zh-CN.json");
    private static readonly IReadOnlyDictionary<string, string> EnStrings = LoadCatalog("Strings.en-US.json");

    /// <summary>The OS UI culture captured once at startup before any in-app override.</summary>
    public static CultureInfo InitialSystemCulture { get; } = CultureInfo.CurrentUICulture;

    public static AppLocalization Current { get; } = new();

    private readonly object subscribersGate = new();
    private readonly List<(WeakReference<object> Target, Action<object> Callback)> weakSubscribers = [];
    private CultureInfo systemCulture = InitialSystemCulture;
    private LanguageChoice choice = LanguageChoice.System;
    private string effectiveLanguage;
    private CultureInfo culture;
    private bool cultureApplied;

    private AppLocalization()
    {
        effectiveLanguage = LanguageChoiceCodec.ResolveEffectiveLanguage(choice, systemCulture);
        culture = CultureInfo.GetCultureInfo(effectiveLanguage);
    }

    internal static IReadOnlyDictionary<string, string> ZhCatalog => ZhStrings;
    internal static IReadOnlyDictionary<string, string> EnCatalog => EnStrings;

    internal int WeakSubscriberCount
    {
        get
        {
            lock (subscribersGate) return weakSubscribers.Count;
        }
    }

    public LanguageChoice Choice => choice;

    public string EffectiveLanguage => effectiveLanguage;

    public bool IsEnglish => string.Equals(effectiveLanguage, LanguageChoiceCodec.English, StringComparison.Ordinal);

    public CultureInfo Culture => culture;

    public CultureInfo SystemCulture => systemCulture;

    public event EventHandler? LanguageChanged;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        var primary = IsEnglish ? EnStrings : ZhStrings;
        if (primary.TryGetValue(key, out var value)) return value;
        if (ZhStrings.TryGetValue(key, out var fallback)) return fallback;
        return key;
    }

    public string Format(string key, params object?[] args) =>
        string.Format(culture, Get(key), args);

    public string Pick(string zh, string en) => IsEnglish ? en : zh;

    public void Apply(LanguageChoice nextChoice)
    {
        var nextEffective = LanguageChoiceCodec.ResolveEffectiveLanguage(nextChoice, systemCulture);
        var choiceChanged = choice != nextChoice;
        var effectiveChanged = !string.Equals(effectiveLanguage, nextEffective, StringComparison.Ordinal);
        var threadCultureMismatch = !cultureApplied
            || !string.Equals(Thread.CurrentThread.CurrentUICulture.Name, nextEffective, StringComparison.Ordinal)
            || !string.Equals(CultureInfo.DefaultThreadCurrentUICulture?.Name, nextEffective, StringComparison.Ordinal)
            || !string.Equals(Thread.CurrentThread.CurrentCulture.Name, nextEffective, StringComparison.Ordinal)
            || !string.Equals(CultureInfo.DefaultThreadCurrentCulture?.Name, nextEffective, StringComparison.Ordinal);

        if (!choiceChanged && !effectiveChanged && !threadCultureMismatch) return;

        choice = nextChoice;
        effectiveLanguage = nextEffective;
        culture = CultureInfo.GetCultureInfo(nextEffective);
        cultureApplied = true;
        ApplyThreadCultures(culture);

        void Notify()
        {
            ApplyWpfWindowLanguages(culture);
            if (choiceChanged) OnPropertyChanged(nameof(Choice));
            if (effectiveChanged)
            {
                OnPropertyChanged(nameof(EffectiveLanguage));
                OnPropertyChanged(nameof(IsEnglish));
                OnPropertyChanged(nameof(Culture));
                OnPropertyChanged("Item[]");
                LanguageChanged?.Invoke(this, EventArgs.Empty);
                NotifyWeakSubscribers();
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Notify();
        else dispatcher.Invoke(Notify);
    }

    internal void SetSystemCultureForTesting(CultureInfo? nextSystemCulture)
    {
        systemCulture = nextSystemCulture ?? InitialSystemCulture;
        var nextEffective = LanguageChoiceCodec.ResolveEffectiveLanguage(choice, systemCulture);
        var effectiveChanged = !string.Equals(effectiveLanguage, nextEffective, StringComparison.Ordinal);

        effectiveLanguage = nextEffective;
        culture = CultureInfo.GetCultureInfo(nextEffective);
        cultureApplied = true;
        ApplyThreadCultures(culture);

        void Notify()
        {
            ApplyWpfWindowLanguages(culture);
            OnPropertyChanged(nameof(SystemCulture));
            if (effectiveChanged)
            {
                OnPropertyChanged(nameof(EffectiveLanguage));
                OnPropertyChanged(nameof(IsEnglish));
                OnPropertyChanged(nameof(Culture));
                OnPropertyChanged("Item[]");
                LanguageChanged?.Invoke(this, EventArgs.Empty);
                NotifyWeakSubscribers();
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Notify();
        else dispatcher.Invoke(Notify);
    }

    /// <summary>Synchronizes the current WPF window's <see cref="FrameworkElement.Language"/> with the active culture.</summary>
    public void SyncWindowLanguage(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var xmlLanguage = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
        if (!Equals(element.Language, xmlLanguage))
        {
            element.Language = xmlLanguage;
        }
    }

    private static void ApplyThreadCultures(CultureInfo target)
    {
        CultureInfo.DefaultThreadCurrentUICulture = target;
        Thread.CurrentThread.CurrentUICulture = target;
        CultureInfo.DefaultThreadCurrentCulture = target;
        Thread.CurrentThread.CurrentCulture = target;
    }

    private static void ApplyWpfWindowLanguages(CultureInfo target)
    {
        var app = Application.Current;
        if (app is null) return;
        var xmlLanguage = XmlLanguage.GetLanguage(target.IetfLanguageTag);
        foreach (Window window in app.Windows)
        {
            if (!Equals(window.Language, xmlLanguage))
            {
                window.Language = xmlLanguage;
            }
        }
    }

    public void RegisterWeak(object target, Action<object> callback)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(callback);
        lock (subscribersGate)
        {
            PruneLocked();
            weakSubscribers.Add((new WeakReference<object>(target), callback));
        }
    }

    private void NotifyWeakSubscribers()
    {
        List<(object Target, Action<object> Callback)> snapshot;
        lock (subscribersGate)
        {
            snapshot = new List<(object, Action<object>)>(weakSubscribers.Count);
            for (var index = weakSubscribers.Count - 1; index >= 0; index--)
            {
                if (weakSubscribers[index].Target.TryGetTarget(out var target))
                {
                    snapshot.Add((target, weakSubscribers[index].Callback));
                }
                else
                {
                    weakSubscribers.RemoveAt(index);
                }
            }
        }

        for (var index = snapshot.Count - 1; index >= 0; index--)
        {
            snapshot[index].Callback(snapshot[index].Target);
        }
    }

    private void PruneLocked()
    {
        if (weakSubscribers.Count < 64) return;
        for (var index = weakSubscribers.Count - 1; index >= 0; index--)
        {
            if (!weakSubscribers[index].Target.TryGetTarget(out _))
            {
                weakSubscribers.RemoveAt(index);
            }
        }
    }

    private static IReadOnlyDictionary<string, string> LoadCatalog(string fileName)
    {
        var resourceName = $"HarnessHub.Client.Localization.{fileName}";
        using var stream = ClientAssembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing localization resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }
}

/// <summary>Concise static entry point for C# code.</summary>
public static class Loc
{
    public static bool IsEnglish => AppLocalization.Current.IsEnglish;

    public static CultureInfo Culture => AppLocalization.Current.Culture;

    public static string T(string key) => AppLocalization.Current.Get(key);

    public static string F(string key, params object?[] args) => AppLocalization.Current.Format(key, args);

    public static string Pick(string zh, string en) => AppLocalization.Current.Pick(zh, en);
}
