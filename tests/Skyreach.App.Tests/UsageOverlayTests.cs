using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent2;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The tokens on the entries of the task list, and the panel with the limits.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task TokensMoveIntoTheTextWhenTheOverlayIsNarrow() => Run(async (host, vm, _) =>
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
            Assert.Equal(["184k", "≥ 2.4M", "–", "", ""], vm.Tasks.Select(t => t.Tokens));
            Assert.Contains("240k new input · 2.1M from cache · 31k output", vm.Tasks[1].TokensTip);
            int Beside() => window.GetVisualDescendants().OfType<StackPanel>().Count(p => p.Classes.Contains("tokens") && p.IsEffectivelyVisible);
            window.Width = 700;
            await Drawn();
            Assert.Equal(3, Beside());
            Assert.DoesNotContain("tokens", vm.Tasks[0].StateLine);
            window.Width = 520;
            await Drawn();
            Assert.Equal(0, Beside());
            Assert.EndsWith(" · 184k\u00A0tokens", vm.Tasks[0].StateLine);
            Assert.EndsWith(" · tokens\u00A0unknown", vm.Tasks[2].StateLine);
            Assert.Equal(vm.Tasks[3].State, vm.Tasks[3].StateLine);
            // One that comes now is narrow as well.
            vm.ShowTaskList([Task_("new", AgentTaskStage.Working) with { Tokens = new(1, 1, 1) }], Now);
            Assert.EndsWith("3\u00A0tokens", vm.Tasks[0].StateLine);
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
        Assert.Equal([("5 hours", "68% left"), ("Week", "<1% left")], codex.Rows.Select(r => (r.Window, r.LeftText)));
        Assert.StartsWith("resets ", codex.Rows[0].Resets);
        Assert.Equal((0, "Not installed"), (claude.Rows.Count, claude.Note));
        Assert.Equal([("Gemini", "5 hours"), ("", "Week"), ("Others", "Limit")], antigravity.Rows.Select(r => (r.Group, r.Window)));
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
        Assert.Equal(("–", "has started again", false), (codex.Rows[0].LeftText, codex.Rows[0].Resets, codex.Rows[0].IsKnown));
        Assert.StartsWith("Could not read the limits. As of ", codex.Note);

        static async Task UntilShown(Func<bool> shown)
        {
            for (var until = DateTime.UtcNow.AddSeconds(5); !shown(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until);
        }
    });
}
