using System.Runtime.InteropServices;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using SkiaSharp;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task AChosenWindowStaysWatchedWhileTheUserIsInAnother() => Run(async (host, vm, fixture) =>
    {
        var chat = Assert.IsType<SkilledChat>(host.Chat);
        JsonElement State() => JsonDocument.Parse(chat.ProactiveState!()).RootElement;
        void Start(string focus, string window = "") => vm.OnProactiveRequested("start_proactive", new WatchRequest(focus, window).ToString());

        Assert.Null(chat.WatchProblem!("7"));
        Assert.Equal("No open window matches.", chat.WatchProblem("8"));
        // A window that is gone never makes it watch the one in front.
        Start("The answer", "8");
        Assert.False(vm.Watching);
        Assert.True(vm.StatusIsError);

        Start("The answer", "7");
        Assert.True(vm.Watching);
        Assert.Equal(("Support chat", "7", "The answer"), (State().Str("window"), State().Str("window_id"), State().Str("focus")));
        Assert.Contains("Support chat", vm.WatchStatus);
        await Until(() => fixture.Count > 0);
        Assert.Equal(fixture.Behind, fixture.Seen);

        // Another window in front, a new focus and a wrong choice leave it as it is.
        fixture.Foreground = new CaptureSource("other", CaptureKind.Window, "Game", 9);
        Start("Only the agent's answer");
        Start("Something else", "8");
        Assert.Equal(("Support chat", "Only the agent's answer"), (State().Str("window"), State().Str("focus")));
        var seen = fixture.Count;
        await Until(() => fixture.Count > seen);
        Assert.Equal(fixture.Behind, fixture.Seen);

        // It says when the picture cannot be trusted.
        Assert.Empty(State().Str("note"));
        fixture.Covered = true;
        await Until(() => vm.WatchStatus.Contains("covered"));
        Assert.Contains("out of date", State().Str("note"));
        fixture.Covered = false;
        fixture.Closed = true;
        await Until(() => vm.WatchStatus.Contains("waiting for the window"));
        Assert.Contains("Support chat", vm.WatchStatus);
        fixture.Closed = false;
        await Until(() => State().Str("note").Length == 0);

        // Only another choice moves it.
        Start("The timer", "1");
        Assert.Equal(("Synthetic", "1", "The timer"), (State().Str("window"), State().Str("window_id"), State().Str("focus")));
        await Until(() => fixture.Seen == fixture.Window);
        Assert.Contains("Synthetic", vm.WatchStatus);
        vm.StopWatching();
        Assert.Equal(("", ""), (State().Str("window"), State().Str("window_id")));
    }, provider: Fake(new SkilledChat()));

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(long point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);

    /// <summary>A plain window at the back of the desktop that never comes to the front.</summary>
    private static string Plain(int at, int size, string color, string more = "") => $$"""
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition 'public class Quiet : System.Windows.Forms.Form {
          protected override bool ShowWithoutActivation { get { return true; } }
          protected override System.Windows.Forms.CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x08000000; return c; } } }'
        $f = New-Object Quiet; $f.Text = 'TITLE'; $f.StartPosition = 'Manual'; $f.Left = {{at}}; $f.Top = {{at}}; $f.Width = {{size}}; $f.Height = {{size}}
        $f.ShowInTaskbar = $false; $f.BackColor = '{{color}}'
        {{more}}
        $f.Add_Shown({ $f.SendToBack() })
        [System.Windows.Forms.Application]::Run($f)
        """;

    [SkippableFact]
    public async Task SeesWhatChangesInAWindowThatIsCovered()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        var capture = new WindowsScreenCapture();
        var changed = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.txt");
        using var cover = new DesktopControlCheck.TestApp(Plain(40, 600, "Blue"));
        await Until(() => capture.FindWindow(cover.Title).Source != null);
        using var target = new DesktopControlCheck.TestApp(Plain(120, 300, "Red",
            $"$t = New-Object System.Windows.Forms.Timer; $t.Interval = 100; $t.Add_Tick({{ if (Test-Path '{changed}') {{ $f.BackColor = 'Lime' }} }}); $t.Start()"));
        await Until(() => capture.FindWindow(target.Title).Source != null);
        await Task.Delay(500);
        // Right behind the cover, without moving or activating anything.
        Assert.True(SetWindowPos(capture.FindWindow(target.Title).Source!.Handle, capture.FindWindow(cover.Title).Source!.Handle, 0, 0, 0, 0, 0x13));
        await Task.Delay(200);
        // The id as list_windows gives it.
        var listed = await new WindowsDesktopControl().CallAsync("list_windows", JsonSerializer.SerializeToElement(new { }), _ => { }, CancellationToken.None);
        var id = listed.Text.Split('\n').Single(l => l.Contains(target.Title)).Split(' ')[0];
        // A window in front of the middle of the target, whichever it is.
        void Covered()
        {
            GetWindowThreadProcessId(WindowFromPoint(((long)270 << 32) | 270), out var process);
            Assert.NotEqual(target.Id, process);
        }
        static SKColor Middle(byte[] png)
        {
            using var bitmap = SKBitmap.Decode(png);
            return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        }
        var chat = new SkilledChat();
        try
        {
            await Run(async (_, vm, _) =>
            {
                JsonElement State() => JsonDocument.Parse(chat.ProactiveState!()).RootElement;
                Assert.Null(chat.WatchProblem!(id));
                Assert.NotNull(chat.WatchProblem("no such window " + id));
                chat.Request("start_proactive", new WatchRequest("The color", id).ToString());
                await Until(() => vm.Watching);
                Covered();
                Assert.Equal((target.Title, id), (State().Str("window"), State().Str("window_id")));
                await Until(() => !chat.Observer.Pictures.IsEmpty);
                Assert.Equal(SKColors.Red, Middle(chat.Observer.Pictures.First()));
                File.WriteAllText(changed, "");
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40)); // Checks are at least 15 seconds apart.
                while (chat.Observer.Pictures.Count < 2) await Task.Delay(100, limit.Token);
                Covered();
                Assert.Equal(SKColors.Lime, Middle(chat.Observer.Pictures.Last()));
                Assert.Contains(target.Title, vm.WatchStatus);
                Assert.Equal(id, State().Str("window_id"));
                vm.StopWatching();
            }, services => services with { Capture = capture }, Fake(chat));
        }
        finally { File.Delete(changed); }
    }
}
