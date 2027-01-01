using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core;
using Skyreach.Core.Chat;
using SkiaSharp;

namespace Skyreach.App.Tests;

/// <summary>Pasting into the real window with Ctrl+V, up to the request that the main chat gets.</summary>
public partial class CompanionOverlayTests
{
    private static byte[] Png(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    private Task Pasting(Func<OverlayWindow, OverlayViewModel, SkilledChat, string, Func<DataTransferItem[], Task>, Task> test)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            vm.IsExpanded = true;
            var window = new OverlayWindow(host, vm) { KeepPosition = true };
            window.Show();
            var folder = Directory.CreateTempSubdirectory("skyreach-paste-");
            try
            {
                var input = window.FindControl<TextBox>("Input")!;
                Assert.Empty(window.GetVisualDescendants().OfType<ProgressBar>());
                async Task Paste(DataTransferItem[] items)
                {
                    var data = new DataTransfer();
                    foreach (var item in items) data.Add(item);
                    await window.Clipboard!.SetDataAsync(data);
                    input.Focus();
                    var before = (vm.Attachments.Count, vm.ComposerText, vm.Status);
                    window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
                    await Until(() => before != (vm.Attachments.Count, vm.ComposerText, vm.Status));
                    await Task.Delay(50);
                    Dispatcher.UIThread.RunJobs();
                }
                await test(window, vm, chat, folder.FullName, Paste);
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
        }, provider: Fake(chat));
    }

    private static async Task<DataTransferItem> Item(TopLevel window, string path) => DataTransferItem.CreateFile(
        Directory.Exists(path) ? (await window.StorageProvider.TryGetFolderFromPathAsync(path))! : (await window.StorageProvider.TryGetFileFromPathAsync(path))!);

    [Fact]
    public Task PastedFilesAndPicturesReachTheChat() => Pasting(async (window, vm, chat, folder, paste) =>
    {
        string At(string name) => Path.Combine(folder, name);
        File.WriteAllBytes(At("photo.jpg"), Png(3000, 1500, SKEncodedImageFormat.Jpeg));
        File.WriteAllText(At("plan.pdf"), "%PDF");
        File.WriteAllText(At("broken.png"), "no picture");
        File.WriteAllText(At("song.mp3"), "x");
        Directory.CreateDirectory(At("site"));
        Assert.False(window.KeepFullView());
        await paste([await Item(window, At("photo.jpg")), await Item(window, At("plan.pdf")), await Item(window, At("site"))]);
        Assert.Equal([AttachmentKind.Image, AttachmentKind.File, AttachmentKind.Folder], vm.Attachments.Select(a => a.Kind));
        Assert.Equal("", vm.Status);
        Assert.True(vm.SendCommand.CanExecute(null));
        // The mouse may leave to copy something else.
        Assert.True(window.KeepFullView());
        // What the agent only gets as a file is said.
        await paste([await Item(window, At("broken.png"))]);
        Assert.Contains("broken.png", vm.Status);
        Assert.False(vm.StatusIsError);
        await paste([await Item(window, At("song.mp3"))]);
        Assert.Contains("cannot listen", vm.Status);

        using (var bitmap = new Bitmap(new MemoryStream(Png(40, 20))))
        {
            var item = new DataTransferItem();
            item.SetBitmap(bitmap);
            await paste([item]);
        }
        Assert.Equal("Image 1", vm.Attachments[^1].Name);
        Assert.StartsWith(AppPaths.PastedDirectory, vm.Attachments[^1].Path);
        Assert.True(File.Exists(vm.Attachments[^1].Path));
        window.UpdateLayout();
        Assert.Equal(6, window.FindControl<Control>("DraftAttachments")!.GetVisualDescendants().OfType<AttachmentChip>().Count());
        vm.RemoveAttachmentCommand.Execute(vm.Attachments[4]);

        // Enter sends without any words.
        window.FindControl<TextBox>("Input")!.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Until(() => chat.Sent.Count == 1);
        var request = chat.Sent[0];
        Assert.Equal((2, 5, ""), (request.Pictures.Count, request.Attachments.Count, request.Text));
        Assert.All(request.Pictures, p => Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(p, 8, 4)));
        using (var photo = SKBitmap.Decode(request.Pictures[0])) Assert.Equal((2560, 1280), (photo.Width, photo.Height));
        Assert.Contains("plan.pdf", request.Message);
        Assert.Empty(vm.Attachments);
        Assert.True(vm.ShowPromptBubble && vm.HasConversation);
        window.UpdateLayout();
        Assert.Equal(5, window.FindControl<Control>("Transcript")!.GetVisualDescendants().OfType<SentMessage>().Single(m => m.IsEffectivelyVisible)
            .GetVisualDescendants().OfType<AttachmentChip>().Count());

        // The next question keeps it in the conversation.
        chat.Finish();
        await Until(() => !vm.IsReplyPending);
        vm.ComposerText = "And now?";
        vm.SendCommand.Execute(null);
        await Until(() => chat.Sent.Count == 2);
        Assert.Empty(chat.Sent[1].Attachments);
        Assert.Equal(5, vm.History[0].Attachments.Count);
    });

    [Fact]
    public Task PastedTextStaysTextAndALongOneIsAttached() => Pasting(async (window, vm, chat, _, paste) =>
    {
        // Excel offers a picture of the same cells.
        using var bitmap = new Bitmap(new MemoryStream(Png(40, 20)));
        var cells = DataTransferItem.CreateText("a\tb\r\nc\td");
        cells.SetBitmap(bitmap);
        await paste([cells]);
        Assert.Equal("a\tb\nc\td", vm.ComposerText.ReplaceLineEndings("\n"));
        Assert.Empty(vm.Attachments);
        var text = string.Join("\r\n", Enumerable.Range(1, 30).Select(i => $"line {i}"));
        await paste([DataTransferItem.CreateText(text)]);
        Assert.Equal((AttachmentKind.Text, "Pasted text 1"), (vm.Attachments[0].Kind, vm.Attachments[0].Name));
        // A click makes it editable.
        vm.OpenDraftAttachmentCommand.Execute(vm.Attachments[0]);
        Assert.Contains("line 30", vm.ComposerText);
        Assert.Empty(vm.Attachments);
        await paste([DataTransferItem.CreateText(new string('x', PastedContent.TextInMessage + 1))]);
        Assert.Equal((AttachmentKind.File, PastedContent.TextInMessage + 1L), (vm.Attachments[0].Kind, new FileInfo(vm.Attachments[0].Path).Length));
    });

    [Fact]
    public Task WhatCannotBePastedOrSentIsSaid() => Pasting(async (window, vm, chat, folder, paste) =>
    {
        await paste([DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("Private Format"), new byte[] { 1 })]);
        Assert.True(vm.StatusIsError);
        Assert.StartsWith("Skyreach cannot attach what you copied", vm.Status);
        await paste([DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("FileGroupDescriptorW"), new byte[] { 1 })]);
        Assert.Contains("not files on this PC", vm.Status);

        var path = Path.Combine(folder, "notes.txt");
        File.WriteAllText(path, "x");
        await paste([await Item(window, path)]);
        Assert.False(vm.StatusIsError);
        using (new FileStream(Path.Combine(folder, "locked.txt"), FileMode.Create, FileAccess.Write, FileShare.None))
            await paste([await Item(window, Path.Combine(folder, "locked.txt"))]);
        Assert.Contains("locked.txt", vm.Status);
        Assert.Single(vm.Attachments);

        // The file went away before the message was sent.
        vm.ComposerText = "Read this";
        File.Move(path, path + "2");
        vm.SendCommand.Execute(null);
        await Task.Delay(50);
        Assert.Contains("notes.txt", vm.Status);
        Assert.Empty(chat.Sent);
        Assert.Equal(("Read this", 1), (vm.ComposerText, vm.Attachments.Count));

        // A message that the chat did not take is a draft again.
        File.Move(path + "2", path);
        vm.SendCommand.Execute(null);
        await Until(() => chat.Sent.Count == 1);
        Assert.Empty(vm.Attachments);
        chat.Refuse();
        await Until(() => !vm.IsReplyPending);
        Assert.Equal(("Read this", "notes.txt"), (vm.ComposerText, vm.Attachments.Single().Name));

        // Other messages that Skyreach sends for the user leave the draft alone.
        await vm.SendKeepingDraftAsync("Something else");
        Assert.Empty(chat.Sent[1].Attachments);
        Assert.Single(vm.Attachments);
    });

    [Fact]
    public Task FreeMicTakesAlongWhatWasPasted() => Pasting(async (window, vm, chat, folder, paste) =>
    {
        var path = Path.Combine(folder, "photo.png");
        File.WriteAllBytes(path, Png(40, 20));
        await paste([await Item(window, path)]);
        vm.ComposerText = "Typed";

        await vm.SendKeepingDraftAsync("What is this?", freeMic: true);
        await Until(() => chat.Sent.Count == 1);
        Assert.Equal(("What is this?", 1, "photo.png"), (chat.Sent[0].Text, chat.Sent[0].Pictures.Count, chat.Sent[0].Attachments.Single().Name));
        Assert.Equal(("Typed", 0, 1), (vm.ComposerText, vm.Attachments.Count, vm.PromptAttachments.Count));

        // It could not be sent.
        chat.Refuse();
        await Until(() => !vm.IsReplyPending);
        Assert.Equal("photo.png", vm.Attachments.Single().Name);

        // It was only noise, so the picture waits for the real question.
        await vm.SendKeepingDraftAsync("Noise", freeMic: true);
        Assert.Empty(vm.Attachments);
        vm.OnUtteranceIgnored();
        Assert.Equal("photo.png", vm.Attachments.Single().Name);
        vm.OnResponseFinished(true, "");
        Assert.Single(vm.Attachments);

        // The same while a reply is being written.
        vm.ComposerText = "";
        await vm.SendKeepingDraftAsync("Question");
        await vm.SendKeepingDraftAsync("And this?", freeMic: true);
        Assert.Equal("photo.png", chat.Steered.Single().Attachments.Single().Name);
        Assert.Empty(vm.Attachments);
        vm.OnUtteranceIgnored();
        Assert.Equal(("Question", 1), (vm.Prompt, vm.Attachments.Count));

        // The file went away. Nothing is sent, and the words are not lost.
        vm.ComposerText = "Typed";
        File.Delete(path);
        await vm.SendKeepingDraftAsync("spoken", freeMic: true);
        Assert.Single(chat.Steered);
        Assert.Contains("photo.png", vm.Status);
        Assert.Equal(("Typed spoken", 1), (vm.ComposerText, vm.Attachments.Count));
    });

    [Fact]
    public Task LongMessagesFoldAndReportsOpenTheirResult() => Pasting(async (window, vm, chat, _, _) =>
    {
        var text = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"line {i}"));
        var report = AgentReport.Create("gone", "completed", "Fix it", @"D:\website", "Please fix it", "## All fixed", null, app: "Codex", used: new("gpt-6-luna", "high")).Text;
        chat.Show(new ChatSession("a", "plain", [new("user", text), new("assistant", "Fine."), AgentReport.Message(report), new("assistant", "It is fixed.")]));
        await Until(() => vm.Session?.Id == "a");
        window.UpdateLayout();
        var sent = window.GetVisualDescendants().OfType<SentMessage>().First(m => m.IsEffectivelyVisible);
        var words = sent.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        var folded = words.Bounds.Height;
        Assert.Equal((text, SentMessage.FoldedLines), (words.Text, words.MaxLines));
        sent.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new(Button.ClickEvent));
        window.UpdateLayout();
        Assert.True(words.Bounds.Height > folded * 2);

        var card = window.GetVisualDescendants().OfType<TaskReportCard>().Single(c => c.IsEffectivelyVisible);
        Assert.Contains("done", card.Classes);
        Assert.Equal(["Fix it", "website"], card.GetVisualDescendants().OfType<SelectableTextBlock>().Select(b => b.Text));
        // Hit tests use the last frame.
        static async Task Settle()
        {
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
        }
        // The ring is there once its limits are known.
        vm.ShowMadeUpUsage([new("codex", [new("", 300, 40, DateTime.UtcNow.AddHours(2))], DateTime.UtcNow)]);
        card.BringIntoView();
        await Settle();
        // The icon is in the middle of the card.
        var icon = card.GetVisualDescendants().OfType<PathIcon>().First();
        Assert.Equal(card.Bounds.Height / 2, icon.TranslatePoint(new Point(0, icon.Bounds.Height / 2), card)!.Value.Y, 1.0);
        // The whole card is one button: its edge, its words and its icon. Only the ring left of its arrow is another.
        var open = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("report"));
        var ring = card.GetVisualDescendants().OfType<UsageRing>().Single();
        Assert.Equal(card.Bounds.Size, open.Bounds.Size);
        window.MouseMove(ring.TranslatePoint(new Point(15, 15), window)!.Value);
        Assert.Equal((true, false), (ring.IsPointerOver, open.IsPointerOver));
        var title = card.GetVisualDescendants().OfType<SelectableTextBlock>().First();
        foreach (var at in new[] { new Point(3, card.Bounds.Height / 2), title.TranslatePoint(new Point(5, 5), card)!.Value, new Point(open.Bounds.Width - 3, card.Bounds.Height / 2) })
        {
            var point = card.TranslatePoint(at, window)!.Value;
            window.MouseMove(new Point(1, 1));
            Assert.False(open.IsPointerOver);
            window.MouseMove(point);
            Assert.True(open.IsPointerOver);
            var presenter = open.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
            Assert.True(((Avalonia.Media.ISolidColorBrush)presenter.Background!).Color.A > 0);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(vm.HasOpenTask);
            vm.CloseTaskCommand.Execute(null);
            await Settle();
        }
        open.Command!.Execute(open.CommandParameter);
        // Skyreach no longer has this task. Its report still does.
        Assert.Equal((true, "Please fix it", "## All fixed", "Result"), (vm.HasOpenTask, vm.TaskRequest, vm.TaskMarkdown, vm.TaskTextLabel));
        vm.ShowTaskList([], Now);
        Assert.True(vm.HasOpenTask);
        vm.CloseTaskCommand.Execute(null);
        Assert.Equal((false, false), (vm.HasOpenTask, vm.IsCompletedTab));
    });
}
