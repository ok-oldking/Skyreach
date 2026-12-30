using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>The user's switch, confirmation and reminders for merges.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task OnlyTheUsersClickConfirmsACheckCommand() => Run(async (host, vm, _) =>
    {
        AddTheme();
        var top = Directory.CreateTempSubdirectory("skyreach-merge-settings-");
        top.CreateSubdirectory(".git");
        var repo = BranchMerges.RepoOf(top.FullName)!;
        Assert.Null(host.Agents.SetAutoMerge(top.FullName, true));
        Assert.True(host.Agents.Merges.Add(new() { Id = "aaaaaaaa", Repo = repo, Project = top.FullName, ProjectTop = top.FullName, Top = Path.Combine(top.FullName, "gone"), Branch = "skyreach/aaaaaaaa", Target = "main",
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
            var item = Assert.Single(settings.MergeProjects);
            Assert.Equal((true, "", false), (item.Auto, item.Confirmed, item.CanConfirm));
            Assert.Contains("还有未提交的内容：a.txt", Assert.Single(item.Merges).Reason);
            var card = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "MergesCard");
            card.BringIntoView();
            await Drawn();
            if (Environment.GetEnvironmentVariable("SKYREACH_TEST_PICTURES") is { Length: > 0 } folder) window.CaptureRenderedFrame()!.Save(Path.Combine(folder, "merges.png"));

            // Typing alone confirms nothing, and a refresh keeps what is typed.
            item.Command = "dotnet test";
            settings.ShowMerges();
            Assert.Equal(("dotnet test", "", true), (item.Command, item.Confirmed, item.CanConfirm));
            Assert.Equal("", Assert.Single(host.Agents.MergeProjects()).Command);
            settings.ConfirmMergeCommandCommand.Execute(item);
            Assert.Equal(("dotnet test", false), (item.Confirmed, item.CanConfirm));
            item.Command = "dotnet build";
            Assert.True(item.CanConfirm);
            Assert.Equal("dotnet test", Assert.Single(host.Agents.MergeProjects()).Command);
            item.Auto = false;
            Assert.False(Assert.Single(host.Agents.MergeProjects()).Auto);

            // The list of tasks has the reminder while the project merges by itself.
            item.Auto = true;
            vm.IsExpanded = true;
            vm.RefreshTasks();
            var row = Assert.Single(vm.ActiveTasks);
            Assert.Equal((true, true), (row.IsAttention, row.NeedsUser));
            Assert.Contains("a.txt", row.Detail);
            vm.DismissTaskCommand.Execute(row);
            Assert.Empty(vm.ActiveTasks);
            // It is only off the list. The settings still have it.
            Assert.Single(item.Merges);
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
