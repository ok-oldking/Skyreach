using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Core.Guide;

/// <summary>Reads the prompt and the preferences that older versions kept in config.json.</summary>
internal static class GuideMigration
{
    private const string Prompt = "prompt", Library = "prompts", OldLibrary = "legacy_prompts", Learned = "learned_preferences", Reviewed = "reviewed_preferences";

    /// <summary>The old settings with something in them, or null.</summary>
    public static Dictionary<string, JsonElement>? Collect(IReadOnlyDictionary<string, JsonElement>? unknown)
    {
        if (unknown == null) return null;
        var found = new Dictionary<string, JsonElement>();
        foreach (var key in new[] { Prompt, Library, OldLibrary, Learned, Reviewed })
            if (unknown.TryGetValue(key, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && !(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0)) found[key] = value;
        return found.Count > 0 ? found : null;
    }

    /// <summary>The user's own prompt. Null when it was Skyreach's, and "" when the user wanted none.</summary>
    public static string? OwnPrompt(IReadOnlyDictionary<string, JsonElement> old, string language) =>
        old.TryGetValue(Prompt, out var prompt) && prompt.ValueKind == JsonValueKind.String ? prompt.GetString()
            : old.TryGetValue(Library, out var library) ? Selected(library, language) : null;

    public static List<GuideNote> Notes(IReadOnlyDictionary<string, JsonElement> old, string language)
    {
        var notes = new List<string>();
        if (old.TryGetValue(Learned, out var learned))
            notes.AddRange(learned.Items().Where(k => k.ValueKind == JsonValueKind.String).Select(k => Describe(k.GetString()!, language)).OfType<string>());
        if (old.TryGetValue(Reviewed, out var reviewed))
            foreach (var item in reviewed.Items().Where(i => i.Str("text").Trim().Length > 0))
                notes.Add((TopicName(item.Str("topic"), language) is { } topic ? topic + (language == "zh" ? "：" : ": ") : "") + item.Str("text").Trim());
        return notes.Select(n => n.ReplaceLineEndings(" ")).Where(n => n.Length <= GuideNote.Limit).Distinct().Select(n => new GuideNote(GuideSection.Preferences, n)).ToList();
    }

    private static string? TopicName(string topic, string language) => (topic, language == "zh") switch
    {
        ("gaming", false) => "In games", ("gaming", true) => "游戏中",
        ("coding", false) => "For coding", ("coding", true) => "编程时",
        ("research", false) => "For research", ("research", true) => "研究和查资料时",
        ("comparison", false) => "For comparisons", ("comparison", true) => "比较方案时",
        _ => null
    };

    private static string? Describe(string key, string language)
    {
        if (key.Split('/') is not [var topic, var id]) return null;
        (string English, string Chinese)? rule = id switch
        {
            "brief" => ("keep replies short", "简短回答"),
            "detail" => ("give detailed explanations", "详细解释"),
            "steps" => ("use step-by-step instructions", "分步骤说明"),
            "bullets" => ("use bullet points", "分点列出"),
            "no-tables" => ("explain in words without tables", "用文字说明，避免表格"),
            "tables" => ("use tables when helpful", "适合时用表格"),
            "examples" => ("include a concrete example", "给出具体例子"),
            "sources" => ("include links to sources", "附上来源链接"),
            "metric" => ("use metric units", "用公制单位"),
            "imperial" => ("use imperial units", "用英制单位"),
            "zh" => ("reply in Chinese", "用中文回答"),
            "en" => ("reply in English", "用英文回答"),
            _ => null
        };
        if (rule is not var (english, chinese)) return null;
        var text = language == "zh" ? chinese : english;
        return TopicName(topic, language) is { } scope ? scope + (language == "zh" ? "：" : ": ") + text : text;
    }

    /// <summary>The selected prompt of the library that the first versions had.</summary>
    private static string? Selected(JsonElement prompts, string language)
    {
        var list = prompts.Prop(language);
        var id = list.Str("selected_id");
        if (id == "none") return "";
        if (id is "" or "default") return null;
        var item = list.Prop("items").Items().FirstOrDefault(i => i.Str("id") == id);
        if (item.Prop("text").ValueKind != JsonValueKind.String) return null;
        var text = item.Str("text");
        foreach (var suffix in new[] { "For now, just say “Ready”.", "现在只需回复“准备好了”。" })
            if (text.TrimEnd().EndsWith(suffix, StringComparison.Ordinal)) return text.TrimEnd()[..^suffix.Length].TrimEnd();
        return text;
    }
}
