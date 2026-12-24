using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Skyreach.App.Controls;

internal static class ChatClipboard
{
    private readonly record struct Container(Control Owner, string Tag, int Row = -1);

    // Build both formats from the highlighted runs. Never put raw provider HTML on the clipboard.
    public static DataTransfer? Create(IEnumerable<SelectableTextBlock> blocks, bool plainOnly)
    {
        var text = new StringBuilder();
        var html = new StringBuilder();
        Container[] previous = [];
        var afterMarker = false;
        foreach (var block in blocks)
        {
            if (block.SelectionStart == block.SelectionEnd) continue;
            var path = Containers(block).ToArray();
            var shared = 0;
            while (shared < path.Length && shared < previous.Length && path[shared] == previous[shared]) shared++;
            Close(html, previous, shared);
            foreach (var container in path.Skip(shared))
            {
                html.Append('<').Append(container.Tag);
                if (container is { Tag: "li", Owner: Grid item } &&
                    item.Children[0] is TextBlock marker && int.TryParse(marker.Text?.TrimEnd('.'), out var number))
                    html.Append(" value=\"").Append(number).Append('"');
                html.Append('>');
            }

            if (text.Length > 0)
            {
                if (afterMarker) text.Append(' ');
                else if (shared > 0 && path[shared - 1].Tag == "tr") text.Append('\t');
                else if (shared > 0) text.AppendLine();
                else text.AppendLine().AppendLine();
            }
            text.Append(block.SelectedText?.Replace("\uFFFC", "").ReplaceLineEndings());
            afterMarker = block.Tag is "marker";
            if (!afterMarker)
            {
                var tag = block.Tag is "pre" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                    ? (string)block.Tag : path.Length > 0 ? "div" : "p";
                html.Append('<').Append(tag).Append('>');
                AppendRuns(html, block, tag == "pre");
                html.Append("</").Append(tag).Append('>');
            }
            previous = path;
        }
        if (text.Length == 0) return null;
        Close(html, previous, 0);
        var itemData = DataTransferItem.CreateText(text.ToString());
        if (!plainOnly) itemData.Set(DataFormat.CreateBytesPlatformFormat("HTML Format"), WindowsHtml(html.ToString()));
        var data = new DataTransfer();
        data.Add(itemData);
        return data;
    }

    private static IEnumerable<Container> Containers(SelectableTextBlock block)
    {
        foreach (var control in block.GetVisualAncestors().OfType<Control>().Reverse())
        {
            if (control.Tag is "td" or "th" && control.Parent is Grid table)
                yield return new Container(table, "tr", Grid.GetRow(control));
            if (control.Tag is "blockquote" or "ol" or "ul" or "li" or "table" or "td" or "th")
                yield return new Container(control, (string)control.Tag);
        }
    }

    private static void Close(StringBuilder html, Container[] path, int keep)
    {
        for (var i = path.Length - 1; i >= keep; i--)
            html.Append("</").Append(path[i].Tag).Append('>');
    }

    private static void AppendRuns(StringBuilder html, SelectableTextBlock block, bool pre)
    {
        if (block.Inlines is not { Count: > 0 } inlines)
        {
            html.Append(Encode(block.SelectedText ?? "", pre));
            return;
        }

        var start = Math.Min(block.SelectionStart, block.SelectionEnd);
        var end = Math.Max(block.SelectionStart, block.SelectionEnd);
        var offset = 0;
        foreach (var inline in inlines)
        {
            var length = ReplyView.InlineLength(inline);
            var from = Math.Max(0, start - offset);
            var to = Math.Min(length, end - offset);
            offset += length;
            if (from >= to) continue;
            if (inline is LineBreak) html.Append("<br>");
            if (inline is not Run { Text: { } value } run) continue;
            var part = Encode(value[from..to], pre);
            if (run.FontWeight >= FontWeight.SemiBold) part = $"<strong>{part}</strong>";
            if (run.FontStyle == FontStyle.Italic) part = $"<em>{part}</em>";
            if (run.TextDecorations == TextDecorations.Strikethrough) part = $"<s>{part}</s>";
            if (!pre && run.IsSet(TextElement.FontFamilyProperty) && run.FontFamily != ReplyView.ChineseFont) part = $"<code>{part}</code>";
            if (run is ReplyView.LinkRun link) part = $"<a href=\"{WebUtility.HtmlEncode(link.Url)}\">{part}</a>";
            html.Append(part);
        }
    }

    private static string Encode(string value, bool pre)
    {
        var encoded = WebUtility.HtmlEncode(value);
        return pre ? encoded : encoded.ReplaceLineEndings("<br>");
    }

    // CF_HTML positions are UTF-8 byte offsets from the start of the header.
    private static byte[] WindowsHtml(string fragment)
    {
        const string prefix = "<html><head><meta charset=\"utf-8\"></head><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        static string Header(int start, int end, int first, int last) => FormattableString.Invariant(
            $"Version:1.0\r\nStartHTML:{start:D10}\r\nEndHTML:{end:D10}\r\nStartFragment:{first:D10}\r\nEndFragment:{last:D10}\r\n");

        var start = Header(0, 0, 0, 0).Length;
        var first = start + prefix.Length;
        var last = first + Encoding.UTF8.GetByteCount(fragment);
        var header = Header(start, last + suffix.Length, first, last);
        return Encoding.UTF8.GetBytes(header + prefix + fragment + suffix + '\0');
    }
}
