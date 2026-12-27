using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>Links to files, what the agent says before its answer, cards that were not sent yet, and commands to copy.</summary>
public partial class CompanionOverlayTests
{
#pragma warning disable CS0067
    private sealed class TalkingChat : PlainChat, IInterimReplyChat, ISteeringChat
    {
        public bool ShowsEarlyMessage { get; private set; }
        public event Action<ChatMessage>? InterimReply;
        public event Action? AnswerRestarted;
        public Task<bool> SteerAsync(ChatRequest request) => Task.FromResult(true);
        public void Speak(string text) => InterimReply?.Invoke(new("assistant", text));
        public void Early(string text, bool complete = true)
        {
            ShowsEarlyMessage = true;
            Answer(text);
            if (complete) Speak(text);
        }
        public void Final(string text)
        {
            ShowsEarlyMessage = false;
            Answer(text);
        }
    }
#pragma warning restore CS0067

    private Task InConversation(TalkingChat chat, Func<AppHost, OverlayViewModel, OverlayWindow, FakeDesktop, Task> test)
    {
        var desktop = (FakeDesktop)DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run(async (host, vm, _) =>
        {
            AddTheme();
            var window = new OverlayWindow(host, vm) { KeepPosition = true, RequestedThemeVariant = ThemeVariant.Dark };
            try
            {
                window.Show();
                vm.IsExpanded = true;
                await Drawn();
                await test(host, vm, window, desktop);
            }
            finally { window.Close(); }
        }, p => { desktop.Real = p.Desktop; return p with { Desktop = (IDesktopIntegration)(object)desktop }; }, Fake(chat));
    }

    /// <summary>What the conversation shows, from top to bottom.</summary>
    private static string[] Shown(OverlayWindow window) => window.FindControl<ChatTranscript>("Transcript")!.GetVisualDescendants()
        .OfType<SelectableTextBlock>().Where(b => b.IsEffectivelyVisible).Select(b => b.Text ?? b.Inlines?.Text ?? "").Where(t => t.Length > 0).ToArray();

