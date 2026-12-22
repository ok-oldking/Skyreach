using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

/// <summary>The reply that was open when LiveAI last closed.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The last reply was cut off, and the notice offers to continue it.</summary>
    [ObservableProperty] private bool _canContinue;

    internal void OnReplyRecovered(string session, RecoveredReply state, string? question)
    {
        if (session != Session?.Id) return;
        if (state == RecoveredReply.Following)
        {
            // The history already shows the question, unless Codex has not started on it.
            if (question != null)
            {
                ArchiveCurrentExchange();
                LocalCaption = null;
                Prompt = question;
                PromptPictures = [];
            }
            _typedWithAudio = null;
            // Preferences are only learned from what the user says now.
            _isReport = true;
            _freeMicQuestion = false;
            NextReply();
            ExpectAnswer();
            ReplyActivity = T("Waiting for the reply…");
            IsReplyPending = true;
        }
        CanContinue = state == RecoveredReply.Interrupted;
        ChatNotice = T(state switch
        {
            RecoveredReply.Following => "LiveAI reconnected to this reply.",
            RecoveredReply.Finished => "This reply ended while LiveAI was closed.",
            RecoveredReply.Interrupted => "This reply was cut off. Continue asks Codex to check what is already done, then finish the rest.",
            _ => "Your last message did not reach Codex before LiveAI closed. Send it again if you still need it."
        });
        RevealRequested?.Invoke();
        if (state != RecoveredReply.Following) AutoHideRequested?.Invoke(15_000);
    }

    [RelayCommand]
    private void ContinueReply()
    {
        // The first click takes the offer away, so a second one sends nothing.
        if (!CanContinue || Session is not { } session || IsReplyPending || _stopping) return;
        CanContinue = false;
        StopPlayback(announce: false);
        StartReply(ChatRequest.Continue(session.Id));
    }

    /// <summary>
    /// Closing LiveAI now loses nothing: no reply, task, waiting message or draft. A daily refresh waits for this.
    /// </summary>
    public bool IsIdle => !IsBusy && !_stopping && !_awaitingSend && !AwaitingVoice && !UserIsTalking && FollowUp == null
        && _afterReply.Count == 0 && _freeTurns.Count == 0 && _sendingReport == null && !HasToolRequest
        && !HasRecording && !HasAttachments && string.IsNullOrWhiteSpace(ComposerText)
        && !_host.Agents.HasOpenTasks && !_host.OwnsRunningTask && _host.Chat is not CodexAppServerBackend { IsConnecting: true };
}
