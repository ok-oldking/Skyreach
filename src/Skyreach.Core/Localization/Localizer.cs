using System.ComponentModel;
using System.Globalization;

namespace Skyreach.Core.Localization;

/// <summary>
/// English source strings are the keys; other languages map them to translations.
/// Bind to the indexer ("[Send]") so the UI follows language changes live.
/// </summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public static Localizer Instance { get; } = new();

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Catalogs = new()
    {
        ["zh"] = ChineseCatalog.Strings,
    };

    private IReadOnlyDictionary<string, string>? _catalog;

    public string Language { get; private set; } = "en";
    /// <summary>
    /// False also where the "zh" catalog only stands in for Traditional Chinese, because the
    /// preference follows a system in that language.
    /// </summary>
    public bool IsSimplifiedChinese { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;

    public string this[string key] => Translate(key);

    public static string T(string key) => Instance.Translate(key);
    public static string T(string key, params object[] args) => Instance.Render(key, args);

    // Retain the template (weakly) for live status lines. Never guess which part was a formatted argument.
    private sealed record Source(string Key, object[]? Args);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, Source> Rendered = new();

    private string Render(string key, object[]? args)
    {
        var source = Lookup(key);
        var value = ProductName.Label(source, format: args != null);
        if (args != null) value = string.Format(CultureInfo.CurrentCulture, value, args);
        if (source.Contains(ProductName.Default, StringComparison.Ordinal) && value.Length > 0)
        {
            value = new string(value.AsSpan());
            Rendered.Add(value, new(key, args));
        }
        return value;
    }

    public string Translate(string key) => Render(key, null);

    private string Lookup(string key) =>
        _catalog is not null && _catalog.TryGetValue(key, out var value) ? value : key;

    /// <summary>
    /// Translate text that was shown in another language, such as a status line, after the
    /// language changed. Text with no catalog entry (e.g. with a value filled in) is kept.
    /// </summary>
    public static string Retranslate(string text)
    {
        if (text.Length == 0) return text;
        if (Rendered.TryGetValue(text, out var original)) return Instance.Render(original.Key, original.Args);
        foreach (var catalog in Catalogs.Values)
            foreach (var (key, value) in catalog)
                if (value == text) return T(key);
        return T(text);
    }

    /// <summary>"" follows the operating system's display language.</summary>
    public static string Resolve(string preference)
    {
        if (preference is "en" or "zh") return preference;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh" : "en";
    }

    private static bool IsTraditional(CultureInfo culture)
    {
        for (; culture.Name.Length > 0; culture = culture.Parent)
            if (culture.Name == "zh-Hant") return true;
        return false;
    }

    public void SetLanguage(string preference)
    {
        var language = Resolve(preference);
        // This can change while the catalog stays the same: from a Traditional Chinese system to "zh".
        var simplified = language == "zh" && (preference == "zh" || !IsTraditional(CultureInfo.CurrentUICulture));
        if (simplified != IsSimplifiedChinese)
        {
            IsSimplifiedChinese = simplified;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSimplifiedChinese)));
        }
        if (language == Language && (_catalog is not null || language == "en")) return;
        Language = language;
        _catalog = Catalogs.GetValueOrDefault(language);
        Refresh();
    }

    public int Revision { get; private set; }
    internal void Refresh()
    {
        Revision++;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Revision)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        LanguageChanged?.Invoke();
    }
}
