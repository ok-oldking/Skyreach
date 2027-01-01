using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Tests;

namespace Skyreach.App.Tests;

/// <summary>An officially announced global reset in the tips of the rings, with the website that it comes from.</summary>
public partial class CompanionOverlayTests
{
    private static async Task Shown(Func<bool> done)
    {
        for (var until = DateTime.UtcNow.AddSeconds(5); !done(); await Task.Delay(20)) { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
        await Drawn();
    }

    /// <summary>A ring comes up with its first reading, which the open view asks for by itself.</summary>
    private static async Task FirstReading(OverlayViewModel vm, UsageRing ring)
    {
        vm.KeepRingsFresh(DateTime.UtcNow);
        await Shown(() => ring.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage")).IsEffectivelyVisible);
    }

    /// <summary>What a ring and its tip say.</summary>
    private static (string Rows, string Note, string Ring, double Used, GlobalReset? Reset) Says(UsageAgent agent) => (string.Join("\n", agent.Rows), agent.Note, agent.RingTip, agent.RingUsed, agent.GlobalReset);

    /// <summary>What it says at that time when nobody announced anything.</summary>
    private static (string, string, string, double, GlobalReset?) Usually(AgentLimits limits, DateTime now)
    {
        var agent = new UsageAgent("codex", "Codex");
        OverlayViewModel.ShowUsage(agent, limits, now);
        Assert.DoesNotContain(agent.Rows, r => r.IsGlobal);
        return Says(agent);
    }

    private static UsageLimits LimitsOf(Dictionary<string, UsageLimit[]> limits) => new(limits.ToDictionary(l => l.Key, l => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ => Task.FromResult<IReadOnlyList<UsageLimit>>(l.Value))));

    private Task WithDesktop(Func<Skyreach.App.Services.AppHost, OverlayViewModel, FakeDesktop, Task> test)
    {
        var desktop = (FakeDesktop)DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run((host, vm, _) => test(host, vm, desktop), services => { desktop.Real = services.Desktop; return services with { Desktop = (IDesktopIntegration)(object)desktop }; });
    }

    [Theory]
    [InlineData("en", "resets in 2h 18m", "resets in 5d 12h", "global reset in 23h 12m", "global reset in 12m", "Source: codex-resets.com")]
    [InlineData("zh", "2 小时 18 分钟后重置", "5 天 12 小时后重置", "23 小时 12 分钟后全局重置", "12 分钟后全局重置", "来源： codex-resets.com")]
    public Task ALimitThatResetsLaterShowsTheTimeOfTheGlobalReset(string language, string earlier, string later, string global, string soon, string source) => Run((_, vm, _) =>
    {
        Localizer.Instance.SetLanguage(language);
        try
        {
            var codex = vm.UsageAgents[0];
            AgentLimits limits = new("codex", [new("", 300, 70, Now.AddMinutes(138)), new("", 10080, 20, Now.AddDays(5.5)), new("Other", 1440, 50, null)], Now);
            GlobalReset reset = new(Now.AddMinutes(23 * 60 + 12), GlobalResets.Site, GlobalResets.Url);
            void Show(int minutes) => OverlayViewModel.ShowUsage(codex, limits, Now.AddMinutes(minutes));
            Show(0);
            Assert.Equal([earlier, later, ""], codex.Rows.Select(r => r.Resets));
            Assert.Equal(Usually(limits, Now), Says(codex));

            codex.Announced = reset;
            Show(0);
            // One that resets earlier by itself keeps its time, and nobody knows whether one without a time resets later.
            Assert.Equal([(earlier, false), (global, true), ("", false)], codex.Rows.Select(r => (r.Resets, r.IsGlobal)));
            Assert.Same(reset, codex.GlobalReset);
            // The ring is about the week. Its words for screen readers have the mark and the source too.
            Assert.Contains($" · {global}\n", codex.RingTip);
            Assert.EndsWith(source, codex.RingTip);
            // Tasks that wait for a limit still see the time of the provider.
            Assert.Equal(Now.AddDays(5.5), codex.Limits!.Limits[1].Resets);
            Show(23 * 60);
            Assert.Equal((soon, true), (codex.Rows[1].Resets, codex.Rows[1].IsGlobal));

            // Its time has passed.
            foreach (var minutes in new[] { 23 * 60 + 12, 30 * 60 })
            {
                Show(minutes);
                Assert.Equal(Usually(limits, Now.AddMinutes(minutes)), Says(codex));
                Assert.Null(codex.GlobalReset);
            }
            // Every limit resets earlier by itself, or at the same time.
            foreach (var minutes in new[] { 138, 300, 11 * 720 })
            {
                codex.Announced = reset with { At = Now.AddMinutes(minutes) };
                AgentLimits early = new("codex", limits.Limits.Where(l => l.Resets == null || l.Resets <= codex.Announced.At).ToList(), Now);
                OverlayViewModel.ShowUsage(codex, early, Now);
                Assert.Equal(Usually(early, Now), Says(codex));
            }
        }
        finally { Localizer.Instance.SetLanguage("en"); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true, true, "global reset in 20h")]
    [InlineData(false, true, "resets in 5d")]
    [InlineData(true, false, "")]
    public Task CodexAccountsShareOnlyTheAnnouncement(bool announced, bool personalHasTime, string personalWeek) => Run(async (host, vm, _) =>
    {
        var profile = Skyreach.Core.AppPaths.ConfigDirectory;
        var home = Directory.CreateDirectory(Path.Combine(profile, ".codex-personal"));
        File.WriteAllText(Path.Combine(home.FullName, "config.toml"), "");
        using var accounts = CodexAccounts.UseForTest(profile, Path.Combine(profile, ".codex"));
        var codex = vm.ChatUsage!;
        var personal = new UsageAgent("codex@personal", "Codex (personal)");
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var at = now.AddHours(20).UtcDateTime;
        var site = new ResetSite(announced ? ResetSite.At(at) : ResetSite.Without("nothing", at));
        host.GlobalResets = new(new HttpClient(site));
        host.Limits = new UsageLimits((app, _) =>
        {
            var main = app == "codex";
            var primary = new { usedPercent = main ? 5 : 15, windowDurationMins = 300, resetsAt = now.AddHours(main ? 4 : 3).ToUnixTimeSeconds() };
            long? week = main || personalHasTime ? now.AddDays(main ? 6 : 5).ToUnixTimeSeconds() : null;
            var secondary = new { usedPercent = main ? 31 : 42, windowDurationMins = 10080, resetsAt = week };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { rateLimitsByLimitId = new { codex = new { limitId = "codex", primary, secondary } } }));
        });

        vm.LookAtUsageCommand.Execute(new[] { codex, personal });
        await Shown(() => site.Requests.Count > 0 && !codex.IsReading && !personal.IsReading &&
            (!announced || codex.Announced != null && personal.Announced != null));
        Assert.Single(site.Requests);
        OverlayViewModel.ShowUsage(codex, codex.Limits!, now.UtcDateTime);
        OverlayViewModel.ShowUsage(personal, personal.Limits!, now.UtcDateTime);
        Assert.Equal([5d, 31d], codex.Rows.Select(r => r.Used));
        Assert.Equal([15d, 42d], personal.Rows.Select(r => r.Used));
        Assert.Equal("resets in 4h", codex.Rows[0].Resets);
        Assert.Equal("resets in 3h", personal.Rows[0].Resets);
        Assert.Equal(announced ? "global reset in 20h" : "resets in 6d", codex.Rows[1].Resets);
        Assert.Equal(personalWeek, personal.Rows[1].Resets);
        Assert.Equal(announced && personalHasTime, personal.Rows[1].IsGlobal);
        Assert.Equal(personalHasTime ? now.AddDays(5).UtcDateTime : (DateTime?)null, personal.Limits!.Limits[1].Resets);
    });

