using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Closed, single-operation grammar. Build the expected invocation from the user's inputs,
/// never by splitting, prefix matching or evaluating the command proposed by the agent.</summary>
internal sealed record LocalTestOperation(string Folder, string Script, string? Binary = null, string? Digest = null)
{
    public static LocalTestOperation? Parse(string folder, string scope)
    {
        if (!OperatingSystem.IsWindows() || !Regex.IsMatch(folder, @"\A[A-Za-z]:\\[A-Za-z0-9_.\\-]+\z")
            || folder != Path.GetFullPath(folder) || Path.EndsInDirectorySeparator(folder)) return null;
        var fields = scope.Split(' ');
        if (fields is ["tcp", var port] && Regex.IsMatch(port, @"\A[1-9][0-9]{3,4}\z")
            && int.Parse(port) is >= 1024 and <= 65535)
            return new(folder, $"[System.Net.Sockets.TcpClient]::new(\"127.0.0.1\",{port}).Dispose()");

        // A user-pinned Cargo integration test harness and one exact test, with no free-form arguments.
        if (fields is ["rust", var name, var hash, var test]
            && Regex.IsMatch(name, @"\A[a-zA-Z0-9_]{1,80}-[0-9a-f]{16}\.exe\z")
            && Regex.IsMatch(hash, @"\A[a-fA-F0-9]{64}\z")
            && Regex.IsMatch(test, @"\A[A-Za-z_][A-Za-z_0-9]*(?:::[A-Za-z_][A-Za-z_0-9]*)*\z"))
        {
            var exe = Path.Combine(folder, "target", "debug", "deps", name);
            return new(folder, $"{exe} --exact {test} --test-threads=1", exe, hash);
        }
        return null;
    }

    // Codex renders Windows shells as a quoted executable followed by a single shell-quoted argument.
    // Accept only known installed shells with profiles off. No PATH resolution, nested scripts or extra switches.
    internal static readonly string[] Shells =
    [
        Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe")
    ];

    internal string Invocation(string shell) => $"\"{shell.Replace("\\", "\\\\")}\" -NoProfile -Command '{Script}'";

    public bool Matches(CodexCommandReview request)
    {
        var data = request.Data;
        if (!request.CanAsk || data.Str("cwd") != Folder ||
            data.Prop("kind").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String) ||
            data.Prop("environmentId").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            data.Prop("approvalId").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            data.Prop("proposedExecpolicyAmendment").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            data.Prop("proposedNetworkPolicyAmendments").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            !data.Items("availableDecisions").Any(d => d.ValueKind == JsonValueKind.String && d.GetString() == "accept"))
            return false;
        if (!HasOnlyKnownFields(data)) return false;
        var command = data.Str("command");
        // Parsed actions are advisory. They can rule out a match but never establish one.
        var actions = data.Prop("commandActions");
        if (actions.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() > 1 ||
             actions.GetArrayLength() == 1 && (actions[0].Str("type") != "unknown" ||
                 actions[0].Str("command") != command && actions[0].Str("command") != Script ||
                 actions[0].EnumerateObject().Count() != 2))) return false;
        var shell = Shells.FirstOrDefault(path => command == Invocation(path));
        if (shell == null || !LocalPath(shell) || !LocalPath(Folder) || !File.Exists(shell)) return false;
        if (Binary == null) return true;
        if (!LocalPath(Binary)) return false;
        using var file = File.Open(Binary, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(file)).Equals(Digest, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>False when a field is there twice or is new, because it could mean something that nobody checks.</summary>
    internal static bool HasOnlyKnownFields(JsonElement data) => !UnknownFields(data).Any();

    internal static IEnumerable<string> UnknownFields(JsonElement data)
    {
        var seen = new HashSet<string>();
        foreach (var field in data.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("command" or "cwd" or "itemId" or "threadId" or "turnId"
                or "kind" or "reason" or "environmentId" or "startedAtMs" or "availableDecisions" or "commandActions"
                or "approvalId" or "additionalPermissions" or "networkApprovalContext" or "proposedExecpolicyAmendment"
                or "proposedNetworkPolicyAmendments")) yield return field.Name;
    }

    internal static bool LocalPath(string path)
    {
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed) return false;
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }
}
