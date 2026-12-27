# Daily copy of Skyreach

The daily copy runs from `E:\Apps\Skyreach-Daily\app`, so edits, builds and tests in this repository do not affect it.
Settings and logs stay in `%APPDATA%\Skyreach`.

| Folder | Contents |
| --- | --- |
| `app` | Current build, with its commit and source tree in `BUILD.txt` |
| `previous` | The copy before it |
| `build` | Temporary files of a refresh |

## Manual refresh

Exit the daily copy from the tray and start it again with its shortcut, which builds and installs the latest working tree
automatically. Agents do not restart or refresh the running daily copy after finishing work.

To refresh the offline daily copy without starting it, exit Skyreach from the tray and run this from the repo:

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

The shortcut starts Skyreach with the daily root as its working directory. This keeps programs that inherit it
from holding the replaceable `app` folder open. If a folder move still fails after two seconds of retries, check
the reported paths and process IDs. Windows can list programs with the folder open even when they allow renames.
Save your work and close any relevant windows normally, then exit Skyreach from the tray and retry the shortcut.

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
