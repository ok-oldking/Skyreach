using System.Text.Json;

namespace LiveAI.Core.Configuration;

public static class ChatPrompt
{
    private const string English =
        "Reply in the language I use unless I ask otherwise. Lead with the answer or the most useful next step. " +
        "Keep it brief and conversational, and add detail when it helps. " +
        "If I share a screenshot, use the visible labels and locations to guide me. Say when something is hard to read. " +
        "I may dictate my messages. Use our conversation and screenshots to silently infer what I meant and answer directly. " +
        "Even in progress updates, don’t repeat misheard words, explain a correction, or ask “Did you mean…?” " +
        "If you can’t answer without more context, ask only for the missing detail. " +
        "Charts, images, tables, and code blocks won’t be read aloud. Summarize the key point in plain language first " +
        "so I can follow by listening alone.";

    private const string Chinese =
        "除非我另有要求，请用我提问的语言回答。先说重点，或直接告诉我下一步怎么做。用自然、简洁的口语表达，需要时再展开。" +
        "如果我发了截图，请结合画面上的文字和位置说明。看不清的地方请直说。" +
        "我可能会用语音输入。请结合上下文和截图理解我的本意，直接回答。不要复述错词、解释纠错过程或问“你是说……吗？”，" +
        "汇报进度时也一样。只有在缺少关键信息、无法回答时，才直接问缺少的细节。" +
        "图表、图片、表格和代码块不会被朗读。如果用到这些内容，请先用通俗的话概括要点，让我只听语音也能明白。";

    public static string Default(string language) => language == "zh" ? Chinese : English;

    internal static string? Migrate(JsonElement prompts, string language)
    {
        if (prompts.ValueKind != JsonValueKind.Object || !prompts.TryGetProperty(language, out var list)
            || list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("selected_id", out var selected)
            || selected.ValueKind != JsonValueKind.String) return null;
        var id = selected.GetString();
        if (id == "none") return "";
        if (string.IsNullOrEmpty(id) || id == "default" || !list.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var key)
                || key.ValueKind != JsonValueKind.String || key.GetString() != id
                || !item.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String) continue;
            var text = value.GetString()!;
            foreach (var suffix in new[] { "For now, just say “Ready”.", "现在只需回复“准备好了”。" })
                if (text.TrimEnd().EndsWith(suffix, StringComparison.Ordinal))
                    return text.TrimEnd()[..^suffix.Length].TrimEnd();
            return text;
        }
        return null;
    }
}
