using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    /// <summary>The same conversation, also when it went on in a new chat because the old one was long and had rested.</summary>
    private static bool SameLine(AgentTask later, AgentTask prior) =>
        later.App == prior.App && prior.Chat.Length > 0 && (later.Chat == prior.Chat || later.OldChat == prior.Chat);

    private bool SameProject(AgentTask task, AgentTask other) =>
        task.Folder.Length > 0 && !IsOwn(task.Folder) && task.Folder.Equals(other.Folder, StringComparison.OrdinalIgnoreCase);

    private const string ReviewPrefix = "SKYREACH-RESOLVED ";
    private const int EvidenceLimit = 300;
    private static bool IsEvidence(string? text) => text is { Length: <= EvidenceLimit } && text.Trim() is { Length: > 0 } said && said[0] != '<' && text.ReplaceLineEndings(" ") == text;
}
