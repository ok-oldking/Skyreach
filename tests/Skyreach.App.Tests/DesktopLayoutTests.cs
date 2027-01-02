using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>Where the full view and the settings put things, in both languages and at both usual widths. Set SKYREACH_LOOK to a folder for the pictures.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task SingleAgentTransitionClosesOpenEditorsAndWithdrawsOffers() => Run(async (host, vm, _) =>
    {
        var agents = host.Agents;
        var draft = Task_("draft", AgentTaskStage.Draft) with { CanSend = true };
        var queue = Task_("queue", AgentTaskStage.Queued) with { CanEditQueue = true };
        var wait = Task_("wait", AgentTaskStage.WaitsForReset) with
        {
            CanSwitchAtLimit = true, ResumeAt = Now.AddHours(1), QuotaBlocks = ["queue"],
            SwitchOffers = [new("claude", "Claude Code", "")]
        };
        vm.ShowTaskList([draft, queue, wait], Now);
        var editor = vm.Tasks.Single(t => t.Id == "queue");
        editor.BeginAssignment(agents);
        vm.Tasks.Single(t => t.Id == "draft").ChoosingAgent = true;
        Assert.True(editor.ShowChoices);
        Assert.True(vm.Tasks.Single(t => t.Id == "wait").OffersSwitch);
        host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready)]));
        vm.ShowTaskList([draft, queue, wait], Now);
        Assert.Same(editor, vm.Tasks.Single(t => t.Id == "queue"));
        Assert.All(vm.Tasks, item =>
        {
            Assert.False(item.CanEdit || item.OffersSwitch || item.ShowChoices);
            Assert.Empty(item.AgentChoices);
            Assert.Empty(item.SwitchChoices);
            Assert.DoesNotContain("codex", item.State, StringComparison.OrdinalIgnoreCase);
        });
        Assert.True(vm.Tasks.Single(t => t.Id == "draft").CanSend);
        var notice = new TaskNotice("wait", "codex", "Codex", "Review", TaskNoticeKind.WaitingForReset, wait.ResumeAt)
            { Alternatives = ["Claude Code"] };
        var spoken = OverlayViewModel.FormatTaskNotice(notice, Now, single: true);
        Assert.Contains("resume automatically", spoken);
        Assert.DoesNotContain("Codex", spoken);
        Assert.DoesNotContain("switch", spoken);
        host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready), ("claude", AgentReadiness.Ready)]));
        vm.ShowTaskList([draft, queue, wait], Now);
        Assert.True(editor.CanEdit);
        Assert.True(vm.Tasks.Single(t => t.Id == "wait").OffersSwitch);
        await Drawn();
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    [InlineData(900, "zh")]
    [InlineData(900, "en")]
    public Task SingleAgentLayoutKeepsActionsAndModel(int width, string language) => Run(async (host, vm, _) =>
    {
        host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready)]));
        var window = Overlay(host, vm, width, language);
        var settings = new SettingsViewModel(host);
        var panel = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.ShowMadeUpUsage([new("codex", [new("", 300, 80, DateTime.UtcNow.AddHours(1))], DateTime.UtcNow)]);
            await Drawn();
            var draft = Task_("draft", AgentTaskStage.PendingDispatch, Say(language, "检查设置", "Check settings")) with
            {
                CanSend = true, CountdownLeft = TimeSpan.FromSeconds(12), Selection = "Old recommendation"
            };
            var queue = Task_("queue", AgentTaskStage.Queued, Say(language, "修改登录页", "Update login")) with { CanEditQueue = true };
            vm.ShowTaskList([draft, queue], Now);
            await Drawn();
            Assert.DoesNotContain("Codex", vm.ChatHeading);
            Assert.False(window.FindControl<PathIcon>("AgentMark")!.IsVisible);
            Assert.Null(window.FindControl<UsageRing>("ChatUsageRing")!.All);
            var menu = (MenuFlyout)window.FindControl<Button>("AgentButton")!.Flyout!;
            Assert.DoesNotContain(menu.ItemsSource!.OfType<MenuItem>(), m => m.GroupName == "agent");
            Assert.Contains(menu.ItemsSource!.OfType<MenuItem>(), m => Equals(m.Header, Localizer.T("Model")));
            Assert.All(vm.Tasks, item =>
            {
                Assert.False(item.CanEdit || item.ShowAssignment || item.ShowChoices);
                Assert.Empty(item.QuotaApps);
                Assert.Empty(item.Notes);
                Assert.DoesNotContain("Codex", item.Caption);
                Assert.DoesNotContain("Codex", item.State);
            });
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var buttons = list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.DoesNotContain(buttons, b => b.Classes.Contains("assignment") || b.Classes.Contains("editAssignment"));
            var send = Assert.Single(buttons, b => b.Classes.Contains("sendDraft"));
            Assert.True(On(send, window).Right <= width && On(send, window).Bottom <= window.Bounds.Height);
            Look(window, $"single-overlay-{width}-{language}");

            panel.Show();
            (panel.Width, panel.Height) = (width, 844);
            panel.ShowPage("tasks");
            await Drawn();
            Assert.False(panel.FindControl<Border>("QuotaCard")!.IsVisible);
            Assert.True(panel.FindControl<ComboBox>("TaskConfirmationBox")!.IsEffectivelyVisible);
            Look(panel, $"single-settings-{width}-{language}");
            host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready), ("claude", AgentReadiness.Unknown)]));
            await Drawn();
            Assert.True(panel.FindControl<Border>("QuotaCard")!.IsVisible);
            Assert.True(window.FindControl<PathIcon>("AgentMark")!.IsVisible);
            Assert.Contains(menu.ItemsSource!.OfType<MenuItem>(), m => m.GroupName == "agent");
        }
        finally { panel.Close(); window.Close(); }
    });

    private static string Say(string language, string zh, string en) => language == "zh" ? zh : en;

    private static Rect On(Visual control, Visual over) => new(control.TranslatePoint(default, over)!.Value, control.Bounds.Size);

    private static OverlayWindow Overlay(Skyreach.App.Services.AppHost host, OverlayViewModel vm, int width, string language)
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        // The narrow ones are as high as a phone.
        if (width < 520) host.Settings.ExpandedReplyHeight = 844 - 228 - 88;
        return new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = ThemeVariant.Dark, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
    }

    /// <summary>Only empty room is between the cards and the chat.</summary>
    private static void NoLineAboveTheChat(Window window, Control last)
    {
        var (top, chat) = (On(last, window).Bottom, On(window.FindControl<Panel>("Conversation")!, window));
        Assert.InRange(chat.Top - top, 6, 18);
        using var picture = window.CaptureRenderedFrame()!;
        var (pixels, scale) = (PetSpriteTests.Pixels(picture), window.RenderScaling);
        // The middle, without the round corners and the scroll bar.
        var (left, right) = ((int)((chat.Left + chat.Width / 4) * scale), (int)((chat.Left + chat.Width * 3 / 4) * scale));
        for (var y = (int)Math.Ceiling(top * scale) + 1; y < (int)(chat.Top * scale) - 1; y++)
            for (var x = left; x < right; x++)
                for (var i = 0; i < 3; i++)
                {
                    var at = (y * picture.PixelSize.Width + x) * 4 + i;
                    Assert.True(Math.Abs(pixels[at] - pixels[at + picture.PixelSize.Width * 4]) < 8, $"something is drawn at {x},{y} between {top} and {chat.Top}");
                }
    }

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task PermissionsAndDraftsAreAboveTheBoardUntilResolved(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
        var area = window.FindControl<ScrollViewer>("TaskArea")!;
        var scroll = window.FindControl<ScrollViewer>("ActiveTaskList")!;
        using var lifetime = new CancellationTokenSource();
        Task<string?> Ask(string name, CancellationToken token) => Services.McpApproval.AskAsync(vm,
            new(McpAction.Connect, name, string.Join("\n", Enumerable.Repeat("https://localhost/example", 18)), EnterBearer: true), token);
        try
        {
            window.Show();
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.Prompt = "Question";
            vm.ReplyText = string.Join("\n", Enumerable.Repeat("Chat history", 50));
            var empty = Ask("First MCP", lifetime.Token);
            await Drawn();
            Assert.True(vm.ShowTasks && vm.HasPermission);
            Assert.Equal(1, list.ItemCount);
            Control Panel(int index = 0) => list.ContainerFromIndex(index)!;
            Button Action(string name, int index = 0) => Assert.Single(Panel(index).GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == name);
            var cancel = Action(Say(language, "取消", "Cancel"));
            var approve = Action(Say(language, "确认", "Approve"));
            var secret = Assert.Single(Panel().GetVisualDescendants().OfType<TextBox>(), b => b.IsEffectivelyVisible);
            Assert.Equal('●', secret.PasswordChar);
            Assert.True(cancel.Focus());
            var chat = window.FindControl<ScrollViewer>("ReplyScroller")!;
            var top = On(area, window).Top;
            chat.ScrollToHome();
            await Drawn();
            Assert.Equal(top, On(area, window).Top);
            Assert.True(On(area, window).Bottom <= On(window.FindControl<Panel>("Conversation")!, window).Top + 1);
            Assert.True(On(approve, area).Bottom <= area.Bounds.Height + 1);
            Assert.True(On(approve, area).Right <= area.Bounds.Width + 1);
            Assert.DoesNotContain("First MCP", vm.ReplyText);
            Assert.Empty(vm.History);
            Look(window, $"pinned-mcp-{width}-{language}");
            NoLineAboveTheChat(window, Panel());
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Drawn();
            Assert.True(empty.IsCompleted);
            Assert.Null(await empty);
            Assert.False(vm.HasPinnedPrompt || vm.ShowTasks);
            var rows = Enumerable.Range(1, 8).Select(i => Task_("run" + i, AgentTaskStage.Working, "Work " + i)).ToArray();
            vm.ShowTaskList(rows, Now);
            await Drawn();
            scroll.ScrollToEnd();
            await Drawn();
            Assert.True(scroll.Offset.Y > 0);
            string[] work = [.. rows.Select(r => r.Id)];
            using var withdrawn = new CancellationTokenSource();
            var first = Ask("Pending", withdrawn.Token);
            var second = Ask("Next", lifetime.Token);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Default);
            // Both are there at once, and the work stays below them.
            Assert.Equal(["permission", "permission", .. work], Rows(vm));
            Assert.Equal(0, scroll.Offset.Y);
            await Drawn();
            Assert.True(scroll.IsEffectivelyVisible);
            var (stale, mine) = (Action(Say(language, "确认", "Approve")), Action(Say(language, "确认", "Approve"), 1));
            Assert.NotSame(stale, mine);
            // The list goes as far as the last of its cards.
            scroll.ScrollToEnd();
            await Drawn();
            var last = list.ContainerFromIndex(list.ItemCount - 1)!;
            Assert.True(On(last, scroll).Bottom <= scroll.Bounds.Height + 1 && On(last, scroll).Top >= 0);
            scroll.ScrollToHome();
            withdrawn.Cancel();
            await Drawn();
            Assert.Null(await first);
            stale.RaiseEvent(new(Button.ClickEvent));
            Assert.False(second.IsCompleted);
            // The other request is the same as before.
            Assert.Same(mine, Action(Say(language, "确认", "Approve")));
            var a = Task_("d1", AgentTaskStage.Draft, "First draft", canStop: true) with { CanSend = true };
            var b = a with { Id = "d2", Summary = "Second draft" };
            vm.ShowTaskList([.. rows, a, b], Now);
            Assert.Equal(["permission", "d1", "d2", .. work], Rows(vm));
            await Drawn();
            Look(window, $"pinned-mixed-{width}-{language}");
            mine.RaiseEvent(new(Button.ClickEvent));
            await Drawn();
            Assert.Equal("", await second);
            Assert.False(vm.HasPermission);
            Assert.Equal(["d1", "d2", .. work], Rows(vm));
            var send = Assert.Single(list.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Button>(), btn => btn.IsEffectivelyVisible && btn.Classes.Contains("sendDraft"));
            Assert.True(send.Focus());
            Assert.True(On(send, area).Bottom <= area.Bounds.Height + 1);
            Look(window, $"pinned-draft-{width}-{language}");
            NoLineAboveTheChat(window, scroll);
            vm.ShowTaskList([.. rows, b], Now);
            await Drawn();
            Assert.Equal(["d2", .. work], Rows(vm));
            vm.ShowTaskList(rows, Now);
            await Drawn();
            Assert.False(vm.HasPinnedPrompt);
            Assert.Equal(work, Rows(vm));
            vm.ShowTaskList([], Now);
            await Drawn();
            Assert.False(vm.ShowTasks);
            var command = AgentReport.Prompt("prompt:1", "1", "Codex", "Check", "", "", "web", "Check", "Approval")
                .ForCommand("Write-Output " + new string('x', 240), cancelsTurn: true, assessed: false);
            var commandPanel = Services.McpApproval.CommandPanel(vm, command);
            vm.AddPermission(commandPanel);
            await Drawn();
            Assert.True(vm.ShowTasks && vm.HasPermission);
            var deny = Action(Say(language, "拒绝并停止本轮", "Deny and stop turn"));
            Assert.True(deny.Focus());
            var allow = Action(Say(language, "仅批准这一次", "Approve once"));
            Assert.True(On(deny, area).Bottom <= area.Bounds.Height + 1);
            Assert.True(On(deny, area).Right <= area.Bounds.Width + 1);
            Assert.True(On(allow, area).Bottom <= area.Bounds.Height + 1);
            Assert.Single(window.GetVisualDescendants().OfType<TaskReportCard>(), c => c.IsEffectivelyVisible);
            Look(window, $"pinned-command-{width}-{language}");
            NoLineAboveTheChat(window, Panel());
            vm.RemovePermission(commandPanel);
            var closing = Ask("Closed", lifetime.Token);
            await Drawn();
            Assert.True(vm.HasPermission);
            window.Close();
            Assert.Null(await closing);
            Assert.False(vm.HasPermission);
        }
        finally { lifetime.Cancel(); if (window.IsVisible) window.Close(); }
    });

    [Theory]
    [InlineData(360, "en")]
    [InlineData(360, "zh")]
    [InlineData(390, "en")]
    [InlineData(390, "zh")]
    [InlineData(520, "en")]
    [InlineData(520, "zh")]
    [InlineData(700, "en")]
    [InlineData(700, "zh")]
    public Task UnifiedTasksFitFourAcrossProjectsAndScrollToActions(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            (vm.Prompt, vm.ReplyText) = (S("现在进度如何？", "How is it going?"), S("两项任务正在运行。", "Two tasks are running."));
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var scroll = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var rows = new[]
            {
                Task_("run", AgentTaskStage.Working, S("检查登录页布局", "Check the login page"), canStop: true),
                Task_("side", AgentTaskStage.Working, S("查询设备兼容性", "Check device support")) with { Project = S("侧聊", "Side chat") },
                Task_("ask", AgentTaskStage.NeedsUser, S("更新依赖", "Update dependencies"), canStop: true) with { Attention = S("允许访问包管理源吗？", "Allow access to the package feed?") },
                Task_("later", AgentTaskStage.Queued, S("检查设置", "Check settings"), canStop: true) with { ProjectKey = "web", Position = 2, Movable = true },
                Task_("other", AgentTaskStage.Queued, S("检查通知", "Check notifications"), canStop: true) with { ProjectKey = "desktop", Project = "Desktop", Position = 1, Movable = true },
                Task_("next", AgentTaskStage.Queued, S("修改配置", "Change configuration"), canStop: true) with { ProjectKey = "web", Position = 1, Movable = true },
                Task_("last", AgentTaskStage.WaitsForReset, S("整理文档", "Organize docs"), canStop: true) with { ResumeAt = Now.AddMinutes(35) }
            };
            Control[] Visible(int most = 4)
            {
                var visible = Enumerable.Range(0, list.ItemCount).Select(i => list.ContainerFromIndex(i)!)
                    .Where(c => On(c, scroll).Bottom > 0.5 && On(c, scroll).Top < scroll.Bounds.Height - 0.5).ToArray();
                Assert.InRange(visible.Length, 1, most);
                Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
                foreach (var card in visible)
                {
                    foreach (var button in card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                        Assert.InRange(On(button, card).Right, 0, card.Bounds.Width + 0.5);
                    var badge = Assert.Single(card.GetVisualDescendants().OfType<TaskBadge>());
                    var item = (TaskItem)card.DataContext!;
                    Assert.Equal(new Size(24, 24), badge.Bounds.Size);
                    var icon = Assert.IsType<PathIcon>(badge.Child);
                    Assert.Equal(new Size(12, 12), icon.Bounds.Size);
                    Assert.Same(Application.Current!.FindResource(item.NeedsUser ? "AttentionBrush" : item.QueuedOnDesktop ? "MutedTextBrush" : "AccentBrush"), icon.Foreground);
                    Assert.Equal(item.IsRunning && !item.NeedsUser && !vm.ReducedMotion, badge.Classes.Contains("moving"));
                    var details = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("task"));
                    Assert.Equal(10, On(details, card).Left - On(badge, card).Right, 1);
                    Assert.Equal(item.AccessibleName, AutomationProperties.GetName(details));
                    if (item.Movable) Assert.Equal(Localizer.T("Drag to reorder within this project"), AutomationProperties.GetHelpText(details));
                    Assert.Contains(item.Project, item.AccessibleName);
                }
                return visible;
            }
            for (int count = 0; count <= rows.Length; count++)
            {
                vm.ShowTaskList(rows.Take(count).ToArray(), Now);
                await Drawn();
                scroll.ScrollToHome();
                await Drawn();
                Assert.Equal(count, vm.VisibleTasks.Count);
                if (count == 0) { Assert.False(scroll.IsEffectivelyVisible); continue; }
                var shown = Visible();
                Assert.True(On(shown[^1], scroll).Bottom <= scroll.Bounds.Height + 1, $"{count} {On(shown[^1], scroll)} in {scroll.Bounds} at {scroll.Offset}");
                if (count == 4 || count == 7) Look(window, $"unified-{width}-{language}-{count}");
                NoLineAboveTheChat(window, scroll);
            }
            Assert.Equal(["ask","run","side","next","other","later","last"], Ids(vm.VisibleTasks));
            Assert.False(vm.VisibleTasks[0].IsWorking);
            Assert.True(vm.VisibleTasks[3].QueuedOnDesktop);
            for (var i = 1; i <= 3; i++)
            {
                scroll.Offset = new Vector(0, (scroll.Extent.Height - scroll.Viewport.Height) * i / 4);
                await Drawn();
                // Parts of two cards can be visible at opposite edges.
                Visible(most: 5);
            }
            scroll.ScrollToEnd();
            await Drawn();
            Assert.Equal("last", ((TaskItem)Visible(most: 5)[^1].DataContext!).Id);
            Look(window, $"unified-end-{width}-{language}");
            Assert.Null(window.FindControl<Control>("TaskTabs"));
            vm.ShowTaskList(rows.Where(t => t.Id != "side").ToArray(), Now);
            vm.IsReplyPending = true;
            vm.SearchChanged("lookup", true, Now);
            vm.UpdateSearch(Now.AddSeconds(10));
            scroll.ScrollToHome();
            await Drawn();
            Assert.Equal(7, vm.VisibleTasks.Count);
            var query = Assert.Single(vm.VisibleTasks, t => t.IsSearch);
            var queryCard = list.ContainerFromIndex(vm.VisibleTasks.IndexOf(query))!;
            scroll.Offset = new Vector(0, On(queryCard, list).Top);
            await Drawn();
            Look(window, $"unified-search-{width}-{language}");
            Assert.Contains(queryCard, Visible(most: 5));
            vm.SearchChanged("lookup", false, Now.AddSeconds(11));
            vm.IsReplyPending = false;
            Assert.DoesNotContain(vm.VisibleTasks, row => row.IsSearch);
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(360, "en")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    public Task TaskRowsScrollContinuouslyAcrossWaitingCards(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        host.Settings.ExpandedReplyHeight = 844 - 228 - (width < 520 ? 88 : 0);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            vm.KeepExpanded = true;
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            await Drawn();
            var outer = window.Bounds.Size;
            Assert.Equal(new Size(width, 844), outer);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var scroll = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var title = string.Concat(Enumerable.Repeat(Say(language, "检查前置任务的运行状态", "Check prerequisite status "), 6));
            var reason = Say(language, "等待前置任务", "Waiting for prerequisite");
            AgentTaskView[] tasks = [.. Working(3), .. Enumerable.Range(1, 6).Select(i =>
                Task_("q" + i, AgentTaskStage.WaitsForTask, title, canStop: true) with
                { WaitsFor = "build", Blocked = reason, Position = i, Movable = true, CanEditQueue = true })];
            Control Row(int i) => list.ContainerFromIndex(i)!;
            Rect Bounds(int i) => On(Row(i), scroll);
            foreach (var count in new[] { 1, 4, tasks.Length })
            {
                vm.ShowTaskList(tasks[..count], Now);
                await Drawn();
                Assert.Equal(outer, window.Bounds.Size);
                Assert.Equal(Bounds(Math.Min(count, 4) - 1).Bottom, scroll.Viewport.Height, 1);
                NoLineAboveTheChat(window, scroll);
                Look(window, $"rows-{width}-{language}-{count}");
            }

            var point = On(scroll, window).Center;
            window.MouseWheel(point, new Vector(0, -0.5));
            await Drawn();
            Look(window, $"rows-{width}-{language}-wheel");
            var offset = scroll.Offset;
            Assert.InRange(offset.Y, 1, Bounds(0).Height - 1);
            Assert.Equal(-offset.Y, Bounds(0).Top, 1);
            var incoming = new Point(30, scroll.Viewport.Height - offset.Y / 2);
            Assert.True(scroll.InputHitTest(incoming) is Visual hit && Row(4).IsVisualAncestorOf(hit),
                $"Offset {offset}, viewport {scroll.Viewport}, fifth {Bounds(4)}, clip {list.Clip?.Bounds}, row heights {Bounds(0).Height}, {Bounds(3).Height}");
            Assert.InRange(Bounds(3).Height - Bounds(0).Height, -2, 2);
            Assert.DoesNotContain(Row(3).GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == reason);
            var label = Row(3).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskTitle"));
            Assert.Single(label.TextLayout.TextLines);
            foreach (var action in Row(3).GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chip")))
            {
                Assert.True(On(label, Row(3)).Right <= On(action, Row(3)).Left);
                Assert.InRange(On(action, Row(3)).Right, 0, Bounds(3).Width);
            }
            vm.ShowTaskList(tasks, Now.AddSeconds(3));
            await Drawn();
            Assert.Equal(offset, scroll.Offset);
            var review = Result("t1", 1, title);
            var routine = Result("t2", 2) with { HasDetailedResult = false };
            vm.ShowTaskList([review, routine, .. tasks[2..]], Now.AddSeconds(4));
            await Drawn();
            Assert.Equal(offset, scroll.Offset);
            Assert.Equal("t1", vm.VisibleTasks[0].Id);
            Assert.DoesNotContain(vm.VisibleTasks, t => t.Id == "t2");
            Assert.Contains(Row(0).GetVisualDescendants().OfType<TaskBadge>(), b => b.IsEffectivelyVisible && b.Mark == TaskMark.Completed);
            window.MouseWheel(point, new Vector(0, 0.25));
            await Drawn();
            Assert.InRange(scroll.Offset.Y, 1, offset.Y - 1);
            // A taller card above shorter rows still fits with the next three.
            var first = Row(0).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskTitle"));
            first.FontSize = 26;
            await Drawn();
            Assert.True(Bounds(0).Height > Bounds(1).Height);
            Assert.Equal(On(Row(3), list).Bottom, scroll.Viewport.Height, 1);
            scroll.ScrollToEnd();
            await Drawn();
            Assert.Equal(scroll.Viewport.Height, Bounds(list.ItemCount - 1).Bottom, 1);
            Assert.Equal("q6", vm.VisibleTasks.Last().Id);
            Assert.Equal(outer, window.Bounds.Size);
            vm.ShowTaskList(tasks[..4], Now);
            await Drawn();
            var four = scroll.Viewport.Height;
            vm.ShowTaskList([review, routine, .. tasks[2..4]], Now.AddSeconds(5));
            await Drawn();
            Assert.True(scroll.Viewport.Height < four);
            Assert.Equal(Bounds(2).Bottom, scroll.Viewport.Height);
            Assert.Equal(default, scroll.Offset);
            vm.ReadTask = _ => new("Request", "Detailed findings", true, true);
            await OpenCard(window, vm, review.Id);
            Assert.Equal("Detailed findings", vm.TaskMarkdown);
            Assert.Equal(["t3", "q1"], Ids(vm.VisibleTasks));
            vm.CloseTaskCommand.Execute(null);
            vm.ShowTaskList(tasks[3..4], Now);
            await Drawn();
            var waiting = scroll.Viewport.Height;
            vm.ShowTaskList([tasks[3] with { Blocked = "", WaitsFor = "", Stage = AgentTaskStage.Queued }], Now);
            await Drawn();
            Assert.Equal(waiting, scroll.Viewport.Height);
            Assert.Equal(Bounds(0).Height, scroll.Viewport.Height);
            Assert.Equal(outer, window.Bounds.Size);
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task OnlyASecondAnswerStopsWorkThatHasBegun(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var other = new UiFakeOther(state.Directory.CreateSubdirectory("skyreach-desktop").FullName) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            foreach (var summary in new[] { Say(language, "修复登录页的布局", "Fix the sign-in layout"), Say(language, "更新说明文档", "Update the guide") })
            {
                var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project = other.Project, app = other.App, message = summary, summary, dispatch = "immediate" }), true, default);
                Assert.False(sent.Error, sent.Text);
            }
            await Until(() => other.Starts == 1 && agents.Snapshot().Any(t => t.Stage == AgentTaskStage.Working));
            vm.RefreshTasks();
            await Drawn();
            var row = vm.VisibleTasks.First();
            Button Named(string name) => window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains(name) && b.DataContext == row);
            async Task Press(string name)
            {
                Assert.True(Named(name).IsEffectivelyVisible);
                Click(window, Named(name), new Rect(Named(name).Bounds.Size).Center);
                await Drawn();
            }
            Assert.Equal(Say(language, "停止", "Stop"), Named("askStop").Content);
            Assert.False(Named("stopTask").IsEffectivelyVisible);
            await Press("askStop");
            Assert.True(row.AskingStop && Named("confirmStop").IsEffectivelyVisible && Named("keepRunning").IsFocused);
            Assert.False(Named("askStop").IsEffectivelyVisible);
            Assert.Null(agents.Snapshot().Single(t => t.Id == row.Id).Ended);
            Look(window, $"ui-stop-{width}-{language}");
            await Press("keepRunning");
            Assert.True(!row.AskingStop && Named("askStop").IsFocused);
            // Escape is the harmless answer as well, and it does not close the overlay.
            await Press("askStop");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await Drawn();
            Assert.True(!row.AskingStop && vm.IsExpanded && Named("askStop").IsFocused);
            // If layout runs between the clicks the second can hit Keep running.
            // Without an intervening layout the confirmation may still be open.
            var at = On(Named("askStop"), window).Center;
            for (var i = 0; i < 2; i++) { window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); }
            await Drawn();
            Assert.Null(agents.Snapshot().Single(t => t.Id == row.Id).Ended);
            Assert.False(vm.HasOpenTask);
            if (row.AskingStop) await Press("keepRunning");
            await Drawn();
            Assert.True(!row.AskingStop && Named("askStop").IsEffectivelyVisible);
            Assert.False(other.Active!.Task.IsCompleted);
            Assert.Null(agents.Snapshot().Single(t => t.Id == row.Id).Ended);
            // What has not begun is cancelled at once.
            var next = vm.VisibleTasks.Last();
            row = next;
            Assert.Equal(Say(language, "取消", "Cancel"), Named("stopTask").Content);
            await Press("stopTask");
            await Until(() => agents.Snapshot().All(t => t.Id != next.Id || t.Ended != null));
            vm.RefreshTasks();
            row = vm.VisibleTasks.First();
            await Drawn();
            await Press("askStop");
            await Press("confirmStop");
            await Until(() => agents.Snapshot().Single(t => t.Id == row.Id).Ended != null);
            vm.RefreshTasks();
            Assert.False(row.AskingStop || row.CanStop);
            Assert.Equal(1, other.Starts);
        }
        finally
        {
            other.Active!.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task DraftsUseTheRoomOfAnEmptyChat(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        UiFakeOther Agent(string folder, string app) => new(state.Directory.CreateSubdirectory(folder).FullName, app) { Catalog = ClaudeModels(Model_("opus", "Opus 5.6", "low", "high")) };
        UiFakeOther[] others = [Agent("skyreach-desktop", "claude"), Agent("skyreach-client", "claude@work"), Agent("ok-wuthering-waves", "dsh")];
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, others);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var empty = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Say(language, "想问什么？", "What would you like to ask?") || t.Text == Localizer.T("What would you like to ask?"));
            Assert.True(empty.IsEffectivelyVisible);
            string[] titles = language == "zh" ? ["修复登录页的布局", "检查手机端通知", "更新自动化脚本"] : ["Fix the sign-in layout", "Check the phone notifications", "Update the automation scripts"];
            foreach (var (other, summary) in others.Zip(titles))
            {
                var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                {
                    project = other.Project, app = other.App, message = "Work on " + summary, summary, dispatch = other == others[0] ? "buffered" : "confirm",
                    notes = Say(language, "保留现有设置，并运行相关测试。", "Keep the current settings and run the related tests.")
                }), true, default);
                Assert.False(sent.Error, sent.Text);
            }
            vm.RefreshTasks();
            await Until(() => vm.VisibleTasks.Count == 3);
            await Drawn();
            Assert.True(vm.DraftsFillChat && !empty.IsEffectivelyVisible);
            Look(window, $"ui-drafts-{width}-{language}");
            var list = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var view = new Rect(list.Bounds.Size);
            bool Whole(Visual part) => view.Contains(On(part, list).TopLeft) && On(part, list).Bottom <= view.Height + 0.5;
            var shown = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskTitle") && Whole(t)).Select(t => t.Text).ToArray();
            // Compact enough for all three of them, also on a phone.
            Assert.Equal(titles, shown);
            Assert.True(vm.HasPinnedPrompt);
            var first = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("sendDraft"));
            Assert.True(Whole(first));
            // The composer keeps its place below them.
            var composer = window.FindControl<Border>("Composer")!;
            Assert.True(On(list, window).Bottom <= On(composer, window).Y && On(composer, window).Bottom <= window.Bounds.Height);
            // A conversation gets its room back.
            (vm.Prompt, vm.ReplyText) = ("Hello", "Hi");
            await Drawn();
            Assert.False(vm.DraftsFillChat);
            Assert.True(window.FindControl<Panel>("Conversation")!.Bounds.Height >= 36);
            Look(window, $"ui-drafts-chat-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task AdjacentTaskBadgesKeepTheirColumn(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = theme;
                foreach (var stage in new[] { AgentTaskStage.Draft, AgentTaskStage.PendingDispatch })
                {
                    var draft = Task_("draft", stage, Say(language, "检查设置", "Check settings")) with
                    {
                        CanSend = true, CountdownLeft = stage == AgentTaskStage.PendingDispatch ? TimeSpan.FromSeconds(12) : null
                    };
                    vm.ShowTaskList([Broken_(), draft, .. Around().Where(t => t.Id is "asks" or "waits")], Now);
                    await Drawn();
                    string[] icons = ["IconAlert", "IconPencil", "IconInfo", "IconClock"];
                    for (int i = 0; i < icons.Length; ++i)
                    {
                        var row = list.ContainerFromIndex(i)!;
                        var badge = Assert.Single(row.GetVisualDescendants().OfType<TaskBadge>());
                        var glyph = Assert.IsType<PathIcon>(badge.Child);
                        Assert.Same(Application.Current!.FindResource(icons[i]), glyph.Data);
                        Assert.Equal(new Size(24, 24), badge.Bounds.Size);
                        Assert.Equal(new Point(12, 12), On(glyph, badge).Center);
                        Assert.Equal(10, On(badge, row).Left);
                        Assert.Equal(44, On(row.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("task")), row).Left);
                        var tint = Assert.IsAssignableFrom<ISolidColorBrush>(badge.Background);
                        Assert.Equal(0x2E, tint.Color.A);
                        Assert.DoesNotContain("moving", badge.Classes);
                    }
                    Look(window, $"marks-{stage}-{width}-{language}-{theme.Key}");
                }
            }
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task TheHeaderNamesALostConnectionAndHidesWhatIsNotKnown(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.IsConnected = true;
            vm.ModelLabel = "GPT-5 · Thinking";
            await Drawn();
            var header = window.FindControl<Grid>("Header")!;
            var ring = window.FindControl<UsageRing>("ChatUsageRing")!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            var lost = window.FindControl<TextBlock>("Disconnected")!;
            var agent = window.FindControl<Button>("AgentButton")!;
            Assert.Equal(0, On(agent, header).X);
            Assert.NotNull(agent.Flyout);
            Assert.DoesNotContain(header.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(), e => e.Classes.Contains("connection"));
            Assert.False(ring.IsEffectivelyVisible || lost.IsEffectivelyVisible);
            Look(window, $"ui-header-unknown-{width}-{language}");
            vm.ShowMadeUpUsage([new("codex", [new("", 300, 40, DateTime.UtcNow.AddHours(2))], DateTime.UtcNow)]);
            vm.IsConnected = false;
            await Drawn();
            Assert.True(ring.IsEffectivelyVisible && lost.IsEffectivelyVisible);
            Assert.Equal(Say(language, "未连接", "Offline"), lost.Text);
            Assert.Equal(0, On(lost, header).X);
            var name = window.FindControl<TextBlock>("AgentName")!;
            string[] toggles = ["PinButton", "AutoHideButton", "LockButton"];
            Visual[] parts = [lost, agent, ring, .. toggles.Concat(["SettingsButton", "MinimizeButton", "CloseButton"]).Select(n => window.FindControl<Button>(n)!)];
            // All of them are there next to each other, and the agent can be read.
            void Fits()
            {
                var shown = parts.Where(p => p.IsEffectivelyVisible).ToArray();
                Assert.Equal(parts.Length - (vm.IsConnected ? 1 : 0), shown.Length);
                for (var i = 1; i < shown.Length; i++) Assert.True(On(shown[i - 1], header).Right <= On(shown[i], header).X + 0.5, $"{shown[i].Name}: {On(shown[i - 1], header)} {On(shown[i], header)}");
                Assert.True(On(shown[^1], header).Right <= header.Bounds.Width + 0.5);
                Assert.Equal(vm.ChatHeading, name.Text);
                if (vm.IsConnected) Assert.Equal(0, On(agent, header).X);
                Assert.True(name.TextLayout.TextLines[0].Length >= 5 && name.Bounds.Width >= 36, $"{name.Text}: {name.Bounds.Width} in {agent.Bounds.Width}");
                Assert.Equal(agent.Bounds.Width, parts[1].Bounds.Width);
            }
            Fits();
            Look(window, $"ui-header-lost-{width}-{language}");
            vm.IsConnected = true;
            await Drawn();
            Fits();
            Look(window, $"ui-header-off-{width}-{language}");
            foreach (var toggle in toggles)
            {
                var button = window.FindControl<ToggleButton>(toggle)!;
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
                Assert.True(button.IsChecked);
            }
            Assert.True(vm.KeepExpanded && vm.AutoHide && vm.IsLocked);
            Fits();
            Look(window, $"ui-header-on-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task BothViewsTellTheSameAboutTheMicrophone(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsConnected = true;
            // The made-up states of the snapshots, without any sound device.
            foreach (var (name, hears, waits) in new[] { ("listening", false, false), ("waiting", false, true), ("hearing", true, false) })
            {
                (vm.FreeMicOn, vm.FreeMicWaiting, vm.FreeMicHearing) = (true, waits, hears);
                vm.RefreshScene();
                vm.IsExpanded = true;
                await Drawn();
                var mic = window.FindControl<Button>("Mic")!;
                Assert.Equal(waits, mic.Classes.Contains("waiting"));
                var label = window.FindControl<TextBlock>("MicModeText")!;
                var (words, color) = (label.IsEffectivelyVisible ? label.Text : null, ((ISolidColorBrush)label.Foreground!).Color);
                // All words are in the button, also while it shows a recording.
                Assert.All(mic.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text?.Length > 0 && t.FindAncestorOfType<Viewbox>() == null), t =>
                    Assert.InRange(On(t, mic).Right, 0, mic.Bounds.Width));
                // The mode has one symbol and the devices have others.
                var devices = window.FindControl<Button>("MicrophonePicker")!.GetVisualDescendants().OfType<AudioIcon>().Where(i => i.IsEffectivelyVisible).Select(i => i.Kind).ToArray();
                Assert.DoesNotContain(AudioIconKind.Microphone, devices);
                Assert.Contains(AudioIconKind.PcMic, devices);
                Look(window, $"ui-mic-{name}-{width}-{language}");
                vm.IsExpanded = false;
                vm.IsContentVisible = vm.OverSmallView = true;
                await Drawn();
                var small = window.FindControl<TextBlock>("SmallMicText")!;
                Assert.True(small.IsEffectivelyVisible);
                Assert.Equal(waits, window.FindControl<Border>("SmallFreeMic")!.Classes.Contains("waiting"));
                if (words != null) Assert.Equal((words, color), (small.Text, ((ISolidColorBrush)small.Foreground!).Color));
                Look(window, $"ui-mic-small-{name}-{width}-{language}");
            }
            vm.IsExpanded = true;
            (vm.FreeMicOn, vm.FreeMicWaiting, vm.FreeMicHearing) = (false, false, false);
            vm.RefreshScene();
            await Drawn();
            Assert.True(window.FindControl<AudioIcon>("HoldIcon")!.IsEffectivelyVisible);
            Look(window, $"ui-mic-hold-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(760, 760, "zh")]
    [InlineData(760, 760, "en")]
    [InlineData(390, 844, "zh")]
    [InlineData(390, 844, "en")]
    [InlineData(360, 640, "zh")]
    [InlineData(360, 640, "en")]
    public Task SettingsGroupWhatBelongsTogetherAndKeepSaveInView(int width, int height, string language) => Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            (window.Width, window.Height) = (width, height);
            window.ShowPage("guide");
            await Drawn();
            var bar = window.FindControl<Border>("GuideBar")!;
            Assert.False(bar.IsEffectivelyVisible);
            Assert.True(window.FindControl<Border>("IdentityCard")!.Bounds.Y < window.FindControl<Border>("PreferencesCard")!.Bounds.Y);
            Assert.True(window.FindControl<Border>("PreferencesCard")!.Bounds.Y < window.FindControl<Border>("RecentWorkCard")!.Bounds.Y);
            Look(window, $"ui-settings-memory-{width}-{language}");
            var box = window.FindControl<TextBox>("SoftwareNameBox")!;
            box.Text = "Nova";
            await Drawn();
            var (save, page) = (window.FindControl<Button>("SaveGuideButton")!, window.FindControl<ScrollViewer>("GuideScroll")!);
            void InView()
            {
                Assert.True(save.IsEffectivelyVisible && save.IsEffectivelyEnabled && save.Bounds.Width >= 50);
                Assert.True(new Rect(window.Bounds.Size).Contains(On(save, window).TopLeft) && On(save, window).Bottom <= window.Bounds.Height);
            }
            InView();
            Assert.Equal(Say(language, "有未保存的修改。", "You have unsaved changes."), window.FindControl<TextBlock>("GuideBarStatus")!.Text);
            Look(window, $"ui-settings-renamed-{width}-{language}");
            page.ScrollToEnd();
            await Drawn();
            InView();
            Click(window, save, new Rect(save.Bounds.Size).Center);
            await Drawn();
            Assert.Equal("Nova", ProductName.Current);
            Assert.False(save.IsEffectivelyVisible);
            Assert.True(bar.IsEffectivelyVisible);
            Look(window, $"ui-settings-saved-{width}-{language}");
            settings.ResetNameCommand.Execute(null);
            settings.SaveGuideCommand.Execute(null);

            window.ShowPage("tasks");
            await Drawn();
            var quota = window.FindControl<Border>("QuotaCard")!;
            Assert.DoesNotContain(quota, window.FindControl<ComboBox>("TaskConfirmationBox")!.GetVisualAncestors());
            Assert.Contains(quota, window.FindControl<ToggleSwitch>("PreferQuotaSwitch")!.GetVisualAncestors());
            Look(window, $"ui-settings-tasks-{width}-{language}");

            // A list that cannot be read is told once for each agent, with one button.
            window.ShowPage("chat");
            await Drawn();
            await Until(() => settings.Agents.All(a => !a.Picker.Busy && !a.SideModel.Busy));
            await Drawn();
            Assert.All(settings.Agents, a => Assert.True(a.Picker.ShowRefresh && !a.SideModel.ShowRefresh));
            Assert.All(settings.Agents.Where(a => a.Picker.Failed), a => Assert.Equal("", a.SideModel.Status));
            Look(window, $"ui-settings-chat-{width}-{language}");
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(360, "en")]
    public Task InANarrowViewThePetStandsInItsCornerAndThePanelHasTheWidth(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var (pet, panel) = (window.FindControl<PetSprite>("Pet")!, window.FindControl<Border>("Panel")!);
            foreach (var (right, top) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                window.ShowSide(right, top);
                await Drawn();
                var (a, b, all) = (On(pet, window), On(panel, window), new Rect(window.Bounds.Size));
                Assert.True(b.Width >= width - 20 && all.Contains(b.TopLeft) && b.Right <= width + 0.5, $"{b}");
                Assert.Equal((right, top), (a.Center.X > width / 2.0, a.Center.Y < all.Height / 2));
                // They only touch.
                Assert.InRange(a.Intersect(b).Height, 0, 12);
                Assert.InRange(all.Height, 800, 845);
                Look(window, $"ui-pet-{(right ? "right" : "left")}-{(top ? "top" : "bottom")}-{width}-{language}");
            }
            window.ShowSide(false, false);
            await Drawn();
            // The edge makes it wide enough for the pet to stand beside the panel, and as narrow as a phone again.
            var grip = window.FindControl<Border>("ResizeGrip")!;
            async Task Drag(double by)
            {
                var from = On(grip, window).Center;
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(from + new Point(by, 0));
                window.MouseUp(from + new Point(by, 0), MouseButton.Left);
                await Drawn();
            }
            await Drag(600 - width);
            Assert.Equal(600, window.Width, 1.0);
            Assert.True(On(panel, window).X >= 70 && On(pet, window).Bottom <= On(panel, window).Bottom + 10);
            await Drag(-400);
            Assert.Equal(360, window.Width, 1.0);
            Assert.True(On(panel, window).X < 10);

            // The details of a task take the same place, with the way back and what can be done in reach.
            vm.ShowTaskList([Task_("run", AgentTaskStage.Working, Say(language, "修复登录页在高缩放比例下的布局错位", "Fix the sign-in layout at high scaling"), canStop: true, app: "claude@work") with
                { AppName = "Claude Code (work)", Project = "skyreach-desktop", Step = new("Bash: dotnet test", Now.AddMinutes(-23)) }], Now);
            vm.ReadTask = _ => new(Say(language, "请修复登录页的布局。", "Please fix the layout of the sign-in page."), Say(language, "正在运行测试。", "The tests are running."), false, false);
            vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
            await Drawn();
            Assert.True(vm.HasOpenTask);
            Assert.All(window.FindControl<Border>("Panel")!.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.FindAncestorOfType<ScrollViewer>() == null), b =>
                Assert.InRange(On(b, panel).Right, 0, panel.Bounds.Width));
            var state = window.FindControl<TextBlock>("TaskStateText")!;
            Assert.True(On(state, panel).Right <= panel.Bounds.Width && state.TextLayout.TextLines.All(l => l.Width <= state.Bounds.Width + 1));
            Look(window, $"ui-details-360-{language}");
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    /// <summary>What is cut off at the side of a page: controls past its edge, and the words of buttons and lists that do not fit into them.</summary>
    private static IEnumerable<string> CutOff(Window window, ScrollViewer page)
    {
        var (left, right) = (On(page, window).X, On(page, window).Right);
        foreach (var part in page.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0))
        {
            if (part is not (Button or TextBlock or TextBox or ComboBox or ToggleSwitch or NumericUpDown or Slider or Image)) continue;
            // A long value scrolls inside its box.
            if (part is TextBlock && part.FindAncestorOfType<TextBox>() != null) continue;
            var at = On(part, window);
            if (at.X < left - 0.5 || at.Right > right + 0.5) yield return $"{part.GetType().Name} {part.Name} {(part as TextBlock)?.Text} {at}";
            if (part is TextBlock { TextLayout.TextLines: var lines } text && lines.Any(l => l.Width > text.Bounds.Width + 1 || l.HasCollapsed && text.FindAncestorOfType<Button>() != null))
                yield return $"cut: {text.Text}";
            if (part is TextBlock { TextWrapping: TextWrapping.Wrap, Bounds.Width: < 80, Text.Length: > 24 } thin) yield return $"thin: {thin.Text} {thin.Bounds.Width}";
        }
        // Words never lie over other words or over a control.
        var all = page.GetVisualDescendants().OfType<Control>().Where(c => c is TextBlock { Text.Length: > 0 } or Button or ComboBox or NumericUpDown or ToggleSwitch && c.IsEffectivelyVisible && c.Bounds.Width > 0)
            .Where(c => c.IsEffectivelyVisible).Select(c => (Part: c, At: On(c, window))).ToList();
        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
            {
                var ((one, a), (two, b)) = (all[i], all[j]);
                var over = a.Intersect(b);
                if (over.Width > 1 && over.Height > 1 && !one.IsVisualAncestorOf(two) && !two.IsVisualAncestorOf(one) && one.FindAncestorOfType<NumericUpDown>() == null)
                    yield return $"over each other: {(one as TextBlock)?.Text ?? one.GetType().Name} and {(two as TextBlock)?.Text ?? two.GetType().Name}";
            }
    }

    [Theory]
    [InlineData(390, 844, "zh")]
    [InlineData(390, 844, "en")]
    [InlineData(360, 640, "zh")]
    [InlineData(360, 640, "en")]
    [InlineData(760, 760, "zh")]
    [InlineData(760, 760, "en")]
    public Task EveryPageOfTheSettingsFitsIntoItsWindow(int width, int height, string language) => Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        await UseClockAsync(host);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            (window.Width, window.Height) = (width, height);
            var nav = window.FindControl<ListBox>("NavList")!;
            var view = window.FindControl<Carousel>("PageView")!;
            var problems = new List<string>();
            // With a phone and a schedule that is being changed.
            settings.PhoneRows = [new("example", "Test phone", "Not connected · Paired 12/24/2026 · DEMO", false)];
            AddSchedule(host);
            settings.ShowSchedules();
            var schedule = Assert.Single(settings.Schedules);
            settings.EditScheduleCommand.Execute(schedule);
            schedule.Editor!.Kind = schedule.Editor.Kinds.First(k => k.Value == "Weekly");
            for (var i = 0; i < nav.ItemCount; i++)
            {
                nav.SelectedIndex = i;
                await Drawn();
                var item = (ListBoxItem)nav.Items[i]!;
                Assert.InRange(On(item, window).Right, 30, window.Bounds.Width);
                Assert.True(item.Bounds.Width >= 30 && item.Bounds.Height >= 36);
                var page = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Classes.Contains("page") && s.IsEffectivelyVisible);
                if (page.Extent.Width > page.Viewport.Width + 0.5) problems.Add($"{item.Name} scrolls sideways {page.Extent.Width} > {page.Viewport.Width}");
                problems.AddRange(CutOff(window, page).Select(p => $"{item.Name}: {p}"));
                Look(window, $"ui-page-{item.Name}-{width}-{language}");
                if (page.ScrollBarMaximum.Y <= 0) continue;
                page.ScrollToEnd();
                await Drawn();
                Look(window, $"ui-page-{item.Name}-end-{width}-{language}");
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems.Distinct()));
            // The arrow keys go through the pages, also side by side.
            nav.SelectedIndex = 0;
            await Drawn();
            Assert.True(((ListBoxItem)nav.Items[0]!).Focus(NavigationMethod.Tab));
            var (key, code) = width < 600 ? (Key.Right, PhysicalKey.ArrowRight) : (Key.Down, PhysicalKey.ArrowDown);
            window.KeyPress(key, RawInputModifiers.None, code, null);
            window.KeyRelease(key, RawInputModifiers.None, code, null);
            await Drawn();
            Assert.Equal(1, nav.SelectedIndex);
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task VoiceMessagesShowMicrophoneIndicatorWithoutClippingOrCopyingIt(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            var typedShort = Say(language, "你好", "Hello");
            var voiceShort = Say(language, "现在几点了？", "What time is it?");
            var voiceLong = Say(language,
                "帮我看一下这个桌面悬浮窗的语音消息气泡在中文长句换行和窄窗口以及高缩放下有没有被遮挡或者错位，并且确认复制文本时不会把图标带进去。",
                "Check whether this voice message bubble wraps cleanly across multiple lines in narrow windows and high DPI scaling without clipping or copying the icon.");
            var corrected = Say(language, "刚才 Skyreach 做的图标", "The icon Skyreach made");
            var original = Say(language, "刚才 scary 做的图标", "The icon scary made");
            var reply = Say(language, "好的，我来看看。", "Sure, let me check.");

            vm.History.Add(new ChatMessage("user", typedShort));
            vm.History.Add(new ChatMessage("assistant", reply));
            vm.History.Add(new ChatMessage("user", voiceShort) { IsVoice = true });
            vm.History.Add(new ChatMessage("assistant", reply));
            vm.History.Add(new ChatMessage("user", voiceLong) { IsVoice = true });
            vm.History.Add(new ChatMessage("assistant", reply));
            vm.Prompt = corrected;
            vm.OriginalPrompt = original;
            vm.PromptIsVoice = true;
            vm.ReplyText = reply;
            await Drawn();

            var scroller = window.FindControl<ScrollViewer>("ReplyScroller")!;
            var transcript = window.FindControl<ChatTranscript>("Transcript")!;
            var sent = transcript.GetVisualDescendants().OfType<SentMessage>().Where(s => s.IsEffectivelyVisible).ToArray();
            Assert.Equal(4, sent.Length);

            // 1. Typed message: no microphone icon.
            Assert.DoesNotContain(sent[0].GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("voice"));
            var typedBubble = sent[0].GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("message"));

            // 2. Short voice message: single icon to the left, same single-line height as typed.
            var shortIcon = Assert.Single(sent[1].GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("voice") && i.IsEffectivelyVisible);
            Assert.NotNull(shortIcon.Data);
            Assert.False(shortIcon.IsHitTestVisible);
            Assert.False(shortIcon.Focusable);
            Assert.Null(shortIcon.FindAncestorOfType<Button>());
            var shortBubble = sent[1].GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("message"));
            var shortText = sent[1].GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.IsEffectivelyVisible);
            var shortIconRect = On(shortIcon, shortBubble);
            var shortTextRect = On(shortText, shortBubble);
            Assert.True(shortIconRect.Right <= shortTextRect.Left + 0.5, $"icon overlaps text: {shortIconRect} vs {shortTextRect}");
            Assert.InRange(shortIconRect.Top, shortTextRect.Top - 1, shortTextRect.Top + 10);
            Assert.InRange(shortIconRect.Bottom, shortTextRect.Top, shortTextRect.Bottom + 1);
            Assert.InRange(Math.Abs(shortBubble.Bounds.Height - typedBubble.Bounds.Height), 0, 1.5);

            // 3. Long multi-line voice message: single icon aligned with first line, wrapped text aligned with first line, no clipping.
            var longIcon = Assert.Single(sent[2].GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("voice") && i.IsEffectivelyVisible);
            var longBubble = sent[2].GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("message"));
            var longText = sent[2].GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.IsEffectivelyVisible);
            var longIconRect = On(longIcon, longBubble);
            var longTextRect = On(longText, longBubble);
            Assert.True(longTextRect.Height > 35, $"expected multi-line wrap, got height {longTextRect.Height}");
            Assert.True(longIconRect.Right <= longTextRect.Left + 0.5, $"icon overlaps wrapped text: {longIconRect} vs {longTextRect}");
            Assert.InRange(longIconRect.Top, longTextRect.Top - 1, longTextRect.Top + 10);
            Assert.True(longIconRect.Bottom <= longTextRect.Top + 22, $"icon not aligned with first line: {longIconRect} vs {longTextRect}");
            var longBubbleInScroller = On(longBubble, scroller);
            Assert.True(longBubbleInScroller.Left >= -0.5, $"bubble clipped on left: {longBubbleInScroller}");
            Assert.True(longBubbleInScroller.Right <= scroller.Bounds.Width + 1, $"bubble clipped on right: {longBubbleInScroller} > {scroller.Bounds.Width}");

            // 4. Corrected voice message: single icon on main bubble, original transcript toggles cleanly without duplicate icon.
            Assert.Single(sent[3].GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("voice") && i.IsEffectivelyVisible);
            var mark = Assert.Single(sent[3].Children.OfType<Button>());
            var originalBubble = Assert.IsType<Border>(sent[3].Children.Last());
            Assert.False(originalBubble.IsVisible);
            mark.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Drawn();
            Assert.True(originalBubble.IsVisible);
            Assert.Equal(original, Assert.IsType<SelectableTextBlock>(originalBubble.Child).Text);
            Assert.Empty(originalBubble.GetVisualDescendants().OfType<PathIcon>());

            // 5. Assistant messages never show the voice icon.
            foreach (var assistant in transcript.GetVisualDescendants().OfType<ReplyView>())
                Assert.DoesNotContain(assistant.GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("voice"));

            // 6. Selecting and copying text never includes the icon.
            foreach (var block in sent[1].GetVisualDescendants().OfType<SelectableTextBlock>().Where(b => b.IsEffectivelyVisible))
            {
                block.SelectionStart = 0;
                block.SelectionEnd = block.Text!.Length;
            }
            var copied = ChatClipboard.Create(sent[1].GetVisualDescendants().OfType<SelectableTextBlock>().Where(b => b.IsEffectivelyVisible), plainOnly: true);
            Assert.NotNull(copied);
            Assert.Equal(voiceShort, copied!.Items.Single().TryGetRaw(DataFormat.Text));

            scroller.ScrollToEnd();
            await Drawn();
            Look(window, $"voice-indicator-{width}-{language}");
        }
        finally { window.Close(); }
    });
}
