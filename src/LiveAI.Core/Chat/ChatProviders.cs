namespace LiveAI.Core.Chat;

public static class ChatProviders
{
    public const string DefaultId = "chatgpt";

    /// <summary>Create one instance of each site; instances keep small per-site caches.</summary>
    public static IReadOnlyDictionary<string, IChatProvider> CreateAll() =>
        new Dictionary<string, IChatProvider>
        {
            [DefaultId] = new ChatGptProvider(),
        };

    public static string? IdForUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return null;
        return uri.Host switch
        {
            "chatgpt.com" or "www.chatgpt.com" => "chatgpt",
            _ => null,
        };
    }

    public static bool IsSupported(string url) => IdForUrl(url) is not null;

    public static bool IsProjectUrl(string url) =>
        IdForUrl(url) == "chatgpt" && new Uri(url) is { IsDefaultPort: true, UserInfo: "" } uri &&
        System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, @"^/g/g-p-[a-zA-Z0-9_-]+/project/?$");

    /// <summary>Identify direct and ChatGPT project conversations independently of account routing.</summary>
    public static string? ConversationKey(string providerId, string url)
    {
        if (providerId != DefaultId || IdForUrl(url) != providerId) return null;
        var uri = new Uri(url);
        if (!uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        const string pattern = @"^/(?:g/g-p-[a-zA-Z0-9_-]+/)?c/([a-zA-Z0-9_-]+)/?$";
        var match = System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath, pattern);
        return match.Success ? providerId + "/" + match.Groups[1].Value : null;
    }
}
