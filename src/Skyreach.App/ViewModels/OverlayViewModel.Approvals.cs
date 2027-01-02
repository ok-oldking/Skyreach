using Skyreach.Core.Chat;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    private int _playbackStarts;
    internal readonly record struct ApprovalSpeech(string? Session, AgentTasks.CommandFocus Focus, int Playback, bool Playing);

    // Take the target when recording starts, before either transcription or delivery of another report.
    internal ApprovalSpeech BeginApprovalSpeech(bool phonePlaying = false)
    {
        var focus = _host.Agents.CaptureCommand();
        // With another request beside it, nobody can tell which one the words are about.
        if (focus.Only is { } prompt && (_permissions.Count != 1 || !ReferenceEquals(_permissions[0].Report, prompt))) focus = default;
        return new(Session?.Id, focus, _playbackStarts, phonePlaying || IsReading || _host.Voice.IsPlaying);
    }

    // Only invoked by final microphone results, never by streaming captions, incoming chat text or playback.
    internal bool TrySpokenDecision(ApprovalSpeech start, string? text, bool phonePlaying = false, HeardSpeech? phoneSpeech = null)
    {
        var words = text?.Trim().TrimEnd('。', '！', '.', '!').TrimEnd();
        bool? allow = words?.ToLowerInvariant() switch
        {
            "通过审批" or "approve once" => true,
            "拒绝审批" or "deny approval" => false,
            _ => null
        };
        if (allow == null) return false;
        if (start.Session == null || start.Session != Session?.Id || InSetup || _stopping) return true;
        // The general echo filter deliberately lets short repetitions through. These particular ones can grant access.
        bool Recent(string spoken, DateTime at) => DateTime.UtcNow - at < OwnSpeechMemory &&
            spoken.Contains(words!, StringComparison.OrdinalIgnoreCase);
        if (start.Playing || phonePlaying || start.Playback != _playbackStarts || IsReading || _host.Voice.IsPlaying ||
            _ownSpeech is { } own && Recent(own.Text, own.Time) || phoneSpeech != null && Recent(phoneSpeech.Text, phoneSpeech.Time))
        {
            SetStatus(T("Playback may have been heard. Use the buttons or speak again after playback."));
            return true;
        }
        SetStatus(_host.Agents.AnswerSpokenCommand(start.Focus, allow.Value));
        return true;
    }

    // Resolve local instructions before sending direct audio. The same transcript supplies the caption.
    internal Task<string?> InputTranscriptAsync(byte[] audio) =>
        (Transcriber ?? _host.CaptionAsync)(new VoiceCaption(audio, ""), CaptionToken);
}
