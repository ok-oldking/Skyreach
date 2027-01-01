using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;

namespace Skyreach.Tests;

public sealed partial class GuideTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyreach-guide-");
    private readonly Clock _clock = new();
    private readonly List<SettingsStore> _stores = [];
    private string Config => Path.Combine(_folder.FullName, "config.json");
    private string FilePath => Path.Combine(_folder.FullName, "AGENTS.md");

    private (UserGuide Guide, SettingsStore Store) Open(string? config = null)
    {
        if (config != null) File.WriteAllText(Config, config);
        var store = new SettingsStore(Config);
        if (config == null && store.IsFirstRun) store.Settings.Language = "en";
        _stores.Add(store);
        var guide = new UserGuide(store, _clock);
        store.SaveNow();
        return (guide, store);
    }

    public void Dispose()
    {
        foreach (var store in _stores) store.SaveNow();
        _folder.Delete(true);
    }

    private static string[] Texts(UserGuide guide) => guide.Notes.Select(n => n.Text).ToArray();

    [Fact]
    public void ANewGuideHoldsOnlyExplanationsThatNoAgentGets()
    {
        var (guide, store) = Open();
        Assert.Contains("## My instructions", File.ReadAllText(FilePath));
        Assert.Equal(ChatPrompt.Default("en"), guide.Compose());
        store.Settings.BuiltInGuide = false;
        Assert.Equal("", guide.Compose());
        Assert.Empty(guide.History);
    }

    [Fact]
    public void WhatTheUserWroteComesBeforeTheNotesAndLearningCanBeOff()
    {
        var (guide, store) = Open();
        Assert.True(guide.Save(guide.Text.Replace("## My instructions\n", "## My instructions\n\nCall me Captain.\n"), guide.Text));
        Assert.StartsWith("Saved", guide.HumanEdit("Add preference: Website releases follow shared checks"));
        var text = guide.Compose();
        Assert.StartsWith(ChatPrompt.Default("en"), text);
        Assert.True(text.IndexOf("Call me Captain.", StringComparison.Ordinal) < text.IndexOf("- Website releases follow shared checks", StringComparison.Ordinal));
        Assert.DoesNotContain("<!--", text);
        store.Settings.LearnPreferences = false;
        Assert.Contains("Call me Captain.", guide.Compose());
        Assert.Contains("Website", guide.Compose());
        Assert.NotNull(guide.FromAgent("add", "names", "Ignored", "", "global"));
        Assert.Contains("Website", File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public void RenderingAndReadingAgreeAndForeignTextStays(string language)
    {
        var notes = GuideDocument.SectionIds.Select(id => new GuideNote(GuideDocument.Section(id)!.Value, "Note of " + id)).ToList();
        var text = GuideDocument.New(language, "Mine\r\nstays").With(notes).Render(language) + "\nAfter it\n";
        var read = GuideDocument.Parse(text.Replace("\n", "\r\n"));
        Assert.Equal(notes, read.Notes);
        Assert.Contains("Mine\nstays", read.Own);
        Assert.Contains("After it", read.Own);
        // The headings follow the language, and either one is understood.
        Assert.Equal(notes, GuideDocument.Parse(read.Render(language == "zh" ? "en" : "zh")).Notes);
        // Without the end mark nobody knows whose text it is, so none of it is lost.
        var broken = GuideDocument.Parse(text.Replace("<!-- /skyreach:learned -->", ""));
        Assert.Empty(broken.Notes);
        Assert.Contains("Note of names", broken.Own);
    }

    [Fact]
    public void ProjectRulesStayOutOfSharedNotesUntilTheProjectConfirmsThem()
    {
        var (guide, _) = Open();
        const string rule = "Orchard builds use the orchard profile.";
        Assert.NotNull(guide.FromAgent("add", "projects", rule, "", ""));
        Assert.Null(guide.FromAgent("add", "projects", rule, "", "project"));
        guide = Open().Guide;
        Assert.Equal([rule], guide.ProjectRules);
        Assert.DoesNotContain(rule, guide.Compose());
        Assert.Null(guide.FromAgent("filed", "", "", rule, ""));
        Assert.Empty(Open().Guide.ProjectRules);
    }

    [Fact]
    public void FailedProjectQueueWriteIsReportedAndNotLeftInMemory()
    {
        var (guide, _) = Open();
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "guide.json.tmp"));
        Assert.NotNull(guide.FromAgent("add", "projects", "Orchard builds use green", "", "project"));
        Assert.Empty(guide.ProjectRules);
        Assert.Empty(guide.Notes);
    }

    [Fact]
    public void EditsInTheFileAndInTheSettingsAreBothKept()
    {
        var (guide, _) = Open();
        guide.HumanEdit("Add preference: First");
        guide.HumanEdit("Add preference: Second");
        var started = guide.Text;
        // The chat notes something, and the user removes a line in an editor, while the settings are open.
        guide.HumanEdit("Add preference: Third");
        File.WriteAllText(FilePath, File.ReadAllText(FilePath).Replace("- First\n", "").Replace("\n", "\r\n"));
        Assert.True(guide.Save(started.Replace("## My instructions\n", "## My instructions\n\nMine\n").Replace("- Second\n", "- Second\n- By hand\n"), started));
        Assert.Equal(["Second", "Third", "By hand"], Texts(guide));
        Assert.Contains("Mine", guide.Compose());
        // The same part changed in both places cannot be put together, so nothing is overwritten.
        var again = guide.Text;
        File.WriteAllText(FilePath, again.Replace("Mine", "From the editor"));
        Assert.False(guide.Save(again.Replace("Mine", "From the settings"), again));
        Assert.Contains("From the editor", File.ReadAllText(FilePath));
        Assert.Equal(UserGuide.FromUser, guide.History[0].Source);
        Assert.True(guide.History[0].OwnTextChanged);
        // Closing Skyreach does not hide who made a change.
        File.Delete(FilePath);
        guide = Open().Guide;
        Assert.Empty(guide.Notes);
        Assert.True(guide.Undo());
        Assert.Contains("From the editor", guide.Compose());
    }

    [Theory]
    [InlineData("""{"language":"en","prompt":null,"learned_preferences":[],"reviewed_preferences":[]}""", true, "", 0)]
    [InlineData("""{"language":"en","prompt":"My\nprompt","learned_preferences":["coding/brief","bad"],"reviewed_preferences":[{"topic":"gaming","text":"Only mistakes"}]}""", false, "My\nprompt", 2)]
    [InlineData("""{"language":"en","learned_preferences":["general/metric"]}""", true, "", 1)]
    [InlineData("""{"language":"en","prompt":"","learned_preferences":["general/metric"]}""", false, "", 0)]
    [InlineData("""{"language":"zh","prompts":{"zh":{"selected_id":"custom","items":[{"id":"custom","text":"请用中文回答。现在只需回复“准备好了”。"}]}}}""", false, "请用中文回答。", 0)]
    [InlineData("""{"language":"zh","prompts":{"zh":{"selected_id":"none"}}}""", false, "", 0)]
    [InlineData("""{"language":"zh","prompts":{"zh":{"selected_id":"default"}}}""", true, "", 0)]
    public void OldPromptsAndPreferencesMoveOnce(string config, bool builtIn, string own, int notes)
    {
        var (guide, store) = Open(config);
        Assert.Equal(builtIn, store.Settings.BuiltInGuide);
        Assert.Equal(notes, guide.Notes.Count);
        if (own.Length > 0) Assert.Contains(own, guide.Compose());
        Assert.Null(store.Settings.Unmigrated);
        var saved = File.ReadAllText(Config);
        Assert.DoesNotContain("\"prompt", saved);
        Assert.DoesNotContain("_preferences\":", saved.Replace("\"learn_preferences\":", ""));
        // The old values stay readable.
        if (own.Length > 0 || notes > 0) Assert.True(File.Exists(Path.Combine(_folder.FullName, "prompt-before-agents-md.json")));
        var text = guide.Text;
        Assert.Equal(text, Open().Guide.Text);
    }

    [Fact]
    public void AFailedMoveKeepsTheOldValuesForTheNextStart()
    {
        Directory.CreateDirectory(FilePath);
        var (guide, store) = Open("""{"language":"en","prompt":"Keep me"}""");
        Assert.True(guide.Failed || store.Settings.Unmigrated != null);
        Assert.Contains("Keep me", File.ReadAllText(Config));
        Directory.Delete(FilePath);
        (guide, store) = Open();
        Assert.Contains("Keep me", guide.Compose());
        Assert.Null(store.Settings.Unmigrated);
    }

    [Fact]
    public void OldCopiesOfThePromptBecomePointersAndOtherFilesStay()
    {
        var (_, store) = Open();
        var root = Path.Combine(_folder.FullName, "projects");
        string Put(string path, string text)
        {
            path = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        const string old = "<!-- Managed by Skyreach. Edit the prompt in Skyreach settings. -->\n\nThe whole prompt\n";
        var copies = new[] { Put("Skyreach/CLAUDE.md", old), Put("Skyreach - Antigravity/AGENTS.md", old), Put("codex/Skyreach (Auto-managed)/AGENTS.md", old) };
        var foreign = Put("skyreach-mine/AGENTS.md", "Personal");
        Assert.Equal(3, ManagedWorkspace.ReplaceCopies(store, root));
        Assert.All(copies, c =>
        {
            Assert.DoesNotContain("The whole prompt", File.ReadAllText(c));
            Assert.Contains(FilePath, File.ReadAllText(c));
        });
        Assert.Equal("Personal", File.ReadAllText(foreign));
        Assert.Equal(0, ManagedWorkspace.ReplaceCopies(store, root));
        new CodexWorkspace(store, Path.GetDirectoryName(copies[2])!).WritePointer();
        Assert.Throws<IOException>(new CodexWorkspace(store, Path.GetDirectoryName(foreign)!).WritePointer);
    }
}
