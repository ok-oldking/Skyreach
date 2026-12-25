using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent2;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Input;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The tokens on the entries of the task list, and the panel with the limits.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task TokensAreOnlyANumberOnOneLine() => Run(async (host, vm, _) =>
    {
        if (!Application.Current!.Styles.OfType<Fluent2Theme>().Any()) Application.Current.Styles.Add(new Fluent2Theme());
        var theme = new Avalonia.Markup.Xaml.Styling.StyleInclude((Uri?)null) { Source = new Uri("avares://Skyreach/Styles/Theme.axaml") };
        Application.Current.Styles.Add(theme);
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.TasksOpen = true;
            vm.ShowTaskList([
                Task_("a", AgentTaskStage.Working) with { Tokens = new(21_000, 160_000, 3_400, AtLeast: true) },
                Task_("b", AgentTaskStage.Completed, ended: true) with { Tokens = new(240_000, 2_100_000, 31_000, AtLeast: true) },
                Task_("c", AgentTaskStage.Completed, ended: true),
                Task_("d", AgentTaskStage.Working),
                Task_("e", AgentTaskStage.Failed, ended: true) with { NeverSent = true }
            ], Now);
            // While it runs, every count is only what there is so far.
            Assert.Equal(["184k", "≥2.4M", "–", "", ""], vm.Tasks.Select(t => t.Tokens));
            Assert.Contains("240k new input · 2.1M from cache · 31k output", vm.Tasks[1].TokensTip);
            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                await Drawn();
                var shown = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("tokens") && t.IsEffectivelyVisible).ToList();
                Assert.Equal(["184k", "≥2.4M", "–"], shown.Select(t => t.Text));
                Assert.All(shown, t => Assert.Single(t.TextLayout.TextLines));
            }
            // The details have no other place for the number, and say nothing about an unknown one.
            Assert.EndsWith(" · 184k", vm.Tasks[0].FullState);
            Assert.Equal(vm.Tasks[2].State, vm.Tasks[2].FullState);
            Assert.Equal(vm.Tasks[3].State, vm.Tasks[3].FullState);
        }
        finally
        {
            // A later change of the language refreshes the list, which a closed window cannot take.
            vm.ShowTaskList([], Now);
            window.Close();
            Application.Current.Styles.Remove(theme);
        }

        static async Task Drawn()
        {
            for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public Task TheRingOfATaskShowsTheAccountOfItsAgentAndOpensThePanel() => Run(async (host, vm, _) =>
    {
        AddTheme();
        List<string> asked = [];
        var reset = DateTime.UtcNow.AddHours(1);
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(string app, double left) => _ =>
        {
            lock (asked) asked.Add(app);
            return Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 90, null), new("", 10080, left, reset)]);
        };
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = Answer("codex", 10), ["claude"] = Answer("claude", 50), ["antigravity"] = Answer("antigravity", 25)
        }) { Now = () => Now };
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            // Nobody sees a ring, so nobody is asked.
            vm.IsExpanded = false;
            vm.KeepRingsFresh(Now);
            Assert.Empty(asked);
            vm.IsExpanded = true;
            Assert.True(vm.ShowChatUsage);
            Assert.Equal("Codex", vm.ChatUsage?.Name);
            vm.TasksOpen = true;
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working), Task_("b", AgentTaskStage.Working), Task_("c", AgentTaskStage.Working, app: "antigravity"), Task_("d", AgentTaskStage.Working, app: "other")], Now);
            Assert.False(vm.ShowChatUsage);
            vm.KeepRingsFresh(Now);
            for (var until = DateTime.UtcNow.AddSeconds(5); vm.Tasks.Take(3).Any(t => double.IsNaN(t.Usage!.RingUsed)); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
            // Once for each agent with a task, and not for Claude Code.
            Assert.Equal(["antigravity", "codex"], asked.Order());
            Assert.Equal([90d, 90, 75], vm.Tasks.Take(3).Select(t => t.Usage!.RingUsed));
            Assert.Equal((true, false), (vm.Tasks[0].Usage!.RingIsCritical, vm.Tasks[0].Usage!.RingIsHigh));
            Assert.Equal((false, true), (vm.Tasks[2].Usage!.RingIsCritical, vm.Tasks[2].Usage!.RingIsHigh));
            Assert.Null(vm.Tasks[3].Usage);
            vm.KeepRingsFresh(Now.AddMinutes(9));
            Assert.Equal(2, asked.Count);

            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
                var rings = window.FindControl<ScrollViewer>("TaskList")!.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("usage") && b.IsEffectivelyVisible).ToList();
                Assert.Equal(3, rings.Count);
                Assert.All(rings, r => Assert.True(r.TranslatePoint(new Point(r.Bounds.Width, 0), window)!.Value.X < width));
                // Only the ring. The words are for screen readers and in the tip.
                Assert.All(rings, r => Assert.Empty(r.GetVisualDescendants().OfType<TextBlock>()));
                Assert.StartsWith("Codex account, not a single task", Avalonia.Automation.AutomationProperties.GetName(rings[0]));
                vm.UsageOpen = false;
                rings[0].Command!.Execute(rings[0].CommandParameter);
                Assert.True(vm.UsageOpen);
                Assert.Null(vm.OpenTask);
            }
            // In a panel that has to scroll, the agent of the ring is in view.
            vm.UsageOpen = false;
            vm.ToggleUsageCommand.Execute(vm.Tasks[2].Usage);
            vm.UsageMaxHeight = 120;
            for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<ScrollViewer>("UsagePanel")!.Offset.Y > 0);
            // The list is closed, so the ring of the chat's agent takes over in the header.
            vm.TasksOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<UsageRing>("ChatUsageRing")!.IsEffectivelyVisible);
        }
        finally
        {
            vm.UsageOpen = false;
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheReportOfATaskHasTheRingOfItsAgentWithBarsInTheTip() => Run(async (host, vm, _) =>
    {
        AddTheme();
        List<string> asked = [];
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(string app) => _ =>
        {
            lock (asked) asked.Add(app);
            return Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 70, DateTime.UtcNow.AddHours(1)), new("", 10080, 20, DateTime.UtcNow.AddDays(2))]);
        };
        host.Limits = new(new[] { "codex", "claude", "antigravity" }.ToDictionary(a => a, Answer)) { Now = () => Now };
        TaskReport Report(string id, string app) => new(id, "completed", "Fix it", app, "website", "Fix it", "OK", "", false);
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.Prompt = "Hi";
            // One that can be opened, an old one that cannot, and one that does not name its agent.
            foreach (var report in new[] { Report("a", "Claude Code"), Report("", "Antigravity"), Report("c", "") })
                vm.History.Add(new ChatMessage(ChatMessage.ReportRole, "Task finished") { Task = report });
            vm.KeepRingsFresh(Now);
            for (var until = DateTime.UtcNow.AddSeconds(5); vm.UsageAgents.Any(a => double.IsNaN(a.RingUsed)); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
            // Codex runs the chat.
            Assert.Equal(["antigravity", "claude", "codex"], asked.Order());

            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                await Drawn();
                var cards = window.GetVisualDescendants().OfType<TaskReportCard>().Where(c => c.IsEffectivelyVisible).ToList();
                Assert.Equal(3, cards.Count);
                var rings = cards.Select(c => c.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Classes.Contains("usage") && b.IsVisible)).ToList();
                Assert.Equal(["Claude Code", "Antigravity", null], rings.Select(r => (r?.DataContext as UsageAgent)?.Name));
                Assert.All(rings.Take(2), r => Assert.True(r!.TranslatePoint(new Point(r!.Bounds.Width, 0), window)!.Value.X < width));
                // It opens the panel and not the result.
                rings[0]!.Command!.Execute(rings[0]!.CommandParameter);
                Assert.True(vm.UsageOpen);
                Assert.Null(vm.OpenTask);
                vm.UsageOpen = false;
            }

            await Drawn();
            var ring = window.GetVisualDescendants().OfType<TaskReportCard>().First(c => c.IsEffectivelyVisible).GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("usage"));
            ring.BringIntoView();
            await Drawn();
            window.MouseMove(ring.TranslatePoint(new Point(ring.Bounds.Width / 2, ring.Bounds.Height / 2), window)!.Value, RawInputModifiers.None);
            for (var until = DateTime.UtcNow.AddSeconds(5); !ToolTip.GetIsOpen(ring); await Task.Delay(20)) { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
            await Drawn();
            var tip = Assert.IsType<ToolTip>(ToolTip.GetTip(ring));
            Assert.Equal([30d, 80], tip.GetVisualDescendants().OfType<UsageMeter>().Where(m => m.IsBar).Select(m => m.Used));
            var words = tip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();
            Assert.Contains("Claude Code", words);
            Assert.Contains("5 hours", words);
            Assert.Contains("30% used · 70% left", words);
            Assert.Contains("Week", words);
            Assert.Contains("80% used · 20% left", words);
            Assert.Equal(2, words.Count(w => w.StartsWith("resets ")));
            ToolTip.SetIsOpen(ring, false);
        }
        finally
        {
            vm.UsageOpen = false;
            vm.History.Clear();
            window.Close();
        }

        static async Task Drawn()
        {
            for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
        }
    });

    [Theory]
    [InlineData(100, "0", "100")]
    [InlineData(99.6, "1", "99")]
    [InlineData(36, "64", "36")]
    [InlineData(0.4, ">99", "<1")]
    [InlineData(0, "100", "0")]
    public void UsedAndLeftMakeAHundred(double left, string used, string rest) => Assert.Equal((used, rest), (OverlayViewModel.PercentUsed(left), OverlayViewModel.Percent(left)));

    [Theory]
    [InlineData(999, "999")]
    [InlineData(1_000, "1k")]
    [InlineData(9_949, "9.9k")]
    [InlineData(9_950, "10k")]
    [InlineData(999_499, "999k")]
    [InlineData(999_500, "1.0M")]
    [InlineData(12_400_000, "12M")]
    public void TokensAreShort(long number, string text) => Assert.Equal(text, OverlayViewModel.Short(number));

    [Fact]
    public Task ThePanelAsksWhenItOpensAndSaysWhatIsLeft() => Run(async (host, vm, _) =>
    {
        var asked = 0;
        var soon = DateTime.UtcNow.AddHours(2);
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(params UsageLimit[] limits) => _ => { Interlocked.Increment(ref asked); return Task.FromResult<IReadOnlyList<UsageLimit>>(limits); };
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = Answer(new("", 300, 68.9, soon), new("", 10080, 0.4, null)),
            ["claude"] = _ => throw new AgentError(UsageLimits.NotInstalled),
            ["antigravity"] = Answer(new("Gemini", 300, 100, null), new("Gemini", 10080, 72, soon), new("Others", 0, 50, null))
        });
        Assert.Equal(0, asked);
        vm.CompanionOpen = true;
        vm.UsageOpen = true;
        Assert.False(vm.CompanionOpen);
        await UntilShown(() => vm.UsageAgents.All(a => a.Note.Length > 0 && a.Note != "Reading…"));
        var (codex, claude, antigravity) = (vm.UsageAgents[0], vm.UsageAgents[1], vm.UsageAgents[2]);
        Assert.Equal([("5 hours", "32% used · 68% left"), ("Week", ">99% used · <1% left")], codex.Rows.Select(r => (r.Window, r.Text)));
        Assert.StartsWith("resets ", codex.Rows[0].Resets);
        Assert.Equal((0, "Not installed"), (claude.Rows.Count, claude.Note));
        Assert.Equal([("Gemini", "5 hours"), ("", "Week"), ("Others", "Limit")], antigravity.Rows.Select(r => (r.Group, r.Window)));
        // Each ring is about the limit of its agent that is used most.
        Assert.Equal((99.6, true), (Math.Round(codex.RingUsed, 1), codex.RingIsCritical));
        Assert.Equal([false, true], codex.Rows.Select(r => r.InRing));
        Assert.StartsWith("Codex account, not a single task\nWeek · >99% used · <1% left\n", codex.RingTip);
        Assert.Equal(double.NaN, claude.RingUsed);
        Assert.Contains("Not installed", claude.RingTip);
        Assert.Equal((50d, false, false), (antigravity.RingUsed, antigravity.RingIsHigh, antigravity.RingIsCritical));
        Assert.Contains("\nOthers · Limit · 50% used · 50% left\n", antigravity.RingTip);
        // Opened again soon, it uses what it has.
        vm.UsageOpen = false;
        vm.UsageOpen = true;
        await UntilShown(() => vm.UsageAgents.All(a => a.Note != "Reading…"));
        Assert.Equal(2, asked);
        await vm.RefreshUsageCommand.ExecuteAsync(null);
        Assert.Equal(4, asked);
        vm.CompanionOpen = true;
        Assert.False(vm.UsageOpen);

        // The window has started again since, so the old number says nothing.
        OverlayViewModel.ShowUsage(codex, new("codex", [new("", 300, 3, soon)], DateTime.UtcNow, UsageLimits.Failed), soon.AddMinutes(1));
        Assert.Equal(("–", "has started again", double.NaN), (codex.Rows[0].Text, codex.Rows[0].Resets, codex.Rows[0].Used));
        Assert.StartsWith("Could not read the limits. As of ", codex.Note);
        Assert.Equal(double.NaN, codex.RingUsed);

        static async Task UntilShown(Func<bool> shown)
        {
            for (var until = DateTime.UtcNow.AddSeconds(5); !shown(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
        }
    });
}
