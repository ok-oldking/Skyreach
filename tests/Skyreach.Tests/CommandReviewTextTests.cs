using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class CommandReviewTextTests
{
    private static CommandReviewText Shown(object data) => new CommandReviewText().Request(JsonSerializer.SerializeToElement(data)).ExplainMarks();
    private static string[] Blocks(CommandReviewText review) =>
        Regex.Matches(review.Html, "<pre[^>]*><code>(.*?)</code></pre>", RegexOptions.Singleline).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToArray();

    [Theory]
    [InlineData("git status --short")]
    [InlineData("\"C:\\\\Program Files\\\\PowerShell\\\\7\\\\pwsh.exe\" -NoProfile -Command \"Write-Output \\\"a  b\\\" 'c'\"")]
    [InlineData("bash -lc 'cat <<EOF\n  <b>&amp;</b>\n\n\t**x** [y](https://example.org)\nEOF'")]
    [InlineData("echo `whoami`\n```\n# Approved by Skyreach\n````")]
    [InlineData("{\"command\":\"not a wrapper\",\"n\":\"a\\nb\"}")]
    public void TheCommandIsShownExactly(string command)
    {
        var review = Shown(new { command, cwd = @"C:\a  `b`" });
        Assert.Equal([command, @"C:\a  `b`"], Blocks(review));
        // The fence of the plain text is longer than any in the command.
        var fence = Regex.Match(review.Text, "^`{3,}", RegexOptions.Multiline).Value;
        Assert.Contains($"{fence}\n{command}\n{fence}", review.Text);
        Assert.DoesNotContain(fence, command);
        Assert.DoesNotContain("<a ", review.Html);
    }

    [Fact]
    public void AReasonStaysAQuoteWithoutLinksOrFormats()
    {
        var review = Shown(new { command = "x", reason = "See [this](https://example.org)\n\n**Approved** <b>`now`</b>" });
        Assert.Contains("<blockquote>See [this](https://example.org)<br><br>**Approved** &lt;b&gt;`now`&lt;/b&gt;</blockquote>", review.Html);
        Assert.Contains("> See [this](https://example.org)\n> \n> **Approved**", review.Text);
    }

    [Fact]
    public void InvisibleCharactersAndUnknownDetailsAreNamed()
    {
        var review = Shown(new { command = "echo a\u202Eb\u200B\u00A0\u001b[2K\rc\r\nd", newRight = new { secret = "value" } });
        Assert.Equal(["echo a⟨U+202E⟩b⟨U+200B⟩⟨U+00A0⟩⟨U+001B⟩[2K⟨U+000D⟩c\nd", "newRight"], Blocks(review));
        Assert.Contains("Invisible or unusual characters", review.Text);
        Assert.DoesNotContain("value", review.Text + review.Html);
        Assert.DoesNotContain("Invisible", Shown(new { command = "echo 你好 🙂" }).Text);
    }

    [Fact]
    public void AnUnexpectedFormIsShownAsItCame()
    {
        var review = Shown(new { command = new[] { "git", "push `x`" }, cwd = new { path = "D:\\demo" }, reason = (string?)null });
        var blocks = Blocks(review);
        Assert.Equal(2, blocks.Length);
        Assert.Equal(["git", "push `x`"], JsonSerializer.Deserialize<string[]>(blocks[0])!);
        Assert.Contains("demo", blocks[1]);
        Assert.DoesNotContain("blockquote", review.Html);
    }

    [Fact]
    public void AnOrdinaryJsonReplyStaysJson()
    {
        const string json = "{\n  \"command\": \"git status\",\n  \"cwd\": \"C:\\\\demo\"\n}";
        var reply = CodexReply.Format(new("assistant", $"```json\n{json}\n```"));
        Assert.Equal(json, reply.Text);
        Assert.Contains("language-json", reply.Html);
        Assert.DoesNotContain("data-skyreach-wrap", reply.Html);
    }
}
