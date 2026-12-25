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
public sealed class UserGuide
{
    public const string FileName = "AGENTS.md";
    public const string FromUser = "you", FromChat = "chat", FromReview = "review", FromUpgrade = "upgrade", FromExpiry = "expiry";
    internal const int LearnedLimit = 4_000, RecentLimit = 8, HistoryLimit = 30, FewestMessages = 3;
    private const int JournalLimit = 300, MessageLimit = 1_000, DroppedLimit = 40;
    private static readonly TimeSpan JournalFor = TimeSpan.FromDays(7), RecentFor = TimeSpan.FromDays(14);

    private sealed record Entry(DateTime Time, string Source, string Before);
    private sealed class State
    {
        public DateOnly? Reviewed { get; set; }
        public DateTime? Tried { get; set; }
        public string Result { get; set; } = "";
        /// <summary>The text that Skyreach saw last. Another one in the file means that somebody else changed it.</summary>
        public string? Known { get; set; }
        /// <summary>The notes that the user wrote. The review leaves them alone.</summary>
        public List<string> ByUser { get; set; } = [];
        /// <summary>What the user took out. It must not come back by itself.</summary>
        public List<string> Dropped { get; set; } = [];
        /// <summary>Newest first. Each one has the text from before it.</summary>
        public List<Entry> History { get; set; } = [];
    }

    private readonly SettingsStore _store;
    private readonly TimeProvider _clock;
    private readonly string _folder;
    private readonly State _state;
    private AppSettings S => _store.Settings;
    private string Language => Localizer.Resolve(S.Language);
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
    private string StateFile => System.IO.Path.Combine(_folder, "guide.json");
    private string JournalFile => System.IO.Path.Combine(_folder, "guide-messages.json");

    public string Path { get; }
    /// <summary>The whole file, with \n as line ends.</summary>
    public string Text { get; private set; } = "";
    /// <summary>The file could not be read or written.</summary>
    public bool Failed { get; private set; }
    /// <summary>The text or the state of the review changed. True when the open chat should get it with the next message.</summary>
    public event Action<bool>? Changed;