    [Theory]
    [InlineData("nothing")]
    [InlineData("forecast")]
    [InlineData("banked")]
    [InlineData("no time")]
    [InlineData("passed")]
    [InlineData("nonsense")]
    [InlineData("error")]
    [InlineData("silent")]
    public Task WithoutAnAnnouncedResetTheDisplayIsAsUsual(string what) => Run(async (host, vm, _) =>
    {
        var now = DateTime.UtcNow;
        var site = new ResetSite(() => what switch
        {
            "passed" => Task.FromResult(ResetSite.Says(ResetSite.At(now.AddMinutes(-1)))),
            "nonsense" => Task.FromResult(ResetSite.Says("<html></html>")),
            "error" => Task.FromResult(ResetSite.Says(ResetSite.At(now.AddHours(20)), System.Net.HttpStatusCode.InternalServerError)),
            "silent" => new TaskCompletionSource<HttpResponseMessage>().Task,
            _ => Task.FromResult(ResetSite.Says(ResetSite.Without(what, now.AddHours(20))))
        });
        host.GlobalResets = new(new HttpClient(site));
        host.Limits = LimitsOf(new() { ["codex"] = [new("", 300, 70, now.AddHours(2)), new("", 10080, 20, now.AddDays(5))], ["claude"] = [new("", 10080, 20, now.AddDays(5))], ["antigravity"] = [] });
        vm.LookAtUsageCommand.Execute(vm.UsageAgents);
        // The limits are there without waiting for the site.
        await Shown(() => site.Requests.Count > 0 && vm.UsageAgents.All(a => a.Note.Length > 0 && !a.IsReading));
        if (what != "silent") Assert.Equal(what == "passed", await host.GlobalResets.ReadAsync("codex") != null);
        await Drawn();
        var codex = vm.UsageAgents[0];
        OverlayViewModel.ShowUsage(codex, codex.Limits!, now);
        Assert.Equal(["resets in 2h", "resets in 5d"], codex.Rows.Select(r => r.Resets));
        Assert.Equal(Usually(codex.Limits!, now), Says(codex));
        Assert.All(vm.UsageAgents, a => Assert.Null(a.GlobalReset));
        // Once, and only for Codex.
        Assert.Single(site.Requests);
    });

