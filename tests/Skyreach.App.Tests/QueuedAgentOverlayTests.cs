using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Another agent for a queued card that waits for a prerequisite.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(360, "zh")]
    [InlineData(390, "en")]
    [InlineData(520, "zh")]
    public Task EditGivesACardThatWaitsForAnotherTaskToAnotherAccount(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("web").FullName;
        UiFakeOther Agent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (other, work) = (Agent("claude"), Agent("claude@work"));
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other, work);
        host.Agents = agents;
        async Task<string> Send(string message, string after = "")
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = other.App, message, summary = message, after, dispatch = "immediate" }), true, default);
            Assert.False(sent.Error, sent.Text);
            return agents.Snapshot().Single(t => t.Summary == message).Id;
        }
        var first = await Send("First");
        await Until(() => other.Starts == 1);
        var id = await Send("Second", first);
        var last = await Send("Third", id);
        AgentTaskView Row(string task) => agents.Snapshot().Single(t => t.Id == task);
        var before = Row(id);
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var row = vm.VisibleTasks.Single(t => t.Id == id);
            Button Chip(Func<Button, bool> which) => list.ContainerFromItem(row)!.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && which(b));
            async Task Press(Button button)
            {
                button.BringIntoView();
                await Drawn();
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
            }
            await Press(Chip(b => b.Content as string == S("编辑", "Edit")));
            Assert.True(row is { EditingAssignment: true, CanChooseAgent: true }, row.AgentNotice);
            Assert.DoesNotContain(list.ContainerFromItem(row)!.GetVisualDescendants().OfType<Button>(),
                b => b.Classes.Contains("cancelAssignment") || b.Classes.Contains("saveAssignment"));
            Look(window, $"queued-agent-{width}-{language}");
            await Press(Chip(b => b.Classes.Contains("draftAgent") && b.CommandParameter as string == work.App));
            var after = Row(id);
            Assert.Equal((work.App, before.Position, before.WaitsFor, AgentTaskStage.WaitsForTask), (after.App, after.Position, after.WaitsFor, after.Stage));
            Assert.Equal((false, work.App), (row.EditingAssignment, row.App));
            Assert.Contains(work.Name, row.Caption);
            Assert.Equal(before.Position + 1, Row(last).Position);
            Assert.Equal((1, 0), (other.Starts, work.Starts));
            other.Active!.SetResult(new(true, null, "Done\nSKYREACH: done | Done.", ""));
            await Until(() => work.Starts == 1);
            Assert.Contains("Second", work.Sent);
            vm.RefreshTasks();
            Assert.False(row.CanEdit);
            Assert.Equal((1, 1), (other.Starts, work.Starts));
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
