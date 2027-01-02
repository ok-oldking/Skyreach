using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("skyreach-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ReadsThePythonAppsSnakeCaseKeys()
    {
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, """
            {"hotkey_hold_without_screenshot": "F8", "capture_cursor": false, "subtitle_rows": 6,
             "default_provider": "chatgpt", "codex_chat": "old", "recording_backend": "web", "playing_backend": "web",
             "chat_models": {"chatgpt": {"model_id": "gpt-5", "thinking_id": "high"}},
             "audiocpp_seed": "42", "some_old_key": 1}
            """);
        var settings = new SettingsStore(path).Settings;
        Assert.Equal("F8", settings.HotkeyTalk);
        Assert.False(settings.CaptureCursor);
        Assert.Equal(CodexAppServerBackend.Id, settings.DefaultProvider);
        Assert.Empty(settings.CodexChat);
        Assert.Equal("none", settings.PlayingBackend);
        Assert.Equal(42, settings.AudiocppSeed);
    }

    /// <summary>A config from before the two shortcuts and the switch: the talk key stays, the others are gone.</summary>
    [Theory]
    [InlineData("\"none\"", false)]
    [InlineData("\"auto\"", true)]
    [InlineData("\"\"", true)]
    [InlineData("\"display:1\"", true)]
    [InlineData("\"window:game.exe|Game\"", true)]
    [InlineData(null, true)]
    public void AnOlderConfigKeepsTheTalkKeyAndAnExplicitNoScreenshot(string? captureSource, bool auto)
    {
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, $$"""
            {"hotkey_hold": "Right Alt", "hotkey_hold_without_screenshot": "F9", "hotkey_add_screenshot": "Right Shift",
             "hotkey_proactive": "Pause", "hotkey_free_mic": "F10"{{(captureSource == null ? "" : $", \"capture_source\": {captureSource}")}},
             "auto_pinned_window": "window:game.exe|Game", "auto_pinned_title": "Game"}
            """);
        var store = new SettingsStore(path);
        Assert.Equal("F9", store.Settings.HotkeyTalk);
        Assert.Equal("F10", store.Settings.HotkeyFreeMic);
        Assert.Equal(auto, store.Settings.AutoScreenshots);
        store.Update(s => s.FreeMic = s.FreeMic);
        store.SaveNow();
        var saved = File.ReadAllText(path);
        foreach (var gone in new[] { "hotkey_hold\"", "hotkey_add_screenshot", "hotkey_proactive", "capture_source", "auto_pinned" })
            Assert.DoesNotContain(gone, saved);
        Assert.Equal(auto, new SettingsStore(path).Settings.AutoScreenshots);
    }

    [Fact]
    public void ClosingThePreviousOverlayCannotOverwriteTheNextStartup()
    {
        var path = Path.Combine(_folder, "config.json");
        var clock = new HandClock(DateTimeOffset.UnixEpoch);
        var first = new SettingsStore(path) { Clock = clock };
        first.Update(s => (s.KeepExpanded, s.AutoHide, s.WindowLocked) = (true, false, true));
        Assert.True(first.SaveNow());
        var nextClock = new HandClock(clock.GetUtcNow());
        var next = new SettingsStore(path) { Clock = nextClock };
        next.Update(s => s.AutoHide = true);
        Assert.True(next.SaveNow());
        clock.Advance(TimeSpan.FromSeconds(1));
        var saved = new SettingsStore(path).Settings;
        Assert.Equal((true, true, true), (saved.KeepExpanded, saved.AutoHide, saved.WindowLocked));
        next.Update(s => s.WindowLocked = false);
        nextClock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(new SettingsStore(path).Settings.WindowLocked);
    }

    [Fact]
    public void AutomaticScreenshotsAreOnByDefaultAndOffStaysOff()
    {
        var path = Path.Combine(_folder, "fresh", "config.json");
        var store = new SettingsStore(path);
        Assert.True(store.Settings.AutoScreenshots);
        Assert.Equal("Right Alt", store.Settings.HotkeyTalk);
        Assert.Equal("Right Ctrl", store.Settings.HotkeyFreeMic);
        store.Update(s => s.AutoScreenshots = false);
        store.SaveNow();
        Assert.False(new SettingsStore(path).Settings.AutoScreenshots);
        var again = new SettingsStore(path);
        again.Update(s => s.AutoScreenshots = true);
        again.SaveNow();
        Assert.True(new SettingsStore(path).Settings.AutoScreenshots);
    }

    [Theory]
    // Every key in a file stays, also an earlier default.
    [InlineData("""{"hotkey_hold_without_screenshot": "Right Ctrl", "hotkey_free_mic": "ScrollLock"}""", "Right Ctrl", "ScrollLock")]
    [InlineData("""{"hotkey_hold_without_screenshot": "F8", "hotkey_free_mic": ""}""", "F8", "")]
    [InlineData("""{"hotkey_hold_without_screenshot": null, "hotkey_free_mic": "F9"}""", "", "F9")]
    // One that is missing gets a default that differs from the other.
    [InlineData("""{"hotkey_hold": "Right Alt", "hotkey_hold_without_screenshot": "Right Ctrl"}""", "Right Ctrl", "ScrollLock")]
    [InlineData("""{"hotkey_free_mic": "right alt"}""", "Right Ctrl", "right alt")]
    [InlineData("""{"hotkey_hold_without_screenshot": "F8"}""", "F8", "Right Ctrl")]
    [InlineData("{}", "Right Alt", "Right Ctrl")]
    public void AnUpdateKeepsTheShortcutsInTheFile(string json, string talk, string freeMic)
    {
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, json);
        var store = new SettingsStore(path);
        Assert.Equal((talk, freeMic), (store.Settings.HotkeyTalk, store.Settings.HotkeyFreeMic));
        store.Update(s => s.AutoHide = true);
        store.SaveNow();
        var again = new SettingsStore(path);
        Assert.Equal((talk, freeMic), (again.Settings.HotkeyTalk, again.Settings.HotkeyFreeMic));
        again.Update(s => s.ResetHotkeys());
        again.SaveNow();
        var reset = new SettingsStore(path).Settings;
        Assert.Equal(("Right Alt", "Right Ctrl", true), (reset.HotkeyTalk, reset.HotkeyFreeMic, reset.AutoHide));
    }

    [Theory]
    [InlineData("\"bottom_right\"", true)]
    [InlineData("\"bottom_left\"", false)]
    [InlineData("7", false)]
    public void TheOldSettingForTheSideOfThePetIsReadOnce(string value, bool right)
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-side-").FullName;
        var path = Path.Combine(folder, "config.json");
        try
        {
            File.WriteAllText(path, $$"""{"pet_position":{{value}},"window_geometry":[1,2,3,4],"language":"zh"}""");
            var store = new SettingsStore(path);
            Assert.Equal((right, "zh"), (store.Settings.PetWasOnRight, store.Settings.Language));
            // Other changes can come before the overlay has used it.
            store.Update(s => s.WindowGeometry = [5, 6, 7, 8]);
            Assert.Equal(right, store.Settings.PetWasOnRight);
            store.SaveNow();
            Assert.DoesNotContain("pet_position", File.ReadAllText(path));
            Assert.DoesNotContain("pet_was", File.ReadAllText(path));
            Assert.False(new SettingsStore(path).Settings.PetWasOnRight);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void ReplacesOutOfRangeValues()
    {
        var settings = new AppSettings
        {
            Language = "fr", PetIdleMode = "sometimes",
            WindowGeometry = [1, 2, 3], AudiocppSeed = -5,
        };
        settings.Normalize();
        var defaults = new AppSettings();
        Assert.Equal(defaults.Language, settings.Language);
        Assert.Equal(defaults.PetIdleMode, settings.PetIdleMode);
        Assert.Empty(settings.WindowGeometry);
        Assert.Equal(-1, settings.AudiocppSeed);
    }

    [Fact]
    public void ASettingThatIsGoneIsIgnoredAndDropped()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "older.json");
        File.WriteAllText(path, """{ "developer_mode": true, "auto_hide": true }""");
        var store = new SettingsStore(path);
        Assert.True(store.Settings.AutoHide);
        store.SaveNow();
        Assert.DoesNotContain("developer_mode", File.ReadAllText(path));
        Assert.True(new SettingsStore(path).Settings.AutoHide);
    }

    [Fact]
    public void AFolderThatWasChosenForAudioCppIsDroppedAndLeftAlone()
    {
        var own = Path.Combine(_folder, "my audio.cpp");
        Directory.CreateDirectory(own);
        var model = Path.Combine(own, "voice.gguf");
        File.WriteAllText(model, "mine");
        var path = Path.Combine(_folder, "older-audio.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            playing_backend = "audiocpp", audiocpp_installation = own, audiocpp_model_path = model, audiocpp_gpu_index = 1, audiocpp_ref_audio_path = "C:/me.wav", audiocpp_seed = 5
        }));
        var store = new SettingsStore(path);
        Assert.Equal(("audiocpp", "", "", ""), (store.Settings.PlayingBackend, store.Settings.AudiocppModel, store.Settings.AudiocppGpu, store.Settings.AudiocppSpeaker));
        // These two mean the same as before.
        Assert.Equal(("C:/me.wav", 5L), (store.Settings.VoiceSamplePath, store.Settings.AudiocppSeed));
        store.SaveNow();
        Assert.DoesNotContain("audiocpp_installation", File.ReadAllText(path));
        Assert.DoesNotContain("audiocpp_gpu_index", File.ReadAllText(path));
        Assert.Equal("mine", File.ReadAllText(model));

        File.WriteAllText(path, """{ "audiocpp_model": "gone", "audiocpp_speaker": null, "audiocpp_gpu": null }""");
        var odd = new SettingsStore(path).Settings;
        Assert.Equal(("", "", ""), (odd.AudiocppModel, odd.AudiocppSpeaker, odd.AudiocppGpu));
    }

    [Fact]
    public void EachVoiceModelKeepsItsOwnSpeaker()
    {
        var path = Path.Combine(_folder, "speakers.json");
        var (qwen, magpie) = (Skyreach.Core.Voice.AudioCppCatalog.Qwen, Skyreach.Core.Voice.AudioCppCatalog.Magpie);
        // From when all models shared one choice.
        File.WriteAllText(path, $$"""{ "audiocpp_model": "{{magpie.Key}}", "audiocpp_speaker": "ryan" }""");
        var store = new SettingsStore(path);
        Assert.Equal(("ryan", ""), (store.Settings.AudiocppSpeakerOf(qwen.Key), store.Settings.AudiocppSpeakerOf(magpie.Key)));
        foreach (var voice in new[] { qwen, magpie })
            foreach (var speaker in voice.Speakers)
            {
                store.Update(s => s.ChooseAudiocppSpeaker(voice.Key, speaker.Id));
                Assert.Equal(speaker, voice.Speaker(store.Settings.AudiocppSpeakerOf(voice.Key)));
            }
        store.SaveNow();
        var read = new SettingsStore(path);
        Assert.Equal(("aiden", "Leo"), (read.Settings.AudiocppSpeakerOf(qwen.Key), read.Settings.AudiocppSpeakerOf(magpie.Key)));
        read.Update(s => s.ChooseAudiocppSpeaker(magpie.Key, ""));
        Assert.Equal(("aiden", ""), (read.Settings.AudiocppSpeakerOf(qwen.Key), read.Settings.AudiocppSpeakerOf(magpie.Key)));
    }

    [Fact]
    public void SavesAndReadsBack()
    {
        var path = Path.Combine(_folder, "nested", "config.json");
        var store = new SettingsStore(path);
        Assert.True(store.IsFirstRun);
        store.Update(s => s.HotkeyTalk = "Ctrl+Shift+S");
        store.SaveNow();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("Ctrl+Shift+S", json.RootElement.GetProperty("hotkey_hold_without_screenshot").GetString());
        Assert.False(new SettingsStore(path).IsFirstRun);
    }
}

[Collection("Language")]
public class LocalizationTests
{
    [Fact]
    public void EveryChineseStringKeepsItsPlaceholders()
    {
        foreach (var (key, value) in ChineseCatalog.Strings)
            for (var i = 0; i < 3; i++)
                Assert.True(key.Contains($"{{{i}}}") == value.Contains($"{{{i}}}"), $"Placeholder {{{i}}} differs in: {key}");
    }

    [Fact]
    public void RetranslatesTextShownInTheOtherLanguage()
    {
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal("回复完成", Localizer.T("Reply complete"));
            Localizer.Instance.SetLanguage("en");
            Assert.Equal("Reply complete", Localizer.Retranslate("回复完成"));
            Assert.Equal("Something new", Localizer.Retranslate("Something new"));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }
}
