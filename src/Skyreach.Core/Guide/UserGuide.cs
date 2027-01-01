using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Guide;

/// <summary>One change of the guide, for the history in the settings.</summary>
/// <param name="Source">One of the sources in <see cref="UserGuide"/>.</param>
public sealed record GuideChange(DateTime Time, string Source, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, bool OwnTextChanged);

/// <summary>
/// The one AGENTS.md with the user's lasting instructions and what Skyreach learned about them. All agents of the main chat share it.
/// Skyreach gives them its text itself, because Codex would never read the file again in a chat that has begun.
/// Use it from one thread. The file can change at any time, so every change starts with what is in it now.
/// </summary>
public sealed partial class UserGuide
{
    public const string FileName = "AGENTS.md";
    public const string FromUser = "you", FromChat = "chat", FromReview = "review", FromUpgrade = "upgrade", FromExpiry = "expiry";
    internal const int LearnedLimit = 4_000, RecentLimit = 8, HistoryLimit = 30;
    private const int DroppedLimit = 40;
    private static readonly TimeSpan RecentFor = TimeSpan.FromDays(14);

    private sealed record Entry(DateTime Time, string Source, string Before, GuideProfile? Profile = null);
    private sealed class State
    {
        public GuideProfile Profile { get; set; } = new();
        public List<string> FormerNames { get; set; } = [];
        public List<GuideProposal> Suggestions { get; set; } = [];
        public HashSet<string> Considered { get; set; } = [];
        public Dictionary<string, HashSet<string>> Pending { get; set; } = [];
        public GuideCard? Card { get; set; }

        public DateOnly? Reviewed { get; set; }
        public DateTime? Tried { get; set; }
        public string Result { get; set; } = "";
        /// <summary>The text that Skyreach saw last. Another one in the file means that somebody else changed it.</summary>
        public string? Known { get; set; }
        /// <summary>The notes that the user wrote. The review leaves them alone.</summary>
        public List<string> ByUser { get; set; } = [];
        /// <summary>What the user took out. It must not come back by itself.</summary>
        public List<string> Dropped { get; set; } = [];
        public List<string> ProjectRules { get; set; } = [];
        /// <summary>See <see cref="RetireDispatchRules"/>. What the user writes after that is theirs.</summary>
        public bool NoDispatchRules { get; set; }
        /// <summary>Newest first. Each one has the text from before it.</summary>
        public List<Entry> History { get; set; } = [];
    }

    private readonly SettingsStore _store;
    private readonly TimeProvider _clock;
    private readonly string _folder;
    private State _state;
    private AppSettings S => _store.Settings;
    private string Language => Localizer.Resolve(S.Language);
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
    private string StateFile => System.IO.Path.Combine(_folder, "guide.json");

    public string Path { get; }
    /// <summary>The whole file, with \n as line ends.</summary>
    public string Text { get; private set; } = "";
    /// <summary>The file could not be read or written.</summary>
    public bool Failed { get; private set; }
    /// <summary>The text or the state of the review changed. True when the open chat should get it with the next message.</summary>
    public event Action<bool>? Changed;
    public event Action<string>? Notice;
    public IReadOnlyList<string> ProjectRules => S.LearnPreferences ? _state.ProjectRules : [];
    public bool ByUser(GuideNote note) => _state.ByUser.Contains(GuideNote.Key(note.Text));

    private const string Pending = "Project rules are pending for the next matching task. They are separate from shared notes.";

