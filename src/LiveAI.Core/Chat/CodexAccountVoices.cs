using System.Text.Json;
using LiveAI.Core.Localization;

namespace LiveAI.Core.Chat;

public sealed record CodexSpeaker(string Id, string Name, string Accent, Uri? Preview)
{
    public override string ToString()
    {
        // Flatten "English (United States)" inside the speaker's parentheses.
        var language = Localizer.T(Accent).Replace(" (", ", ").TrimEnd(')');
        return language.Length == 0 ? Name : $"{Name} ({language})";
    }
}

public sealed record CodexVoiceList(string Selected, IReadOnlyList<CodexSpeaker> Speakers)
{
    public IReadOnlyList<CodexSpeaker> InDisplayOrder(string language)
    {
        // Match the original account metadata before translating labels. Stable
        // sorting preserves Codex's ordering within each group.
        var accent = language == "zh" ? "Mandarin Chinese" : "English";
        return Speakers.OrderByDescending(v => v.Id == Selected)
            .ThenByDescending(v => v.Accent.StartsWith(accent, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}

/// <summary>Account-wide voices shared by ChatGPT Voice and Desktop Read Aloud.</summary>
public sealed class CodexAccountVoices(Func<string?> findCodex)
{
    // Use a short-lived connection independent of the chat queue. A long-running
    // turn must not block settings, and voice selection needs no thread or MCP tools.
    public Task<CodexVoiceList> LoadAsync(string language, string? select, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await using var server = await CodexAppServer.StartAsync(timeout.Token, findCodex());
            return await ReadAsync(server, language, select, timeout.Token);
        }, cancel);

    internal static async Task<CodexVoiceList> ReadAsync(ICodexAppServer server, string language,
        string? select, CancellationToken cancel)
    {
        if (select != null)
            await server.CallAsync("account/voiceSettings/write", new { voice = select }, cancel);
        var result = await server.CallAsync("account/voiceSettings/read",
            new { spokenLanguage = language == "zh" ? "zh-CN" : "en-US" }, cancel);
        var speakers = result.Items("voices")
            .Select(v => new CodexSpeaker(v.Str("voice"), v.Str("name"), v.Str("accent"), Preview(v)))
            .Where(v => v.Id.Length > 0 && v.Name.Length > 0)
            .DistinctBy(v => v.Id).ToArray();
        if (speakers.Length == 0) throw new InvalidDataException("No Codex speakers available.");
        return new(result.Str("selected"), speakers);
    }

    private static Uri? Preview(JsonElement voice) =>
        Uri.TryCreate(voice.Str("previewUrl"), UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
        && url.Host == "persistent.oaistatic.com" && url.AbsolutePath.StartsWith("/voice/previews/", StringComparison.Ordinal)
            ? url : null;
}
