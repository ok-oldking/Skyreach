# Developing Skyreach

[Overview](../README.md) · [User guide](user-guide.md)

## Building

Requires the .NET 10 SDK.

```powershell
dotnet build Skyreach.slnx
dotnet test Skyreach.slnx --no-build
./tools/run-dev.ps1
```

### Tests

A full run starts one process for `Skyreach.Tests` and several for `Skyreach.App.Tests`. The overlay tests share one Avalonia UI thread and
mostly wait, so `tests/Skyreach.App.Tests/TestParts.targets` gives each process some of them. Every process prints its own result line. The
last part takes whatever the others leave, so a new test needs no entry there.

A run with `--filter`, `--list-tests` or a `LogFileName` for the results uses one process. To get result files of a full run, use a prefix:

```powershell
dotnet test Skyreach.slnx --no-build --logger "trx;LogFilePrefix=full" --results-directory .cache/test-results
```

`-p:SkyreachOneTestProcess=1` turns the split off, for example to look for tests that depend on each other.

With speech models in `.cache\models`, the default run recognizes speech only with the preselected model. To run the others too:

```powershell
dotnet test tests/Skyreach.Tests --filter FullyQualifiedName~RecognizesSpeech --environment SKYREACH_TEST_SPEECH_MODELS=1
```

Tests do not see the agent programs of this computer (`InstalledAgents.Hidden`). Otherwise a used-up limit of a real account moves the chat of a
test to another agent, which then really answers. The checks with real agents turn this off through their environment variables.

Release builds and GitHub Actions run `Skyreach.Tests` only. `Skyreach.App.Tests` runs on a developer's computer and during requested integrated regressions.

`TheAppForPhonesWorksWithThisDesk` connects the real session of Skyreach Client to the real phone session, desk and tasks of this PC. Only the agents
are fake. It needs a checkout of the client and Flutter in the `PATH`. The two talk over loopback, so WebRTC, pairing and real devices are not covered.

```powershell
dotnet test tests/Skyreach.App.Tests --filter FullyQualifiedName~TheAppForPhonesWorksWithThisDesk --environment SKYREACH_CLIENT=<path of skyreach-client>
```

### Administrator rights of agents

Agents launched from the ordinary Daily shortcut inherit the desktop user's rights. An elevated Skyreach uses
the same user's non-elevated desktop token. If it cannot verify that token or the suspended child, it refuses the launch.
Only a target that needs administrator rights should ask Windows for elevation. Leave the decision to the user and
respect cancellations and policy denials. Skyreach's command, PC and MCP approvals remain separate.

The elevated path uses `CreateProcessWithTokenW`. It requires an interactive shell under the same account
and the Windows impersonation privilege. A different administrator account or a missing desktop stops the launch.
Run `CliProcessTests` from a normal desktop and an already elevated terminal to check both paths.
The tests never accept or request a UAC prompt. Check the actual Windows prompt separately with user consent.

### Reading the log of a phone microphone

A release build writes one line per event. A debug build also writes the `Debug` lines with details (`Log.MinimumLevel`). Neither
writes what was said.

- `Phone press <n>`: one press of hold to talk, with the time since the key went down in `after_ms`: `key down`, `open requested`,
  `phone confirmed`, `first audio`, `listening shown`, `released`, `recording ended` and `done`. The last line repeats `first_audio_ms`.
  The first audio is the first block that is not silent, because a microphone that stays open sends silence. A press that could not
  start is `Phone press refused`. Its `reason` tells `speech_unavailable`, when this PC cannot recognize speech, from `audio_not_attached`,
  when the audio of the phone does not go to Skyreach. The app shows both as unavailable. `listening shown` tells what proved that the microphone is open: `microphone_open` is audio after the phone
  reported it, `sound` is a block that is not silent, and `stream_started` is the first block of a turn from the phone. No time that passes
  does. `phone cannot open its microphone` ends a press from the PC with `done result=no_audio`, as five seconds without proof do.
