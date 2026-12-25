# Daily copy of Skyreach

The daily copy runs from `E:\Apps\Skyreach-Daily\app`, so edits, builds and tests in this repository do not affect it.
Settings and logs stay in `%APPDATA%\Skyreach`.

| Folder | Contents |
| --- | --- |
| `app` | Current build, with its commit and source tree in `BUILD.txt` |
| `previous` | The copy before it |
| `build` | Temporary files of a refresh |

## Refresh after finishing work

Agents follow `AGENTS.md` to run this once after finishing verified Skyreach changes (committed or uncommitted).
Manual Git commits do not trigger a restart.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\refresh-daily.ps1 -RestartIfRunning
```

Use the same privileges as the daily process. The script builds first, then checks the executable path in the
current Windows session. It leaves a stopped app closed. It asks a running daily copy to close and waits up to
300 seconds (`-IdleTimeoutSeconds`) until Skyreach is idle: no reply being written or read aloud, no delegated task,
no waiting message, and no unsent draft, recording or screenshot. Chats that Skyreach only follows do not count.

An agent that works on a task from Skyreach's own chat would wait for itself. Skyreach sets `SKYREACH_TASK` for these agents, and
the script then prints `DEFERRED`, changes nothing and ends with exit code 0. The desktop shortcut builds the changes at the next start.
Commands that such an agent runs through ok-use do not have the variable, so it has to check it in its own shell.

If Skyreach is still busy then, the script takes the request back, replaces nothing and ends with **exit code 3**. Skyreach
stays open. Run it again later, or let the refresh after the next commit do it. The same happens with a running build
from before this check. Exit that one from the tray once. Skyreach is never closed by force. If startup fails in the first
3.5 seconds, the script tries to restore and start the previous build.

## Manual refresh

Exit the daily copy from the tray and start it again with its shortcut. To refresh without starting it, run this from the repo.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\refresh-daily.ps1
```

This builds the current working tree (including uncommitted changes when dirty), or committed `HEAD` when clean. Add
`-Ref <commit>` to build a specific commit without uncommitted changes. Run it without administrator rights. Skyreach can
stay open during the build, but exit it from the tray before the build ends. If it is still running, the script replaces
nothing and you need to run it again.

## Shortcuts

The desktop shortcut and the taskbar pin run `tools\launch-daily.ps1`. It refreshes the daily copy if the source changed since
its build, and starts it as administrator so hotkeys work in elevated games. You do not need to commit first: the build
includes uncommitted changes and new files. If the refresh fails, for example because unfinished work does not compile, it
starts the installed copy. If Skyreach is already running, it changes nothing.

`BUILD.txt` names the commit and the Git tree, a hash of the paths and contents of all tracked and untracked files. A new
commit, or an edited, added, renamed or deleted file, causes a build. So does a change to documentation. Ignored files and
new file times do not. A build from before `BUILD.txt` had a tree is replaced once. `tools\daily-source.ps1` reads the tree
with a temporary Git index, so your staged changes stay as they are.

To set up the shortcuts, run this in a normal PowerShell window. Without `-Apply` it only shows the current ones. With it,
the script backs them up, replaces them and removes **Refresh Skyreach**. An existing pin keeps its name, because
Windows finds it by that. A script cannot add a pin: right-click the new desktop shortcut and choose **Show more options →
Pin to taskbar**.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\install-daily-shortcuts.ps1 -Apply
```

If **Start with Windows** is on, turn it off and on again from the daily copy, because Windows keeps the old path.
Do not use **Install update** in the daily copy. It replaces the build with the public release.

## Go back

Exit Skyreach, rename `app` to `app-bad`, then rename `previous` to `app`. Back up `%APPDATA%\Skyreach\config.json` first. An
older version drops settings it does not know. Then start `app\Skyreach.exe` directly as administrator, because the shortcuts
would install the current working tree again.

## Development copy

`tools\run-dev.ps1` builds the working tree, including uncommitted changes, and starts it as administrator with its own
settings and logs in `.cache\dev-config`. Both copies react to global shortcuts, so give the development copy different ones
or exit the daily copy. Speech models are also separate.
