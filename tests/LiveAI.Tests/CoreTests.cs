using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Localization;

namespace LiveAI.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("liveai-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ReadsThePythonAppsSnakeCaseKeys()
    {
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, """
            {"hotkey_hold": "F8", "capture_cursor": false, "subtitle_rows": 6,
             "default_provider": "chatgpt", "codex_chat": "old", "recording_backend": "web", "playing_backend": "web",
             "chat_models": {"chatgpt": {"model_id": "gpt-5", "thinking_id": "high"}},
             "audiocpp_seed": "42", "some_old_key": 1}
            """);
        var settings = new SettingsStore(path).Settings;
        Assert.Equal("F8", settings.HotkeyHold);
        Assert.False(settings.CaptureCursor);
        Assert.Equal(CodexAppServerBackend.Id, settings.DefaultProvider);
        Assert.Empty(settings.CodexChat);
        Assert.Equal("none", settings.PlayingBackend);
        Assert.Equal(42, settings.AudiocppSeed);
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
    public void SavesAndReadsBack()
    {
        var path = Path.Combine(_folder, "nested", "config.json");
        var store = new SettingsStore(path);
        Assert.True(store.IsFirstRun);
        store.Update(s => s.HotkeyAddScreenshot = "Ctrl+Shift+S");
        store.SaveNow();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("Ctrl+Shift+S", json.RootElement.GetProperty("hotkey_add_screenshot").GetString());
        Assert.False(new SettingsStore(path).IsFirstRun);
    }
}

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
