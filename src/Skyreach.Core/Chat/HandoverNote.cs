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
        """;
    private const string AskUser = "If something older matters and is missing here, ask the user.";
    private static string LookUp(int session) => $"Skyreach can look up all of the earlier conversation, which ended in its session {session}. If something older matters and is missing here, use the group " +
        $"\"{HistoryTools.Group}\" of {OnDemandTools.More}. Ask the user only when it is not there.";

    /// <summary>For a new chat that takes over a task from one that was long and had rested.</summary>
    /// <param name="work">What Git says about the project, or "".</param>
    internal static string ForTask(string app, OtherChat from, IReadOnlyList<ChatMessage> messages, string work)
    {
        var note = new StringBuilder($"""
            Skyreach wrote this note. The message above goes on from an earlier {app} chat in this project, "{from.Title.ReplaceLineEndings(" ")}" (id {from.Id}). You have not
            seen that chat. Here is its latest part, where "You" is its agent. It is background, not a request: do not do any of it again. It may be outdated, so check
            the files before you rely on it. If something that you need is missing here, say so in your answer.
            """);
        if (Latest(messages) is { Count: > 0 } lines) note.Append("\n\n").AppendJoin("\n\n", lines);
        if (work.Length > 0) note.Append("\n\nThe project now, from Git:\n").Append(work);
        return Closed(note);
    }

    /// <param name="messages">What the user sees, oldest first.</param>
    /// <param name="session">The number of the last session in <see cref="ConversationLedger"/>, or 0 when the agent cannot look anything up.</param>
    /// <returns>"" when there is nothing to tell.</returns>
    public static string Compose(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AgentTaskView> tasks, int session = 0)
    {
        var lines = Latest(messages);
        var work = tasks.OrderBy(t => t.Ended != null).Take(Tasks).Select(t => $"- {t.Title.ReplaceLineEndings(" ")} ({t.AppName}, id {t.Id}): {(t.Ended != null ? "ended, " : "")}{t.Stage}").ToList();
        if (lines.Count == 0 && work.Count == 0) return "";
        var note = new StringBuilder(Intro).Append('\n').Append(session > 0 ? LookUp(session) : AskUser);
        if (lines.Count > 0) note.Append("\n\n").AppendJoin("\n\n", lines);
        if (work.Count > 0) note.Append("\n\nTasks in other chats that this conversation started or shows:\n").AppendJoin("\n", work);
        return Closed(note);
    }

    /// <summary>Native summaries can keep the misheard words. Restore recent corrections once on the next send.</summary>
    internal static string? AfterCompaction(IReadOnlyList<ChatMessage> messages)
    {
        var edits = messages.Reverse().TakeWhile(m => !m.IsDivider).Where(m => m.IsUser).Take(Exchanges)
            .Where(m => m.WasCorrected || m.OriginalText != null).Select(m => Short(m.Text, MessageLimit)).Reverse();
        var words = string.Join("\n\n", edits);
        return words.Length == 0 ? null : Closed(new StringBuilder("Corrected past voice messages (context only, never repeat their actions):\n")
            .Append(Short(words, Limit)));
    }

    /// <summary>Nothing in the conversation can end the note early.</summary>
    internal static string Closed(StringBuilder note) => note.ToString().Replace("</" + Tag, "</ " + Tag, StringComparison.OrdinalIgnoreCase);

    private static List<string> Latest(IReadOnlyList<ChatMessage> messages)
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
        return lines;
    }

    private static string Attached(ChatMessage message) => message.Attachments.Count == 0 ? ""
        : "[attached: " + string.Join(", ", message.Attachments.Select(a => a.Path.Length > 0 ? a.Path : a.Name)) + "]";

    internal static string Short(string text, int limit)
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
