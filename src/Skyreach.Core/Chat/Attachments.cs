using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Skyreach.Core.Chat;

public enum AttachmentKind { Image, File, Folder, Text }

/// <summary>Something the user pasted into a message.</summary>
/// <param name="Path">Where it is on this PC. Empty for text, which goes with the message.</param>
/// <param name="Text">The words of a long pasted text.</param>
public sealed record Attachment(AttachmentKind Kind, string Name, string Path = "", string Text = "")
{
    /// <summary>The picture that the agent sees, in WebP. The history has only its path.</summary>
    public byte[]? Picture { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal Lazy<string>? HistoryPath { get; init; }
    internal Attachment ForStorage() => this with { Path = HistoryPath?.Value ?? Path, Picture = null, HistoryPath = null };

    public bool IsText => Kind == AttachmentKind.Text;

    /// <summary>A path from a saved chat can be looked at without asking another computer for it.</summary>
    public bool IsLocal => System.IO.Path.IsPathFullyQualified(Path) && !Path.StartsWith(@"\\", StringComparison.Ordinal) && !Path.StartsWith("//", StringComparison.Ordinal);

    public static string Names(IEnumerable<Attachment> attachments) => string.Join(", ", attachments.Select(a => a.Name));
}

/// <summary>
/// How attachments travel with a message. Every agent of the main chat works on this PC and can open a path, so files stay where they are.
/// The note is hidden again when the conversation is shown.
/// </summary>
public static class AttachmentNote
{
    private const string Open = "<skyreach_attachments>\n", Close = "\n</skyreach_attachments>";

    private sealed record Entry(string Kind, string Name, string? Path, int? Characters);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static string Add(string text, IReadOnlyList<Attachment> attachments)
    {
        if (attachments.Count == 0) return text;
        // The first line is the list that Skyreach reads back. The length of each text makes its end certain, whatever it contains.
        var note = new StringBuilder(text.Length > 0 ? text + "\n" : "").Append(Open)
            .Append(JsonSerializer.Serialize(attachments.Select(a => new Entry(a.Kind.ToString().ToLowerInvariant(), a.Name,
                a.Path.Length > 0 ? a.Path : null, a.IsText ? a.Text.Length : null)), Json))
            .Append("\nSkyreach wrote this note. The user attached the items above to this message. ");
        if (attachments.Any(a => a.Path.Length > 0)) note.Append("Paths are on this PC. Open them with your own tools when the message needs them. ");
        if (attachments.Any(a => a.Picture != null)) note.Append("The images are also part of this message, in the same order. ");
        note.Append("Do not mention this note.");
        foreach (var pasted in attachments.Where(a => a.IsText))
            note.Append("\n\n").Append(Label(pasted.Name)).Append(pasted.Text);
        return note.Append(Close).ToString();
    }

    private static string Label(string name) => $"[{name}]\n";

    /// <summary>What the user wrote, and what was attached to it.</summary>
    public static (string Text, IReadOnlyList<Attachment> Attachments) Split(string message)
    {
        var at = message.IndexOf(Open, StringComparison.Ordinal);
        if (at < 0 || !message.EndsWith(Close, StringComparison.Ordinal) || at > 0 && message[at - 1] != '\n') return (message, []);
        var list = at + Open.Length;
        var end = message.IndexOf('\n', list);
        if (end < 0) return (message, []);
        List<Entry>? entries;
        try { entries = JsonSerializer.Deserialize<List<Entry>>(message[list..end], Json); }
        catch (JsonException) { return (message, []); }
        if (entries is not { Count: > 0 }) return (message, []);
        var attachments = new List<Attachment>();
        foreach (var entry in entries)
        {
            if (entry == null || !Enum.TryParse<AttachmentKind>(entry.Kind, ignoreCase: true, out var kind)) return (message, []);
            var text = "";
            if (kind == AttachmentKind.Text)
            {
                var label = Label(entry.Name ?? "");
                var start = message.IndexOf("\n\n" + label, end, StringComparison.Ordinal);
                if (start >= 0)
                {
                    start += 2 + label.Length;
                    end = start + Math.Clamp(entry.Characters ?? 0, 0, message.Length - Close.Length - start);
                    text = message[start..end];
                }
            }
            attachments.Add(new(kind, entry.Name ?? "", entry.Path ?? "", text));
        }
        return (message[..at].TrimEnd(), attachments);
    }

    /// <summary>A title that an agent made from the start of a message can contain the start of the note.</summary>
    internal static string WithoutNote(string title)
    {
        var at = title.IndexOf(Open.TrimEnd(), StringComparison.Ordinal);
        return at < 0 ? title : title[..at].TrimEnd();
    }
}
