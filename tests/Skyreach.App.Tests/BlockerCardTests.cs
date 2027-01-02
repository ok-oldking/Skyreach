using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Phone;

namespace Skyreach.App.Tests;

/// <summary>The card of work that ended without being settled while queued tasks wait for it.</summary>
public partial class CompanionOverlayTests
{
    private static WorkBlocker Holds(bool handled = false) =>
        new([new("4fc95207", "Phone cards", true), new("31924863", "Phone notices", false)], handled, handled ? "" : "Stopped");

    private static AgentTaskView Broken_(string id = "a8bc151b") => Task_(id, AgentTaskStage.Stopped, "Keep raw output out of the chat", problem: "Stopped", ended: true) with
    {
        Requirements = [new(id, "Keep raw output out", "Check the chat")],
        Blocked = "Blocks queued work: Phone cards (4fc95207)", Blocker = Holds(), Submitted = Now.AddHours(-1)
    };

    private static AgentTaskView[] Around() =>
    [
        Task_("draft", AgentTaskStage.Draft, "A draft") with { CanSend = true, Submitted = Now.AddHours(-3) },
        Task_("asks", AgentTaskStage.NeedsUser, "Asks", canStop: true) with { Attention = "Which one?", Submitted = Now.AddHours(-2) },
        Task_("runs", AgentTaskStage.Working, "Runs", canStop: true) with { Submitted = Now.AddHours(-2) },
        Task_("waits", AgentTaskStage.Queued, "Waits") with { Submitted = Now.AddHours(-2), Movable = true, Position = 1, ProjectKey = "p" },
        Task_("fails", AgentTaskStage.Failed, "Fails alone", problem: "It broke", ended: true) with { Submitted = Now.AddHours(-2) }
    ];

    [Fact]
    public Task ABlockerStaysOnTopFromTheWarningThroughTheRepairUntilItIsSettled() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        vm.ShowTaskList(Around(), Now);
        var usual = Ids(vm.VisibleTasks);
        Assert.All(vm.Tasks, t => Assert.False(t.IsBlocker || t.ShowBlockerWarning || t.ShowBlockerProgress));
        var counts = (vm.RunningCount, vm.NeedsCount, vm.QueueCount, vm.CompletedCount);

        vm.ShowTaskList([.. Around(), Broken_()], Now);
        Assert.Equal(["a8bc151b", .. usual], Ids(vm.VisibleTasks));
        var card = vm.VisibleTasks[0];
        Assert.True(card is { ShowBlockerWarning: true, ShowBlockerProgress: false, Mark: TaskMark.Blocked, NeedsUser: true, CanDismiss: true });
        Assert.Equal("blocks 2 tasks · Stopped", card.CardReason);
        Assert.Contains("Phone cards (4fc95207)", card.Detail);
        Assert.Contains("Phone notices (31924863) (indirectly)", card.Detail);
        Assert.Equal(1, card.Detail.Split("4fc95207").Length - 1);
        Assert.Contains("blocks 2 tasks", card.AccessibleName);
        Assert.Single(vm.VisibleTasks, t => t.IsBlocker);

        // The check takes the card over and keeps its place.
        var check = Task_("51c0e79c", AgentTaskStage.Working, "Keep raw output out of the chat", canStop: true) with { Blocker = Holds(handled: true), Submitted = Now };
        vm.ShowTaskList([check, .. Around()], Now);
        Assert.Equal(["51c0e79c", .. usual], Ids(vm.VisibleTasks));
        card = vm.VisibleTasks[0];
        Assert.True(card is { ShowBlockerWarning: false, ShowBlockerProgress: true, NeedsUser: false, CanStop: true });
        Assert.Contains("Resolving · blocks 2 tasks", card.Caption);
        // Only quiet is no question, and a question is one.
        vm.ShowTaskList([check with { Stage = AgentTaskStage.Quiet }, .. Around()], Now);
        Assert.True(vm.VisibleTasks[0].ShowBlockerProgress);
        vm.ShowTaskList([check with { Stage = AgentTaskStage.NeedsUser, Attention = "May I?" }, .. Around()], Now);
        Assert.True(vm.VisibleTasks[0].ShowBlockerWarning);
        Assert.Equal("May I? · blocks 2 tasks", vm.VisibleTasks[0].CardReason);

