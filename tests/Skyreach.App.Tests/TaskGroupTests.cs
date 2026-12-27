using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Which group a task is in, how it leaves it, and that nothing says the same twice.</summary>
public partial class CompanionOverlayTests
{
    private static string[] Ids(IEnumerable<TaskItem> tasks) => tasks.Select(t => t.Id).ToArray();

    [Fact]
    public Task ATaskMovesOnByItselfWhenItsRequestIsSettled() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        var other = Task_("other", AgentTaskStage.Working);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.NeedsUser) with { Attention = "Say ready." }], Now);
        var item = vm.ActiveTasks[0];
        Assert.Equal(("a", true, "The agent reports: Say ready.", true), (item.Id, item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Equal(["a"], vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Working)], Now);
        Assert.Equal(["other", "a"], Ids(vm.ActiveTasks));
        Assert.Equal((false, "", false), (item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Empty(vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.WaitsForReset) with { ResumeAt = Now.AddHours(1) }], Now);
        Assert.Equal((false, true), (item.IsAttention, item.IsWaiting));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Unverified, ended: true)], Now);
        Assert.Equal(["a", "other"], Ids(vm.ActiveTasks));
        // It is over, so it does not open the small view.
        Assert.False(vm.TaskNeedsUser);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now);
        Assert.Same(item, Assert.Single(vm.EndedTasks));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now.AddHours(2));
        Assert.Empty(vm.EndedTasks);
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task ManyProblemsStayShortAndClearingTheFinishedOnesKeepsThem() => Run(async (host, vm, _) =>
    {
        AddTheme();
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            AgentTaskView[] tasks = [Task_("ask", AgentTaskStage.NeedsUser), .. Enumerable.Range(1, 5).Select(i => Task_($"p{i}", AgentTaskStage.Failed, ended: true)),
                Task_("ok", AgentTaskStage.Completed, ended: true), Task_("off", AgentTaskStage.Stopped, ended: true)];
            vm.ShowTaskList(tasks, Now);
            await Drawn();
            var first = vm.ActiveTasks[0];
            Assert.Equal(["ask", "p1", "p2", "p3"], Ids(vm.ActiveTasks));
            Assert.Equal(("6 need you", "Show 2 more", false), (first.GroupHeader, first.GroupMore, first.GroupCanClear));
            var more = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Show 2 more");
            var at = more.TranslatePoint(new(8, 8), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.Equal(["ask", "p1", "p2", "p3", "p4", "p5"], Ids(vm.ActiveTasks));
            Assert.Equal(("Show less", true), (first.GroupMore, first.GroupCanClear));
            // What it removes is only what is finished, never something that still needs the user.
            Assert.Equal(["ok", "off"], Ids(vm.EndedTasks));
            // With few left there is nothing to unfold any more.
            vm.ShowTaskList(tasks[..3], Now);
            Assert.Equal((false, "", true), (vm.AllProblemsOpen, first.GroupMore, first.GroupCanClear));
            // The small view only shows what asks now, without counts of what it does not show.
            vm.IsExpanded = false;
            Assert.Equal(["ask"], Ids(vm.ActiveTasks.Where(t => t.IsShown)));
            Assert.Equal("", first.GroupHeader);
            vm.IsExpanded = true;
            Assert.All(vm.ActiveTasks, t => Assert.True(t.IsShown));
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task TheOpenTaskIsMarkedAndDoesNotRepeatItsDetails() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        vm.ReadTask = _ => new("Fix it", "", true, false);
        vm.ShowTaskList([Task_("a", AgentTaskStage.Failed, problem: "It broke.", ended: true), Task_("b", AgentTaskStage.Failed, problem: "It broke.", ended: true)], Now);
        var (a, b) = (vm.ActiveTasks[0], vm.ActiveTasks[1]);
        vm.ShowTaskCommand.Execute(a);
        Assert.Equal((true, false, false, true), (a.IsOpen, a.ShowDetail, b.IsOpen, b.ShowDetail));
        vm.ShowTaskCommand.Execute(b);
        Assert.Equal((false, true, true, false), (a.IsOpen, a.ShowDetail, b.IsOpen, b.ShowDetail));
        vm.CloseTaskCommand.Execute(null);
        Assert.Equal((false, true), (b.IsOpen, b.ShowDetail));
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task ANoticeGoesWhenItIsNoLongerTrueAndIsNotShownBesideItsTask() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        var now = DateTime.UtcNow;
        var waiting = Task_("q", AgentTaskStage.WaitsForReset) with { ResumeAt = now.AddHours(1) };
        vm.OnTaskNotice(new("q", "codex", "Codex", "Fix it", TaskNoticeKind.WaitingForReset, now.AddHours(1), 0));
        vm.ShowTaskList([waiting], now);
        vm.IsExpanded = false;
        Assert.True(vm.ShowChatNotice);
        vm.IsExpanded = true;
        Assert.False(vm.ShowChatNotice);
        vm.ExpireTaskNotice(now.AddMinutes(30));
        Assert.NotEqual("", vm.ChatNotice);
        // Another notice has nothing to do with the task.
        var text = vm.ChatNotice;
        vm.ChatNotice = "You stopped this reply.";
        Assert.True(vm.ShowChatNotice);
        vm.ChatNotice = text;
        vm.ShowTaskList([Task_("q", AgentTaskStage.Working)], now.AddHours(1));
        Assert.Equal("", vm.ChatNotice);

        vm.OnTaskNotice(new("q", "codex", "Codex", "Fix it", TaskNoticeKind.Resumed, null, 1));
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(5));
        Assert.NotEqual("", vm.ChatNotice);
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(11));
        Assert.Equal("", vm.ChatNotice);
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task ACardStopsAskingOnceItsTaskDoesNot() => Run(async (_, _, _) =>
    {
        await Task.CompletedTask;
        var report = AgentReport.Task(AgentReport.Prompt("prompt:t1", "t1", "Claude Code", "Record", "Demo", "chat-9", @"D:\demo", "Record", "Say ready.").Text)!;
        var card = new TaskReportCard { Task = report };
        string Where() => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(card).OfType<SelectableTextBlock>().Single(t => t.Classes.Contains("where")).Text!;
        Assert.StartsWith("Needs you", Where());
        card.Needs = ["t1"];
        Assert.StartsWith("Needs you", Where());
        Assert.Contains("needsUser", card.Classes);
        var shown = card.Child;
        card.Needs = ["t1", "t2"];
        Assert.Same(shown, card.Child);
        card.Needs = ["t2"];
        Assert.StartsWith("No longer waiting for you", Where());
        Assert.DoesNotContain("needsUser", card.Classes);
    });

    /// <summary>Pictures of the task area for a person to look at. Without the variable it only checks that every state fits.</summary>
    [Theory]
    [InlineData(700, "zh")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    public Task TheTaskAreaFitsAtEveryWidth(int width, string language) => Run(async (host, vm, _) =>
    {
        AddTheme();
        Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
        var window = new OverlayWindow(host, vm) { Width = width };
        try
        {
            window.Show();
            await Drawn(); // The new language refreshes the list once.
            var screen = window.Screens.Primary!.WorkingArea;
            window.Position = new PixelPoint(100, screen.Bottom - (int)window.Bounds.Height - 20);
            vm.ComposerText = "Draft"; // Keeps the full view open without the mouse.
            (vm.IsContentVisible, vm.IsExpanded, window.Width) = (true, true, width);
            var zh = language == "zh";
            string S(string chinese, string english) => zh ? chinese : english;
            vm.ShowTaskList([
                Task_("ask", AgentTaskStage.NeedsUser, S("录制演示视频", "Record the demo"), canStop: true, app: "claude") with { AppName = "Claude Code", Attention = S("请收起面板，完成四步，再说“好了”。", "Fold the panel, do the four steps, then say ready.") },
                Task_("run", AgentTaskStage.Working, S("修复登录页报错，并为会话过期的情况补充测试", "Fix the login page and add tests for an expired session"), canStop: true) with { Step = new("Bash: dotnet test tests/Skyreach.Tests --filter Login", Now.AddMinutes(-7)) },
                Task_("run2", AgentTaskStage.Working, S("审查 PR", "Review the pull request"), canStop: true),
                Task_("limit", AgentTaskStage.WaitsForReset, S("重新设计任务展示", "Redesign the task area"), canStop: true, app: "claude") with { AppName = "Claude Code", ResumeAt = Now.AddMinutes(95) },
                Task_("next", AgentTaskStage.WaitsForTask, S("准备发布", "Prepare the release"), canStop: true),
                Task_("bad", AgentTaskStage.Failed, S("统计测试数量", "Count the tests"), problem: "The message was not delivered. stream disconnected before completion", ended: true, canRetry: true),
                Task_("open", AgentTaskStage.Unresolved, S("更新依赖", "Update the dependencies"), ended: true) with { Attention = S("推送被拒绝", "The push was refused") },
                Task_("ci", AgentTaskStage.Unresolved, S("发布构建", "Release build"), ended: true) with { Attention = S("构建仍在运行", "The build still runs"), Waiting = true },
                Task_("ok", AgentTaskStage.Completed, S("整理提交", "Sum up the commits"), ended: true)
            ], Now);
            await Drawn();
            var list = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            Assert.All(list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task")), card =>
                Assert.All(card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible), b => Assert.InRange(b.TranslatePoint(default, card)!.Value.X + b.Bounds.Width, 0, card.Bounds.Width + 0.5)));
            if (Environment.GetEnvironmentVariable("SKYREACH_RENDER") is { Length: > 0 } folder)
            {
                Save("groups");
                vm.EndedOpen = true;
                await Drawn();
                Save("groups-open");
                vm.EndedOpen = false;
                vm.ReadTask = _ => new("Record", "Recording.", false, false);
                vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
                await Drawn();
                Save("groups-details");
                void Save(string name)
                {
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(folder, $"{name}-{width}-{language}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
            }
            Assert.All(new[] { "run", "run2", "limit", "next" }, id => Assert.True(Card(id).Bounds.Height is > 0 and <= 46, $"{id} {Card(id).Bounds.Height}"));
            Border Card(string id) => list.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("task") && b.DataContext is TaskItem t && t.Id == id);
        }
        finally
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
            vm.ComposerText = "";
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });
}
