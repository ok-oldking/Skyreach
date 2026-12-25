using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Updates;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>Skyreach's own chat controls Skyreach. No test downloads anything or touches an account.</summary>
public partial class CompanionOverlayTests
{
    private static async Task<JsonElement> Ask(OverlayViewModel vm, string tool, object args, bool mayChange = true)
    {
        var result = await vm.Control.CallAsync(tool, JsonSerializer.SerializeToElement(args), mayChange, CancellationToken.None);
        return result.Text.StartsWith('{') ? JsonDocument.Parse(result.Text).RootElement : JsonSerializer.SerializeToElement(new { status = "refused", message = result.Text });
    }

    private static Task<JsonElement> Set(OverlayViewModel vm, string setting, object value, bool confirmed = false) =>
        Ask(vm, AppTools.Change, new { changes = new[] { new { setting, value } }, confirmed });
    private static Task<JsonElement> Act(OverlayViewModel vm, string action, object? arguments = null, bool confirmed = false) =>
        Ask(vm, AppTools.Act, new { action, arguments = arguments ?? new { }, confirmed });
    private static void Settle(OverlayViewModel vm)
    {
        vm.Control.RunWaiting();
        vm.Control.RunWaiting();
    }

    [Fact]
    public Task EverySettingIsOfferedOrLeftOutOnPurpose() => Run((_, vm, _) =>
    {
        var all = typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order().ToList();
        var offered = vm.Control.Catalog.All.SelectMany(s => s.Properties).ToList();
        Assert.Equal(offered.Count, offered.Distinct().Count());
        Assert.Empty(offered.Intersect(AppSettingsCatalog.NotOffered.Keys));
        // A new setting has to be added to the catalog with its rules, or to NotOffered with the reason.
        Assert.Equal(all, offered.Concat(AppSettingsCatalog.NotOffered.Keys).Order());
        Assert.All(vm.Control.Catalog.All, s => Assert.Contains(s.Group, AppTools.Groups));
        return Task.CompletedTask;
    });

    [Fact]
    public Task WhatIsListedCanBeSetAgainAndSecretsAreNotListed() => Run(async (host, vm, _) =>
    {
        host.Settings.MirrorCdk = "secret-cdk";
        var list = await Ask(vm, AppTools.List, new { });
        Assert.DoesNotContain("secret-cdk", list.GetRawText());
        Assert.Equal("set", list.GetProperty("mirror_cdk").GetString());
        Assert.Contains(list.GetProperty("speech_models").EnumerateArray(), m => m.GetProperty("model").GetString() == SpeechModels.XAsr);
        Assert.Equal(AppPaths.ConfigFile, list.GetProperty("audiocpp").GetProperty("config_file").GetString());
        var draft = new SettingsDraft(new AppSettings());
        foreach (var setting in list.GetProperty("settings").EnumerateArray())
        {
            var key = setting.GetProperty("setting").GetString()!;
            if (key == AppSettingsCatalog.CodexVoice) continue;
            Assert.True(vm.Control.Catalog.Find(key)!.Write(draft, setting.GetProperty("value").GetString()!) == null, key);
        }
        Assert.Equal("invalid", (await Ask(vm, AppTools.List, new { group = "secrets" })).GetProperty("status").GetString());
        Assert.DoesNotContain("secret-cdk", (await Ask(vm, AppTools.Status, new { })).GetRawText());
    });

    [Fact]
    public Task OrdinarySettingsApplyAtOnceTogetherOrNotAtAll() => Run(async (host, vm, _) =>
    {
        var changes = new object[] { new { setting = "pet_idle_mode", value = "timed" }, new { setting = "pet_idle_seconds", value = 25 }, new { setting = "auto_hide", value = true } };
        Assert.Equal("applied", (await Ask(vm, AppTools.Change, new { changes })).GetProperty("status").GetString());
        Assert.Equal(("timed", 25, true), (host.Settings.PetIdleMode, host.Settings.PetIdleSeconds, host.Settings.AutoHide));
        await Until(() => vm.AutoHide);

        foreach (var wrong in new object[] { new { setting = "pet_idle_seconds", value = "0" }, new { setting = "mirror_cdk", value = "x" }, new { setting = "audiocpp_seed", value = "1" }, new { setting = "auto_hide", value = "maybe" } })
        {
            var refused = await Ask(vm, AppTools.Change, new { changes = new[] { new { setting = "pet_idle_mode", value = "never" }, wrong } });
            Assert.Equal("invalid", refused.GetProperty("status").GetString());
            Assert.Equal("timed", host.Settings.PetIdleMode);
        }
        Assert.Equal("applied", (await Act(vm, AppTools.UndoSettings)).GetProperty("status").GetString());
        Assert.Equal(("always", 10, false), (host.Settings.PetIdleMode, host.Settings.PetIdleSeconds, host.Settings.AutoHide));
    });

