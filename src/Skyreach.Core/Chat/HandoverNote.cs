using System.Text;

namespace Skyreach.Core.Chat;

/// <summary>
/// What a new session gets to know about the conversation before it. It goes along once, with the first message, so it does not change what the agent has
/// in its cache. The history hides it again.
/// </summary>
public static class HandoverNote
{
    internal const string Tag = "skyreach_handover";
    private const string Open = $"<{Tag}>\n", Close = $"\n</{Tag}>";
    private const int Exchanges = 6, Limit = 8_000, MessageLimit = 2_000, Tasks = 6;

    private const string Intro = """
        Skyreach wrote this note. The conversation goes on in a new session, and you have not seen what came before. Here is its latest part. The user
        still sees all of it and expects you to know it. It is background, not a new request: do not do any of it again, and do not mention this note.
        If something older matters and is missing here, ask the user.
        """;

    /// <param name="messages">What the user sees, oldest first.</param>
    /// <returns>"" when there is nothing to tell.</returns>
    public static string Compose(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AgentTaskView> tasks)
    {
        var lines = new List<string>();
        var (questions, room) = (0, Limit);
        foreach (var message in messages.Where(m => !m.IsDivider).Reverse())
        {
            var text = Short(string.Join("\n", new[] { message.Text, Attached(message) }.Where(t => t.Length > 0)), Math.Min(MessageLimit, room));
            if (text.Length == 0) continue;
            lines.Add((message.IsUser ? "User: " : message.IsReport ? "Skyreach, about a task: " : "You: ") + text);
            room -= text.Length;
            if (!message.IsReply && ++questions == Exchanges || room < 100) break;
        }
        lines.Reverse();
        var work = tasks.OrderBy(t => t.Ended != null).Take(Tasks).Select(t => $"- {t.Title.ReplaceLineEndings(" ")} ({t.AppName}, id {t.Id}): {(t.Ended != null ? "ended, " : "")}{t.Stage}").ToList();
        if (lines.Count == 0 && work.Count == 0) return "";
        var note = new StringBuilder(Intro);
        if (lines.Count > 0) note.Append("\n\n").AppendJoin("\n\n", lines);
        if (work.Count > 0) note.Append("\n\nTasks in other chats that this conversation started or shows:\n").AppendJoin("\n", work);
        // Nothing in the conversation can end the note early.
        return note.ToString().Replace("</" + Tag, "</ " + Tag, StringComparison.OrdinalIgnoreCase);
    }

    private static string Attached(ChatMessage message) => message.Attachments.Count == 0 ? ""
        : "[attached: " + string.Join(", ", message.Attachments.Select(a => a.Path.Length > 0 ? a.Path : a.Name)) + "]";

    private static string Short(string text, int limit)
    {
        text = text.Trim();
        if (text.Length <= limit) return text;
        var end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + "…";
    }

    /// <summary>For an agent that only takes one text.</summary>
    internal static string Add(string text, string? note) => note is not { Length: > 0 } ? text : (text.Length > 0 ? text + "\n" : "") + Open + note + Close;

    internal static string Remove(string text)
    {
        var at = text.IndexOf(Open, StringComparison.Ordinal);
        return at < 0 || at > 0 && text[at - 1] != '\n' || !text.EndsWith(Close, StringComparison.Ordinal) ? text : text[..at].TrimEnd();
    }

    /// <summary>A title that an agent made from the start of a message can contain the start of the note.</summary>
    internal static string WithoutNote(string title)
    {
        var at = title.IndexOf($"<{Tag}>", StringComparison.Ordinal);
        return at < 0 ? title : title[..at].TrimEnd();
    }
}
