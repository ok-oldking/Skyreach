namespace Skyreach.Core.Voice;

/// <summary>
/// Follows a speaker through a text by the words heard so far. Numbers and symbols can be spoken differently
/// from how they are written, so a word that is not found nearby is skipped until a later one matches.
/// </summary>
internal sealed class SpokenPosition(string text)
{
    private const int Nearby = 8;
    private readonly List<int> _indexes = Enumerable.Range(0, text.Length).Where(i => char.IsLetterOrDigit(text[i])).ToList();
    private readonly string _letters = Letters(text);
    private int _position;
    private int _missed;

    private static string Letters(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>Characters of the original text spoken so far.</summary>
    public int Characters => _position == 0 ? 0 : _indexes[_position - 1] + 1;

    public void Advance(string words)
    {
        foreach (var word in words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Letters))
        {
            if (word.Length == 0) continue;
            // Look further ahead the more unmatched speech there was.
            var room = Math.Min(_letters.Length - _position, word.Length + Nearby + 2 * _missed);
            var found = _letters.IndexOf(word, _position, room, StringComparison.Ordinal);
            if (found < 0) { _missed += word.Length; continue; }
            _position = found + word.Length;
            _missed = 0;
        }
    }
}