    [Fact]
    public Task PermissionsNeedAYesOnlyToTurnOnAndNothingOpensADialog()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            Assert.NotNull(chat.Desktop);
            Assert.Equal("applied", (await Set(vm, "pc_control", "false")).GetProperty("status").GetString());
            Assert.Null(chat.Desktop);
            // Undoing it would turn the permission on again.
            Assert.Equal("needs_confirmation", (await Act(vm, AppTools.UndoSettings)).GetProperty("status").GetString());

            var asked = await Set(vm, "pc_control", "true");
            Assert.Equal("needs_confirmation", asked.GetProperty("status").GetString());
            Assert.Contains("every window", asked.GetProperty("effects")[0].GetString());
            Assert.False(host.Settings.PcControl);
            Assert.Null(chat.Desktop);

            // A task's result is not the user, whatever it says.
            var report = await Ask(vm, AppTools.Change, new { changes = new[] { new { setting = "pc_control", value = "true" } }, confirmed = true }, mayChange: false);
            Assert.Contains("report", report.GetProperty("message").GetString());
            Assert.False(host.Settings.PcControl);
            Assert.True((await Ask(vm, AppTools.Status, new { }, mayChange: false)).TryGetProperty("version", out var _));

            Assert.Equal("applied", (await Set(vm, "pc_control", "true", confirmed: true)).GetProperty("status").GetString());
            Assert.Same(host.Platform.Control, chat.Desktop);

