namespace LiveAI.Core.Chat;

[Flags]
public enum Capability
{
    None = 0,
    ImageUpload = 1,
}

public sealed record ThinkingOption(string Id, string Label, string Description = "");

public sealed record ModelOption(
    string Id, string Label, string Description = "", string Badge = "",
    IReadOnlyList<ThinkingOption>? ThinkingLevels = null)
{
    public IReadOnlyList<ThinkingOption> Levels => ThinkingLevels ?? [];
}

public sealed record ModelPickerState(
    IReadOnlyList<ModelOption> Models,
    string SelectedModelId = "",
    string SelectedThinkingId = "",
    string SelectedThinkingLabel = "",
    string ThinkingHeader = "Thinking")
{
    public static ModelPickerState Empty { get; } = new([]);
    public ModelOption? Selected => Models.FirstOrDefault(m => m.Id == SelectedModelId);
}

/// <summary>One message in this session, with any screenshots as data URLs.</summary>
public sealed record ChatMessage(string Role, string Text, string Html = "", IReadOnlyList<string>? Pictures = null)
{
    public bool IsUser => Role == "user";

    [System.Text.Json.Serialization.JsonIgnore]
    public Voice.VoiceCaption? PendingCaption { get; init; }
}

public sealed record ReplyLink(string Label, string Url);

/// <summary>Project identities are scoped to a provider. Labels can be shared by multiple projects.</summary>
public sealed record ChatProject(string Id, string Name, string Source)
{
    public const string ManagedName = "LiveAI (Auto-managed)";
}

/// <summary>A fresh session identifier prevents queued work reaching a different conversation.</summary>
public sealed record ChatSession(string Id, string ProviderId, IReadOnlyList<ChatMessage>? History = null, string? Label = null,
    string? Title = null, ChatProject? Project = null, bool IsManaged = false);

/// <summary>The target identifies a saved agent conversation.</summary>
public sealed record RecentChat(string Title, string Target,
    bool IsCurrent, string? Project = null, ChatProject? Scope = null)
{
    public string DisplayTitle => string.IsNullOrEmpty(Project) ? Title : $"{Title} · {Project}";
}
