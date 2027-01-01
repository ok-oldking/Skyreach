using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent2;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The tokens on the entries of the task list, and the tips of the rings with the limits.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task ApiRowsAreScopedToTheOpenSessionAndOmitUnknowns() => Run((_, vm, _) =>
    {
        vm.OnChatNamed("current");
        vm.ReportUsage("current", new(42, 100, 0, 9), null);
        Assert.Equal(["42 / 100", "0%"], vm.ChatFacts!.Items.Skip(5).Select(f => f.Value));
        vm.ReportUsage("other", new(80, 100, 1), null);
        Assert.Equal("0%", vm.ChatFacts!.Items.Last().Value);
        vm.OnChatLeft();
        Assert.Null(vm.ChatFacts);
        vm.OnChatNamed("other");
        vm.ReportUsage("other", new(), null);
        Assert.Equal(5, vm.ChatFacts!.Items.Count);
        Assert.Equal("Codex · High", OverlayViewModel.TaskHeading("Codex", "", "High"));
        Assert.Empty(OverlayViewModel.TaskHeading("", ""));
        return Task.CompletedTask;
    });

    [Fact]
    public Task TheTokensOfATaskAreInTheTipOfItsRing() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.ShowTaskList([
                Task_("a", AgentTaskStage.Working) with { Tokens = new(21_000, 160_000, 3_400, AtLeast: true), Usage = new(50, 100, .25m, 0) },
                Task_("b", AgentTaskStage.Completed, ended: true) with { Tokens = new(240_000, 2_100_000, 31_000, AtLeast: true), Usage = new(0, null, null, 1) },
                Task_("c", AgentTaskStage.Completed, ended: true),
                Task_("d", AgentTaskStage.Working),
                Task_("e", AgentTaskStage.Failed, ended: true) with { NeverSent = true }
            ], Now);
            Assert.Equal(["50 / 100", "25%", "0"], vm.Tasks[0].Facts!.Items.Skip(1).Select(f => f.Value));
            Assert.Equal(["0", "1"], vm.Tasks[1].Facts!.Items.Skip(1).Select(f => f.Value));
            // While it runs, every count is only what there is so far.
            Assert.Equal(["184k", "≥2.4M", "–", "", ""], vm.Tasks.Select(t => t.Tokens));
            Assert.Contains("240k new input · 2.1M from cache · 31k output", vm.Tasks[1].Facts!.Note);
            foreach (var width in new[] { 700, 520 })
            foreach (var tab in Enum.GetValues<TaskTab>())
            {
                vm.SelectedTab = tab;
                window.Width = width;
                await Drawn();
                // The entry stays clean. The number is in the tip of its ring. What failed is first, then the active tasks.
                var list = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().ToList();
                Assert.DoesNotContain(list.OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text is "184k" or "≥2.4M" or "–");
                Assert.Equal(vm.VisibleTasks.Select(t => t.Facts?.Text), list.OfType<UsageRing>().Select(r => r.Facts?.Text));
            }
            // The details have no other place for the number, and say nothing about an unknown one.
            Assert.EndsWith(" · 184k", vm.Tasks[0].FullState);
            Assert.Equal(vm.Tasks[2].State + " · " + vm.Tasks[2].FinishedAt, vm.Tasks[2].FullState);
            Assert.Equal(vm.Tasks[3].State, vm.Tasks[3].FullState);
        }
        finally
        {
            // A later change of the language refreshes the list, which a closed window cannot take.
            vm.ShowTaskList([], Now);
            window.Close();
        }

        static async Task Drawn()
        {
            for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public Task TheRingOfATaskShowsTheAccountOfItsAgentAndIgnoresClicks() => Run(async (host, vm, _) =>
    {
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
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working), Task_("b", AgentTaskStage.Working), Task_("c", AgentTaskStage.Working, app: "antigravity"), Task_("d", AgentTaskStage.Working, app: "other")], Now);
            // The ring in the header stays, for the whole conversation.
            Assert.True(vm.ShowChatUsage);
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
                var rings = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("usage") && b.IsEffectivelyVisible).ToList();
                Assert.Equal(3, rings.Count);
                var buttons = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("task")).ToList();
                for (var i = 0; i < rings.Count; i++) RingIsLeftOfTheArrow(rings[i], buttons[i], window);
                // Only the ring. The words are for screen readers and in the tip.
                Assert.All(rings, r => Assert.Empty(r.GetVisualDescendants().OfType<TextBlock>()));
                Assert.StartsWith("Codex account, not a single task", Avalonia.Automation.AutomationProperties.GetName(rings[0]));
                var chat = window.FindControl<UsageRing>("ChatUsageRing")!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
                foreach (var ring in rings.Append(chat))
                {
                    // Nothing looks or works like a button, and a click does not reach the task under it.
                    Assert.Null(ring.FindAncestorOfType<Button>());
                    Assert.Null(ring.Cursor);
                    var height = window.Bounds.Height;
                    var at = ring.TranslatePoint(new Point(15, 15), window)!.Value;
                    window.MouseDown(at, MouseButton.Left);
                    window.MouseUp(at, MouseButton.Left);
                    await Drawn();
                    Assert.Null(vm.OpenTask);
                    Assert.Equal(height, window.Bounds.Height);
                }
                window.MouseMove(new Point(1, 1));
            }
            Assert.True(window.FindControl<UsageRing>("ChatUsageRing")!.IsEffectivelyVisible);
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheRingInTheHeaderTellsAboutTheWholeConversation() => Run(async (host, vm, _) =>
    {
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>> { ["codex"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([]) }) { Now = () => Now };
        var now = DateTime.UtcNow;
        List<string> read = [];
        vm.ReadChatUse = (app, id) =>
        {
            lock (read) read.Add(app + " " + id);
            // Two turns of half an hour, two hours apart.
            return new(new(100_000, 800_000, 100_000), [new(now.AddHours(-3), now.AddHours(-2.5)), new(now.AddMinutes(-30), now)], [id]);
        };
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.TickStatistics(now);
            // The chat has no name yet, so there is nothing to read.
            Assert.Null(vm.ChatFacts);
            Assert.Empty(read);
            vm.OnChatNamed("chat");
            vm.TickStatistics(now);
            for (var until = DateTime.UtcNow.AddSeconds(5); vm.ChatFacts?.Items[0].Value != "1.0M"; await Task.Delay(20)) { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
            Assert.Equal([("Total tokens", "1.0M"), ("Chat tokens", "1.0M"), ("Task tokens", "0"), ("Active time", "1 h 0 min"), ("Tokens per hour", "1.0M")], vm.ChatFacts!.Items.Select(i => (i.Label, i.Value)));
            Assert.Equal(["codex chat"], read);
            // Not again every second.
            vm.TickStatistics(now.AddSeconds(1));
            Assert.Single(read);

            // A reply that Skyreach sees itself counts at once.
            vm.IsReplyPending = true;
            vm.TickStatistics(now.AddMinutes(1));
            vm.TickStatistics(now.AddMinutes(7));
            vm.IsReplyPending = false;
            vm.TickStatistics(now.AddMinutes(8));
            Assert.Equal("1 h 7 min", vm.ChatFacts!.Items[3].Value);

            // A result in the conversation whose task nobody counted.
            vm.PromptTask = new TaskReport("old", "completed", "Fix it", "Codex", "", "", "", "", false);
            vm.TickStatistics(now.AddMinutes(8));
            Assert.Equal(["≥1.0M", "1.0M", "–", "≥1 h 7 min", "≈896k"], vm.ChatFacts!.Items.Select(i => i.Value));

            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
                var header = window.FindControl<UsageRing>("ChatUsageRing")!;
                Assert.True(header.IsEffectivelyVisible);
                Assert.True(header.TranslatePoint(new Point(header.Bounds.Width, 0), window)!.Value.X < width);
                Assert.Same(vm.ChatFacts, header.Facts);
            }
            // Another conversation starts from nothing.
            vm.OnChatLeft();
            Assert.Null(vm.ChatFacts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HeaderUsesTheCurrentAntigravityModelEvenWhenOtherQuotasAreExhausted() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            vm.IsExpanded = true;
            vm.ModelLabel = "Gemini Carbon";
            var now = DateTime.UtcNow;
            vm.ShowMadeUpUsage([
                new("codex", [new("", 300, 0, null)], now),
                new("antigravity", [new("Claude and GPT models", 300, 0, null),
                    new("Gemini Models", 300, 88, null), new("Gemini Models", 10080, 95, null)], now)]);
            window.Show();
            await Drawn();
            var header = window.FindControl<UsageRing>("ChatUsageRing")!;
            var agent = Assert.IsType<UsageAgent>(header.Agent);
            Assert.Equal("antigravity", agent.App);
            Assert.Equal(12, agent.RingUsed);
            Assert.False(agent.RingIsCritical);
            Assert.Equal([false, true, false], agent.Rows.Select(r => r.InRing));
            Assert.Contains("Gemini Models", agent.RingTip);
            vm.ModelLabel = "Model";
            Assert.Equal(12, agent.RingUsed);
            vm.ModelLabel = "GPT-OSS";
            Assert.Equal(100, agent.RingUsed);
            vm.ModelLabel = "Claude";
            Assert.True(agent.RingIsCritical);
            vm.ModelState = new([], "tier:flagship", Current: "Gemini Carbon");
            Assert.Equal(12, agent.RingUsed);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()) with { App = "antigravity" });

    [Fact]
    public void AVeryShortConversationHasNoRate()
    {
        var facts = OverlayViewModel.Facts(new(new(900, 100, 0), null, TimeSpan.FromSeconds(20), false));
        Assert.Equal(["1k", "1k", "0", "under 1 min", "–"], facts.Items.Select(i => i.Value));
        Assert.Equal(["–", "–", "0", "2 h 5 min", "–"], OverlayViewModel.Facts(new(null, null, new TimeSpan(2, 5, 0), false)).Items.Select(i => i.Value));
    }

    // Between the words and the arrow, which ends the button.
    private static void RingIsLeftOfTheArrow(Control ring, Button open, Visual window)
    {
        double Left(Visual v) => v.TranslatePoint(default, window)!.Value.X;
        double Right(Visual v) => Left(v) + v.Bounds.Width;
        // The report card is one button with its arrow. A task has a button for it beside the ring.
        var card = open.Classes.Contains("task") ? open.FindAncestorOfType<Border>()!.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("openTask")) : open;
        // The arrow is turned, so its own corner is not its left.
        var arrow = card.GetVisualDescendants().OfType<PathIcon>().Last();
        var middle = arrow.TranslatePoint(new Point(arrow.Bounds.Width / 2, arrow.Bounds.Height / 2), window)!.Value.X;
        Assert.True(Right(ring) <= middle - arrow.Bounds.Width / 2);
        Assert.InRange(Right(card) - middle, 0, 20);
        Assert.All(open.GetVisualDescendants().Where(v => v is TextBlock && v.IsEffectivelyVisible), t => Assert.True(Right(t) <= Left(ring)));
    }

    [Fact]
    public Task TheReportOfATaskHasTheRingOfItsAgentWithBarsInTheTip() => Run(async (host, vm, _) =>
    {
        List<string> asked = [];
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(string app) => _ =>
        {
            lock (asked) asked.Add(app);
            return Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 70, DateTime.UtcNow.AddHours(1)), new("", 10080, 20, DateTime.UtcNow.AddDays(2))]);
        };
        host.Limits = new(new[] { "codex", "claude", "antigravity" }.ToDictionary(a => a, Answer)) { Now = () => Now };
        TaskReport Report(string id, string app) => new(id, "completed", "Fix it", app, "website", "Fix it", "OK", "", false);
        vm.MadeUpTokens = report => report.Id == "a" ? new(240_000, 2_100_000, 31_000, AtLeast: true) { Cost = 2.54m } : null;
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
            for (var until = DateTime.UtcNow.AddSeconds(5); vm.UsageAgents.Any(a => UsageLimits.ReportsUsage(a.App) && double.IsNaN(a.RingUsed)); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
            // Codex runs the chat.
            Assert.Equal(["antigravity", "claude", "codex"], asked.Order());

            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                await Drawn();
                var cards = window.GetVisualDescendants().OfType<TaskReportCard>().Where(c => c.IsEffectivelyVisible).ToList();
                Assert.Equal(3, cards.Count);
                var rings = cards.Select(c => c.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Classes.Contains("usage") && b.IsVisible)).ToList();
                Assert.Equal(["Claude Code", "Antigravity", null], rings.Select(r => (r?.DataContext as UsageAgent)?.Name));
                RingIsLeftOfTheArrow(rings[0]!, cards[0].GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("report")), window);
                Assert.True(rings[1]!.TranslatePoint(new Point(rings[1]!.Bounds.Width, 0), window)!.Value.X < width);
                Assert.DoesNotContain(cards.SelectMany(c => c.GetVisualDescendants()).OfType<TextBlock>(), t => t.Text is "≥2.4M" or "–");
            }

            Assert.Equal("This task is from before Skyreach kept its count.", vm.ReportFacts(Report("b", "Antigravity"))!.Note);
            await Drawn();
            var ring = window.GetVisualDescendants().OfType<TaskReportCard>().First(c => c.IsEffectivelyVisible).GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("usage"));
            ring.BringIntoView();
            await Drawn();
            window.MouseMove(ring.TranslatePoint(new Point(ring.Bounds.Width / 2, ring.Bounds.Height / 2), window)!.Value, RawInputModifiers.None);
            for (var until = DateTime.UtcNow.AddSeconds(5); !ToolTip.GetIsOpen(ring); await Task.Delay(20)) { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
            await Drawn();
            var tip = Assert.IsType<ToolTip>(ToolTip.GetTip(ring));
            Assert.Equal([30d, 80], tip.GetVisualDescendants().OfType<UsageMeter>().Where(m => m.IsBar).Select(m => m.Used));
            var words = tip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();
            Assert.Contains("Claude Code", words);
            Assert.DoesNotContain("This task", words);
            Assert.Contains("≥2.4M", words);
            Assert.Contains("$2.54", words);
            // Only the agent of the task.
            Assert.DoesNotContain("Codex", words);
            Assert.Contains(words, w => w.Contains("240k new input · 2.1M from cache · 31k output"));
            Assert.Contains("5 hours", words);
            Assert.Contains("30% used · 70% left", words);
            Assert.Contains("Week", words);
            Assert.Contains("80% used · 20% left", words);
            Assert.Equal(2, words.Count(w => w.StartsWith("resets in ")));
            ToolTip.SetIsOpen(ring, false);
        }
        finally
        {
            vm.History.Clear();
            window.Close();
        }

        static async Task Drawn()
        {
            for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
        }
    });

    [Theory]
    [InlineData(0.42, false, false, "$0.42")]
    [InlineData(1.254, false, false, "$1.25")]
    [InlineData(1.254, true, false, "$1.25")]
    [InlineData(1.254, false, true, "$1.25")]
    [InlineData(0.001, false, false, "$0.01")]
    [InlineData(0.001, true, true, "$0.01")]
    [InlineData(1234.5, false, false, "$1,235")]
    [InlineData(null, false, false, "")]
    public void ACostIsShort(double? cost, bool atLeast, bool partly, string text) =>
        Assert.Equal(text, OverlayViewModel.Cost(new(1, 0, 0, atLeast) { Cost = (decimal?)cost, CostAtLeast = partly }));

    private static (string, string) Hour(TokenUse use, double minutes) => OverlayViewModel.Facts(new(use, null, TimeSpan.FromMinutes(minutes), false)).Items[^1] is var last ? (last.Value, last.Cost) : default;

    [Fact]
    public Task TheCostIsBesideTheTokens() => Run((_, vm, _) =>
    {
        var facts = OverlayViewModel.Facts(new(new(900_000, 100_000, 0) { Cost = 3.5m }, new(1_000, 0, 0) { Cost = 0.25m }, TimeSpan.FromHours(1), false));
        Assert.Equal([("1,001,000", "$3.75"), ("1,000,000", "$3.50"), ("1,000", "$0.25"), ("1 h 0 min", ""), ("1.0M", "$3.75")], facts.Items.Select(i => (i.Value, i.Cost)));
        Assert.Contains("Total tokens: 1,001,000 $3.75\nChat tokens: 1,000,000 $3.50\nTask tokens: 1,000 $0.25\n", facts.Text);
        Assert.Contains("Estimated at API prices, not what your subscription charges.\n", facts.Note);
        // The price of an hour has the same time as the tokens of an hour, and there is none without a price or a rate.
        Assert.Equal(("500k", "$1.75"), Hour(new(900_000, 100_000, 0) { Cost = 3.5m }, 120));
        Assert.Equal(("1.0M", ""), Hour(new(900_000, 100_000, 0), 60));
        Assert.Equal(("–", ""), Hour(new(900_000, 100_000, 0) { Cost = 3.5m }, 0.5));
        Assert.Contains("A part has no known price.", OverlayViewModel.Facts(new(new(9, 1, 0) { Cost = 3, CostAtLeast = true }, null, default, false)).Note);
        Assert.Contains("Cost unknown", OverlayViewModel.Facts(new(new(9, 1, 0), null, default, false)).Note);
        vm.ShowTaskList([
            Task_("a", AgentTaskStage.Working) with { Tokens = new(21_000, 160_000, 3_400) { Cost = 0.42m } },
            Task_("b", AgentTaskStage.Working) with { Tokens = new(21_000, 160_000, 3_400) },
            Task_("c", AgentTaskStage.Completed, ended: true) with { Tokens = new(21_000, 160_000, 3_400) }
        ], Now);
        Assert.Equal(["184k · $0.42", "184k", "184k"], vm.Tasks.Select(t => t.Tokens));
        Assert.EndsWith(" · 184k · $0.42", vm.Tasks[0].FullState);
        Assert.Equal(["$0.42", "", ""], vm.Tasks.Select(t => t.Facts!.Items.Single().Cost));
        // While it runs, the model may only be known at the end.
        Assert.Equal([false, false, true], vm.Tasks.Select(t => t.Facts!.Note.Contains("Cost unknown")));
        vm.ShowTaskList([], Now);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task TheTipOfTheHeaderHasAllAgentsBelowEachOther(string language) => Run(async (host, vm, _) =>
    {
        var now = DateTime.UtcNow;
        List<string> asked = [];
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(string app, params UsageLimit[] limits) => _ => { lock (asked) asked.Add(app); return Task.FromResult<IReadOnlyList<UsageLimit>>(limits); };
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = Answer("codex", new("", 300, 70, now.AddHours(2.3)), new("", 10080, 20, now.AddDays(6.9))),
            ["claude"] = _ => throw new AgentError(UsageLimits.NotInstalled),
            ["antigravity"] = Answer("antigravity", new("Gemini Models", 300, 100, null), new("Gemini Models", 10080, 5, now.AddDays(6.9)))
        });
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            vm.ShowMadeUpFacts(new(new(1_240_000, 8_600_000, 96_000) { Cost = 17.21m }, null, TimeSpan.FromHours(2), false));
            foreach (var width in new[] { 700, 520 })
            {
                window.Width = width;
                await Drawn();
                await FirstReading(vm, window.FindControl<UsageRing>("ChatUsageRing")!);
                var ring = window.FindControl<UsageRing>("ChatUsageRing")!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
                window.MouseMove(ring.TranslatePoint(new Point(15, 15), window)!.Value);
                var header = window.FindControl<UsageRing>("ChatUsageRing")!;
                for (var until = DateTime.UtcNow.AddSeconds(5); !header.IsOpen || vm.UsageAgents[2].Rows.Count == 0 || vm.UsageAgents[1].Note.Length == 0 || vm.UsageAgents.Any(a => a.IsReading); await Task.Delay(20))
                { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
                await Drawn();
                var tip = header.Body;
                var texts = tip.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                double Top(string text) => texts.First(t => t.Text == text).TranslatePoint(default, tip)!.Value.Y;
                var main = Skyreach.Core.Localization.Localizer.T("{0} (main chat)", "Codex");
                Assert.Equal(language == "zh" ? "Codex（主会话）" : "Codex (main chat)", main);
                Assert.True(Top("$17.21") < Top(main) && Top(main) < Top("Claude Code") && Top("Claude Code") < Top("Antigravity"));
                // The reason of one without limits is on the line of its name.
                Assert.Equal(Top("Claude Code"), Top(Skyreach.Core.Localization.Localizer.T(UsageLimits.NotInstalled)), 4.0);
                var bars = tip.GetVisualDescendants().OfType<UsageMeter>().Where(m => m.IsBar).ToList();
                Assert.Equal([30d, 80, 0, 95], bars.Select(b => b.Used));
                Assert.Equal([(false, false), (true, false), (false, false), (false, true)], bars.Select(b => (b.Classes.Contains("high"), b.Classes.Contains("critical"))));
                Assert.All(bars, b => Assert.True(b.Bounds.Width > 40));
                // Everything fits: no text is cut, and the tip fits above or below the ring on a small screen.
                Assert.All(texts, t => Assert.DoesNotContain(t.TextLayout.TextLines, l => l.HasCollapsed));
                Assert.InRange(tip.Bounds.Height, 200, 520);
                window.MouseMove(new Point(1, 1));
                header.Close();
            }
            Assert.Equal(["antigravity", "codex"], asked.Order());
        }
        finally
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
            vm.ShowMadeUpFacts(null);
            window.Close();
        }
    });

    [Theory]
    [InlineData("late")] // The popup touches the ring, and the ring hears last that the mouse has left it.
    [InlineData("slow")] // The mouse needs longer than the popup lingers.
    public Task ThePopupOfTheHeaderStaysWhileTheMouseMovesIntoIt(string way) => Run(async (host, vm, _) =>
    {
        host.Limits = new(new[] { "codex", "claude", "antigravity" }.ToDictionary(a => a, _ => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 70, DateTime.UtcNow.AddHours(2))]))));
        PixelPoint mouse = default;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (mouse.X, mouse.Y) };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var header = window.FindControl<UsageRing>("ChatUsageRing")!;
            await FirstReading(vm, header);
            var ring = header.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            void Move(PixelPoint to)
            {
                mouse = to;
                window.MouseMove(window.PointToClient(to));
                Dispatcher.UIThread.RunJobs();
            }
            async Task Wait(int milliseconds)
            {
                for (var until = DateTime.UtcNow.AddMilliseconds(milliseconds); DateTime.UtcNow < until; await Task.Delay(15)) Dispatcher.UIThread.RunJobs();
            }

            Move(ring.PointToScreen(new Point(15, 15)));
            await Until(() => header.IsOpen);
            await Drawn();
            var button = header.Body.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible);
            var target = button.PointToScreen(new Point(10, 10));
            var (top, bottom) = (header.Body.PointToScreen(default), header.Body.PointToScreen(new Point(0, header.Body.Bounds.Height)));
            var (from, below) = (ring.PointToScreen(new Point(15, 15)), top.Y > ring.PointToScreen(default).Y);
            if (way == "late")
            {
                Move(target);
                ring.RaiseEvent(new PointerEventArgs(InputElement.PointerExitedEvent, ring, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0, new PointerPointProperties(), KeyModifiers.None));
            }
            else
            {
                // Beside the ring and away from the popup, then closer in small steps.
                var edge = below ? top.Y : bottom.Y;
                for (var i = 12; i > 0; i--)
                {
                    Move(new PixelPoint(from.X - 60, edge + (below ? -1 : 1) * (2 + 3 * i)));
                    await Wait(100);
                    Assert.True(header.IsOpen);
                }
                Move(target);
            }
            await Wait(900);
            Assert.True(header.IsOpen);
            target = button.PointToScreen(new Point(10, 10));
            Move(target);
            window.MouseDown(window.PointToClient(target), MouseButton.Left);
            window.MouseUp(window.PointToClient(target), MouseButton.Left);
            Assert.Equal("claude", host.Provider.App);
            await Wait(900);
            Assert.True(header.IsOpen);

            // Neither over the ring nor the popup, and not on the way. It lingers, and closes though the mouse goes on.
            var away = window.PointToScreen(new Point(1, window.Bounds.Height - 1));
            Move(away);
            Assert.True(header.IsOpen);
            await Wait(900);
            Assert.False(header.IsOpen);
        }
        finally { window.Close(); }
    });

    private static string[] ShownAccounts(UsageRing header) => header.Body.GetVisualDescendants()
        .OfType<TextBlock>().Where(t => t.DataContext is UsageAgent agent && t.Text == agent.Title)
        .Select(t => ((UsageAgent)t.DataContext!).App).ToArray();

    [Fact]
    public async Task TheHeaderMovesOnlyTheSelectedAccountToTheTop()
    {
        var profile = Directory.CreateTempSubdirectory("skyreach-usage-");
        try
        {
            File.WriteAllText(Path.Combine(profile.CreateSubdirectory(".codex-personal").FullName, "config.toml"), "");
            using var accounts = CodexAccounts.UseForTest(profile.FullName, Path.Combine(profile.FullName, ".codex"));
            await Run(async (host, vm, _) =>
            {
                host.Limits = new(vm.UsageAgents.ToDictionary(a => a.App,
                    _ => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 70, DateTime.UtcNow.AddHours(2))]))));
                var original = vm.UsageAgents.Select(a => a.App).ToArray();
                var window = new OverlayWindow(host, vm) { KeepPosition = true };
                try
                {
                    window.Show();
                    await Drawn();
                    var header = window.FindControl<UsageRing>("ChatUsageRing")!;
                    vm.IsExpanded = true;
                    await FirstReading(vm, header);
                    header.Open();
                    await Drawn();
                    foreach (var app in new[] { "codex@personal", "antigravity", "codex" })
                    {
                        Assert.True(host.SwitchProvider(ChatProviders.All.Single(p => p.App == app)));
                        await Drawn();
                        Assert.True(header.IsOpen);
                        Assert.Equal(app, header.Agent?.App);
                        Assert.Equal(original.Where(a => a != app).Prepend(app), ShownAccounts(header));
                        Assert.Equal(original, vm.UsageAgents.Select(a => a.App));
                    }
                }
                finally { window.Close(); }
            });
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public Task AnotherAgentTakesOverFromThePopupOfTheHeader() => Run(async (host, vm, _) =>
    {
        host.Limits = new(new[] { "codex", "claude", "antigravity" }.ToDictionary(a => a, _ => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 70, DateTime.UtcNow.AddHours(2))]))));
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var header = window.FindControl<UsageRing>("ChatUsageRing")!;
            await FirstReading(vm, header);
            var ring = header.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            Button[] Buttons() => header.Body.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            string[] Offered() => Buttons().Select(b => ((UsageAgent)b.DataContext!).Name).ToArray();
            string[] Titles() => vm.UsageAgents.Select(a => a.Title).ToArray();

            void AssertNightPalette()
            {
                var panel = window.FindControl<Border>("Panel")!;
                var composer = window.FindControl<Border>("Composer")!;
                Assert.Equal(Color.Parse("#FA0E1738"), Assert.IsAssignableFrom<ISolidColorBrush>(header.Body.Background).Color);
                Assert.True(panel.Background is ILinearGradientBrush, $"Unexpected panel background: {panel.Background}");
                var gradient = (ILinearGradientBrush)panel.Background!;
                Assert.Equal([Color.Parse("#F2111C42"), Color.Parse("#F2070E26")], gradient.GradientStops.Select(s => s.Color));
                Assert.Equal(Color.Parse("#CC070E24"), Assert.IsAssignableFrom<ISolidColorBrush>(composer.Background).Color);
            }

            // The mouse opens it, and it closes some time after the mouse has left.
            window.MouseMove(ring.TranslatePoint(new Point(15, 15), window)!.Value);
            await Until(() => header.IsOpen);
            Assert.True(window.KeepFullView());
            Assert.Null(ToolTip.GetTip(ring));
            await Drawn();
            Assert.Equal(["Claude Code", "Antigravity", "DeepSeek Harness"], Offered());
            Assert.Equal(["Codex (main chat)", "Claude Code", "Antigravity", "DeepSeek Harness"], Titles());
            var dsh = vm.UsageAgents.Single(a => a.App == "dsh");
            Assert.Equal("Use DeepSeek Harness for the main chat", dsh.TakeOverLabel);
            await Until(() => dsh.Note == "Quota unknown");
            Assert.Empty(dsh.Rows);
            Assert.True(double.IsNaN(dsh.RingUsed));
            Assert.DoesNotContain("%", dsh.RingTip);
            window.MouseMove(new Point(1, 1));
            Assert.True(header.IsOpen);
            // On its way into the popup, which is a window of its own on a real screen.
            var root = TopLevel.GetTopLevel(header.Body)!;
            var button = Buttons()[0];
            var at = button.TranslatePoint(new Point(10, 10), root)!.Value;
            root.MouseMove(at);
            for (var i = 0; i < 35; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
            Assert.True(header.IsOpen);

            // A reply is under way: nothing changes, and the popup says why.
            vm.IsReplyPending = true;
            root.MouseDown(at, MouseButton.Left);
            root.MouseUp(at, MouseButton.Left);
            Assert.Equal("codex", host.Provider.App);
            Assert.StartsWith("Wait until the reply", vm.TakeOverError);
            await Drawn();
            Assert.Contains(header.Body.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == vm.TakeOverError);
            vm.IsReplyPending = false;

            await Drawn();
            at = Buttons()[0].TranslatePoint(new Point(10, 10), root)!.Value;
            root.MouseDown(at, MouseButton.Left);
            root.MouseUp(at, MouseButton.Left);
            Assert.Equal(("claude", ""), (host.Provider.App, vm.TakeOverError));
            await Drawn();
            Assert.True(header.IsOpen);
            Assert.Equal(["Codex", "Claude Code (main chat)", "Antigravity", "DeepSeek Harness"], Titles());
            Assert.Equal(["claude", "codex", "antigravity", "dsh"], ShownAccounts(header));
            Assert.Equal(["Codex", "Antigravity", "DeepSeek Harness"], Offered());
            AssertNightPalette();
            root.MouseMove(new Point(-50, -50));
            window.MouseMove(new Point(1, 1));
            await Until(() => !header.IsOpen);

            // With the keyboard: Enter opens it on the first button, Enter there switches, and Esc goes back to the ring.
            await Drawn();
            Assert.True(ring.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Until(() => header.IsOpen && Buttons().FirstOrDefault()?.IsFocused == true);
            root = TopLevel.GetTopLevel(header.Body)!;
            root.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            root.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Equal("codex", host.Provider.App);
            await Until(() => Buttons().FirstOrDefault()?.IsFocused == true && Offered()[0] == "Claude Code");
            Assert.True(header.IsOpen);
            AssertNightPalette();
            root.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(header.IsOpen);
            Assert.True(ring.IsFocused);
            vm.TakeOverCommand.Execute(dsh);
            Assert.Same(dsh, vm.ChatUsage);
            Assert.True(dsh.IsMain && vm.ShowChatUsage);
        }
        finally { window.Close(); }

        static async Task Until(Func<bool> done)
        {
            for (var until = DateTime.UtcNow.AddSeconds(5); !done(); await Task.Delay(20)) { Dispatcher.UIThread.RunJobs(); Assert.True(DateTime.UtcNow < until); }
        }
    });

    [Fact]
    public Task AResetTellsHowLongItTakes() => Run((_, _, _) =>
    {
        (string Left, string English, string Chinese)[] cases =
        [
            ("-1.00:00:00", "already reset", "已重置"),
            ("-00:00:01", "already reset", "已重置"),
            ("00:00:00", "already reset", "已重置"),
            ("00:00:01", "resets in < 1m", "不到 1 分钟后重置"),
            ("00:00:59", "resets in < 1m", "不到 1 分钟后重置"),
            ("00:01:00", "resets in 1m", "1 分钟后重置"),
            ("00:59:59", "resets in 59m", "59 分钟后重置"),
            ("01:00:00", "resets in 1h", "1 小时后重置"),
            ("02:15:30", "resets in 2h 15m", "2 小时 15 分钟后重置"),
            ("23:59:59", "resets in 23h 59m", "23 小时 59 分钟后重置"),
            ("1.00:00:00", "resets in 1d", "1 天后重置"),
            ("1.00:59:00", "resets in 1d", "1 天后重置"),
            ("1.03:20:00", "resets in 1d 3h", "1 天 3 小时后重置"),
            ("6.23:59:59", "resets in 6d 23h", "6 天 23 小时后重置")
        ];
        string[] Texts() => cases.Select(c => OverlayViewModel.ResetsIn(TimeSpan.Parse(c.Left, System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        Assert.Equal(cases.Select(c => c.English), Texts());
        try
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("zh");
            Assert.Equal(cases.Select(c => c.Chinese), Texts());
        }
        finally { Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en"); }
        return Task.CompletedTask;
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
    public Task HeaderHoverSharesThePerAgentMinimumWithTasksAndTimer() => Run(async (host, vm, _) =>
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        int calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = async token =>
            {
                if (Interlocked.Increment(ref calls) > 1) await release.Task.WaitAsync(token);
                return [new("", 300, calls == 1 ? 70 : 90, null)];
            }
        }) { Now = () => now };
        var agent = vm.ChatUsage!;
        await host.Limits.ReadAsync(agent.App);
        now = now.AddSeconds(59);
        vm.LookAtUsageCommand.Execute(new[] { agent });
        Assert.Equal(1, calls);
        Assert.Equal(30, agent.RingUsed);
        now = now.AddSeconds(1);
        for (int i = 0; i < 3; i++) vm.LookAtUsageCommand.Execute(new[] { agent });
        await UntilUsageShown(() => calls == 2);
        Assert.Equal(30, agent.RingUsed);
        release.SetResult();
        await UntilUsageShown(() => agent.RingUsed == 10);
        await host.Limits.RefreshAsync(agent.App);
        Assert.Equal(2, calls);
    });

    [Fact]
    public Task TheTipOfTheHeaderAsksAllAgentsAndSaysWhatIsLeft() => Run(async (host, vm, _) =>
    {
        var (asked, failed) = (0, 0);
        var soon = DateTime.UtcNow.AddHours(2);
        Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>> Answer(params UsageLimit[] limits) => _ => { Interlocked.Increment(ref asked); return Task.FromResult<IReadOnlyList<UsageLimit>>(limits); };
        host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = Answer(new("", 300, 68.9, soon), new("", 10080, 0.4, null)),
            ["claude"] = _ => { Interlocked.Increment(ref failed); throw new AgentError(UsageLimits.NotInstalled); },
            ["antigravity"] = Answer(new("Gemini", 300, 100, null), new("Gemini", 10080, 72, soon), new("Others", 0, 50, null))
        });
        Assert.Equal(0, asked);
        vm.LookAtUsageCommand.Execute(vm.UsageAgents);
        await UntilUsageShown(() => vm.UsageAgents.All(a => a.Note.Length > 0 && a.Note != "Reading…"));
        var (codex, claude, antigravity) = (vm.UsageAgents[0], vm.UsageAgents[1], vm.UsageAgents[2]);
        Assert.Equal([("5 hours", "32% used · 68% left"), ("Week", ">99% used · <1% left")], codex.Rows.Select(r => (r.Window, r.Text)));
        Assert.StartsWith("resets in 1h 5", codex.Rows[0].Resets);
        // It goes on without reading again. The tip is not built again for the same words.
        OverlayViewModel.ShowUsage(codex, codex.Limits!, soon.AddMinutes(-7.5));
        var rows = codex.Rows;
        Assert.Equal("resets in 7m", rows[0].Resets);
        OverlayViewModel.ShowUsage(codex, codex.Limits!, soon.AddMinutes(-7.2));
        Assert.Same(rows, codex.Rows);
        Assert.Equal((0, "Not installed"), (claude.Rows.Count, claude.Note));
        Assert.Equal([("Gemini", "5 hours"), ("", "Week"), ("Others", "Limit")], antigravity.Rows.Select(r => (r.Group, r.Window)));
        // Each ring is about the limit of its agent that is used most.
        Assert.Equal((99.6, true), (Math.Round(codex.RingUsed, 1), codex.RingIsCritical));
        Assert.Equal([false, true], codex.Rows.Select(r => r.InRing));
        Assert.StartsWith("Codex account, not a single task\nWeek · >99% used · <1% left\n", codex.RingTip);
        Assert.Equal(double.NaN, claude.RingUsed);
        Assert.Contains("Not installed", claude.RingTip);
        Assert.Equal((28d, false, false), (antigravity.RingUsed, antigravity.RingIsHigh, antigravity.RingIsCritical));
        Assert.Contains("\nGemini · Week · 28% used · 72% left · resets in ", antigravity.RingTip);
        // Opened again soon, it uses what it has.
        vm.LookAtUsageCommand.Execute(vm.UsageAgents);
        await UntilUsageShown(() => vm.UsageAgents.All(a => a.Note != "Reading…"));
        Assert.Equal(2, asked);
        // Also not the one that failed.
        Assert.Equal(1, failed);

        // The window has started again since, so the old number says nothing.
        OverlayViewModel.ShowUsage(codex, new("codex", [new("", 300, 3, soon)], DateTime.UtcNow, UsageLimits.Failed), soon.AddMinutes(1));
        Assert.Equal(("–", "already reset", double.NaN), (codex.Rows[0].Text, codex.Rows[0].Resets, codex.Rows[0].Used));
        Assert.StartsWith("Could not read the limits. As of ", codex.Note);
        Assert.Equal(double.NaN, codex.RingUsed);
    });

    private static async Task UntilUsageShown(Func<bool> shown)
    {
        for (var until = DateTime.UtcNow.AddSeconds(5); !shown(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
    }
}
