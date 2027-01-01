using System.Security.Cryptography;
using System.Text;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Guide;

public sealed partial class UserGuide
{
    private bool _reviewing;
    private int _generation;
    private DateTime _retryAfter;
    private string? _unavailable;
    private static string Id(string words) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(words.Trim())));

    public void LearningChanged()
    {
        _generation++;
        _unavailable = null;
        if (S.LearnPreferences) return;
        _state.Pending.Clear();
        if (!SaveState()) { Failed = true; Changed?.Invoke(false); }
    }

    // Fingerprints authorize matching input in the open transcript, never a second copy of the words.
    public void Delivered(string conversation, IEnumerable<string> human)
    {
        if (!S.LearnPreferences || _stateUnavailable || conversation.Length == 0) return;
        var changed = false;
        foreach (var words in human)
        {
            if (words.Length is 0 or > 300 || GuideReview.Secret().IsMatch(words)) continue;
            if (!_state.Pending.TryGetValue(conversation, out var pending)) _state.Pending[conversation] = pending = [];
            changed |= pending.Add(Id(words));
        }
        if (changed)
        {
            _generation++;
            _unavailable = null;
            if (!SaveState()) { Failed = true; Changed?.Invoke(false); }
        }
    }

    public void ContextChanged()
    {
        _generation++;
        _unavailable = null;
    }

    public bool Due(string conversation) => conversation != _unavailable && !_reviewing && S.LearnPreferences && _state.Reviewed != Today && Now >= _retryAfter &&
        _state.Pending.TryGetValue(conversation, out var pending) && pending.Count > 0;

    // One pass over the active context. No provider turn, cache probe, tool access or transcript upload.
    public async Task ReviewAsync(string conversation, IEnumerable<string> context, Func<bool> idle, CancellationToken cancel = default)
    {
        if (!Due(conversation) || !idle()) return;
        _reviewing = true;
        var generation = _generation;
        var today = Today;
        try
        {
            Reload();
            if (Failed) { _retryAfter = Now.AddMinutes(5); return; }
            var pending = _state.Pending[conversation].ToHashSet();
            var input = context.Where(t => t.Length <= 300).ToArray();
            var before = Text;
            var profile = Profile;
            var findings = await Task.Run(() =>
            {
                var items = new List<GuideProposal>();
                foreach (var words in input)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (pending.Remove(Id(words)) && GuideReview.Extract(words) is { } item) items.Add(item);
                    if (pending.Count == 0) break;
                }
                return items;
            }, cancel);
            if (!idle() || cancel.IsCancellationRequested || generation != _generation || !S.LearnPreferences || Today != today) return;
            if (pending.Count == _state.Pending[conversation].Count) { _unavailable = conversation; return; }
            Reload();
            if (Failed || before != Text || !profile.Same(Profile)) return;
            var existing = Notes;
            var oldest = today.AddDays(-(int)RecentFor.TotalDays);
            var notes = existing.Where(n => !Automatic(n) || Day(n.Text) is not { } day || day >= oldest).ToList();
            var proposals = new List<GuideProposal>();
            var seen = new HashSet<string>();
            foreach (var item in findings)
            {
                if (item.Field == "recent")
                {
                    // Only a number and a fixed status can enter automatic material.
                    var subject = item.Old;
                    var old = notes.FirstOrDefault(n => n.Section == GuideSection.Recent && (n.Text == subject || n.Text.EndsWith(": " + subject, StringComparison.Ordinal)));
                    if (old != null && (!Automatic(old) || item.Value == "open")) continue;
                    if (old != null) notes.Remove(old);
                    if (item.Value == "open")
                    {
                        var line = $"{today:yyyy-MM-dd}: {subject}";
                        if (notes.Sum(n => n.Text.Length) + line.Length > LearnedLimit || notes.Count(n => n.Section == GuideSection.Recent) >= RecentLimit) continue;
                        notes.Add(new(GuideSection.Recent, line));
                    }
                    continue;
                }
                var proposal = item with { Old = item.Field switch { "name" => Profile.Name, "role" => Profile.Persona, _ => item.Old } };
                var id = Id(proposal.Field + "\n" + GuideNote.Key(proposal.Value));
                if (proposal.Field == "preference" && Problem(proposal.Value) != null ||
                    proposal.Field == "name" && !ValidName(proposal.Value) ||
                    !Current(proposal) || _state.Considered.Contains(id) || !seen.Add(id)) continue;
                proposals.Add(proposal);
            }
            var added = notes.Except(existing).Select(n => n.Text).ToArray();
            var removed = existing.Except(notes).Select(n => n.Text).ToArray();
            var changed = added.Length + removed.Length > 0;
            if (!idle() || cancel.IsCancellationRequested || generation != _generation || !S.LearnPreferences || today != Today || before != Text || !profile.Same(Profile)) return;
            if (!Commit(changed ? Document.With(notes).Render(Language) : Text, Profile, FromReview, update: () =>
            {
                if (pending.Count == 0) _state.Pending.Remove(conversation);
                else _state.Pending[conversation] = pending;
                _state.Reviewed = today;
                _state.Tried = Now;
                _state.Result = changed ? "The notes were updated." : proposals.Count > 0 ? "Review suggestions" : "Nothing needed to change.";
                _state.Considered.UnionWith(seen);
                _state.Suggestions.AddRange(proposals);
                _state.Card = changed || proposals.Count > 0 ? new(today, conversation, added, removed) : null;
            })) _retryAfter = Now.AddMinutes(5);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning($"Daily review failed ({error.GetType().Name}).");
            _retryAfter = Now.AddMinutes(5);
            Failed = true;
            Changed?.Invoke(false);
        }
        finally { _reviewing = false; }
    }
}
