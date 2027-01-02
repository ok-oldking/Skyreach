using System.Text.Json.Nodes;

namespace Skyreach.Core.Phone;

/// <summary>A message as a phone shows it. <see cref="Fixed"/> has everything but the text and the status.</summary>
internal sealed record PhoneMessage(string Id, string Text, string Status, JsonObject Fixed)
{
    public JsonObject ToJson()
    {
        var json = (JsonObject)Fixed.DeepClone();
        (json["id"], json["text"], json["status"]) = (Id, Text, Status);
        return json;
    }

    public bool SameKind(PhoneMessage other) => JsonNode.DeepEquals(Fixed, other.Fixed);
}

/// <summary>All that a phone shows now. The parts that change as a whole are kept as JSON.</summary>
/// <param name="Tasks">By their ID, in the order of the list.</param>
/// <param name="Agents">With "agents" and "selection".</param>
/// <param name="Notice">With "notice", or empty.</param>
internal sealed record PhoneView(IReadOnlyList<PhoneMessage> Messages, bool HasMore, IReadOnlyList<(string Id, JsonObject Task)> Tasks, JsonObject Agents, JsonObject Turn, JsonObject Notice)
{
    /// <summary>The projects with a queue, also a paused one without any task. Their keys mean nothing outside this connection.</summary>
    public JsonArray Projects { get; init; } = [];
    /// <summary>Membership and order of the expanded desktop task list, independent of queue order.</summary>
    public string[] TopOrder { get; init; } = [];
}

/// <summary>A message from a phone. It goes with the message through the app, so that the phone recognizes it, and a failure is told there and not in the draft on this PC.</summary>
/// <param name="ClientId">What the phone calls the message, or null for speech.</param>
public sealed record PhoneOrigin(string Device, string? ClientId, string Input);

/// <summary>
/// The app as a phone uses it. A method that returns a string gives an error code of the protocol, or null when it was accepted.
/// All calls come from the thread of the app.
/// </summary>
internal interface IPhoneDesk
{
    PhoneView Look();
    /// <summary>The messages before this one, oldest first. Null when it is not there any more.</summary>
    (IReadOnlyList<PhoneMessage> Messages, bool HasMore)? History(string beforeId, int limit);
    JsonObject? TaskDetail(string id);
    string? Send(PhoneOrigin origin, string text);
    string? StopReply();
    string? Continue(string noticeId);
    string? DismissNotice(string noticeId);
    string? TaskAction(string id, string action);
    string? HandOffTask(string id, string choice);
    void ClearTasks(IReadOnlyList<string> ids);
    /// <param name="project">The key that the phone was given, and never a folder.</param>
    string? PauseQueue(string project, bool paused);
    /// <summary>Puts a waiting task behind or before its neighbor. Any other task as the neighbor means that the phone shows an old order.</summary>
    string? MoveTask(string project, string id, string neighbor, bool after);
    /// <param name="field">"hold", "agentId", "accountId", "modelId" or "effort".</param>
    string? SelectDraft(string id, string field, string value);
    string? Select(string agent, string model, string? effort);
    /// <summary>A part of what the phone uses for itself: speech in both directions. One for each phone.</summary>
    IPhoneSpeech CreateSpeech(string device);
}

/// <summary>Speech of one phone: what it says, and the replies that are read there. The sound of this PC is not used.</summary>
internal interface IPhoneSpeech : IDisposable
{
    void Identify(string? platform, string? name, bool resumed) { }
    JsonObject? Reader => null;
    string? SelectReader(string id) => "unavailable";
    string? PreviewReader() => "unavailable";
    bool SupportsRelease { set { } }
    bool SupportsVirtualMic { set { } }
    JsonObject? Scenes => null;
    string? SceneAction(JsonObject action) => "unavailable";
    JsonObject? AudioChoices => null;
    void NegotiateAudio(JsonObject? edits) { }
    string? ApplyAudio(JsonObject edits) => "unavailable";
    bool VirtualMicRequested => false;
    bool VirtualPending => false;
    string? VirtualError => null;
    string AudioOwner => "phone";
    string AudioEpoch => "";
    string? SwitchAudio(string action) => "unavailable";
    bool CanListen { get; }
    bool CanFreeMic { get; }
    bool FreeMicOn { get; }
    string? SetFreeMic(bool on);
    void ReportProcessing(bool active) { }
    /// <summary>The phone tells whether it is in the foreground, on power and what its microphone does. Changes no setting.</summary>
    void ReportState(PhoneState state) { }
    bool CanRead { get; }
    bool ReadAloud { get; set; }
    /// <summary>Null while no phone is connected. Recording and reading end then.</summary>
    IPhonePeer? Peer { set; }
    string? Prepare(string turn) => "unavailable";
    string? Start(string turn);
    string? Stop(string turn, bool commit);
    void StopReading();
    /// <summary>What "voice.changed" and "speech.changed" tell.</summary>
    JsonObject Voice { get; }
    JsonObject Speech { get; }
    /// <summary>One of them has changed. On the thread of the app.</summary>
    event Action? Changed;
}
