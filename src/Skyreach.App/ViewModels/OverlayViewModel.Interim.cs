using System.Collections.ObjectModel;
using Skyreach.Core.Chat;

namespace Skyreach.App.ViewModels;

/// <summary>What the agent says before its answer. It stays in the conversation until the answer is there, and never becomes part of the history.</summary>
public sealed partial class OverlayViewModel
{
    public ObservableCollection<ChatMessage> InterimReplies { get; } = [];
    /// <summary>Those from before the user added a message to the running reply. They stand above that message.</summary>
    public ObservableCollection<ChatMessage> EarlierInterimReplies { get; } = [];
    // The reply on the screen is an early message, not the answer.
    private bool _replyIsEarly;

    /// <summary>False while the reply on the screen is an early message that already stands among <see cref="InterimReplies"/>.</summary>
    public bool ShowReply => !_replyIsEarly || InterimReplies.All(m => m.Text != ReplyText);

    private void OnInterimReply(ChatMessage message)
    {
        if (_stopping || _ignored || !IsReplyPending || HasAnswer && !_replyIsEarly) return;
        if (InterimReplies.All(m => m.Text != message.Text)) InterimReplies.Add(message);
        OnPropertyChanged(nameof(ShowReply));
    }

    /// <summary>The text on the screen changed. An answer takes the place of all that came before it.</summary>
    private void NoteReply(bool early)
    {
        _replyIsEarly = early;
        if (!early) ClearInterim();
        OnPropertyChanged(nameof(ShowReply));
    }

    private void ClearInterim()
    {
        if (InterimReplies.Count > 0) InterimReplies.Clear();
        if (EarlierInterimReplies.Count > 0) EarlierInterimReplies.Clear();
    }

    private Interim TakeInterim() => new([.. EarlierInterimReplies], [.. InterimReplies], _replyIsEarly);

    /// <summary>A message joined the reply, and its question is on the screen now.</summary>
    private void KeepInterim(Interim before)
    {
        foreach (var message in before.Earlier.Concat(before.Current)) EarlierInterimReplies.Add(message);
    }

    /// <summary>The message that joined was not meant for the agent, so its question leaves the screen again.</summary>
    private void RestoreInterim(Interim before)
    {
        var since = InterimReplies.ToList();
        ClearInterim();
        foreach (var message in before.Earlier) EarlierInterimReplies.Add(message);
        foreach (var message in before.Current.Concat(since)) InterimReplies.Add(message);
        _replyIsEarly = before.ReplyIsEarly;
        OnPropertyChanged(nameof(ShowReply));
    }

    private sealed record Interim(IReadOnlyList<ChatMessage> Earlier, IReadOnlyList<ChatMessage> Current, bool ReplyIsEarly);
}
