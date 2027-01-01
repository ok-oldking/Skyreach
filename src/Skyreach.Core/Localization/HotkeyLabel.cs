namespace Skyreach.Core.Localization;

/// <summary>
/// How a shortcut is shown. Presentation only: settings, key capture and the hotkey service keep names such as "Right Alt".
/// </summary>
public static class HotkeyLabel
{
    /// <summary>The side of a modifier in the current language. Other keys, such as the arrow "Right", keep their name.</summary>
    public static string Of(string key)
    {
        if (Localizer.Instance.Language == "en") return key;
        return string.Join("+", key.Split('+').Select(Part));
    }

    /// <summary>
    /// A translated sentence with the label of this key in it. Chinese has a space before "F8" or "Alt", but none between two
    /// Chinese characters: "按住 F8 说话" and "按住右 Alt 说话".
    /// </summary>
    public static string Sentence(string text, string key)
    {
        var label = Of(key);
        return label.Length > 0 && label[0] >= 0x2E80 ? text.Replace(" " + label, label) : text;
    }

    private static string Part(string part)
    {
        var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2) return part;
        var modifier = new[] { "Alt", "Ctrl", "Shift" }.FirstOrDefault(m => m.Equals(words[1], StringComparison.OrdinalIgnoreCase));
        if (modifier == null) return part;
        return words[0].ToLowerInvariant() switch
        {
            "left" => Localizer.T("Left {0}", modifier),
            "right" => Localizer.T("Right {0}", modifier),
            _ => part
        };
    }
}
