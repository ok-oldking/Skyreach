using System.Security.Cryptography;
using System.Text;

namespace LiveAI.Core.Chat;

/// <summary>Workspaces managed by the CLI providers.</summary>
public static class LocalProjects
{
    private static string Root => Path.GetFullPath(Path.Combine(AppPaths.ConfigDirectory, "projects"));

    // Desktop uses the folder name for new sidebar entries. Keep existing roots
    // stable so renaming the project doesn't split history or require fresh trust.
    internal static string CodexFolder
    {
        get
        {
            var previous = Path.Combine(Root, "codex", "LiveAI");
            return Directory.Exists(previous) ? previous : Path.Combine(Root, "codex", ChatProject.ManagedName);
        }
    }

    internal static bool IsCodexFolder(string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), CodexFolder, StringComparison.OrdinalIgnoreCase);

    public static ChatProject LiveAIProject(this ILocalChatBackend backend) =>
        backend.ProviderId == CodexAppServerBackend.Id
            ? new(CodexFolder, ChatProject.ManagedName, backend.DisplayName(backend.ProviderId))
            : new(Path.Combine(Root, "LiveAI"), "LiveAI", backend.DisplayName(backend.ProviderId));

    internal static string? PromptForDraft(this ILocalChatBackend backend, ChatProject? project) =>
        project == null || project == backend.LiveAIProject() ? backend.OpeningPrompt : null;

    internal static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool IsManaged(ChatProject project)
    {
        var folder = Path.TrimEndingDirectorySeparator(project.Id);
        if (IsCodexFolder(folder)) return true;
        var name = Path.GetFileName(folder);
        return string.Equals(Path.GetDirectoryName(folder), Root, StringComparison.OrdinalIgnoreCase)
            && (name.Equals("LiveAI", StringComparison.OrdinalIgnoreCase) || name.StartsWith("liveai-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LiveAI - ", StringComparison.OrdinalIgnoreCase));
    }

    internal static ChatProject ForNewChat(this ILocalChatBackend backend, ChatProject? project, string? prompt)
    {
        if (project == null || (IsManaged(project) && !string.IsNullOrWhiteSpace(prompt)))
            project = backend.LiveAIProject();
        EnsureWorkspace(project);
        return project;
    }

    public static IReadOnlyList<ChatProject> WithLiveAI(this ILocalChatBackend backend, IEnumerable<ChatProject> saved) =>
        saved.Prepend(backend.LiveAIProject())
            .DistinctBy(p => Path.TrimEndingDirectorySeparator(p.Id), StringComparer.OrdinalIgnoreCase).ToList();

    internal static void EnsureWorkspace(ChatProject project)
    {
        // Only create LiveAI's own folder. Never recreate a missing user project.
        if (IsManaged(project)) Directory.CreateDirectory(project.Id);
    }
}
