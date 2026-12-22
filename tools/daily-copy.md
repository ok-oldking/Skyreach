# Daily copy of LiveAI

The daily copy runs from `E:\Apps\LiveAI-Daily\app`, so edits, builds and tests in this repository do not affect it.
Settings and logs stay in `%APPDATA%\LiveAI`.

| Folder | Contents |
| --- | --- |
| `app` | Current build and its commit in `BUILD.txt` |
| `previous` | The copy before it |
| `build` | Temporary files of a refresh |

## Refresh after agent commits

Claude Code and Codex follow the project instructions to run this once after the last verified commit of a task.
Manual Git commits do not trigger a restart.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\refresh-daily.ps1 -RestartIfRunning
```

Use the same privileges as the daily process. The script builds first, then checks the executable path in the
current Windows session. It leaves a stopped app closed. A running daily copy saves settings and exits before
replacement. Older copies without the shutdown signal may need to be terminated. If startup fails in the first
3.5 seconds, the script tries to restore and start the previous build. Active conversations can be interrupted.

## Manual refresh

Exit the daily copy from the tray and use the **Refresh LiveAI** shortcut, or run the following from the repo.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\refresh-daily.ps1
```

This builds the last commit, without uncommitted changes. Add `-Ref <commit>` for another one. Run it without
administrator rights. LiveAI can stay open during the build, but exit it from the tray before the build ends. If it is still
running, the script replaces nothing and you need to run it again.

## Shortcut

- Point **LiveAI** at `E:\Apps\LiveAI-Daily\app\LiveAI.exe`.
- Set **Start in** to `E:\Apps\LiveAI-Daily\app`.
- Enable **Advanced → Run as administrator** so hotkeys work in elevated games.

If **Start with Windows** is on, turn it off and on again from the daily copy, because Windows keeps the old path.
Do not use **Install update** in the daily copy. It replaces the build with the public release.

## Go back

Exit LiveAI, rename `app` to `app-bad`, then rename `previous` to `app`. Back up `%APPDATA%\LiveAI\config.json` first. An
older version drops settings it does not know.

## Development copy

`tools\run-dev.ps1` builds the working tree, including uncommitted changes, and starts it as administrator with its own
settings and logs in `.cache\dev-config`. Both copies react to global shortcuts, so give the development copy different ones
or exit the daily copy. Speech models are also separate.