    [Fact]
    public Task NobodyIsAskedAboutAResetWithoutLimitsToShow() => Run(async (host, vm, _) =>
    {
        var site = new ResetSite(ResetSite.At(DateTime.UtcNow.AddHours(20)));
        host.GlobalResets = new(new HttpClient(site));
        host.Limits = new(new[] { "codex", "claude", "antigravity" }.ToDictionary(a => a, _ => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ => throw new AgentError(UsageLimits.NotInstalled))));
        vm.LookAtUsageCommand.Execute(vm.UsageAgents);
        await Shown(() => vm.UsageAgents.All(a => a.Note == (a.App == "dsh" ? "Quota unknown" : "Not installed")));
        Assert.Empty(site.Requests);
    });

    [Theory]
    [InlineData("en", @"^global reset in 23h 5\dm$", "A global reset was officially announced.", "Source:")]
    [InlineData("zh", @"^23 小时 5\d 分钟后全局重置$", "官方已宣布全局重置。", "来源：")]
    public Task ThePopupOfTheHeaderMarksTheGlobalResetAndOpensItsSource(string language, string reset, string announced, string source) => WithDesktop(async (host, vm, desktop) =>
    {
        var now = DateTime.UtcNow;
        UsageLimit[] limits = [new("", 300, 70, now.AddHours(2.3)), new("", 10080, 20, now.AddDays(6.9))];
        host.Limits = LimitsOf(new() { ["codex"] = limits, ["claude"] = limits, ["antigravity"] = [new("Gemini Models", 300, 100, null), new("Gemini Models", 10080, 5, now.AddDays(6.9))] });
        host.GlobalResets = new(new HttpClient(new ResetSite(ResetSite.At(now.AddHours(23.99)))));
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            var header = window.FindControl<UsageRing>("ChatUsageRing")!;
            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                vm.ShowMadeUpFacts(new(new(1_240_000, 8_600_000, 96_000) { Cost = 17.21m }, null, TimeSpan.FromHours(2), false));
                await Drawn();
                await FirstReading(vm, header);
                var ring = header.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
                window.MouseMove(ring.TranslatePoint(new Point(15, 15), window)!.Value);
                await Shown(() => header.IsOpen && vm.UsageAgents[0].GlobalReset != null && vm.UsageAgents.All(a => (a.App == "dsh" || a.Rows.Count > 0) && !a.IsReading));
                var popup = header.Body;
                var texts = popup.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                double Top(Visual text) => text.TranslatePoint(default, popup)!.Value.Y;
                double Right(Visual text) => text.TranslatePoint(new Point(text.Bounds.Width, 0), popup)!.Value.X;
                // Only the week of Codex is marked, and only Codex has the note and the source below its limits.
                var mark = Assert.Single(texts, t => System.Text.RegularExpressions.Regex.IsMatch(t.Text!, reset));
                var usual = texts.Where(t => t.Text == vm.UsageAgents[1].Rows[1].Resets).ToList();
                Assert.Equal(2, usual.Count);
                Assert.Equal(Color.Parse("#4CC9F0"), Assert.IsAssignableFrom<ISolidColorBrush>(mark.Foreground).Color);
                Assert.NotEqual(mark.Foreground, usual[0].Foreground);
                var note = Assert.Single(texts, t => t.Text!.StartsWith(announced));
                var from = Assert.Single(texts, t => t.Text == source);
                var site = Assert.Single(texts, t => t.Text == "codex-resets.com");
                Assert.True(Top(mark) < Top(note) && Top(note) < Top(from) && Top(from) < Top(texts.First(t => t.Text == "Claude Code")));
                Assert.Equal(Top(from), Top(site), 1.0);
                // All times end at the same edge, all bars have the same width, and no text is cut.
                Assert.All(usual, t => Assert.Equal(Right(mark), Right(t), 0.5));
                Assert.Single(popup.GetVisualDescendants().OfType<UsageMeter>().Where(m => m.IsBar).Select(m => Math.Round(m.Bounds.Width)).Distinct());
                Assert.All(texts, t => Assert.DoesNotContain(t.TextLayout.TextLines, l => l.HasCollapsed));
                Assert.InRange(popup.Bounds.Height, 200, 560);

                // The link opens the site, and the main chat keeps its agent. Here the popup ends with the window, so it gets shorter for this.
                vm.ShowMadeUpFacts(null);
                await Drawn();
                var root = TopLevel.GetTopLevel(popup)!;
                var at = site.TranslatePoint(new Point(site.Bounds.Width / 2, site.Bounds.Height / 2), root)!.Value;
                root.MouseMove(at);
                desktop.Opened.Clear();
                root.MouseDown(at, MouseButton.Left);
                root.MouseUp(at, MouseButton.Left);
                Assert.Equal(["https://codex-resets.com"], desktop.Opened);
                Assert.Equal("codex", host.Provider.App);
                Assert.False(header.IsOpen);
                window.MouseMove(new Point(1, 1));
                await Drawn();
            }

            // The keyboard still starts at the agents, not at the link above them.
            Assert.True(header.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage")).Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Shown(() => header.IsOpen && header.Body.IsKeyboardFocusWithin);
            Assert.True(header.Body.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("takeOver") && b.IsEffectivelyVisible).IsFocused);
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            vm.ShowMadeUpFacts(null);
            window.Close();
        }
        Assert.Null(UsageRing.Current);
    });

    [Theory]
    [InlineData("en", "global reset in 23h 59m", "A global reset was officially announced.", "resets in 6d 21h")]
    [InlineData("zh", "23 小时 59 分钟后全局重置", "官方已宣布全局重置。", "6 天 21 小时后重置")]
    public Task TheTipOfATaskLetsTheMouseInWhileItHasALink(string language, string reset, string announced, string usual) => WithDesktop(async (host, vm, desktop) =>
    {
        var now = DateTime.UtcNow;
        host.Limits = LimitsOf(new() { ["codex"] = [new("", 300, 70, now.AddHours(2.3)), new("", 10080, 20, now.AddDays(6.9))], ["claude"] = [new("", 10080, 20, now.AddDays(6.9))] });
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        host.GlobalResets = new(new HttpClient(new ResetSite(() => answer.Task)));
        PixelPoint mouse = default;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (mouse.X, mouse.Y) };
        try
        {
            Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            // The new language reads the task list again.
            await Drawn();
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working), Task_("b", AgentTaskStage.Working, app: "claude")], Now);
            await Drawn();
            var usages = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<UsageRing>().Where(r => r.IsEffectivelyVisible).ToList();
            Assert.Equal(["Codex", "Claude Code"], usages.Select(r => r.Agent!.Name));
            var usage = usages[0];
            await FirstReading(vm, usage);
            Border Ring(UsageRing of) => of.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            var ring = Ring(usage);
            void Move(PixelPoint to)
            {
                mouse = to;
                window.MouseMove(window.PointToClient(to));
                Dispatcher.UIThread.RunJobs();
            }

            // As usual while the site has not answered: a tip that only shows.
            Move(ring.PointToScreen(new Point(15, 15)));
            await Shown(() => ToolTip.GetIsOpen(ring) && usage.Agent!.Rows.Count == 2);
            Assert.Equal((false, true), (usage.IsOpen, ring.Focusable));
            // The announcement comes while it is open, so a popup with the link takes its place.
            answer.SetResult(ResetSite.Says(ResetSite.At(now.AddHours(23.99))));
            await Shown(() => usage.IsOpen);
            Assert.False(ToolTip.GetIsOpen(ring));
            Assert.Null(ToolTip.GetTip(ring));
            Assert.True(window.KeepFullView());
            List<TextBlock> Texts() => usage.Body.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
            Assert.Single(Texts(), t => t.Text!.StartsWith(announced));
            // Both windows are used up and would reset later: the longest words that there are, and they fit.
            var limits = usage.Agent!.Limits!;
            OverlayViewModel.ShowUsage(usage.Agent, new("codex", [new("", 300, 0.4, now.AddDays(2)), new("", 10080, 0.4, now.AddDays(6))], now), now);
            await Drawn();
            Assert.Equal(2, Texts().Count(t => t.Text == reset));
            Assert.All(Texts(), t => Assert.DoesNotContain(t.TextLayout.TextLines, l => l.HasCollapsed));
            OverlayViewModel.ShowUsage(usage.Agent, limits, now);
            await Drawn();
            Assert.Single(Texts(), t => t.Text == reset);

            // It stays while the mouse goes to the link, and the click does not reach the task under it.
            var link = usage.Body.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible);
            var target = link.PointToScreen(new Point(link.Bounds.Width / 2, link.Bounds.Height / 2));
            Move(target);
            for (var until = DateTime.UtcNow.AddMilliseconds(700); DateTime.UtcNow < until; await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
            Assert.True(usage.IsOpen);
            window.MouseDown(window.PointToClient(target), MouseButton.Left);
            window.MouseUp(window.PointToClient(target), MouseButton.Left);
            Assert.Equal(["https://codex-resets.com"], desktop.Opened);
            Assert.False(usage.IsOpen);
            Assert.Null(vm.OpenTask);

            // The ring of an agent without an announcement still has its tip, and there is only one popup.
            Move(new PixelPoint(window.Position.X + 1, window.Position.Y + 1));
            usage.Open();
            Assert.Same(usage, UsageRing.Current);
            var other = Ring(usages[1]);
            Assert.IsType<ToolTip>(ToolTip.GetTip(other));
            window.FindControl<UsageRing>("ChatUsageRing")!.Open();
            Assert.False(usage.IsOpen);
            UsageRing.Current!.Close();

            // With the keyboard: Enter goes to the link, and Enter there opens the site.
            Assert.True(ring.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Shown(() => usage.IsOpen && usage.Body.IsKeyboardFocusWithin);
            var root = TopLevel.GetTopLevel(usage.Body)!;
            root.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            root.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Equal(2, desktop.Opened.Count);
            Assert.False(usage.IsOpen);

            // The task goes away under its open popup. Nothing may keep the overlay open for it afterwards.
            usage.Open();
            Assert.True(window.KeepFullView());
            vm.ShowTaskList([], Now);
            await Drawn();
            Assert.Equal((false, false), (usage.IsOpen, window.KeepFullView()));
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working)], Now);
            await Drawn();
            usage = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<UsageRing>().Single(r => r.IsEffectivelyVisible);
            ring = Ring(usage);

            // Once it is over, it is a tip again.
            host.GlobalResets = new(new HttpClient(new ResetSite(ResetSite.Without("nothing", now))));
            vm.LookAtUsageCommand.Execute(vm.UsageAgents);
            await Shown(() => usage.Agent!.GlobalReset == null);
            Assert.True(ring.Focus(NavigationMethod.Tab));
            await Shown(() => ToolTip.GetIsOpen(ring));
            Assert.False(usage.IsOpen);
            var tip = Assert.IsType<ToolTip>(ToolTip.GetTip(ring));
            Move(ring.PointToScreen(new Point(15, 15)));
            await Shown(() => ToolTip.GetIsOpen(ring));
            Assert.Contains(tip.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == usual);
            Assert.DoesNotContain(tip.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible);
            ToolTip.SetIsOpen(ring, false);
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            vm.ShowTaskList([], Now);
            window.Close();
        }
        Assert.Null(UsageRing.Current);
    });
}
