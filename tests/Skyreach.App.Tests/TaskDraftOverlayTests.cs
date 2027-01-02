using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.App.Tests;

/// <summary>Settings UI, MCP settings control, rendered Draft / PendingDispatch task cards, and EN/ZH localization.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(960, "zh")]
    [InlineData(960, "en")]
    public Task LockedAndSelectableDraftAssignments(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("audio").FullName;
        var clock = new DraftClock();
        var agent = new UiFakeOther(project)
        {
            Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high")),
            Active = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var work = new UiFakeOther(state.Directory.CreateSubdirectory("desktop").FullName, "claude@work") { Catalog = agent.Catalog };
        var harness = new UiFakeOther(project, "dsh");
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()),
            state.Directory.FullName, clock, agent, work, harness);
        host.Agents = agents;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            var zh = language == "zh";
            var start = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = agent.App, message = "Check audio", work = "read", dispatch = "immediate"
            }), true, default);
            Assert.False(start.Error, start.Text);
            var source = agents.Snapshot().Single().Id;
            var title = zh ? "修复音频间断" : "Fix audio gaps";
            agent.Active.SetResult(new(true, null, $"Audio report\nSKYREACH-OPTIMIZE {source} | {title} | Verify audio playback\nSKYREACH: done | Reviewed.", ""));
            await Until(() => agents.Read(source)?.Ended == true);
            agents.Reported(source);
            // This is about the drafts, so the report was opened already.
            agents.MarkRead(source);
            var created = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project = work.Project, app = work.App,
                summary = zh ? "检查桌面通知" : "Check desktop notifications", dispatch = "buffered",
                message = "Inspect the notifications.\nPreserve every preference.", acceptance = "Verify two messages",
                notes = zh ? "请留意账号剩余额度" : "Check the remaining quota"
            }), true, default);
            Assert.False(created.Error, created.Text);
            vm.RefreshTasks();
            await Until(() => vm.VisibleTasks.Count == 2 && vm.VisibleTasks.All(t => t.DraftPicker?.Busy == false));
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var editors = list.GetVisualDescendants().OfType<ContentControl>()
                .Where(c => c.IsEffectivelyVisible && c.Classes.Contains("draftEditor")).ToArray();
            Assert.Single(editors);
            var locked = Assert.Single(vm.VisibleTasks, r => !r.CanChooseAgent);
            Assert.NotEmpty(locked.AgentNotice);
            Assert.True(Assert.Single(vm.VisibleTasks, r => r.CanChooseAgent).IsPendingDispatch);
            var buttons = list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent")).ToArray();
            Assert.Equal(locked, Assert.Single(vm.PresentedTasks));
            Assert.True(await agents.StopTaskAsync(locked.Id));
            vm.RefreshTasks();
            await Drawn();
            Assert.True(Assert.Single(vm.PresentedTasks).IsPendingDispatch);
            buttons = list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent")).ToArray();
            editors = list.GetVisualDescendants().OfType<ContentControl>().Where(c => c.IsEffectivelyVisible && c.Classes.Contains("draftEditor")).ToArray();
            Assert.Single(editors);
            Assert.Contains(buttons, b => b.CommandParameter as string == "dsh");
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is { Length: > 0 } folder)
            {
                using var frame = new RenderTargetBitmap(PixelSize.FromSize(list.Bounds.Size, 1));
                using (var context = frame.CreateDrawingContext())
                {
                    var bounds = new Rect(list.Bounds.Size);
                    context.FillRectangle(new SolidColorBrush(Color.Parse("#101A3D")), bounds);
                    context.FillRectangle(new VisualBrush(list), bounds);
                }
                frame.Save(Path.Combine(folder, $"cards-{width}-{language}.png"), PngBitmapEncoderOptions.Default);
            }
            foreach (var editor in editors)
            {
                var controls = editor.GetVisualDescendants().OfType<Control>().ToArray();
                // A ComboBox template has a hidden single-line TextBox of its own.
                Assert.DoesNotContain(controls.OfType<TextBox>(), b => b.IsEffectivelyVisible || b.FindAncestorOfType<ComboBox>() == null);
                Assert.DoesNotContain(controls, c => c.Classes.Contains("draftScroll") || c.Classes.Contains("queuedRequest") ||
                    c.Classes.Contains("queuedAcceptance") || c.Classes.Contains("refreshModels") && c.IsEffectivelyVisible);
                Assert.DoesNotContain(controls.OfType<TextBlock>(), b => b.Text is "Task request" or "任务内容" or "验收条件" or "Acceptance criteria");
                Assert.Single(controls.OfType<PathIcon>(), i => i.Classes.Contains("agentCheck") && i.IsEffectivelyVisible);
                var model = controls.Single(c => c.Classes.Contains("draftModel"));
                var effort = controls.Single(c => c.Classes.Contains("draftEffort"));
                Assert.Equal(model.Bounds.Y, effort.Bounds.Y);
                Assert.InRange(editor.Bounds.Width - effort.TranslatePoint(new Point(effort.Bounds.Width, 0), editor)!.Value.X, 11, 13);
                var notes = controls.Single(c => c.Classes.Contains("draftNotes"));
                Assert.InRange(editor.Bounds.Height - notes.TranslatePoint(new Point(0, notes.Bounds.Height), editor)!.Value.Y, 11, 13);
                Assert.DoesNotContain(controls.OfType<ScrollViewer>(), c => c.IsEffectivelyVisible && c.Extent.Height > c.Viewport.Height + 1);
            }
            foreach (var button in buttons)
            {
                var label = button.GetVisualDescendants().OfType<TextBlock>().Single(b => b.IsEffectivelyVisible);
                var left = label.TranslatePoint(default, button)!.Value.X;
                var right = button.Bounds.Width - left - label.Bounds.Width;
                var selected = button.Classes.Contains("assigned");
                Assert.Equal(8, right, 1);
                Assert.Equal(selected ? 26 : 8, left, 1);
                Assert.Equal(selected, button.GetVisualDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains("agentCheck")).IsEffectivelyVisible);
            }
        }
        finally
        {
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });

    [Fact]
    public Task InvestigationDraftLinksToCompletedReportWithoutEditingOrSending() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("voice").FullName;
        var other = new UiFakeOther(project) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
        {
            project, app = other.App, message = "Investigate voice stutter", work = "read", dispatch = "immediate"
        }), true, default);
        Assert.False(sent.Error, sent.Text);
        var source = Assert.Single(agents.Snapshot()).Id;
        other.Active.SetResult(new(true, null, $"Voice report\nSKYREACH-OPTIMIZE {source} | Batch mic frames | Replay audio and check gaps\nSKYREACH: done | Investigated.", ""));
        await Until(() => agents.Read(source)?.Ended == true);
        agents.Reported(source);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var completed = Assert.Single(vm.EndedTasks);
            // The report has a card of its own until it is opened. The draft takes the place of both.
            Assert.Same(completed, vm.ActiveTasks[0]);
            var row = Assert.Single(vm.ActiveTasks, t => t != completed);
            Assert.Same(row, Assert.Single(vm.PresentedTasks));
            Assert.Equal((source, TaskTab.Completed), (completed.Id, completed.Tab));
            Assert.Same(completed, row.Investigation);
            Assert.False(row.CanChooseAgent);
            var fixedAgent = window.GetVisualDescendants().OfType<ContentControl>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains("fixedAgent"));
            Assert.Equal(row.App, Assert.IsType<Choice>(fixedAgent.Content).Value);
            Assert.Contains(fixedAgent.GetVisualDescendants().OfType<PathIcon>(), icon => icon.IsEffectivelyVisible && icon.Classes.Contains("agentCheck"));
            Assert.Contains("depends", row.AgentNotice);
            Assert.False(agents.ChangeDraftAgent(row.Id, "codex"));
            Assert.Equal(TaskTab.NeedsYou, row.Tab);
            Assert.True(row.IsDraft && !row.CanEdit && row.CanSend && row.CanStop);
            Button Action(string label) => window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants()
                .OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == label);
            var request = agents.Read(row.Id)!.Request;
            Assert.Contains("Replay audio", request);
            vm.IsExpanded = false;
            Assert.Empty(vm.VisibleTasks);
            vm.IsExpanded = true;
            await Drawn();
            Assert.True(row.CanSend);
            Assert.Equal(request, agents.Read(row.Id)!.Request);
            Assert.Equal(AgentTaskStage.Draft, agents.Snapshot().Single(t => t.Id == row.Id).Stage);
            var link = Action("Investigation report");
            link.Command!.Execute(link.CommandParameter);
            Assert.Same(completed, vm.OpenTask);
            Assert.Equal("Voice report", vm.TaskMarkdown);
            // The link opens the same result, so its card is gone as well.
            Assert.Same(row, Assert.Single(vm.ActiveTasks));
            Assert.True(await agents.StopTaskAsync(row.Id));
            vm.RefreshTasks();
            Assert.Same(completed, vm.OpenTask);
            Assert.Empty(vm.ActiveTasks);
            vm.CloseTaskCommand.Execute(null);
            Assert.Empty(vm.ActiveTasks);
            Assert.Same(completed, Assert.Single(vm.EndedTasks));
            Assert.Equal(1, other.Starts);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheFirstCardOfADraftOffersTheRecommendedTaskAndSendingItSeparately(bool combine) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("fits").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        async Task<ToolResult> Call(string tool, object input)
        {
            var result = await agents.CallAsync(tool, JsonSerializer.SerializeToElement(input), true, default);
            Assert.False(result.Error, result.Text);
            return result;
        }
        Task<ToolResult> Send(string name) => Call(AgentTools.Send, new { project, app = other.App, message = name, when = "now", summary = name, acceptance = "Check " + name,
            dispatch = "confirm", assessment = new { risk = "safe", intent = "clear", requirements = "complete" } });
        await Send("Two lines for queued cards");
        var waiting = Assert.Single(agents.Snapshot());
        Assert.True(agents.SetQueuePaused(waiting.ProjectKey, true));
        Assert.True(await agents.SendDraftAsync(waiting.Id));
        await Until(() => agents.Snapshot().Single().Stage == AgentTaskStage.Queued);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var sent = (await Send("The same for finished cards")).Text;
            var id = JsonSerializer.Deserialize<JsonElement>(sent[(sent.LastIndexOf('\n') + 1)..]).GetProperty("id").GetString()!;
            vm.RefreshTasks();
            await Drawn();
            Assert.Contains(vm.ActiveTasks, t => t.Id == id);
            Assert.Contains(vm.ActiveTasks, t => t.Id == waiting.Id);
            await Call(AgentTools.Steer, new { id, group_into = waiting.Id, reason = "Same card template" });
            vm.RefreshTasks();
            await Drawn();
            var row = vm.ActiveTasks.Single(t => t.Id == id);
            Assert.Contains("Two lines for queued cards", row.Fit);
            Assert.EndsWith("Same card template", row.Fit);
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.IsEffectivelyVisible && t.Classes.Contains("draftFit") && t.Text == row.Fit);
            Button Action(string style) => window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains(style) && b.CommandParameter == row);
            Assert.Equal(("Combine with #1", "Send separately"), (Action("joinRecommended").Content, Action("sendDraft").Content));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Classes.Contains("combineTask"));
            Picture(window, "draft-fit");
            var button = Action(combine ? "joinRecommended" : "sendDraft");
            button.Command!.Execute(button.CommandParameter);
            await Drawn();
            Assert.Equal(combine ? [waiting.Id] : new[] { waiting.Id, id }, agents.Snapshot().Select(t => t.Id));
            Assert.Equal(combine ? 2 : 1, agents.Snapshot()[0].Requirements.Count);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task QueueEditorOnlyChangesAssignmentAndRejectsLateSaves() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("editor").FullName;
        var other = new UiFakeOther(project);
        var work = new UiFakeOther(project, "claude@work")
        {
            Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high")),
            Active = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other, work);
        host.Agents = agents;
        async Task Draft(string name, string into = "")
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = other.App, message = name, summary = name, dispatch = "confirm",
                acceptance = "Check " + name, group_into = into, reason = "Same tests"
            }), true, default);
            Assert.False(sent.Error, sent.Text);
        }
        await Draft("First");
        var first = Assert.Single(agents.Snapshot());
        await Draft("Second", first.Id);
        Assert.True(agents.SetQueuePaused(first.ProjectKey, true));
        Assert.True(await agents.SendDraftAsync(first.Id));
        await Until(() => agents.Snapshot().Single().Stage == AgentTaskStage.Queued);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            Assert.True(vm.VisibleTasks.Single().QueuedOnDesktop);
            var row = Assert.Single(vm.VisibleTasks);
            Assert.True(row.CanEdit && !row.IsPendingDispatch && !row.CanSend);
            var edit = window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && b.Content as string == "Edit");
            Assert.Null(edit.Flyout);
            var before = agents.QueuedRequests(first.Id);
            var position = agents.Snapshot().Single().Position;
            T Field<T>(string style) where T : Control => window.GetVisualDescendants().OfType<T>()
                .Single(b => b.IsEffectivelyVisible && b.Classes.Contains(style));
            async Task Press(Button button)
            {
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
            }
            async Task Choose()
            {
                await Press(edit);
                Assert.True(row.EditingAssignment);
                var editor = Field<ContentControl>("draftEditor");
                Assert.DoesNotContain(editor.GetVisualDescendants().OfType<TextBox>(), b => b.IsEffectivelyVisible);
                Assert.True(Field<Button>("refreshModels").IsEffectivelyVisible);
                var accounts = editor.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("draftAgent")).ToArray();
                Assert.Equal(other.App, accounts.Single(b => b.Classes.Contains("assigned")).CommandParameter);
                var account = accounts.Single(b => b.CommandParameter as string == work.App);
                await Press(account);
                await Until(() => row.DraftPicker?.Busy == false);
                var picker = row.DraftPicker!;
                picker.Model = picker.Models.Single(m => m.Value == "opus");
                await Drawn();
                picker.Effort = picker.Efforts.Single(e => e.Value == "high");
                vm.RefreshTasks();
                await Drawn();
                Assert.Contains("assigned", account.Classes);
                Assert.Equal(work.Name, row.SelectedAgent?.Label);
                Assert.Equal("high", picker.Effort!.Value);
            }
            await Choose();
            Picture(window, "queue-editor-dark");
            await Press(Field<Button>("cancelAssignment"));
            Assert.False(row.EditingAssignment);
            Assert.Equal(other.App, agents.Snapshot().Single().App);
            window.RequestedThemeVariant = ThemeVariant.Light;
            await Choose();
            Picture(window, "queue-editor-light");
            await Press(Field<Button>("saveAssignment"));
            var saved = agents.Snapshot().Single();
            Assert.Equal((work.App, position, new ModelChoice("opus", "high")), (saved.App, saved.Position, saved.Overrides));
            Assert.Contains(work.Name, row.Caption);
            Assert.Equal(before, agents.QueuedRequests(first.Id));
            Assert.Equal(0, other.Starts + work.Starts);
            await Press(edit);
            Assert.True(agents.SetQueuePaused(first.ProjectKey, false));
            await Until(() => work.Starts == 1);
            Assert.NotNull(agents.SaveAssignment(saved, other.App, new()));
            vm.RefreshTasks();
            Assert.False(row.EditingAssignment);
            Assert.Contains("First", work.Sent);
            Assert.Contains("Check Second", work.Sent);
            Assert.Equal(0, other.Starts);
        }
        finally
        {
            work.Active.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
    });

    [Fact]
    public Task DraftEditorScrollsAndTracksThemeWithDropdownOpen() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var agent = new UiFakeOther(state.Directory.FullName)
        {
            Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high"))
        };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, agent);
        host.Agents = agents;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, RequestedThemeVariant = ThemeVariant.Dark };
        static void Capture(Control control, string name)
        {
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
            using var frame = new RenderTargetBitmap(PixelSize.FromSize(control.Bounds.Size, 1));
            frame.Render(control);
            frame.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        try
        {
            window.Show();
            vm.ShowTaskList([Task_("draft", AgentTaskStage.Draft, "Review changes", app: agent.App) with
            {
                ChatId = "", CanSend = true, Effective = new("opus", "high"), ProposedModel = true,
                Notes = string.Join("\n", Enumerable.Range(1, 24).Select(i => $"Review step {i}"))
            }], Now);
            await Drawn();
            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains("draftNotesScroll"));
            var card = scroll.GetVisualAncestors().OfType<ContentControl>().Single(c => c.Classes.Contains("draftEditor"));
            var boxes = card.GetVisualDescendants().OfType<ComboBox>().ToArray();
            Assert.Equal(2, boxes.Length);
            Assert.True(boxes[0].Bounds.Width > boxes[1].Bounds.Width);
            boxes[0].IsDropDownOpen = true;
            await Drawn();
            var selected = (ComboBoxItem)boxes[0].ContainerFromIndex(boxes[0].SelectedIndex)!;
            var hover = (ComboBoxItem)boxes[0].ContainerFromIndex(1)!;
            var top = TopLevel.GetTopLevel(hover)!;
            var popup = selected.GetVisualAncestors().OfType<Border>().Single(b => b.Name == "PopupBorder");
            var notes = scroll.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Classes.Contains("draftNotes"));
            static Border ItemSurface(ComboBoxItem item) =>
                item.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "LayoutRoot");
            static bool Light(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color.G > 128;
            top.MouseMove(hover.TranslatePoint(new Rect(hover.Bounds.Size).Center, top)!.Value);
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = variant;
                await Drawn();
                Capture(card, $"editor-{variant}");
                Capture(top, $"dropdown-{variant}");
                Assert.Equal(variant, card.ActualThemeVariant);
                Assert.Equal(variant, selected.ActualThemeVariant);
                Assert.True(selected.IsSelected && hover.IsPointerOver);
                var dark = variant == ThemeVariant.Dark;
                Assert.Equal(!dark, Light(card.Background));
                Assert.Same(card.Background, popup.Background);
                Assert.Equal(dark, Light(notes.Foreground));
                Assert.Equal(dark, Light(selected.Foreground));
                Assert.Equal(dark, Light(hover.Foreground));
                Assert.All(boxes, box =>
                {
                    Assert.Same(card.FindResource(variant, "ComboBoxBackground"), box.Background);
                    Assert.Equal(dark, Light(box.Foreground));
                });
                Assert.Same(card.FindResource(variant, "ComboBoxItemBackgroundSelected"), ItemSurface(selected).Background);
                Assert.Same(card.FindResource(variant, "ComboBoxItemBackgroundPointerOver"), ItemSurface(hover).Background);
                Assert.NotEqual(ItemSurface(hover).Background, ItemSurface(selected).Background);
            }
            boxes[0].IsDropDownOpen = false;
            await Drawn();
            Assert.Contains(scroll.GetVisualDescendants().OfType<ScrollBar>(), b => b.IsEffectivelyVisible);
            Assert.True(scroll.Extent.Height > 24 * 16);
            Assert.True(scroll.Focus(NavigationMethod.Tab));
            var root = TopLevel.GetTopLevel(scroll)!;
            root.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, null);
            root.KeyRelease(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, null);
            await Drawn();
            Assert.True(scroll.Offset.Y > 0);
            var before = scroll.Offset.Y;
            root.MouseWheel(scroll.TranslatePoint(new Point(80, 60), root)!.Value, new Vector(0, -1));
            await Drawn();
            Assert.True(scroll.Offset.Y > before);
            scroll.ScrollToEnd();
            await Drawn();
            Capture(card, "editor-end");
            Assert.InRange(scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y, -1, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TaskConfirmationSettingControlsPolicyAndSyncsWithSettingsWindow() => Run(async (host, vm, _) =>
    {
        // Default is Smart
        Assert.Equal(TaskConfirmation.Smart, host.Settings.TaskConfirmation);
        Assert.Equal(TaskConfirmation.Smart, host.Agents.ConfirmationMode);

        // Listed via list_settings chat and changeable via change_settings
        var listed = await Ask(vm, AppTools.List, new { group = AppTools.ChatGroup });
        var entry = listed.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("setting").GetString() == "task_confirmation");
        Assert.Equal("smart", entry.GetProperty("value").GetString());
        var choices = entry.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString() ?? "").ToArray();
        Assert.Equal(["smart", "immediate", "always"], choices);

        // Open SettingsViewModel + rendered SettingsWindow and verify live sync + ComboBox
        var settingsVm = new SettingsViewModel(host);
        var window = new SettingsWindow(settingsVm);
        try
        {
            window.Show();
            await Drawn();

            Assert.True(settingsVm.PreferQuota);
            settingsVm.PreferQuota = false;
            Assert.False(host.Agents.PreferQuota);
            Assert.False(host.Settings.PreferQuota);
            var box = window.FindControl<ComboBox>("TaskConfirmationBox");
            Assert.NotNull(box);
            Assert.Equal("smart", settingsVm.TaskConfirmation?.Value);
            Assert.Contains("30 seconds", settingsVm.TaskConfirmationHelp);

            // The length of the countdown stands beside it, and the chat can change it too
            var length = window.FindControl<NumericUpDown>("TaskCountdownBox")!;
            Assert.Equal((30m, 30), (length.Value, host.Agents.CountdownSeconds));
            Assert.Equal("applied", (await Set(vm, "task_countdown_seconds", 45)).GetProperty("status").GetString());
            await Until(() => length.Value == 45);
            Assert.Equal((45, 45), (host.Settings.TaskCountdownSeconds, host.Agents.CountdownSeconds));
            Assert.Contains("45 seconds", settingsVm.TaskConfirmationHelp);
            length.Value = 35;
            Assert.Equal((35, 35), (host.Settings.TaskCountdownSeconds, host.Agents.CountdownSeconds));
            Assert.True(settingsVm.HasTaskCountdown);

            // Change via MCP tool -> updates config, AgentTasks, and open SettingsViewModel
            Assert.Equal("applied", (await Set(vm, "task_confirmation", "always")).GetProperty("status").GetString());
            Assert.Equal(TaskConfirmation.Always, host.Settings.TaskConfirmation);
            Assert.Equal(TaskConfirmation.Always, host.Agents.ConfirmationMode);
            await Until(() => settingsVm.TaskConfirmation?.Value == "always");
            Assert.Contains("pauses on a confirmation card", settingsVm.TaskConfirmationHelp);
            Assert.False(settingsVm.HasTaskCountdown);

            // Change via Settings UI -> persists and updates AgentTasks
            settingsVm.TaskConfirmation = settingsVm.TaskConfirmations.Single(c => c.Value == "immediate");
            Assert.Equal(TaskConfirmation.Immediate, host.Settings.TaskConfirmation);
            Assert.Equal(TaskConfirmation.Immediate, host.Agents.ConfirmationMode);
            Assert.Contains("dispatched right away", settingsVm.TaskConfirmationHelp);

            // Chinese labels & help text
            await InChinese(async () =>
            {
                await Task.CompletedTask;
                settingsVm.Language = settingsVm.Languages.Single(l => l.Value == "zh");
                Assert.Contains(settingsVm.TaskConfirmations, c => c.Label == "智能 · 按风险和明确程度决定（默认）");
                Assert.Contains(settingsVm.TaskConfirmations, c => c.Label == "总是立即发送");
                Assert.Contains(settingsVm.TaskConfirmations, c => c.Label == "总是先确认");
                Assert.Equal("所有任务都会直接发送，不显示确认卡片或倒计时。", settingsVm.TaskConfirmationHelp);
            });
        }
        finally
        {
            settingsVm.Detach();
            window.Close();
        }
    });

    [Fact]
    public Task DraftAndCountdownCardsKeepButtonsNotesAndLocalization()
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            var window = new OverlayWindow(host, vm) { KeepPosition = true };
            try
            {
                window.Show();
                using var state = new TempState();
                await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName);
                host.Agents = agents;
                var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
                var draft = Task_("d1", AgentTaskStage.Draft, "重构设置页", canStop: true, app: "claude") with
                {
                    AppName = "Claude Code",
                    Title = "Settings refactor",
                    Project = "skyreach",
                    CanSend = true,
                    NeverSent = true,
                    Notes = "- Target: Claude Code · skyreach\n- Scope: Split settings cards\n- Boundary: No schema change"
                };
                var pending = Task_("p1", AgentTaskStage.PendingDispatch, "补单元测试", canStop: true, app: "codex") with
                {
                    AppName = "Codex",
                    ChatId = "",
                    Project = "skyreach",
                    CanSend = true,
                    NeverSent = true,
                    Selection = "Most remaining quota (82%)",
                    DispatchAt = now.AddSeconds(15),
                    Notes = "- Add draft card tests"
                };
                var ended = Task_("done1", AgentTaskStage.Completed, "旧任务", ended: true);

                vm.IsExpanded = false;
                vm.ShowTaskList([draft, pending, ended], now);
                Assert.True(vm.ShowTasks);
                Assert.Equal("d1", Assert.Single(vm.PresentedTasks).Id);
                Assert.True(vm.TaskNeedsUser);
                Assert.True(vm.HasPendingDispatch);

                // Only the card requiring a decision takes the task area.
                vm.IsExpanded = true;
                await Drawn();

                var active = window.FindControl<ScrollViewer>("ActiveTaskList")!;
                Assert.True(active.IsEffectivelyVisible);
                Assert.Contains(vm.VisibleTasks, t => t.CanSend);
                Assert.Equal("Needs you 2", vm.NeedsTitle);

                var cards = active.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).ToList();
                Assert.Single(cards);

                // First card: Draft (Send + Cancel + Notes + target app/project/chat)
                var draftItem = vm.ActiveTasks[0];
                Assert.Equal(("d1", "Awaiting confirmation", "Send", "Cancel", true, true),
                    (draftItem.Id, draftItem.Stage, draftItem.SendLabel, draftItem.StopLabel, draftItem.CanSend, draftItem.CanStop));
                Assert.Contains("skyreach · Claude Code · Settings refactor", draftItem.Place);
                Assert.Contains("Split settings cards", draftItem.Notes);
                var draftButtons = cards[0].GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Classes.Contains("taskControls")).GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chip")).Select(b => b.Content?.ToString() ?? "").ToArray();
                Assert.Equal(["Send", "Cancel"], draftButtons);

                // Second card: PendingDispatch (15s live countdown + Send now + Cancel)
                var pendingItem = vm.ActiveTasks[1];
                Assert.Equal(("p1", "Sending in 15s", "Send now", "Cancel", true, true),
                    (pendingItem.Id, pendingItem.Stage, pendingItem.SendLabel, pendingItem.StopLabel, pendingItem.CanSend, pendingItem.CanStop));
                vm.ShowTaskList([pending, ended], now);
                await Drawn();
                var remaining = Assert.Single(active.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("task") && b.IsEffectivelyVisible);
                var pendingButtons = remaining.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Classes.Contains("taskControls")).GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chip")).Select(b => b.Content?.ToString() ?? "").ToArray();
                Assert.Equal(["Send now", "Cancel"], pendingButtons);
                var options = remaining.GetVisualDescendants().OfType<ContentControl>().Single(b => b.Classes.Contains("draftEditor"));
                Assert.Equal(2, options.GetVisualDescendants().OfType<ComboBox>().Count(b => b.IsEffectivelyVisible));
                // A snapshot with no backing draft must not offer nonfunctional choices.
                Assert.False(pendingItem.CanChooseAgent);
                Assert.Equal(new Choice("codex", "Codex"), pendingItem.SelectedAgent);
                Assert.Single(remaining.GetVisualDescendants().OfType<PathIcon>(), icon => icon.IsEffectivelyVisible && icon.Classes.Contains("agentCheck"));
                Assert.Contains("Most remaining quota (82%)", pendingItem.Notes);

                // Live countdown updates smoothly as time passes
                vm.ShowTaskList([draft, pending, ended], now.AddSeconds(6));
                Assert.Equal("Sending in 9s", vm.ActiveTasks[1].Stage);
                vm.ShowTaskList([draft, pending, ended], now.AddSeconds(15));
                Assert.Equal("Sending now", vm.ActiveTasks[1].Stage);

                // A held countdown says why, and both buttons stay
                var paused = pending with { DispatchAt = null, CountdownLeft = TimeSpan.FromSeconds(7.2), CountdownPaused = true };
                var waiting = paused with { CountdownLeft = TimeSpan.FromSeconds(20), CountdownPaused = false };
                vm.ShowTaskList([draft, waiting, ended], now);
                Assert.Equal("20s countdown starts after the reply", vm.ActiveTasks[1].Stage);
                vm.ShowTaskList([draft, paused, ended], now.AddMinutes(5));
                Assert.Equal(("Paused · 8s left", "Send now", "Cancel", true, true), (pendingItem.Stage, pendingItem.SendLabel, pendingItem.StopLabel, pendingItem.CanSend, pendingItem.CanStop));
                await InChinese(async () =>
                {
                    await Task.CompletedTask;
                    vm.ShowTaskList([draft, paused, ended], now);
                    Assert.Equal("已暂停 · 剩 8 秒", vm.ActiveTasks[1].Stage);
                    vm.ShowTaskList([draft, waiting, ended], now);
                    Assert.Equal("回复结束后倒计时 20 秒", vm.ActiveTasks[1].Stage);
                });
                vm.ShowTaskList([draft, pending, ended], now.AddSeconds(15));

                // Opening details on a draft auto-expands the prompt request
                vm.ReadTask = _ => new("Full prompt for settings refactor", "", false, false);
                vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
                Assert.True(vm.TaskRequestOpen);
                Assert.Equal("Awaiting your confirmation. Click Send in the task list to launch.", vm.TaskTextLabel);
                vm.CloseTaskCommand.Execute(null);

                vm.ShowTaskCommand.Execute(pendingItem);
                Assert.True(vm.TaskRequestOpen);
                Assert.Equal("Counting down before launch. Click Send now or Cancel in the task list.", vm.TaskTextLabel);
                vm.CloseTaskCommand.Execute(null);

                // Zero main-chat LLM turns invoked throughout
                Assert.Empty(chat.Sent);
                Assert.False(vm.IsReplyPending);

                // Chinese localization check
                await InChinese(async () =>
                {
                    await Task.CompletedTask;
                    vm.ShowTaskList([draft, pending, ended], now);
                    Assert.Equal("需要你处理 2", vm.NeedsTitle);
                    Assert.Equal(("等待确认", "发送", "取消"), (vm.ActiveTasks[0].Stage, vm.ActiveTasks[0].SendLabel, vm.ActiveTasks[0].StopLabel));
                    Assert.Equal(("15 秒后发送", "立即发送", "取消"), (vm.ActiveTasks[1].Stage, vm.ActiveTasks[1].SendLabel, vm.ActiveTasks[1].StopLabel));
                    vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
                    Assert.Equal("等待你的确认。点击任务列表中的“发送”即可启动。", vm.TaskTextLabel);
                    vm.CloseTaskCommand.Execute(null);
                    vm.ShowTaskCommand.Execute(vm.ActiveTasks[1]);
                    Assert.Equal("正在启动倒计时。可在任务列表中点击“立即发送”或“取消”。", vm.TaskTextLabel);
                    vm.CloseTaskCommand.Execute(null);
                });
            }
            finally
            {
                vm.ShowTaskList([], Now);
                window.Close();
            }
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ClickingSendOnDraftCardDispatchesDirectlyInCSharpWithoutMainChatTurn()
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            var project = Path.Combine(Path.GetTempPath(), $"skyreach-ui-draft-{Guid.NewGuid():N}");
            var state = Path.Combine(Path.GetTempPath(), $"skyreach-ui-state-{Guid.NewGuid():N}");
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(state);
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, RequestedThemeVariant = ThemeVariant.Dark };
            try
            {
                var other = new UiFakeOther(project)
                {
                    Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high")),
                    Active = new(TaskCreationOptions.RunContinuationsAsynchronously)
                };
                await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state, other)
                {
                    ConfirmationMode = TaskConfirmation.Smart,
                    UsageLimits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
                    {
                        ["codex"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 87, null)]),
                        ["claude"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 32, null)])
                    })
                };
                host.Agents = agents;

                var created = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                {
                    project,
                    message = "Fix dark theme contrast\nPreserve the existing palette.",
                    acceptance = "Check both themes and all buttons",
                    when = "now",
                    summary = "修复暗色主题对比度",
                    dispatch = "confirm",
                    notes = "- Adjust border contrast"
                }), maySend: true, CancellationToken.None);
                Assert.False(created.Error);

                vm.IsExpanded = true;
                vm.RefreshTasks();
                var card = Assert.Single(vm.ActiveTasks);
                Assert.True(card.IsDraft && card.CanSend);
                Assert.Equal(0, other.Starts);

                window.Show();
                await Drawn();
                var selector = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent") && b.Classes.Contains("assigned"));
                Assert.Equal("codex", selector.CommandParameter);
                Assert.Single(selector.GetVisualDescendants().OfType<PathIcon>(), i => i.IsEffectivelyVisible && i.Classes.Contains("agentCheck"));
                Assert.Same(selector.FindResource(ThemeVariant.Dark, "ComboBoxItemBackgroundSelected"), selector.Background);
                Picture(window, "default-agent");
                Assert.True(card.CanChooseAgent);
                Assert.Single(card.AgentChoices, c => c.Account.Value == "codex");
                Assert.NotNull(card.DraftPicker);
                card.DraftPicker.Model = new Choice("tier:economy", "Economy");
                vm.RefreshTasks();
                Assert.Contains("tier:economy", card.ModelSummary);
                card.PickAgentCommand.Execute("claude");
                vm.RefreshTasks();
                Assert.Equal(new Choice("claude", "Claude Code"), card.SelectedAgent);
                var payload = Assert.Single(agents.QueuedRequests(card.Id)!);
                Assert.Equal("Fix dark theme contrast\nPreserve the existing palette.", payload.Message);
                Assert.Equal("Check both themes and all buttons", payload.Acceptance);
                Assert.DoesNotContain("assigned", selector.Classes);
                Assert.Single(card.AgentChoices, c => c.Account.Value == "claude");
                Assert.DoesNotContain("tier:economy", card.ModelSummary);
                Assert.DoesNotContain("87%", card.Notes);
                Assert.True(agents.ChangeDraftModel(card.Id, "claude", new("opus", "high")));
                vm.RefreshTasks();
                Assert.Contains("Claude Code · opus · High", card.Metadata);
                Assert.DoesNotContain("Claude Code", card.InlineMetadata);
                Assert.Contains("opus · High", card.InlineMetadata);

                // Click Send on the card -> launches directly in C#, ZERO main-chat LLM messages!
                await vm.SendDraftCommand.ExecuteAsync(card);
                await Until(() => agents.Snapshot().Single().Stage == AgentTaskStage.Working);
                Assert.Equal(1, other.Starts);
                Assert.Contains(payload.Message, other.Sent);
                Assert.Contains(payload.Acceptance!, other.Sent);
                vm.RefreshTasks();
                Assert.Equal(("Needs you 0", "Queue 0"), (vm.NeedsTitle, vm.QueueTitle));
                Assert.Contains(vm.ActiveTasks, t => t.IsRunning);
                Assert.Empty(card.ModelSummary);
                other.ReportModel!(new("Sonnet", "low"));
                vm.RefreshTasks();
                Assert.Equal("Sonnet · Low", card.ModelSummary);
                Assert.DoesNotContain("Proposed", card.Caption);
                other.Active.SetResult(new(true, null,
                    $"Done\nSKYREACH-CHECK {payload.Id} | pass | fixture | simulated | both themes\nSKYREACH: done | Done.", ""));
                await Until(() => agents.Snapshot().Single().Ended != null);
                vm.RefreshTasks();
                Assert.Empty(vm.VisibleTasks);
                Assert.DoesNotContain("Sonnet", card.Caption);
                Assert.Same(card, Assert.Single(vm.EndedTasks));
                Assert.Single(vm.Tasks, t => t.Id == card.Id);
                Assert.Empty(chat.Sent);
                Assert.False(vm.IsReplyPending);
            }
            finally
            {
                window.Close();
                Directory.Delete(project, recursive: true);
                Directory.Delete(state, recursive: true);
            }
        }, provider: Fake(chat));
    }

    private sealed class TempState : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory();
        public void Dispose() => Directory.Delete(true);
    }

    private sealed class UiDummyCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DraftClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(520, "en")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(700, "zh")]
    public Task DirectDraftChoicesPreserveCountdownAndTitle(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("audio").FullName;
        var clock = new DraftClock();
        var work = new UiFakeOther(project, "claude@work") { Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high")) };
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()),
            state.Directory.FullName, clock, work, other) { ConfirmationMode = TaskConfirmation.Smart };
        host.Agents = agents;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            var created = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = work.App, message = "Test audio", acceptance = "Check playback", summary = "Playback", dispatch = "buffered"
            }), true, default);
            Assert.False(created.Error, created.Text);
            var initial = Assert.Single(agents.Snapshot());
            Assert.NotNull(initial.DispatchAt);
            vm.RefreshTasks();
            await Until(() => vm.VisibleTasks.Single().DraftPicker?.Busy == false);
            await Drawn();
            var row = Assert.Single(vm.VisibleTasks);
            Assert.Equal(initial.DispatchAt, agents.Snapshot().Single().DispatchAt);
            var editor = window.GetVisualDescendants().OfType<ContentControl>().Single(c => c.IsEffectivelyVisible && c.Classes.Contains("draftEditor"));
            var buttons = editor.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("draftAgent")).ToArray();
            Assert.Equal(work.App, Assert.Single(buttons, b => b.Classes.Contains("assigned")).CommandParameter);
            Assert.Contains(buttons, b => b.CommandParameter as string == other.App && b.IsEffectivelyVisible);
            Picture(window, $"direct-{width}-{language}");
            ComboBox Picker(string name) => editor.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Classes.Contains(name));
            var model = Picker("draftModel");
            var effort = Picker("draftEffort");
            Assert.Equal(model.Bounds.Y, effort.Bounds.Y);
            Assert.True(model.Bounds.Right <= effort.Bounds.Left && effort.Bounds.Width > 60);
            Assert.True(model.Focus(NavigationMethod.Tab));
            Assert.True(effort.Focus(NavigationMethod.Tab));
            Assert.Null(agents.Snapshot().Single().DispatchAt);
            var updated = await agents.AskAsync(AgentTools.Steer, JsonSerializer.SerializeToElement(new
            {
                id = row.Id, message = "Test audio and volume", acceptance = "Check both channels", dispatch = "confirm"
            }), true, default);
            Assert.False(updated.Error, updated.Text);
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal("Test audio and volume", agents.Read(row.Id)!.Request);
            Assert.Equal("Check both channels", Assert.Single(agents.QueuedRequests(row.Id)!).Acceptance);
            Assert.Equal("Playback", agents.Snapshot().Single().Summary);
            Assert.Equal(0, work.Starts + other.Starts);
            await vm.SendDraftCommand.ExecuteAsync(row);
            await Until(() => work.Starts == 1);
            Assert.Contains("Test audio and volume", work.Sent);
            Assert.Contains("Check both channels", work.Sent);
            Assert.Equal(0, other.Starts);
        }
        finally
        {
            window.Close();
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
        }
    });

    [Theory]
    [InlineData("buffered", true)]
    [InlineData("confirm", true)]
    [InlineData("confirm", false)]
    public Task ExistingChatDraftCanBeEditedAndRetargetedBeforeSending(string dispatch, bool switchAccount) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("voice").FullName;
        var clock = new DraftClock();
        var work = new UiFakeOther(project, "claude@work");
        var other = new UiFakeOther(project) { Catalog = ClaudeModels(Model_("opus", "Opus", "low", "high")) };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()),
            state.Directory.FullName, clock, work, other) { ConfirmationMode = TaskConfirmation.Smart };
        host.Agents = agents;
        var created = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
        {
            chat = "c1", app = work.App, message = "Fix playback", summary = "Playback", dispatch, when = "now"
        }), true, default);
        Assert.False(created.Error, created.Text);
        clock.Now = clock.Now.AddSeconds(11);
        agents.HoldCountdowns(CountdownHold.Speech);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 390 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            var row = Assert.Single(vm.VisibleTasks);
            Assert.Equal(TaskTab.NeedsYou, row.Tab);
            Assert.Contains("Claude Code (work)", row.Metadata);
            Assert.DoesNotContain("Claude Code (work)", row.InlineMetadata);
            Assert.Contains("without the previous chat history", row.AgentNotice);
            T Field<T>(string style) where T : Control => window.GetVisualDescendants().OfType<T>()
                .Single(b => b.IsEffectivelyVisible && b.Classes.Contains(style));
            var editor = Field<ContentControl>("draftEditor");
            var accounts = editor.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent")).ToArray();
            Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Control>(), c => c.Classes.Contains("editDraft") ||
                c.Classes.Contains("queuedTitle") || c is ComboBox && c.Classes.Contains("draftAgent"));
            var model = Field<ComboBox>("draftModel");
            var effort = Field<ComboBox>("draftEffort");
            Assert.Equal(model.Bounds.Y, effort.Bounds.Y);
            Assert.True(model.Bounds.Right <= effort.Bounds.Left && effort.Bounds.Width > 60);
            void CheckAccount(UiFakeOther expected)
            {
                Assert.Equal(expected.App, Assert.Single(accounts, b => b.Classes.Contains("assigned")).CommandParameter);
                Assert.Equal(new Choice(expected.App, expected.Name), row.SelectedAgent);
                foreach (var button in accounts)
                {
                    bool selected = button.CommandParameter as string == expected.App;
                    var check = Assert.Single(button.GetVisualDescendants().OfType<PathIcon>(), i => i.Classes.Contains("agentCheck"));
                    Assert.Equal(selected, check.IsEffectivelyVisible);
                    var label = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible);
                    Assert.InRange(label.TranslatePoint(default, button)!.Value.X, selected ? 25 : 7, selected ? 27 : 9);
                    Assert.Same(editor.FindResource(editor.ActualThemeVariant, selected ? "ComboBoxItemBackgroundSelected" : "ComboBoxBackground"), button.Background);
                    Assert.InRange(button.TranslatePoint(default, editor)!.Value.X + button.Bounds.Width, 1, editor.Bounds.Width);
                }
            }
            CheckAccount(work);
            Picture(window, $"draft-{dispatch}");
            Assert.Equal("Fix playback", agents.Read(row.Id)!.Request);
            await Until(() => row.DraftPicker?.Busy == false);
            Assert.DoesNotContain("refresh", row.DraftPicker!.Status, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(dispatch == "buffered" ? TimeSpan.FromSeconds(19) : (TimeSpan?)null, agents.Snapshot().Single().CountdownLeft);
            if (switchAccount)
            {
                Assert.True(accounts.Single(b => b.CommandParameter as string == other.App).Focus(NavigationMethod.Tab));
                await Drawn();
                agents.HoldCountdowns(CountdownHold.None);
                clock.Now = clock.Now.AddMinutes(1);
                agents.CheckPendingDispatches();
                Assert.Equal(0, work.Starts);
            }
            var expected = switchAccount ? "Fix playback and test audio" : "Fix playback";
            if (switchAccount)
            {
                var amended = await agents.AskAsync(AgentTools.Steer, JsonSerializer.SerializeToElement(new
                {
                    id = row.Id, message = expected, dispatch = "confirm"
                }), true, default);
                Assert.False(amended.Error, amended.Text);
                vm.RefreshTasks();
                await Drawn();
            }
            if (switchAccount)
            {
                // Switching from countdown to confirmation moves the editor into the pinned presenter.
                editor = Field<ContentControl>("draftEditor");
                accounts = editor.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("draftAgent")).ToArray();
                var account = accounts.Single(b => b.CommandParameter as string == other.App);
                if (dispatch == "buffered")
                {
                    Assert.True(account.Focus(NavigationMethod.Tab));
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                }
                else Click(window, account, new Rect(account.Bounds.Size).Center);
                await Drawn();
                Assert.Equal((other.App, ""), (row.App, row.ChatId));
                CheckAccount(other);
                Picture(window, $"switched-{dispatch}");
                Assert.Equal("Playback", agents.Snapshot().Single().Summary);
                Assert.Contains("New session", row.AgentNotice);
                Assert.DoesNotContain("(work)", row.Metadata);
            }
            vm.IsExpanded = false;
            Assert.Empty(vm.VisibleTasks);
            vm.IsExpanded = true;
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal(expected, agents.Read(row.Id)!.Request);
            Assert.Equal(0, work.Starts + other.Starts);
            var send = Field<Button>("sendDraft");
            Click(window, send, new Rect(send.Bounds.Size).Center);
            Assert.False(row.CanSend);
            await vm.SendDraftCommand.ExecuteAsync(row);
            await Until(() => work.Starts + other.Starts == 1);
            var chosen = switchAccount ? other : work;
            Assert.Equal((1, switchAccount ? 0 : 1), (chosen.Starts, chosen.Replies));
            Assert.Equal(project, chosen.Folder);
            Assert.Contains(expected, chosen.Sent);
            if (switchAccount)
            {
                Assert.Contains("follow-up in a new session", chosen.Sent);
                Assert.Equal((0, 0), (work.Reads, work.Starts));
            }
        }
        finally { window.Close(); }
    });

    private sealed class UiFakeOther(string project, string app = "claude") : IOtherAgent
    {
        public string App => app;
        public string Name => app == "dsh" ? "DeepSeek Harness" : app == "claude@work" ? "Claude Code (work)" : "Claude Code";
        public int Replies, Reads;
        public string Sent = "", Folder = "";
        public AgentModels? Catalog;
        public Task<AgentModels> ModelsAsync(CancellationToken token) =>
            Task.FromResult(Catalog ?? throw new AgentError(Skyreach.Core.Chat.Dsh.DshCli.NoModels));
        public int Starts;
        public Action<ModelUse>? ReportModel;
        public TaskCompletionSource<RelayResult>? Active;
        public AgentStep? Step;
        public string Project => project;
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult<List<OtherChat>>([new(App, "c1", "Chat", project, DateTime.UtcNow)]);
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<ChatMessage>>([]);
        }
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public bool Busy(string chat) => false;
        public bool CanSteer(string chat) => false;
        public string? CannotStart(string folder) => null;
        public IOtherRelay NewRelay() => new Relay(this);

        private sealed class Relay(UiFakeOther owner) : IOtherRelay
        {
            public bool OwnsRunningTask => owner.Step != null;
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written => "";
            public TokenUse? Tokens => null;
            public AgentStep? Step => owner.Step;
            public ModelRun? Run { get; set; }
            public event Action<ModelUse>? Used;
            public event Action<string>? Note { add { } remove { } }
            public event Action? RunsHere;
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;

            public Task<RelayResult> StartAsync(string folder, string title, string id, string message, CancellationToken token)
            {
                (owner.Sent, owner.Folder) = (message, folder);
                owner.ReportModel = Used;
                Interlocked.Increment(ref owner.Starts);
                RunsHere?.Invoke();
                Placed?.Invoke($"c-{id}", id);
                Delivered?.Invoke(Delivery.Active);
                return owner.Active?.Task.WaitAsync(token) ?? Task.FromResult(new RelayResult(true, null, "Done", ""));
            }

            public Task<RelayResult> SendAsync(OtherChat chat, string id, string message, bool now, CancellationToken token)
            {
                owner.Replies++;
                return StartAsync(chat.Folder, chat.Title, id, message, token);
            }
            public Task<RelayResult> RejoinAsync(OtherChat chat, string id, string place, bool ranHere, CancellationToken token) => Task.FromResult(new RelayResult(true, null, "Done", ""));
            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => Task.FromResult(new RelayResult(true, null, "Done", ""));
            public Task SteerAsync(string message, Action<Delivery> delivered, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
