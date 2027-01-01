using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using SkiaSharp;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Skyreach's chat sees Skyreach's own overlay and settings window when the user asks about them, and nothing else through this.</summary>
public partial class CompanionOverlayTests
{
    private static Task<ToolResult> SeeOwn(OverlayViewModel vm, string window, bool mayChange = true) =>
        vm.Control.CallAsync(AppTools.View, JsonSerializer.SerializeToElement(new { window }), mayChange, CancellationToken.None);

    [Fact]
    public Task TheChatGetsAReadablePictureOfTheOverlayThroughItsTools() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        vm.Control.OwnWindow = view => view == AppTools.OverlayView ? window : null;
        await using var server = new CodexMcpHost { App = vm.Control };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<JsonElement> Tool(string name, object arguments)
        {
            var answer = await client.PostAsJsonAsync(server.Url, new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments, _meta = new { threadId = "chat" } } });
            return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
        }
        try
        {
            await server.StartAsync();
            server.Bind("chat");
            var start = new System.Diagnostics.ProcessStartInfo();
            server.ConfigureProcess(start);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", start.Environment["SKYREACH_MCP_KEY"]!);

            // As an agent does it: the rules of the group first, then the tool with their code.
            var rules = (await Tool("more_tools", new { group = "settings" })).GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("- view_skyreach: ", rules);
            var guide = Regex.Match(rules, "guide \"(\\w+)\"").Groups[1].Value;
            object See(string view) => new { tool = AppTools.View, arguments = new { window = view }, guide };

            var hidden = await Tool("use_tool", See("overlay"));
            Assert.True(hidden.GetProperty("isError").GetBoolean());
            Assert.Contains("hidden or minimized", hidden.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Single(hidden.GetProperty("content").EnumerateArray());

            window.Show();
            vm.IsExpanded = true;
            vm.ComposerText = "Hello";
            await Drawn();
            var seen = (await Tool("use_tool", See("overlay"))).GetProperty("content");
            var text = seen[0].GetProperty("text").GetString()!;
            Assert.Contains("Skyreach's overlay.", text);
            Assert.Equal("image/png", seen[1].GetProperty("mimeType").GetString());
            var png = seen[1].GetProperty("data").GetBytesFromBase64();
            using var picture = SKBitmap.Decode(png);
            // One and a half times the window, and nothing around it.
            Assert.Equal(((int)Math.Ceiling(window.Bounds.Width * 1.5), (int)Math.Ceiling(window.Bounds.Height * 1.5)), (picture.Width, picture.Height));
            Assert.True(picture.Pixels.Distinct().Count() > 200);
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is { Length: > 0 } folder) File.WriteAllBytes(Path.Combine(folder, "own-overlay.png"), png);
            // The place that it tells for an icon is where that button is.
            Assert.True(text.Contains("- Automatic screenshots are on"), text);
            var place = Regex.Match(text, @"- Automatic screenshots are on[^\[]* \[(\d+), (\d+), (\d+), (\d+)\]").Groups.Values.Skip(1).Select(g => int.Parse(g.Value)).ToArray();
            var camera = window.AutoScreenshotsSwitch.TranslatePoint(default, window)!.Value;
            Assert.InRange(place[0], camera.X * 1.5 - 1, camera.X * 1.5 + 1);
            Assert.InRange(place[1], camera.Y * 1.5 - 1, camera.Y * 1.5 + 1);
            // Looking changes nothing.
            Assert.Equal(("Hello", true), (vm.ComposerText, vm.IsExpanded));

            // The result of a task is no question of the user.
            server.IsReport = true;
            Assert.Single((await Tool("use_tool", See("overlay"))).GetProperty("content").EnumerateArray());
        }
        finally { vm.ComposerText = ""; window.Close(); }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task ThePictureOfTheSettingsCoversSecrets() => Run(async (host, vm, _) =>
    {
        var closed = await SeeOwn(vm, "settings");
        Assert.True(closed.Error && closed.Image == null);
        Assert.Contains("not open", closed.Text);
        Assert.True((await SeeOwn(vm, "12345")).Error);

        host.Settings.MirrorCdk = "secret-cdk";
        var window = new SettingsWindow(new SettingsViewModel(host)) { Width = 900, Height = 1400 };
        vm.Control.OwnWindow = view => view == AppTools.SettingsView ? window : null;
        async Task<(ToolResult Result, SKBitmap Picture)> Take(string look)
        {
            await Drawn();
            var result = await SeeOwn(vm, "settings");
            Assert.False(result.Error, result.Text);
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is { Length: > 0 } folder) File.WriteAllBytes(Path.Combine(folder, $"own-{look}.png"), result.Image!);
            return (result, SKBitmap.Decode(result.Image));
        }
        void IsCovered(SKBitmap picture, Control control)
        {
            Assert.True(control.IsEffectivelyVisible);
            var scale = picture.Width / window.Bounds.Width;
            var at = control.TranslatePoint(default, window)!.Value;
            for (var x = 0.1; x < 0.95; x += 0.1)
                for (var y = 0.2; y < 1; y += 0.3)
                {
                    var (px, py) = ((int)((at.X + control.Bounds.Width * x) * scale), (int)((at.Y + control.Bounds.Height * y) * scale));
                    Assert.True(new SKColor(0x80, 0x80, 0x80) == picture.GetPixel(px, py), $"{control.Name} at {px}, {py} of {at} {control.Bounds} x{scale}: {picture.GetPixel(px, py)}");
                }
        }
        try
        {
            window.Show();
            window.ShowPage("shortcuts");
            var (plain, shortcuts) = await Take("settings-shortcuts");
            using (shortcuts) Assert.Contains("page shortcuts", plain.Text);
            Assert.DoesNotContain("Grey areas", plain.Text);

            // Only the Chinese version has the CDK.
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("zh");
            await Drawn();
            var cdk = window.GetLogicalDescendants().OfType<TextBox>().Single(b => b.PasswordChar != '\0' && b.Text == "secret-cdk");
            window.ShowPage("about");
            await Drawn();
            cdk.BringIntoView();
            var (covered, about) = await Take("settings-about");
            using (about) IsCovered(about, cdk);
            Assert.Contains("Grey areas", covered.Text);
            Assert.DoesNotContain("secret-cdk", covered.Text);

            // The code that pairs a phone, as a picture and as text.
            window.ShowPage("phone");
            window.PairingPanel.IsVisible = true;
            await Drawn();
            window.PairingPanel.BringIntoView();
            var (_, pairing) = await Take("settings-pairing");
            using (pairing)
            {
                IsCovered(pairing, window.PairingFrame);
                IsCovered(pairing, window.PairingCodeBox);
            }
        }
        finally { window.Close(); Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en"); }
    }, provider: Fake(new SkilledChat()));

    /// <summary>
    /// The real Claude Code explains a button of the overlay from the picture. Opt in with SKYREACH_CLAUDE=1. It uses a small model and a chat
    /// folder of its own, and removes the chat that it made.
    /// </summary>
    [SkippableFact]
    public async Task ARealAgentLooksAtTheOverlayToHelpTheUser()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("SKYREACH_CLAUDE") == "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("Skyreach-ViewCheck-");
        try
        {
            InstalledAgents.Hidden = false;
            var small = (await ClaudeCli.ModelsAsync(ClaudeCli.Find()!, token)).Models.First(m => m.Id.Contains("haiku")).Id;
            var provider = ChatProviders.ClaudeCode with
            {
                CreateChat = _ =>
                {
                    var chat = new ClaudeCodeBackend(ClaudeSessions.Local(), ClaudeCli.Find, folder: root.FullName);
                    chat.Choose(new(small));
                    return chat;
                }
            };
            await Run(async (host, vm, _) =>
            {
                async Task When(Func<bool> condition) { while (!condition()) await Task.Delay(50, token); }
                host.Store.Update(s => (s.PcControl, s.AgentTasks, s.AutoScreenshots, s.LearnPreferences) = (false, false, false, false));
                host.RefreshChatSettings();
                var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
                var looked = 0;
                vm.Control.OwnWindow = view => { looked++; return view == AppTools.OverlayView ? window : null; };
                try
                {
                    window.Show();
                    vm.IsExpanded = true;
                    vm.Session = null;
                    host.Chat.Start();
                    await When(() => vm.Session != null);
                    vm.ComposerText = "Look at your overlay: which icons are to the left of the Send arrow at the bottom right, and what does the one directly beside it do?";
                    await vm.SendCommand.ExecuteAsync(null);
                    await When(() => !vm.IsReplyPending);
                    Console.WriteLine($"looked {looked} times: {vm.ReplyText} {vm.Status}");
                    Assert.False(vm.StatusIsError, vm.Status);
                    Assert.True(looked > 0);
                    Assert.Matches("(?i)screenshot|camera", vm.ReplyText);
                }
                finally { window.Close(); }
            }, provider: provider);
        }
        finally
        {
            InstalledAgents.Hidden = true;
            // Only what this check made: the name of its temporary folder is new each time.
            var name = string.Concat(root.FullName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
            var chats = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects", name);
            if (Directory.Exists(chats)) Directory.Delete(chats, recursive: true);
            root.Delete(recursive: true);
        }
    }
}
