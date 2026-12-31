using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.App.Services;

/// <summary>
/// Renders the overlay and every settings page to PNG files without putting anything on
/// screen (windows open far off-screen). Run with --demo --snapshot &lt;folder&gt; to review the UI.
/// </summary>
public static class Snapshots
{
    public static async Task RenderAsync(string folder, OverlayWindow overlay, Func<SettingsWindow> openSettings, Func<ViewModels.SetupViewModel> setup, bool exitAfter, Action exit)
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
                    await ShowSmallViewAsync(overlay, vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"small-{state}-{language}.png")));
                    ShowUsage(vm);
                    ShowTasks(vm, language == "zh");
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"tasks-{language}.png"));
                    vm.SelectedTab = ViewModels.TaskTab.Queue;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"tasks-folded-{language}.png"));
                    var usual = overlay.Width;
                    overlay.Width = overlay.MinWidth;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"tasks-folded-narrow-{language}.png"));
                    vm.SelectedTab = ViewModels.TaskTab.NeedsYou;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"tasks-narrow-{language}.png"));
                    overlay.Width = usual;
                    await ShowScheduledAsync(vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"scheduled-{state}-{language}.png")));
                    await ShowTokensAsync(overlay, vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"tokens{state}-{language}.png")), (tip, app) => Save(tip, Path.Combine(folder, $"ring-tip-{app}-{language}.png")));
                    ShowTasks(vm, language == "zh");
                    await ShowTaskDetailsAsync(overlay, vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"task-{state}-{language}.png")));
                    vm.ShowTaskList([], DateTime.UtcNow);
                    vm.SelectedTab = ViewModels.TaskTab.Running;
                    await ShowReportsAsync(vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"report-{state}{language}.png")), async () =>
                    {
                        var width = overlay.Width;
                        overlay.Width = overlay.MinWidth;
                        await Settle();
                        Save(overlay, Path.Combine(folder, $"report-narrow-{language}.png"));
                        overlay.Width = width;
                    });
                    await ShowHandoverAsync(overlay, vm, language == "zh", (visual, state) => Save(visual, Path.Combine(folder, $"handover-{state}{language}.png")));
                    await ShowSentAsync(vm, language == "zh", state => Save(overlay, Path.Combine(folder, $"sent-{state}{language}.png")));
                }
                if (language == "en")
                {
                    var dialog = new CloseChoiceWindow { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    dialog.Position = new PixelPoint(-30000, -30000);
                    dialog.Show();
                    await Settle();
                    Save(dialog, Path.Combine(folder, "close-dialog-en.png"));
                    dialog.Close();
                    var schedules = new CloseChoiceWindow(working: false, schedules: 2, asks: false) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    schedules.Position = new PixelPoint(-30000, -30000);
                    schedules.Show();
                    await Settle();
                    Save(schedules, Path.Combine(folder, "close-schedules-en.png"));
                    schedules.Close();
                    var warning = new CloseChoiceWindow(working: true) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    warning.Position = new PixelPoint(-30000, -30000);
                    warning.Show();
                    await Settle();
                    Save(warning, Path.Combine(folder, "close-working-en.png"));
                    warning.Close();
                }
                await ShowSetupAsync(setup(), page => Path.Combine(folder, $"setup-{page}-{language}.png"));
                var settings = openSettings();
                settings.Position = new PixelPoint(-30000, -30000);
                foreach (var page in SettingsWindow.Pages)
                {
                    settings.ShowPage(page);
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-{language}.png"));
                    if (page is not ("chat" or "tasks")) continue;
                    var width = settings.Width;
                    settings.Width = settings.MinWidth;
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-narrow-{language}.png"));
                    foreach (var scroller in settings.GetVisualDescendants().OfType<ScrollViewer>().Where(s => s.Classes.Contains("page") && s.IsEffectivelyVisible)) scroller.ScrollToEnd();
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-narrow-end-{language}.png"));
                    settings.Width = width;
                }
                await ShowSchedulesAsync(settings, language == "zh", state => Save(settings, Path.Combine(folder, $"schedules-{state}{language}.png")));
                if (exitAfter || language == "en") settings.Close();
            }
            Localizer.Instance.SetLanguage("en");
            Log.Info($"Snapshots written to {folder}");
        }
        catch (Exception error) { Log.Error("Snapshot failed", error); }
        if (exitAfter) exit();
    }

    /// <summary>The small view with free mic, with nothing else and with a reply, and the message box without reading and screenshots.</summary>
    private static async Task ShowSmallViewAsync(OverlayWindow overlay, ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var (prompt, text, html, status, history) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status, vm.History.ToList());
        vm.History.Clear();
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status) = ("", "", "", "");
        (vm.FreeMicOn, vm.FreeMicStatus, vm.IsExpanded) = (true, Localizer.T("Free mic · listening"), false);
        await Settle();
        save("listening");
        (vm.FreeMicHearing, vm.FreeMicStatus) = (true, Localizer.T("Free mic · hearing you…"));
        await Settle();
        save("hearing");
        vm.Prompt = chinese ? "这个 Boss 怎么打？" : "How do I beat this boss?";
        vm.ReplyText = chinese ? "等 Boss 抬起双手再翻滚，然后打两下就退开。" : "Roll when the boss raises both arms, then hit twice and step back.";
        await Settle();
        save("hearing-reply");
        (vm.FreeMicHearing, vm.FreeMicStatus) = (false, Localizer.T("Free mic · listening"));
        (vm.Prompt, vm.ReplyText, vm.IsReplyPending, vm.ReplyActivity) = (chinese ? "这个 Boss 怎么打？" : "How do I beat this boss?", "", true, Localizer.T("Waiting for the reply…"));
        await Settle();
        save("waiting-reply");
        (vm.IsReplyPending, vm.ReplyActivity, vm.FreeMicWaiting, vm.FreeMicOn, vm.IsExpanded) = (false, "", false, false, true);
        foreach (var message in history) vm.History.Add(message);
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status) = (prompt, text, html, status);
        var (screenshots, reading, width) = (vm.AutoScreenshots, vm.ReadAloud, overlay.Width);
        (vm.AutoScreenshots, vm.ReadAloud, overlay.Width) = (false, false, overlay.MinWidth);
        await Settle();
        save("off-buttons");
        // The pet on the other side.
        overlay.ShowSide(right: true, top: false);
        await Settle();
        save("pet-right-full-narrow");
        overlay.Width = width;
        await Settle();
        save("pet-right-full");
        // Near the top of the screen the views open downwards.
        overlay.ShowSide(right: true, top: true);
        await Settle();
        save("pet-top-right-full");
        overlay.ShowSide(right: false, top: true);
        await Settle();
        save("pet-top-full");
        vm.IsExpanded = false;
        await Settle();
        save("pet-top");
        overlay.ShowSide(right: true, top: false);
        (vm.FreeMicOn, vm.FreeMicStatus, vm.IsExpanded) = (true, Localizer.T("Free mic · listening"), false);
        await Settle();
        save("pet-right");
        // Only what free mic does.
        var shown = (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status);
        vm.History.Add(new ChatMessage("user", vm.Prompt));
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status) = ("", "", "", vm.ConnectionStatus);
        await Settle();
        save("pill-right");
        overlay.ShowSide(right: false, top: false);
        await Settle();
        save("pill");
        (vm.FreeMicStatus, vm.FreeMicHearing) = (Localizer.T("Free mic · hearing you…"), true);
        await Settle();
        save("pill-hearing");
        (vm.FreeMicStatus, vm.FreeMicHearing, vm.FreeMicWaiting) = (Localizer.T("Free mic · waiting"), false, true);
        await Settle();
        save("pill-waiting");
        vm.FreeMicWaiting = false;
        vm.History.Clear();
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.Status) = shown;
        (vm.FreeMicOn, vm.IsExpanded) = (false, true);
        (vm.AutoScreenshots, vm.ReadAloud, overlay.Width) = (screenshots, reading, width);
        await Settle();
    }

    /// <summary>The limits of made-up accounts, in every state.</summary>
    private static void ShowUsage(ViewModels.OverlayViewModel vm, GlobalReset? announced = null)
    {
        var now = DateTime.UtcNow;
        vm.ShowMadeUpUsage([
            new("codex", [new("", 300, 36, now.AddHours(2.3)), new("", 10080, 41, now.AddDays(3))], now) { ManualResets = new(2, [new("made-up", now.AddHours(5.2))]) },
            new("claude", [new("", 300, 0.4, now.AddMinutes(-1)), new("", 10080, 10, now.AddDays(5.4))], now.AddHours(-1), UsageLimits.Failed),
            new("antigravity", [new("Gemini Models", 300, 100, null), new("Gemini Models", 10080, 21, now.AddDays(6.5)), new("Claude and GPT models", 300, 100, null), new("Claude and GPT models", 10080, 88, now.AddDays(6.5))], now)
        ], announced);
    }

    /// <summary>The pages of the setup wizard, with made-up agents.</summary>
    private static async Task ShowSetupAsync(ViewModels.SetupViewModel vm, Func<string, string> path)
    {
        var window = new SetupWindow(vm) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, Position = new PixelPoint(-30000, -30000) };
        window.Show();
        foreach (var step in Enum.GetValues<ViewModels.SetupStep>())
        {
            vm.Preview(step, AgentReadiness.Ready, AgentReadiness.SignedOut, AgentReadiness.Missing);
            await Settle();
            Save(window, path(step.ToString().ToLowerInvariant()));
        }
        vm.PreviewTest(freeMic: false);
        await Settle();
        Save(window, path("test-hold"));
        window.Close();
    }

    /// <summary>An earlier and a new task report next to a message from the user with the same words.</summary>
    private static async Task ShowReportsAsync(ViewModels.OverlayViewModel vm, bool chinese, Action<string> save, Func<Task> narrow)
    {
        var (prompt, text, html) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml);
        var task = chinese ? "修复登录页报错（website）" : "Fix the login page (website)";
        TaskReport Report(string state, string problem, string app) => new("", state, chinese ? "修复登录页报错" : "Fix the login page", app, "website", task, "OK", problem, false);
        vm.MadeUpTokens = report => report.App == "Codex" ? new(21_000, 160_000, 3_400) : null;
        vm.History.Add(new ChatMessage("user", Localizer.T("Task finished: {0}", task)));
        vm.History.Add(new ChatMessage("assistant", chinese ? "好的，我知道了。" : "Good to know."));
        vm.History.Add(new ChatMessage(ChatMessage.ReportRole, Localizer.T("Task failed: {0}", task)) { Task = Report("failed", "The app that ran this was closed before it finished.", "Claude Code") });
        vm.History.Add(new ChatMessage("assistant", chinese ? "登录页还没修好，测试没有通过。" : "The login page is not fixed yet. A test failed."));
        vm.ReplyHtml = "";
        vm.Prompt = Localizer.T("Task finished: {0}", task);
        vm.PromptIsReport = true;
        vm.PromptTask = Report("completed", "", "Codex");
        vm.ReplyText = "";
        var expanded = vm.IsExpanded;
        vm.IsExpanded = false;
        await Settle();
        save("small-");
        vm.IsExpanded = true;
        vm.ReplyText = chinese ? "登录页已经修好，测试全部通过。" : "The login page is fixed and all tests pass.";
        await Settle();
        save("");
        await narrow();
        vm.MadeUpTokens = null;
        vm.IsExpanded = expanded;
        vm.History.Clear();
        vm.PromptIsReport = false;
        vm.PromptTask = null;
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = (prompt, text, html);
    }

    /// <summary>What the user sent: a short and a long message, and one with a picture.</summary>
    /// <summary>A conversation that went on with another agent, in both widths, and the menus of the header.</summary>
    private static async Task ShowHandoverAsync(OverlayWindow overlay, ViewModels.OverlayViewModel vm, bool chinese, Action<Visual, string> save)
    {
        var (prompt, text, html, label, width) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.ModelLabel, overlay.Width);
        var history = vm.History.ToList();
        vm.History.Clear();
        vm.History.Add(new ChatMessage("user", chinese ? "这个 Boss 怎么打？" : "How do I beat this boss?"));
        vm.History.Add(new ChatMessage("assistant", chinese ? "等它抬起双手再翻滚。" : "Roll when it raises both arms."));
        vm.History.Add(new ChatMessage(ChatMessage.DividerRole, Localizer.T("Continued with {0}", "Claude Code")));
        vm.History.Add(new ChatMessage("user", chinese ? "然后呢？" : "And then?"));
        vm.History.Add(new ChatMessage("assistant", chinese ? "打两下就退开。" : "Hit twice and step back."));
        vm.History.Add(new ChatMessage(ChatMessage.DividerRole, Localizer.T("Continued in a new session")));
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.ModelLabel) = (chinese ? "第二阶段呢？" : "What about phase two?", chinese ? "留意横扫，从左边绕过去。" : "Watch for the sweep and go around its left side.", "", "GPT-6.2 Sol · High");
        await Settle();
        save(overlay, "");
        overlay.Width = overlay.MinWidth;
        await Settle();
        save(overlay, "narrow-");
        overlay.Width = width;
        await Settle();
        var button = overlay.FindControl<Button>("AgentButton")!;
        var menu = (MenuFlyout)button.Flyout!;
        menu.ShowAt(button);
        await Settle();
        if (overlay.IsVisible && (menu.ItemsSource ?? menu.Items).OfType<MenuItem>().First().FindAncestorOfType<MenuFlyoutPresenter>() is { } shown) save(shown, "agents-");
        menu.Hide();
        vm.History.Clear();
        foreach (var message in history) vm.History.Add(message);
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.ModelLabel) = (prompt, text, html, label);
    }

    private static async Task ShowSentAsync(ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var (prompt, text, html) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml);
        var picture = SamplePicture();
        vm.History.Add(new ChatMessage("user", chinese ? "现在几点了？" : "What time is it?"));
        vm.History.Add(new ChatMessage("assistant", chinese ? "下午三点。" : "It's three in the afternoon."));
        vm.History.Add(new ChatMessage("user", string.Join("\n", Enumerable.Range(1, 16).Select(i => chinese ? $"第 {i} 行：登录页在会话过期后显示错误。" : $"Line {i}: the login page shows an error after the session expired."))));
        vm.History.Add(new ChatMessage("assistant", chinese ? "我来看看。" : "I'll have a look."));
        vm.ReplyHtml = "";
        vm.Prompt = chinese ? "这张图里的按钮为什么是灰色的？" : "Why is the button in this picture grey?";
        Attachment image = new(AttachmentKind.Image, Localizer.T("Image {0}", 1)) { Picture = picture };
        Attachment[] others = [new(AttachmentKind.File, chinese ? "登录流程.pdf" : "login-flow.pdf", @"C:\Sample\login-flow.pdf"), new(AttachmentKind.Folder, "website", @"C:\Sample\website"),
            new(AttachmentKind.Text, Localizer.T("Pasted text {0}", 1), Text: string.Join("\n", Enumerable.Range(1, 40).Select(i => $"log line {i}")))];
        vm.PromptAttachments = [image, .. others];
        foreach (var attachment in vm.PromptAttachments) vm.Attachments.Add(attachment);
        vm.OnAttachmentsChanged();
        vm.ReplyText = chinese ? "因为表单还没有填完。" : "Because the form is not complete yet.";
        // The message box became higher, which measured the room off the screen.
        await Settle();
        vm.ReplyMaxHeight = 900;
        await Settle();
        save("");
        vm.History.Clear();
        vm.PromptAttachments = [];
        vm.Attachments.Clear();
        vm.OnAttachmentsChanged();
        (vm.Prompt, vm.ReplyText, vm.ReplyHtml) = (prompt, text, html);
    }

    private static byte[] SamplePicture()
    {
        using var bitmap = new SkiaSharp.SKBitmap(640, 400);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        {
            canvas.Clear(new SkiaSharp.SKColor(0xFFE8EEF7));
            using var paint = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0xFF3973CE) };
            canvas.DrawRect(0, 0, 640, 60, paint);
            paint.Color = new SkiaSharp.SKColor(0xFF9AA3B2);
            canvas.DrawRoundRect(220, 280, 200, 60, 12, 12, paint);
        }
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Scheduled runs as lines of the task list and as cards of the conversation.</summary>
    private static async Task ShowScheduledAsync(ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var now = DateTime.UtcNow;
        AgentTaskView Sample(string id, string app, string name, AgentTaskStage stage, string zh, string en, int minutes, bool ended = false, string problem = "", bool canStop = false, bool canRetry = false) =>
            new(id, app, name, "", "", "ok-manager", chinese ? zh : en, stage, "", problem, "", now.AddMinutes(-minutes), ended ? now : null, false, canStop, canRetry, []) { Schedule = "s" + id, NeverSent = stage == AgentTaskStage.Missed };
        vm.ShowTaskList([
            Sample("1", "claude", "Claude Code", AgentTaskStage.Missed, "每周整理依赖更新", "Weekly look at dependency updates", 1500),
            Sample("2", "codex", "Codex", AgentTaskStage.Working, "每天审查 PR", "Daily pull request review", 4, canStop: true),
            Sample("3", "antigravity", "Antigravity", AgentTaskStage.Completed, "整理昨天的提交", "Sum up yesterday's commits", 9, ended: true),
        ], now);
        vm.SelectedTab = ViewModels.TaskTab.NeedsYou;
        await Settle();
        save("list");
        vm.ShowTaskList([], now);
        vm.SelectedTab = ViewModels.TaskTab.Running;
        var (prompt, text, html, expanded) = (vm.Prompt, vm.ReplyText, vm.ReplyHtml, vm.IsExpanded);
        TaskReport Report(string state, string title, string app, string project) => new("", state, title, app, project, "Do it", "OK", "", false) { IsScheduled = true };
        var (review, drink) = chinese ? ("每天审查 PR", "提醒我喝水") : ("Daily pull request review", "Remind me to drink");
        vm.IsExpanded = true;
        vm.History.Add(new ChatMessage(ChatMessage.ReportRole, Localizer.T("Scheduled task finished: {0}", review)) { Task = Report("completed", review, "Codex", "ok-manager") });
        vm.History.Add(new ChatMessage("assistant", chinese ? "两个 PR 可以合并，一个需要你决定。" : "Two pull requests can be merged, and one needs your decision."));
        vm.History.Add(new ChatMessage(ChatMessage.ReportRole, Localizer.T("A scheduled task is late: {1}", 1, chinese ? "每周整理依赖更新" : "Weekly look at dependency updates")));
        vm.History.Add(new ChatMessage("assistant", chinese ? "它本该昨天 09:00 运行。现在运行，还是跳过？" : "It was due yesterday at 09:00. Run it now, or skip it?"));
        (vm.Prompt, vm.PromptIsReport, vm.PromptTask, vm.ReplyHtml) = (Localizer.T("Scheduled task: {0}", drink), true, Report("started", drink, "Codex", ""), "");
        vm.ReplyText = chinese ? "该喝水了。" : "Time for a glass of water.";
        await Settle();
        save("cards");
        vm.History.Clear();
        (vm.Prompt, vm.PromptIsReport, vm.PromptTask, vm.ReplyText, vm.ReplyHtml, vm.IsExpanded) = (prompt, false, null, text, html, expanded);
    }

    /// <summary>The schedules in the settings, with made-up ones in a folder of their own.</summary>
    private static async Task ShowSchedulesAsync(SettingsWindow settings, bool chinese, Action<string> save)
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-schedules-");
        var vm = (ViewModels.SettingsViewModel)settings.DataContext!;
        try
        {
            var clock = new SampleClock();
            var schedules = new TaskSchedules(folder.FullName, clock);
            string Add(TaskSchedule schedule, string text)
            {
                schedules.Save(schedule, text, out var saved);
                return saved.Id;
            }
            void End(ScheduleRunState state, string problem, string result)
            {
                clock.Now += TimeSpan.FromSeconds(16);
                if (schedules.Check(new(true)) is { } due) schedules.End(due.Run.Id, state, problem, result);
            }
            schedules.Start(_ => null);
            var time = TimeOnly.FromDateTime(DateTime.Now.AddHours(-3));
            time = new(time.Hour, 0);
            var review = Add(new() { Name = chinese ? "每天审查 PR" : "Daily pull request review", Kind = ScheduleKind.Weekly, Time = time, Project = @"C:\Sample\ok-manager", App = "claude", GraceMinutes = 480, Late = LatePolicy.Run, CatchUpMinutes = 2880,
                Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] }, chinese ? "审查所有未合并的 PR，按紧急程度列出需要我决定的问题。不要合并任何内容。" : "Review all open pull requests. List what needs my decision, the most urgent first. Merge nothing.");
            schedules.RunNow(review);
            End(ScheduleRunState.Completed, "", chinese ? "两个 PR 可以合并，一个需要决定。" : "Two pull requests can be merged, and one needs a decision.");
            schedules.RunNow(review);
            End(ScheduleRunState.Failed, "The message was not delivered. stream disconnected before completion", "");
            Add(new() { Name = chinese ? "早间新闻" : "Morning news", Kind = ScheduleKind.AfterStart, Project = "side", App = "codex" }, "News");
            schedules.SetPaused(Add(new() { Name = chinese ? "提醒我喝水" : "Remind me to drink", Kind = ScheduleKind.Interval, EveryMinutes = 120, Project = TaskSchedule.Main, GraceMinutes = 15, Late = LatePolicy.Skip }, "Remind me."), true);
            vm.SampleSchedules = schedules;
            vm.ShowSchedules();
            settings.ShowPage("tasks");
            await Settle();
            var card = settings.FindControl<Control>("SchedulesCard")!;
            var scroller = card.FindAncestorOfType<ScrollViewer>()!;
            async Task Show(double down)
            {
                await Settle();
                scroller.Offset = new Vector(0, card.TranslatePoint(new Point(0, down), (Visual)scroller.Content!)!.Value.Y - 8);
                await Settle();
            }
            await Show(0);
            save("");
            foreach (var part in card.GetVisualDescendants().OfType<Expander>().Where(e => e.IsEffectivelyVisible).ToList()) part.IsExpanded = true;
            await Show(0);
            save("history-");
            foreach (var part in card.GetVisualDescendants().OfType<Expander>().ToList()) part.IsExpanded = false;
            vm.EditScheduleCommand.Execute(vm.Schedules[0]);
            await Show(120);
            save("edit-");
            vm.EditScheduleCommand.Execute(vm.Schedules[0]);
            vm.Schedules[0].ConfirmsDelete = true;
            await Show(0);
            save("delete-");
        }
        finally
        {
            vm.SampleSchedules = null;
            vm.ShowSchedules();
            folder.Delete(recursive: true);
        }
    }

    private sealed class SampleClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>One made-up task for each kind of line.</summary>
    private static void ShowTasks(ViewModels.OverlayViewModel vm, bool chinese)
    {
        var now = DateTime.UtcNow;
        AgentTaskView Sample(string id, AgentTaskStage stage, string zh, string en, int minutes, bool ended = false, string note = "", string problem = "", bool canStop = false, bool canRetry = false, params AgentTaskChange[] changes) =>
            new(id, "codex", "Codex", "", "", "website", chinese ? zh : en, stage, note, problem, chinese ? "修复登录页报错" : "Fix the login page", now.AddMinutes(-minutes), ended ? now : null, false, canStop, canRetry, changes);
        vm.ShowTaskList([
            Sample("1", AgentTaskStage.NeedsUser, "整理发布说明", "Write the release notes", 9, note: "Another app may be waiting for your approval in this chat. Check it there."),
            Sample("2", AgentTaskStage.Working, "修复登录页报错", "Fix the login page", 12, changes: new AgentTaskChange(chinese ? "保留旧按钮" : "Keep the old button", Delivery.NotSent)),
            Sample("3", AgentTaskStage.WaitsForTask, "审查修复", "Review the fix", 3, canStop: true),
            Sample("4", AgentTaskStage.Failed, "统计测试数量", "Count the tests", 1, ended: true, problem: "The message was not delivered. stream disconnected before completion", canRetry: true),
            Sample("5", AgentTaskStage.Unverified, "更新依赖", "Update the dependencies", 18, ended: true, problem: "It ended without a final answer, so it is not known whether the work is finished.")
        ], now);
        vm.SelectedTab = ViewModels.TaskTab.NeedsYou;
    }

    /// <summary>What tasks used, in the tips of the rings, and the conversation in the header.</summary>
    private static async Task ShowTokensAsync(OverlayWindow overlay, ViewModels.OverlayViewModel vm, bool chinese, Action<string> save, Action<Visual, string> saveTip)
    {
        var now = DateTime.UtcNow;
        AgentTaskView Sample(string app, string name, AgentTaskStage stage, string zh, string en, TokenUse? tokens, bool ended = true) =>
            new(name, app, name, "", "", "website", chinese ? zh : en, stage, "", "", "", now.AddMinutes(-75), ended ? now : null, false, !ended, false, []) { Tokens = tokens };
        vm.ShowTaskList([
            Sample("codex", "Codex", AgentTaskStage.Working, "修复登录页报错，并为会话过期的情况补充测试", "Fix the login page and add tests for a session that has expired", new(21_000, 160_000, 3_400) { Cost = 0.42m }, ended: false),
            Sample("claude", "Claude Code", AgentTaskStage.Completed, "审查修复", "Review the fix", new(240_000, 2_100_000, 31_000, AtLeast: true) { Cost = 2.54m }),
            Sample("antigravity", "Antigravity", AgentTaskStage.Completed, "统计测试数量", "Count the tests", null)
        ], now);
        vm.SelectedTab = ViewModels.TaskTab.Completed;
        vm.ShowMadeUpFacts(new(new(979_000, 6_340_000, 61_600, AtLeast: true) { Cost = 14.25m, CostAtLeast = true }, new(261_000, 2_260_000, 34_400, AtLeast: true) { Cost = 2.96m }, new TimeSpan(2, 14, 0), false));
        await Settle();
        save("");
        foreach (var ring in overlay.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("usage") && b.IsEffectivelyVisible).ToList())
        {
            // With something to press, it has a popup instead of a tip.
            if (ToolTip.GetTip(ring) == null && ring.FindAncestorOfType<Controls.UsageRing>() is { } header)
            {
                await SaveSheetAsync(header, header.TakeOver != null ? "chat" : header.Agent!.App);
                if (header.TakeOver != null) await SaveSheetAsync(header, "chat-reset", () => header.Agent!.AskResetCommand.Execute(null));
                continue;
            }
            ToolTip.SetIsOpen(ring, true);
            await Settle();
            saveTip((ToolTip)ToolTip.GetTip(ring)!, ((ViewModels.UsageAgent)ring.DataContext!).App);
            ToolTip.SetIsOpen(ring, false);
        }
        vm.SelectedTab = ViewModels.TaskTab.Running;
        // With a global reset, the ring of a task has a popup too.
        ShowUsage(vm, new(now.AddHours(23.99), GlobalResets.Site, GlobalResets.Url));
        await Settle();
        foreach (var ring in overlay.GetVisualDescendants().OfType<Controls.UsageRing>().Where(r => r is { IsEffectivelyVisible: true, Agent.App: "codex" }).ToList())
            await SaveSheetAsync(ring, ring.TakeOver != null ? "chat-global" : "codex-global");
        // Without any limits: not read yet, no program, and no sign-in.
        vm.ShowMadeUpUsage([new("codex", [], default), new("claude", [], now, UsageLimits.NotInstalled), new("antigravity", [], now, UsageLimits.SignedOut)]);
        await SaveSheetAsync(overlay.FindControl<Controls.UsageRing>("ChatUsageRing")!, "chat-empty");
        ShowUsage(vm);
        async Task SaveSheetAsync(Controls.UsageRing header, string name, Action? then = null)
        {
            header.Open();
            then?.Invoke();
            await Settle();
            saveTip(header.Body, name);
            header.Close();
        }
        var width = overlay.Width;
        overlay.Width = overlay.MinWidth;
        await Settle();
        save("-narrow");
        overlay.Width = width;
        vm.ShowMadeUpFacts(null);
        await Settle();
    }

    /// <summary>One made-up task while it runs and with a long result.</summary>
    private static async Task ShowTaskDetailsAsync(OverlayWindow overlay, ViewModels.OverlayViewModel vm, bool chinese, Action<string> save)
    {
        var read = vm.ReadTask;
        var (request, result) = chinese ? (TaskSampleChinese.Request, TaskSampleChinese.Result) : (TaskSampleEnglish.Request, TaskSampleEnglish.Result);
        var steps = chinese ? "我先看一下登录页的代码。\n\n找到原因了：会话过期后没有**重新登录**。现在修复 `Login.cs`。"
            : "I'll look at the code of the login page first.\n\nFound it: an expired session never **signs in again**. Fixing `Login.cs` now.";
        var began = DateTime.UtcNow;
        AgentTaskStep Step(string id, string zh, string en, int ago, int took) => new(id, chinese ? zh : en, began.AddSeconds(-ago), took < 0 ? null : began.AddSeconds(took - ago), took < 0);
        vm.ReadTask = _ => new(request, steps, false, false)
        {
            Steps = [Step("1", "Read: Login.cs", "Read: Login.cs", 190, 0), Step("2", "查找会话过期的处理", "Find where an expired session is handled", 171, 4),
                Step("3", "Edit: Login.cs", "Edit: Login.cs", 140, 1), Step("4", "运行登录页的测试", "Run the tests of the login page", 128, -1)]
        };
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
        vm.TaskRequestOpen = true;
        await Settle();
        save("request");
        vm.ReadTask = _ => new(string.Join("\n\n", Enumerable.Repeat(request, 4)), result, true, true);
        vm.RefreshOpenTask();
        await Settle();
        save("request-long");
        vm.TaskRequestOpen = false;
        // The same task when it went on after an interruption.
        vm.ReadTask = _ => new(chinese ? "请继续刚才中断的任务。" : "Please go on with the interrupted task.", result, true, true)
        {
            Earlier = [new(request, steps, "Skyreach was closed before this task finished. Its chat shows how far it got.")]
        };
        vm.ShowTaskList([new("2b", "codex", "Codex", "", "", "website", chinese ? "修复登录页报错" : "Fix the login page", AgentTaskStage.Completed, "", "", "", now.AddMinutes(-12), now, false, false, false, []) { Continues = ["2"] }], now);
        vm.TaskRequestOpen = true;
        await Settle();
        save("request-short");
        foreach (var part in overlay.FindControl<Control>("TaskEarlier")!.GetVisualDescendants().OfType<Expander>()) part.IsExpanded = true;
        vm.ReplyMaxHeight = 900;
        await Settle();
        save("continued");
        // The rest of the result, which needs scrolling.
        vm.ReplyMaxHeight = 1100;
        await Settle();
        overlay.FindControl<ScrollViewer>("TaskScroller")!.ScrollToEnd();
        await Settle();
        save("done-end");
        vm.CloseTaskCommand.Execute(null);
        vm.ReadTask = read;
    }

    /// <summary>A long result with the headings, lists and tables that a chat really writes.</summary>
    private static class TaskSampleEnglish
    {
        public const string Request = """
        Please make the entries of the task list clickable, so that a task can be read in full while it runs and after it ended.

        Choose the interaction yourself. Make sure that a long result is easy to read, and check what happens when a running task completes. Look at the working tree first and preserve unrelated work. Test the change, review the diff and commit it locally without pushing.

        Report how to use it, the verification results and any limitations.
        """;
        public const string Result = """
        You can now click any entry in the task list to read that task in full, whether it's running or finished. The change is committed locally and not pushed.

        ## How it works
        I chose a click over hovering because the overlay moves with the mouse, and a long result has to stay put, scroll and be selectable.

        - **Open:** hover the overlay, click **Tasks**, then click an entry. Its details replace the conversation and can grow to the height of the screen.
        - **While running:** you see what the other chat has written so far. It follows new text only if you're at the end, so scrolling up isn't interrupted.
        - **Go back:** the arrow or Esc returns to the list.

        ### What changes on completion
        1. The view switches to the result, starting at its first line.
        2. It stays open when Skyreach reports the result:
           - in the chat, and
           - by voice.
        3. The entry stays in the list for an hour.

        ## Verification

        | Check | Result | Notes |
        |---|---|---|
        | Unit tests | 726 passed | 9 opt-in checks were skipped |
        | Interface tests | 132 passed | Run without a visible window |
        | Live run | Passed | Progress, then a 60-line result |

        The view reads the text with `AgentTasks.Read`:

        ```csharp
        if (session.Expired) await SignInAsync();
        ```

        ## Limitations
        - You see the other chat's messages, not its commands or thinking.
        - Progress shows roughly the last 20,000 characters. Results are never cut.
        - After a restart, a running task may not show its request until it ends.

        > A finished task that Skyreach has already reported is gone after a restart.

        ## Next steps
        1. Open a task that is running.
        2. Scroll up while it writes.
        3. Wait for its result.
        4. Select some text.
        5. Copy the whole result.
        6. Press Esc.
        7. Open another task.
        8. Ask a new question.
        9. Open the task again.
        10. Read the end of a long request, which should wrap to a second line with the same indent as the first one.
        11. Restart Skyreach.
        """;
    }

    private static class TaskSampleChinese
    {
        public const string Request = """
        请让任务列表中的条目可以点击，这样任务在运行时和结束后都能完整查看。

        交互方式由你决定。请确保较长的结果易于阅读，并检查运行中的任务完成时会发生什么。先查看工作区，保留无关的改动。测试并检查改动，然后在本地提交，不要推送。

        请说明使用方法、验证结果和限制。
        """;
        public const string Result = """
        现在可以点击任务列表中的任意条目，完整查看该任务，无论它正在运行还是已经结束。改动已在本地提交，没有推送。

        ## 使用方法
        我选择点击而不是悬停，因为悬浮窗会随鼠标移动，而较长的结果需要固定显示、可以滚动和选择。

        - **打开：**将鼠标移到悬浮窗上，点击**任务**，再点击一个条目。详情会代替对话显示，高度可以达到屏幕高度。
        - **运行时：**显示另一个聊天目前写下的内容。只有在末尾时才会跟随新内容，向上滚动不会被打断。
        - **返回：**点击箭头或按 Esc 回到列表。

        ### 完成时的变化
        1. 切换为结果，并从第一行开始显示。
        2. Skyreach 报告结果时，详情保持打开：
           - 在聊天中报告；
           - 用语音报告。
        3. 条目会在列表中保留一小时。

        ## 验证

        | 检查 | 结果 | 说明 |
        |---|---|---|
        | 单元测试 | 726 项通过 | 跳过 9 项可选检查 |
        | 界面测试 | 132 项通过 | 运行时不显示窗口 |
        | 实际运行 | 通过 | 先显示进度，再显示 60 行结果 |

        内容通过 `AgentTasks.Read` 读取：

        ```csharp
        if (session.Expired) await SignInAsync();
        ```

        ## 限制
        - 只显示另一个聊天的消息，不显示它的命令或思考过程。
        - 进度大约显示最后 20,000 个字符，结果不会被截断。
        - 重启后，运行中的任务可能要到结束时才显示要求。

        > Skyreach 已经报告过的已结束任务，在重启后不再显示。
        """;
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
