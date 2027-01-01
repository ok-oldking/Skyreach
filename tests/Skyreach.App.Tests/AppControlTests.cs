using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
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
        Assert.False(list.GetProperty("audiocpp").GetProperty("ready").GetBoolean());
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

        foreach (var wrong in new object[] { new { setting = "pet_idle_seconds", value = "0" }, new { setting = "mirror_cdk", value = "x" }, new { setting = "audiocpp_installation", value = "C:/x" }, new { setting = "auto_hide", value = "maybe" } })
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
        vm.Stop();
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
        var added = await Remember(vm, new { action = "add", scope = "global", section = "projects", text = "Run common release checks" });
        Assert.Equal("applied", added.GetProperty("status").GetString());
        // The open chat has it in its conversation. New instructions now would only cost it its cache.
        Assert.DoesNotContain("common release checks", host.Chat.OpeningPrompt);
        vm.NewChatCommand.Execute(null);
        Assert.Contains("Run common release checks", host.Chat.OpeningPrompt);
        Assert.Equal("invalid", (await Remember(vm, new { action = "add", scope = "global", section = "projects", text = " " })).GetProperty("status").GetString());
        // A result of a task is not the user.
        Assert.Equal("refused", (await Remember(vm, new { action = "add", scope = "global", section = "projects", text = "From a report" }, mayChange: false)).GetProperty("status").GetString());
        await Remember(vm, new { action = "forget", note = "Run common release checks" });
        Assert.Empty(host.Guide.Notes);
        await Remember(vm, new { action = "undo" });
        var listed = (await Ask(vm, AppTools.List, new { group = AppTools.ChatGroup })).GetProperty("user_guide");
        Assert.Equal(host.Guide.Path, listed.GetProperty("file").GetString());
        Assert.Equal("Run common release checks", listed.GetProperty("notes")[0].GetProperty("note").GetString());
    });

    [Fact]
    public Task NoteOperationFeedbackDoesNotReturnStoredText() => Run(async (host, vm, _) =>
    {
        const string unrelated = "The greenhouse uses amber labels";
        const string pending = "Orchard runs the lantern check";
        const string original = "Use a blue heading";
        const string replacement = "Use a green heading";
        await Remember(vm, new { action = "add", scope = "global", section = "projects", text = unrelated });
        var queued = await Remember(vm, new { action = "add", scope = "project", section = "projects", text = pending });
        await Remember(vm, new { action = "add", scope = "global", section = "preferences", text = original });

        Task<JsonElement> Replace(string note) => Remember(vm, new { action = "replace", scope = "global", section = "preferences", note, text = replacement });
        var rejected = await Replace("Missing note");
        var applied = await Replace(original);
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal("invalid", rejected.GetProperty("status").GetString());
        Assert.Contains("no such note", rejected.GetProperty("message").GetString());
        Assert.Equal("applied", applied.GetProperty("status").GetString());
        foreach (var result in new[] { rejected, applied, queued })
        {
            Assert.False(result.GetProperty("compact_when_needed").GetBoolean());
            foreach (var text in new[] { unrelated, pending, original, replacement })
                Assert.DoesNotContain(text, result.GetRawText());
        }

        var listed = (await Ask(vm, AppTools.List, new { group = AppTools.ChatGroup })).GetProperty("user_guide").GetProperty("notes");
        Assert.Equal(new[] { unrelated, replacement }, listed.EnumerateArray().Select(n => n.GetProperty("note").GetString()).Order());
        Assert.Equal(pending, Assert.Single(host.Guide.ProjectRules));
    });

    [Fact]
    public Task ProjectRulesAreQueuedAndAnnouncedWithoutChangingTheGuide() => Run(async (host, vm, _) =>
    {
        const string rule = "Garden uses the green profile";
        var result = await Remember(vm, new { action = "add", scope = "project", section = "projects", text = rule });
        Assert.Equal("queued", result.GetProperty("status").GetString());
        Assert.Equal(rule, Assert.Single(host.Guide.ProjectRules));
        Assert.Empty(host.Guide.Notes);
        Assert.Contains("pending", vm.ChatNotice);
        await Remember(vm, new { action = "filed", note = rule });
        Assert.Empty(host.Guide.ProjectRules);
    });

    [Fact]
    public Task TheSettingsEditTheFileShowItsHistoryAndUndo() => Run(async (host, vm, _) =>
    {
        var settings = new SettingsViewModel(host);
        Assert.False(settings.SaveGuideCommand.CanExecute(null));
        settings.GuideText += "\r\nCall me Captain.";
        // What the chat notes meanwhile is kept, and does not throw away what is being written.
        await Remember(vm, new { action = "add", scope = "global", section = "names", text = "LiveAI is now Skyreach" });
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

    /// <summary>Enough to count as installed, with an empty program that cannot start.</summary>
    private static Task PretendAudioCpp(SpeechModel model)
    {
        Pretend(model);
        if (model.Kind != SpeechModelKind.AudioCppProgram) return Task.CompletedTask;
        foreach (var name in new[] { AudioCppCatalog.ServerName, "manifest.json" }) File.WriteAllText(Path.Combine(SpeechModels.Directory(model), name), "");
        return Task.CompletedTask;
    }

    private static void HasCard(AppHost host, string compute) => host.SpeechModelFiles.NvidiaCards =
        () => Task.FromResult<IReadOnlyList<NvidiaCard>>([new(0, "Test card", Version.Parse(compute), new(600, 0), 8L << 30)]);

    [Fact]
    public Task TheChatDownloadsAudioCppWithAVoiceAndUsesThem() => Run((host, vm, _) => WithModels(async () =>
    {
        HasCard(host, "8.9");
        host.AudioCppDownload.Install = host.AudioCppVoiceDownload.Install = (model, _, _, _) => PretendAudioCpp(model);
        var state = (await Ask(vm, AppTools.List, new { group = AppTools.Reading })).GetProperty("audiocpp");
        var (program, voice) = (state.GetProperty("recommended_version").GetString()!, AudioCppCatalog.Moss.Key);
        Assert.Equal((AudioCppCatalog.Cuda13.Download.Key, "Test card"), (program, state.GetProperty("graphics_cards")[0].GetString()));
        Assert.Contains("not ready", (await Set(vm, "playing_backend", "audiocpp")).GetRawText());
        Assert.Contains("not installed", (await Set(vm, "audiocpp_model", voice)).GetRawText());
        // Only what fits this PC is there.
        Assert.Equal("invalid", (await Act(vm, AppTools.DownloadModel, new { model = AudioCppCatalog.Cuda12.Download.Key }, confirmed: true)).GetProperty("status").GetString());
        var asked = await Act(vm, AppTools.DownloadModel, new { model = program, switch_to_it = true });
        Assert.Contains("825 MiB, from GitHub", asked.GetProperty("effects")[0].GetString());

        // The voice is there first: it is chosen, and reading starts with the program.
        await Act(vm, AppTools.DownloadModel, new { model = voice, switch_to_it = true }, confirmed: true);
        await Until(() => host.Settings.AudiocppModel == voice && !host.AudioCppVoiceDownload.IsRunning);
        Assert.Equal("none", host.PlayingBackend);
        await Act(vm, AppTools.DownloadModel, new { model = program, switch_to_it = true }, confirmed: true);
        await Until(() => host.PlayingBackend == "audiocpp" && !host.AudioCppDownload.IsRunning);
        Assert.True(host.UsesLocalVoice);
        Assert.Equal("applied", (await Set(vm, "audiocpp_gpu", "Test card")).GetProperty("status").GetString());
        Assert.Contains("no voices of its own", (await Set(vm, "audiocpp_speaker", "ryan")).GetRawText());
        Assert.Contains("no such file", (await Set(vm, "voice_sample_path", "C:\\none.wav")).GetRawText());
        foreach (var used in new[] { program, voice })
            Assert.Contains("in use", (await Act(vm, AppTools.DeleteModel, new { model = used }, confirmed: true)).GetRawText());
        await Set(vm, "playing_backend", "none");
        foreach (var free in new[] { program, voice })
            Assert.Equal("applied", (await Act(vm, AppTools.DeleteModel, new { model = free }, confirmed: true)).GetProperty("status").GetString());
        Assert.Null(AudioCppCatalog.Installed);

        // The other way round, with no voice chosen before.
        host.Store.Update(s => s.AudiocppModel = "");
        await Act(vm, AppTools.DownloadModel, new { model = program, switch_to_it = true }, confirmed: true);
        await Until(() => AudioCppCatalog.Installed != null && !host.AudioCppDownload.IsRunning);
        Assert.Equal("none", host.PlayingBackend);
        await Act(vm, AppTools.DownloadModel, new { model = voice, switch_to_it = true }, confirmed: true);
        await Until(() => host.PlayingBackend == "audiocpp" && host.Settings.AudiocppModel == voice);
    }));

    [Fact]
    public Task TheAudioCppSelectorKeepsTheSavedVoiceInBenchmarkOrder() => Run((host, _, _) => WithModels(async () =>
    {
        HasCard(host, "8.9");
        const string saved = "qwen3-tts-1.7b-customvoice";
        host.Settings.AudiocppModel = saved;
        host.Settings.ChooseAudiocppSpeaker(saved, "ryan");
        host.Settings.VoiceSampleText = "Shared transcript";
        Assert.True(host.Store.SaveNow());
        Pretend(AudioCppCatalog.Higgs.Download);
        var settings = new SettingsViewModel(host);
        var view = new Views.ReadingOptions { DataContext = settings };
        var window = new Window { Content = view };
        try
        {
            settings.UseAudioCpp = true;
            window.Show();
            await Until(() => settings.CanDownloadProgram);
            var box = view.FindControl<ComboBox>("AudioCppModelBox")!;
            Assert.True(box.IsEffectivelyVisible);
            Assert.Equal(["✓ Higgs Audio v3 4B", "OmniVoice", "VoxCPM2", "Qwen3-TTS 1.7B Base", "VoxCPM 0.5B", "Chatterbox",
                "MOSS-TTS-Nano 100M", "Magpie TTS 357M Q8", "Qwen3-TTS 1.7B CustomVoice"],
                box.Items.Cast<Choice>().Select(item => item.Label.Split(" · ")[0]));
            Assert.Equal(saved, Assert.IsType<Choice>(box.SelectedItem).Value);
            Assert.Equal("ryan", settings.VoiceSpeaker!.Value);
            Assert.True(host.Store.SaveNow());
            Assert.Equal(saved, new SettingsStore(AppPaths.ConfigFile).Settings.AudiocppModel);

            foreach (var choice in box.Items.Cast<Choice>().Where(item => AudioCppCatalog.Voice(item.Value)!.RequiresSample))
            {
                box.SelectedItem = choice;
                var audio = AppHost.CreateAudioSettings(host.Settings);
                Assert.Equal(choice.Value, audio.Voice!.Key);
                Assert.True(settings.CopiesSample);
                Assert.Empty(settings.VoiceSpeakers);
                Assert.Equal(choice.Value != "chatterbox", settings.UsesSampleText);
                Assert.Equal("Shared transcript", audio.ReferenceText);
                Assert.Equal("ryan", host.Settings.AudiocppSpeakerOf(saved));
            }
        }
        finally { window.Close(); settings.Detach(); }
    }));

    [Fact]
    public Task TheSettingsPageGoesFromNothingToAVoiceThatCanBeTested() => Run((host, _, _) => WithModels(async () =>
    {
        HasCard(host, "6.1");
        var started = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishProgram = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AudioCppDownload.Install = host.AudioCppVoiceDownload.Install = host.AudioCppAlignerDownload.Install = async (model, _, progress, cancel) =>
        {
            started.Enqueue(model.Key);
            progress!.Report(new(model.Size / 2, model.Size, SpeechModelSource.GitHub));
            await ready.Task.WaitAsync(cancel);
            await PretendAudioCpp(model);
            if (model == AudioCppCatalog.Cuda12.Download)
            {
                // Publish the files before the installer finishes, even when the voice finishes first.
                progress.Report(new(model.Size, model.Size, SpeechModelSource.GitHub));
                await finishProgram.Task.WaitAsync(cancel);
            }
        };
        var settings = new SettingsViewModel(host);
        try
        {
            Assert.Null(host.SpeechModelFiles.Fit);
            settings.UseAudioCpp = true;
            Assert.False(settings.AutomaticReading);
            settings.AutomaticReading = true;
            await Until(() => settings.CanDownloadProgram);
            Assert.Contains("Test card", settings.ProgramText);
            Assert.Contains("CUDA 12.4", settings.ProgramText);
            Assert.Equal((AudioCppCatalog.Qwen.Key, false, false), (settings.VoiceModel!.Value, settings.CopiesSample, settings.VoiceStatusOk));
            // Nothing starts and nothing is chosen without a click.
            Assert.Empty(started);
            Assert.Equal("", host.Settings.AudiocppModel);

            settings.DownloadProgramCommand.Execute(null);
            settings.DownloadVoiceCommand.Execute(null);
            Assert.Equal(AudioCppCatalog.Qwen.Key, host.Settings.AudiocppModel);
            await Until(() => settings.ProgramStatus.Contains("GitHub") && settings.ProgramDownloadPercent == 50 && settings.IsDownloadingVoice);
            settings.CancelProgramDownloadCommand.Execute(null);
            await Until(() => settings.CanDownloadProgram);
            Assert.Equal("Download cancelled", settings.ProgramStatus);
            settings.DownloadProgramCommand.Execute(null);
            ready.SetResult();
            await Until(() => settings.VoiceStatusOk && !settings.IsDownloadingVoice);
            Assert.True(settings.IsDownloadingProgram);
            Assert.False(settings.CanDeleteProgram);
            finishProgram.SetResult();
            await Until(() => !settings.IsDownloadingProgram);
            Assert.True(settings.VoiceStatusOk);
            Assert.True(host.UsesLocalVoice && settings.CanDeleteProgram && settings.CanDeleteVoice && !settings.CanDownloadVoice);
            Assert.StartsWith("✓", settings.VoiceModel!.Label);

            // The aligner is an extra, and the voice uses it as soon as it is there.
            Assert.True(settings.OffersAligner && settings.CanDownloadAligner && !AppHost.CreateAudioSettings(host.Settings).Measures);
            settings.DownloadAlignerCommand.Execute(null);
            await Until(() => settings.CanDeleteAligner);
            Assert.True(AppHost.CreateAudioSettings(host.Settings).Measures);
            await settings.DeleteAlignerCommand.ExecuteAsync(null);
            Assert.True(settings.CanDownloadAligner && settings.VoiceStatusOk && !AppHost.CreateAudioSettings(host.Settings).Measures);

            settings.VoiceSpeaker = settings.VoiceSpeakers.Single(s => s.Value == "ryan");
            Assert.Equal("ryan", host.Settings.AudiocppSpeaker);
            settings.VoiceModel = settings.VoiceModels.Single(m => m.Value == AudioCppCatalog.Higgs.Key);
            Assert.True(settings.CopiesSample && settings.NeedsSample && settings.CanDownloadVoice && !settings.VoiceStatusOk);

            Assert.All(settings.VoiceModels, m => Assert.Contains(" GB disk · ", m.Detail));
            Assert.EndsWith("VRAM and speed not measured", settings.VoiceModels.Single(m => m.Value == AudioCppCatalog.Moss.Key).Detail);
            settings.VoiceModel = settings.VoiceModels.Single(m => m.Value == AudioCppCatalog.Magpie.Key);
            Assert.Equal(("Magpie TTS 357M Q8 · Does not clone reference audio", "1.56 GB disk · 2.00 GB peak VRAM · 3.67× real time"), (settings.VoiceModel.Label, settings.VoiceModel.Detail));
            Assert.All(settings.VoiceModels, m => Assert.EndsWith(AudioCppCatalog.Voice(m.Value)!.CopiesSample ? " · Clones reference audio" : " · Does not clone reference audio", m.Label));
            Assert.Equal(("Aria", false, 5), (settings.VoiceSpeaker!.Value, settings.CopiesSample, settings.VoiceSpeakers.Count));
            foreach (var speaker in settings.VoiceSpeakers)
            {
                settings.VoiceSpeaker = speaker;
                Assert.Equal(speaker.Value, AudioCppCatalog.Magpie.Speaker(AppHost.CreateAudioSettings(host.Settings).Speaker)!.Id);
            }
            settings.DownloadVoiceCommand.Execute(null);
            await Until(() => settings.VoiceStatusOk && !settings.IsDownloadingVoice);
            Assert.Equal(AudioCppCatalog.Magpie.Key, host.Settings.AudiocppModel);

            // Another card: the program goes on working until the better one is there, which then replaces it.
            HasCard(host, "12.0");
            await host.SpeechModelFiles.FindFitAsync();
            settings.VoiceModel = settings.VoiceModels.Single(m => m.Value == AudioCppCatalog.Qwen.Key);
            // Each model keeps the voice that was chosen for it.
            Assert.Equal(("ryan", "ryan", 7), (settings.VoiceSpeaker!.Value, AppHost.CreateAudioSettings(host.Settings).Speaker, settings.VoiceSpeakers.Count));
            Assert.Equal("Leo", host.Settings.AudiocppSpeakerOf(AudioCppCatalog.Magpie.Key));
            Assert.True(settings.VoiceStatusOk && settings.CanDownloadProgram && settings.CanDeleteProgram);
            settings.DownloadProgramCommand.Execute(null);
            await Until(() => AudioCppCatalog.Installed == AudioCppCatalog.Cuda13 && !settings.CanDownloadProgram && !settings.IsDownloadingProgram);
            Assert.False(Directory.Exists(SpeechModels.Directory(AudioCppCatalog.Cuda12.Download)));

            await settings.DeleteVoiceCommand.ExecuteAsync(null);
            await settings.DeleteProgramCommand.ExecuteAsync(null);
            Assert.True(!settings.VoiceStatusOk && settings.CanDownloadProgram && settings.CanDownloadVoice);
        }
        finally { settings.Detach(); }
    }));

    [Fact]
    public Task GptSovitsIsUsedFromTheFolderThatTheUserChoosesAndNeedsASample() => Run((host, vm, _) => WithModels(async () =>
    {
        HasCard(host, "12.0");
        var folder = Path.Combine(AppPaths.ConfigDirectory, "GPT-SoVITS");
        string File_(string name) { var path = Path.Combine(folder, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "PK"); return path; }
        // This checks the configured package and sample. Detached warm-up could still be
        // running the fixture's executable when the test removes its temporary folder.
        host.ReaderChanged += () => host.Voice.SetSynthesizer(null);
        File_("runtime/python.exe");
        foreach (var name in new[] { "GPT_SoVITS/TTS_infer_pack/TTS.py", "GPT_SoVITS/pretrained_models/chinese-hubert-base/config.json", "GPT_SoVITS/pretrained_models/chinese-roberta-wwm-ext-large/config.json" }) File_(name);
        var settings = new SettingsViewModel(host);
        try
        {
            settings.UseGptSovits = true;
            settings.AutomaticReading = true;
            Assert.Equal("Choose the folder of your GPT-SoVITS.", settings.VoiceStatus);
            await Until(() => settings.GptSovitsDevices.Select(d => d.Value).SequenceEqual(["", "Test card", "cpu"]));
            // Only a folder that can be used is saved.
            settings.GptSovitsFolder = AppPaths.ConfigDirectory;
            Assert.Contains("not a folder of GPT-SoVITS", settings.GptSovitsFolderStatus);
            Assert.Equal("", host.Settings.GsvFolder);
            settings.GptSovitsFolder = $"\"{folder}\"";
            Assert.Equal(folder, host.Settings.GsvFolder);
            Assert.False(settings.VoiceStatusOk || host.UsesLocalVoice);
            var sample = File_("sample.wav");
            settings.ReferenceAudio = sample;
            Assert.Equal("Enter what is said in the voice sample.", settings.VoiceStatus);
            settings.ReferenceText = "你好";
            Assert.True(settings.VoiceStatusOk && host.UsesLocalVoice);

            // The chat can choose the folder too, once the user agreed to what runs there.
            await Set(vm, "gsv_folder", "");
            await Until(() => settings.GptSovitsFolder == "" && !settings.VoiceStatusOk);
            Assert.Contains("not a folder of GPT-SoVITS", (await Set(vm, "gsv_folder", AppPaths.ConfigDirectory)).GetRawText());
            Assert.Contains(folder.Replace("\\", "\\\\"), (await Set(vm, "gsv_folder", folder)).GetProperty("effects")[0].GetRawText());
            Assert.Equal("", host.Settings.GsvFolder);
            await Ask(vm, AppTools.Change, new { changes = new[] { new { setting = "gsv_folder", value = folder } }, confirmed = true });
            await Until(() => settings.GptSovitsFolder == folder && settings.VoiceStatusOk);

            // audio.cpp gets the same sample, with weights and cards of its own. An edit there, in another window or by the chat shows everywhere.
            Assert.Equal((sample, "你好"), (AppHost.CreateAudioSettings(host.Settings).ReferenceAudio, AppHost.CreateAudioSettings(host.Settings).ReferenceText));
            var other = new SettingsViewModel(host);
            settings.UseAudioCpp = true;
            Assert.Equal((sample, "你好"), (settings.ReferenceAudio, settings.ReferenceText));
            var second = File_("second.wav");
            (settings.ReferenceAudio, settings.ReferenceText) = (second, "再见");
            Assert.Equal((second, "再见"), (GptSovitsSettings.Of(host.Settings).ReferenceAudio, GptSovitsSettings.Of(host.Settings).ReferenceText));
            await Until(() => (other.ReferenceAudio, other.ReferenceText) == (second, "再见"));
            other.Detach();
            foreach (var reader in new[] { "windows", "none", "gsv" })
            {
                host.Store.Update(s => s.PlayingBackend = reader);
                Assert.Equal((second, "再见"), (host.Settings.VoiceSamplePath, host.Settings.VoiceSampleText));
            }
            await Set(vm, "voice_sample_text", "你好");
            await Until(() => settings.UseGptSovits && settings.ReferenceText == "你好");
            Assert.True(host.UsesLocalVoice && settings.VoiceStatusOk);

            // Trained weights are saved as a pair. Until then the voice before goes on.
            var (gpt, sovits) = (File_("a.ckpt"), File_("a.pth"));
            settings.GptWeights = gpt;
            Assert.Contains("both files", settings.WeightsStatus);
            Assert.Equal("", host.Settings.GsvGptPath);
            Assert.True(host.UsesLocalVoice);
            settings.SovitsWeights = $"\"{sovits}\"";
            Assert.Equal((gpt, sovits), (host.Settings.GsvGptPath, host.Settings.GsvSovitsPath));
            Assert.True(host.UsesLocalVoice && settings.VoiceStatusOk);
            Assert.Contains("both files", (await Set(vm, "gsv_gpt_path", "")).GetRawText());
            Assert.Equal(gpt, host.Settings.GsvGptPath);
            settings.UseDefaultWeightsCommand.Execute(null);
            Assert.Equal(("", "", false), (host.Settings.GsvGptPath, host.Settings.GsvSovitsPath, settings.HasWeights));
        }
        finally { settings.Detach(); }
    }));

    [Fact]
    public Task AVoiceServerIsSetUpInTheSettingsAndItsKeyStaysSecret() => Run(async (host, vm, _) =>
    {
        const string key = "sk-app-test-987654";
        string Saved() => JsonSerializer.Serialize(host.Settings);
        Assert.Contains("not ready", (await Set(vm, "playing_backend", "remote")).GetRawText());
        Assert.Equal("invalid", (await Set(vm, "remote_tts_key", key)).GetProperty("status").GetString());

        var settings = new SettingsViewModel(host);
        try
        {
            settings.UseRemoteVoice = true;
            settings.AutomaticReading = true;
            Assert.Equal((false, false), (settings.VoiceStatusOk, host.UsesLocalVoice));
            settings.RemoteKey = key; // Before the address, which it belongs to.
            settings.RemoteUrl = "https://voice.example.com";
            settings.RemoteModel = "tts-1";
            settings.RemoteVoice = "alloy";
            Assert.True(settings.VoiceStatusOk && settings.HasRemoteKey && host.UsesLocalVoice);
            Assert.Contains("estimate", settings.VoiceStatus);
            Assert.DoesNotContain(key, Saved());
            settings.RemoteAlignModel = "aligner";
            Assert.Contains("measured", settings.VoiceStatus);
        }
        finally { settings.Detach(); }

        settings = new SettingsViewModel(host);
        try
        {
            Assert.Equal(("", true, "tts-1"), (settings.RemoteKey, settings.HasRemoteKey, settings.RemoteModel));
            settings.RemoteUrl = "https://other.example.com";
            Assert.False(settings.VoiceStatusOk); // The saved key is not for this one.
            settings.RemoteUrl = "https://voice.example.com/v1";
            Assert.True(settings.VoiceStatusOk);

            var list = await Ask(vm, AppTools.List, new { group = AppTools.Reading });
            Assert.Equal(("set", true), (list.GetProperty("voice_server").GetProperty("key").GetString(), list.GetProperty("voice_server").GetProperty("ready").GetBoolean()));
            Assert.DoesNotContain(key, list.GetRawText());
            Assert.DoesNotContain(host.Settings.RemoteTtsKey, list.GetRawText());
            Assert.Equal("applied", (await Set(vm, "remote_tts_voice", "nova")).GetProperty("status").GetString());
            await Until(() => settings.RemoteVoice == "nova");

            settings.RemoveRemoteKeyCommand.Execute(null);
            Assert.Equal(("", false, true), (host.Settings.RemoteTtsKey, settings.HasRemoteKey, settings.VoiceStatusOk));
        }
        finally { settings.Detach(); }
    });

    [Fact]
    public Task TheChatSelectsAVoiceServerInTheLocalNetwork() => Run(async (host, vm, _) =>
    {
        const string lan = "http://192.168.0.104:8080", model = "higgs-audio-v3-tts-4b";
        var changes = new[] { new { setting = "playing_backend", value = "remote" }, new { setting = "remote_tts_url", value = lan }, new { setting = "remote_tts_model", value = model } };
        // A report of another agent is no request of the user.
        Assert.Equal("refused", (await Ask(vm, AppTools.Change, new { changes }, mayChange: false)).GetProperty("status").GetString());
        Assert.Equal("", host.Settings.RemoteTtsUrl);

        Assert.Equal("applied", (await Ask(vm, AppTools.Change, new { changes })).GetProperty("status").GetString());
        Assert.Equal(("remote", true), (host.PlayingBackend, host.UsesLocalVoice));
        // The engine that reads replies has them, and so does the next start.
        Assert.True(host.Store.SaveNow());
        Assert.Equal(new RemoteSpeechSettings(lan, "", model, ""), Assert.IsType<RemoteSpeech>(host.PhoneReader).Settings);
        var saved = new SettingsStore(host.Store.Path).Settings;
        Assert.Equal(("remote", lan, model), (saved.PlayingBackend, saved.RemoteTtsUrl, saved.RemoteTtsModel));
        var list = await Ask(vm, AppTools.List, new { group = AppTools.Reading });
        Assert.Equal(lan, list.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("setting").GetString() == "remote_tts_url").GetProperty("value").GetString());

        // The same rules as in the settings window. A refused address is not repeated, because it can hold a password.
        foreach (var wrong in new[] { "192.168.0.104:8080", "ftp://192.168.0.104", "file:///C:/x", "http://", "http://me:hunter2@192.168.0.104:8080", "http://192.168.0.104:8080/?token=hunter2", "http://192.168.0.104:8080/#hunter2" })
        {
            var refused = await Set(vm, "remote_tts_url", wrong);
            Assert.Equal("invalid", refused.GetProperty("status").GetString());
            Assert.DoesNotContain("hunter2", refused.GetRawText());
            Assert.Equal(lan, host.Settings.RemoteTtsUrl);
        }
        host.Store.Update(s => s.RemoteTtsUrl = "http://me:hunter2@192.168.0.104:8080");
        Assert.DoesNotContain("hunter2", (await Ask(vm, AppTools.List, new { group = AppTools.Reading })).GetRawText());
    });

    [Fact]
    public Task AKeyIsNeverTakenAlongToAnotherVoiceServer() => Run(async (host, vm, _) =>
    {
        const string key = "sk-app-test-987654", lan = "http://192.168.0.104:8080";
        host.Store.Update(s => (s.PlayingBackend, s.RemoteTtsUrl, s.RemoteTtsModel, s.RemoteTtsKey) = ("remote", "https://voice.example.com", "tts-1", RemoteSpeech.ProtectKey(key, "https://voice.example.com")!));
        host.ApplyReader();
        var settings = new SettingsViewModel(host);
        try
        {
            settings.RemoteKey = key;
            var entered = host.Settings.RemoteTtsKey;
            // The same server by another path keeps it.
            Assert.Equal("applied", (await Set(vm, "remote_tts_url", "https://voice.example.com/v1")).GetProperty("status").GetString());
            Assert.Equal(entered, host.Settings.RemoteTtsKey);

            foreach (var other in new[] { lan, "https://other.example.com", "http://voice.example.com", "https://voice.example.com:8443" })
            {
                var asks = await Set(vm, "remote_tts_url", other);
                Assert.Equal("needs_confirmation", asks.GetProperty("status").GetString());
                Assert.DoesNotContain(key, asks.GetRawText());
                Assert.DoesNotContain(entered, asks.GetRawText());
                Assert.Equal(("https://voice.example.com/v1", entered), (host.Settings.RemoteTtsUrl, host.Settings.RemoteTtsKey));
            }
            Assert.Equal("applied", (await Set(vm, "remote_tts_url", lan, confirmed: true)).GetProperty("status").GetString());
            Assert.Equal((lan, "", true), (host.Settings.RemoteTtsUrl, host.Settings.RemoteTtsKey, host.UsesLocalVoice));
            Assert.Equal("", Assert.IsType<RemoteSpeech>(host.PhoneReader).Settings.ProtectedKey);
            // Nor does the box of the settings window give it to the new server.
            await Until(() => settings.RemoteUrl == lan);
            Assert.Equal(("", false), (settings.RemoteKey, settings.HasRemoteKey));

            // Undo goes back to the server that the key belongs to.
            Assert.Equal("applied", (await Act(vm, AppTools.UndoSettings)).GetProperty("status").GetString());
            Assert.Equal(("https://voice.example.com/v1", entered), (host.Settings.RemoteTtsUrl, host.Settings.RemoteTtsKey));
        }
        finally { settings.Detach(); }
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

            Assert.Equal("invalid", (await Set(vm, "codex_model", "gpt-1")).GetProperty("status").GetString());
            await Ask(vm, AppTools.Change, new { changes = new[] { new { setting = "codex_model", value = "gpt-9-sol" }, new { setting = "codex_effort", value = "high" } } });
            Assert.Equal(("gpt-9-sol", "high"), (host.Settings.CodexModel, host.Settings.CodexEffort));
            Assert.Equal("invalid", (await Set(vm, "codex_effort", "ultra")).GetProperty("status").GetString());
            Assert.Equal(new ModelChoice("gpt-9-sol", "high"), host.Agents.Choice("codex"));
            Assert.Null(host.Settings.ClaudeModel);
        }, provider: Fake(chat));
    }
}