        // While the check is only queued, the ended card shows that.
        vm.ShowTaskList([.. Around(), Broken_() with { Blocker = Holds(handled: true) }], Now);
        Assert.True(vm.VisibleTasks[0] is { Id: "a8bc151b", ShowBlockerProgress: true, NeedsUser: false });

        vm.ShowTaskList([.. Around(), Task_("51c0e79c", AgentTaskStage.Completed, "Keep raw output out of the chat", ended: true)], Now);
        Assert.Equal(usual, Ids(vm.VisibleTasks));
        Assert.Equal((counts.RunningCount, counts.NeedsCount, counts.QueueCount, counts.CompletedCount + 1), (vm.RunningCount, vm.NeedsCount, vm.QueueCount, vm.CompletedCount));
        return Task.CompletedTask;
    });

    [Fact]
    public Task AFinishedBlockerIsNotFilteredLikeOtherFinishedCards() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var done = Task_("done", AgentTaskStage.Completed, "No word that it is done", ended: true);
        vm.ShowTaskList([done], Now);
        Assert.Empty(vm.VisibleTasks);
        Assert.Single(vm.EndedTasks);
        vm.ShowTaskList([done with { Blocker = new([new("next", "Next", true)], false, "Unfinished changes: one") }], Now);
        var card = Assert.Single(vm.VisibleTasks);
        Assert.Equal("blocks 1 task · Unfinished changes: one", card.CardReason);
        // Clearing the history leaves it alone.
        Assert.Empty(vm.EndedTasks);
        try
        {
            Localizer.Instance.SetLanguage("zh");
            vm.ShowTaskList([Broken_()], Now);
            Assert.Equal("影响 2 项任务 · 已停止", Assert.Single(vm.VisibleTasks).CardReason);
            Assert.Contains("受影响任务：2 项", vm.VisibleTasks[0].Detail);
            Assert.Contains("（间接）", vm.VisibleTasks[0].Detail);
        }
        finally { Localizer.Instance.SetLanguage("en"); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    [InlineData(520, "zh")]
    [InlineData(700, "en")]
    public Task TheBlockerKeepsTheTwoLinesOfOtherCards(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            // Another language reads the list again.
            await Drawn();
            var usual = Around().Where(t => t.Id is "runs" or "waits").ToArray();
            vm.ShowTaskList([Broken_(), .. usual], Now);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var card = list.ContainerFromIndex(0)!;
            var mark = Assert.Single(card.GetVisualDescendants().OfType<TaskBadge>());
            Assert.Equal(TaskMark.Blocked, mark.Mark);
            Assert.DoesNotContain("moving", mark.Classes);
            void Fits(string name)
            {
                var line = card.GetVisualDescendants().OfType<TaskCardLine>().Single();
                var note = (TextBlock)line.Children[4];
                Assert.Contains(Say(language, "影响 2 项任务", "blocks 2 tasks"), note.Text);
                Assert.False(note.TextLayout.TextLines.Single().HasCollapsed, $"{name}: {note.Text} in {note.Bounds.Width}");
                Assert.True(On(note, window).Right <= width && On(mark, window).Left >= 0);
                Assert.InRange(card.Bounds.Height, 1, list.ContainerFromIndex(1)!.Bounds.Height + 8);
                Picture(window, $"blocker-{name}-{width}-{language}");
            }
            Fits("warning");
            vm.ShowTaskList([Broken_() with { Project = "a-project-with-a-long-name" }, .. usual], Now);
            await Drawn();
            Fits("long");
            vm.ShowTaskList([Broken_() with { Blocker = Holds(handled: true) }, .. usual], Now);
            await Drawn();
            Assert.Equal(TaskMark.Recovering, mark.Mark);
            Assert.Equal(!vm.ReducedMotion, mark.Classes.Contains("moving"));
            Fits("progress");
            vm.ShowTaskList([Broken_(), .. usual], Now);
            vm.ReadTask = _ => new("Request", "All of it is in.", true, true);
            vm.ShowTaskCommand.Execute(vm.VisibleTasks[0]);
            await Drawn();
            Picture(window, $"blocker-details-{width}-{language}");
        }
        finally
        {
            window.Close();
            Localizer.Instance.SetLanguage("en");
        }
    });

    [Fact]
    public Task APhoneSeesTheBlockerAndWhoFinishesIt() => Run(async (host, vm, _) =>
    {
        vm.IsExpanded = true;
        await using var board = new BoardFixture(host, vm, action => action());
        async Task<string> Send(string title, string after = "")
        {
            var sent = await board.Agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                { project = board.Claude.Project, app = "claude", message = title, summary = title, dispatch = "immediate", after, acceptance = "Check " + title }), true, default);
            Assert.False(sent.Error, sent.Text);
            vm.RefreshTasks();
            return board.Agents.Snapshot().Single(t => t.Summary == title).Id;
        }
        void Finish(string? problem, string answer)
        {
            var active = board.Claude.Active!;
            board.Claude.Active = new(TaskCreationOptions.RunContinuationsAsynchronously);
            active.SetResult(new(true, problem, answer));
        }
        var first = await Send("First");
        await Until(() => board.Claude.Starts == 1);
        board.Claude.Begun = "c-" + first;
        var second = await Send("Second", first);
        var third = await Send("Third", second);
        var peer = new BoardPeer();
        board.Session.Attach(peer);
        peer.Hello();
        Assert.DoesNotContain("taskVerify", peer.Last("welcome").ToJsonString());
        var phone = new BoardState().Read(peer);
        Assert.All(phone.Tasks.Values, t => Assert.False(t.ContainsKey("blocker")));

        Finish("It broke", "");
        await Until(() => { vm.RefreshTasks(); board.Session.Tick(); return phone.Read(peer).Tasks[first].ContainsKey("blocker"); });
        Assert.Equal(Ids(vm.ActiveTasks), phone.Top);
        Assert.Equal(first, phone.Top[0]);
        var card = phone.Tasks[first];
        var blocker = card["blocker"]!.AsObject();
        Assert.Equal(("needsAttention", 2, "needsUser", true), ((string?)blocker["state"], (int)blocker["count"]!, (string?)card["tab"], (bool)card["needsUser"]!));
        Assert.Null(blocker["canVerify"]);
        // An app from before this still knows the action.
        Assert.Equal("bad_message", peer.Ask("task.action", new() { ["taskId"] = first, ["action"] = "verify" }));
        Assert.Equal("blocks 2 tasks · It broke", (string?)blocker["reason"]);
        Assert.Equal([(second, "Second", true), (third, "Third", false)], blocker["tasks"]!.AsArray().Select(t => ((string)t!["id"]!, (string)t["title"]!, (bool)t["direct"]!)));
        Assert.Contains("Third", (string?)card["detail"]);
        vm.CreateDesk().ClearTasks([first]);
        vm.RefreshTasks();
        Assert.Contains(vm.VisibleTasks, t => t.Id == first);

        var sent = await board.Agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            { project = board.Claude.Project, app = "claude", message = "Repair", summary = "Repair", dispatch = "immediate", continues = first }), true, default);
        Assert.False(sent.Error, sent.Text);
        await Until(() => board.Claude.Starts == 2);
        await Until(() => { vm.RefreshTasks(); board.Session.Tick(); return !phone.Read(peer).Tasks.ContainsKey(first); });
        Assert.Equal(Ids(vm.ActiveTasks), phone.Top);
        Assert.DoesNotContain(first, phone.Top);
        var check = phone.Tasks.Values.Single(t => t.ContainsKey("blocker"));
        Assert.Equal(("recovering", 2), ((string?)check["blocker"]!["state"], (int)check["blocker"]!["count"]!));
        Assert.Equal((string)check["id"]!, vm.VisibleTasks[0].Id);

        Finish(null, "All of it is in.\nSKYREACH: unverified | The list is not checked.");
        await Until(() => { vm.RefreshTasks(); board.Session.Tick(); return board.Claude.Starts == 3 && phone.Read(peer).Tasks.Values.All(t => !t.ContainsKey("blocker")); });
        Assert.DoesNotContain(vm.Tasks, t => t.IsBlocker);
    });
}
