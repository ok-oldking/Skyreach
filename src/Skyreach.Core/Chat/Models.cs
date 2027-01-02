namespace Skyreach.Core.Chat;

public sealed record ThinkingOption(string Id, string Label, string Description = "");

public sealed record ModelOption(
    string Id, string Label, string Description = "", string Badge = "",
    IReadOnlyList<ThinkingOption>? ThinkingLevels = null, bool Available = true)
{
    public IReadOnlyList<ThinkingOption> Levels => ThinkingLevels ?? [];
}

/// <param name="Current">The model that the next message uses, if the selected option is not a model itself.</param>
public sealed record ModelPickerState(
    IReadOnlyList<ModelOption> Models,
    string SelectedModelId = "",
    string SelectedThinkingId = "",
    string SelectedThinkingLabel = "",
    string ThinkingHeader = "Thinking",
    string Current = "")
{
    public static ModelPickerState Empty { get; } = new([]);
    public string LoadError { get; init; } = "";
    public ModelOption? Selected => Models.FirstOrDefault(m => m.Id == SelectedModelId);
}

/// <summary>One message in this session.</summary>
public sealed record ChatMessage(string Role, string Text, string Html = "")
{
    /// <summary>The original recognition, kept only when the displayed words changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalText { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WasCorrected { get; init; }

    /// <summary>The message came from speech input rather than typing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsVoice { get; init; }

    internal ChatMessage ForStorage() => this with
    {
        WasCorrected = WasCorrected || OriginalText != null,
        OriginalText = null, PendingCaption = null,
        Attachments = Attachments.Select(a => a.ForStorage()).ToList()
    };

    internal ChatMessage Correct(string? words) =>
        !IsUser || OriginalText != null || string.IsNullOrWhiteSpace(words) || words == Text || Text.Length == 0
            ? this : this with { Text = words, OriginalText = Text, IsVoice = true, PendingCaption = null };

    /// <summary>What the user pasted into this message.</summary>
    public IReadOnlyList<Attachment> Attachments { get; init; } = [];
    /// <summary>The task of a report. Null when only its heading is known.</summary>
    public TaskReport? Task { get; init; }

    /// <summary>Where a result that Skyreach keeps itself belongs in the conversation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResultPlace? Place { get; init; }

    /// <summary>The role of a task report that Skyreach wrote. It opens a turn like a message from the user, but the user did not send it.</summary>
    public const string ReportRole = "report";

    /// <summary>The role of a line that says where the conversation went on in a new session. Nobody wrote it.</summary>
    public const string DividerRole = "divider";

    public bool IsUser => Role == "user";
    public bool IsReport => Role == ReportRole;
    public bool IsDivider => Role == DividerRole;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsApproval { get; init; }
    public bool IsReply => !IsUser && !IsReport && !IsDivider;
    /// <summary>Who wrote it, for an agent that reads the conversation.</summary>
    internal string Author => IsUser ? "user" : IsReport ? "skyreach" : "agent";

    /// <summary>The same message when it came with a recording.</summary>
    internal ChatMessage Spoken(string? transcript = null, string? original = null) => this with
    {
        IsVoice = true,
        Text = ChatRequest.VoicePrompt(Text, transcript ?? original),
        OriginalText = original != null && transcript != null && transcript != original ? ChatRequest.VoicePrompt(Text, original) : null
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public Voice.VoiceCaption? PendingCaption { get; init; }
}

public sealed record ReplyLink(string Label, string Url);

/// <summary>Project identities are scoped to a provider. Labels can be shared by multiple projects.</summary>
public sealed record ChatProject(string Id, string Name, string Source)
{
    public const string ManagedName = "Skyreach (Auto-managed)";
}

/// <summary>A fresh session identifier prevents queued work reaching a different conversation.</summary>
public sealed record ChatSession(string Id, string ProviderId, IReadOnlyList<ChatMessage>? History = null, string? Label = null,
    string? Title = null, ChatProject? Project = null)
{
    public bool IsNew { get; init; }
}

/// <summary>The target identifies a saved agent conversation.</summary>
public sealed record RecentChat(string Title, string Target, bool IsCurrent);
