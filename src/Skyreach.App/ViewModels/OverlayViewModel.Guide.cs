using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    internal bool ReviewsGuide { get; set; }
    private string _lastCardLabel = "";
    private string? _humanWords;
    private string GuideConversation => _line ?? _host.Provider.Id + "/" + (_chatId.Length > 0 ? _chatId : Session?.Id);
    public event Action? GuideRequested;
    public bool HasGuideCard => GuideCardLabel.Length > 0;
    public string GuideCardLabel => _host.Guide.Card is { } card && card.Conversation == GuideConversation
        ? T(card.Changed ? "Preferences updated" : "Review suggestions") : "";

    [RelayCommand]
    private void ReviewPreferences() => GuideRequested?.Invoke();

    private void RefreshGuideCard()
    {
        _lastCardLabel = GuideCardLabel;
        OnPropertyChanged(nameof(GuideCardLabel));
        OnPropertyChanged(nameof(HasGuideCard));
    }

    // Only the trusted submission paths create a stamp. Never use a tool-corrected caption.
    private string? HumanInput(ChatRequest request)
    {
        if (request.Stamp == null || request.Report || request.Continues || request.Attachments.Count > 0) return null;
        var words = request.OggOpus == null ? request.Text : request.Transcript;
        if (string.IsNullOrWhiteSpace(words)) return null;
        if (request.Stamp.Input != MessageInput.Typed &&
            (request.Heard?.Length > 0 || ConnectedPhones.Any(p => p.MayEcho(words)) || IsReading || _host.Voice.IsPlaying ||
             _ownSpeech is { } own && DateTime.UtcNow - own.Time < OwnSpeechMemory && own.Text.Contains(words, StringComparison.OrdinalIgnoreCase)))
            return null;
        return words;
    }

    private bool HandleGuideEdit(ChatRequest request)
    {
        if (InSetup || request.OggOpus != null && request.Text.Length != 0) return false;
        if (HumanInput(request) is not { } words || _host.Guide.HumanEdit(words) is not { } result) return false;
        if (IsReplyPending || _moving || _stopping || CanContinue || IsApprovalReply || AwaitingSend || FollowUp != null) SetStatus(T(result));
        else
        {
            ShowQuestion(request, answered: true);
            if (request.OggOpus != null) LocalCaption = words;
            ReplyText = T(result);
            _readCodexReply = _readLocalReply = false;
        }
        return true;
    }

    private void MarkGuideInput()
    {
        if (!ReviewsGuide) return;
        var words = new List<string>();
        if (_humanWords != null) words.Add(_humanWords);
        for (var exchange = _steeredFrom; exchange != null; exchange = exchange.Before)
            if (exchange.HumanWords != null) words.Add(exchange.HumanWords);
        _host.Guide.Delivered(GuideConversation, words);
    }

    // Same pause and session as compaction. Local extraction is also cheap after cache expiry.
    private void TickGuide(TimeSpan quiet)
    {
        if (_lastCardLabel.Length > 0 && GuideCardLabel.Length == 0) RefreshGuideCard();
        if (!ReviewsGuide || quiet < ChatLength.Pause || !_host.Guide.Due(GuideConversation)) return;
        var (session, line, reply, chat) = (Session, GuideConversation, _lastReply, _host.Chat);
        bool Idle() => ReviewsGuide && session == Session && line == GuideConversation && chat == _host.Chat && reply == _lastReply &&
            IsConnected && !InSetup && !_moving && !_compacting && !CanContinue && IsSettled && !HasDraft && _attaching.IsCompleted &&
            !IsSending && !IsDictating && !FreeMicHearing && !PhoneHearsUser && !_host.Voice.IsPlaying && !ConnectedPhones.Any(p => p.Playing) && !Control.HasWaiting && !WorksInBackground &&
            IdleTime() >= ChatLength.Pause;
        if (!Idle()) return;
        var context = History.Where(m => m.IsUser).Select(m => m.OriginalText ?? m.Text)
            .Append(PromptIsReport ? "" : _humanWords ?? OriginalPrompt ?? DisplayPrompt);
        _ = _host.Guide.ReviewAsync(line, context, Idle, _host.Shutdown);
    }
}
