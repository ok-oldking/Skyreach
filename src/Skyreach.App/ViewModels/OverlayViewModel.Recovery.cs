using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The reply that was open when Skyreach last closed.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The last reply was cut off, and the notice offers to continue it.</summary>
    [ObservableProperty] private bool _canContinue;

    /// <summary>The user stopped the last reply here. Otherwise it was cut off when Skyreach closed.</summary>
    private bool _continueStopped, _offerContinue;

    internal void OnReplyRecovered(string session, RecoveredReply state, ChatMessage? question)
    {
        if (session != Session?.Id) return;
        if (state == RecoveredReply.Following)
        {
            // The history already shows the question, unless Codex has not started on it.
            if (question != null)
            {
                ArchiveCurrentExchange();
                LocalCaption = null;
                Prompt = question.Text;
                OriginalPrompt = question.OriginalText;
                _restoredCorrection = question.WasCorrected;
                PromptIsReport = question.IsReport;
                PromptIsVoice = question.IsVoice;
                PromptAttachments = question.Attachments;
                PromptTask = question.Task;
            }
            _typedWithAudio = null;
            // The review only gets what the user says now.
            _isReport = true;
            _freeMicQuestion = false;
            BeginTurn(partlyKnown: true);
            NextReply();
            ExpectAnswer();
            ReplyActivity = T("Waiting for the reply…");
            IsReplyPending = true;
        }
        _continueStopped = false;
        CanContinue = state == RecoveredReply.Interrupted;
        ChatNotice = T(state switch
        {
            RecoveredReply.Following => "Skyreach reconnected to this reply.",
            RecoveredReply.Finished => "This reply ended while Skyreach was closed.",
            RecoveredReply.Interrupted => "This reply was cut off. Continue asks {0} to check what is already done, then finish the rest.",
            _ => "Your last message did not reach {0} before Skyreach closed. Send it again if you still need it."
        }, _host.ChatName);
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
        // The chat knows what the user stopped, so this is a message like any other.
        StartReply(_continueStopped ? new ChatRequest(session.Id, T("Continue from where you stopped."), []) : ChatRequest.Continue(session.Id));
    }

    /// <summary>True when no reply, task, waiting message, update or draft is active.</summary>
    public bool IsIdle => IsSettled && !_compacting && !HasDraft && _attaching.IsCompleted && !Control.HasWaiting && !_host.Updates.IsInstalling
        && !_host.Agents.HasOpenTasks && !_host.Agents.Schedules.IsStarting && !_host.OwnsRunningTask && !_host.Chat.IsConnecting;
}