- `Phone state`: what the iPhone app reports about itself with `phoneState`: `app`, `power` and `mic`. Apps that do not send it show as
  `phone=unreported`.
- `Free mic possible` and `Free mic utterance`: `playback` tells whether the PC or phone played something during the turn, `route` which way
  the sound takes (`pc`, `virtual`, `phone-pc`, `phone-phone`), and the end of the line why the turn was accepted or ignored.
  `ref_gap_ms` is how long the echo filter had nothing from the speakers to compare with since the turn was noticed. Windows also delivers
  nothing while they are silent, so the number alone does not prove that sound was lost. A turn over 13.5 seconds has a
  `second pass` line for each part that was checked, up to the first one with a person.
  `Phone free mic turn` tells what became of an accepted one.
- `Phone free mic hears nothing`: free mic is on, but the phone reports a `closed` microphone, was `denied` access, or sends nothing
  (`no_audio`). `Phone free mic hears the phone again` ends it.
- `Virtual mic: the phone plays the replies`: from here on the PC reads through the phone that is its virtual microphone, and
  `reference=phone` in the echo details is what that phone plays.
- `Phone press recorded by the PC route=virtual`: a press on the phone while it is the virtual microphone and plays the replies. The PC
  records it through the cable. Apps that open their ordinary microphone for it close the virtual one, so afterwards
  `Virtual mic stopped` with `after a press` follows, and the PC asks the phone to open it again.
- `Virtual mic stopped`: why the virtual microphone ended. It starts again by itself, and free mic goes off and on with it, so `Free mic off`
  and `Free mic on` after this line are not clicks. `Microphone mode not switched` is a click that could not change the mode, with the reason.

### Testing Microsoft Store PowerShell

The default suite and release builds skip this integration test. Run it on a Windows machine with
Microsoft Store PowerShell installed and its `pwsh.exe` app execution alias enabled and allowed to run.
It checks that stopping an agent ends the child process and that a normal exit leaves the child running.

```powershell
dotnet test tests/Skyreach.Tests -c Release --filter FullyQualifiedName~StorePowerShellCheck --environment SKYREACH_TEST_STORE_PWSH=1
```

### Testing a live chat

To test Skyreach's own chat with the real Claude Code, run this. It uses your Claude Code account and synthetic text, and removes its chats afterwards:

```powershell
dotnet test tests/Skyreach.Tests --filter FullyQualifiedName~ClaudeCodeCheck --environment SKYREACH_CLAUDE=1
```

The same for Antigravity. It also sends spoken questions, made with a Windows voice. One run uses a noticeable part of a five-hour quota:

```powershell
dotnet test tests/Skyreach.Tests --filter FullyQualifiedName~AntigravityCheck --environment SKYREACH_AGY=1
dotnet test tests/Skyreach.App.Tests --filter FullyQualifiedName~TheOverlayTalksWithTheRealAntigravity --environment SKYREACH_AGY=1
```

To test the four text-reply outputs with synthetic text in an ephemeral Codex thread, use
the following command. This uses the signed-in account and checks two successive
spoken phrases before the turn ends without playing audio.

```powershell
dotnet test tests/Skyreach.App.Tests --filter FullyQualifiedName~PresentationCheck --environment SKYREACH_TEST_PRESENTATION=1
```

With Codex installed and signed in, the following opt-in test creates a chat in
the managed workspace, sends a random test label and checks the reply. It uses your
Codex account and leaves a test conversation in the project.

```powershell
dotnet test tests/Skyreach.Tests --filter FullyQualifiedName~CodexAppServerCheck.StartsARealCodexChat --environment SKYREACH_CODEX_LOCAL_PROJECT=1
```

To check tasks in other chats, run this. It creates small projects and chats, in Codex and Claude Code, and removes
them afterwards:

