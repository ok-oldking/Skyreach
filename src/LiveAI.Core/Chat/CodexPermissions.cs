using System.Text.Json;

namespace LiveAI.Core.Chat;

/// <summary>What a Codex chat may do without asking, and who is asked otherwise. LiveAI only copies it from one chat to another.</summary>
internal sealed record CodexPermissions(JsonElement Approval, string Reviewer, string Profile, JsonElement Sandbox)
{
    internal const string Unreadable = "LiveAI could not read the permissions of this project's latest chat, so it did not start a new one. Send the task to an existing chat instead.";

    private string Mode => Sandbox.Str("type") switch
    {
        "dangerFullAccess" => "danger-full-access", "readOnly" => "read-only", "workspaceWrite" => "workspace-write", _ => ""
    };

    /// <summary>
    /// Codex tells the permissions of a chat only when it opens it. An unsaved copy tells the same, and it works while another app
    /// has the chat open. It is gone with its connection.
    /// </summary>
    public static async Task<CodexPermissions> ReadAsync(ICodexAppServer server, string threadId, CancellationToken token)
    {
        var copy = await server.CallAsync("thread/fork", new { threadId, ephemeral = true, excludeTurns = true }, token);
        var read = new CodexPermissions(copy.Prop("approvalPolicy"), copy.Str("approvalsReviewer"), copy.Prop("activePermissionProfile").Str("id"), copy.Prop("sandbox"));
        // Codex's default could allow more than the user chose, so it is no substitute.
        return read.Approval.ValueKind is JsonValueKind.String or JsonValueKind.Object && (read.Profile.Length > 0 || read.Mode.Length > 0)
            ? read : throw new CodexAppServerException(Unreadable, refused: true);
    }

    public void AddToStart(Dictionary<string, object> parameters)
    {
        AddApproval(parameters);
        if (Profile.Length > 0) parameters["permissions"] = Profile;
        else parameters["sandbox"] = Mode;
    }

    public void AddToSettings(Dictionary<string, object> parameters)
    {
        AddApproval(parameters);
        if (Profile.Length > 0) parameters["permissions"] = Profile;
        else parameters["sandboxPolicy"] = Sandbox;
    }

    private void AddApproval(Dictionary<string, object> parameters)
    {
        parameters["approvalPolicy"] = Approval;
        if (Reviewer.Length > 0) parameters["approvalsReviewer"] = Reviewer;
    }

    public override string ToString() => $"approval={(Approval.ValueKind == JsonValueKind.String ? Approval.GetString() : "granular")} sandbox={(Profile.Length > 0 ? Profile : Mode)}";
}
