using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;

namespace Skyreach.Tests;

public sealed class GuideTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Model(Func<JsonElement, object> answer) : IPrivateModel
    {
        public readonly List<JsonElement> Asked = [];
        public Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token)
        {
            Assert.True(question.Careful);
            Assert.Null(question.Png);
            Asked.Add(JsonSerializer.Deserialize<JsonElement>(question.Text));
            return Task.FromResult(JsonSerializer.SerializeToElement(new { changes = answer(Asked[^1]) }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    private static object Change(string action, string section = "preferences", string text = "", string note = "", bool stated = false, params string[] evidence) =>
        new { action, scope = "global", section, text, note, @explicit = stated, evidence };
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
        Assert.Null(guide.FromAgent("add", "projects", "Website releases follow shared checks", "", "global"));
        var text = guide.Compose();
        Assert.StartsWith(ChatPrompt.Default("en"), text);
        Assert.True(text.IndexOf("Call me Captain.", StringComparison.Ordinal) < text.IndexOf("- Website releases follow shared checks", StringComparison.Ordinal));
        Assert.DoesNotContain("<!--", text);
        store.Settings.LearnPreferences = false;
        Assert.Contains("Call me Captain.", guide.Compose());
        Assert.DoesNotContain("Website", guide.Compose());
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
    public void TheChatAddsReplacesForgetsAndTakesBack()
    {
        var (guide, _) = Open();
        var delivered = new List<bool>();
        guide.Changed += delivered.Add;
        Assert.Null(guide.FromAgent("add", "names", "LiveAI is the old name of Skyreach", "", "global"));
        Assert.NotNull(guide.FromAgent("add", "names", "liveai is the old  name of Skyreach.", "", "global"));
        Assert.Null(guide.FromAgent("replace", "names", "LiveAI is now Skyreach", "LiveAI is the old name of Skyreach", "global"));
        Assert.Equal(["LiveAI is now Skyreach"], Texts(guide));
        Assert.NotNull(guide.FromAgent("forget", "", "", "Something else", "global"));
        Assert.Null(guide.FromAgent("forget", "", "", "LiveAI is now Skyreach", "global"));
        Assert.Empty(guide.Notes);
        Assert.Null(guide.FromAgent("undo", "", "", "", "global"));
        Assert.Equal(["LiveAI is now Skyreach"], Texts(guide));
        // The open chat knows what it noted itself. Only taking something back has to reach it.
        Assert.Equal([false, false, false, true], delivered);
        foreach (var bad in new[] { "", "two\nlines", "# Heading", "<!-- hidden", new string('x', 301), "The password is hunter2", "Key sk-abcdefghijklmnop1234" })
            Assert.NotNull(guide.FromAgent("add", "names", bad, "", "global"));
        Assert.NotNull(guide.FromAgent("add", "cooking", "Text", "", "global"));
        Assert.NotNull(guide.FromAgent("erase", "names", "Text", "", "global"));
        // All of it is still there after a restart.
        Assert.Equal(["LiveAI is now Skyreach"], Texts(Open().Guide));
        Assert.Equal(2, Open().Guide.History.Count);
    }

    [Fact]
    public void RecentWorkIsDatedMakesRoomAndExpires()
    {
        var (guide, _) = Open();
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(guide.FromAgent("add", "recent", $"Task {i}", "", "global"));
            _clock.Now += TimeSpan.FromDays(1);
        }
        Assert.Equal(UserGuide.RecentLimit, guide.Notes.Count);
        Assert.Equal("2026-12-27: Task 2", guide.Notes[0].Text);
        _clock.Now += TimeSpan.FromDays(10);
        guide = Open().Guide;
        Assert.Equal(["2027-01-01: Task 7", "2027-01-02: Task 8", "2027-01-03: Task 9"], Texts(guide).TakeLast(3));
        Assert.Equal(UserGuide.FromExpiry, guide.History[0].Source);
    }

    [Fact]
    public async Task ProjectRulesStayOutOfSharedNotesUntilTheProjectConfirmsThem()
    {
        var (guide, _) = Open();
        const string rule = "Orchard builds use the orchard profile.";
        Assert.NotNull(guide.FromAgent("add", "projects", rule, "", ""));
        Assert.Null(guide.FromAgent("add", "projects", rule, "", "project"));
        var model = new Model(_ => new object[]
        {
            new { action = "add", scope = "project", section = "projects", text = rule, @explicit = true, evidence = new[] { "m1" } },
            new { action = "add", scope = "project", section = "projects", text = "Orchard uses green.", @explicit = true, evidence = new[] { "m2" } },
            Change("add", "names", "OR means Orchard", "", true, "m3")
        });
        await guide.ReviewAsync(model, [rule, "Orchard uses green.", "OR means Orchard"], default);
        guide = Open().Guide;
        Assert.Equal(["OR means Orchard"], Texts(guide));
        Assert.Equal([rule, "Orchard uses green."], guide.ProjectRules);
        Assert.DoesNotContain(rule, guide.Compose());
        Assert.Null(guide.FromAgent("filed", "", "", rule, ""));
        Assert.Equal(["Orchard uses green."], Open().Guide.ProjectRules);
    }

    [Fact]
    public async Task AReviewAddsNoRuleAboutWhenTasksAreSent()
    {
        var (guide, _) = Open();
        const string rule = "Auto-send safe tasks after 30 seconds.";
        await guide.ReviewAsync(new Model(_ => new object[]
        {
            new { action = "add", scope = "project", section = "projects", text = rule, @explicit = true, evidence = new[] { "m1" } },
            Change("add", "preferences", rule, "", true, "m1"),
            Change("add", "preferences", "Answer briefly.", "", true, "m2")
        }), [rule, "Answer briefly.", "Thanks"], default);
        guide = Open().Guide;
        Assert.Equal(["Answer briefly."], Texts(guide));
        Assert.Empty(guide.ProjectRules);
    }

    [Fact]
    public void RecentHandoffsChangeAndEndButHandwrittenNotesStay()
    {
        var (guide, _) = Open();
        Assert.Null(guide.FromAgent("add", "recent", "Import underway", "", "global"));
        Assert.Null(guide.FromAgent("replace", "recent", "Import needs verification", Texts(guide).Single(), "global"));
        Assert.Null(guide.FromAgent("forget", "", "", Texts(guide).Single(), ""));
        File.WriteAllText(FilePath, guide.Text.Replace("<!-- /skyreach", "### Recent work\n- 2025-01-01: Keep this\n<!-- /skyreach"));
        guide = Open().Guide;
        Assert.NotNull(guide.FromAgent("forget", "", "", Texts(guide).Single(), ""));
        Assert.Contains("Keep this", guide.Text);
    }

    [Fact]
    public async Task CompactionIsAtomicAndPrecedesAddsEvenWithoutFreshEvidenceForTheMerge()
    {
        var (guide, _) = Open();
        var notices = new List<string>();
        guide.Notice += notices.Add;
        for (var i = 0; i < 14; i++)
            Assert.Null(guide.FromAgent("add", "projects", $"{i} " + new string('a', 280), "", "global"));
        Assert.Contains(notices, n => n.Contains("nearly full"));
        var extra = new string('z', 120);
        var model = new Model(q =>
        {
            Assert.True(q.Bool("compact"));
            return new[]
            {
                Change("add", "names", extra, "", true, "m1"),
                Change("compact", "projects", "Two shared checks", "n1", false, "n2")
            };
        });
        await guide.ReviewAsync(model, ["One", "Two", "Three"], default);
        Assert.Contains(extra, Texts(guide));
        Assert.Equal("Two shared checks", Texts(guide)[0]);
        Assert.Equal(14, guide.Notes.Count);
        Assert.Contains(notices, n => n.Contains("shortened"));
        var before = guide.Text;
        Assert.NotNull(guide.FromAgent("compact", "projects", "Both", "Two shared checks", "global", ["Missing"]));
        Assert.Equal(before, guide.Text);
        Assert.Null(guide.FromAgent("compact", "projects", "Both", "Two shared checks", "global", [Texts(guide)[1]]));
        Assert.Equal(13, guide.Notes.Count);
    }

    [Fact]
    public async Task FullReviewReportsFailureAndKeepsEvidenceForRetry()
    {
        var (guide, _) = Open();
        for (var i = 0; i < 14; i++)
            Assert.Null(guide.FromAgent("add", "projects", $"{i} " + new string('a', 280), "", "global"));
        guide.Heard("New evidence", "test");
        var notices = new List<string>();
        guide.Notice += notices.Add;
        var before = guide.Text;
        await guide.ReviewAsync(new Model(_ => new[] { Change("add", "names", new string('x', 160), "", true, "m1") }), [], default);
        Assert.Contains("could not be saved", guide.LastReview.Result);
        Assert.Contains(guide.LastReview.Result, notices);
        Assert.Equal(before, guide.Text);
        Assert.False(ReadJournal().Single().Reviewed);
    }

    private List<GuideMessage> ReadJournal() => JsonSerializer.Deserialize<List<GuideMessage>>(
        File.ReadAllText(Path.Combine(_folder.FullName, "guide-messages.json")))!;

    [Fact]
    public async Task UnseenJournalEntriesStayNewWhenTheReviewBudgetRunsOut()
    {
        var (guide, _) = Open();
        for (var i = 0; i < 20; i++) guide.Heard($"{i} " + new string('a', 950), "test");
        var model = new Model(_ => Array.Empty<object>());
        await guide.ReviewAsync(model, [], default);
        Assert.Equal(16, ReadJournal().Count(m => m.Reviewed));
        Assert.False(ReadJournal()[0].Reviewed);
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
    public void JournalMakesRoomFromReviewedMessagesFirstThenWarns()
    {
        var (guide, _) = Open();
        var journal = Enumerable.Range(0, 300).Select(i => new GuideMessage($"Message {i}", _clock.Now.UtcDateTime, Reviewed: i == 1));
        File.WriteAllText(Path.Combine(_folder.FullName, "guide-messages.json"), JsonSerializer.Serialize(journal));
        var notices = new List<string>();
        guide.Notice += notices.Add;
        guide.Heard("New", "test");
        Assert.Empty(notices);
        Assert.Equal("Message 0", ReadJournal()[0].Text);
        guide.Heard("Newer", "test");
        Assert.Contains("journal is full", Assert.Single(notices));
        Assert.Equal(300, ReadJournal().Count);
    }

    [Fact]
    public void FullNotesTakeNoMore()
    {
        var (guide, _) = Open();
        string? refused = null;
        for (var i = 0; refused == null; i++) refused = guide.FromAgent("add", "projects", $"{i} " + new string('a', 290), "", "global");
        Assert.Contains("full", refused);
        Assert.True(guide.Notes.Sum(n => n.Text.Length) <= UserGuide.LearnedLimit);
    }

    [Fact]
    public void EditsInTheFileAndInTheSettingsAreBothKept()
    {
        var (guide, _) = Open();
        guide.FromAgent("add", "projects", "First", "", "global");
        guide.FromAgent("add", "projects", "Second", "", "global");
        var started = guide.Text;
        // The chat notes something, and the user removes a line in an editor, while the settings are open.
        guide.FromAgent("add", "projects", "Third", "", "global");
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

    [Fact]
    public async Task TheReviewRunsOnceADayAndSavesOnlyWhatIsSupported()
    {
        var (guide, _) = Open();
        guide.Save(guide.Text.Replace("<!-- /skyreach", "### Names and terms\n- Written by hand\n<!-- /skyreach"), guide.Text);
        guide.FromAgent("add", "projects", "Use shared lint checks", "", "global");
        guide.Heard("From now on use lint and test checks", "codex");
        guide.Heard("Let Claude Code fix the login page of the website", "codex");
        guide.Heard("Let Claude Code change the website's logo", "codex");
        guide.Heard("The cdk: ABCD-1234 is for you", "codex");
        var model = new Model(_ => new[]
        {
            Change("replace", "projects", "Use shared lint and test checks", "n1", true, "m1"),
            Change("add", "projects", "Website releases follow shared checks", "", false, "m2", "m3"),
            Change("add", "preferences", "Likes logos", "", false, "m3"),
            Change("add", "preferences", "Invented", "", true, "m9"),
            Change("add", "preferences", "The password is hunter2", "", true, "m1"),
            Change("remove", note: "n2", stated: true, evidence: "m1"),
            Change("add", "recent", "Login page of the website", "", false, "m2")
        });
        Assert.True(guide.ReviewIsDue);
        await guide.ReviewAsync(model, [], default);
        Assert.Equal(["Use shared lint and test checks", "Website releases follow shared checks", "Written by hand", "2026-12-25: Login page of the website"], Texts(guide));
        Assert.Equal("user", model.Asked[0].Items("notes").Last().Str("by"));
        Assert.DoesNotContain("ABCD-1234", model.Asked[0].GetRawText() + File.ReadAllText(Path.Combine(_folder.FullName, "guide-messages.json")));
        Assert.Equal((UserGuide.FromReview, "The notes were updated."), (guide.History[0].Source, guide.LastReview.Result));

        // The same day, also after a restart, nothing runs again.
        guide = Open().Guide;
        Assert.False(guide.ReviewIsDue);
        await guide.ReviewAsync(model, [], default);
        Assert.Single(model.Asked);

        // What the user takes back stays away, and messages that were seen before are no reason by themselves.
        Assert.True(guide.Undo());
        Assert.Equal(["Use shared lint checks", "Written by hand"], Texts(guide));
        _clock.Now += TimeSpan.FromDays(1);
        Assert.True(guide.ReviewIsDue);
        for (var i = 0; i < 3; i++) guide.Heard($"Something new {i}", "claude");
        model = new Model(_ => new[]
        {
            Change("add", "projects", "website releases follow shared checks.", "", true, "m5"),
            Change("add", "names", "Only from before", "", true, "m1", "m2"),
            Change("add", "names", "Old and new", "", false, "m1", "m6")
        });
        await guide.ReviewAsync(model, ["Not needed any more"], default);
        Assert.Contains("Website releases follow shared checks", model.Asked[0].Prop("removed").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([true, true, true, true, false, false, false], model.Asked[0].Items("messages").Select(m => m.Bool("seen_before")));
        Assert.Equal(["Use shared lint checks", "Written by hand", "Old and new"], Texts(guide));
    }

    [Fact]
    public async Task TheFirstReviewStartsWithTheOpenChatAndAFailedOneIsTriedAgain()
    {
        var (guide, store) = Open();
        var broken = new Model(_ => throw new InvalidOperationException("offline"));
        await guide.ReviewAsync(broken, ["Only one"], default);
        Assert.Empty(broken.Asked);
        Assert.True(guide.ReviewIsDue);
        await guide.ReviewAsync(broken, ["One", "Two", "Three"], default);
        Assert.True(guide.ReviewIsDue);
        Assert.Contains("tries again", guide.LastReview.Result);
        var strange = new Model(_ => "nonsense");
        await guide.ReviewAsync(strange, ["One", "Two", "Three"], default);
        Assert.True(guide.ReviewIsDue);
        // The user turns learning off while the model works.
        var late = new Model(_ => { store.Settings.LearnPreferences = false; return new[] { Change("add", "names", "Too late", "", true, "m1") }; });
        await guide.ReviewAsync(late, ["One", "Two", "Three"], default);
        Assert.Empty(guide.Notes);
        guide.Heard("Not kept", "codex");
        guide.ForgetMessages();
        Assert.False(File.Exists(Path.Combine(_folder.FullName, "guide-messages.json")));
        store.Settings.LearnPreferences = true;
        await guide.ReviewAsync(new Model(_ => Array.Empty<object>()), ["One", "Two", "Three"], default);
        Assert.Equal("Nothing needed to change.", guide.LastReview.Result);
        Assert.False(guide.ReviewIsDue);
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
