using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Requests, drafts, decisions, results and the queue are in one list, and each one can be settled without the others.</summary>
public partial class CompanionOverlayTests
{
    private static Task<string?> AskTool(OverlayViewModel vm, string name, CancellationToken token = default) =>
        McpApproval.AskAsync(vm, new(McpAction.Call, name, "{ \"path\": \"C:/demo\" }", EnterBearer: false), token);

    private static Button InRow(Window window, int row, Func<Button, bool> which) => window.FindControl<ItemsControl>("ActiveTaskItems")!.ContainerFromIndex(row)!
        .GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && which(b));

    [Theory]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(700, "zh")]
    [InlineData(960, "en")]
    public Task EverythingThatWaitsForTheUserIsOnTopOfTheOneList(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            (vm.Prompt, vm.ReplyText) = (S("现在进度如何？", "How is it going?"), S("一切正常。", "All is well."));
            AgentTaskView Waits(string id, int position, string summary) => Task_(id, AgentTaskStage.Queued, summary, canStop: true) with { ProjectKey = "web", Position = position, Movable = true, Submitted = Now.AddMinutes(position - 90) };
            var run = Task_("run", AgentTaskStage.Working, S("检查登录页布局", "Check the login page"), canStop: true) with { Submitted = Now.AddHours(-3) };
            var (one, two) = (Waits("q1", 1, S("更新帮助", "Update the help")), Waits("q2", 2, S("检查设置", "Check settings")));
            var result = Result("done", 5, S("审核 PR 12", "Review PR 12"));
            vm.ShowTaskList([run, one, two, result], Now);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            string[] others = ["done", "run", "q1", "q2"];
            Assert.Equal(others, Rows(vm));
            var kept = vm.ListRows.ToDictionary(r => r, r => list.ContainerFromItem(r));
            using var seen = new ListRecorder(window);

            var confirm = Task_("confirm", AgentTaskStage.Draft, S("重做设置页的布局，并保留现有的全部选项", "Rework the settings page and keep every existing option"), canStop: true) with
            {
                CanSend = true, NeverSent = true, Submitted = Now.AddMinutes(-2),
                Notes = S("- 范围：拆分设置卡片\n- 不改动：配置文件格式和快捷键\n- 检查：手机和桌面宽度，中英文", "- Scope: split the settings cards\n- Unchanged: file format and shortcuts\n- Checks: phone and desktop widths in both languages")
            };
            var counts = confirm with { Id = "counts", Summary = S("补充单元测试", "Add unit tests"), Stage = AgentTaskStage.PendingDispatch, DispatchAt = Now.AddSeconds(20), Submitted = Now.AddMinutes(-1), Notes = S("- 只改测试", "- Tests only") };
            var asks = Task_("asks", AgentTaskStage.NeedsUser, S("迁移数据库", "Migrate the database"), canStop: true) with { Attention = S("要删除旧表吗？", "Delete the old table?"), Submitted = Now.AddMinutes(-5) };
            var merge = Task_("merge", AgentTaskStage.Completed, S("修复登录", "Fix the sign-in"), ended: true) with { MergeActions = [new("m", "fix/sign-in", S("合并有冲突。", "The merge has a conflict."), false, true, false)], Submitted = Now.AddMinutes(-4) };
            AgentTaskView[] all = [run, one, two, result, asks, merge, counts, confirm];
            var tool = AskTool(vm, "files.read");
            await Until(() => vm.HasPermission);
            vm.ShowTaskList(all, Now);
            string[] pending = ["permission", "confirm", "counts", "asks", "merge"];
            // Before anything is drawn.
            Assert.Equal([.. pending, .. others], Rows(vm));
            await Drawn();
            Assert.DoesNotContain(seen.Take(), s => s.Split(',').Length != s.Split(',').Distinct().Count() || !s.EndsWith(string.Join(",", others)));
            Look(window, $"pending-{width}-{language}");
            // The cards below are the same ones, and the list begins with the request.
            Assert.All(kept, k => Assert.Same(k.Value, list.ContainerFromItem(k.Key)));
            var scroll = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            Assert.Equal(0, scroll.Offset.Y);
            var approve = InRow(window, 0, b => b.Content as string == S("确认", "Approve"));
            Assert.True(On(approve, scroll).Bottom <= scroll.Bounds.Height);
            // Each card can be reached and nothing of it is cut at the side.
            for (var i = 0; i < vm.ListRows.Count; i++)
            {
                var card = list.ContainerFromIndex(i)!;
                card.BringIntoView();
                await Drawn();
                Assert.InRange(On(card, scroll).Y, -card.Bounds.Height, scroll.Bounds.Height);
                foreach (var button in card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.IsHitTestVisible))
                    Assert.True(On(button, scroll).X >= 0 && On(button, scroll).Right <= scroll.Bounds.Width + 0.5, $"{button.Content} in row {i}: {On(button, scroll)}");
                if (i is 2 or 5) Look(window, $"pending-{width}-{language}-{i}");
            }

            // Another size keeps all of it.
            window.Width = width + 60;
            await Drawn();
            Assert.Equal([.. pending, .. others], Rows(vm));
            window.Width = width;
            await Drawn();
            Assert.DoesNotContain(list.GetVisualDescendants(), c => c is ComboBox);

            // One is settled after the other. Only its own card goes.
            scroll.Offset = default;
            await Drawn();
            InRow(window, 0, b => b.Content as string == S("取消", "Cancel")).RaiseEvent(new(Button.ClickEvent));
            Assert.Null(await tool);
            await Drawn();
            Assert.Equal([.. pending[1..], .. others], Rows(vm));
            var second = list.ContainerFromIndex(1);
            vm.ShowTaskList([run, one, two, result, asks, merge, counts], Now);
            await Drawn();
            Assert.Same(second, list.ContainerFromIndex(0));
            Assert.False(vm.HasPinnedPrompt);
            // It was sent and goes to its place in the queue.
            vm.ShowTaskList([run, one, two, result, asks, merge, Waits("counts", 3, "Add unit tests")], Now);
            await Drawn();
            Assert.Equal(["asks", "merge", .. others, "counts"], Rows(vm));
            Assert.All(kept, k => Assert.Same(k.Value, list.ContainerFromItem(k.Key)));
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task ANewRequestTakesTheKeyboardFromNobodyWhoWorks() => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, 520, "en");
        using var lifetime = new CancellationTokenSource();
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var input = window.FindControl<TextBox>("Input")!;
            Assert.True(input.Focus());
            var first = AskTool(vm, "first", lifetime.Token);
            await Drawn();
            Assert.Same(input, window.FocusManager!.GetFocusedElement());

            // Nobody writes, so the harmless answer has the keyboard.
            window.FindControl<Button>("PinButton")!.Focus();
            var second = AskTool(vm, "second", lifetime.Token);
            await Drawn();
            var cancel = InRow(window, 0, b => b.Content as string == "Cancel");
            Assert.Same(cancel, window.FocusManager.GetFocusedElement());
            // It stays there when more comes.
            var third = AskTool(vm, "third", lifetime.Token);
            vm.ShowTaskList([Task_("d", AgentTaskStage.Draft, canStop: true) with { CanSend = true }], Now);
            await Drawn();
            Assert.Same(cancel, window.FocusManager.GetFocusedElement());
            Assert.Equal(["permission", "permission", "permission", "d"], Rows(vm));

            // The view can close and open again with all of them.
            vm.IsExpanded = false;
            await Drawn();
            vm.IsExpanded = true;
            await Drawn();
            Assert.Equal(["permission", "permission", "permission", "d"], Rows(vm));
            InRow(window, 1, b => b.Content as string == "Cancel").Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Drawn();
            Assert.Null(await second);
            Assert.False(first.IsCompleted || third.IsCompleted);
            Assert.Equal("Cancel", Assert.IsType<Button>(window.FocusManager.GetFocusedElement()).Content);

            // The second half of a double click does not answer the request that has moved under the mouse.
            var approve = InRow(window, 0, b => b.Content as string == "Approve");
            var at = On(approve, window).Center;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.Equal("", await first);
            Assert.Equal(at, On(InRow(window, 0, b => b.Content as string == "Approve"), window).Center);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.False(third.IsCompleted);
            lifetime.Cancel();
            Assert.Null(await third);
        }
        finally { lifetime.Cancel(); vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task SpokenApprovalNeedsTheOnlyRequestOnScreen() => Reviewing(async (host, vm, chat, server) =>
    {
        var command = await server.Ask(vm, host.Agents, "one");
        using var lifetime = new CancellationTokenSource();
        var tool = AskTool(vm, "files.read", lifetime.Token);
        await Until(() => vm.ListRows.Count(r => r is PermissionRow) == 2);
        Assert.Null(vm.BeginApprovalSpeech().Focus.Only);
        Assert.True(vm.TrySpokenDecision(vm.BeginApprovalSpeech(), "通过审批"));
        Assert.False(command.IsCompleted || tool.IsCompleted);
        lifetime.Cancel();
        Assert.Null(await tool);
        Assert.NotNull(vm.BeginApprovalSpeech().Focus.Only);
        Assert.True(vm.TrySpokenDecision(vm.BeginApprovalSpeech(), "拒绝审批"));
        Assert.Equal("decline", await command.WaitAsync(TimeSpan.FromSeconds(2)));
    });

    [Fact]
    public Task DraggingStaysWithinTheQueueBelowTheDrafts() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("queue").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, other);
        host.Agents = agents;
        foreach (var name in new[] { "One", "Draft", "Two", "Three" })
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = other.App, message = name, summary = name, dispatch = "confirm" }), true, default);
            Assert.False(sent.Error, sent.Text);
            var task = agents.Snapshot().Single(t => t.Summary == name);
            if (name == "One") Assert.True(agents.SetQueuePaused(task.ProjectKey, true));
            if (name != "Draft") Assert.True(await agents.SendDraftAsync(task.Id));
        }
        var window = Overlay(host, vm, 700, "en");
        try
        {
            window.Show();
            vm.ComposerText = "Keep expanded";
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            string[] Titles() => [.. vm.VisibleTasks.Select(t => t.Summary)];
            Assert.Equal(["Draft", "One", "Two", "Three"], Titles());
            var before = agents.Snapshot().Select(t => t.Summary).ToArray();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Border Card(int row) => list.ContainerFromIndex(row)!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("task"));
            async Task Drag(int from, int to, bool marks)
            {
                var start = On(Card(from).GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("taskTitle")), window).Center;
                var end = new Point(start.X, On(Card(to), window).Y + 4);
                var scroll = On(window.FindControl<ScrollViewer>("ActiveTaskList")!, window);
                Assert.True(scroll.Contains(start) && scroll.Contains(end), $"{start} -> {end} outside {scroll}");
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                await Drawn();
                Assert.Equal(marks, Card(to).Classes.Contains("insertBefore"));
                window.MouseUp(end, MouseButton.Left);
                await Drawn();
            }
            await Drag(1, 0, marks: false);
            Assert.Equal(before, agents.Snapshot().Select(t => t.Summary));
            window.FindControl<ScrollViewer>("ActiveTaskList")!.ScrollToEnd();
            await Drawn();
            await Drag(3, 1, marks: true);
            Assert.Equal(["Draft", "Three", "One", "Two"], Titles());
            Assert.Equal(["Three", "One", "Two"], agents.Snapshot().Where(t => !t.CanSend).OrderBy(t => t.Position).Select(t => t.Summary));
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(360, "zh")]
    [InlineData(390, "en")]
    [InlineData(700, "zh")]
    [InlineData(960, "en")]
    public Task TheAccountsOfADraftShowWhatTheyHaveLeftAndTheBestComesFirst(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("skyreach-desktop").FullName;
        var (claude, work, harness) = (new UiFakeOther(project), new UiFakeOther(project, "claude@work"), new UiFakeOther(project, "dsh"));
        var now = DateTime.UtcNow;
        var left = new Dictionary<string, double> { ["codex"] = 64, ["claude"] = 22, ["claude@work"] = 6 };
        var reads = 0;
        await using var limits = new UsageLimits(left.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 10080, left[app], now.AddDays(3))]);
        }))) { Now = () => now };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, claude, work, harness) { UsageLimits = limits };
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = claude.App, message = "Work", dispatch = "confirm", summary = S("检查登录页布局", "Check the login page"), notes = S("- 只检查，不改动", "- Read only")
            }), true, default);
            Assert.False(sent.Error, sent.Text);
            async Task Read()
            {
                vm.RefreshTasks();
                await Until(() => left.Keys.All(app => limits.Known(app)?.Read == now));
                vm.RefreshTasks();
                await Drawn();
            }
            await Read();
            var row = Assert.Single(vm.VisibleTasks);
            (string, string)[] Shown() => [.. row.AgentChoices.Select(c => (c.Account.Value, c.Quota))];
            string Left(int percent) => $"{percent}%";
            var unknown = ("dsh", "");
            Assert.Equal([("codex", Left(64)), ("claude", Left(22)), ("claude@work", Left(6)), unknown], Shown());
            Assert.Equal([QuotaLevel.Plenty, QuotaLevel.Low, QuotaLevel.Critical, QuotaLevel.Unknown], row.AgentChoices.Select(c => c.Level));
            Look(window, $"quota-closed-{width}-{language}");
            var chip = InRow(window, 0, b => b.Classes.Contains("assignment"));
            Click(window, chip, new Rect(chip.Bounds.Size).Center);
            await Drawn();
            Look(window, $"quota-open-{width}-{language}");
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Button[] Buttons() => [.. list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent")).OrderBy(b => On(b, window).Y).ThenBy(b => On(b, window).X)];
            string[] Order() => [.. Buttons().Select(b => (string)b.CommandParameter!)];
            Assert.Equal(["codex", "claude", "claude@work", "dsh"], Order());
            Assert.All(Buttons(), b => Assert.InRange(On(b, list).Right, 0, list.Bounds.Width));
            var unknownButton = Buttons().Single(b => b.CommandParameter as string == "dsh");
            var unknownQuota = unknownButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("quota"));
            Assert.False(unknownQuota.IsEffectivelyVisible);
            var unknownAccount = unknownButton.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("account"));
            var unknownGrid = (Grid)unknownAccount.Parent!;
            Assert.Equal(unknownAccount.Bounds.Width, unknownGrid.Bounds.Width, 0.5);
            Assert.Contains(S("额度未知", "Quota unknown"), Avalonia.Automation.AutomationProperties.GetName(unknownButton));
            var words = Buttons().Where(b => b != unknownButton).Select(b => b.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("quota"))).ToArray();
            Assert.Equal(3, words.Select(t => ((ISolidColorBrush)t.Foreground!).Color).Distinct().Count());
            // On the chips over the dark panel, all of them have at least the contrast for small text.
            Assert.All(words, t => Assert.True(Contrast(((ISolidColorBrush)t.Foreground!).Color, Color.Parse("#204968")) >= 4.5));

            // New numbers only change the order. The buttons and the task stay.
            var before = Buttons().ToDictionary(b => (string)b.CommandParameter!);
            (left["codex"], left["claude@work"], now) = (30, 95, now.AddMinutes(6));
            await Read();
            Assert.Equal([("claude@work", Left(95)), ("codex", Left(30)), ("claude", Left(22)), unknown], Shown());
            Assert.Equal(["claude@work", "codex", "claude", "dsh"], Order());
            Assert.Equal(3, Buttons().Count(b => before.Values.Contains(b)));
            Assert.Equal("claude", agents.Snapshot().Single().App);

            // What is used up is no choice, except for the task that has it already.
            (left["codex"], left["claude"], now) = (0, 1, now.AddMinutes(6));
            await Read();
            Assert.Equal([("claude@work", Left(95)), unknown, ("claude", S("额度已用尽", "Quota used up"))], Shown());
            Assert.Contains(S("额度已用尽：Codex", "Quota used up: Codex"), row.AgentNotice);
            Assert.Equal(("claude", "claude", false), (row.SelectedAgent!.Value, agents.Snapshot().Single().App, agents.Snapshot().Single().Selection.Length > 0 && !row.CanChooseAgent));
            Look(window, $"quota-used-up-{width}-{language}");

            // Nothing is left anywhere but where nobody knows.
            (left["claude@work"], now) = (0, now.AddMinutes(6));
            await Read();
            Assert.Equal(["dsh", "claude"], row.AgentChoices.Select(c => c.Account.Value));
            Assert.True(row.CanChooseAgent);

            // The reset has passed, so nobody knows until the next reading, and then they are back.
            (left["codex"], left["claude"], left["claude@work"], now) = (100, 100, 40, now.AddDays(4));
            var asked = reads;
            vm.RefreshTasks();
            Assert.All(row.AgentChoices, c => Assert.Equal(QuotaLevel.Unknown, c.Level));
            Assert.Equal(4, row.AgentChoices.Count);
            await Read();
            Assert.True(reads > asked);
            Assert.Equal("dsh", row.AgentChoices.Last().Account.Value);
            Assert.Equal(["claude", "claude@work", "codex"], row.AgentChoices.SkipLast(1).Select(c => c.Account.Value).Order());
            Assert.Equal(0, claude.Starts + work.Starts + harness.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AnAccountThatIsUsedUpWhileItIsChosenInTheEditorStaysChosen() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("web").FullName;
        var (claude, work) = (new UiFakeOther(project), new UiFakeOther(project, "claude@work"));
        var now = DateTime.UtcNow;
        var left = new Dictionary<string, double> { ["codex"] = 0, ["claude"] = 50, ["claude@work"] = 60 };
        await using var limits = new UsageLimits(left.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
            Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 10080, left[app], now.AddDays(3))])))) { Now = () => now };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, claude, work) { UsageLimits = limits };
        host.Agents = agents;
        var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = claude.App, message = "Work", summary = "Work", dispatch = "confirm" }), true, default);
        Assert.False(sent.Error, sent.Text);
        var id = agents.Snapshot().Single().Id;
        Assert.True(agents.SetQueuePaused(agents.Snapshot().Single().ProjectKey, true));
        Assert.True(await agents.SendDraftAsync(id));
        vm.IsExpanded = true;
        vm.RefreshTasks();
        var row = Assert.Single(vm.VisibleTasks);
        row.BeginAssignment(agents);
        async Task Read()
        {
            vm.RefreshTasks();
            await Until(() => left.Keys.All(app => limits.Known(app)?.Read == now));
            vm.RefreshTasks();
        }
        await Read();
        Assert.Equal(["claude@work", "claude"], row.AgentChoices.Select(c => c.Account.Value));
        row.PickAgentCommand.Execute("claude@work");
        Assert.False(row.EditingAssignment);
        Assert.Equal("claude@work", agents.Snapshot().Single().App);
        (left["claude@work"], now) = (0, now.AddMinutes(6));
        row.BeginAssignment(agents);
        await Read();
        Assert.Equal(("claude@work", QuotaLevel.UsedUp), (row.Assigned!.Account.Value, row.Assigned.Level));
        Assert.Equal(["claude", "claude@work"], row.AgentChoices.Select(c => c.Account.Value));
        row.PickAgentCommand.Execute("claude@work");
        Assert.False(row.EditingAssignment);
        Assert.Equal("claude@work", agents.Snapshot().Single().App);
        Assert.Equal(0, claude.Starts + work.Starts);
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(520, "en")]
    public Task AgentPickerHoverShowsAccountUsageBarsWithoutBorrowingOrFabricating(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("skyreach-desktop").FullName;
        var (claude, work, harness) = (new UiFakeOther(project), new UiFakeOther(project, "claude@work"), new UiFakeOther(project, "dsh"));
        var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        var windows = new Dictionary<string, IReadOnlyList<UsageLimit>>
        {
            ["codex"] = [new("", 300, 72, now.AddHours(2)), new("", 10080, 60, now.AddDays(3))],
            ["claude"] = [new("", 300, 0, now.AddMinutes(45)), new("", 10080, 15, now.AddDays(2))],
            ["claude@work"] = [new("", 10080, 8.7, now.AddDays(4))]
        };
        await using var limits = new UsageLimits(windows.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
            Task.FromResult(windows[app])))) { Now = () => now };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, claude, work, harness) { UsageLimits = limits };
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = claude.App, message = "Work", dispatch = "confirm", summary = "Check hover bars"
            }), true, default);
            Assert.False(sent.Error, sent.Text);
            async Task Read()
            {
                vm.RefreshTasks();
                await Until(() => windows.Keys.All(app => limits.Known(app)?.Read == now));
                vm.RefreshTasks();
                await Drawn();
            }
            await Read();
            var row = Assert.Single(vm.VisibleTasks);
            Assert.Equal([("codex", "60%"), ("claude@work", "8%"), ("dsh", ""), ("claude", S("额度已用尽", "Quota used up"))],
                row.AgentChoices.Select(c => (c.Account.Value, c.Quota)).ToArray());

            var chip = InRow(window, 0, b => b.Classes.Contains("assignment"));
            Click(window, chip, new Rect(chip.Bounds.Size).Center);
            await Drawn();

            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Button OptionButton(string app) => list.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent") && b.CommandParameter as string == app);

            // Hovering codex shows both 5-hour and weekly UsageRows with exact used/left semantics and resets.
            var codexBtn = OptionButton("codex");
            var codexTip = Assert.IsType<ToolTip>(ToolTip.GetTip(codexBtn));
            var codexOpt = Assert.IsType<AgentOption>(codexBtn.DataContext);
            ToolTip.SetIsOpen(codexBtn, true);
            await Drawn();
            Assert.Equal("claude", agents.Snapshot().Single().App); // Hover alone does not commit.
            Assert.True(row.ShowChoices);
            Assert.Equal(2, codexOpt.Usage.Rows.Count);
            Assert.Equal((S("5 小时", "5 hours"), 28d, false, false), (codexOpt.Usage.Rows[0].Window, codexOpt.Usage.Rows[0].Used, codexOpt.Usage.Rows[0].IsHigh, codexOpt.Usage.Rows[0].IsCritical));
            Assert.Equal((S("每周", "Week"), 40d, false, false), (codexOpt.Usage.Rows[1].Window, codexOpt.Usage.Rows[1].Used, codexOpt.Usage.Rows[1].IsHigh, codexOpt.Usage.Rows[1].IsCritical));
            Assert.Contains("72%", codexOpt.Usage.Rows[0].Text);
            Assert.Contains("28%", codexOpt.Usage.Rows[0].Text);
            Assert.NotEmpty(codexOpt.Usage.Rows[0].Resets);
            Assert.NotEmpty(codexOpt.Usage.Rows[1].Resets);
            Assert.Single(codexTip.GetVisualDescendants().OfType<Controls.UsageRows>());
            var codexBars = codexTip.GetVisualDescendants().OfType<Controls.UsageMeter>().Where(m => m.IsBar).ToArray();
            Assert.Equal([28d, 40d], codexBars.Select(b => b.Used).ToArray());
            ToolTip.SetIsOpen(codexBtn, false);

            // Single-window account (claude@work) shows ONLY its weekly window and never borrows claude's 5-hour window.
            var workBtn = OptionButton("claude@work");
            var workTip = Assert.IsType<ToolTip>(ToolTip.GetTip(workBtn));
            var workOpt = Assert.IsType<AgentOption>(workBtn.DataContext);
            ToolTip.SetIsOpen(workBtn, true);
            await Drawn();
            var workRow = Assert.Single(workOpt.Usage.Rows);
            Assert.Equal((S("每周", "Week"), 91.3d, true), (workRow.Window, Math.Round(workRow.Used, 1), workRow.IsCritical));
            Assert.Contains("8%", workRow.Text);
            Assert.Contains("92%", workRow.Text);
            Assert.Single(workTip.GetVisualDescendants().OfType<Controls.UsageMeter>(), m => m.IsBar);
            ToolTip.SetIsOpen(workBtn, false);

            // Exhausted account (claude) shows 100% used / 0% left on its 5-hour window and 85% used on weekly.
            var claudeBtn = OptionButton("claude");
            var claudeOpt = Assert.IsType<AgentOption>(claudeBtn.DataContext);
            Assert.Equal(2, claudeOpt.Usage.Rows.Count);
            Assert.Equal((100d, true), (claudeOpt.Usage.Rows[0].Used, claudeOpt.Usage.Rows[0].IsCritical));
            Assert.Equal((85d, true), (claudeOpt.Usage.Rows[1].Used, claudeOpt.Usage.Rows[1].IsHigh));

            // Unknown account (dsh) shows no bars, explains unknown quota (never treated as 0%), and retains accessible name.
            var dshBtn = OptionButton("dsh");
            var dshTip = Assert.IsType<ToolTip>(ToolTip.GetTip(dshBtn));
            var dshOpt = Assert.IsType<AgentOption>(dshBtn.DataContext);
            ToolTip.SetIsOpen(dshBtn, true);
            await Drawn();
            Assert.Empty(dshOpt.Usage.Rows);
            Assert.Equal(S("额度未知", "Quota unknown"), dshOpt.Usage.Note);
            Assert.True(double.IsNaN(dshOpt.Usage.RingUsed));
            Assert.DoesNotContain(dshTip.GetVisualDescendants().OfType<Controls.UsageMeter>(), m => m.IsBar);
            Assert.Contains(S("额度未知", "Quota unknown"), Avalonia.Automation.AutomationProperties.GetName(dshBtn));
            ToolTip.SetIsOpen(dshBtn, false);

            // Refreshed data updates the hovered option's bars and remaining percentage in place.
            windows["codex"] = [new("", 300, 18, now.AddHours(1)), new("", 10080, 50, now.AddDays(2))];
            now = now.AddMinutes(6);
            await Read();
            Assert.Equal("18%", codexOpt.Quota);
            Assert.Equal((82d, true, false), (codexOpt.Usage.Rows[0].Used, codexOpt.Usage.Rows[0].IsHigh, codexOpt.Usage.Rows[0].IsCritical));
            Assert.Equal("claude", agents.Snapshot().Single().App);
            Assert.Equal(0, claude.Starts + work.Starts + harness.Starts);
        }
        finally
        {
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });

    private static double Contrast(Color a, Color b)
    {
        static double Light(Color c)
        {
            static double Part(byte v) => v / 255d is <= 0.04045 and var low ? low / 12.92 : Math.Pow((v / 255d + 0.055) / 1.055, 2.4);
            return 0.2126 * Part(c.R) + 0.7152 * Part(c.G) + 0.0722 * Part(c.B);
        }
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
