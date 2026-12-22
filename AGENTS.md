# Running LiveAI

The user runs a daily copy of LiveAI from `E:\Apps\LiveAI-Daily`, with the settings and logs in `%APPDATA%\LiveAI`.
Do not stop, restart, replace or refresh it unless the user asks. Builds and tests in this repository do
not need it closed. Finishing a job does not include refreshing it. See `tools/daily-copy.md`.

The user authorizes stopping a development LiveAI without asking, when a build or a check needs it. This covers only a
`LiveAI.exe` whose full path is inside this repository. Check the path and stop that process by its id, never by name. If
the path cannot be read, the process probably runs as administrator. Read it with an elevated tool such as ok-use, or
leave the process alone. Never stop Codex Desktop or other programs.

## Checking the running app

1. Stop the development copy, if one runs, as described above.
2. Run `dotnet build src/LiveAI.App`.
3. If `.cache/dev-config/config.json` does not exist, create it with `{ "check_updates": false }`.
4. Start `src/LiveAI.App/bin/Debug/net10.0-windows10.0.19041.0/LiveAI.exe` with
   `--config-dir "<repo>\.cache\dev-config"`, using the full path. Always pass this option, or the development copy uses
   the user's own settings. Start it as administrator only if the check needs that; the ok-use tools can do so.
   `tools/run-dev.ps1` can wait for a key press, so do not use it here.
5. Check that the process runs and that the log in `.cache/dev-config/logs` shows a clean start.
6. Stop the development copy when the check is done. Both copies react to global shortcuts, so while the daily copy runs,
   do not press them unless the development copy has different ones.

The Claude desktop app sees a private, outdated copy of files in `%APPDATA%\LiveAI`. Read or change the settings there only through
a tool outside it, such as ok-use, and only while LiveAI is stopped.

# LiveAI integration testing

The user authorizes sending harmless test messages through LiveAI and its chat integrations without asking again. This includes generated test images and follow-up prompts to verify delivery, history and replies. Prefer the existing **LiveAI test reply** chat in the **wow forever** ChatGPT project when testing Codex Desktop. Use synthetic data, avoid private screen content, and leave unrelated conversations untouched.

## Release downloads

Keep MirrorChyan and GitHub release checks and downloads disabled during routine work, including partial downloads and CDK queries. Only contact a service when the user explicitly requests it or a change to the related functionality requires live verification. Prefer offline tests. When needed, use a targeted test filter and scope the opt-in to that command with `dotnet test --environment LIVEAI_LIVE_MIRROR=1` for MirrorChyan or `--environment LIVEAI_LIVE=1` for GitHub. The mirror upgrade test needs both because it downloads the older release from GitHub.
