using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent2;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>Scheduled tasks in Skyreach's own chat, the task list and the settings.</summary>
public partial class CompanionOverlayTests
{
    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<SetClock> UseClockAsync(AppHost host)
    {
        var clock = new SetClock();
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks(_ => throw new CodexAppServerException("No Codex here"), Skyreach.Core.AppPaths.ConfigDirectory, clock);
        host.Agents.Start();
        return clock;
    }

    private static string AddSchedule(AppHost host, LatePolicy late = LatePolicy.Ask, string name = "Drink", string project = TaskSchedule.Main)
    {
        Assert.Null(host.Agents.Schedules.Save(new() { Name = name, Kind = ScheduleKind.Interval, EveryMinutes = 60, GraceMinutes = 5, Late = late, Project = project, App = project == TaskSchedule.Main ? "" : "codex" }, "Remind me to drink", out var saved));
        return saved.Id;
    }

    private static void Pass(OverlayViewModel vm, SetClock clock, double minutes)
    {
        clock.Now += TimeSpan.FromMinutes(minutes);
        for (var i = 0; i < 4; i++, clock.Now += TimeSpan.FromSeconds(6)) vm.CheckSchedules();
    }

    [Fact]
    public Task AScheduledRunInThisChatWaitsForAQuietMomentAndIsATask()
    {
        var chat = new PlainChat { IsConnecting = false };
        return Run(async (host, vm, _) =>
        {
            var clock = await UseClockAsync(host);
            var id = AddSchedule(host);
            vm.IsConnected = true;
            vm.IsReplyPending = true;
            Pass(vm, clock, 60);
            Assert.Empty(chat.Sent);
            vm.IsReplyPending = false;
            Pass(vm, clock, 0);
            var sent = Assert.Single(chat.Sent);
            // As in a report, this turn may neither send tasks nor change schedules.
            Assert.True(sent.Report);
            Assert.Contains("Remind me to drink", sent.Text);
            Assert.True(vm.PromptTask is { IsScheduled: true, IsHere: true });
            Assert.Equal("Scheduled task: Drink", vm.Prompt);
            var task = Assert.Single(host.Agents.Snapshot());
            Assert.Equal((AgentTaskStage.Working, id), (task.Stage, task.Schedule));
            Assert.False(vm.IsIdle);
            Pass(vm, clock, 0);
            Assert.Single(chat.Sent);

            vm.ReplyText = "Time for water.";
            vm.OnResponseFinished(true, "");
            Assert.Equal(AgentTaskStage.Completed, Assert.Single(host.Agents.Snapshot()).Stage);
            var run = Assert.Single(host.Agents.Schedules.Find(id)!.Runs);
            Assert.Equal((ScheduleRunState.Completed, "Time for water."), (run.State, run.Result));

            Pass(vm, clock, 59);
            Assert.Equal(2, chat.Sent.Count);
            vm.OnResponseFinished(false, "No network");
            Assert.Equal((ScheduleRunState.Failed, 1), (host.Agents.Schedules.Find(id)!.Runs[^1].State, host.Agents.Schedules.Find(id)!.Failures));
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ALateRunHasButtonsInTheTaskList() => Run(async (host, vm, _) =>
    {
        var clock = await UseClockAsync(host);
        var id = AddSchedule(host, project: "side");
        vm.IsExpanded = true;
        Pass(vm, clock, 90);
        vm.ShowTaskList(host.Agents.Snapshot(), clock.Now.UtcDateTime);
        var late = Assert.Single(vm.Tasks);
        Assert.True(late.NeedsUser && vm.TaskNeedsUser);
        Assert.StartsWith("Scheduled · Missed", late.State);
        Assert.Contains("Run it now, or skip it?", late.Detail);
        Assert.False(late.CanStop || late.CanRetry || late.CanDismiss);
        Assert.Null(host.Agents.AnswerLate(late.Id, start: false));
        Assert.Equal(TaskSchedules.ByTheUser, host.Agents.Schedules.Find(id)!.Runs[^1].Problem);
        vm.ShowTaskList(host.Agents.Snapshot(), clock.Now.UtcDateTime);
        Assert.Empty(vm.Tasks);
    });

    [Fact]
    public Task SingleAgentScheduleHidesAssignmentWithoutChangingTheSavedTarget() => Run((host, _, _) =>
    {
        host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready)]));
        var id = AddSchedule(host, project: Skyreach.Core.AppPaths.ConfigDirectory);
        var settings = new SettingsViewModel(host);
        try
        {
            var row = settings.Schedules.Single(s => s.Id == id);
            settings.EditScheduleCommand.Execute(row);
            var editor = Assert.IsType<ScheduleEditor>(row.Editor);
            Assert.False(editor.CanChooseAgent);
            Assert.DoesNotContain("Codex", row.Target);
            Assert.Equal("codex", editor.Read()?.App);
            host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready), ("codex@work", AgentReadiness.Ready)]));
            Assert.True(editor.CanChooseAgent);
            Assert.Contains("Codex", row.Target);
            host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready)]));
            Assert.False(editor.CanChooseAgent);
            Assert.Equal("codex", editor.Read()?.App);
        }
        finally { settings.Detach(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task TheSettingsShowEditPauseRunAndDeleteASchedule() => Run(async (host, _, _) =>
    {
        await UseClockAsync(host);
        var settings = new SettingsViewModel(host);
        try
        {
            settings.ShowSchedules();
            Assert.False(settings.HasSchedules);
            var id = AddSchedule(host);
            settings.ShowSchedules();
            var item = Assert.Single(settings.Schedules);
            Assert.Equal(("Drink", "Every 1 h", "In Skyreach’s own chat"), (item.Name, item.Timing, item.Target));

            settings.EditScheduleCommand.Execute(item);
            var editor = item.Editor!;
            Assert.Equal("Remind me to drink", editor.Instructions);
            editor.Kind = editor.Kinds.First(k => k.Value == "Weekly");
            editor.Time = "25:00";
            settings.SaveScheduleCommand.Execute(item);
            Assert.Equal("Write the time like 09:00.", editor.Error);
            editor.Time = "7:30";
            settings.SaveScheduleCommand.Execute(item);
            Assert.Equal("Choose at least one day.", editor.Error);
            editor.Days.First(d => d.Day == DayOfWeek.Tuesday).IsOn = true;
            editor.Instructions = "Drink now";
            settings.SaveScheduleCommand.Execute(item);
            Assert.Null(item.Editor);
            var saved = host.Agents.Schedules.Find(id)!;
            Assert.Equal((ScheduleKind.Weekly, new TimeOnly(7, 30), "Drink now"), (saved.Kind, saved.Time, saved.Instructions));
            Assert.Contains("Drink now", File.ReadAllText(host.Agents.Schedules.PathOf(saved)));

            // The line stays the same one, and follows the file.
            File.WriteAllText(host.Agents.Schedules.PathOf(saved), "# Water\n\nFrom the file");
            settings.ShowSchedules();
            Assert.Same(item, Assert.Single(settings.Schedules));
            Assert.Equal("Water", item.Name);
            // An editor from before does not overwrite it.
            settings.EditScheduleCommand.Execute(item);
            File.WriteAllText(host.Agents.Schedules.PathOf(saved), "# Water\n\nNewer than the editor");
            settings.SaveScheduleCommand.Execute(item);
            Assert.StartsWith("The file was changed meanwhile", item.Editor!.Error);
            settings.EditScheduleCommand.Execute(item);

            settings.PauseScheduleCommand.Execute(item);
            Assert.Equal((true, "Resume"), (item.IsPaused, item.PauseLabel));
            settings.RunScheduleCommand.Execute(item);
            Assert.False(item.CanRun);
            settings.DeleteScheduleCommand.Execute(item);
            Assert.False(settings.HasSchedules);
        }
        finally { settings.Detach(); }
    });

    [Fact]
    public Task QuittingWarnsAboutSchedulesAndAsksOnlyWhereItShould() => Run((_, _, _) =>
    {
        string Text(CloseChoiceWindow window, string name) => window.FindControl<TextBlock>(name)!.Text ?? "";
        var plain = new CloseChoiceWindow(working: false);
        var both = new CloseChoiceWindow(working: false, schedules: 2);
        var warning = new CloseChoiceWindow(working: false, schedules: 2, asks: false);
        Assert.DoesNotContain("scheduled", Text(plain, "Explanation"));
        Assert.Contains("Active scheduled tasks: 2", Text(both, "Explanation"));
        Assert.Equal(Text(plain, "Heading"), Text(both, "Heading"));
        Assert.Equal("Scheduled tasks need Skyreach", Text(warning, "Heading"));
        Assert.StartsWith("Active scheduled tasks: 2", Text(warning, "Explanation"));
        return Task.CompletedTask;
    });
}
