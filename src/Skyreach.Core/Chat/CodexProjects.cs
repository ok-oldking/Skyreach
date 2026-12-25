using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

internal static class CodexProjects
{
    internal const string OpenFailed = "Codex could not open the local project.";

    // Thread overrides leave the user's other Codex clients and config.toml alone.
    internal static readonly IReadOnlyDictionary<string, bool> MemoryConfig = new Dictionary<string, bool>
    {
        ["features.memories"] = true,
        ["memories.use_memories"] = true,
        ["memories.generate_memories"] = true
    };

    /// <summary>The main chat remembers in the user's AGENTS.md, which other agents share. A memory that only Codex sees would drift away from it.</summary>
    internal static readonly IReadOnlyDictionary<string, bool> MainChatConfig = new Dictionary<string, bool>
    {
        ["memories.use_memories"] = false,
        ["memories.generate_memories"] = false
    };

    private static bool Unsupported(CodexAppServerException e) => e.Refused && (e.Code == -32601 ||
        e.Message.Contains("unknown variant", StringComparison.OrdinalIgnoreCase) ||
        e.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase) ||
        e.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase));

    private static bool MatchesFolder(JsonElement item, ChatProject project) =>
        item.Prop("metadata").Str("codex.chatGptBacking").Length == 0 &&
        item.Items("roots").ToArray() is [var root] &&
        string.Equals(Path.TrimEndingDirectorySeparator(root.Str("path")), project.Id, StringComparison.OrdinalIgnoreCase);

    // Desktop can register the same folder under a different ID. Prefer its local project
    // over our own, even when they appear on different pages.
    private static async Task<JsonElement> FindAsync(ICodexAppServer server, ChatProject project, CancellationToken token)
    {
        JsonElement managed = default;
        string? cursor = null;
        do
        {
            var page = await server.CallAsync("project/list", new { limit = 200, cursor }, token);
            foreach (var item in page.Items("data"))
            {
                if (item.Str("id").Length == 0 || !MatchesFolder(item, project)) continue;
                if (item.Prop("metadata").Str("source") == "skyreach") managed = item;
                else if (item.Str("name") == project.Name) return item;
                else if (item.Str("name") == "Skyreach" && LocalProjects.IsCodexFolder(project.Id))
                    return item; // Desktop registered our original folder before the rename.
            }
            cursor = page.Str("nextCursor");
        } while (cursor.Length > 0);
        return managed;
    }

    private static async Task<JsonElement> CreateAsync(ICodexAppServer server, ChatProject project, CancellationToken token)
    {
        var original = "skyreach-local-" + LocalProjects.Fingerprint(project.Id.ToUpperInvariant());
        for (var generation = 0; ; generation++)
        {
            token.ThrowIfCancellationRequested();
            var key = generation == 0 ? original : $"{original}-{generation}";
            try
            {
                return await server.CallAsync("project/create", new
                {
                    idempotencyKey = key, name = project.Name, roots = new[] { new { path = project.Id } },
                    metadata = new { source = "skyreach" }
                }, token);
            }
            catch (CodexAppServerException e) when (e.Refused && e.Code == -32602 &&
                e.Message.Equals($"idempotency key refers to deleted project: {key}", StringComparison.OrdinalIgnoreCase))
            {
                // Codex reserves a deleted project's key. Concurrent recreations must agree on the next key.
            }
        }
    }

    internal static async Task<string?> EnsureAsync(ICodexAppServer server, ChatProject project, CancellationToken token)
    {
        LocalProjects.EnsureWorkspace(project);
        JsonElement existing = default;
        try { existing = await FindAsync(server, project, token); }
        catch (CodexAppServerException e) when (Unsupported(e)) { } // Try project/create directly.
        var existingId = existing.Str("id");
        if (existingId.Length > 0 && existing.Str("name") == project.Name) return existingId;
        try
        {
            var result = existingId.Length == 0
                ? await CreateAsync(server, project, token)
                : await server.CallAsync("project/update", new { projectId = existingId, name = project.Name }, token);
            var projectInfo = result.Prop("project");
            if (projectInfo.Str("id") is not { Length: > 0 } id ||
                (existingId.Length > 0 && id != existingId) || projectInfo.Str("name") != project.Name ||
                !MatchesFolder(projectInfo, project))
                throw new CodexAppServerException(OpenFailed, refused: true);
            return id;
        }
        catch (CodexAppServerException e) when (existingId.Length == 0 && Unsupported(e))
        {
            Log.Info("Codex lacks project/create. Using the local project folder.");
            return null;
        }
    }
}
