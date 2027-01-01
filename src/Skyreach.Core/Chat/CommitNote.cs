namespace Skyreach.Core.Chat;

/// <summary>
/// When a task that edits commits its work. Each agent reads other instruction files, and some read none, so every such task gets the same rule with its
/// message. Otherwise finished work stays uncommitted and mixes with that of the next task.
/// </summary>
internal static class CommitNote
{
    internal const string Text = """
        Commits: when this task changes files in a Git repository, commit each distinct finished change locally as soon as the build and the relevant checks have passed, without
        asking. This also holds where your standing instructions commit later. Only when the message, the user or the project explicitly says not to commit, or to do it differently, do that instead.
        - Choose checks by risk. Use focused tests for local changes, integration tests across boundaries and full regression for shared or high-risk changes. Check release readiness before release.
          Reuse results only for the same tested revision, configuration and covered behavior. Recheck affected paths after changes. Queue length, elapsed time and position never decide coverage.
        - Go by what you ran and saw, not by how sure you are. When a check fails that you believe failed before, run it on the unchanged base, such as in a temporary worktree and never with
          git stash or by undoing changes. If it fails there too, commit and name it in your answer.
        - Look at the working tree and the index first. Commit only your own changes, in a shared file only your own hunks. Leave everything else as it is, staged or not. Never commit secrets or temporary files.
        - Do not commit when the work is incomplete, a new failure is open, the user has to decide something about it first, or your changes cannot be told apart from others. Say in your answer what is
          uncommitted and why.
        - Never push, release, open a pull request, amend or rewrite history because of this note.
        Give the commit hash and the checks in your answer. A task that changes nothing needs no commit.


        """;
}