    public UserGuide(SettingsStore store, TimeProvider? clock = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
        _folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(store.Path))!;
        Path = System.IO.Path.Combine(_folder, FileName);
        _state = SavedFile.Read<State>(StateFile) ?? new();
        Load();
        Migrate();
        Expire();
    }

    private GuideDocument Document => GuideDocument.Parse(Text);

    private void Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                Text = File.ReadAllText(Path).TrimStart('\uFEFF').ReplaceLineEndings("\n");
                if (_state.Known is { } known && known != Text) NoteUserEdit(known, Text);
                _state.Known = Text;
                SaveState();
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
        Log.Warning($"Could not read or write {FileName} ({error.GetType().Name}: {error.Message}).");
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

    private void SaveState() => SavedFile.Write(StateFile, _state);

    private void Remember(string source, string before)
    {
        _state.History.Insert(0, new(Now, source, before));
        if (_state.History.Count > HistoryLimit) _state.History.RemoveRange(HistoryLimit, _state.History.Count - HistoryLimit);
    }

    /// <summary>The user changed the text, here or in an editor.</summary>
    private void NoteUserEdit(string before, string after)
    {
        var (old, now) = (GuideDocument.Parse(before), GuideDocument.Parse(after));
        foreach (var note in now.Notes.Except(old.Notes))
        {
            _state.ByUser.Add(GuideNote.Key(note.Text));
            _state.Dropped.Remove(GuideNote.Key(note.Text));
        }
        foreach (var note in old.Notes.Where(o => now.Notes.All(n => n.Text != o.Text))) Drop(note);
        Remember(FromUser, before);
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

    private void Expire()
    {
        if (Failed) return;
        var document = Document;
        var oldest = Today.AddDays(-(int)RecentFor.TotalDays);
        var kept = document.Notes.Where(n => n.Section != GuideSection.Recent || Day(n.Text) is not { } day || day >= oldest).ToList();
        if (kept.Count < document.Notes.Count) Apply(document.With(kept), FromExpiry, deliver: true);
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
        var learned = S.LearnPreferences ? document.Learned(Language) : "";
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

    private GuideNote Dated(GuideNote note) => note.Section == GuideSection.Recent && Day(note.Text) == null ? note with { Text = $"{Today:yyyy-MM-dd}: {note.Text}" } : note;

    /// <summary>Add a note, or say why not. The oldest line about recent work makes room for a new one.</summary>
    private static string? Add(List<GuideNote> notes, GuideNote note, int at = -1)
    {
        if (notes.Any(n => GuideNote.Key(n.Text) == GuideNote.Key(note.Text))) return "This is already saved.";
        if (notes.Sum(n => n.Text.Length) + note.Text.Length > LearnedLimit) return "The notes are full. Replace or forget one that matters less.";
        if (at >= 0) notes.Insert(at, note);
        else notes.Add(note);
        if (notes.Where(n => n.Section == GuideSection.Recent).ToList() is { Count: > RecentLimit } recent) notes.Remove(recent.MinBy(n => Day(n.Text) ?? DateOnly.MaxValue)!);
        return null;
    }

    /// <summary>A change that the chat makes because of something the user said.</summary>
    /// <param name="note">The note to replace or forget, as it is saved.</param>
    /// <returns>Null when it was saved, or the reason why not.</returns>
    public string? FromAgent(string action, string section, string text, string note)
    {
        if (!S.LearnPreferences) return "The user turned learning off (learn_preferences). Turn it on first, if they want that.";
        Reload();
        if (Failed) return $"{FileName} cannot be read or written now.";
        if (action == "undo") return Undo() ? null : "There is nothing to undo.";
        var document = Document;
        var notes = document.Notes.ToList();
        var at = -1;
        if (action is "replace" or "forget")
        {
            at = notes.FindIndex(n => GuideNote.Key(n.Text) == GuideNote.Key(note));
            if (at < 0) return "There is no such note. Give it exactly as the list has it.";
            var old = notes[at];
            notes.RemoveAt(at);
            if (action == "forget")
            {
                Drop(old);
                return Apply(document.With(notes), FromChat, deliver: false) ? null : $"{FileName} cannot be written now.";
            }
        }
        else if (action != "add") return "The actions are add, replace, forget and undo.";
        text = text.Trim();
        if (GuideDocument.Section(section) is not { } kind) return $"The sections are {string.Join(", ", GuideDocument.SectionIds)}.";
        if (Problem(text) is { } problem) return problem;
        if (Add(notes, Dated(new(kind, text)), at) is { } refused) return refused;
        _state.Dropped.Remove(GuideNote.Key(text));
        return Apply(document.With(notes), FromChat, deliver: false) ? null : $"{FileName} cannot be written now.";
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
        if (text == Text) return true;
        var before = Text;
        try { Write(text); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fail(error);
            Changed?.Invoke(false);
            return false;
        }
        NoteUserEdit(before, Text);
        SaveState();
        Changed?.Invoke(true);
        return true;
    }

    /// <summary>What changed, newest first.</summary>
    public IReadOnlyList<GuideChange> History
    {
        get
        {
            var changes = new List<GuideChange>();
            var after = Document;
            foreach (var entry in _state.History)
            {
                var before = GuideDocument.Parse(entry.Before);
                changes.Add(new(entry.Time, entry.Source, after.Notes.Except(before.Notes).Select(n => n.Text).ToList(),
                    before.Notes.Except(after.Notes).Select(n => n.Text).ToList(), !before.SameOwn(after)));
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
        var (now, before) = (Document, GuideDocument.Parse(last.Before));
        try { Write(last.Before); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fail(error);
            Changed?.Invoke(false);
            return false;
        }
        _state.History.RemoveAt(0);
        foreach (var note in now.Notes.Except(before.Notes)) Drop(note);
        foreach (var note in before.Notes.Except(now.Notes))
        {
            _state.Dropped.Remove(GuideNote.Key(note.Text));
            // Undoing one's own deletion is a wish to keep it.
            if (last.Source == FromUser) _state.ByUser.Add(GuideNote.Key(note.Text));
        }
        SaveState();
        Changed?.Invoke(true);
        return true;
    }

    // The daily review

    /// <summary>When the last review ran or was tried, and what came of it.</summary>
    public (DateTime? Time, string Result) LastReview => (_state.Tried, _state.Result);

    /// <summary>Keep a message of the user for the next review. Only on this PC, and for a week.</summary>
    public void Heard(string text, string agent)
    {
        text = text.Trim();
        if (!S.LearnPreferences || text.Length == 0) return;
        if (text.Length > MessageLimit) text = text[..MessageLimit];
        // A password that the user typed for some task has no business in a second file.
        text = GuideReview.Secret().Replace(text, "…");
        var journal = Journal();
        journal.Add(new(text, Now, agent));
        SavedFile.Write(JournalFile, journal.TakeLast(JournalLimit).ToList());
    }

    private List<GuideMessage> Journal() => (SavedFile.Read<List<GuideMessage>>(JournalFile) ?? []).Where(m => m?.Text != null && m.Time > Now - JournalFor).ToList();

    /// <summary>Learning was turned off, so nothing stays behind for it.</summary>
    public void ForgetMessages()
    {
        try { File.Delete(JournalFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not delete the messages kept for the review ({error.GetType().Name})."); }
    }

    /// <summary>No review was completed today. One that failed is tried again at the next start.</summary>
    public bool ReviewIsDue => S.LearnPreferences && !Failed && _state.Reviewed != Today;

    /// <summary>Let a model go through the new messages of the user once, and save what it learned.</summary>
    /// <param name="chat">What the user said in the open chat. Only the first review ever needs it, because nothing was kept before.</param>
    public async Task ReviewAsync(IPrivateModel model, IReadOnlyList<string> chat, CancellationToken token)
    {
        if (!ReviewIsDue) return;
        Reload();
        var journal = Journal();
        var all = journal.ToList();
        if (_state.Reviewed == null)
        {
            var known = journal.Select(m => m.Text).ToHashSet();
            all.InsertRange(0, chat.Select(t => t.Trim()).Where(t => t.Length > 0)
                .Select(t => GuideReview.Secret().Replace(t.Length > MessageLimit ? t[..MessageLimit] : t, "…")).Where(t => !known.Contains(t)).Select(t => new GuideMessage(t)));
        }
        if (all.Count(m => !m.Reviewed) < FewestMessages)
        {
            // They wait for the next day, together with what comes until then.
            Finish(_state.Reviewed == null ? null : Today, "Too little was new.");
            return;
        }
        var messages = GuideReview.Select(all);
        var notes = Document.Notes.Select(n => (Note: n, ByUser: _state.ByUser.Contains(GuideNote.Key(n.Text)))).ToList();
        Log.Info($"Review of the notes started messages={messages.Count(m => !m.Reviewed)} notes={notes.Count}");
        List<GuideReview.Change> changes;
        try
        {
            var answer = await model.AskAsync(GuideReview.Question(_clock.GetLocalNow().DateTime, Document.Own, notes, _state.Dropped, messages), token);
            changes = GuideReview.Read(answer, notes, messages, _state.Dropped);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log.Warning($"The review of the notes failed ({error.GetType().Name}).");
            Finish(null, UserErrors.IsLimit(error.Message) ? error.Message : "The review did not work. Skyreach tries again at the next start.");
            return;
        }
        // The user may have edited the file or turned learning off while the model worked.
        if (!S.LearnPreferences) return;
        Reload();
        var document = Document;
        var now = document.Notes.ToList();
        foreach (var change in changes.OrderBy(c => c.New != null))
        {
            var at = change.Old == null ? -1 : now.IndexOf(change.Old);
            if (change.Old != null && at < 0) continue;
            if (at >= 0) now.RemoveAt(at);
            if (change.New != null && Add(now, Dated(change.New), at) != null && at >= 0) now.Insert(at, change.Old!);
        }
        var before = document.Notes;
        if (Failed || !Apply(document.With(now), FromReview, deliver: true))
        {
            Finish(null, "The review did not work. Skyreach tries again at the next start.");
            return;
        }
        Log.Info($"Review of the notes completed proposed={changes.Count} added={now.Except(before).Count()} removed={before.Except(now).Count()}");
        // What was said meanwhile stays new.
        var seen = journal.ToHashSet();
        SavedFile.Write(JournalFile, Journal().Select(m => seen.Contains(m) ? m with { Reviewed = true } : m).ToList());
        Finish(Today, now.SequenceEqual(before) ? "Nothing needed to change." : "The notes were updated.");
    }

    private void Finish(DateOnly? completed, string result)
    {
        if (completed != null) _state.Reviewed = completed;
        (_state.Tried, _state.Result) = (Now, result);
        SaveState();
        Changed?.Invoke(false);
    }
}
