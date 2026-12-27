using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public class LinkTargetTests
{
    [Fact]
    public void TaskLinksUseTheirOwnProject()
    {
        var task = new AgentTaskContent("", "[从一张参考图制作完整的 Skyreach 桌宠](docs/pet-from-one-image.zh-CN.md)", true, true)
            { Folder = @"E:\projects\liveai-avalonia" };
        Assert.Contains("href=\"file:///E:/projects/liveai-avalonia/docs/pet-from-one-image.zh-CN.md\"", task.Formatted().Html);
        Assert.Null(LinkTarget.Resolve("docs/file.md", ""));
        Assert.Null(LinkTarget.Resolve("docs/file.md", @"\\server\share"));
        foreach (var link in new[] { "//server/share", "%5c%5cserver/share", "x%3astream", "javascript:alert(1)", "#heading" })
            Assert.Null(LinkTarget.Resolve(link, task.Folder));
    }

    private const string Sample = "E:\\tts\\output\\菲比-鸣潮-GSV-183316.wav";

    [Theory]
    [InlineData("[重播菲比样片 · 3.41 秒](file:///E:/tts/output/菲比-鸣潮-GSV-183316.wav)")]
    [InlineData("[重播菲比样片 · 3.41 秒](E:/tts/output/菲比-鸣潮-GSV-183316.wav)")]
    public void ALocalFileKeepsItsLink(string markdown)
    {
        var reply = CodexReply.Format(new ChatMessage("assistant", markdown));
        Assert.Equal("重播菲比样片 · 3.41 秒", reply.Text);
        var href = System.Net.WebUtility.HtmlDecode(reply.Html.Split("href=\"")[1].Split('"')[0]);
        Assert.Equal(Sample, LinkTarget.LocalPath(href));
        Assert.True(LinkTarget.IsViewable(Sample));
        // The voice still leaves links out.
        Assert.Equal("", CodexReply.ForSpeech(markdown));
    }

    [Theory]
    [InlineData("file://server/share/a.wav")]
    [InlineData("file:////server/share/a.wav")]
    [InlineData("\\\\server\\share\\a.wav")]
    [InlineData("file:///example.txt")]
    [InlineData("file:///E:/a.exe:b.wav")]
    [InlineData("file:///E:/a%22b.wav")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:display")]
    [InlineData("a.wav")]
    [InlineData("")]
    [InlineData(null)]
    public void NothingElseCanBeOpened(string? link)
    {
        Assert.Null(LinkTarget.Address(link));
        Assert.Null(LinkTarget.LocalPath(link));
    }

    [Theory]
    [InlineData("E:\\a.exe")]
    [InlineData("E:\\a.wav.lnk")]
    [InlineData("E:\\a.html")]
    [InlineData("E:\\a")]
    public void WhatCouldRunIsNotViewable(string path) => Assert.False(LinkTarget.IsViewable(path));

    [Fact]
    public void EarlyMessagesAndPhrasesAreToldOnceUntilTheAnswer()
    {
        List<(string, bool)> shown = [];
        List<string> interim = [];
        CodexPresentation output = null!;
        output = new(m => shown.Add((m.Text, output.IsPreview)), null, _ => { }, _ => { }, interim: m => interim.Add(m.Text));
        output.Preview("I look");
        output.Preview("I look it up.", complete: true);
        output.Receive(PresentationTests.Output("1", "speak", "Found the file."));
        output.Receive(PresentationTests.Output("1", "speak", "Found the file."));
        output.Receive(PresentationTests.Output("2", "speak", "Now I test it."));
        output.Receive(PresentationTests.Output("3", "display_message", "**All** is fixed."));
        output.Receive(PresentationTests.Output("4", "speak", "It is fixed."));
        output.Preview("Late.", complete: true);
        output.Finish();
        Assert.Equal(["I look it up.", "Found the file.", "Now I test it."], interim);
        Assert.Equal([("I look", true), ("I look it up.", true), ("All is fixed.", false)], shown);
    }

    [Fact]
    public void SpeechAloneIsTheAnswerAtTheEnd()
    {
        List<(string, bool)> shown = [];
        CodexPresentation output = null!;
        output = new(m => shown.Add((m.Text, output.IsPreview)), null, _ => { }, _ => { });
        output.Preview("I look.", complete: true);
        output.Receive(PresentationTests.Output("1", "speak", "It is noon."));
        output.Finish();
        Assert.Equal([("I look.", true), ("It is noon.", false)], shown);
    }
}
