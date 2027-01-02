using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The card of a task that waits for its usage limit asks who should do it, and the open action of a continuation goes along with its card.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(360, "zh", true)]
    [InlineData(390, "en", false)]
    [InlineData(520, "zh", false)]
    public Task ACardAtItsUsageLimitOffersAnotherAccountAndWaitsWithoutAnAnswer(int width, string language, bool switches) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        using var state = new TempState();
        using var noOtherCodex = CodexAccounts.UseForTest(state.Directory.CreateSubdirectory("profile").FullName, Path.Combine(state.Directory.FullName, "profile", ".codex"));
        var project = state.Directory.CreateSubdirectory("web").FullName;
        UiFakeOther Agent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (other, antigravity) = (Agent("claude"), Agent("antigravity"));
        var left = new Dictionary<string, double> { ["claude"] = 90, ["antigravity"] = 62, ["codex"] = 0 };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other, antigravity)
        {
            UsageLimits = new(left.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
                Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, left[app], DateTime.UtcNow.AddHours(1))]))))
        };
        host.Agents = agents;
        List<TaskNotice> notices = [];
        agents.TaskNotice += notice => { if (notice.Kind == TaskNoticeKind.WaitingForReset) lock (notices) notices.Add(notice); };
        async Task Send(string message)
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = "claude", message, summary = message, dispatch = "immediate" }), true, default);
            Assert.False(sent.Error, sent.Text);
        }
        await Send("First");
        await Until(() => other.Starts == 1);
        await Send("Second");
        left["claude"] = 0;
        other.Active!.SetResult(new(true, null, "Done\nSKYREACH: done | Done.", ""));
        await Until(() => agents.Snapshot().Any(t => t.Stage == AgentTaskStage.WaitsForReset));
        var id = agents.Snapshot().Single(t => t.Stage == AgentTaskStage.WaitsForReset).Id;
        await Until(() => { lock (notices) return notices.Count == 1; });
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var name = agents.AppName("antigravity");
            var text = OverlayViewModel.FormatTaskNotice(notices[0], DateTime.UtcNow);
            Assert.Contains(S("也可以现在切换到 ", "Or switch now to ") + name, text);
            var row = vm.VisibleTasks.Single(t => t.Id == id);
            Assert.True(row is { OffersSwitch: true, IsPinned: true });
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Button[] Chips(string which) => [.. list.ContainerFromItem(row)!.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains(which))];
            async Task Press(Button button)
            {
                button.BringIntoView();
                await Drawn();
                var at = button.TranslatePoint(default, window)!.Value;
                Assert.True(at.X >= 0 && at.X + button.Bounds.Width <= window.Bounds.Width, $"{at} {button.Bounds}");
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
            }
            // Only the account with quota is there, with what it has left.
            Assert.Equal((name, "62%"), (row.SwitchChoices.Single().Account.Label, row.SwitchChoices.Single().Quota));
            Look(window, $"limit-offer-{width}-{language}");
            await Press(switches ? Chips("switchAtLimit").Single() : Chips("keepWaiting").Single());
            await Until(() => { vm.RefreshTasks(); return !row.OffersSwitch; });
            Assert.Empty(Chips("switchAtLimit"));
            var task = agents.Snapshot().Single(t => t.Id == id);
            Assert.Equal((switches ? "antigravity" : "claude", AgentTaskStage.WaitsForReset), (task.App, task.Stage));
            Assert.Equal(switches, task.ResumeAt <= DateTime.UtcNow);
            Assert.False(row.IsPinned);
            Assert.Equal((1, 0), (other.Starts, antigravity.Starts));
            Assert.Single(notices);
        }
        finally
        {
            antigravity.Active!.TrySetResult(new(true, "Stopped", "", ""));
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    [InlineData(780, "zh")]
    [InlineData(780, "en")]
    public Task EditAtFiveHourLimitOpensAndClosesTheQuotaPicker(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        using var profile = CodexAccounts.UseForTest(state.Directory.CreateSubdirectory("profile").FullName, Path.Combine(state.Directory.FullName, "profile", ".codex"));
        var project = state.Directory.CreateSubdirectory("export").FullName;
        UiFakeOther Agent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (work, other) = (Agent("claude@work"), Agent("claude"));
        var left = new Dictionary<string, double> { [work.App] = 90, [other.App] = 62, ["codex"] = 0 };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, work, other)
        {
            PreferQuota = false,
            UsageLimits = new(left.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
                Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, left[app], DateTime.UtcNow.AddHours(1))]))))
        };
        host.Agents = agents;
        var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = work.App, message = "Finish the export",
            summary = Say(language, "完成导出并验证输出", "Finish and verify the export"), dispatch = "immediate" }), true, default);
        Assert.False(sent.Error, sent.Text);
        await Until(() => work.Starts == 1);
        left[work.App] = 0;
        work.Active!.SetResult(new(true, "You've hit your 5-hour limit. Resets in 1h.", ""));
        await Until(() => agents.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        foreach (var app in left.Keys) await agents.UsageLimits.ReadAsync(app, again: true);
        var held = agents.Snapshot().Single();
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var row = vm.VisibleTasks.Single(t => t.Id == held.Id);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            async Task Press(string? app = null)
            {
                var button = list.ContainerFromItem(row)!.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
                    (app == null ? b.Classes.Contains("editAssignment") : b.Classes.Contains("draftAgent") && b.CommandParameter as string == app));
                button.BringIntoView();
                await Drawn();
                var at = On(button, window);
                Assert.True(at.Left >= 0 && at.Right <= window.Bounds.Width && at.Top >= 0 && at.Bottom <= window.Bounds.Height, at.ToString());
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
            }
            Assert.True(row.CanEdit && !row.OffersSwitch);
            Look(window, $"five-hour-{width}-{language}");
            await Press();
            Assert.True(row.EditingAssignment);
            Assert.Equal([other.App, work.App], row.AgentChoices.Select(c => c.Account.Value));
            Assert.Equal("62%", row.AgentChoices.First().Quota);
            Look(window, $"five-hour-picker-{width}-{language}");
            await Press();
            Assert.False(row.EditingAssignment);
            await Press();
            await Press(work.App);
            Assert.False(row.EditingAssignment);
            Assert.Equal(held.ResumeAt, agents.Snapshot().Single().ResumeAt);
            await Press();
            await Press(other.App);
            Assert.False(row.EditingAssignment);
            Assert.Equal(other.App, agents.Snapshot().Single().App);
            Assert.Equal((1, 0), (work.Starts, other.Starts));
        }
        finally
        {
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });

    [Fact]
    public Task EditGivesAContinuationOfOpenWorkToAnotherAccountAndOnlyItsVerifiedResultSettlesIt() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("web").FullName;
        TaskCompletionSource<RelayResult> Turn() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var (other, work) = (new UiFakeOther(project) { Active = Turn() }, new UiFakeOther(project, "claude@work") { Active = Turn() });
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other, work);
        host.Agents = agents;
        async Task<string> Send(object request, string message)
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(request), true, default);
            Assert.False(sent.Error, sent.Text);
            return agents.Snapshot().Single(t => t.Summary == message).Id;
        }
        async Task<bool> IsOpen(string task) =>
            (await agents.AskAsync(AgentTools.Status, JsonSerializer.SerializeToElement(new { id = task }), true, default)).Text.Contains("\"attention\":\"Apply the color.\"");
        var action = await Send(new { project, app = other.App, message = "Login", summary = "Login", dispatch = "immediate" }, "Login");
        await Until(() => other.Starts == 1);
        var chat = other.Begun = agents.Snapshot().Single(t => t.Id == action).ChatId;
        var turn = other.Active!;
        other.Active = Turn();
        turn.SetResult(new(true, null, "The color is missing.\nSKYREACH: attention | Apply the color.", ""));
        await Until(() => agents.Snapshot().All(t => t.Id != action || t.Stage != AgentTaskStage.Working));
        Assert.True(await IsOpen(action));
        var first = await Send(new { project, app = other.App, message = "First", summary = "First", dispatch = "immediate" }, "First");
        await Until(() => other.Starts == 2);
        var id = await Send(new { chat, continues = action, message = "Finish", summary = "Finish", after = first, acceptance = "The color is applied", dispatch = "immediate" }, "Finish");
        var before = agents.Snapshot().Single(t => t.Id == id);
        var window = Overlay(host, vm, 390, "en");
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var row = vm.VisibleTasks.Single(t => t.Id == id);
            async Task Press(Func<Button, bool> which)
            {
                var button = list.ContainerFromItem(row)!.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && which(b));
                button.BringIntoView();
                await Drawn();
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
            }
            await Press(b => b.Content as string == "Edit");
            Assert.True(row is { EditingAssignment: true, CanChooseAgent: true }, row.AgentNotice);
            Look(window, "handed-action-390-en");
            await Press(b => b.Classes.Contains("draftAgent") && b.CommandParameter as string == work.App);
            Assert.Equal((false, work.App), (row.EditingAssignment, row.App));
            var after = agents.Snapshot().Single(t => t.Id == id);
            Assert.Equal((work.App, before.Position, before.WaitsFor, AgentTaskStage.WaitsForTask), (after.App, after.Position, after.WaitsFor, after.Stage));
            Assert.Equal(before.Requirements, after.Requirements);
            Assert.Equal((2, 0), (other.Starts, work.Starts));
            other.Active!.SetResult(new(true, null, "Done\nSKYREACH: done | Done.", ""));
            await Until(() => work.Starts == 1);
            Assert.Contains("Apply the color.", work.Sent);
            Assert.True(await IsOpen(action));
            work.Active!.SetResult(new(true, null, $"Done\nSKYREACH-CHECK {id} | pass | def456 | Debug | The color test ran\nSKYREACH: done | Verified.", ""));
            await Until(() => agents.Snapshot().All(t => t.Id != id || t.Stage == AgentTaskStage.Completed));
            Assert.False(await IsOpen(action));
            Assert.Equal((2, 1), (other.Starts, work.Starts));
        }
        finally
        {
            other.Active!.TrySetResult(new(true, "Stopped", "", ""));
            work.Active!.TrySetResult(new(true, "Stopped", "", ""));
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });
}