    /// <summary>Set SKYREACH_LOOK to a folder to look at the pictures.</summary>
    private static void Picture(OverlayWindow window, string name)
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        window.CaptureRenderedFrame()!.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static void Click(Window window, Visual target, Point at)
    {
        var point = target.TranslatePoint(at, window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static async Task LinkAction(Window window, Control target, string expected, int action = 1, bool web = false)
    {
        var point = target.TranslatePoint(new Point(10, 10), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        await Drawn();
        var menu = target.ContextMenu;
        Assert.NotNull(menu);
        Assert.True(menu.IsOpen);
        var items = menu.Items.Cast<MenuItem>().ToArray();
        string[] labels = web ? ["Open", "Copy URL"] : ["Open", "Copy path", "Open containing folder"];
        Assert.Equal(labels, items.Select(i => i.Header));
        items[action].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        await Drawn();
        if (action == 1) Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
    }

    [Fact]
    public Task LinkMenuFollowsTheCurrentChatPicture() => InConversation(new TalkingChat(), async (_, vm, window, desktop) =>
    {
        var folder = Directory.CreateTempSubdirectory("附件 ");
        try
        {
            var files = new[] { "一.png", "二.png" }.Select(name => Path.Combine(folder.FullName, name)).ToArray();
            foreach (var file in files) File.WriteAllBytes(file, Png(80, 60));
            vm.PromptAttachments = files.Select(file => new Attachment(AttachmentKind.Image, Path.GetFileName(file), file)).ToArray();
            vm.Prompt = "Pictures";
            await Drawn();
            var first = window.GetVisualDescendants().OfType<AttachmentChip>().First(c => c.IsEffectivelyVisible && c.ShowsPicture);
            await LinkAction(window, first, files[0]);
            Click(window, first, new Point(15, 15));
            await Drawn();
            var gallery = Assert.Single(window.OwnedWindows.OfType<ImageViewerWindow>());
            var picture = gallery.GetVisualDescendants().OfType<Image>().Single();
            await LinkAction(gallery, picture, files[0]);
            gallery.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await Drawn();
            await LinkAction(gallery, picture, files[1]);
            await LinkAction(gallery, picture, files[1], 2);
            Assert.Equal(["in folder: " + files[1]], desktop.Opened);
            gallery.Close();
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task LinkMenuDistinguishesWebAndLocalDestinations() => InConversation(new TalkingChat(), async (_, vm, window, desktop) =>
    {
        var folder = Directory.CreateTempSubdirectory("链接 ");
        try
        {
            var path = Path.Combine(folder.FullName, "测试 1.exe");
            File.WriteAllBytes(path, []);
            const string url = "https://example.org/a?x=1&y=2";
            var reply = CodexReplyFormat($"[本地文件]({new Uri(path).AbsoluteUri})\n\n[Web link]({url})");
            (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = ("Question", reply.Text, reply.Html);
            await Drawn();
            var blocks = window.FindControl<ReplyView>("Reply")!.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
            await LinkAction(window, blocks[0], path);
            await LinkAction(window, blocks[1], url, web: true);
            Assert.Empty(desktop.Opened);
            await LinkAction(window, blocks[0], path, 0);
            await LinkAction(window, blocks[1], url, 0, web: true);
            Assert.Equal(["in folder: " + path, url], desktop.Opened);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task MarkdownViewerOpensThePetGuideFromATaskReport() => InConversation(new TalkingChat(), async (_, vm, window, desktop) =>
    {
        var root = Path.GetFullPath("../../../../..", AppContext.BaseDirectory);
        const string title = "从一张参考图制作完整的 Skyreach 桌宠";
        var report = AgentReport.Create("cb1c043e", "completed", "Guide", root, "", $"[{title}](docs/pet-from-one-image.zh-CN.md)", null);
        MarkdownViewerWindow? viewer = null;
        using var opened = Window.WindowOpenedEvent.AddClassHandler<MarkdownViewerWindow>((v, _) => viewer = v);
        try
        {
            vm.ShowReportCommand.Execute(AgentReport.Task(report.Text)!);
            await Drawn();
            var block = window.FindControl<ReplyView>("TaskText")!.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
            await LinkAction(window, block, Path.Combine(root, "docs", "pet-from-one-image.zh-CN.md"));
            Click(window, block, new Point(15, 10));
            await Drawn();
            Assert.NotNull(viewer);
            Assert.Equal("pet-from-one-image.zh-CN.md", viewer.Title);
            Assert.Contains(viewer.GetVisualDescendants().OfType<SelectableTextBlock>(), b => b.Inlines?.Text == title);
            Assert.Empty(desktop.Opened);
        }
        finally { viewer?.Close(); }
    });

    [Fact]
    public Task MarkdownViewerResolvesLinksAndPicturesBesideTheDocument() => InConversation(new TalkingChat(), async (_, vm, window, desktop) =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var file = Path.Combine(folder.FullName, "guide.md");
        var viewers = new List<MarkdownViewerWindow>();
        using var opened = Window.WindowOpenedEvent.AddClassHandler<MarkdownViewerWindow>((v, _) => viewers.Add(v));
        try
        {
            File.WriteAllBytes(Path.Combine(folder.FullName, "图 1.png"), Png(80, 40));
            File.WriteAllText(Path.Combine(folder.FullName, "next.markdown"), "# Next");
            File.WriteAllText(file, "[Read more](./next.markdown#next)\n\n![preview](图%201.png)\n\n![remote](https://example.org/photo.png)");
            vm.OpenLink(new Uri(file).AbsoluteUri);
            await Drawn();
            var viewer = Assert.Single(viewers);
            var document = viewer.GetVisualDescendants().OfType<ReplyView>().Single();
            var picture = Assert.Single(document.GetVisualDescendants().OfType<Image>());
            Assert.NotNull(picture.Source);
            var blocks = document.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
            Assert.Contains(blocks.SelectMany(b => b.Inlines!.OfType<ReplyView.LinkRun>()), link => link.Url == "https://example.org/photo.png");
            await LinkAction(viewer, blocks[0], Path.Combine(folder.FullName, "next.markdown"));
            await LinkAction(viewer, picture, Path.Combine(folder.FullName, "图 1.png"));
            Click(viewer, blocks[0], new Point(15, 10));
            await Drawn();
            Assert.Equal("next.markdown", viewers[1].Title);
            Click(viewer, picture, new Point(10, 10));
            await Drawn();
            var gallery = Assert.IsType<ImageViewerWindow>(Assert.Single(viewer.OwnedWindows));
            await LinkAction(gallery, gallery.GetVisualDescendants().OfType<Image>().Single(), Path.Combine(folder.FullName, "图 1.png"));
            Assert.Empty(desktop.Opened);
        }
        finally
        {
            foreach (var viewer in viewers) viewer.Close();
            folder.Delete(true);
        }
    });

    [Fact]
    public Task LocalImageLinksOpenAStandaloneViewer() => InConversation(new TalkingChat(), async (_, vm, window, desktop) =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var file = Path.Combine(folder.FullName, "photo.PNG");
        ImageViewerWindow? viewer = null;
        using var opened = Window.WindowOpenedEvent.AddClassHandler<ImageViewerWindow>((v, _) => viewer = v);
        try
        {
            File.WriteAllBytes(file, Png(40, 20, SkiaSharp.SKEncodedImageFormat.Png));
            vm.OpenLink(new Uri(file).AbsoluteUri);
            await Drawn();
            Assert.NotNull(viewer);
            Assert.True(viewer.ShowInTaskbar);
            var image = viewer.GetVisualDescendants().OfType<Image>().Single();
            Assert.NotNull(image.Source);
            await LinkAction(viewer, image, file);
            await LinkAction(viewer, image, file, 2);
            Assert.Equal(["in folder: " + file], desktop.Opened);
        }
        finally { viewer?.Close(); folder.Delete(true); }
    });

    [Fact]
    public Task ALinkToALocalFileOpensIt()
    {
        var chat = new TalkingChat();
        return InConversation(chat, async (_, vm, window, desktop) =>
        {
            var folder = Directory.CreateTempSubdirectory("skyreach-链接-");
            try
            {
                var wav = Path.Combine(folder.FullName, "菲比-鸣潮 GSV.wav");
                var exe = Path.Combine(folder.FullName, "tool.exe");
                await File.WriteAllBytesAsync(wav, []);
                await File.WriteAllBytesAsync(exe, []);
                async Task Open(string path)
                {
                    var reply = CodexReplyFormat($"[重播菲比样片 · 3.41 秒]({new Uri(path).AbsoluteUri})");
                    (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = ("Question", reply.Text, reply.Html);
                    await Drawn();
                    var block = window.FindControl<ReplyView>("Reply")!.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                    Click(window, block, new Point(20, 10));
                    await Drawn();
                }
                await Open(wav);
                Assert.Equal([wav], desktop.Opened);
                // It could do anything, so it does not run.
                vm.OpenLink(new Uri(exe).AbsoluteUri);
                Assert.Equal([wav, "in folder: " + exe], desktop.Opened);
                vm.OpenLink(new Uri(Path.Combine(folder.FullName, "没有.wav")).AbsoluteUri);
                Assert.Equal(2, desktop.Opened.Count);
                Assert.Equal("“没有.wav” is no longer there.", vm.Status);
                vm.OpenLink("file://server/share/a.wav");
                vm.OpenLink("ms-settings:display");
                Assert.Equal(2, desktop.Opened.Count);
                vm.OpenLink("https://example.org/a");
                Assert.Equal("https://example.org/a", desktop.Opened[^1]);
            }
            finally { folder.Delete(recursive: true); }
        });
    }

    private static ChatMessage CodexReplyFormat(string markdown)
    {
        ChatMessage? shown = null;
        new CodexPresentation(m => shown = m, null, _ => { }, _ => { }).Update(markdown);
        return shown!;
    }

    [Fact]
    public Task WhatIsSaidBeforeTheAnswerStaysUntilTheAnswer()
    {
        var chat = new TalkingChat();
        return InConversation(chat, async (_, vm, window, _) =>
        {
            async Task Settled() { await Task.Delay(30); await Drawn(); }
            await vm.SendKeepingDraftAsync("Fix it");
            chat.Accept();
            chat.Early("I look", complete: false);
            await Settled();
            Assert.Equal(["Fix it", "I look"], Shown(window));
            chat.Early("I look it up.");
            chat.Speak("Found the file.");
            chat.Speak("Now I test it.");
            await Settled();
            string[] all = ["Fix it", "I look it up.", "Found the file.", "Now I test it."];
            Assert.Equal(all, Shown(window));
            // The subtitles are as before: what the voice reads, or the last message.
            Assert.Equal("I look it up.", vm.Caption);
            vm.IsReading = true;
            vm.SpokenText = "Found the file.";
            Assert.Equal("Found the file.", vm.Caption);
            // The end of the voice changes nothing.
            vm.IsReading = false;
            await Settled();
            Assert.Equal(all, Shown(window));
            Picture(window, "interim");

            chat.Final("All is fixed.");
            await Settled();
            Assert.Equal(["Fix it", "All is fixed."], Shown(window));
            Assert.Empty(vm.History);
            Picture(window, "final");
            // A late phrase does not come back below the answer.
            chat.Speak("Late.");
            chat.End();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(["Fix it", "All is fixed."], Shown(window));

            // The next turn starts empty, and only answers are in the history.
            await vm.SendKeepingDraftAsync("And now?");
            chat.Accept();
            chat.Speak("One moment.");
            await Settled();
            Assert.Equal(["Fix it", "All is fixed.", "And now?", "One moment."], Shown(window));
            Assert.Equal(["Fix it", "All is fixed."], vm.History.Select(m => m.Text));
            // Stopped without an answer: it stays until the next question.
            vm.Stop();
            chat.Stop();
            await Until(() => !vm.IsReplyPending);
            await Settled();
            Assert.Contains("One moment.", Shown(window));
            await vm.SendKeepingDraftAsync("Third");
            await Settled();
            Assert.Equal(["Fix it", "All is fixed.", "And now?", "Third"], Shown(window));
        });
    }

    [Fact]
    public Task AMessageThatJoinsKeepsWhatWasSaidAboveIt()
    {
        var chat = new TalkingChat();
        return InConversation(chat, async (_, vm, window, _) =>
        {
            async Task Settled() { await Task.Delay(30); await Drawn(); }
            await vm.SendKeepingDraftAsync("Fix it");
            chat.Accept();
            chat.Early("I look.");
            await Settled();
            await vm.SendKeepingDraftAsync("noise", freeMic: true);
            chat.Speak("Still busy.");
            await Settled();
            Assert.Equal(["Fix it", "I look.", "noise", "Still busy."], Shown(window));
            Assert.Equal(["Fix it"], vm.History.Select(m => m.Text));
            // It was not meant for the agent.
            vm.OnUtteranceIgnored();
            await Settled();
            Assert.Equal(["Fix it", "I look.", "Still busy."], Shown(window));

            await vm.SendKeepingDraftAsync("The tests too", freeMic: true);
            await Settled();
            Assert.Equal(["Fix it", "I look.", "Still busy.", "The tests too"], Shown(window));
            chat.Final("Both done.");
            chat.End();
            await Until(() => !vm.IsReplyPending);
            await Settled();
            Assert.Equal(["Fix it", "The tests too", "Both done."], Shown(window));
        });
    }

    [Fact]
    public Task CardsThatWereNotSentHaveTheColorOfTheChat() => InConversation(new TalkingChat(), async (_, vm, window, _) =>
    {
        var now = DateTime.UtcNow;
        AgentTaskView Card(string id, AgentTaskStage stage, string title) => Task_(id, stage, title, canStop: true) with
            { AppName = "Codex", Project = "skyreach", CanSend = true, NeverSent = true, DispatchAt = now.AddSeconds(15), Notes = "- Split the settings cards" };
        var chat = window.FindResource("SurfaceHoverBrush");
        foreach (var (name, task) in new[] { ("draft", Card("d", AgentTaskStage.Draft, "重构设置页")), ("pending", Card("p", AgentTaskStage.PendingDispatch, "补单元测试")) })
        {
            vm.ShowTaskList([task], now);
            await Drawn();
            var card = window.FindControl<ScrollViewer>("ActiveTaskList")!.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("task"));
            Assert.Same(chat, card.Background);
            Assert.All(card.GetVisualDescendants().OfType<ComboBox>(), b => Assert.Same(chat, b.Background));
            Picture(window, name);
        }
        // One that needs the user for another reason still warns.
        vm.ShowTaskList([Task_("n", AgentTaskStage.NeedsUser)], now);
        await Drawn();
        var other = window.FindControl<ScrollViewer>("ActiveTaskList")!.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("task"));
        Assert.Equal(Color.Parse("#1FF0A04B"), Assert.IsAssignableFrom<ISolidColorBrush>(other.Background).Color);
        vm.ShowTaskList([], now);
    });

    [Theory]
    [InlineData("`/target Infiltrator Hameya`", "/target Infiltrator Hameya")]
    [InlineData("在聊天框输入：\n`/target Infiltrator Hameya`\n然后按回车。", "/target Infiltrator Hameya")]
    [InlineData("Type `/target Infiltrator Hameya` in the chat.", "/target Infiltrator Hameya")]
    [InlineData("- `/target Infiltrator Hameya`\n- Then attack", "/target Infiltrator Hameya")]
    [InlineData("Run this:\n\n`dotnet  test`", "dotnet  test")]
    [InlineData("Open `config.json` in `/usr/bin` first.", null)]
    public Task ACommandInInlineCodeCanBeCopied(string markdown, string? copied) => InConversation(new TalkingChat(), async (_, vm, window, _) =>
    {
        var reply = CodexReplyFormat(markdown);
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = ("Question", reply.Text, reply.Html);
        await Drawn();
        var buttons = window.FindControl<ReplyView>("Reply")!.GetVisualDescendants().OfType<Button>().ToList();
        if (copied == null)
        {
            Assert.Empty(buttons);
            return;
        }
        var button = Assert.Single(buttons);
        Assert.Equal("Copy code", AutomationProperties.GetName(button));
        Picture(window, "copy-" + markdown.Length);
        await window.Clipboard!.SetTextAsync("before");
        Click(window, button, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
        await Drawn();
        Assert.Equal(copied, await window.Clipboard!.TryGetTextAsync());
    });
}
