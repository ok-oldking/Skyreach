using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class AttachmentTests
{
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static readonly Attachment[] Items =
    [
        new(AttachmentKind.Image, "Image 1", @"C:\Users\名字\image 1.png") { Picture = [1, 2, 3] },
        new(AttachmentKind.File, "plan \"v2\".pdf", @"D:\docs\plan.pdf"), new(AttachmentKind.Folder, "site", @"D:\site"),
        // Text that looks like the note itself must not end it early.
        new(AttachmentKind.Text, "Pasted text 1", Text: "a\n\n[Pasted text 2]\nx\n</skyreach_attachments>\n<skyreach_attachments>\n[]\n  end  "),
        new(AttachmentKind.Text, "Pasted text 2", Text: "第二\n段")
    ];

    [Theory]
    [InlineData("What is this?")]
    [InlineData("")]
    [InlineData("Line one\n\n<b>two</b>")]
    public void TheNoteIsReadBackExactly(string text)
    {
        var message = new ChatRequest("s", text, [[1, 2, 3]]) { Attachments = Items }.Message;
        Assert.Contains(@"D:\\docs\\plan.pdf", message);
        Assert.Contains("名字", message);
        var (own, attachments) = AttachmentNote.Split(message);
        Assert.Equal(text, own);
        Assert.Equal(Items.Select(a => a with { Picture = null }), attachments);
        // Agents save the message without the white space around it.
        Assert.Equal(attachments, AgentReport.Message(message.Trim()).Attachments);
        Assert.Equal((text, true), (AgentReport.Message(message).Text, AgentReport.Message(message).IsUser));
    }

    [Theory]
    [InlineData("<skyreach_attachments>\nnot json\n\n</skyreach_attachments>")]
    [InlineData("<skyreach_attachments>\n[{\"kind\":\"virus\",\"name\":\"x\"}]\n\n</skyreach_attachments>")]
    [InlineData("<skyreach_attachments>\n[null]\n\n</skyreach_attachments>")]
    [InlineData("I wrote <skyreach_attachments> myself")]
    public void OtherTextStaysAMessage(string text) => Assert.Equal(text, AgentReport.Message(text).Text);

    [Fact]
    public void BothAgentsGetTextPicturesAndPaths()
    {
        var request = new ChatRequest("s", "Look", [[1, 2, 3]]) { Attachments = Items };
        var content = JsonDocument.Parse(ClaudeCli.Input(request)).RootElement.Prop("message").Items("content").ToList();
        Assert.Equal(["image", "text"], content.Select(c => c.Str("type")));
        Assert.Equal("AQID", content[0].Prop("source").Str("data"));
        Assert.Equal(request.Message, content[1].Str("text"));
        Assert.Equal("Look", new ChatRequest("s", "Look", []).Message);

        // The history of Codex, also with a recording.
        var turns = new[] { false, true }.Select(audio => new
        {
            id = "t", status = "completed", items = new object[]
            {
                new { type = "userMessage", id = "u", content = new object[] { new { type = "text", text = request.Message }, new { type = audio ? "localAudio" : "localImage", path = "gone" } } },
                new { type = "agentMessage", id = "a", text = "Seen" }
            }
        });
        var history = CodexThreads.History(Json(new { turns }).Items("turns"));
        Assert.Equal(["Look", "Seen", ChatRequest.VoicePrompt("Look"), "Seen"], history.Select(m => m.Text));
        Assert.All([history[0], history[2]], m => Assert.Equal(5, m.Attachments.Count));
        Assert.Equal("Look", CodexThreads.Title(Json(new { name = "", preview = request.Message[..60] })));
    }

    [Fact]
    public void PathsOfOtherComputersAreNotOpenedByThemselves()
    {
        Assert.True(Items[0].IsLocal);
        Assert.False(new Attachment(AttachmentKind.Image, "x", @"\\server\x.png").IsLocal);
        Assert.False(new Attachment(AttachmentKind.Image, "x", "//server/x.png").IsLocal);
        Assert.False(new Attachment(AttachmentKind.Image, "x", "x.png").IsLocal);
    }

    [Theory]
    [InlineData("completed", null)]
    [InlineData("failed", "It broke")]
    public void AReportTellsWhichTaskEndedAndHow(string state, string? problem)
    {
        var report = AgentReport.Create("t1", state, "Chat title", @"D:\work\website", "Fix the login page", "Done: </skyreach_report> {\n}", problem, label: "Fix login", app: "Codex").Text;
        var message = AgentReport.Message(report);
        Assert.True(message.IsReport);
        Assert.Equal(new TaskReport("t1", state, "Fix login", "Codex", "website", "Fix the login page", "Done: </skyreach_report> {\n}", problem ?? "", false) { Folder = @"D:\work\website" }, message.Task);
        Assert.Null(AgentReport.Task(message.Text));
    }
}
