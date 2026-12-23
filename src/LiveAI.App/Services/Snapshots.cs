using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LiveAI.App.Views;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Localization;

namespace LiveAI.App.Services;

/// <summary>
/// Renders the overlay and every settings page to PNG files without putting anything on
/// screen (windows open far off-screen). Run with --demo --snapshot &lt;folder&gt; to review the UI.
/// </summary>
public static class Snapshots
{
    private static readonly string[] Pages = ["general", "shortcuts", "chat", "prompts", "recording", "reading", "pet", "advanced", "about"];

    public static async Task RenderAsync(string folder, OverlayWindow overlay, Func<SettingsWindow> openSettings, bool exitAfter, Action exit)
    {
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var language in new[] { "en", "zh" })
            {
                Localizer.Instance.SetLanguage(language);
                await Settle();
                Save(overlay, Path.Combine(folder, $"overlay-{language}.png"));
                if (overlay.DataContext is ViewModels.OverlayViewModel { CanWatch: true } vm)
                {
                    var status = vm.Status;
                    vm.Status = "";
                    vm.IsReplyPending = true;
                    vm.ReplyActivity = language == "zh" ? "正在核对第二阶段的招式…" : "Checking the phase two attack pattern…";
                    vm.ChatNotice = language == "zh" ? "横扫结束后准备闪避。" : "Get ready to dodge after the sweep.";
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"presentation-{language}.png"));
                    vm.ChatNotice = vm.ReplyActivity = "";
                    vm.IsReplyPending = false;
                    vm.Status = status;
                    vm.WatchStatus = Localizer.T("Watching · {0}", language == "zh" ? "示例游戏" : "Sample game");
                    vm.Watching = true;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"watching-{language}.png"));
                    vm.StopWatching();
                    vm.CompanionOpen = true;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"companion-{language}.png"));
                    vm.CompanionOpen = false;
                    ShowTasks(vm, language == "zh");
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"tasks-{language}.png"));
                    await ShowTaskDetailsAsync(vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"task-{state}-{language}.png")));
                    vm.ShowTaskList([], DateTime.UtcNow);
                    vm.TasksOpen = false;
                    await ShowReportsAsync(vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"report-{state}{language}.png")));
                }
                if (language == "en")
                {
                    var dialog = new CloseChoiceWindow { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    dialog.Position = new PixelPoint(-30000, -30000);
                    dialog.Show();
                    await Settle();
                    Save(dialog, Path.Combine(folder, "close-dialog-en.png"));
                    dialog.Close();
                    var warning = new CloseChoiceWindow(working: true) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    warning.Position = new PixelPoint(-30000, -30000);
                    warning.Show();
                    await Settle();
                    Save(warning, Path.Combine(folder, "close-working-en.png"));
                    warning.Close();
                }
                var settings = openSettings();
                settings.Position = new PixelPoint(-30000, -30000);
                foreach (var page in Pages)
                {
                    settings.ShowPage(page);
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-{language}.png"));
                }
                if (exitAfter || language == "en") settings.Close();
            }
            Localizer.Instance.SetLanguage("en");
            Log.Info($"Snapshots written to {folder}");
        }
        catch (Exception error) { Log.Error("Snapshot failed", error); }
        if (exitAfter) exit();
    }

    /// <summary>An earlier and a new task report next to a message from the user with the same words.</summary>
    private static async Task ShowReportsAsync(ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var (prompt, text, html) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml);
        var task = chinese ? "修复登录页报错（website）" : "Fix the login page (website)";
        vm.History.Add(new ChatMessage("user", Localizer.T("Task finished: {0}", task)));
        vm.History.Add(new ChatMessage("assistant", chinese ? "好的，我知道了。" : "Good to know."));
        vm.History.Add(new ChatMessage(ChatMessage.ReportRole, Localizer.T("Task failed: {0}", task)));
        vm.History.Add(new ChatMessage("assistant", chinese ? "登录页还没修好，测试没有通过。" : "The login page is not fixed yet. A test failed."));
        vm.ReplyHtml = "";
        vm.Prompt = Localizer.T("Task finished: {0}", task);
        vm.PromptIsReport = true;
        vm.ReplyText = "";
        var expanded = vm.IsExpanded;
        vm.IsExpanded = false;
        await Settle();
        save("small-");
        vm.IsExpanded = true;
        vm.ReplyText = chinese ? "登录页已经修好，测试全部通过。" : "The login page is fixed and all tests pass.";
        await Settle();
        save("");
        vm.IsExpanded = expanded;
        vm.History.Clear();
        vm.PromptIsReport = false;
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = (prompt, text, html);
    }

    /// <summary>One made-up task for each kind of line.</summary>
    private static void ShowTasks(ViewModels.OverlayViewModel vm, bool chinese)
    {
        var now = DateTime.UtcNow;
        AgentTaskView Sample(string id, AgentTaskStage stage, string zh, string en, int minutes, bool ended = false, string note = "", string problem = "", bool canStop = false, bool canRetry = false, params AgentTaskChange[] changes) =>
            new(id, "codex", "Codex", "", "", "website", chinese ? zh : en, stage, note, problem, chinese ? "修复登录页报错" : "Fix the login page", now.AddMinutes(-minutes), ended ? now : null, false, canStop, canRetry, changes);
        vm.TasksOpen = true;
        vm.ShowTaskList([
            Sample("1", AgentTaskStage.NeedsUser, "整理发布说明", "Write the release notes", 9, note: "Another app may be waiting for your approval in this chat. Check it there."),
            Sample("2", AgentTaskStage.Working, "修复登录页报错", "Fix the login page", 12, changes: new AgentTaskChange(chinese ? "保留旧按钮" : "Keep the old button", Delivery.NotSent)),
            Sample("3", AgentTaskStage.WaitsForTask, "审查修复", "Review the fix", 3, canStop: true),
            Sample("4", AgentTaskStage.Failed, "统计测试数量", "Count the tests", 1, ended: true, problem: "The message was not delivered. stream disconnected before completion", canRetry: true)
        ], now);
        vm.TasksOpen = true;
    }

    /// <summary>One made-up task while it runs and with a long result.</summary>
    private static async Task ShowTaskDetailsAsync(ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var read = vm.ReadTask;
        var request = chinese ? "修复登录页的报错，并运行全部测试。" : "Fix the error on the login page and run all tests.";
        var steps = chinese ? "我先看一下登录页的代码。\n\n找到原因了：会话过期后没有**重新登录**。现在修复 `Login.cs`。"
            : "I'll look at the code of the login page first.\n\nFound it: an expired session never **signs in again**. Fixing `Login.cs` now.";
        var row = chinese ? "- 第 {0} 项检查通过" : "- Check {0} passed";
        var result = (chinese ? "## 已修复\n\n登录页恢复正常。\n\n| 测试 | 结果 |\n|---|---|\n| 登录 | 通过 |\n| 会话过期 | 通过 |\n\n```csharp\nif (session.Expired) await SignInAsync();\n```\n\n"
            : "## Fixed\n\nThe login page works again.\n\n| Test | Result |\n|---|---|\n| Sign in | Passed |\n| Expired session | Passed |\n\n```csharp\nif (session.Expired) await SignInAsync();\n```\n\n")
            + string.Join('\n', Enumerable.Range(1, 40).Select(i => string.Format(row, i)));
        vm.ReadTask = _ => new(request, steps, false, false);
        vm.ShowTaskCommand.Execute(vm.Tasks[1]);
        // Off the screen, the window finds no room to grow.
        vm.ReplyMaxHeight = 520;
        await Settle();
        save("running");
        vm.ReadTask = _ => new(request, result, true, true);
        var now = DateTime.UtcNow;
        vm.ShowTaskList([new("2", "codex", "Codex", "", "", "website", chinese ? "修复登录页报错" : "Fix the login page", AgentTaskStage.Completed, "", "", "", now.AddMinutes(-12), now, false, false, false, [])], now);
        vm.ReplyMaxHeight = 520;
        await Settle();
        save("done");
        vm.CloseTaskCommand.Execute(null);
        vm.ReadTask = read;
    }

    private static async Task Settle()
    {
        // Let bindings, layout and the first animation frames run.
        for (var i = 0; i < 6; i++) await Task.Delay(120);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static void Save(Visual visual, string path)
    {
        // One image pixel per device-independent pixel keeps the files small and easy to compare.
        var size = new PixelSize((int)Math.Ceiling(visual.Bounds.Width), (int)Math.Ceiling(visual.Bounds.Height));
        if (size.Width <= 0 || size.Height <= 0) return;
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(visual);
#pragma warning disable CS0618 // The replacement overload needs encoder options we do not use.
        bitmap.Save(path);
#pragma warning restore CS0618
    }
}
