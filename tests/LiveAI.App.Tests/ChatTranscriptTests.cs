using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Themes.Fluent2;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiveAI.App.Controls;

namespace LiveAI.App.Tests;

[Collection("Avalonia")]
public sealed class ChatTranscriptTests : IClassFixture<ChatTranscriptTests.Desktop>
{
    public sealed class Desktop : IDisposable
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

        public HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(Desktop));
        public void Dispose() => Session.Dispose();
    }

    private readonly Desktop _desktop;
    public ChatTranscriptTests(Desktop desktop) => _desktop = desktop;

    private Task Run(string html, Func<Window, ChatTranscript, ReplyView, Task> test, bool codex = false) =>
        _desktop.Session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new Fluent2Theme());
            var reply = new ReplyView { IsCodex = codex, Html = html };
            var chat = new ChatTranscript
            {
                Children =
                {
                    new SelectableTextBlock { Text = "Prompt" },
                    new SelectableTextBlock { Text = "Hidden", IsVisible = false },
                    reply,
                },
            };
            var window = new Window { Width = 300, Height = 440, Content = new ScrollViewer { Content = chat } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try { await test(window, chat, reply); }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);

    private static Point At(Window window, int block, double x, double y = 8) =>
        window.GetVisualDescendants().OfType<SelectableTextBlock>().Where(b => b.IsEffectivelyVisible)
            .ElementAt(block).TranslatePoint(new Point(x, y), window)!.Value;

    private static void Drag(Window w, Point start, Point end)
    {
        w.MouseDown(start, MouseButton.Left);
        w.MouseMove(end, RawInputModifiers.LeftMouseButton);
        w.MouseUp(end, MouseButton.Left);
    }

    private static void Shortcut(Window w, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.Control)
    {
        w.KeyPressQwerty(key, modifiers);
        w.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static readonly DataFormat<byte[]> Html = DataFormat.CreateBytesPlatformFormat("HTML Format");

    private static async Task<string> Fragment(Window window)
    {
        var bytes = Assert.IsType<byte[]>(await window.Clipboard!.TryGetValueAsync(Html));
        var payload = Encoding.UTF8.GetString(bytes);
        int Offset(string name) => int.Parse(Regex.Match(payload, name + @":(\d+)").Groups[1].Value);
        string Slice(string name) => Encoding.UTF8.GetString(bytes[Offset("Start" + name)..Offset("End" + name)]);
        Assert.StartsWith("<html>", Slice("HTML"));
        Assert.EndsWith("</html>", Slice("HTML"));
        Assert.Contains("<!--StartFragment-->" + Slice("Fragment") + "<!--EndFragment-->", payload);
        return Slice("Fragment");
    }

    [Fact]
    public Task DragAcrossMessagesAndUseContextMenu() => Run(
        "<h2>标题</h2><p>A<strong>bold</strong><br>B👨‍💻</p><p>Excluded</p>", async (w, chat, _) =>
        {
            Drag(w, At(w, 0, 0), At(w, 2, 180, 32));
            Assert.True(chat.IsSelecting);
            w.MouseDown(At(w, 1, 6), MouseButton.Right);
            w.MouseUp(At(w, 1, 6), MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(chat.ContextMenu!.IsOpen);
            var copy = Assert.IsType<MenuItem>(chat.ContextMenu.Items[0]);
            Assert.True(copy.IsEnabled);
            copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("Prompt\r\n\r\n标题\r\n\r\nAbold\r\nB👨‍💻", await w.Clipboard!.TryGetTextAsync());
            var fragment = await Fragment(w);
            Assert.Contains("<h2>", fragment);
            Assert.Contains("<strong>bold</strong><br>", fragment);
            Assert.DoesNotContain("Excluded", fragment);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectAllPreservesStructureAndOffersPlainText(bool codex) => Run(
        """
        <ol start="4"><li>first</li><li>second</li></ol>
        <table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table>
        <pre>x &lt; 2
          end</pre>
        <p><code>run</code> <a href="javascript:alert(1)">unsafe</a></p>
        """, async (w, chat, _) =>
        {
            chat.Focus();
            Shortcut(w, PhysicalKey.A);
            Shortcut(w, PhysicalKey.C);
            var text = await w.Clipboard!.TryGetTextAsync();
            Assert.Equal("Prompt\r\n\r\n4. first\r\n5. second\r\n\r\nA\tB\r\n1\t2\r\n\r\nx < 2\r\n  end\r\n\r\nrun unsafe", text);
            var fragment = await Fragment(w);
            Assert.Contains("<ol><li value=\"4\">", fragment);
            Assert.Contains("<table><tr><th>", fragment);
            Assert.Contains("<pre>x &lt; 2\n  end</pre>", fragment.ReplaceLineEndings("\n"));
            Assert.Contains("<code>run</code>", fragment);
            Assert.DoesNotContain("javascript:", fragment);
            Shortcut(w, PhysicalKey.C, RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.Equal(text, await w.Clipboard!.TryGetTextAsync());
            Assert.Null(await w.Clipboard!.TryGetValueAsync(Html));
            Shortcut(w, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(chat.IsSelecting);
        }, codex);

    [Fact]
    public Task DragFromLinkBackwardsDoesNotOpenIt() => Run(
        "<p>First</p><p><a href=\"https://example.org\">Link text</a></p>", async (w, _, reply) =>
        {
            var clicks = 0;
            reply.LinkClicked += (_, _) => clicks++;
            Drag(w, At(w, 2, 22), At(w, 1, 0));
            Assert.Equal(0, clicks);
            Shortcut(w, PhysicalKey.C);
            var selected = await w.Clipboard!.TryGetTextAsync();
            Assert.StartsWith("First\r\n\r\nL", selected);
            Assert.DoesNotContain("text", selected);
            Assert.Contains("<a href=\"https://example.org/\">", await Fragment(w));

            w.MouseDown(At(w, 2, 3), MouseButton.Left);
            w.MouseUp(At(w, 2, 3), MouseButton.Left);
            Assert.Equal(1, clicks);
        });

    [Fact]
    public Task WrappedLinesAndShiftClickCopyOnlyTheRequestedRange() => Run(
        "<p>Skip me</p><p>" + string.Concat(Enumerable.Repeat("Long line ", 10)) + "end</p><p>Last</p>",
        async (w, chat, _) =>
        {
            var wrapped = chat.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(b => b.Inlines?.Text?.StartsWith("Long") == true);
            Assert.True(wrapped.TextLayout.TextLines.Count > 1);
            Drag(w, At(w, 2, 0), At(w, 2, 265, wrapped.Bounds.Height - 5));
            Shortcut(w, PhysicalKey.C);
            Assert.Equal(wrapped.Inlines!.Text, await w.Clipboard!.TryGetTextAsync());
            var end = At(w, 3, 100);
            w.MouseDown(end, MouseButton.Left, RawInputModifiers.Shift);
            w.MouseUp(end, MouseButton.Left, RawInputModifiers.Shift);
            Shortcut(w, PhysicalKey.Insert);
            Assert.Equal(wrapped.Inlines.Text + "\r\n\r\nLast", await w.Clipboard!.TryGetTextAsync());
        });

    [Fact]
    public Task SelectionSurvivesStreamingWithoutGrowing() => Run(
        "<p>first</p><p>second</p>", async (w, _, reply) =>
        {
            Drag(w, At(w, 2, 150), At(w, 1, 0));
            reply.Html = "<p>first</p><p>second continued</p><p>third</p>";
            Dispatcher.UIThread.RunJobs();
            Shortcut(w, PhysicalKey.C);
            Assert.Equal("first\r\n\r\nsecond", await w.Clipboard!.TryGetTextAsync());
        });
}