```powershell
dotnet test tests/Skyreach.App.Tests --environment SKYREACH_TEST_AGENTS=1 --filter "FullyQualifiedName~AgentTasksCheck"
```

To check which agent a short spoken message such as "let him test it" reaches, run this. The other agents are simulated.
`SKYREACH_FOLLOWUP_AUDIO=1` speaks the messages with the Kokoro voice:

```powershell
dotnet test tests/Skyreach.App.Tests --environment SKYREACH_TEST_FOLLOWUP=1 --filter "FullyQualifiedName~FollowUpCheck"
```

This needs all three command line versions. The Antigravity chats stay in the list of `agy`. `TasksRunWithoutApprovals` also checks that a
task has no administrator rights. Run it in an elevated terminal, because only then is there something to take away.

### Working on the UI

| Option | Effect |
| --- | --- |
| `--dev` | Save the screenshot and answer of each check of a watched window beside the logs |
| `--demo` | Fill the overlay with a sample conversation; no agent connection or shortcuts |
| `--snapshot <folder>` | Render the overlay and every settings page (English and Chinese) to PNG, off-screen, then exit (`--keep` stays open) |
| `--config-dir <folder>` | Use a separate settings folder |
| `--minimized` | Start in the tray (used by Start with Windows) |

```powershell
dotnet run --project src/Skyreach.App -- --snapshot shots --config-dir demo-config
```

## Releasing

`tools/build-release.ps1` builds everything a release carries into `dist\`. It needs Inno Setup 6
unless you pass `-SkipSetup`.

```powershell
./tools/build-release.ps1 -Version 0.1.1
```

| File | What it is |
| --- | --- |
| `Skyreach-v<ver>-setup.exe` | The installer, for a new install or an upgrade |
| `Skyreach-v<ver>-full.zip` | The whole app: a portable copy, and what an update reads from |
| `Skyreach-v<ver>-files.json` | Every file of this version with its hash |
| `SHA256SUMS.txt` | Hashes of the files above |

A release publish trims `Microsoft.Windows.SDK.NET.dll` to the Windows APIs that Skyreach uses, from 55 MB to under 1 MB
(`src/Skyreach.App/TrimWindowsApis.targets`). Nothing else is trimmed. When you use more Windows APIs, try them in a build of `build-release.ps1`,
because a debug build and the daily copy have the whole file. `-p:TrimWindowsApis=false` turns this off.

There is no separate update package, and a release is built without looking at the one before it.

Add a `## vX.Y.Z` section to `CHANGELOG.md` and push the matching tag: `.github/workflows/build.yml`
builds the packages, writes the release notes from that section, and publishes the release. Any other
push only builds and tests.

### Updating in place

Skyreach updates itself from **Settings → About → Updates**, and it does not download the package to do
it. A zip keeps an index of its contents at the end and compresses every file on its own, so the
updater reads the index with one HTTP range request, compares the file list inside the package with
the installed files by hash, and fetches only the files that differ — neighbours in one request, six
at a time. Whatever version is installed, the newest release alone is enough: an update costs what
actually changed, not what a chain of releases changed. Updating Skyreach 0.1.0 to 0.1.1 above fetches
about **1.2 MB of a 140 MB package**.

It downloads the whole package instead when the server ignores range requests, when so much changed
that fetching it piece by piece saves nothing, or when anything about the package does not add up.
Every fetched file is checked against its hash from the package's own file list.

Files are swapped while the app runs — each one is moved aside to `*.old` and deleted on the next
start — and a failure anywhere undoes the whole update. Settings, logs and the managed workspace live in
`%APPDATA%\Skyreach` and are never touched.

