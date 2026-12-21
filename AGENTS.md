# Running LiveAI

The user authorizes stopping the running LiveAI app without asking, when a build or a check needs it. This covers only
`LiveAI.exe`, never Codex Desktop or other programs. When the work is finished and its tests pass, build the Debug
version and start it again, so the user always runs the latest code:

1. Stop `LiveAI.exe`. It can run as administrator, and then only an elevated tool can stop it.
2. Run `dotnet build src/LiveAI.App`.
3. Start `src/LiveAI.App/bin/Debug/net10.0-windows10.0.19041.0/LiveAI.exe`, as administrator if it ran that way before.
   The ok-use tools can stop and start it elevated. `tools/run-dev.ps1` waits for a key press, so do not use it here.
4. Check that the process runs and that the log in `%APPDATA%\LiveAI\logs` shows a clean start.

The Claude desktop app sees a private, outdated copy of files in `%APPDATA%\LiveAI`. Read or change the settings there
only through a tool outside it, such as ok-use, and only while LiveAI is stopped.

# LiveAI integration testing

The user authorizes sending harmless test messages through LiveAI and its chat integrations without asking again. This includes generated test images and follow-up prompts to verify delivery, history and replies. Prefer the existing **LiveAI test reply** chat in the **wow forever** ChatGPT project when testing Codex Desktop. Use synthetic data, avoid private screen content, and leave unrelated conversations untouched.

## Release downloads

Keep MirrorChyan and GitHub release checks and downloads disabled during routine work, including partial downloads and CDK queries. Only contact a service when the user explicitly requests it or a change to the related functionality requires live verification. Prefer offline tests. When needed, use a targeted test filter and scope the opt-in to that command with `dotnet test --environment LIVEAI_LIVE_MIRROR=1` for MirrorChyan or `--environment LIVEAI_LIVE=1` for GitHub. The mirror upgrade test needs both because it downloads the older release from GitHub.
