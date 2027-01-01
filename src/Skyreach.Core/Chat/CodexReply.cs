using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Voice;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Skyreach.Core.Chat;

/// <summary>Renders a Codex reply's Markdown for the overlay and for speech.</summary>
internal sealed class CodexReply(Action<string, bool>? voice)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        // Chinese has no spaces around words. Without this, "**标题：**文字" shows its asterisks.
        .UseCjkFriendlyEmphasis()
        .DisableHtml()
        .UsePipeTables(new() { UseGfmRules = true })
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    private string _markdown = "";
    private string _publishedMarkdown = "";
    private string _published = "";

    public ChatMessage Update(string markdown, bool streaming)
    {
        var reply = Format(new ChatMessage("assistant", markdown));
        if (voice == null) return reply;

        // A single newline can still be inside emphasis, a link, or a table before
        // its separator arrives. Only commit closed paragraphs or complete messages.
        _markdown = markdown.ReplaceLineEndings("\n");
        var end = streaming ? _markdown.LastIndexOf("\n\n", StringComparison.Ordinal) : _markdown.Length;
        if (end > 0) Publish(end, final: false);
        return reply;
    }

    public void Finish() => Publish(_markdown.Length, final: true);

    private void Publish(int end, bool final)
    {
        if (voice == null) return;
        var speech = _published;
        if (!_markdown.AsSpan(0, end).SequenceEqual(_publishedMarkdown))
        {
            _publishedMarkdown = _markdown[..end];
            speech = ForSpeech(_publishedMarkdown) ?? speech;
        }
        if (final || speech != _published) voice(speech, final);
        _published = speech;
    }

    internal static string? ForSpeech(string markdown)
    {
        try
        {
            var document = Parse(markdown);
            var links = document.Descendants<Inline>().Where(i => i is LinkInline or AutolinkInline).ToList();
            // A linked issue or release is often the subject of the sentence. Keep
            // its visible label only. Citations and bare addresses stay silent.
            foreach (var link in links)
            {
                if (link is LinkInline { FirstChild: LiteralInline label, Url: { } url } named
                    && named.LastChild == label && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    && SpeechText.HasSpokenLabel(label.Content.ToString()))
                    continue;
                link.Remove();
            }
            foreach (var block in document.Descendants<Block>().Where(b => b is Table or CodeBlock).ToList())
                block.Parent!.Remove(block);
            // Keep code boundaries until the speech normalizer can skip the contents.
            foreach (var code in document.Descendants<CodeInline>())
                if (code.Content.IndexOfAny(['#', '.', '%', '％', '-', ':', '/']) >= 0)
                    code.Content = $"`{code.Content}`";
            var text = PlainText(document);
            if (links.Count == 0) return text;
            if (!text.Any(char.IsLetterOrDigit)) return "";
            // Close gaps left by inline citations without losing paragraph boundaries.
            text = Regex.Replace(text, @"[ \t]+(?=[.,!?;:，。！？；：、\r\n])", "");
            return Regex.Replace(text, @"[ \t]{2,}", " ").Trim();
        }
        catch (Exception error)
        {
            Log.Warning($"Cannot prepare a Codex reply for speech ({error.GetType().Name}).");
            return null;
        }
    }

    public static ChatMessage Format(ChatMessage message) => Format(message, null);

    internal static ChatMessage Format(ChatMessage message, string? folder)
    {
        if (!message.IsReply || message.Html.Length > 0 || message.Text.Length == 0) return message;
        try
        {
            var document = Parse(message.Text, folder);
            var text = PlainText(document);
            if (text.Length == 0) return message;
            return message with { Text = text, Html = document.ToHtml(Pipeline) };
        }
        catch (Exception error)
        {
            Log.Warning($"Cannot format a Codex reply ({error.GetType().Name}).");
            return message;
        }
    }

    internal static string RenderDocument(string markdown, string folder) =>
        Parse(markdown, folder, localImages: true).ToHtml(Pipeline);

    private static MarkdownDocument Parse(string markdown, string? folder = null, bool localImages = false)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        // Only a document opened by the user embeds local pictures. Remote images
        // always need an explicit click, including in the document viewer.
        foreach (var link in document.Descendants<LinkInline>())
        {
            var address = LinkTarget.Resolve(link.Url, folder);
            if (localImages && link.IsImage && LinkTarget.LocalPath(address) is { } path && LinkTarget.IsImage(path))
            {
                link.Url = address;
                continue;
            }
            if (link.IsImage && link.FirstChild == null) link.AppendChild(new LiteralInline(link.Url ?? ""));
            link.IsImage = false;
            if (address == null) link.Url = "";
            else if (LinkTarget.LocalPath(address) != null) link.Url = address;
        }
        return document;
    }

    private static string PlainText(MarkdownDocument document)
    {
        using var writer = new StringWriter();
        var plain = new HtmlRenderer(writer)
        {
            EnableHtmlForBlock = false, EnableHtmlForInline = false, EnableHtmlEscape = false
        };
        Pipeline.Setup(plain);
        plain.Render(document);
        return writer.ToString().TrimEnd();
    }
}
