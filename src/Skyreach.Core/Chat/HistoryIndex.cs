using System.Text;

namespace Skyreach.Core.Chat;

/// <summary>Disposable text index for one session. Positions belong to this session only.
/// The provider supplies immutable snapshots. An append or correction replaces just the changed suffix.</summary>
internal sealed class HistoryIndex(ConversationPart part, string scope)
{
    internal sealed record Entry(string Ref, DateTime? At, string Author, string Text, string Normal, string Turn, int Position)
    {
        public (string, DateTime?, string) Identity => (Author, At, Text);
    }

    private readonly Dictionary<uint, HashSet<int>> _pairs = [];
    private readonly Dictionary<string, int> _positions = [];
    private readonly List<Entry> _rows = [];
    private WeakReference<IReadOnlyList<PastMessage>>? _snapshot;
    private bool _current;
    internal ConversationPart Part => part;
    internal IReadOnlyList<Entry> Rows => _rows;
    internal int Position(string reference) => _positions.GetValueOrDefault(reference, -1);
    internal int Indexed { get; private set; }

    private static IEnumerable<uint> Pairs(string text)
    {
        for (var i = 1; i < text.Length; i++)
            yield return ((uint)text[i - 1] << 16) | text[i];
    }

    private static string Visible(ChatMessage m) => m.Attachments.Count == 0 ? m.Text
        : (m.Text + "\n[attached: " + string.Join(", ", m.Attachments.Select(a => a.Name)) + "]").Trim();

    internal void Update(IReadOnlyList<PastMessage> messages, bool current, CancellationToken token)
    {
        if (_current == current && _snapshot != null && _snapshot.TryGetTarget(out var previous) && ReferenceEquals(previous, messages)) return;
        _snapshot = null;
        var count = messages.Count;
        if (current)
        {
            for (var i = count - 1; i >= 0; i--)
                if (!messages[i].Message.IsReply)
                {
                    while (i > 0 && messages[i - 1].Turn == messages[i].Turn) i--;
                    count = i;
                    break;
                }
        }
        var keep = 0;
        while (keep < count && keep < _rows.Count)
        {
            var (turn, at, message) = messages[keep];
            var old = _rows[keep];
            if (old.Turn != turn || old.At != at || old.Author != message.Author || old.Text != Visible(message)) break;
            keep++;
        }
        while (_rows.Count > keep)
        {
            var row = _rows[^1];
            foreach (var key in Pairs(row.Normal))
                if (_pairs.TryGetValue(key, out var bucket) && bucket.Remove(row.Position) && bucket.Count == 0) _pairs.Remove(key);
            _positions.Remove(row.Ref);
            _rows.RemoveAt(row.Position);
        }
        for (var i = keep; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var m = messages[i];
            var text = Visible(m.Message);
            var normal = Simple(text);
            var reference = $"{part.Number}-{scope}-{i}-{m.Key}";
            _positions.Add(reference, i);
            _rows.Add(new(reference, m.At, m.Message.Author, text, normal, m.Turn, i));
            foreach (var key in Pairs(normal))
            {
                if (!_pairs.TryGetValue(key, out var bucket)) _pairs.Add(key, bucket = []);
                bucket.Add(i);
            }
            Indexed++;
        }
        _snapshot = new(messages);
        _current = current;
    }

    internal static string Simple(string text)
    {
        try { text = text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { }
        return string.Join(' ', text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // Short Han runs and Latin identifiers often touch, e.g. 数据库SQLite.
    internal static IEnumerable<string> Pieces(string word)
    {
        for (var start = 0; start < word.Length;)
        {
            var han = Han(word[start]);
            var end = start + 1;
            while (end < word.Length && Han(word[end]) == han) end++;
            if (!han || end - start <= 2) yield return word[start..end];
            else for (var i = start; i < end - 1; i++) yield return word.Substring(i, 2);
            start = end;
        }
        static bool Han(char c) => c is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
    }

    private IEnumerable<int> Candidates(string word)
    {
        HashSet<int>? smallest = null;
        foreach (var pair in Pairs(word))
        {
            if (!_pairs.TryGetValue(pair, out var bucket)) return [];
            if (smallest == null || bucket.Count < smallest.Count) smallest = bucket;
        }
        return smallest ?? Enumerable.Range(0, _rows.Count);
    }

    internal IEnumerable<(Entry Row, int Score)> Find(string[] words, bool loose, CancellationToken token)
    {
        var phrase = string.Join(' ', words);
        var positions = words.Length == 0 ? Enumerable.Range(0, _rows.Count)
            : loose ? words.SelectMany(Candidates).Distinct()
            : words.Select(Candidates).MinBy(set => set.TryGetNonEnumeratedCount(out var n) ? n : int.MaxValue)!;
        foreach (var pos in positions)
        {
            token.ThrowIfCancellationRequested();
            var row = _rows[pos];
            if (words.Length == 0) { yield return (row, 0); continue; }
            var hits = 0;
            var boundaries = 0;
            foreach (var word in words)
            {
                var at = row.Normal.IndexOf(word, StringComparison.Ordinal);
                if (at < 0) continue;
                hits++;
                var end = at + word.Length;
                if ((at == 0 || !char.IsAsciiLetterOrDigit(row.Normal[at - 1])) &&
                    (end == row.Normal.Length || !char.IsAsciiLetterOrDigit(row.Normal[end]))) boundaries++;
            }
            if (loose ? hits * 2 < words.Length : hits < words.Length) continue;
            var score = hits * 10 + boundaries * 2;
            if (row.Normal == phrase) score += 6;
            else if (!loose && row.Normal.Contains(phrase, StringComparison.Ordinal)) score += 3;
            yield return (row, score);
        }
    }
}
