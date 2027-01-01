using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

/// <summary>
/// What the user reads before deciding on a command, as plain text and for the overlay. A command, a folder or a reason comes from another
/// agent. It never goes through the Markdown parser, so nothing in it can become a link, a format or a sentence of Skyreach.
/// </summary>
internal sealed class CommandReviewText
{
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly StringBuilder _text = new(), _html = new();
    private bool _marked;

    public string Text => _text.ToString();
    public string Html => _html.ToString();

    /// <summary>Skyreach's own words, which may use Markdown.</summary>
    public CommandReviewText Say(string markdown)
    {
        Add(markdown);
        var html = CodexReply.Format(new ChatMessage("assistant", markdown)).Html;
        _html.Append(html.Length > 0 ? html : $"<p>{WebUtility.HtmlEncode(markdown)}</p>");
        return this;
    }

    /// <summary>Exactly this text, wrapped so that its end is never out of sight.</summary>
    public CommandReviewText Code(string label, string value)
    {
        if (value.Length == 0) return this;
        value = Visible(value);
        var fence = new string('`', Math.Max(3, LongestRun(value) + 1));
        Add($"{label}\n{fence}\n{value}\n{fence}");
        _html.Append($"<p><strong>{WebUtility.HtmlEncode(label)}</strong></p><pre data-skyreach-wrap=\"true\"><code>{WebUtility.HtmlEncode(value)}</code></pre>");
        return this;
    }

    public CommandReviewText Quote(string label, string value)
    {
        if (value.Length == 0) return this;
        var lines = Visible(value).Split('\n');
        Add(label + "\n" + string.Join('\n', lines.Select(l => "> " + l)));
        _html.Append($"<p><strong>{WebUtility.HtmlEncode(label)}</strong></p><blockquote>{string.Join("<br>", lines.Select(WebUtility.HtmlEncode))}</blockquote>");
        return this;
    }

    /// <summary>The details of a request from Codex. What has another form than expected is shown as it came.</summary>
    public CommandReviewText Request(JsonElement data)
    {
        Code(T("Command"), Value(data, "command"));
        Code(T("Working folder"), Value(data, "cwd"));
        Code(T("Environment"), Value(data, "environmentId"));
        Quote(T("Reason given by the agent"), Value(data, "reason"));
        // Only the names: nobody knows what their values hold.
        if (data.ValueKind == JsonValueKind.Object && LocalTestOperation.UnknownFields(data).Distinct().ToList() is { Count: > 0 } unknown)
            Code(T("This request also has details that Skyreach does not know"), string.Join('\n', unknown));
        return this;
    }

    /// <summary>To call after the last text of another agent.</summary>
    public CommandReviewText ExplainMarks() => _marked ? Say(T("Invisible or unusual characters are shown by their code, such as {0}.", "⟨U+200B⟩")) : this;

    private static string Value(JsonElement data, string name)
    {
        var value = data.Prop(name);
        return value.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "",
            JsonValueKind.String => value.GetString()!,
            _ => JsonSerializer.Serialize(value, Readable)
        };
    }

    private void Add(string part) => _text.Append(_text.Length > 0 ? "\n\n" : "").Append(part);

    // A character that cannot be seen could make a command look like another one.
    private string Visible(string value)
    {
        var all = new StringBuilder(value.Length);
        foreach (var rune in value.Replace("\r\n", "\n").EnumerateRunes())
        {
            var hidden = rune.Value is not (' ' or '\n' or '\t') && Rune.GetUnicodeCategory(rune) is (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse
                or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned);
            _marked |= hidden;
            all.Append(hidden ? $"⟨U+{rune.Value:X4}⟩" : rune.ToString());
        }
        return all.ToString();
    }

    private static int LongestRun(string value)
    {
        var (longest, run) = (0, 0);
        foreach (var c in value) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        return longest;
    }
}
