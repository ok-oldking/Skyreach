using Skyreach.Core.Chat;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public sealed class CodexReplyTests
{
    [Fact]
    public void SpeaksLinkedReleasesAndPullsWhileProtectingInlineAndFencedCode()
    {
        const string markdown = """
            - **Update** [OK-Script 3.0.39](https://github.com/demo/demo/releases/tag/v3.0.39) for [#2008](https://github.com/demo/demo/pull/2008).
            - Keep `#1996 v3.0.39 12%` literal.

            ```
            #123 4.0.0 100%
            ```
            """;
        var speech = Assert.IsType<string>(CodexReply.ForSpeech(markdown));
        Assert.DoesNotContain("https", speech);
        Assert.DoesNotContain("#123", speech);
        Assert.Equal("Update OK Script three point zero point thirty-nine for number 2008. Keep #1996 v3.0.39 12% literal.",
            string.Join(" ", SpeechText.CompletedSentences(speech, final: true).Sentences.Select(s => SpeechText.PrepareForTts(s, "en"))));
    }

    [Fact]
    public void TrailingGuideLinkIsClickableAndOmittedFromLocalSpeech()
    {
        const string answer = "奖励是法伤披风，对战士用处不大。";
        const string markdown = answer + "\n\n[任务攻略及玩家实测](https://example.org/guide)";
        var speech = new List<string>();
        var reply = new CodexReply((text, _) => speech.Add(text));
        for (int i = 1; i <= markdown.Length; i++) reply.Update(markdown[..i], streaming: true);
        var display = reply.Update(markdown, streaming: false);
        reply.Finish();
        Assert.Contains("任务攻略及玩家实测", display.Text);
        Assert.Contains("<a href=\"https://example.org/guide\">任务攻略及玩家实测</a>", display.Html);
        Assert.NotEmpty(speech);
        Assert.All(speech, text => Assert.Equal(answer, text));
    }

    [Theory]
    [InlineData("Go [**guide**](https://example.org/a_(b)) north.", "Go north.")]
    [InlineData("Go north [source](https://example.org).", "Go north.")]
    [InlineData("向北走[攻略](https://example.org)，然后右转。", "向北走，然后右转。")]
    [InlineData("Ready. <https://example.org/path> Next.", "Ready. Next.")]
    [InlineData("Ready. https://example.org/path Next.", "Ready. Next.")]
    [InlineData("Ready. [guide][ref]\n\n[ref]: https://example.org", "Ready.")]
    [InlineData("![Map](https://example.org/map.png)", "")]
    public void StripsLinksAndKeepsSurroundingProse(string markdown, string expected) =>
        Assert.Equal(expected, CodexReply.ForSpeech(markdown));

    [Fact]
    public void SkipsQuotedTablesButKeepsPipesInProse()
    {
        var speech = new List<string>();
        var reply = new CodexReply((text, _) => speech.Add(text));
        var display = reply.Update("""
            Use a | b.

            > | Key | Value |
            > | --- | --- |
            > | Hidden | 42 |

            Finished.
            """, streaming: false);
        reply.Finish();
        Assert.Contains("<table>", display.Html);
        Assert.Contains("Hidden", display.Text);
        Assert.NotEmpty(speech);
        Assert.All(speech, text =>
        {
            Assert.Contains("Use a | b.", text);
            Assert.DoesNotContain("Hidden", text);
            Assert.EndsWith("Finished.", text);
        });
    }

    [Fact]
    public void RendersBlocksAndUnfinishedFences()
    {
        var reply = CodexReply.Format(new ChatMessage("assistant", """
            > **Tip** — 你好

            1. [Docs](https://example.org/docs)
            2. *Next*

            | Key | Value |
            | --- | --- |
            | Count | 2 |

            ```cs
            if (n < 3)
                n++;
            """));
        Assert.Contains("<blockquote>", reply.Html);
        Assert.Contains("<ol>", reply.Html);
        Assert.Contains("<a href=\"https://example.org/docs\">Docs</a>", reply.Html);
        Assert.Contains("<table>", reply.Html);
        Assert.Contains("<td>Count</td>", reply.Html);
        Assert.Contains("<pre><code class=\"language-cs\">if (n &lt; 3)\n    n++;", reply.Html);
        Assert.Contains("</code></pre>", reply.Html);
        Assert.Contains("Tip — 你好", reply.Text);
        Assert.Contains("if (n < 3)\n    n++;", reply.Text);
        Assert.DoesNotContain("https://", reply.Text);
    }

    [Fact]
    public void ChineseEmphasisNeedsNoSpaces()
    {
        var reply = CodexReply.Format(new ChatMessage("assistant", "- **运行时：**显示进度。\n- 点击**“任务”**按钮，见2*3*4"));
        Assert.Contains("<strong>运行时：</strong>显示进度。", reply.Html);
        Assert.Contains("点击<strong>“任务”</strong>按钮", reply.Html);
        Assert.DoesNotContain("**", reply.Text);
    }

    [Fact]
    public void EscapesRawHtmlAndNeverEmbedsMarkdownImages()
    {
        var reply = CodexReply.Format(new ChatMessage("assistant", """
            <img src="https://example.org/raw"> <script>hello</script>

            ![Photo](https://example.org/image) [local](file:///example.txt)
            """));
        Assert.Contains("&lt;img", reply.Html);
        Assert.DoesNotContain("<img", reply.Html);
        Assert.DoesNotContain("<script>", reply.Html);
        Assert.DoesNotContain("file:", reply.Html);
        Assert.Contains("<a href=\"https://example.org/image\">Photo</a>", reply.Html);
        Assert.Contains("local", reply.Text);
    }
}
