using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>The user's one switch, the reminders for merges.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task OneSwitchAndOneActionableMergeOutsideSettings() => Run(async (host, vm, _) =>
    {
        var top = Directory.CreateTempSubdirectory("skyreach-merge-settings-");
        top.CreateSubdirectory(".git");
        var repo = BranchMerges.RepoOf(top.FullName)!;
        Assert.True(host.Agents.Merges.Add(new() { Id = "aaaaaaaa", Repo = repo, Project = top.FullName, ProjectTop = top.FullName, Top = top.CreateSubdirectory("task").FullName, Branch = "skyreach/aaaaaaaa", Target = "main",
            Label = "Fix the login page", State = MergeState.Blocked, Need = MergeNeed.Commit,
            Reason = "Not everything in the worktree {0} is committed: {1}. Commit or remove it there. Nothing was merged.", Parts = ["W", "a.txt"] }));
        Localizer.Instance.SetLanguage("zh");
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { Width = 900, Height = 900 };
        try
        {
            window.Show();
            window.ShowPage("tasks");
            settings.SetTasksPageOpen(true);
            await Drawn();
            Assert.True(settings.AutoMerge);
            Assert.True(window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == "AutoMergeSwitch").IsChecked);
            Assert.Null(window.FindControl<Expander>("MergeChecks"));
            settings.AutoMerge = false;
            await Drawn();
            Assert.False(host.Agents.AutoMerge || settings.AutoMerge);
            vm.RefreshTasks();
            Assert.Empty(vm.ActiveTasks);

            // The list of tasks has the reminder while Skyreach merges by itself.
            settings.AutoMerge = true;
            Assert.True(host.Agents.AutoMerge);
            vm.IsExpanded = true;
            vm.RefreshTasks();
            var row = Assert.Single(vm.ActiveTasks);
            Assert.Equal((true, true), (row.IsAttention, row.NeedsUser));
            Assert.Contains("a.txt", row.Detail);
            Assert.Same(row, Assert.Single(vm.VisibleTasks));
            var action = Assert.Single(row.MergeActions);
            Assert.True(action.CanRetry && action.CanHold);
            await vm.RetryMergeCommand.ExecuteAsync(action);
            Assert.NotEmpty(row.MergeError);
            await vm.HoldMergeCommand.ExecuteAsync(action);
            Assert.Empty(vm.ActiveTasks);
            Assert.NotNull(host.Agents.Merges.Find("aaaaaaaa")!.Hold);
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
            settings.Detach();
            top.Delete(recursive: true);
        }
    });
}
