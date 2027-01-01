using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Tests;

namespace Skyreach.App.Tests;

/// <summary>The manual resets of a Codex account below its limits, and the button that uses one. The accounts are made up, so none is ever spent.</summary>
public partial class CompanionOverlayTests
{
    /// <summary>The overlay with two made-up accounts: the one of the main chat, and "personal", which only the test shows.</summary>
    private Task WithResets(Func<Skyreach.App.Services.AppHost, OverlayViewModel, UsageAgent, FakeResets, UsageAgent, FakeResets, Task> test) => Run(async (host, vm, _) =>
    {
        var profile = AppPaths.ConfigDirectory;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, ".codex-personal")).FullName, "config.toml"), "");
        using var accounts = CodexAccounts.UseForTest(profile, Path.Combine(profile, ".codex"));
        var (main, other) = (new FakeResets(), new FakeResets());
        await host.Agents.DisposeAsync();
        host.Agents = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? main : other), Path.Combine(profile, "resets"), TimeProvider.System);
        host.Limits = new((app, token) => host.Agents.CodexLimitsAsync(app, token), (app, token) => host.Agents.CodexResetsAsync(app, token));
        var codex = vm.ChatUsage!;
        var personal = new UsageAgent("codex@personal", "Codex (personal)") { UseReset = codex.UseReset };
        await test(host, vm, codex, main, personal, other);
    });

    private static async Task ReadAsync(OverlayViewModel vm, params UsageAgent[] agents)
    {
        vm.LookAtUsageCommand.Execute(agents);
        await Shown(() => agents.All(a => a is { IsReading: false, Limits: not null }));
    }

    [Theory]
    [InlineData("en", "1 manual reset available", "3 manual resets available", "1 manual reset available · expires in 5h", "3 manual resets available · one expires in 5h")]
    [InlineData("zh", "有 1 次手动重置可用", "有 3 次手动重置可用", "有 1 次手动重置可用 · 5 小时后过期", "有 3 次手动重置可用 · 其中 1 次将在 5 小时后过期")]
    public Task TheLineCountsTheResetsOfTheAccount(string language, string one, string several, string oneSoon, string severalSoon) => Run((_, vm, _) =>
    {
        Localizer.Instance.SetLanguage(language);
        try
        {
            var codex = vm.UsageAgents[0];
            (string Line, bool Button) Show(ManualResets? resets, double left = 50)
            {
                OverlayViewModel.ShowUsage(codex, new("codex", [new("", 300, left, Now.AddHours(2))], Now) { ManualResets = resets }, Now);
                return (codex.ManualResets, codex.ShowsUseReset);
            }
            Assert.Equal(("", false), Show(null, left: 0));
            Assert.Equal(("", false), Show(new(0, []), left: 0));
            Assert.DoesNotContain("\n\n", codex.RingTip);
            Assert.False(codex.HasManualResets || codex.OffersReset);
            Assert.Equal((one, false), Show(new(1, [])));
            Assert.Equal((several, false), Show(new(3, [new("a", Now.AddDays(3)), new("b", null)])));
            Assert.EndsWith(several, codex.RingTip);
            Assert.Equal((several, true), Show(new(3, []), left: 0));
            Assert.Equal((oneSoon, true), Show(new(1, [new("a", Now.AddHours(5))])));
            Assert.Equal((severalSoon, true), Show(new(3, [new("a", Now.AddHours(9)), new("b", Now.AddHours(5))])));
            // It has nothing to do with a global reset.
            Assert.Null(codex.GlobalReset);
            Assert.All(codex.Rows, r => Assert.False(r.IsGlobal));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task TheButtonFollowsTheLimitsAndAQuestionThatIsNoLongerTrueGoesAway() => WithResets(async (host, vm, codex, main, _, _) =>
    {
        (main.Used5Hours, main.UsedWeek) = (99, 40);
        await ReadAsync(vm, codex);
        Assert.Equal(("2 manual resets available", false), (codex.ManualResets, codex.CanUseReset));
        codex.AskResetCommand.Execute(null);
        Assert.False(codex.ConfirmsReset);
        main.UsedWeek = 100;
        OverlayViewModel.ShowUsage(codex, await host.Limits.ReadAsync("codex", again: true), DateTime.UtcNow);
        Assert.True(codex.ShowsUseReset);
        codex.AskResetCommand.Execute(null);
        Assert.Equal((true, false), (codex.ConfirmsReset, codex.ShowsUseReset));
        main.UsedWeek = 0;
        OverlayViewModel.ShowUsage(codex, await host.Limits.ReadAsync("codex", again: true), DateTime.UtcNow);
        Assert.Equal((false, false), (codex.ConfirmsReset, codex.CanUseReset));
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Empty(main.Requests);
    });

    [Fact]
    public Task OnlyAConfirmationUsesOneResetOfExactlyThatAccount() => WithResets(async (_, vm, codex, main, personal, other) =>
    {
        other.Credits = [("late", "available", DateTime.UtcNow.AddHours(20)), ("first", "available", DateTime.UtcNow.AddHours(3)), ("gone", "redeemed", DateTime.UtcNow.AddHours(1))];
        await ReadAsync(vm, codex, personal);
        await personal.ConfirmResetCommand.ExecuteAsync(null);
        personal.AskResetCommand.Execute(null);
        Assert.Equal("Use a manual reset of Codex (personal)? This spends one reset and cannot be undone.", personal.ResetQuestion);
        Assert.False(codex.ConfirmsReset);
        personal.CancelResetCommand.Execute(null);
        await personal.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Empty(other.Requests);

        personal.AskResetCommand.Execute(null);
        var gate = new TaskCompletionSource();
        other.Next.Enqueue(async (server, _) => { await gate.Task; return server.Use(server.Requests[^1].Key); });
        // A double click.
        var first = personal.ConfirmResetCommand.ExecuteAsync(null);
        var second = personal.ConfirmResetCommand.ExecuteAsync(null);
        Assert.True(second.IsCompleted);
        await Shown(() => other.Requests.Count == 1);
        Assert.Equal((true, false, "Using a manual reset…"), (personal.UsesReset, personal.ShowsUseReset, personal.ResetResult));
        personal.AskResetCommand.Execute(null);
        Assert.False(personal.ConfirmsReset);
        gate.SetResult();
        await first;
        // The one that expires first, with a key of its own.
        var request = Assert.Single(other.Requests);
        Assert.True(Guid.TryParse(request.Key, out var _));
        Assert.Equal("first", request.Credit);
        Assert.Empty(main.Requests);
        // The limits were read again.
        Assert.Equal(("One manual reset was used, and the limits were reset.", false, false), (personal.ResetResult, personal.ResetFailed, personal.UsesReset));
        Assert.StartsWith("1 manual reset available", personal.ManualResets);
        Assert.Equal([0d, 0d], personal.Rows.Select(r => r.Used));
        Assert.Equal(100d, codex.Rows[0].Used);

        // The next one is a new attempt. With a used-up limit as the only reason, the provider chooses the reset.
        codex.AskResetCommand.Execute(null);
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Null(Assert.Single(main.Requests).Credit);
        Assert.NotEqual(request.Key, main.Requests[0].Key);
        // The answer does not stay for good.
        OverlayViewModel.ShowUsage(codex, codex.Limits!, DateTime.UtcNow.AddMinutes(6));
        Assert.False(codex.HasResetResult || codex.OffersReset);
    });

    [Theory]
    [InlineData("reset", "One manual reset was used, and the limits were reset.", "已使用 1 次手动重置，限额已重置。", false)]
    [InlineData("alreadyRedeemed", "This attempt had already used one manual reset. No second one was used.", "这次操作此前已经使用了 1 次手动重置，没有再消耗第二次。", false)]
    [InlineData("nothingToReset", "There was nothing to reset, so no manual reset was used.", "没有需要重置的限额，因此未使用手动重置。", true)]
    [InlineData("noCredit", "There was no manual reset to use any more. None was used.", "已经没有可用的手动重置，未使用任何重置。", true)]
    [InlineData("refused", "Codex refused the request. No manual reset was used.", "Codex 拒绝了请求，未使用手动重置。", true)]
    [InlineData("changed", "The limits have changed since, so no manual reset was used.", "限额已发生变化，因此未使用手动重置。", true)]
    [InlineData("unreadable", "Codex could not be reached. No manual reset was used.", "无法连接 Codex，未使用手动重置。", true)]
    [InlineData("unknown", "It is not known whether the manual reset was used. Compare the limits and the number of resets. Trying again cannot use a second one.", "无法确定手动重置是否已使用。请查看限额和剩余重置次数。重试不会消耗第二次重置。", true)]
    public Task EveryOutcomeIsToldAndTheLimitsAreReadAgain(string outcome, string english, string chinese, bool failed) => WithResets(async (host, vm, codex, main, _, _) =>
    {
        await ReadAsync(vm, codex);
        if (outcome is "changed" or "unreadable")
        {
            // Between the question and the confirmation, the window starts again, or the limits cannot be read any more.
            (main.Used5Hours, main.NoLimits) = (outcome == "changed" ? 1 : 100, outcome == "unreadable");
            await host.Limits.ReadAsync("codex", again: true);
        }
        else main.Next.Enqueue(outcome switch { "refused" => FakeResets.Fails(-32600), "unknown" => FakeResets.Fails(-32603), _ => FakeResets.Says(outcome) });
        if (outcome == "unknown") main.Next.Enqueue(FakeResets.Fails(-32603));
        codex.AskResetCommand.Execute(null);
        var reads = main.Reads.Count;
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Equal(outcome switch { "changed" or "unreadable" => 0, "unknown" => 2, _ => 1 }, main.Requests.Count);
        Assert.True(main.Reads.Count > reads);
        Assert.Equal((english, failed, true), (codex.ResetResult, codex.ResetFailed, codex.OffersReset));
        try
        {
            Localizer.Instance.SetLanguage("zh");
            codex.Translate();
            Assert.Equal(chinese, codex.ResetResult);
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    });

    [Fact]
    public Task AnUnknownAttemptIsTriedAgainWithItsKeyAlsoWhenTheLimitsCannotBeRead() => WithResets(async (_, vm, codex, main, _, _) =>
    {
        main.Credits = [("soon", "available", DateTime.UtcNow.AddHours(2))];
        await ReadAsync(vm, codex);
        Assert.Equal("Use reset", codex.UseResetText);
        // The reset is used, but every answer gets lost, also the one about the limits.
        main.Next.Enqueue(FakeResets.UsesButFails());
        main.Next.Enqueue((server, _) => { server.NoLimits = true; throw new CodexAppServerException("Synthetic lost connection"); });
        codex.AskResetCommand.Execute(null);
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        var tries = main.Requests.Count;
        Assert.Equal(ManualResetOutcome.Unknown, codex.ResetOutcome);
        Assert.Equal((true, "Try again"), (codex.ShowsUseReset, codex.UseResetText));

        // The refusal is only about the second try, so the first is as unknown as before.
        main.Next.Enqueue(FakeResets.Fails(-32600));
        codex.AskResetCommand.Execute(null);
        Assert.StartsWith("Try the last attempt for Codex again?", codex.ResetQuestion);
        Assert.Equal(tries, main.Requests.Count);
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Equal(ManualResetOutcome.Unknown, codex.ResetOutcome);

        main.NoLimits = false;
        codex.AskResetCommand.Execute(null);
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        Assert.Equal(ManualResetOutcome.AlreadyRedeemed, codex.ResetOutcome);
        Assert.Single(main.Requests.Distinct());
        Assert.Equal((1, 1), (main.Available, main.Spent.Count));
        Assert.Null(codex.ResetAttempt);
    });

    [Fact]
    public Task AfterAWhileAnUnknownAttemptMakesRoomForANewOne() => WithResets(async (_, vm, codex, main, _, _) =>
    {
        await ReadAsync(vm, codex);
        for (var i = 0; i < 2; i++) main.Next.Enqueue(FakeResets.Fails(-32603));
        codex.AskResetCommand.Execute(null);
        await codex.ConfirmResetCommand.ExecuteAsync(null);
        OverlayViewModel.ShowUsage(codex, codex.Limits!, DateTime.UtcNow.AddMinutes(50));
        Assert.Equal(("Try again", ManualResetOutcome.Unknown), (codex.UseResetText, codex.ResetOutcome));
        OverlayViewModel.ShowUsage(codex, codex.Limits!, DateTime.UtcNow.AddMinutes(61));
        Assert.Equal(("Use reset", (ManualResetOutcome?)null), (codex.UseResetText, codex.ResetOutcome));
    });

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task ThePopupAsksBeforeItUsesAReset(string language) => WithResets(async (host, vm, codex, main, _, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            Localizer.Instance.SetLanguage(language);
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var header = window.FindControl<UsageRing>("ChatUsageRing")!;
            var ring = header.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            List<Button> Buttons(string name) => header.Body.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains(name)).ToList();
            void Click(Button button)
            {
                var root = TopLevel.GetTopLevel(button)!;
                var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), root)!.Value;
                root.MouseMove(at);
                root.MouseDown(at, MouseButton.Left);
                root.MouseUp(at, MouseButton.Left);
            }
            await FirstReading(vm, header);
            header.Open();
            await Shown(() => header.IsOpen && codex is { IsReading: false, CanUseReset: true });
            // Only the account that has some, with every text in full.
            var use = Assert.Single(Buttons("useReset"));
            Assert.Empty(Buttons("confirmReset"));
            Click(use);
            await Drawn();
            Assert.Empty(Buttons("useReset"));
            var texts = header.Body.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
            Assert.Single(texts, t => t.Text == codex.ResetQuestion);
            Assert.All(texts, t => Assert.DoesNotContain(t.TextLayout.TextLines, l => l.HasCollapsed));
            Click(Assert.Single(Buttons("cancelReset")));
            await Drawn();
            Assert.Empty(main.Requests);
            // Closing the popup also takes the question back.
            Click(Assert.Single(Buttons("useReset")));
            header.Close();
            header.Open();
            await Drawn();
            Assert.False(codex.ConfirmsReset);

            Click(Assert.Single(Buttons("useReset")));
            await Drawn();
            Click(Assert.Single(Buttons("confirmReset")));
            await Shown(() => codex is { UsesReset: false, ResetOutcome: ManualResetOutcome.Reset });
            Assert.Single(main.Requests);
            Assert.Single(header.Body.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == codex.ResetResult);
            Assert.Empty(Buttons("useReset"));
            // None of these buttons changes the agent of the main chat.
            Assert.Equal("codex", host.Provider.App);
            header.Close();

            // With the keyboard, the harmless answer comes first, and nothing is pressed after the confirmation.
            (main.Used5Hours, main.Available) = (100, 2);
            OverlayViewModel.ShowUsage(codex, await host.Limits.ReadAsync("codex", again: true), DateTime.UtcNow);
            Assert.True(ring.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Shown(() => header.IsOpen && header.Body.IsKeyboardFocusWithin);
            Assert.False(Buttons("useReset")[0].IsFocused);
            var root = TopLevel.GetTopLevel(header.Body)!;
            void Enter()
            {
                root.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                root.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            }
            Buttons("useReset")[0].Focus(NavigationMethod.Tab);
            Enter();
            await Drawn();
            Assert.True(Assert.Single(Buttons("cancelReset")).IsFocused);
            Buttons("confirmReset")[0].Focus(NavigationMethod.Tab);
            Enter();
            Enter();
            await Shown(() => codex is { UsesReset: false, ResetOutcome: ManualResetOutcome.Reset });
            Assert.Equal((2, true, "codex"), (main.Requests.Count, header.IsOpen, host.Provider.App));
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    });

    [Fact]
    public Task TheTipOfATaskLetsTheMouseInWhileAResetCanBeUsed() => WithResets(async (host, vm, codex, main, _, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working)], Now);
            await Drawn();
            var usage = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<UsageRing>().Single(r => r.IsEffectivelyVisible);
            main.Used5Hours = 20;
            OverlayViewModel.ShowUsage(codex, await host.Limits.ReadAsync("codex", again: true), DateTime.UtcNow);
            await Drawn();
            // Only a count, so it is a tip as usual.
            usage.Open();
            Assert.Equal((true, false), (codex.HasManualResets, usage.IsOpen));
            main.Used5Hours = 100;
            OverlayViewModel.ShowUsage(codex, await host.Limits.ReadAsync("codex", again: true), DateTime.UtcNow);
            await Drawn();
            usage.Open();
            await Drawn();
            Assert.True(usage.IsOpen);
            Assert.Single(usage.Body.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Classes.Contains("useReset"));
        }
        finally { window.Close(); }
    });
}
