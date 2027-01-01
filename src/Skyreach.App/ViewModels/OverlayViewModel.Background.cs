using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>What the agent left running in the background, such as a command. The chat goes on meanwhile.</summary>
public sealed partial class OverlayViewModel
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Activity), nameof(ShowsBackground))] private bool _worksInBackground;
    /// <summary>No reply is written, so the line for what the agent does is about the work in the background.</summary>
    public bool ShowsBackground => WorksInBackground && !IsReplyPending && !IsDictating;
    private const string BackgroundStopped = "The work in the background was stopped.";

    private void WireBackground(IBackgroundWorkChat chat, Action<Action> post)
    {
        chat.BackgroundChanged += () => post(() => WorksInBackground = chat.WorksInBackground);
        chat.BackgroundStopped += () => post(() => ChatNotice = T(BackgroundStopped));
        chat.LateAnswer += (message, speech) => post(() => OnLateAnswer(message, speech));
    }

    [RelayCommand]
    private void StopBackground()
    {
        if (ShowsBackground) Stop();
    }

    /// <summary>The agent wrote something by itself. It never becomes the answer to a message.</summary>
    private void OnLateAnswer(ChatMessage message, string speech)
    {
        if (Session == null || _moving) return;
        RevealRequested?.Invoke();
        if (IsReplyPending)
        {
            // It came before the question on the screen, whose own answer is still to come and will be read.
            History.Add(message);
            return;
        }
        InterruptObservation();
        ArchiveCurrentExchange();
        _steeredFrom = null;
        _typedWithAudio = null;
        _freeMicQuestion = _isReport = false;
        LocalCaption = null;
        Prompt = "";
        PromptIsReport = false;
        PromptTask = null;
        PromptAttachments = [];
        NextReply();
        ExpectAnswer();
        (ReplyText, ReplyHtml) = (message.Text, message.Html);
        if (speech.Length > 0 && _readLocalReply)
        {
            AwaitVoice();
            _host.Voice.Update(Core.Localization.ProductName.Assistant(speech), final: true);
        }
        _readLocalReply = _readCodexReply = false;
        (_lastReply, _compactionTried) = (DateTime.UtcNow, false);
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(ShowPromptBubble));
        if (!IsReading) AutoHideRequested?.Invoke(8_000);
    }
}
