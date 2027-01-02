using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>What waits for the user is at the top of the one list from its first frame on. The other tasks stay below it.</summary>
public partial class CompanionOverlayTests
{
    /// <summary>Everything that the list has held since then, also between two frames.</summary>
    private sealed class ListRecorder : IDisposable
    {
        private readonly ItemsControl _list;
        public readonly List<string> States = [];
        public ListRecorder(Window window)
        {
            _list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            _list.LayoutUpdated += Drawn;
        }
        private void Drawn(object? sender, EventArgs e) => Add(string.Join(",", _list.GetVisualDescendants().OfType<Border>().Where(b => (b.Classes.Contains("task") || b.Classes.Contains("permission")) && b.IsEffectivelyVisible)
            .Select(b => b.DataContext is ViewModels.TaskItem task ? task.Id : "permission")));
        private void Add(string state) { if (States.LastOrDefault() != state) States.Add(state); }
        /// <summary>The states since the last call. The one that was there before counts only when it came back.</summary>
        public string[] Take()
        {
            var states = States.ToArray();
            States.Clear();
            return states;
        }
        public void Dispose()
        {
            _list.LayoutUpdated -= Drawn;
        }
    }

    private static string[] Rows(ViewModels.OverlayViewModel vm) => [.. vm.ListRows.Select(r => r is ViewModels.TaskItem task ? task.Id : "permission")];

    [Theory]
    [InlineData(390, "zh", false)]
    [InlineData(390, "en", true)]
    [InlineData(360, "zh", true)]
    [InlineData(360, "en", false)]
    [InlineData(700, "en", true)]
    public Task ADraftIsAboveTheWaitingCardsFromItsFirstFrame(int width, string language, bool countdown) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            await Drawn();
            vm.IsExpanded = true;
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            AgentTaskView Card(string id, int position, AgentTaskStage stage = AgentTaskStage.Queued) =>
                Task_(id, stage, Say(language, "任务 ", "Task ") + id, canStop: true) with { ProjectKey = "web", Position = position, Movable = true, Submitted = Now.AddMinutes(position) };
            var (a, b) = (Card("a", 1), Card("b", 2));
            vm.ShowTaskList([a, b], Now);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            using var seen = new ListRecorder(window);
            var confirm = Card("d", 3, AgentTaskStage.Draft) with { CanSend = true, NeverSent = true };
            var counts = confirm with { Stage = AgentTaskStage.PendingDispatch, CountdownLeft = TimeSpan.FromSeconds(30) };
            var draft = countdown ? counts : confirm;

            vm.ShowTaskList([a, b, draft], Now);
            // Before anything is drawn.
            Assert.Equal(["d", "a", "b"], Rows(vm));
            await Drawn();
            Assert.Equal(["d,a,b"], seen.Take());
            Assert.Equal(!countdown, vm.HasPinnedPrompt);
            Look(window, $"draft-view-{(countdown ? "countdown" : "confirm")}-{width}-{language}");
            var container = list.ContainerFromIndex(0);
            var others = vm.VisibleTasks.Skip(1).Select(t => list.ContainerFromItem(t)).ToArray();

            // Later refreshes come in any order, and the countdown begins, stops for the user and becomes a question.
            foreach (var next in new[] { new[] { draft, b, a }, [a, draft with { CountdownLeft = null, DispatchAt = countdown ? Now.AddSeconds(20) : null }, b], [a, b, confirm], [b, a, confirm] })
            {
                vm.ShowTaskList(next, Now);
                await Drawn();
                Assert.Empty(seen.Take().Where(s => s != "d,a,b"));
                Assert.Same(container, list.ContainerFromIndex(0));
            }
            Assert.Equal(others, vm.VisibleTasks.Skip(1).Select(t => list.ContainerFromItem(t)));

            // The queue was changed meanwhile, and the draft was sent.
            vm.ShowTaskList([b with { Position = 1 }, a with { Position = 2 }, Card("d", 3)], Now);
            await Drawn();
            Assert.Equal("b,a,d", seen.Take().Last());
            Assert.False(vm.HasPinnedPrompt);

