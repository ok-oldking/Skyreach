# Running Skyreach

The daily shortcuts run `tools/launch-daily.ps1`, which first builds and installs the working tree,
including uncommitted changes, if it differs from the installed build, and starts
`E:\Apps\Skyreach-Daily\app\Skyreach.exe` with the default settings and log directory.
Leave it running during builds and tests. See `tools/daily-copy.md`.

## Daily copy updates

Do **not** run `tools\refresh-daily.ps1` automatically after finishing work, and do **not** stop or restart the user's
running daily `Skyreach.exe` (`E:\Apps\Skyreach-Daily\app\Skyreach.exe`). The daily shortcuts (`tools/launch-daily.ps1`)
automatically build and install any changes (committed or uncommitted) the next time the user exits and restarts Skyreach.
When the user exits Skyreach themselves, `tools\refresh-daily.ps1` can also be run manually to build and replace the
offline daily copy.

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

# Running tests

- While working, run only the tests that cover the change, with `--filter`.
- Filter by class or method name, not by file name: most overlay test files are parts of `CompanionOverlayTests`. Check that the expected
  tests ran, because a filter that matches nothing can still succeed.
- After changing the tools or instructions of the main chat, run `ChatBaselineTests` before any full suite. It limits their size.
- For layout changes to the overlay or settings, check offline renders in Chinese and English with `RequestedThemeVariant` set to dark, as in
  the app. Start with portrait at 390×844 and 360 wide, then check desktop widths for clipping, overlap and unreachable actions. Extend
  `DesktopLayoutTests` where it fits. Tests that support `SKYREACH_LOOK` save pictures to the existing folder that it names.
- Before committing a shared or high-risk change, run `dotnet build Skyreach.slnx` and then `dotnet test Skyreach.slnx --no-build` once.
  The result holds until a file, the configuration or the merged result changes. Do not repeat it for a commit, a review or a report.
- Give a full run no `--filter` and do not split it by hand. Either one turns off the split of `Skyreach.App.Tests` into seven processes, and the overlay
  tests then run one after another for many minutes. To see how long each test takes, add the `trx` logger with a prefix, as in [Tests](docs/development.md#tests).
- Use focused checks in an independent worktree. If a full regression is needed for the integrated result, request it once
  after the merge. Keep explicit test requests and independent project checks.
- Run one full suite at a time on this computer. Look for a running `testhost.exe` first: it can be Skyreach's integrated regression, which must not be stopped.
- When a test fails, run that test alone, not the suite. If it then passes, find what it depends on (time, load, order, another process) and fix that.
  Do not raise a timeout or repeat runs until one passes.
- Tests use a `TimeProvider` that they move themselves instead of measuring real time. A fixed delay is only for showing that nothing happens.

See [Tests](docs/development.md#tests) for how the suite is split and for the tests that need an environment variable.

# Skyreach integration testing

The user authorizes sending harmless test messages through Skyreach and its chat integrations without asking again. This includes generated test images and follow-up prompts to verify delivery, history and replies. Prefer the existing **Skyreach test reply** chat in the **wow forever** ChatGPT project when testing Codex Desktop. Use synthetic data, avoid private screen content, and leave unrelated conversations untouched.

## Windows releases

For Skyreach Windows releases, push a version tag on `master` to trigger the build. Do not create a separate release branch.

## Release downloads

Keep MirrorChyan and GitHub release checks and downloads disabled during routine work, including partial downloads and CDK queries. Only contact a service when the user explicitly requests it or a change to the related functionality requires live verification. Prefer offline tests. When needed, use a targeted test filter and scope the opt-in to that command with `dotnet test --environment SKYREACH_LIVE_MIRROR=1` for MirrorChyan or `--environment SKYREACH_LIVE=1` for GitHub. The mirror upgrade test needs both because it downloads the older release from GitHub.

# Desktop behavior

- In pinned expanded mode, keep the outer window size unchanged until the user resizes it manually. Let the layout inside adapt. Restore the pinned, hidden and locked states across restarts.
- Keep main-chat history and on-demand lookup available across changes of model, provider or account. Do not partition the history by account.
- Queued tasks that have not started can always be edited. This includes their agent or account, also while they wait for a prerequisite.
- Skyreach Desktop running task timers must show actual execution time, excluding time spent in the queue.
- Skyreach Desktop task tabs are Running, Needs you, Queue and Completed. Show drafts awaiting confirmation in Needs you. Support pausing and resuming the queue without a Stop button.
- When a new fix task takes over a blocked merge, remove the original blocked card from the active list. Keep retry status and any further errors or attention requests on the new task, even if the merge still fails.
- Defer merges while a task writes to master. Allow read-only tasks during merges and start the next master write task only after the merge finishes.
- Use two lines for task cards like finished chat cards. Hide detailed instructions in collapsed cards. Keep usage rings, expansion and action buttons,
  and omit the queue Combine button. Pending drafts show their assignment, countdown and send controls inline. Their request and acceptance
  criteria are changed through the chat. Keep drafts compact: a short summary with the key scope, and the full text on request.
- Everything that waits for the user is at the top of the one task list from its first frame: approvals, drafts, also during their countdown, and questions. Nothing replaces or hides
  the other cards. Settling one entry changes only that entry.
- Task cards offer agents and accounts but no models. Show what each account has left in words and color, in the order of the quota ranking that also chooses accounts. Hide accounts
  that are used up, except the selected one. Unknown quota is not used up. Never change a selection because of its quota without saying so.
- Show a completed task with an unread result below what waits for the user and above running and queued tasks. Only opening the result marks it read and removes its card. A completion without output gets no card.
- The microphone button switches between Free mic and hold-to-talk. It shows the icon of the mode with "Free mic" or "Hold {hotkey} to talk". Clicking the button never records. The audio menu has no Free mic switch.
- Whenever a queued task is added, and whenever a task ends, review the existing queue for tasks to combine, reorder or run in parallel. After the user chooses parallel work, review the remaining tasks again. Do not limit parallel work to two tasks.
- For local GPT-SoVITS, use the configured one-click package directory in place of GSV-TTS-Lite. Share reference audio across TTS settings that use it.
- Keep platform-specific Windows code isolated for future portability. Linux and macOS support are deferred.

## Phone pairing and audio

- Ordinary phone input for Skyreach needs no virtual audio driver. Offer the bundled VB-CABLE installer only on explicit request to share the phone microphone with other Windows apps. Never download a fallback or install automatically.
- Pause TTS during recording, including Free Mic speech that starts mid-playback. Default to echo cancellation and noise suppression for all inputs, including PC and iPhone. Do not prompt users to enable Windows AEC.
- When checking phone audio, tell apart the selected route, an open microphone, arriving audio and detected speech. Silent audio alone proves
  neither capture nor a closed microphone. Report what was simulated and what was verified on a real device.

- Discover the desktop automatically on the same Wi-Fi and pair by scanning its QR code. Text and audio travel directly between peers with end-to-end encryption. The server handles only the handshake and Apple subscription verification before server-assisted pairing. Local direct pairing requires no payment check.
- Default to phone audio on connection when there is no saved choice. Full phone audio uses the phone microphone and streams desktop TTS to the phone, with local PC capture and playback disabled. Either device can switch the input and output together. Show the active choice clearly on both devices. Selecting the iPhone as a microphone alone leaves playback independent.
- Keep Free Mic working while the iPhone app is in the background, including in virtual microphone mode. Remember the last manual choices for Free Mic, virtual microphone and related audio settings. Preserve them through disconnections and temporary unavailability and restore them when available. Never resume after a manual stop. When saved choices conflict, prefer the phone's.
