using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using SkiaSharp;

namespace Skyreach.App.Tests;

/// <summary>Operates a small test app that stays behind the user's windows.</summary>
public class DesktopControlCheck
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);

    private const string Forms = """
        Add-Type -AssemblyName System.Windows.Forms
        # Starts without coming to the front, then behaves like any window, so that an action that activates it is noticed.
        Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition 'public class Quiet : System.Windows.Forms.Form {
          [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowLong(System.IntPtr w, int i);
          [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int SetWindowLong(System.IntPtr w, int i, int v);
          protected override bool ShowWithoutActivation { get { return true; } }
          protected override System.Windows.Forms.CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x08000000; return c; } }
          public void Normal() { SetWindowLong(Handle, -20, GetWindowLong(Handle, -20) & ~0x08000000); } }'
        $f = New-Object Quiet; $f.Text = 'TITLE'; $f.Width = 420; $f.Height = 420; $f.StartPosition = 'Manual'; $f.Left = 60; $f.Top = 60; $f.ShowInTaskbar = $false
        function Add($type, $name, $top, $height) { $c = New-Object "System.Windows.Forms.$type"; if ($name) { $c.AccessibleName = $name }; $c.Left = 10; $c.Top = $top; $c.Width = 250; $c.Height = $height; $f.Controls.Add($c); $c }
        $t = Add TextBox 'Title' 10 24
        $m = Add TextBox 'Notes' 40 60; $m.Multiline = $true
        $k = Add CheckBox 'Urgent' 110 24; $k.Text = 'Urgent'
        $c = Add ComboBox 'Color' 140 24; $c.DropDownStyle = 'DropDownList'; [void]$c.Items.AddRange(@('Red', 'Green', 'Blue'))
        $l = Add ListBox 'Size' 170 50; [void]$l.Items.AddRange(@('Small', 'Large'))
        $b = Add Button 'Save' 230 28; $b.Text = 'Save'
        $r = Add Label '' 270 90; $r.Text = 'starting'
        $script:changes = 0; $m.Add_TextChanged({ $script:changes++ })
        $b.Add_Click({ $r.Text = "saved $($t.Text)|$($m.Lines.Count)|$($k.Checked)|$($c.SelectedItem)|$($l.SelectedItem)|$($script:changes -gt 0)" })
        $f.Add_Shown({ $f.SendToBack(); $f.Normal(); $r.Text = 'nothing yet' })
        [System.Windows.Forms.Application]::Run($f)
        """;

    private const string Wpf = """
        Add-Type -AssemblyName PresentationFramework
        $w = New-Object System.Windows.Window; $w.Title = 'TITLE'; $w.Width = 420; $w.Height = 320; $w.Left = 80; $w.Top = 80; $w.ShowActivated = $false; $w.ShowInTaskbar = $false; $w.WindowStartupLocation = 'Manual'
        $p = New-Object System.Windows.Controls.StackPanel; $w.Content = $p
        $t = New-Object System.Windows.Controls.TextBox; [System.Windows.Automation.AutomationProperties]::SetName($t, 'Title')
        $k = New-Object System.Windows.Controls.CheckBox; $k.Content = 'Urgent'
        $b = New-Object System.Windows.Controls.Button; $b.Content = 'Save'
        $r = New-Object System.Windows.Controls.TextBlock; $r.Text = 'nothing yet'
        foreach ($e in $t, $k, $b, $r) { [void]$p.Children.Add($e) }
        $b.Add_Click({ $r.Text = "saved $($t.Text)|$($k.IsChecked)" })
        [void]$w.ShowDialog()
        """;

    internal sealed class TestApp : IDisposable
    {
        private readonly Process _process;
        private readonly string _script = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.ps1");
        public string Title { get; } = "Skyreach sample " + Guid.NewGuid().ToString("N")[..6];
        public int Id => _process.Id;

        public TestApp(string script)
        {
            File.WriteAllText(_script, script.Replace("TITLE", Title));
            _process = Process.Start(new ProcessStartInfo("powershell.exe")
            { ArgumentList = { "-NoProfile", "-Sta", "-ExecutionPolicy", "Bypass", "-File", _script }, CreateNoWindow = true, UseShellExecute = false })!;
        }

        public void Dispose()
        {
            if (!_process.HasExited) _process.Kill();
            _process.Dispose();
            File.Delete(_script);
        }
    }

    private static readonly WindowsDesktopControl Desktop = new();

    private static async Task<ToolResult> Call(string tool, object args) =>
        await Desktop.CallAsync(tool, JsonSerializer.SerializeToElement(args), _ => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static async Task<string> InspectAsync(TestApp app)
    {
        ToolResult result = new("", true);
        for (var i = 0; i < 40; i++)
        {
            result = await Call("inspect_window", new { window = app.Title });
            if (!result.Error && result.Text.Contains("nothing yet")) break;
            await Task.Delay(250);
        }
        Assert.True(!result.Error && result.Text.Contains("nothing yet"), result.Text);
        return result.Text;
    }

    private static string Id(string elements, string line) =>
        Regex.Match(elements, $@"^(e\d+) {line}", RegexOptions.Multiline) is { Success: true } match ? match.Groups[1].Value : throw new Exception($"{line} in\n{elements}");

    /// <summary>Whether the test app was in front at any moment.</summary>
    private static async Task<bool> CameToFrontAsync(TestApp app, Func<Task> work)
    {
        using var done = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            var seen = false;
            GetWindowThreadProcessId(GetForegroundWindow(), out var first);
            Assert.True(first != app.Id, "The test app started in front.");
            while (!done.IsCancellationRequested)
            {
                GetWindowThreadProcessId(GetForegroundWindow(), out var process);
                seen |= process == app.Id;
                await Task.Delay(2);
            }
            return seen;
        });
        await work();
        done.Cancel();
        return await watch;
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FillsAFormBehindTheUsersWindow(bool wpf)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        using var app = new TestApp(wpf ? Wpf : Forms);
        var elements = await InspectAsync(app);
        ToolResult result = new("");
        var front = await CameToFrontAsync(app, async () =>
        {
            var steps = new List<object>
            {
                new { action = "set_value", element = Id(elements, "edit \"Title\""), text = "Friday 你好" },
                new { action = "invoke", element = Id(elements, "checkbox \"Urgent\"") }
            };
            if (!wpf)
            {
                steps.Add(new { action = "set_value", element = Id(elements, "edit \"Notes\""), text = "one\ntwo" });
                steps.Add(new { action = "select", element = Id(elements, "combobox \"Color\""), text = "Green" });
                steps.Add(new { action = "select", element = Id(elements, "listitem \"Large\"") });
            }
            steps.Add(new { action = "invoke", element = Id(elements, "button \"Save\"") });
            result = await Call("control_window", new { window = app.Title, steps });
        });
        Assert.False(result.Error, result.Text);
        var after = await Call("inspect_window", new { window = app.Title, name = "saved" });
        Assert.True(after.Text.Contains(wpf ? "saved Friday 你好|True" : "saved Friday 你好|2|True|Green|Large|True"), result.Text + "\n" + after.Text);
        Assert.False(front, result.Text);
    }

    [Fact]
    public void TaskWindowsExcludeSelfBrowsersAndSystemDialogs()
    {
        var app = new WindowsDesktopControl.Info(1, uint.MaxValue, "Fixture", "fixture.exe", "App");
        Assert.True(WindowsDesktopControl.AppWindow(app));
        Assert.False(WindowsDesktopControl.AppWindow(app with { Process = (uint)Environment.ProcessId }));
        Assert.False(WindowsDesktopControl.AppWindow(app with { Program = "Skyreach.exe" }));
        Assert.False(WindowsDesktopControl.AppWindow(app with { Program = "chrome.exe" }));
        Assert.False(WindowsDesktopControl.AppWindow(app with { Type = "Chrome_WidgetWin_1" }));
        Assert.False(WindowsDesktopControl.AppWindow(app with { Type = "#32770" }));
    }

    [SkippableFact]
    public async Task TaskWindowCapturesAndClicksOnlyItsOwnForm()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        // WinForms otherwise gives a tool window a hidden owner, ineligible for a grant.
        using var app = new TestApp(Forms.Replace("$f.ShowInTaskbar = $false", "$f.ShowInTaskbar = $true; $f.BackColor = [System.Drawing.Color]::Lime"));
        using var other = new TestApp(Forms.Replace("'nothing yet'", "'nothing yet - other private form'"));
        await InspectAsync(other);
        await InspectAsync(app);
        var window = WindowsDesktopControl.Find(app.Title);
        var scope = new TaskScope(window.Handle, "", true);
        var driver = ((ITaskControlSource)Desktop).BindTarget(scope);
        Assert.True(driver != null, $"Fixture {window.Type}, {window.Program}, elevated={Native.IsProcessElevated(window.Process)}");
        using var access = new TaskAccess(scope, driver, ControlLease.Acquire(scope.Key));
        Task<ToolResult> Run(string tool, object args) => access.CallAsync(tool, JsonSerializer.SerializeToElement(args), _ => { }, default);
        var found = await Run("list_windows", new { });
        Assert.Contains(app.Title, found.Text);
        Assert.DoesNotContain(other.Title, found.Text);
        var text = (await Run("inspect_window", new { })).Text;
        Assert.DoesNotContain("other private form", text);
        Assert.True((await Run("screenshot", new { window = other.Title })).Error);
        Assert.True((await Run("screenshot", new { screen = 1 })).Error);
        Assert.True((await Call("control_window", new { window = app.Title, steps = new[] { new { action = "wait" } } })).Error);
        var image = await Run("screenshot", new { });
        Assert.False(image.Error, image.Text);
        using var pixels = SKBitmap.Decode(image.Image);
        Assert.Contains(SKColors.Lime, pixels.Pixels);
        var box = Regex.Match(text, "button \"Save\".*@\\[(\\d+), (\\d+), (\\d+), (\\d+)\\]").Groups;
        int At(int i) => int.Parse(box[i].Value);
        var result = await Run(TaskAccess.Click, new { x = At(1) + At(3) / 2, y = At(2) + At(4) / 2 });
        Assert.False(result.Error, result.Text);
        Assert.Contains("saved", (await Run("inspect_window", new { })).Text);
        Assert.Contains("other private form", (await Call("inspect_window", new { window = other.Title })).Text);
    }

    [SkippableFact]
    public async Task ClicksAndTypesByPositionAndTakesPictures()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        using var app = new TestApp(Forms);
        var elements = await InspectAsync(app);
        var shot = await Call("screenshot", new { window = app.Title });
        Assert.False(shot.Error, shot.Text);
        using var picture = SKBitmap.Decode(shot.Image);
        Assert.Contains($"{picture.Width} x {picture.Height}", shot.Text);
        var part = await Call("screenshot", new { window = app.Title, region = new[] { 10, 10, 100, 50 } });
        using var small = SKBitmap.Decode(part.Image);
        Assert.InRange(small.Width / (double)small.Height, 1.9, 2.1);
        Assert.True((await Call("screenshot", new { window = app.Title, region = new[] { 5000, 10, 100, 50 } })).Error);

        var box = Regex.Match(elements, "edit \"Title\".*@\\[(\\d+), (\\d+), (\\d+), (\\d+)\\]").Groups;
        int At(int i) => int.Parse(box[i].Value);
        var result = await Call("control_window", new
        {
            window = app.Title, steps = new object[]
            {
                new { action = "click", x = At(1) + At(3) / 2, y = At(2) + At(4) / 2 },
                new { action = "type", element = Id(elements, "edit \"Title\""), text = "typed" },
                new { action = "key", element = Id(elements, "edit \"Title\""), keys = "backspace" },
                new { action = "click", element = Id(elements, "button \"Save\"") },
                new { action = "key", keys = "ctrl+s" },
                new { action = "wait", seconds = 0 }
            }
        });
        Assert.True(result.Error);
        Assert.Contains("5. key: failed: Key combinations need focus", result.Text);
        Assert.Contains("did not run", result.Text);
        var saved = (await Call("inspect_window", new { window = app.Title })).Text;
        Assert.True(saved.Contains("saved type|"), result.Text + "\n" + saved);

        Assert.True((await Call("inspect_window", new { window = "no such window 123" })).Error);
        Assert.Contains(app.Title, (await Call("list_windows", new { })).Text);
        Assert.False((await Call("control_window", new { window = app.Title, steps = new[] { new { action = "close" } } })).Error);
        Assert.DoesNotContain(app.Title, (await Call("list_windows", new { })).Text);
    }

    [SkippableFact]
    public async Task UsesAPageInABrowserBehindTheUsersWindow()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe");
        Skip.If(!File.Exists(edge));
        var folder = Directory.CreateTempSubdirectory("skyreach-edge-");
        var title = "Skyreach page " + Guid.NewGuid().ToString("N")[..6];
        var page = Path.Combine(folder.FullName, "page.html");
        File.WriteAllText(page, $$"""
            <meta charset="utf-8"><title>{{title}}</title><input id="t" aria-label="Title"><label><input id="k" type="checkbox">Urgent</label>
            <select id="c" aria-label="Color"><option>Red<option>Green</select><textarea id="n" aria-label="Notes"></textarea>
            <button onclick="r.textContent=`saved ${t.value}|${k.checked}|${c.value}|${n.value.split('\n').length}|${seen}`">Save</button><p id="r">nothing yet</p>
            <script>setInterval(() => document.title = `{{title}} ${t.value}|${k.checked}|${n.value.length}|${r.textContent}`, 100); var seen = 0; t.addEventListener('input', () => seen++)</script>
            """);
        using var browser = Process.Start(new ProcessStartInfo(edge)
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized,
            Arguments = $"--user-data-dir=\"{folder.FullName}\\profile\" --no-first-run --no-default-browser-check --disable-sync --app=\"file:///{page.Replace('\\', '/')}\""
        })!;
        try
        {
            string elements = "";
            for (var i = 0; i < 40 && !elements.Contains("button \"Save\""); i++)
            {
                await Task.Delay(300);
                await Call("control_window", new { window = title, steps = new[] { new { action = "restore" } } });
                elements = (await Call("inspect_window", new { window = title })).Text;
            }
            Assert.Contains("button \"Save\"", elements);
            var result = await Call("control_window", new
            {
                window = title, steps = new object[]
                {
                    new { action = "set_value", element = Id(elements, "edit \"Title\""), text = "Friday 你好" },
                    new { action = "set_value", element = Id(elements, "edit \"Notes\""), text = "one\ntwo" },
                    new { action = "toggle", element = Id(elements, "checkbox \"Urgent\"") },
                    new { action = "select", element = Id(elements, "combobox \"Color\""), text = "Green" },
                    new { action = "invoke", element = Id(elements, "button \"Save\"") }
                }
            });
            var after = await Call("inspect_window", new { window = title, name = "saved" });
            Assert.True(after.Text.Contains("saved Friday 你好|true|Green|2|1"), result.Text + "\n" + after.Text);
            Assert.False((await Call("screenshot", new { window = title })).Error);

            // Behind the user's window. When nothing of it can be seen, the page works but does not report back.
            var moved = await Call("control_window", new { window = title, steps = new[] { new { action = "minimize" }, new { action = "restore" } } });
            await Task.Delay(500);
            elements = (await Call("inspect_window", new { window = title })).Text;
            Assert.False(elements.Contains("(in front)"), moved.Text + "\n" + elements);
            result = await Call("control_window", new
            {
                window = title, steps = new object[]
                {
                    new { action = "set_value", element = Id(elements, "edit \"Title\""), text = "Monday" },
                    new { action = "toggle", element = Id(elements, "checkbox \"Urgent\"") },
                    new { action = "invoke", element = Id(elements, "button \"Save\"") }
                }
            });
            Assert.False(result.Error, result.Text);
            await Task.Delay(1500);
            var windows = (await Call("list_windows", new { })).Text.Split('\n').Single(l => l.Contains(title));
            Assert.True(windows.Contains("Monday|false|7|saved Monday|false|Green|2|2"), result.Text + "\n" + windows);
            Assert.DoesNotContain("(in front)", windows);
            Console.WriteLine(result.Text);
        }
        finally
        {
            browser.Kill(entireProcessTree: true);
            browser.WaitForExit(5000);
            for (var i = 0; i < 20; i++)
                try { folder.Delete(true); break; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
        }
    }

    /// <summary>Takes the mouse and keyboard for about a second.</summary>
    [SkippableTheory]
    [InlineData(false, "shift+home")] // This old text box has no Ctrl+A.
    [InlineData(true, "ctrl+a")]
    public async Task FocusUsesRealInputAndReturnsToTheUsersWindow(bool wpf, string selectAll)
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        using var app = new TestApp(wpf ? Wpf : Forms);
        var elements = await InspectAsync(app);
        var user = GetForegroundWindow();
        var title = Id(elements, "edit \"Title\"");
        var result = await Call("control_window", new
        {
            window = app.Title, focus = true, steps = new object[]
            {
                new { action = "type", element = title, text = "wrong" },
                new { action = "key", keys = selectAll },
                new { action = "type", text = "Real 你好" },
                new { action = "click", element = Id(elements, "button \"Save\"") },
                new { action = "wait", seconds = 0.2 }
            }
        });
        Assert.False(result.Error, result.Text);
        var after = (await Call("inspect_window", new { window = app.Title })).Text;
        Assert.True(after.Contains("saved Real 你好|"), result.Text + "\n" + after);
        Assert.Equal(user, GetForegroundWindow());
    }

    [SkippableFact]
    public async Task SelectsTheRightOneOfItemsWithTheSameNameAndStopsInTime()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        using var app = new TestApp(Forms.Replace("@('Small', 'Large')", "@('Backup', 'Other', 'Backup')")
            .Replace("$b = Add Button", "$l.Add_SelectedIndexChanged({ $r.Text = \"row $($l.SelectedIndex)\" })\n$b = Add Button"));
        var elements = await InspectAsync(app);
        var ids = Regex.Matches(elements, "^(e\\d+) listitem \"Backup\"", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(2, ids.Length);
        foreach (var (id, row) in new[] { (ids[1], 2), (ids[0], 0) })
        {
            var result = await Call("control_window", new { window = app.Title, steps = new[] { new { action = "select", element = id } } });
            Assert.False(result.Error, result.Text);
            Assert.Contains($"row {row}", (await Call("inspect_window", new { window = app.Title })).Text);
        }

        var limited = new WindowsDesktopControl { StepsLimit = TimeSpan.FromSeconds(1) };
        var late = await limited.CallAsync("control_window", JsonSerializer.SerializeToElement(new
        {
            window = app.Title, steps = new object[] { new { action = "wait", seconds = 0.1 }, new { action = "wait", seconds = 5 } }
        }), _ => { }, CancellationToken.None);
        Assert.Contains("1. wait: done", late.Text);
        Assert.Contains("Stopped before step 2", late.Text);
    }

    /// <summary>Takes the mouse and keyboard for a few seconds.</summary>
    [SkippableFact]
    public async Task RealInputNeverReachesAnotherWindow()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        using var app = new TestApp(Forms);
        using var cover = new TestApp(Forms.Replace("$f.ShowInTaskbar = $false", "$f.ShowInTaskbar = $false; $f.TopMost = $true").Replace("$f.SendToBack(); ", ""));
        var elements = await InspectAsync(app);
        await InspectAsync(cover);
        var title = Id(elements, "edit \"Title\"");
        foreach (var step in new object[] { new { action = "click", element = title }, new { action = "scroll", element = title }, new { action = "type", element = title, text = "x" } })
        {
            var refused = await Call("control_window", new { window = app.Title, focus = true, steps = new[] { step } });
            Assert.True(refused.Error && refused.Text.Contains("covers this point"), refused.Text);
        }
        // The user switches to another window during a wait.
        var typing = Call("control_window", new { window = app.Title, focus = true, steps = new object[] { new { action = "wait", seconds = 1.5 }, new { action = "type", text = "secret" } } });
        await Task.Delay(700);
        var other = new WindowsDesktopControl().CallAsync("control_window", JsonSerializer.SerializeToElement(new
        {
            window = cover.Title, focus = true, steps = new[] { new { action = "wait", seconds = 2 } }
        }), _ => { }, CancellationToken.None);
        var stopped = await typing;
        Assert.True(stopped.Error && stopped.Text.Contains("came to the front"), stopped.Text);
        await other;
        Assert.DoesNotContain("secret", (await Call("inspect_window", new { window = cover.Title })).Text);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint extended, string type, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    [Fact]
    public void AWindowStaysOutOfPicturesUntilTheLastCaptureEnds()
    {
        var window = CreateWindowExW(0, "Static", "", 0x80000000, 0, 0, 10, 10, 0, 0, 0, 0); // WS_POPUP, never shown.
        try
        {
            uint Affinity() => GetWindowDisplayAffinity(window, out var value) ? value : 99;
            WindowsDesktop.Exclude(window, true);
            WindowsDesktop.Exclude(window, true);
            Assert.Equal(0x11u, Affinity());
            WindowsDesktop.Exclude(window, false);
            Assert.Equal(0x11u, Affinity());
            WindowsDesktop.Exclude(window, false);
            Assert.Equal(0u, Affinity());
        }
        finally { DestroyWindow(window); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    [Fact]
    public void FindsTheDownloadsFolderThatWindowsUses()
    {
        Assert.Equal(0, SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0x4000, 0, out var path)); // KF_FLAG_DONT_VERIFY
        try { Assert.Equal(Marshal.PtrToStringUni(path), new WindowsDesktop().DownloadsFolder, ignoreCase: true); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    /// <summary>The sources are windows that do not exist, so nothing of the screen is read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PicturesHideWindowsOnlyWhileTheyAreTaken(bool cancelled)
    {
        var window = CreateWindowExW(0, "Static", "", 0x80000000, 0, 0, 10, 10, 0, 0, 0, 0); // WS_POPUP, never shown.
        try
        {
            uint Affinity() => GetWindowDisplayAffinity(window, out var value) ? value : 99;
            using var stop = new CancellationTokenSource();
            var gone = new CaptureSource("window:gone", CaptureKind.Window, "Gone", 0);
            var pictures = new WindowsScreenCapture().CaptureSnapshotsAsync([gone, gone], false, new HashSet<nint> { window }, stop.Token);
            Assert.Equal(0x11u, Affinity());
            if (cancelled) stop.Cancel();
            // Only the thread that made the window can destroy it, so this does not await.
            Assert.True(((IAsyncResult)pictures).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)));
            Assert.Equal(cancelled, pictures.IsCanceled);
            if (!cancelled) Assert.Equal(new byte[]?[] { null, null }, pictures.Result);
            Assert.Equal(0u, Affinity());
        }
        finally { DestroyWindow(window); }
    }

    /// <summary>A real chat as Skyreach opens it, with the computer control of Codex and ok-use turned off.</summary>
    [SkippableFact]
    public async Task CodexOperatesAWindow()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_DESKTOP") != "1");
        using var app = new TestApp(Forms);
        await InspectAsync(app);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("skyreach-desktop-");
        try
        {
            await using var host = new CodexMcpHost(presentation: true) { Desktop = Desktop };
            await host.StartAsync();
            await using var server = await CodexAppServer.StartAsync(token, host);
            var events = Channel.CreateUnbounded<(string Method, JsonElement Data)>();
            server.Notified += (name, data) => events.Writer.TryWrite((name, data));
            var config = host.Config();
            DesktopTools.TurnOffOthers(config, (await server.CallAsync("config/read", new { }, token)).Prop("config"));
            var started = await server.CallAsync("thread/start", new
            {
                cwd = folder.FullName, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config,
                developerInstructions = host.Instructions(null)
            }, token);
            var threadId = started.Prop("thread").Str("id");
            host.Bind(threadId);
            var calls = new List<string>();
            var servers = new HashSet<string>();
            var front = await CameToFrontAsync(app, async () =>
            {
                await server.CallAsync("turn/start", new
                {
                    threadId, effort = "low", input = new[] { new { type = "text", text =
                        $"In the window \"{app.Title}\", set the title to Quarterly plan, mark it urgent, choose Blue and save. Tell me what the window shows afterwards." } }
                }, token);
                await foreach (var (method, data) in events.Reader.ReadAllAsync(token))
                {
                    if (data.Str("threadId") != threadId) continue;
                    if (method == "mcpServer/startupStatus/updated") servers.Add(data.Str("name"));
                    if (method == "item/completed" && data.Prop("item") is var item && item.Str("type") is "mcpToolCall" or "commandExecution")
                        calls.Add(item.Str("server") + "." + item.Str("tool"));
                    if (method == "turn/completed") break;
                }
            });
            Assert.DoesNotContain("ok-use", servers);
            var after = await Call("inspect_window", new { window = app.Title, name = "saved" });
            Assert.True(after.Text.Contains("saved Quarterly plan|0|True|Blue"), after.Text + "\n" + string.Join(", ", calls));
            Assert.All(calls, c => Assert.StartsWith("skyreach.", c));
            Assert.False(front);
            Console.WriteLine($"{calls.Count} calls: {string.Join(", ", calls)}");
        }
        finally { folder.Delete(true); }
    }
}