With a Mirror酱 CDK entered in the same place, updates come from [Mirror酱](https://mirrorchyan.com)
instead, which is reachable from China; GitHub takes over whenever the mirror cannot be reached. When
the mirror offers an incremental package of its own, that is downloaded as it comes; until it has
built one, its copy of the full package is range-read just like GitHub's.

Publishing a stable release uploads its installer and full package to the mirror and syncs the release
notes, from `.github/workflows/mirrorchyan_release.yml` and `mirrorchyan_release_note.yml`. Both need
the `MirrorChyanUploadToken` Actions secret; without it they fail and the GitHub release is unaffected.

Tests skip live release checks by default, even with a saved CDK. Each Mirror酱 query with a CDK
counts against its daily download quota. To run a live check, opt in for that command only.

- Mirror酱 uses `dotnet test --filter MirrorCdkCheck --environment SKYREACH_LIVE_MIRROR=1`. Supply a
  CDK in `SKYREACH_MIRROR_CDK` or `mirror-cdk.local.txt` in the repository root (gitignored, one key per line).
- GitHub uses `dotnet test --filter LiveReleaseCheck --environment SKYREACH_LIVE=1`.

The end-to-end upgrade tests also require `SKYREACH_LIVE_FROM` set to an older release tag. Both
download that release from GitHub, so the mirror upgrade requires both opt-ins.

## Architecture

```
src/
  Skyreach.Core               net10.0, no OS-specific code
    Chat/                   Agent interfaces, Codex app server, Claude Code and Antigravity command lines and MCP tools
    Updates/                In-app update: GitHub and Mirror酱 sources, range reads, applying
    Phone/                  Pairing, ways to reach this PC (network, Bluetooth, service), WebRTC connection and protocol of the app for phones
    Voice/                  Ogg Opus encoding, sherpa-onnx recognition and synthesis, audio.cpp server, voice servers, times of words, streaming LocalVoice
    Configuration/          AppSettings (same snake_case keys as the Python config.json)
    Localization/           English source strings, Simplified Chinese catalog
    Pets/                   Codex-format pets (pet.json + 1536-px sprite sheet)
    Platform/               Interfaces each OS implements
  Skyreach.Platform.Windows   Win32 implementations
  Skyreach.App                Avalonia UI: overlay, settings, tray, controls
tests/Skyreach.Tests          xunit tests for Core
docs/pet-prototype/skyreach-navigator  Built-in Skyreach pet and its previews
assets/pets                 Former DeepSeek Whale assets and artwork notice (source only)
```

**Agent backends.** The overlay uses `ILocalChatBackend` for chat, history, instructions and
voice events. Model selection is optional through `IModelPicker`. `ChatProviders`
lists the agents: Codex, Claude Code and Antigravity. See [docs/chat-providers.md](chat-providers.md).

**Threads.** `CodexAppServerBackend` sends JSON-RPC requests to `codex app-server`
over stdio on one worker loop. View models post its events to the UI thread. Hotkeys
are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind interfaces in
`Skyreach.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; a modifier on its own toggles free mic on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, or 2560 px for automatic screenshots, via SkiaSharp; Skyreach's own windows are left out with `SetWindowDisplayAffinity` |
| `IAudioOutput` | WASAPI through NAudio |
| `ISystemVoice` | Windows.Media.SpeechSynthesis |
| `IMicrophone` | 16 kHz mono capture for direct audio or local transcription |
| `IDesktopIntegration` | Focus restore, elevation check, Run key, Downloads folder |

### Automatic approval of task commands

With `ApproveSafeCommands` on, Skyreach evaluates each request before publishing a card, notification or local confirmation. An unsuccessful, incomplete, unsupported or timed-out assessment produces one prompt with a reason. A withdrawn request produces none. With it off, the original manual path remains, including advisory review and the user's separate one-use test authorization.

| Entry point | Decision |
| --- | --- |
| Codex task `item/commandExecution/requestApproval` | Approve the cleanup of this turn's own temporary files by local proof alone, as described below. Assess everything else locally and through the idle main Codex guardian, including removal, overwrite and Git concerns. Only `allow` with low risk and high authorization can pass. An explicit `/authorize-test` also requires its exact live grant. Buttons, typed replies and voice target the same pending request. |
| Task PC or browser access from Codex, Claude or Antigravity | Local policy requires a user turn and a specific target. No access follows from a worker's description. |
| Main chat MCP client | Discovery, HTTP connection, local process start, identity trust, each invocation and forgetting a connection require explicit local consent. The requester cannot assess itself. No targets, arguments, tokens or identity text go to the guardian. Credentials stay in the local flow. Listing tools uses only the active discovery grant. |
| Main chat changes that return `needs_confirmation` | Require the user's own confirmation. The automatic setting cannot turn itself on. |
| Other providers and external UI | Codex requests for unsupported permissions stay closed. ACP permission calls from Antigravity and DeepSeek Harness are rejected. Claude Code and Antigravity restrictions, another app's prompts and Windows UAC are outside Skyreach approval. Task drafts, queue choices and user-operated settings dialogs are separate. |

#### Cleanup of a task's own temporary files

A task may delete what it made itself in the same turn, without an assessment by an agent. This is a decision of its own and not what happens when the assessment fails, times out or refuses. If any part is missing, the request takes the normal way with the reason in the log, without paths. `SafeCommand.Cleanup` and `TemporaryBuilds` require all of this:

- **Proof of creation.** `TemporaryBuilds` follows the commands of the live turn. A path counts if it was missing when the command started and there when it ended, or, for a name that the command makes up (`CreateTempSubdirectory`, `NewGuid`), if exactly one new entry fits the name and the command printed it. It has to be newer than the start of the command. Only paths in the temp folder or in `.cache` of the project count. No folder is taken as the task's own because of its name or because a scan finds it. Evidence ends with the turn, when anything could have been moved, or when it was used.
- **The same thing, and nothing else in it.** `BuildOutputHandles.Inspect` compares the NTFS identity and reads the whole tree twice. Links, junctions, hard links, read-only, hidden or busy files, repositories, `.env` files, keys, and entries that are older than their folder end it, and so do more than 16384 entries.
- **A script that is understood completely.** `ScriptReader` reads a small part of PowerShell without running it: variables, `if`, `foreach`, `throw`, and a closed list of commands and methods that only look. Every branch counts and no condition is trusted. Each value that `Remove-Item` can get has to be a fixed path with proof. Aliases, wildcards, `..`, other programs, network access and writes end it. So does a PowerShell profile of the user, unless the command has `-NoProfile`.
- **Nothing that speaks against it.** The setting is on, the task may write, no other command runs, and nobody refused such an operation before. These are checked again under the lock that gives the answer, which is only ever `accept` for this one request.

After the answer was written to Codex, the overlay shows one message with the task, the project and the name of the folder (`TaskNoticeKind.CleanupApproved`). It says what was approved, not that it is deleted. Skyreach never deletes anything in this path itself. `CleanupBacktests` has the requests of past tasks that shaped these rules.

Known limits: a file that somebody else puts into such a folder during the turn looks like one of the task. Folders that only a program made, such as `bin` and `obj`, have no proof.

#### Other commands

Apart from such a cleanup, `AgentTasks.ApproveSafeAsync` answers a Codex command request with `accept` only if `SafeCommand` and the assessment of the main chat (`CommandReviewer`) both agree. This is how somebody could try to trick it, and what stops that:

| Trick | What stops it |
| --- | --- |
| The command or its reason says that it is authorized | The reason is never sent to the assessment, and the command only as data of a tool call. The local check does not read meaning, so a talked-over assessment is not enough. |
| Variables, blocks, encoded or nested commands, typographic quotes, quotes that Windows splits into more arguments | The script is taken apart into plain words. Anything else counts as unreadable. |
| A harmless name with a harmful option, such as `rg --pre` or `git diff --output` | Closed lists of commands and options. Nothing passes because it is merely not forbidden. |
| Hooks, `core.fsmonitor`, filters, or a repository inside the project that makes `git status` start a program | `GitConcernAsync` reads the settings that apply, the hooks and the index. |
| Builds, tests and scripts with code that the task wrote | Not on the list. |
| `..`, links, other drives, network paths, streams, wildcards | Each path has to end up in the folder of the task, with no link on the way. |
| Asking again, in other words, in a new chat or after a restart | `command-refusals.json` keeps what the user refused and what the assessment advised against. If it cannot be read, nothing is approved. |
| Changing the files, the chat or the setting during the assessment | All local checks run again right before the answer, which is given under the same lock. |
| Turning the setting on from a task, a file or a web page | No tool of a task has it. In the main chat, a yes counts only in the user's next message after the question (`AppSetting.AsksFirst`), also for undo. |

Known limits: a task that can already write anywhere, or control the PC, can edit Skyreach's settings file or click in its window. Skyreach trusts the user's own PowerShell profile, `PATH` and the programs `git` and `rg`. A search or `git diff` can show a secret in a file whose name does not tell.
A file can still change between the last check and the moment Codex runs the command.

To see what the real Codex says, run `dotnet test tests/Skyreach.Tests --environment SKYREACH_TEST_ASSESSMENT=1 --filter FullyQualifiedName~CommandAssessmentCheck`. It uses the signed-in account and an ephemeral chat.

### Adding macOS or Linux

1. Add `src/Skyreach.Platform.MacOS` (or `.Linux`) implementing the platform interfaces. Likely choices:
   - Hotkeys: `CGEventSourceKeyState` on macOS, or evdev / X11 on Linux.
   - Screen capture: ScreenCaptureKit on macOS, or PipeWire / X11 on Linux.
   - Audio output: CoreAudio, or PulseAudio through a cross-platform library.
2. Pick the implementation in `Program.cs` where `App.PlatformFactory` is set.
3. Change `Skyreach.App`'s target framework from `net10.0-windows…` to a multi-target with
   per-OS project references.

`AppPaths` already uses each OS's conventional config folder. `PlatformBoundaryTests` keeps new Windows APIs out of Core and the UI.

These parts of Core still work only on Windows, or do less elsewhere:

- `CodexCli` looks for `codex.exe` and `codex.cmd`, and for the Codex Desktop package.
- `UserSecret` (DPAPI) stores no API key elsewhere, and `CodexAccounts` cannot read a saved key.
- `SystemSqlite` loads the SQLite of Windows, which the Antigravity chats need.
- `ProcessTree` has no job objects elsewhere, so programs that an agent left in the background can go on.
- `AudioCppCatalog` lists only Windows packages.
- `AppUpdateService` expects a program named `Skyreach.exe`.

## Not ported yet

- HDR tone mapping of screenshots (the Python app used Desktop Duplication on HDR monitors).
  GDI capture clips HDR highlights.
- Pet downloads from the web; add pets by copying them into the pets folder instead. `spritesheetPath` in `pet.json` can name a WebP, PNG,
  GIF or JPEG sheet. Of an animated file, only the first picture is used, because the frames come from their places on the sheet.

## License

Skyreach's code is licensed under the [GNU Affero General Public License v3.0](../LICENSE) (AGPL-3.0).

### Bundled pet artwork

The only built-in pet is [Skyreach](pet-prototype/skyreach-navigator/).
Build and publish copy just `pet.json` and `spritesheet.webp` into
`pets/skyreach-navigator/` beside the executable. Empty, missing and retired
bundled selections fall back to it. An explicitly selected user installation
keeps its own directory, even if its name matches a current or retired bundle.

The former DeepSeek Whale artwork remains in the source tree. Its artwork,
character and branding are separate from the code license. **Redistribution
permission remains unverified.** See the [artwork notice](../assets/pets/deepseek-whale/NOTICE.md)
before distributing any source archive containing it.