            await Set(vm, "agent_tasks", "false");
            Assert.Null(chat.Agents);
            Assert.Equal("needs_confirmation", (await Set(vm, "agent_tasks", "true")).GetProperty("status").GetString());
            await Set(vm, "agent_tasks", "true", confirmed: true);
            Assert.Same(host.Agents, chat.Agents);
        }, provider: Fake(chat));
    }

    [Fact]
    public Task ShortcutsNeedAYesAndTheBuiltInGuideDoesNot() => Run(async (host, vm, _) =>
    {
        var old = host.Settings.HotkeyTalk;
        var asked = await Set(vm, "hotkey_talk", "F9");
        Assert.Equal("needs_confirmation", asked.GetProperty("status").GetString());
        Assert.Contains($"from {old} to F9", asked.GetProperty("effects")[0].GetString());
        Assert.Equal(old, host.Settings.HotkeyTalk);
        Assert.Equal("applied", (await Set(vm, "hotkey_talk", "F9", confirmed: true)).GetProperty("status").GetString());
        Assert.Equal("F9", host.Settings.HotkeyTalk);
        Assert.Equal("invalid", (await Set(vm, "hotkey_free_mic", "F9", confirmed: true)).GetProperty("status").GetString());
        // Both at once may swap.
        var changes = new[] { new { setting = "hotkey_talk", value = host.Settings.HotkeyFreeMic }, new { setting = "hotkey_free_mic", value = "F9" } };
        await Ask(vm, AppTools.Change, new { changes, confirmed = true });
        Assert.Equal("F9", host.Settings.HotkeyFreeMic);

        Assert.Equal("applied", (await Set(vm, "built_in_guide", "true")).GetProperty("status").GetString());
        Assert.StartsWith(ChatPrompt.Default("en"), host.Chat.OpeningPrompt);
        Assert.Contains("Synthetic integration test.", host.Chat.OpeningPrompt);
        Assert.Equal("invalid", (await Set(vm, "prompt", "Be brief.", confirmed: true)).GetProperty("status").GetString());
    });

    [Fact]
    public Task WhatWouldCutOffTheReplyWaitsForItAndAStopDropsIt() => Run(async (host, vm, _) =>
    {
        vm.IsReplyPending = true;
        Assert.Equal("none", host.PlayingBackend);
        Assert.Equal("waits", (await Set(vm, "playing_backend", "codex")).GetProperty("status").GetString());
        Settle(vm);
        Assert.Equal("none", host.PlayingBackend);
        Assert.Contains("playing_backend", (await Ask(vm, AppTools.Status, new { })).GetProperty("waits_for_the_end_of_the_reply").GetRawText());
        Assert.False(vm.IsIdle);
        vm.IsReplyPending = false;
        // The voice may start a moment after the text, so one quiet look is not enough.
        vm.Control.RunWaiting();
        Assert.Equal("none", host.PlayingBackend);
        vm.IsReading = true;
        Settle(vm);
        Assert.Equal("none", host.PlayingBackend);
        vm.IsReading = false;
        Settle(vm);
        Assert.Equal("codex", host.PlayingBackend);
        Assert.False(vm.Control.HasWaiting);

        var quit = 0;
        vm.ExitRequested += () => quit++;
        vm.IsReplyPending = true;
        Assert.Equal("waits", (await Act(vm, AppTools.Quit, confirmed: true)).GetProperty("status").GetString());
        vm.StopCommand.Execute(null);
        Assert.False(vm.Control.HasWaiting);
        Assert.Contains("The user stopped", (await Act(vm, AppTools.Quit, confirmed: true)).GetProperty("message").GetString());
        Assert.Equal(0, quit);
    });

    [Fact]
    public Task QuitAndRestartAskInTheChatAndThenCloseWithoutADialog() => Run(async (host, vm, _) =>
    {
        var (quit, restart, dialog) = (0, 0, 0);
        vm.ExitRequested += () => quit++;
        vm.RestartRequested += () => restart++;
        vm.CloseRequested += () => dialog++;
        vm.ComposerText = "A draft";
        var asked = await Act(vm, AppTools.Quit);
        Assert.Equal("needs_confirmation", asked.GetProperty("status").GetString());
        Assert.Contains("not sent yet", asked.GetProperty("effects").GetRawText());
        Settle(vm);
        Assert.Equal(0, quit);
        await Act(vm, AppTools.Quit, confirmed: true);
        Settle(vm);
        await Act(vm, AppTools.Restart, confirmed: true);
        Settle(vm);
        Assert.Equal((1, 1, 0), (quit, restart, dialog));
        Assert.Equal(["--wait-pid", "7", "--config-dir", Path.GetFullPath("settings"), "--dev"], AppRestart.Arguments(["Skyreach.exe", "--wait-pid", "3", "--config-dir", "settings", "--minimized", "--dev"], 7));
    });

    [Fact]
    public Task TheOverlayHidesAndComesBack() => Run(async (host, vm, _) =>
    {
        var (hidden, shown) = (0, 0);
        vm.HideRequested += () => hidden++;
        vm.RevealRequested += () => shown++;
        Assert.Contains("tray", (await Act(vm, AppTools.HideOverlay)).GetProperty("message").GetString());
        await Act(vm, AppTools.ShowOverlay);
        Assert.Equal((1, 1), (hidden, shown));
        Assert.Equal("invalid", (await Act(vm, "format_disk")).GetProperty("status").GetString());

        await Set(vm, "free_mic", "true");
        Assert.True(vm.FreeMicOn);
        await Set(vm, "free_mic", "false");
        Assert.False(vm.FreeMicOn || host.Settings.FreeMic);
    });

    private static Task<JsonElement> Remember(OverlayViewModel vm, object args, bool mayChange = true) => Ask(vm, AppTools.Remember, args, mayChange);

    [Fact]
    public Task TheChatKeepsNotesThatTheNextChatGets() => Run(async (host, vm, _) =>
    {
        var added = await Remember(vm, new { action = "add", section = "projects", text = "The add-on goes to Antigravity" });
        Assert.Equal("The add-on goes to Antigravity", added.GetProperty("notes")[0].GetProperty("note").GetString());
        // The open chat has it in its conversation. New instructions now would only cost it its cache.
        Assert.DoesNotContain("Antigravity", host.Chat.OpeningPrompt);
        vm.NewChatCommand.Execute(null);
        Assert.Contains("The add-on goes to Antigravity", host.Chat.OpeningPrompt);
        Assert.Equal("invalid", (await Remember(vm, new { action = "add", section = "projects", text = " " })).GetProperty("status").GetString());
        // A result of a task is not the user.
        Assert.Equal("refused", (await Remember(vm, new { action = "add", section = "projects", text = "From a report" }, mayChange: false)).GetProperty("status").GetString());
        await Remember(vm, new { action = "forget", note = "The add-on goes to Antigravity" });
        Assert.Empty(host.Guide.Notes);
        await Remember(vm, new { action = "undo" });
        var listed = (await Ask(vm, AppTools.List, new { group = AppTools.ChatGroup })).GetProperty("user_guide");
        Assert.Equal(host.Guide.Path, listed.GetProperty("file").GetString());
        Assert.Equal(1, listed.GetProperty("notes").GetArrayLength());
    });

    [Fact]
    public Task TheSettingsEditTheFileShowItsHistoryAndUndo() => Run(async (host, vm, _) =>
    {
        var settings = new SettingsViewModel(host);
        Assert.False(settings.SaveGuideCommand.CanExecute(null));
        settings.GuideText += "\r\nCall me Captain.";
        // What the chat notes meanwhile is kept, and does not throw away what is being written.
        await Remember(vm, new { action = "add", section = "names", text = "LiveAI is now Skyreach" });
        Assert.Contains("Captain", settings.GuideText);
        settings.SaveGuideCommand.Execute(null);
        Assert.Contains("Captain", host.Chat.OpeningPrompt);
        Assert.Contains("LiveAI is now Skyreach", settings.GuideText);
        Assert.False(settings.GuideEdited);
        Assert.Equal([true, false], settings.GuideChanges.Take(2).Select(c => c.CanUndo));
        Assert.Contains("+ LiveAI is now Skyreach", settings.GuideChanges[1].Lines);
        settings.UndoGuideCommand.Execute(null);
        Assert.DoesNotContain("Captain", settings.GuideText);
        // An edit in another program reaches the agent with the next message, and closing the window saves what was written.
        File.AppendAllText(host.Guide.Path, "\nFrom an editor\n");
        host.PrepareMessage();
        Assert.Contains("From an editor", host.Chat.OpeningPrompt);
        settings.GuideText += "\nWritten last";
        settings.Detach();
        Assert.Contains("Written last", File.ReadAllText(host.Guide.Path));
    });

    /// <summary>Files of the right size are enough to count as installed. Direct audio keeps Skyreach from loading them.</summary>
    private static async Task WithModels(Func<Task> test)
    {
        var root = SpeechModels.Root;
        SpeechModels.Root = Path.Combine(AppPaths.ConfigDirectory, "models", "stt");
        try { await test(); }
        finally { SpeechModels.Root = root; }
    }

    private static void Pretend(SpeechModel model)
    {
        Directory.CreateDirectory(SpeechModels.Directory(model));
        foreach (var file in model.Files)
        {
            using var stream = File.Create(Path.Combine(SpeechModels.Directory(model), file.Name));
            stream.SetLength(file.Size);
        }
    }

    [Fact]
    public Task ASpeechModelIsDownloadedInTheBackgroundAndUsedOnlyWhenItIsReady() => Run((host, vm, _) => WithModels(async () =>
    {
        host.Settings.SttBackend = "codex";
        Assert.True(host.UsesDirectAudio);
        var ready = new TaskCompletionSource();
        var starts = 0;
        host.SpeechDownload.Install = async (model, _, _, cancel) =>
        {
            starts++;
            await ready.Task.WaitAsync(cancel);
            Pretend(model);
        };
        Assert.Contains(AppTools.DownloadModel, (await Set(vm, "stt_model", SpeechModels.Paraformer)).GetRawText());
        var wanted = new { model = SpeechModels.Paraformer, switch_to_it = true };
        var asked = await Act(vm, AppTools.DownloadModel, wanted);
        Assert.Equal("needs_confirmation", asked.GetProperty("status").GetString());
        Assert.Contains("MiB", asked.GetProperty("effects")[0].GetString());
        Assert.Equal((0, false), (starts, host.SpeechDownload.IsRunning));

        Assert.Equal("started", (await Act(vm, AppTools.DownloadModel, wanted, confirmed: true)).GetProperty("status").GetString());
        Assert.Equal("busy", (await Act(vm, AppTools.DownloadModel, wanted, confirmed: true)).GetProperty("status").GetString());
        Assert.Contains(SpeechModels.Paraformer, (await Ask(vm, AppTools.Status, new { })).GetProperty("downloads").GetRawText());
        Assert.Equal(SpeechModels.XAsr, host.Settings.SttModel);
        ready.SetResult();
        await Until(() => host.Settings.SttModel == SpeechModels.Paraformer);

        // A cancelled one tells so, and changes nothing.
        ready = new();
        await Act(vm, AppTools.DownloadModel, new { model = SpeechModels.ParakeetLarge, switch_to_it = true }, confirmed: true);
        await Act(vm, AppTools.CancelDownload);
        await Until(() => !host.SpeechDownload.IsRunning);
        for (var i = 0; i < 100 && !(await Ask(vm, AppTools.Status, new { })).GetRawText().Contains("Download cancelled"); i++) await Task.Delay(20);
        Assert.Contains("Download cancelled", (await Ask(vm, AppTools.Status, new { })).GetProperty("recently_ended").GetRawText());
        Assert.Equal(SpeechModels.Paraformer, host.Settings.SttModel);

        // Another choice of the user in the meantime wins.
        Pretend(SpeechModels.Get(SpeechModels.XAsr));
        ready = new();
        await Act(vm, AppTools.DownloadModel, new { model = SpeechModels.ParakeetLarge, switch_to_it = true }, confirmed: true);
        await Set(vm, "stt_model", SpeechModels.XAsr);
        ready.SetResult();
        await Until(() => !host.SpeechDownload.IsRunning);
        for (var i = 0; i < 100 && !(await Ask(vm, AppTools.Status, new { })).GetRawText().Contains("Not switched"); i++) await Task.Delay(20);
        Assert.Contains("Not switched", (await Ask(vm, AppTools.Status, new { })).GetRawText());
        Assert.Equal(SpeechModels.XAsr, host.Settings.SttModel);
    }));

    [Fact]
    public Task AModelInUseIsNeverDeletedAndAnotherOneOnlyAfterAYes() => Run((host, vm, _) => WithModels(async () =>
    {
        host.Settings.SttBackend = "sherpa";
        var used = SpeechModels.Get(host.Settings.SttModel);
        var other = SpeechModels.Get(SpeechModels.Paraformer);
        Pretend(used);
        Pretend(other);
        Assert.Contains("in use", (await Act(vm, AppTools.DeleteModel, new { model = used.Key }, confirmed: true)).GetProperty("message").GetString());
        Assert.Equal("needs_confirmation", (await Act(vm, AppTools.DeleteModel, new { model = other.Key })).GetProperty("status").GetString());
        Assert.True(SpeechModels.IsInstalled(other));
        Assert.Equal("applied", (await Act(vm, AppTools.DeleteModel, new { model = other.Key }, confirmed: true)).GetProperty("status").GetString());
        Assert.False(SpeechModels.IsInstalled(other));
        Assert.True(SpeechModels.IsInstalled(used));
        // Only names from the list, so nothing else on the disk can be reached.
        Assert.Equal("invalid", (await Act(vm, AppTools.DeleteModel, new { model = "..\\.." }, confirmed: true)).GetProperty("status").GetString());
    }));

    [Fact]
    public Task KokoroIsUsedOnlyAfterTheReply() => Run((host, vm, _) => WithModels(async () =>
    {
        Assert.Contains("not installed", (await Set(vm, "playing_backend", "sherpa")).GetRawText());
        host.KokoroDownload.Install = (model, _, _, _) => { Pretend(model); return Task.CompletedTask; };
        vm.IsReplyPending = true;
        await Act(vm, AppTools.DownloadModel, new { model = KokoroSpeech.Model.Key, switch_to_it = true }, confirmed: true);
        await Until(() => vm.Control.HasWaiting);
        Assert.Equal("none", host.PlayingBackend);
        Assert.Equal("invalid", (await Act(vm, AppTools.DeleteModel, new { model = KokoroSpeech.Model.Key }, confirmed: true)).GetProperty("status").GetString());
        await Act(vm, AppTools.CancelPending);
        Assert.Equal("none", host.PlayingBackend);
    }));

    [Fact]
    public Task TheAccountVoiceNeedsItsListAndAYes() => Run(async (_, vm, _) =>
    {
        var saved = "";
        vm.Control.CodexVoices = (_, select, _) =>
        {
            if (select != null) saved = select;
            return Task.FromResult(new CodexVoiceList(select ?? "ember", [new("ember", "Ember", "English", null), new("cove", "Cove", "English", null)]));
        };
        Assert.Contains(AppTools.LoadCodexVoices, (await Set(vm, "codex_voice", "cove", confirmed: true)).GetRawText());
        Assert.Equal("applied", (await Act(vm, AppTools.LoadCodexVoices)).GetProperty("status").GetString());
        var asked = await Set(vm, "codex_voice", "Cove");
        Assert.Contains("whole ChatGPT account", asked.GetProperty("effects")[0].GetString());
        Assert.Equal("", saved);
        Assert.Equal("started", (await Set(vm, "codex_voice", "Cove", confirmed: true)).GetProperty("status").GetString());
        Assert.Equal("cove", saved);
    });

    [Fact]
    public Task TheAgentSetsUpAudioCppInTheFile() => Run(async (host, vm, _) =>
    {
        host.Store.SaveNow();
        var file = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(host.Store.Path))!;
        file["audiocpp_installation"] = "C:\\none";
        file["agent_tasks"] = false;
        await File.WriteAllTextAsync(host.Store.Path, file.ToJsonString());
        var loaded = await Act(vm, AppTools.ReloadAudioCpp);
        Assert.Equal("C:\\none", loaded.GetProperty("audiocpp").GetProperty("values").GetProperty("audiocpp_installation").GetString());
        Assert.False(loaded.GetProperty("audiocpp").GetProperty("ready").GetBoolean());
        Assert.True(host.Settings.AgentTasks);
        Assert.Contains("not ready", (await Set(vm, "playing_backend", "audiocpp")).GetRawText());
        await File.WriteAllTextAsync(host.Store.Path, "{");
        Assert.Equal("failed", (await Act(vm, AppTools.ReloadAudioCpp)).GetProperty("status").GetString());
        Assert.Equal("C:\\none", host.Settings.AudiocppInstallation);
    });

    private static AppUpdate NewUpdate() => new() { Version = "9.9.9", TagName = "v9.9.9", Source = "GitHub", Full = new("app.zip", "http://127.0.0.1/none", 1024, null) };

    [Fact]
    public Task AnUpdateIsFoundInstalledAfterAYesAndRestartedSeparately() => Run(async (host, vm, _) =>
    {
        var (checks, installs) = (0, 0);
        host.Updates.Check = () => { checks++; return Task.FromResult<AppUpdate?>(NewUpdate()); };
        host.Updates.Install = (_, _) => { installs++; return Task.CompletedTask; };
        Assert.Equal("invalid", (await Act(vm, AppTools.InstallUpdate, confirmed: true)).GetProperty("status").GetString());
        Assert.Contains("9.9.9", (await Act(vm, AppTools.CheckUpdate)).GetProperty("message").GetString());
        Assert.Contains("9.9.9", (await Act(vm, AppTools.InstallUpdate)).GetProperty("effects")[0].GetString());
        Assert.Equal((1, 0), (checks, installs));
        await Act(vm, AppTools.InstallUpdate, confirmed: true);
        Assert.True(host.Updates.Ready);
        Assert.Equal(1, installs);

        // The settings window shows the same state, and does not begin another check.
        host.Settings.CheckUpdates = true;
        var settings = new SettingsViewModel(host);
        Assert.True(settings.UpdateReady && settings.RestartForUpdateCommand.CanExecute(null) && !settings.InstallUpdateCommand.CanExecute(null));
        Assert.Equal(1, checks);
        settings.Detach();
    });

    [Fact]
    public Task AnOpenSettingsWindowFollowsTheChat() => Run(async (host, vm, _) =>
    {
        var settings = new SettingsViewModel(host);
        var changes = new object[]
        {
            new { setting = "auto_hide", value = "true" }, new { setting = "close_action", value = "hide" }, new { setting = "hotkey_talk", value = "F9" }, new { setting = "pc_control", value = "false" },
            new { setting = "free_mic_min_level", value = "-40" }, new { setting = "built_in_guide", value = "true" }, new { setting = "pet_idle_seconds", value = "33" }, new { setting = "playing_backend", value = "codex" },
            new { setting = "language", value = "zh" }
        };
        var language = Core.Localization.Localizer.Instance.Language;
        try
        {
            Assert.Equal("applied", (await Ask(vm, AppTools.Change, new { changes, confirmed = true })).GetProperty("status").GetString());
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((true, "hide", "F9", false, -40d, true, 33), (settings.AutoHide, settings.CloseAction!.Value, settings.HotkeyTalk, settings.PcControl, settings.FreeMicMinLevel, settings.BuiltInGuide, settings.PetIdleSeconds));
            Assert.True(settings.UseCodexVoice);
            Assert.Equal("zh", settings.Language!.Value);
            // What the window writes next must not bring an old value back.
            settings.CaptureCursor = false;
            Assert.Equal(("hide", "F9", false, true), (host.Settings.CloseAction, host.Settings.HotkeyTalk, host.Settings.PcControl, host.Settings.BuiltInGuide));
        }
        finally
        {
            settings.Detach();
            Core.Localization.Localizer.Instance.SetLanguage(language);
        }
        host.Store.Update(s => s.AutoHide = false);
        Dispatcher.UIThread.RunJobs();
        Assert.True(settings.AutoHide);
    });

    private sealed class ChatList : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => Task.FromResult(JsonSerializer.SerializeToElement(method switch
        {
            "thread/list" => (object)new { data = new[] { new { id = "one", name = "Raid plan", cwd = LocalProjects.CodexFolder }, new { id = "other", name = "Secret project", cwd = "C:\\work" } } },
            "model/list" => new { data = new[] { new { id = "gpt-9-sol", model = "gpt-9-sol", displayName = "GPT-9", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" }, new { reasoningEffort = "high" } } } } },
            _ => throw new CodexAppServerException("Unexpected", refused: true)
        }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public Task OnlySkyreachsChatsAndModelsThatExistCanBeChosen()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            await host.Agents.DisposeAsync();
            host.Agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new ChatList()), AppPaths.ConfigDirectory);
            // Also while a reply runs, when the chat itself does not answer such questions.
            vm.IsReplyPending = true;
            var chats = (await Act(vm, AppTools.ListChats)).GetProperty("chats");
            Assert.Equal("one", Assert.Single(chats.EnumerateArray()).GetProperty("id").GetString());
            Assert.Equal("invalid", (await Act(vm, AppTools.OpenChat, new { chat = "other" })).GetProperty("status").GetString());
            Assert.Equal("waits", (await Act(vm, AppTools.OpenChat, new { chat = "one" })).GetProperty("status").GetString());

            Assert.Equal("invalid", (await Set(vm, "codex_task_model", "gpt-1")).GetProperty("status").GetString());
            await Ask(vm, AppTools.Change, new { changes = new[] { new { setting = "codex_task_model", value = "gpt-9-sol" }, new { setting = "codex_task_effort", value = "high" } } });
            Assert.Equal(("gpt-9-sol", "high"), (host.Settings.CodexTaskModel, host.Settings.CodexTaskEffort));
            Assert.Equal("invalid", (await Set(vm, "codex_task_effort", "ultra")).GetProperty("status").GetString());
            await Set(vm, "chat_model", "tier:balanced");
            Assert.Equal("tier:balanced", host.Settings.CodexChatModel);
        }, provider: Fake(chat));
    }
}