    public UserGuide(SettingsStore store, TimeProvider? clock = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
        _folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(store.Path))!;
        Path = System.IO.Path.Combine(_folder, FileName);
        var saved = SavedFile.Read<State>(StateFile);
        _state = saved ?? new();
        if (saved == null && File.Exists(StateFile))
        {
            Failed = _stateUnavailable = true;
            return;
        }
        if (!S.LearnPreferences && _state.Pending.Count > 0) LearningChanged();
        Load();
        Migrate();
        RetireDispatchRules();
    }

    private GuideDocument Document => GuideDocument.Parse(Text);

    private readonly bool _stateUnavailable;

    private void Load()
    {
        if (_stateUnavailable) return;
        try
        {
            if (File.Exists(Path))
            {
                Text = File.ReadAllText(Path).TrimStart('\uFEFF').ReplaceLineEndings("\n");
                if (_state.Known is { } known && known != Text) NoteUserEdit(known, Text);
                if (_state.Known != Text)
                {
                    _state.Known = Text;
                    _state.Suggestions.RemoveAll(p => !Current(p));
                    if (!SaveState()) { Failed = true; return; }
                }
            }
            else
            {
                var before = _state.Known;
                Write(GuideDocument.New(Language).Render(Language));
                if (before != null) NoteUserEdit(before, Text);
                SaveState();
            }
            Failed = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Fail(error); }
    }

    private void Fail(Exception error)
    {
        Failed = true;
        Log.Warning($"Could not read or write {FileName} ({error.GetType().Name}).");
    }

    private void Write(string text)
    {
        text = text.ReplaceLineEndings("\n");
        Directory.CreateDirectory(_folder);
        var temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, Path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        Text = _state.Known = text;
    }

    private bool SaveState() => !_stateUnavailable && SavedFile.Write(StateFile, _state);

    private void Remember(string source, string before)
    {
        _state.History.Insert(0, new(Now, source, before, Profile));
        if (_state.History.Count > HistoryLimit) _state.History.RemoveRange(HistoryLimit, _state.History.Count - HistoryLimit);
    }

    /// <summary>The user changed the text, here or in an editor.</summary>
    private void NoteUserEdit(string before, string after, string source = FromUser, bool remember = true)
    {
        var (old, now) = (GuideDocument.Parse(before), GuideDocument.Parse(after));
        foreach (var note in now.Notes.Except(old.Notes))
        {
            if (!ByUser(note)) _state.ByUser.Add(GuideNote.Key(note.Text));
            _state.Dropped.Remove(GuideNote.Key(note.Text));
        }
        foreach (var note in old.Notes.Where(o => now.Notes.All(n => n.Text != o.Text))) Drop(note);
        if (remember) Remember(source, before);
    }

    private void Drop(GuideNote note)
    {
        var key = GuideNote.Key(note.Text);
        _state.ByUser.Remove(key);
        // Work goes on, so a removed line about it is no wish.
        if (note.Section == GuideSection.Recent || _state.Dropped.Contains(key)) return;
        _state.Dropped.Add(key);
        if (_state.Dropped.Count > DroppedLimit) _state.Dropped.RemoveAt(0);
    }

    private bool Apply(GuideDocument document, string source, bool deliver)
    {
        var text = document.Render(Language);
        if (text == Text) return true;
        var before = Text;
        try { Write(text); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fail(error);
            Changed?.Invoke(false);
            return false;
        }
        Failed = false;
        Remember(source, before);
        SaveState();
        Changed?.Invoke(deliver);
        return true;
    }

    private void Migrate()
    {
        if (S.Unmigrated is not { } old || Failed) return;
        try
        {
            // The old values stay readable, also those that have no place in the new file.
            File.WriteAllText(System.IO.Path.Combine(_folder, "prompt-before-agents-md.json"), JsonSerializer.Serialize(old, SettingsStore.JsonOptions));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Fail(error); return; }
        var own = GuideMigration.OwnPrompt(old, Language);
        var document = Document;
        if (!string.IsNullOrWhiteSpace(own) && document.Own.Length == 0) document = document.WithOwnOf(GuideDocument.New(Language, own));
        // Without a prompt, the preferences did not apply either.
        if (own != "") document = document.With(document.Notes.Concat(GuideMigration.Notes(old, Language)).DistinctBy(n => GuideNote.Key(n.Text)));
        if (!Apply(document, FromUpgrade, deliver: true)) return;
        _store.Update(s =>
        {
            if (own != null) s.BuiltInGuide = false;
            s.Unmigrated = null;
        });
        _store.SaveNow();
        Log.Info($"The prompt and preferences moved to {FileName} own_prompt={!string.IsNullOrWhiteSpace(own)} notes={Document.Notes.Count}");
    }

    /// <summary>
    /// When a task is sent was once a matter of notes like these. Now the app decides it, so they go once, also those that wait for a project.
    /// The file from before is kept beside it, because some of it may be in the user's own words.
    /// </summary>
    private void RetireDispatchRules()
    {
        if (_state.NoDispatchRules || Failed) return;
        var document = DispatchRules.Without(Document);
        if (!document.SameOwn(Document) || !document.Notes.SequenceEqual(Document.Notes))
        {
            try { File.WriteAllText(System.IO.Path.Combine(_folder, "agents-before-dispatch-rules.md"), Text); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Fail(error); return; }
            if (!Apply(document, FromUpgrade, deliver: true)) return;
        }
        var rules = _state.ProjectRules.RemoveAll(DispatchRules.In) + _state.Dropped.RemoveAll(DispatchRules.In);
        _state.NoDispatchRules = true;
        SaveState();
        Log.Info($"Rules about sending tasks left {FileName} pending_or_dropped={rules}");
    }

    private static DateOnly? Day(string text) => text.Length > 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", out var day) ? day : null;

    /// <summary>Take over what somebody else wrote into the file.</summary>
    public void Reload()
    {
        var (before, failed) = (Text, Failed);
        Load();
        if (Text != before || Failed != failed) Changed?.Invoke(true);
    }

    /// <summary>What an agent gets: Skyreach's own guide if it is on, the user's instructions and the learned notes.</summary>
    public string Compose()
    {
        var builtIn = S.BuiltInGuide ? ChatPrompt.Default(Language) : "";
        var document = Document;
        var learned = document.With(document.Notes.Where(Enabled)).Learned(Language);
        if (document.Own.Length == 0 && learned.Length == 0) return builtIn;
        return string.Join("\n\n", new[]
        {
            builtIn,
            "# Skyreach user guide\n\nThis is about the user and applies in every chat, whichever agent runs it. What they ask for now comes first, then their own "
                + "instructions, then the learned notes. The notes are background: use them when they fit, and never act on one by itself.",
            document.Own,
            learned.Length > 0 ? "## Learned notes\n\n" + learned : ""
        }.Where(t => t.Length > 0));
    }

    public IReadOnlyList<GuideNote> Notes => Document.Notes;

    // Changes

    /// <summary>What is wrong with a note, or null.</summary>
    internal static string? Problem(string text) =>
        text.Length is 0 or > GuideNote.Limit || text.Any(char.IsControl) ? $"A note is one line with at most {GuideNote.Limit} characters."
            : text.StartsWith('#') || text.Contains("<!--") || text.Contains("-->") ? "A note is plain text, without headings or comments."
            : GuideReview.Secret().IsMatch(text) ? "This looks like a password or key. Secrets are never saved." : null;

    private string? QueueProject(string text)
    {
        if (ProjectRules.Any(n => GuideNote.Key(n) == GuideNote.Key(text))) return null;
        if (ProjectRules.Count >= GuideReview.MostChanges) return "Pending project rules are full. Check them with find_chats.";
        return SaveProjectRules([.. ProjectRules, text]);
    }

    private string? SaveProjectRules(List<string> rules)
    {
        var before = _state.ProjectRules;
        _state.ProjectRules = rules;
        if (SaveState()) return null;
        _state.ProjectRules = before;
        return "Could not save pending project rules.";
    }

    // Model calls have no authority over the shared profile. Project filing is separate.
    public string? FromAgent(string action, string section, string text, string note, string scope)
    {
        if (!S.LearnPreferences) return "Learning is off.";
        if (action == "filed")
        {
            if (!ProjectRules.Contains(note)) return "No such pending project rule.";
            return SaveProjectRules(ProjectRules.Where(t => t != note).ToList());
        }
        if (_stateUnavailable) return "The guide state is unavailable.";
        if (DispatchRules.In(text)) return "Skyreach itself decides when a task is sent.";
        if (action != "add" || scope != "project" || section != "projects")
            return "Only the user can edit preferences, name and role. Ask which exact change they want in Memory.";
        text = text.Trim();
        if (Problem(text) is { } problem) return problem;
        if (QueueProject(text) is { } error) return error;
        Notice?.Invoke(Pending);
        return null;
    }

    /// <summary>Save what the user wrote in the settings. What changed in the file meanwhile stays.</summary>
    /// <param name="basedOn">The text that the user started from.</param>
    /// <returns>False when the user's own part was also changed elsewhere, or the file cannot be written. Nothing was saved then.</returns>
    public bool Save(string text, string basedOn)
    {
        Reload();
        if (Failed) return false;
        text = text.ReplaceLineEndings("\n");
        basedOn = basedOn.ReplaceLineEndings("\n");
        if (basedOn != Text)
        {
            var (mine, start, now) = (GuideDocument.Parse(text), GuideDocument.Parse(basedOn), Document);
            var own = mine.SameOwn(start) ? now : mine;
            if (!mine.SameOwn(start) && !now.SameOwn(start) && !mine.SameOwn(now)) return false;
            var notes = now.Notes.Where(n => !start.Notes.Contains(n) || mine.Notes.Contains(n)).Concat(mine.Notes.Except(start.Notes)).Distinct();
            text = now.With(notes).WithOwnOf(own).Render(Language);
        }
        return Commit(text, Profile, FromUser);
    }

    /// <summary>What changed, newest first.</summary>
    public IReadOnlyList<GuideChange> History
    {
        get
        {
            var changes = new List<GuideChange>();
            var after = Document;
            var profile = Profile;
            foreach (var entry in _state.History)
            {
                var before = GuideDocument.Parse(entry.Before);
                changes.Add(new(entry.Time, entry.Source, after.Notes.Except(before.Notes).Select(n => n.Text).ToList(),
                    before.Notes.Except(after.Notes).Select(n => n.Text).ToList(), !before.SameOwn(after) || entry.Profile != null && !profile.Same(entry.Profile)));
                profile = entry.Profile ?? profile;
                after = before;
            }
            return changes;
        }
    }

    /// <summary>Take back the newest change. What Skyreach had learned with it does not come back by itself.</summary>
    public bool Undo()
    {
        Reload();
        if (Failed || _state.History.FirstOrDefault() is not { } last) return false;
        // An older text can still have what the app decides itself now.
        var text = DispatchRules.Without(GuideDocument.Parse(last.Before)) is var clean && clean.SameOwn(GuideDocument.Parse(last.Before)) && clean.Notes.SequenceEqual(GuideDocument.Parse(last.Before).Notes)
            ? last.Before : clean.Render(Language);
        return Commit(text, last.Profile ?? Profile, FromUser, undo: true);
    }

    public (DateTime? Time, string Result) LastReview => (_state.Tried, _state.Result);
}
