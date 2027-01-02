using Skyreach.App.Services;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    private string Explain(string message, string agent) =>
        Core.Localization.UserErrors.Explain(message, agent, _host.Agents.Roster.Only != null);

    internal MainChatQuota MainQuota { get; set; }
    private CancellationTokenSource? _checkingQuota;
    private ChatRequest? _quotaResend;
    private bool _alreadyAccepted;

    // A null error is the check before sending. Only a fresh zero or a recent refusal
    // warrants waiting for other accounts. Normal messages never wait for usage reads.
    private async Task<bool> SwitchForQuotaAsync(ChatRequest? request, string? error = null, bool accepted = false)
    {
        if (request is not { Stamp: not null } || InSetup || _stopping || _moving || !IsReplyPending ||
            _checkingQuota != null || _ignored || WorksInBackground) return false;
        var model = ModelState.Current.Length > 0 ? ModelState.Current :
            ModelState.SelectedModelId.Length > 0 ? ModelState.SelectedModelId : _host.ChatModel.Model;
        if (!MainQuota.Blocked(model, error)) return false;
        // A provider can accept a turn and then reject it before any work. Never replay
        // a tool call, a partial answer or a turn that another message joined.
        if (HasAnswer || _steeredFrom != null || accepted && _host.Chat is not ICompactingChat { HasWorked: false })
            return false;

        var chat = _host.Chat;
        using var stop = new CancellationTokenSource();
        _checkingQuota = stop;
        if (MainQuota.HasAlternative) ReplyActivity = T("Checking other accounts…");
        ChatProvider? next;
        try { next = await MainQuota.NextAsync(request.OggOpus != null, stop.Token); }
        finally { _checkingQuota = null; }
        if (_stopping) { FinishInterruption(); return true; }
        if (_host.IsClosing || chat != _host.Chat || request.SessionId != Session?.Id || !IsReplyPending) return true;
        if (next != null && !WorksInBackground)
        {
            _quotaResend = error == null ? ForDelivery(request) : request;
            try
            {
                if (_host.SwitchProvider(next))
                {
                    _alreadyAccepted |= accepted;
                    _handingOver = _lastRequest = null;
                    NextReply();
                    ExpectAnswer(forPhone: request.Origin != null && !HasPhoneAudioControl);
                    ReplyActivity = T("Sending…");
                    ChatNotice = MainChatQuota.Billed(next)
                        ? T("Usage limit reached. Main chat switched to {0}, billed by usage.", next.Name)
                        : T("Usage limit reached. Main chat switched to {0}.", next.Name);
                    return true;
                }
            }
            finally { _quotaResend = null; }
        }
        // A real failure follows the normal error/draft path. Before sending, leave the
        // message editable instead of handing it to a known exhausted account.
        if (error != null) return false;
        KeepAsDraft(request);
        Prompt = "";
        PromptAttachments = [];
        OnSendFinished(false, "Usage limit reached.");
        SendWaiting();
        return true;
    }
}
