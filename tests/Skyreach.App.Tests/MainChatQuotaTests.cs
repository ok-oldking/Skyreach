using Skyreach.App.Services;
using Skyreach.Core;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task SingleAgentLimitKeepsDraftWithoutProbingOtherAccounts()
    {
        var first = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready)]));
            host.Limits = Quotas(("codex", 0), ("claude", 90));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(new(), "claude")] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            await Until(() => !vm.IsReplyPending);
            Assert.Empty(first.Sent);
            Assert.Equal("Question", vm.ComposerText);
            Assert.True(vm.StatusIsError);
            Assert.Contains("Wait until it resets", vm.Status);
            Assert.DoesNotContain("another", vm.Status);
            Assert.Null(host.Limits.Known("claude"));
            host.ApplyAccounts(AgentRoster.From([("codex", AgentReadiness.Ready), ("claude", AgentReadiness.Ready)]));
            Assert.Equal("claude", (await vm.MainQuota.NextAsync(false, default))?.App);
        }, provider: Fake(first));
    }

    private const string QuotaError = "You've hit your usage limit. Try again later.";

    private static ChatProvider QuotaProvider(LongChat chat, string app) =>
        Fake(chat) with { Id = app, App = app, Name = app };

    private static UsageLimits Quotas(params (string App, double Left)[] limits) =>
        new(limits.ToDictionary(item => item.App, item =>
            (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
                Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, item.Left, DateTime.UtcNow.AddHours(1))]))));

    [Fact]
    public void MainQuotaNeedsCurrentApplicableEvidence()
    {
        var now = DateTime.UtcNow;
        var empty = new AgentLimits("codex", [new("", 300, 1, now.AddHours(1)), new("", 10080, 0, now.AddDays(1))], now);
        Assert.Equal(0, MainChatQuota.Remaining(empty, "", now));
        Assert.Equal(1, MainChatQuota.Remaining(empty with { Limits = [empty.Limits[0]] }, "", now));
        Assert.Null(MainChatQuota.Remaining(null, "", now));
        Assert.Null(MainChatQuota.Remaining(empty with { Problem = UsageLimits.Failed }, "", now));
        Assert.Null(MainChatQuota.Remaining(empty, "", now + UsageLimits.Fresh));
        Assert.Null(MainChatQuota.Remaining(empty with { Limits = [new("", 300, 0, now)] }, "", now));
        var grouped = new AgentLimits("antigravity", [new("Gemini", 300, 20, null), new("Claude", 300, 0, null)], now);
        Assert.Equal(20, MainChatQuota.Remaining(grouped, "gemini", now));
        Assert.Equal(0, MainChatQuota.Remaining(grouped, "claude", now));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("refused")]
    [InlineData("accepted")]
    public Task MainQuotaContinuesOnceWithTheSameHistoryAndMessage(string when)
    {
        var first = new LongChat();
        var second = new LongChat();
        var next = QuotaProvider(second, "claude");
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 0), ("claude", 25));
            vm.MainQuota = new(host) { Providers = [host.Provider, next] };
            await Opened(vm, first, Talk);
            if (when == "before") await host.Limits.ReadAsync("codex");
            var accepted = 0;
            vm.MessageAccepted += _ => accepted++;
            vm.Attachments.Add(new(AttachmentKind.Text, "note", Text: "details"));
            Say(vm, "Question");
            if (when == "before") Assert.Empty(first.Sent);
            else
            {
                Assert.Single(first.Sent);
                if (when == "accepted") { first.Accept(); first.Break(QuotaError); }
                else first.Refuse(QuotaError);
            }
            await Until(() => host.Provider == next);
            Assert.Contains("switched to claude", vm.ChatNotice);
            Assert.DoesNotContain("billed", vm.ChatNotice);
            Assert.True(vm.IsReplyPending);
            second.Show(new("b", "claude"));
            second.Name("chat-b");
            await Until(() => second.Sent.Count > 0);
            var sent = Assert.Single(second.Sent);
            Assert.Equal(("b", "Question", "details"), (sent.SessionId, sent.Text, Assert.Single(sent.Attachments).Text));
            Assert.Contains("User: Hello", sent.Handover);
            Assert.DoesNotContain("Question", sent.Handover);
            if (when != "before") Assert.Equal(first.Sent[0].Stamp!.Sent, sent.Stamp!.Sent);
            first.Break(QuotaError);
            second.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Equal(1, accepted);
            Assert.Single(second.Sent);
            Assert.Equal(("Question", "Done.", ""), (vm.Prompt, vm.ReplyText, vm.ComposerText));
            Assert.Equal(["Hello", "Hi.", "-- Continued with Plain"], Lines(vm));
            var saved = SavedConversation.Read()!;
            Assert.Equal(["codex", "claude"], vm.Lines.Get(saved.Line)!.Parts.Select(p => p.App));
        }, provider: Fake(first));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public Task MainQuotaRequiresConfirmedExhaustionBeforeUsingTheBilledRelay(int? left, bool billed)
    {
        var first = new LongChat();
        return Run(async (host, vm, _) =>
        {
            var profile = AppPaths.ConfigDirectory;
            foreach (var id in new[] { "other", "zhongzhuan" })
            {
                var home = Directory.CreateDirectory(Path.Combine(profile, ".codex-" + id));
                File.WriteAllText(Path.Combine(home.FullName, "config.toml"), "model_provider = 'relay'");
            }
            using var accounts = CodexAccounts.UseForTest(profile, Path.Combine(profile, ".codex"));
            var relay = QuotaProvider(new(), "codex@zhongzhuan");
            var subscription = QuotaProvider(new(), "claude");
            host.Limits = left == null ? Quotas(("codex", 0)) : Quotas(("codex", 0), ("claude", left.Value));
            vm.MainQuota = new(host)
            {
                Providers = [host.Provider, ChatProviders.DeepSeekHarness, QuotaProvider(new(), "codex@other"), relay, subscription],
                Models = (app, _) => Task.FromResult(new AgentModels([new("model", "Model", [])], new Dictionary<string, AgentModel>(), []))
            };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            await Until(() => host.Chat != first || !vm.IsReplyPending);
            if (left == null)
            {
                Assert.Same(first, host.Chat);
                Assert.Equal("Question", vm.ComposerText);
                return;
            }
            Assert.Equal(billed ? relay : subscription, host.Provider);
            Assert.Equal(billed, vm.ChatNotice.Contains("billed by usage"));
            Assert.Empty(first.Sent);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaStopWhileCheckingNeverSends()
    {
        var first = new LongChat();
        return Run(async (host, vm, _) =>
        {
            var read = new TaskCompletionSource<IReadOnlyList<UsageLimit>>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Limits = new(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
            {
                ["codex"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 0, null)]),
                ["claude"] = token => read.Task.WaitAsync(token)
            });
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(new(), "claude")] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            vm.Stop();
            await Until(() => !vm.IsReplyPending);
            read.SetResult([new("", 300, 100, null)]);
            await host.Limits.ReadAsync("claude");
            Assert.Same(first, host.Chat);
            Assert.Empty(first.Sent);
            Assert.Equal(0, first.Stops);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaFailedOpeningKeepsDraftAndConversationForReconnect()
    {
        var first = new LongChat();
        var second = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 0), ("claude", 50));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(second, "claude")] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            await Until(() => host.Chat == second);
            second.FailToOpen("Offline");
            await Until(() => !vm.IsReplyPending);
            Assert.Equal("Question", vm.ComposerText);
            second.Show(new("b", "claude"));
            await Until(() => vm.Session?.Id == "b");
            Assert.Empty(second.Sent);
            Assert.Equal(["Hello", "Hi."], Lines(vm));
            vm.IsConnected = true;
            vm.SendCommand.Execute(null);
            var sent = Assert.Single(second.Sent);
            Assert.Equal("Question", sent.Text);
            Assert.Contains("User: Hello", sent.Handover);
            Assert.DoesNotContain("Question", sent.Handover);
        }, provider: Fake(first));
    }

    [Theory]
    [InlineData(true, QuotaError)]
    [InlineData(false, "429 Too many requests")]
    [InlineData(false, "Could not read the usage limits.")]
    [InlineData(false, "You have exceeded the rate limit.")]
    public Task MainQuotaNeverRetriesWorkOrTransientThrottling(bool worked, string error)
    {
        var first = new LongChat { HasWorked = worked };
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("claude", 50));
            vm.MainQuota = new(host) { Providers = [QuotaProvider(new(), "claude")] };
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            first.Accept();
            first.Break(error);
            await Until(() => !vm.IsReplyPending);
            Assert.Same(first, host.Chat);
            Assert.Single(first.Sent);
            Assert.True(vm.StatusIsError);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaKeepsPendingProjectRulesAndShowsBothNotices()
    {
        var first = new LongChat();
        var second = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 0), ("claude", 50));
            await host.Limits.ReadAsync("codex");
            Assert.True(vm.MainQuota.Blocked("", null));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(second, "claude")] };
            await Opened(vm, first, Talk);
            const string earlier = "Garden uses the green profile";
            await Remember(vm, new { action = "add", scope = "project", section = "projects", text = earlier });
            Say(vm, "Another project rule");
            await Until(() => host.Chat == second);
            second.Show(new("b", "claude"));
            await Until(() => second.Sent.Count == 1);
            second.Accept();
            const string later = "Garden runs tests offline";
            await Remember(vm, new { action = "add", scope = "project", section = "projects", text = later });
            Assert.Equal([earlier, later], host.Agents.PendingProjectRules!());
            Assert.Empty(host.Guide.Notes);
            Assert.Contains("switched to claude", vm.ChatNotice);
            Assert.Contains("pending", vm.ChatNotice);
            second.End();
            await Until(() => !vm.IsReplyPending);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaSkipsUnknownCandidatesAndUsesPanelOrder()
    {
        var first = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("claude", 12), ("antigravity", 99));
            var claude = QuotaProvider(new(), "claude");
            vm.MainQuota = new(host)
            {
                Providers = [host.Provider, QuotaProvider(new(), "codex@personal"), claude, QuotaProvider(new(), "antigravity")]
            };
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            Assert.Single(first.Sent);
            first.Refuse("Individual quota reached.");
            await Until(() => host.Provider == claude);
            Assert.Equal(UsageLimits.NoLimits, host.Limits.Known("codex@personal")?.Problem);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaDoesNotBounceWhenEveryAccountRefuses()
    {
        var first = new LongChat();
        var second = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 50), ("claude", 50));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(second, "claude")] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            first.Refuse(QuotaError);
            await Until(() => host.Chat == second);
            second.Show(new("b", "claude"));
            await Until(() => second.Sent.Count == 1);
            second.Refuse(QuotaError);
            await Until(() => !vm.IsReplyPending);
            Assert.Same(second, host.Chat);
            Assert.Equal("Question", vm.ComposerText);
            Assert.Single(first.Sent);
            Assert.Single(second.Sent);
            Assert.True(vm.StatusIsError);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaWithoutAnAvailableAccountKeepsTheDraft()
    {
        var first = new LongChat();
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 0), ("claude", 0));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(new(), "claude")] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            await Until(() => !vm.IsReplyPending);
            Assert.Empty(first.Sent);
            Assert.Same(first, host.Chat);
            Assert.Equal("Question", vm.ComposerText);
            Assert.True(vm.StatusIsError);
        }, provider: Fake(first));
    }

    [Fact]
    public Task MainQuotaNeverSwitchesToAdditionalClaudeAccountsOnExhaustion()
    {
        var first = new LongChat();
        var workChat = new LongChat();
        var workProvider = QuotaProvider(workChat, "claude@work") with { AccountId = "work" };
        return Run(async (host, vm, _) =>
        {
            host.Limits = Quotas(("codex", 0), ("claude", 0), ("claude@work", 95));
            vm.MainQuota = new(host) { Providers = [host.Provider, QuotaProvider(new(), "claude"), workProvider] };
            await host.Limits.ReadAsync("codex");
            await Opened(vm, first, Talk);
            Say(vm, "Question");
            await Until(() => !vm.IsReplyPending);
            Assert.Empty(first.Sent);
            Assert.Empty(workChat.Sent);
            Assert.Same(first, host.Chat);
            Assert.NotEqual(workProvider, host.Provider);
            Assert.Equal("Question", vm.ComposerText);
            Assert.True(vm.StatusIsError);
        }, provider: Fake(first));
    }

    [Fact]
    public async Task AppHostAndSettingsCatalogPersistExplicitSecondaryClaudeAccountAndDoNotFallbackWhenSignedOut()
    {
        var profile = Directory.CreateTempSubdirectory("skyreach-app-claude-accounts-");
        try
        {
            Directory.CreateDirectory(Path.Combine(profile.FullName, ".claude"));
            Directory.CreateDirectory(Path.Combine(profile.FullName, ".claude-work"));
            using var claudeScope = ClaudeAccounts.UseForTest(profile.FullName, Path.Combine(profile.FullName, ".claude"));
            var workAccount = ClaudeAccounts.Find("work")!;
            var workChat = new LongChat();
            var workProvider = Fake(workChat) with
            {
                Id = ClaudeCodeBackend.Id + "@work",
                Name = workAccount.Name,
                App = workAccount.App,
                AccountId = workAccount.Id,
                SavedChat = s => s.ClaudeAccountChats.GetValueOrDefault("work", ""),
                SaveChat = (s, c) => s.ClaudeAccountChats["work"] = c,
                SavedModel = s => s.ClaudeAccountModels.GetValueOrDefault("work"),
                SaveModel = (s, m) => s.ClaudeAccountModels["work"] = m
            };
            await Run(async (host, vm, _) =>
            {
                var catalog = new AppSettingsCatalog(host, vm, () => null, _ => { });
                Assert.NotNull(catalog.Find("claude@work_model"));
                Assert.NotNull(catalog.Find("claude@work_effort"));
                Assert.NotNull(catalog.Find("claude@work_side_chat_model"));

                var draft = new SettingsDraft(new Core.Configuration.AppSettings());
                Assert.Null(catalog.Find("claude@work_model")!.Write(draft, "claude-opus-5-6"));
                Assert.Null(catalog.Find("claude@work_effort")!.Write(draft, "high"));
                var applied = new Core.Configuration.AppSettings();
                catalog.Find("claude@work_model")!.Copy(draft.Values, applied);
                catalog.Find("claude@work_effort")!.Copy(draft.Values, applied);
                Assert.Equal(new ModelChoice("claude-opus-5-6", "high"), applied.ClaudeAccountModels["work"]);

                Assert.True(host.SwitchProvider(workProvider));
                Assert.Equal((ClaudeCodeBackend.Id, "work"), (host.Settings.DefaultProvider, host.Settings.ClaudeAccount));

                var defaultClaude = new LongChat();
                host.Limits = Quotas(("claude@work", 50), ("claude", 90));
                vm.MainQuota = new(host) { Providers = [workProvider, QuotaProvider(defaultClaude, "claude")] };
                await Opened(vm, workChat, Talk);
                Say(vm, "Check work account");
                Assert.Single(workChat.Sent);
                workChat.Refuse(ClaudeAccounts.SignedOut(workAccount));
                await Until(() => !vm.IsReplyPending);
                Assert.Same(workChat, host.Chat);
                Assert.Empty(defaultClaude.Sent);
                Assert.True(vm.StatusIsError);
                Assert.Contains(".claude-work", vm.Status);
            });
        }
        finally
        {
            profile.Delete(true);
        }
    }
}
