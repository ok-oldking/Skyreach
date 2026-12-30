using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

public sealed class ClaudeAccountsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-claude-accounts-");
    private readonly string _profile;
    private readonly string _state;
    private readonly string _project;

    public ClaudeAccountsTests()
    {
        _profile = Directory.CreateDirectory(Path.Combine(_root.FullName, "profile")).FullName;
        _state = Directory.CreateDirectory(Path.Combine(_root.FullName, "state")).FullName;
        _project = Directory.CreateDirectory(Path.Combine(_root.FullName, "project")).FullName;
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string CreateAccount(string id) =>
        Directory.CreateDirectory(Path.Combine(_profile, id.Length == 0 ? ".claude" : $".claude-{id}")).FullName;

    private static string WriteChat(string configDir, string projectFolder, string title, DateTime? modifiedUtc = null)
    {
        var id = Guid.NewGuid().ToString();
        var bucket = Directory.CreateDirectory(Path.Combine(configDir, "projects",
            string.Concat(Path.TrimEndingDirectorySeparator(projectFolder).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')))).FullName;
        var file = Path.Combine(bucket, id + ".jsonl");
        File.WriteAllText(file,
            JsonSerializer.Serialize(new { type = "user", uuid = "u1", sessionId = id, cwd = projectFolder, entrypoint = "claude-desktop", message = new { role = "user", content = title } }) + "\n" +
            JsonSerializer.Serialize(new { type = "assistant", uuid = "a1", parentUuid = "u1", sessionId = id, message = new { role = "assistant", model = "claude-sonnet-5-6", content = new[] { new { type = "text", text = "Initial reply for " + title } }, stop_reason = "end_turn" } }) + "\n" +
            JsonSerializer.Serialize(new { type = "custom-title", sessionId = id, customTitle = title }) + "\n");
        if (modifiedUtc is { } time) File.SetLastWriteTimeUtc(file, time);
        return id;
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken token) => method == "thread/read"
            ? throw new CodexAppServerException("not found", refused: true)
            : Task.FromResult(Json("""{"data":[]}"""));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AgentModels SampleCatalog(string modelId, string displayName) =>
        AgentModels.Claude(Json($$"""[{"value":"{{modelId}}","resolvedModel":"{{modelId}}","displayName":"{{displayName}}","supportsEffort":true,"supportedEffortLevels":["low","medium","high"]}]""").EnumerateArray());

    [Fact]
    public void DiscoversAccountsAndIsolatesEveryClaudeProcessCommand()
    {
        var defaultHome = CreateAccount("");
        var workHome = CreateAccount("Work");
        var personalHome = CreateAccount("personal_2");
        Directory.CreateDirectory(Path.Combine(_profile, ".claude-bad.id"));
        Directory.CreateDirectory(Path.Combine(_profile, ".claude--invalid"));

        using var _ = ClaudeAccounts.UseForTest(_profile, defaultHome);
        Assert.Equal(["", "personal_2", "work"], ClaudeAccounts.All.Select(a => a.Id));
        var def = ClaudeAccounts.Default;
        var work = ClaudeAccounts.Find("work")!;
        var personal = ClaudeAccounts.Find("personal_2")!;

        Assert.True(def.IsDefault);
        Assert.Equal(("claude", "Claude Code", defaultHome), (def.App, def.Name, def.Home));
        Assert.False(work.IsDefault);
        Assert.Equal(("claude@work", "Claude Code (work)", workHome), (work.App, work.Name, work.Home));
        Assert.Equal("claude@personal_2", personal.App);

        // Default account preserves ambient Claude/Anthropic configuration untouched.
        var defaultStart = new ProcessStartInfo("claude");
        defaultStart.Environment["ANTHROPIC_API_KEY"] = "ambient-anthropic";
        defaultStart.Environment["CLAUDE_CONFIG_DIR"] = @"C:\ambient\.claude";
        ClaudeAccounts.Configure(defaultStart, def);
        Assert.Equal("ambient-anthropic", defaultStart.Environment["ANTHROPIC_API_KEY"]);
        Assert.Equal(@"C:\ambient\.claude", defaultStart.Environment["CLAUDE_CONFIG_DIR"]);

        // Secondary account sets CLAUDE_CONFIG_DIR to its own folder and strips all ambient Claude/Anthropic variables.
        foreach (var command in new[]
        {
            ApplyAmbientAndConfigure(() => ClaudeCli.WorkCommand("claude.exe", _project, Guid.NewGuid().ToString(), "Title", account: work), work),
            ApplyAmbientAndConfigure(() => ClaudeCli.ChatCommand("claude.exe", _project, Guid.NewGuid().ToString(), "Title", null, null, "", "", [], 0, work), work),
            ApplyAmbientAndConfigure(() => ClaudeCli.ModelsCommand("claude.exe", work), work),
            ApplyAmbientAndConfigure(() => ClaudeCli.DeliverCommand("claude.exe", work), work),
            ApplyAmbientAndConfigure(() => ClaudeObserver.Command("claude.exe", new("rules", "text", new { type = "object" }), work), work),
            ApplyAmbientAndConfigure(() => AgentTasks.ResearchCommand("claude@work", "claude.exe", _project, null, work), work)
        })
        {
            Assert.Equal(workHome, command.Environment["CLAUDE_CONFIG_DIR"]);
            Assert.False(command.Environment.ContainsKey("ANTHROPIC_API_KEY"));
            Assert.False(command.Environment.ContainsKey("ANTHROPIC_AUTH_TOKEN"));
            Assert.False(command.Environment.ContainsKey("ANTHROPIC_BASE_URL"));
            Assert.False(command.Environment.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
            Assert.False(command.Environment.ContainsKey("CLAUDECODE"));
        }

        // Missing folder fails clearly without launching or creating the folder.
        var missingPath = Path.Combine(_profile, ".claude-missing");
        var missingAccount = ClaudeAccounts.Unconfigured("missing");
        var ex = Assert.Throws<ClaudeError>(() => ClaudeCli.WorkCommand("claude.exe", _project, Guid.NewGuid().ToString(), "Title", account: missingAccount));
        Assert.Contains(".claude-missing", ex.Message);
        Assert.False(Directory.Exists(missingPath));
    }

    private static ProcessStartInfo ApplyAmbientAndConfigure(Func<ProcessStartInfo> build, ClaudeAccount account)
    {
        var info = build();
        info.Environment["ANTHROPIC_API_KEY"] = "ambient-key";
        info.Environment["ANTHROPIC_AUTH_TOKEN"] = "ambient-token";
        info.Environment["ANTHROPIC_BASE_URL"] = "https://ambient.invalid";
        info.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = "ambient-oauth";
        info.Environment["CLAUDECODE"] = "1";
        info.Environment["CLAUDE_CONFIG_DIR"] = @"C:\wrong";
        ClaudeAccounts.Configure(info, account);
        return info;
    }

    [Fact]
    public void ChatProvidersKeepClaudeAndCodexAccountsSeparateAndDoNotFallbackWhenFolderMissing()
    {
        var defaultHome = CreateAccount("");
        CreateAccount("work");
        var codexWork = Directory.CreateDirectory(Path.Combine(_profile, ".codex-work")).FullName;
        File.WriteAllText(Path.Combine(codexWork, "config.toml"), "model = \"gpt-5\"");

        using var codexScope = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        using var claudeScope = ClaudeAccounts.UseForTest(_profile, defaultHome);

        var claudeWork = ChatProviders.Find(ClaudeCodeBackend.Id, codexAccount: "work", claudeAccount: "work");
        var codexSecondary = ChatProviders.Find(CodexAppServerBackend.Id, codexAccount: "work", claudeAccount: "work");
        Assert.NotNull(claudeWork);
        Assert.NotNull(codexSecondary);
        Assert.Equal(("claude-code@work", "claude@work", ClaudeCodeBackend.Id, "work"), (claudeWork.Id, claudeWork.App, claudeWork.StorageId, claudeWork.AccountId));
        Assert.Equal((CodexAppServerBackend.Id + "@work", "codex@work", CodexAppServerBackend.Id, "work"), (codexSecondary.Id, codexSecondary.App, codexSecondary.StorageId, codexSecondary.AccountId));

        var settings = new AppSettings();
        ChatProviders.ClaudeCode.SaveChat(settings, "default-claude-chat");
        ChatProviders.ClaudeCode.SaveModel!(settings, new("claude-sonnet-5-6", "medium"));
        claudeWork.SaveChat(settings, "work-claude-chat");
        claudeWork.SaveModel!(settings, new("claude-opus-5-6", "high"));
        settings.DefaultProvider = claudeWork.StorageId;
        settings.ClaudeAccount = claudeWork.AccountId;
        settings.Normalize();

        Assert.Equal("default-claude-chat", ChatProviders.ClaudeCode.SavedChat(settings));
        Assert.Equal("work-claude-chat", claudeWork.SavedChat(settings));
        Assert.Equal(new ModelChoice("claude-sonnet-5-6", "medium"), ChatProviders.ClaudeCode.SavedModel!(settings));
        Assert.Equal(new ModelChoice("claude-opus-5-6", "high"), claudeWork.SavedModel!(settings));
        Assert.Same(claudeWork, ChatProviders.Find(settings.DefaultProvider, settings.CodexAccount, settings.ClaudeAccount));

        // If the .claude-gone folder was removed before restart, Find keeps claude@gone rather than silently falling back to default Claude.
        var goneProvider = ChatProviders.Find(ClaudeCodeBackend.Id, "", "gone");
        Assert.NotNull(goneProvider);
        Assert.Equal("claude@gone", goneProvider.App);
        Assert.Equal("gone", goneProvider.AccountId);
    }

    [Fact]
    public async Task MainChatBackendIsolatesConfigFolderRetainsChatOnRestartAndErrorsOnMissingOrSignedOut()
    {
        var defaultHome = CreateAccount("");
        var workHome = CreateAccount("work");
        using var _ = ClaudeAccounts.UseForTest(_profile, defaultHome);
        var work = ClaudeAccounts.Find("work")!;

        var mainWorkspace = Directory.CreateDirectory(Path.Combine(_root.FullName, "workspace")).FullName;
        var defaultSession = WriteChat(defaultHome, mainWorkspace, "Default main chat");
        var workSession = WriteChat(workHome, mainWorkspace, "Work main chat");

        var seenConfigDirs = new List<string>();
        var signedOut = false;

        ClaudeCodeBackend CreateWorkBackend(string restore) => new(new ClaudeSessions(workHome, agentName: work.Name), () => "claude.exe",
            (command, first, more, accept, _) =>
            {
                seenConfigDirs.Add(command.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var dir) ? dir ?? "" : "");
                var id = command.ArgumentList.SkipWhile(a => a is not ("--session-id" or "--resume")).Skip(1).First();
                accept(JsonSerializer.SerializeToElement(new { type = "system", subtype = "init", session_id = id, permissionMode = "bypassPermissions", model = "claude-opus-5-6", mcp_servers = Array.Empty<object>() }));
                if (signedOut)
                {
                    accept(JsonSerializer.SerializeToElement(new { type = "assistant", session_id = id, error = "authentication_failed", message = new { role = "assistant", content = new[] { new { type = "text", text = "Not logged in" } } } }));
                    return Task.CompletedTask;
                }
                accept(JsonSerializer.SerializeToElement(new { type = "assistant", session_id = id, message = new { id = "m1", role = "assistant", model = "claude-opus-5-6", content = new[] { new { type = "text", text = "Work answer" } } } }));
                accept(JsonSerializer.SerializeToElement(new { type = "result", subtype = "success", is_error = false, session_id = id, result = "Work answer" }));
                return Task.CompletedTask;
            }, mainWorkspace, work)
        {
            RestoreChat = restore,
            ReadModels = (_, _) => signedOut ? throw new ClaudeError(ClaudeAccounts.SignedOut(work)) : Task.FromResult(SampleCatalog("claude-opus-5-6", "Opus"))
        };

        // 1. Restart with RestoreChat reopens only work account's chat (never sees defaultHome's chat) and sends using workHome.
        var sessions = Channel.CreateUnbounded<ChatSession>();
        var replies = Channel.CreateUnbounded<(bool Ok, string Error)>();
        await using (var backend = CreateWorkBackend(workSession))
        {
            backend.SessionChanged += s => { if (s != null) sessions.Writer.TryWrite(s); };
            backend.SendFinished += (ok, _, err) => { if (!ok) replies.Writer.TryWrite((false, err)); };
            backend.ResponseFinished += (ok, err) => replies.Writer.TryWrite((ok, err));
            backend.Start();

            var opened = await sessions.Reader.ReadAsync();
            Assert.Equal("Work main chat", opened.Title);
            Assert.DoesNotContain(defaultSession, opened.History!.Select(m => m.Text));

            backend.RequestSend(new(opened.Id, "Follow up in work account", []));
            var done = await replies.Reader.ReadAsync();
            Assert.True(done.Ok, done.Error);
            Assert.Equal([workHome], seenConfigDirs);

            // 2. Signed-out error names the work account clearly without fallback.
            signedOut = true;
            backend.RequestSend(new(opened.Id, "While signed out", []));
            var authFail = await replies.Reader.ReadAsync();
            Assert.False(authFail.Ok);
            Assert.Contains(".claude-work", authFail.Error);
            Assert.Contains("not signed in", authFail.Error);
            Assert.Equal(authFail.Error, UserErrors.Explain(authFail.Error, work.Name));
        }

        // 3. PastChats reads both default and secondary Claude transcripts across account switches.
        var past = new PastChats((_, _, _, _) => Task.FromResult(Json("{}")), new ClaudeSessions(defaultHome));
        var readDefault = await past.ReadAsync("claude", defaultSession, CancellationToken.None);
        var readWork = await past.ReadAsync("claude@work", workSession, CancellationToken.None);
        Assert.Equal(PastState.Read, readDefault.State);
        Assert.Equal(PastState.Read, readWork.State);
        Assert.Contains(readWork.Messages, m => m.Message.Text.Contains("Work main chat"));

        // 4. Deleting .claude-work causes restart/reconnect to fail clearly without creating .claude-work or falling back.
        Directory.Delete(workHome, recursive: true);
        var openingErrors = Channel.CreateUnbounded<string>();
        await using (var missingBackend = CreateWorkBackend(workSession))
        {
            missingBackend.OpeningFailed += err => openingErrors.Writer.TryWrite(err);
            missingBackend.Start();
            var missingErr = await openingErrors.Reader.ReadAsync();
            Assert.Contains(".claude-work", missingErr);
            Assert.False(Directory.Exists(workHome));
        }
        Assert.Equal(PastState.Unavailable, (await past.ReadAsync("claude@work", workSession, CancellationToken.None)).State);
    }

    [Fact]
    public async Task AgentTasksKeepsChatsModelsSchedulesAndContinuationsSeparateAndNeverAutoSelectsSecondaryClaude()
    {
        await VerifyTasksSchedulesContinuationsAndManualOnlyAsync();
    }

    private async Task VerifyTasksSchedulesContinuationsAndManualOnlyAsync()
    {
        var defaultHome = CreateAccount("");
        var workHome = CreateAccount("work");
        using var codexScope = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        using var claudeScope = ClaudeAccounts.UseForTest(_profile, defaultHome);

        var defaultChat = WriteChat(defaultHome, _project, "Default project chat", DateTime.UtcNow.AddMinutes(-10));
        var workChat = WriteChat(workHome, _project, "Work project chat", DateTime.UtcNow.AddMinutes(-1));

        var launched = new ConcurrentQueue<(string App, string ConfigDir, string SessionId, string? Model)>();
        var failSignedOutForWork = false;
        TaskCompletionSource? interruption = null;
        var failQuotaForWork = false;

        ClaudeTasks MakeTasks(ClaudeAccount account, string modelId) => new(
            new ClaudeSessions(account.Home, agentName: account.Name),
            () => "claude.exe",
            (info, _, id, sent, update, cancel) =>
            {
                var cfg = info.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var dir) ? dir ?? "" : "";
                var model = info.ArgumentList.SkipWhile(a => a != "--model").Skip(1).FirstOrDefault();
                launched.Enqueue((account.App, cfg, id, model));
                if (!account.IsDefault && failSignedOutForWork) throw new ClaudeError(ClaudeCli.SignedOut);
                var pending = interruption;
                sent();
                if (!account.IsDefault && pending != null) return pending.Task.WaitAsync(cancel);
                if (!account.IsDefault && failQuotaForWork) throw new ClaudeError("Claude Code usage limit. Resets in 1h.");
                update($"OK from {account.App}");
                return Task.CompletedTask;
            },
            account: account)
        {
            ReadModels = (_, _) => !account.IsDefault && failSignedOutForWork
                ? throw new ClaudeError(ClaudeAccounts.SignedOut(account))
                : Task.FromResult(SampleCatalog(modelId, modelId))
        };

        var clock = new TestClock(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        var defAccount = ClaudeAccounts.Default;
        var workAccount = ClaudeAccounts.Find("work")!;

        await using (var tasks = new AgentTasks((_, _) => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, clock,
            MakeTasks(defAccount, "claude-sonnet-5-6"), MakeTasks(workAccount, "claude-opus-5-6")))
        {
            // Separate per-account model lists.
            Assert.Equal("claude-sonnet-5-6", Assert.Single((await tasks.ModelsAsync("claude", false, CancellationToken.None)).Models).Id);
            Assert.Equal("claude-opus-5-6", Assert.Single((await tasks.ModelsAsync("claude@work", false, CancellationToken.None)).Models).Id);

            // find_chats lists both accounts separately and supports filtering.
            var all = await Call(tasks, AgentTools.Find, new { });
            Assert.False(all.Error, all.Text);
            Assert.Contains($"\"id\":\"{defaultChat}\",\"app\":\"claude\"", all.Text);
            Assert.Contains($"\"id\":\"{workChat}\",\"app\":\"claude@work\"", all.Text);

            var onlyWork = await Call(tasks, AgentTools.Find, new { app = "claude@work" });
            Assert.False(onlyWork.Error, onlyWork.Text);
            Assert.DoesNotContain(defaultChat, onlyWork.Text);
            Assert.Contains(workChat, onlyWork.Text);

            // Missing account fails clearly without fallback.
            var missing = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude@missing", message = "Hi", when = "now", summary = "Missing", dispatch = "immediate" });
            Assert.True(missing.Error);
            Assert.Contains(".claude-missing", missing.Text);
            Assert.Empty(launched);

            // Manual-only check 1 (PreferQuota = true): even when codex and default claude are at 0% and claude@work has 100%, auto-selection NEVER picks claude@work.
            var now = clock.GetUtcNow().UtcDateTime;
            tasks.UsageLimits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
            {
                ["codex"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 0, now.AddHours(2))]),
                ["claude"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 0, now.AddHours(2))]),
                ["claude@work"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 100, now.AddHours(2))])
            }) { Now = () => clock.GetUtcNow().UtcDateTime };
            var autoBlocked = await Call(tasks, AgentTools.Send, new { project = _project, message = "Auto task", when = "now", summary = "Auto", dispatch = "confirm" });
            Assert.True(autoBlocked.Error);
            Assert.DoesNotContain("claude@work", autoBlocked.Text);

            // Manual-only check 2 (PreferQuota = false): even though workChat is the project's newest chat, omitting app picks default claude, NEVER claude@work.
            tasks.PreferQuota = false;
            var autoRecent = await Call(tasks, AgentTools.Send, new { project = _project, message = "Recent auto", when = "now", summary = "RecentAuto", dispatch = "confirm" });
            Assert.False(autoRecent.Error, autoRecent.Text);
            Assert.Equal("claude", tasks.Snapshot().Single(t => t.Summary == "RecentAuto").App);

            // Explicit selection in project task uses workHome and work model.
            tasks.Choose("claude", new("claude-sonnet-5-6", "low"));
            tasks.Choose("claude@work", new("claude-opus-5-6", "high"));
            var explicitWork = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude@work", work = "read", message = "Explicit work task", when = "now", summary = "ExplicitWork", dispatch = "immediate" });
            Assert.False(explicitWork.Error, explicitWork.Text);
            Assert.Contains(launched, l => l.App == "claude@work" && l.ConfigDir == workHome && l.Model == "claude-opus-5-6");
            Assert.DoesNotContain(launched, l => l.App == "claude");

            // Follow-up to workChat without passing app retains claude@work.
            launched.Clear();
            var followUp = await Call(tasks, AgentTools.Send, new { chat = workChat, work = "read", message = "Follow up on work chat", when = "now", summary = "FollowUpWork", dispatch = "immediate" });
            Assert.False(followUp.Error, followUp.Text);
            var followRun = Assert.Single(launched);
            Assert.Equal(("claude@work", workHome, workChat), (followRun.App, followRun.ConfigDir, followRun.SessionId));

            // Signed-out secondary account task fails clearly without fallback.
            launched.Clear();
            failSignedOutForWork = true;
            tasks.Choose("claude@work", new());
            var signedOutSend = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude@work", work = "read", message = "Needs sign-in", when = "now", summary = "SignedOutTask", dispatch = "immediate" });
            Assert.True(signedOutSend.Error);
            Assert.Contains(".claude-work", signedOutSend.Text);
            Assert.Contains("not signed in", signedOutSend.Text);
            Assert.Equal("claude@work", Assert.Single(launched).App);
            failSignedOutForWork = false;

            // Continuing an interrupted task on claude@work in a new project chat (omitting app) retains claude@work.
            launched.Clear();
            // A delivery receipt can return to the caller before the relay reports the interruption.
            interruption = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var receipt = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude@work", work = "read", message = "Interrupted work", when = "now", summary = "InterruptedWork", dispatch = "immediate" });
            Assert.False(receipt.Error, receipt.Text);
            Assert.Equal(AgentTaskStage.Working, tasks.Snapshot().Single(t => t.Summary == "InterruptedWork").Stage);
            interruption.SetException(new ClaudeError(ClaudeCli.Failed));
            await UntilAsync(() => tasks.Snapshot().Single(t => t.Summary == "InterruptedWork").Stage != AgentTaskStage.Working);
            var interrupted = tasks.Snapshot().Single(t => t.Summary == "InterruptedWork");
            Assert.Equal(("claude@work", AgentTaskStage.Failed), (interrupted.App, interrupted.Stage));

            interruption = null;
            launched.Clear();
            var continued = await Call(tasks, AgentTools.Send, new { project = _project, continues = interrupted.Id, work = "read", message = "Continue interrupted work", when = "now", summary = "ContinuedWork", dispatch = "immediate" });
            Assert.False(continued.Error, continued.Text);
            Assert.Equal("claude@work", Assert.Single(launched).App);

            // Quota-reset auto-resume retains claude@work and uses claude@work's reset window.
            launched.Clear();
            failQuotaForWork = true;
            // Later than the message's 1h estimate, so the work account's meter decides the reset.
            var resetTime = clock.GetUtcNow().UtcDateTime.AddMinutes(61);
            tasks.UsageLimits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
            {
                ["claude"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 90, resetTime.AddHours(3))]),
                ["claude@work"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 0, resetTime)])
            }) { Now = () => clock.GetUtcNow().UtcDateTime };
            await Call(tasks, AgentTools.Send, new { chat = workChat, work = "read", message = "Hit work quota", when = "now", summary = "QuotaWork", dispatch = "immediate" });
            await UntilAsync(() => tasks.Snapshot().Single(t => t.Summary == "QuotaWork").Stage != AgentTaskStage.Working);
            var waitingTask = tasks.Snapshot().Single(t => t.Summary == "QuotaWork");
            Assert.Equal(("claude@work", AgentTaskStage.WaitsForReset), (waitingTask.App, waitingTask.Stage));
            Assert.Equal(resetTime.AddMinutes(2), waitingTask.ResumeAt);

            // Schedules: explicit claude@work is saved and retained; missing account is rejected immediately.
            var badSchedule = await Call(tasks, ScheduleTools.Save, new
            {
                name = "Bad schedule", instructions = "Check", type = "daily", time = "10:00", grace_minutes = 60, late_policy = "skip", project = _project, app = "claude@missing"
            });
            Assert.True(badSchedule.Error);
            Assert.Contains(".claude-missing", badSchedule.Text);

            var workSchedule = await Call(tasks, ScheduleTools.Save, new
            {
                name = "Work review", instructions = "Review PRs", type = "daily", time = "10:00", grace_minutes = 60, late_policy = "run", project = _project, app = "claude@work"
            });
            Assert.False(workSchedule.Error, workSchedule.Text);
            Assert.Contains("Claude Code (work)", workSchedule.Text);
        }

        // Restart AgentTasks from saved state: waiting quota-resume task and saved schedule both retain claude@work!
        failQuotaForWork = false;
        launched.Clear();
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(5));
        await using (var restarted = new AgentTasks((_, _) => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, clock,
            MakeTasks(defAccount, "claude-sonnet-5-6"), MakeTasks(workAccount, "claude-opus-5-6")))
        {
            restarted.Start();
            clock.Advance(TimeSpan.FromSeconds(20));
            restarted.CheckSchedules(userIsActive: true, chatIsFree: true);
            await UntilAsync(() => launched.Count >= 2);
            Assert.Equal(2, launched.Count);
            Assert.Single(launched, l => l.SessionId == workChat);
            Assert.All(launched, l =>
            {
                Assert.Equal("claude@work", l.App);
                Assert.Equal(workHome, l.ConfigDir);
            });
            Assert.Equal("claude@work", Assert.Single(restarted.Schedules.All).App);
        }
    }

    [Fact]
    public async Task UsageLimitsKeepsClaudeAccountsSeparateAndReportsMissingFolderClearly()
    {
        var defaultHome = CreateAccount("");
        var workHome = CreateAccount("work");
        using var _ = ClaudeAccounts.UseForTest(_profile, defaultHome);

        var limits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["claude"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 80, DateTime.UtcNow.AddHours(2))]),
            ["claude@work"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 15, DateTime.UtcNow.AddHours(1))])
        });

        Assert.Equal(80d, Assert.Single((await limits.ReadAsync("claude")).Limits).Left);
        Assert.Equal(15d, Assert.Single((await limits.ReadAsync("claude@work")).Limits).Left);

        var missing = await limits.ReadAsync("claude@missing");
        Assert.Empty(missing.Limits);
        Assert.Contains(".claude-missing", missing.Problem);
        Assert.False(Directory.Exists(Path.Combine(_profile, ".claude-missing")));

        // Removing .claude-work makes real UsageLimits report the missing folder without spawning claude or recreating .claude-work.
        Directory.Delete(workHome, recursive: true);
        await using var realLimits = new UsageLimits((_, _) => Task.FromResult(Json("{}")));
        var deleted = await realLimits.ReadAsync("claude@work", again: true);
        Assert.Empty(deleted.Limits);
        Assert.Contains(".claude-work", deleted.Problem);
        Assert.False(Directory.Exists(workHome));
    }

    private static async Task UntilAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? description = null)
    {
        for (var timer = Stopwatch.StartNew(); !condition(); await Task.Delay(15))
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8), $"Timed out waiting for {description}");
    }

    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args) =>
        tasks.CallAsync(tool, JsonSerializer.SerializeToElement(args), maySend: true, CancellationToken.None);

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
}