            vm.ShowTaskList([b with { Position = 1 }, a with { Position = 2 }, draft with { Id = "e" }], Now);
            await Drawn();
            Assert.Equal("e,b,a", seen.Take().Last());
            // It was cancelled.
            vm.ShowTaskList([a, b], Now);
            await Drawn();
            Assert.Equal("a,b", seen.Take().Last());
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AllDraftsAreShownTogetherAndOneThatIsSettledLeavesTheOthersAlone() => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, 520, "en");
        try
        {
            window.Show();
            var rows = Enumerable.Range(1, 8).Select(i => Task_("run" + i, AgentTaskStage.Working, "Work " + i)).ToArray();
            var one = Task_("one", AgentTaskStage.PendingDispatch, "One", canStop: true) with { CanSend = true, CountdownLeft = TimeSpan.FromSeconds(30) };
            var two = one with { Id = "two", Summary = "Two" };
            vm.IsExpanded = false;
            await Drawn();
            // A countdown opens nothing by itself.
            vm.ShowTaskList([.. rows, one], Now);
            await Drawn();
            Assert.False(vm.IsExpanded);
            Assert.DoesNotContain("one", Rows(vm));
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            vm.IsExpanded = true;
            await Drawn();
            string[] work = [.. rows.Select(r => r.Id)];
            Assert.Equal(["one", .. work], Rows(vm));
            vm.ShowTaskList(rows, Now);
            await Drawn();
            var scroll = window.FindControl<TaskRows>("ActiveTaskList")!;
            scroll.Offset = new Vector(0, 120);
            await Drawn();
            Assert.True(scroll.Offset.Y > 50);
            using var seen = new ListRecorder(window);
            vm.ShowTaskList([.. rows, one, two], Now);
            await Drawn();
            // Both can be sent at any moment, so the user sees both.
            string All(params string[] first) => string.Join(",", first.Concat(work));
            Assert.Equal([All("one", "two")], seen.Take());
            Assert.Equal(0, scroll.Offset.Y);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Control Card(string id) => list.ContainerFromItem(vm.VisibleTasks.Single(t => t.Id == id))!;
            var (first, second) = (Card("one"), Card("two"));
            vm.ShowTaskList([.. rows, one, two with { Stage = AgentTaskStage.Draft, CountdownLeft = null }], Now);
            await Drawn();
            // A question does not move the countdown beside it.
            Assert.Empty(seen.Take().Where(s => s != All("one", "two")));
            Assert.Equal((first, second), (Card("one"), Card("two")));
            vm.ShowTaskList([.. rows, one], Now);
            await Drawn();
            Assert.Equal(All("one"), Assert.Single(seen.Take()));
            Assert.Same(first, Card("one"));
            vm.ShowTaskList(rows, Now);
            await Drawn();
            Assert.Equal(All(), Assert.Single(seen.Take()));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ARefreshThatComesByItselfPutsTheDraftOnTopAndKeepsAnOpenQueueEditor() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("web").FullName;
        UiFakeOther Agent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (other, work) = (Agent("claude"), Agent("claude@work"));
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other, work);
        host.Agents = agents;
        async Task<string> Send(string message, string dispatch, string after = "")
        {
            // It comes from another thread, like a call of the chat.
            var sent = await Task.Run(() => agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = other.App, message, summary = message, after, dispatch }), true, default));
            Assert.False(sent.Error, sent.Text);
            return agents.Snapshot().Single(t => t.Summary == message).Id;
        }
        var running = await Send("First", "immediate");
        await Until(() => other.Starts == 1);
        var second = await Send("Second", "immediate", running);
        var third = await Send("Third", "immediate", second);
        var window = Overlay(host, vm, 520, "en");
        // What the overlay does for each change, as soon as it gets to it.
        void Refresh() => Avalonia.Threading.Dispatcher.UIThread.Post(vm.RefreshTasks);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var queue = Ids(vm.VisibleTasks);
            Assert.Equal([running, second, third], queue);
            var edited = vm.VisibleTasks.Single(t => t.Id == second);
            edited.BeginAssignment(agents);
            edited.SelectAssignment(agents, work.App);
            await Drawn();
            agents.Changed += Refresh;
            using var seen = new ListRecorder(window);
            var draft = await Send("Fourth", "buffered");
            await Until(() => vm.ActiveTasks.Any(t => t.Id == draft));
            await Drawn();
            var all = string.Join(",", queue.Prepend(draft));
            Assert.Equal(all, Assert.Single(seen.Take().Distinct()));
            Assert.Equal(AgentTaskStage.PendingDispatch, agents.Snapshot().Single(t => t.Id == draft).Stage);
            var container = window.FindControl<ItemsControl>("ActiveTaskItems")!.ContainerFromIndex(0);

            // The user changes something on its card, which makes it wait for them.
            agents.ReviewDraft(draft);
            await Until(() => vm.HasPinnedPrompt);
            await Drawn();
            Assert.Empty(seen.Take().Where(s => s != all));
            Assert.Same(container, window.FindControl<ItemsControl>("ActiveTaskItems")!.ContainerFromIndex(0));

            Assert.True(await agents.StopTaskAsync(draft));
            await Until(() => !vm.HasPinnedPrompt);
            await Drawn();
            Assert.Equal(string.Join(",", queue), Assert.Single(seen.Take()));
            Assert.Same(edited, vm.VisibleTasks.Single(t => t.Id == second));
            Assert.Equal((true, work.App), (edited.EditingAssignment, edited.SelectedAgent?.Value));
            Assert.Equal((1, 0), (other.Starts, work.Starts));
        }
        finally
        {
            agents.Changed -= Refresh;
            other.Active!.TrySetResult(new(true, "Stopped", "", ""));
            window.Close();
        }
    });
}
