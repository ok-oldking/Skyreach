using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task DragAndMessageReorderTheSameGroupedDraftCards() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("project").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        async Task Call(string tool, object input)
        {
            var result = await agents.CallAsync(tool, JsonSerializer.SerializeToElement(input), true, default);
            Assert.False(result.Error, result.Text);
        }
        Task Draft(string name, string group_into = "") => Call(AgentTools.Send,
            new { project, app = "claude", message = name, summary = name, acceptance = "Check " + name,
                dispatch = "confirm", group_into, reason = "Share the fixture" });

        await Draft("First");
        var first = agents.Snapshot().Single().Id;
        await Draft("Added", first);
        await Draft("Second");
        var second = agents.Snapshot().Single(t => t.Id != first).Id;
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal([first, second], vm.ActiveTasks.Select(t => t.Id));
            Assert.Contains("+ Added · Share the fixture", vm.ActiveTasks[0].Notes);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var handles = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("queueHandle") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(2, handles.Count);
            var scroller = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            // Center the gap between the two drop points, even with a short viewport.
            Point Start() => handles[0].TranslatePoint(new Point(8, handles[0].Bounds.Height - 10), window)!.Value;
            Point End() => handles[1].TranslatePoint(new Point(8, handles[1].Bounds.Height / 2 + 8), window)!.Value;
            var middle = scroller.TranslatePoint(new Rect(scroller.Bounds.Size).Center, window)!.Value;
            scroller.Offset += new Vector(0, (Start().Y + End().Y) / 2 - middle.Y);
            await Drawn();
            var (from, to) = (Start(), End());
            var hit = window.InputHitTest(from) as Visual;
            var diagnostic = $"{from} to {to}, hit {hit}, viewport {scroller.Bounds} at {scroller.TranslatePoint(default, window)}, handles {handles[0].Bounds} {handles[1].Bounds}";
            Assert.True(hit?.GetSelfAndVisualAncestors().Contains(handles[0]) == true, diagnostic);
            Assert.True((window.InputHitTest(to) as Visual)?.GetSelfAndVisualAncestors().Contains(handles[1]) == true, diagnostic);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Assert.True(list.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("insertAfter")), diagnostic);
            window.MouseUp(to, MouseButton.Left);
            await Drawn();
            Assert.Equal([second, first], agents.Snapshot().Select(t => t.Id));
            Assert.Equal([second, first], vm.ActiveTasks.Select(t => t.Id));
            await Call(AgentTools.Order, new { id = second, action = "after", relative = first });
            vm.RefreshTasks();
            Assert.Equal([first, second], vm.ActiveTasks.Select(t => t.Id));
            vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
            Assert.Contains("Check Added", vm.TaskRequest);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task QueueStatusExplainsWhatIsBlockedAndShowsVerification() => Run((_, vm, _) => InChinese(async () =>
    {
        var blocked = Task_("failed", AgentTaskStage.Failed, ended: true) with { PausedProject = true, CanResumeProject = true };
        var pending = Task_("waiting", AgentTaskStage.Queued) with { Movable = true, Position = 2, Branch = "topic", Blocked = "等待修复" };
        var done = Task_("result", AgentTaskStage.Completed, ended: true) with
        {
            Requirements = [new("r1", "修复登录", "可以登录", Outcome: "pass", Revision: "abc", Configuration: "Debug", Evidence: "LoginTests")]
        };
        vm.ShowTaskList([blocked, pending, done], Now);
        Assert.True(vm.ActiveTasks[0].CanResumeProject);
        Assert.False(vm.ActiveTasks[0].CanDismiss);
        Assert.Contains("队列暂停", vm.ActiveTasks[0].Stage);
        Assert.Contains("#2", vm.ActiveTasks[1].Stage);
        Assert.Contains("topic", vm.ActiveTasks[1].Place);
        Assert.Contains("等待修复", vm.ActiveTasks[1].Remark);
        Assert.Contains("已验证 1/1", vm.EndedTasks.Single().Detail);
        Assert.Contains("abc · Debug · LoginTests", vm.EndedTasks.Single().Requirements);
        await Task.CompletedTask;
    }));
}
