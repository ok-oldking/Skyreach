using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    private sealed class JoiningVoice(ChatRequest request)
    {
        public readonly string? Original = request.OggOpus == null ? request.Text : request.Transcript?.Trim();
        public string? Correction;
    }
    private readonly Dictionary<string, JoiningVoice> _joining = [];

    // A call can finish after the next message joined. Only consider the current reply's voice IDs.
    private void CorrectVoice(string id, string words)
    {
        if (!IsReplyPending || _stopping || _ignored || string.IsNullOrWhiteSpace(words)) return;
        if (_joining.TryGetValue(id, out var joining))
        {
            if (words != joining.Original) joining.Correction ??= words;
            return;
        }
        if (id == _voiceId)
        {
            if (OriginalPrompt != null || PromptIsReport) return;
            var current = CurrentQuestion();
            var updated = Apply(current, _typedWithAudio, words);
            if (updated == current) return;
            LocalCaption = null;
            Prompt = updated.Text;
            OriginalPrompt = updated.OriginalText;
            if (_phoneQuestion == null) SpokenMessageShown?.Invoke(false);
            return;
        }
        for (var before = _steeredFrom; before != null; before = before.Before)
        {
            if (before.VoiceId != id || before.HistoryCount >= History.Count) continue;
            var message = History[before.HistoryCount];
            var updated = Apply(message, before.TypedWithAudio, words);
            if (updated != message) History[before.HistoryCount] = updated;
            return;
        }
    }

    private static ChatMessage Apply(ChatMessage message, string? typed, string words)
    {
        if (!message.IsUser || message.OriginalText != null) return message;
        if (typed == null) return message.Correct(words);
        var text = ChatRequest.VoicePrompt(typed, words);
        // A placeholder for raw audio is not a recognition that the user can inspect.
        return message.Text == ChatRequest.VoicePrompt(typed) ? message with { Text = text } : message.Correct(text);
    }
}
