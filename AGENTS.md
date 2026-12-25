# Running Skyreach

The daily shortcuts run `tools/launch-daily.ps1`, which first builds and installs the working tree,
including uncommitted changes, if it differs from the installed build, and starts
`E:\Apps\Skyreach-Daily\app\Skyreach.exe` with the default settings and log directory.
Leave it running during builds and tests. See `tools/daily-copy.md`.

## Refresh after finishing work

On this Windows machine the user wants the daily copy updated automatically after an agent finishes making Skyreach
changes, whether or not they are committed. After verification, run this once from the repository root, unless the user
asks to skip it. Do not refresh for read-only work or a failed build.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\refresh-daily.ps1 -RestartIfRunning
```

First check `SKYREACH_TASK` in your own shell, before you use ok-use, because a command on the host does not have it. If it
is set, Skyreach itself sent you this task and stays busy until you are done, so do not refresh, there or on the host. Say
in your report that the daily shortcut builds the changes at the next start. The script also ends at once with `DEFERRED` then.

Use the Windows host (ok-use for Claude Desktop) with the same privileges as the daily instance. If it is running,
notify the user before the restart. Without `-Ref`, the script publishes the current working tree (including uncommitted
changes) when dirty, or committed `HEAD` when clean, and restarts only the daily executable. If it was closed, leave it
closed. Pass `-Ref <commit>` only when you explicitly want a committed revision without uncommitted changes. The script
waits up to 5 minutes until Skyreach is idle, so give it at least 10 minutes. Exit code 3 means that Skyreach was busy or too
old to tell: nothing was replaced. Report that and do not force it. Otherwise check the exit code and installed build in
`app\BUILD.txt`. After a restart, verify the new process path and matching log header. Report any failure separately
from the work or Git commit.

The user authorizes stopping a development Skyreach without asking, when a build or a check needs it. This covers only a
`Skyreach.exe` whose full path is inside this repository. Check the path and stop that process by its id, never by name. If
the path cannot be read, the process probably runs as administrator. Read it with an elevated tool such as ok-use, or
leave the process alone. Never stop Codex Desktop or other programs.

## Investigating a problem in the user's running copy

Check the running process and logs before rebuilding or restarting. Use ok-use on the Windows host for Claude Desktop
because its private copy of `%APPDATA%\Skyreach` can be stale. Reading logs does not require stopping Skyreach.

1. Check each `Skyreach.exe` path, PID, start time and any `--config-dir` with `Get-CimInstance Win32_Process`.
   For the daily build, read `BUILD.txt` beside the executable. For other builds, check the adjacent
   `Skyreach.dll` file's `VersionInfo.ProductVersion`. The build may include local edits or come from an older commit.
2. Without `--config-dir`, including older Debug launches, use `%APPDATA%\Skyreach\logs\skyreach-yyyyMMdd.log`.
   With that option, use `<config-dir>\logs`. The current `tools/run-dev.ps1` uses `.cache\dev-config\logs`.
3. Pick the local date of the incident (seven days retained). Match the `==== Skyreach ... pid <PID> ====` header
   and timestamps to the relevant run. Multiple runs can share a file. Read only the relevant interval and
   report the build, file and time range. If the problem predates a restart, check the earlier run.

## Checking the development copy

1. Stop the development copy, if one runs, as described above.
2. Run `dotnet build src/Skyreach.App`.
3. If `.cache/dev-config/config.json` does not exist, create it with `{ "check_updates": false }`.
4. Start `src/Skyreach.App/bin/Debug/net10.0-windows10.0.19041.0/Skyreach.exe` with
   `--config-dir "<repo>\.cache\dev-config"`, using the full path. Always pass this option, or the development copy uses
   the user's own settings. Start it as administrator only if the check needs that; the ok-use tools can do so.
   `tools/run-dev.ps1` can wait for a key press, so do not use it here.
5. Check that the process runs and that the log in `.cache/dev-config/logs` shows a clean start.
6. Stop the development copy when the check is done. Both copies react to global shortcuts, so while the daily copy runs,
   do not press them unless the development copy has different ones.

The Claude desktop app sees a private, outdated copy of files in `%APPDATA%\Skyreach`. Read or change the settings there only through
a tool outside it, such as ok-use, and only while Skyreach is stopped.

# Skyreach integration testing

The user authorizes sending harmless test messages through Skyreach and its chat integrations without asking again. This includes generated test images and follow-up prompts to verify delivery, history and replies. Prefer the existing **Skyreach test reply** chat in the **wow forever** ChatGPT project when testing Codex Desktop. Use synthetic data, avoid private screen content, and leave unrelated conversations untouched.

## Release downloads

Keep MirrorChyan and GitHub release checks and downloads disabled during routine work, including partial downloads and CDK queries. Only contact a service when the user explicitly requests it or a change to the related functionality requires live verification. Prefer offline tests. When needed, use a targeted test filter and scope the opt-in to that command with `dotnet test --environment SKYREACH_LIVE_MIRROR=1` for MirrorChyan or `--environment SKYREACH_LIVE=1` for GitHub. The mirror upgrade test needs both because it downloads the older release from GitHub.
