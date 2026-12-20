# LiveAI

Ask ChatGPT Web or Codex about what is on your screen without leaving your game.
Hold a key, speak and release. LiveAI sends your words with an optional screenshot, shows the
reply in a small overlay and can read it aloud.

This is the .NET / Avalonia rewrite of the Python app (`live-gpt`). It runs on Windows today
and is organised so macOS and Linux can be added without touching the chat logic.

## Using it

| Shortcut (default) | What it does |
| --- | --- |
| Hold **Right Alt** | Talk; on release your words are sent with a screenshot |
| Hold **Right Ctrl** | Talk; only your words are sent |
| Tap **Right Shift** | Add a screenshot to the next message (expires after a minute) |

While a reply is in progress, type a follow-up to switch **Stop** to **Send**.
Press **Enter** or click **Send** to interrupt the reply and send the new message in the
same chat. The partial reply stays in the overlay. Clear the text to bring **Stop** back.

In **Settings → Recording**, choose a model and click **Download** once. A check mark
means the model is installed. You only need one.

| Dictation | Model | Download |
| --- | --- | ---: |
| Mandarin and English, including both in one sentence | X-ASR INT8 (default) | 168 MiB |
| Mandarin only | Paraformer | 213 MiB |
| English, prioritize accuracy | Parakeet 0.6B v2 | 631 MiB |
| English, prioritize speed | Parakeet 110M | 437 MiB |

Saved SenseVoice Small selections now use X-ASR. Saved Zipformer CTC selections now use
Paraformer. Download the replacement model if it has no check mark. NeMo Conformer
remains available while selected.

In **Settings → Reading aloud**, new profiles use **Windows native** when Windows
provides a speech voice. Pick an installed voice by language and click **Test the voice**.
If Windows speech is unavailable, LiveAI uses the chat site's reader or leaves automatic
reading off for Codex. Existing reader selections are preserved.

For replies that mix Mandarin and English, choose **sherpa-onnx · Kokoro INT8** and
click **Download** once (168 MiB). It runs offline on the CPU. Pick a voice by name,
sex and accent, then try the bilingual preview. LiveAI gives the 100 numbered Mandarin
voices display names and keeps Kokoro's names for Maple, Sol and Vale.
**audio.cpp** remains available for voice cloning.

**Recording** and **Reading aloud** share one **Download from** preference for sherpa-onnx.
Choose ModelScope, Hugging Face or hf-mirror in either place. The default is ModelScope
for Simplified Chinese and Hugging Face otherwise. If a source lacks a file or fails
verification, LiveAI tries the other sources and checks each file's SHA-256 before installation.

On first start, open **Settings → Chat and browser** and sign in to ChatGPT Web or select
**Codex**. LiveAI imports settings and the browser profile from the Python app
(`%APPDATA%\Live GPT\config.json`) on first start. Close Live GPT first to release its browser profile.

### Choose a conversation and project

Click the conversation name in the overlay to open **Recent chats**. Hover over a shortened
title to see the full name. Use **New chat** to start a separate conversation.

- **Project** lets you search by name. Switching projects opens the latest chat or an
  empty draft if there are no chats. This doesn't send an opening prompt. LiveAI uses
  the latest activity time when available and otherwise follows the order in the
  project's chat list. The selection also filters **Recent chats**.
  Choose **None** under **Project** to clear the filter and open a blank draft.
  The previous conversation stays in **Recent chats**.
- **Codex** lists local projects and folders with saved chats. Hover over a folder to see its path.
- **ChatGPT Web** lists sidebar projects. If a project has no visible chat links, LiveAI
  checks its page in a temporary background tab.

### Proactive assistance in Codex

Click the **eye** in the overlay header. Select a **window** in the screenshot picker,
enter a goal such as “Tell me when the download finishes”, choose a check limit and
click **Start watching**. The green indicator shows the selected window. **Pause**
suspends capture and keeps the remaining budget. **Stop watching** ends the session.
Select **Speak alerts** to use a configured local voice.

Observation starts off. LiveAI compares window images locally and sends a settled first
view and significant changes to Codex. Each check uses your Codex account. The default
limit is 12 checks, with at least 15 seconds between them. A run expires after an hour.
Hints can take several seconds. Hidden, minimized, protected and some accelerated
windows can stop capture. There is no desktop fallback. Manual chat takes priority.
Only accepted hints appear in the overlay. The observer uses a separate ephemeral
thread in the managed project, with Codex memory disabled.

### Give the current Codex chat access to LiveAI

In the same eye panel, select **Enable for this chat**. On the next message sent through
LiveAI, the chat can read basic settings and, in managed chats, enabled preferences.
During observation it can request the selected window within the same check budget.
Sharing a window sends its contents to Codex. Choose a window without sensitive information.

- Ask to change auto-hide or the pet idle timeout. Review the proposal, then approve
  or decline it. The panel offers **Undo setting change** after approval.
- Choose **Allow messages to** to expose one other chat from the recent list. Check
  the destination and text before approving a send. The receiving session may act on
  that message. Its reply stays there.
- In a managed chat, Codex can propose an additional preference based on your latest
  message. Check the quoted evidence and the suggested wording before approving it.
  Up to 12 reviewed preferences are shared across managed projects. Use **Settings →
  Prompt** to forget or undo them.

**Disconnect tools**, switching chats, hiding the overlay or waiting one hour revokes
access. LiveAI hosts MCP on a random loopback port and configures its own Codex
connection per chat. It leaves global Codex configuration alone. A conversation owned
by Desktop may continue with ordinary chat only. Try a fresh LiveAI chat in that case.

### Edit the prompt

**Settings → Prompt** contains one editable prompt shared across providers and interface
languages. The general-purpose default handles dictation silently, gives quick directions
during gameplay and allows detailed answers for writing, programming and research.
Edits save automatically. **Sync now** applies them immediately. **Restore default** uses
the current interface language. Clearing the text disables instructions and learning.

### Learned preferences

**Learn preferences** is on by default. LiveAI checks short English and Chinese requests
after successful replies in the overlay’s managed chats. For example, “From now on, keep
coding answers short” takes effect after one reply. Two requests for the same style also
count, even across restarts or providers. LiveAI skips one-off requests marked “this time”,
interrupted exchanges and imported history.

The learner uses local rules for length, formatting, examples, sources, units and answer
language. It can distinguish gaming, programming, research and comparisons. It stores up to
12 learned and 12 pending preference IDs in settings. Automatic learning saves only
these IDs. Reviewed additions store the wording you approved. Check **Settings → Prompt** to review
the rules, forget one, clear them or undo the last change. Turning learning off keeps the
saved preferences but stops applying them.

Both providers receive the same base prompt and relevant preference rules in a separate
section of their project instructions. Codex syncs its managed folder and uses the latest
instructions when LiveAI starts or resumes a managed thread. ChatGPT Web syncs while active
or when next opened. A chat already open in another client may need a new conversation
to pick up changes. Session controls are enabled separately in the eye panel.

### Prompt migration and sync

When upgrading, LiveAI imports the selected prompt for the current language. It keeps the old
library in `legacy_prompts` in `config.json` for recovery. The active setting is `prompt`.
A custom prompt stays the same when you change the interface language.

**ChatGPT Web** opens a new chat in **LiveAI (Auto-managed)** after sign-in. LiveAI creates
the project if needed and saves the prompt under **Project settings → Instructions**.
While using ChatGPT Web, edits sync in a background tab and clearing the prompt clears
the project instructions. The first message is your question. Other projects and standalone
chats keep their own instructions. The ChatGPT project and the local Codex project are separate.

If the game runs as administrator, Windows hides its key presses from normal apps; run LiveAI
as administrator too (LiveAI warns when this happens).

### Start a LiveAI project chat

Choose **New chat** in the overlay. Codex remembers its last saved chat.
Older chats stay in their original folders and remain available from **Recent chats**.

**Codex** uses one local **LiveAI (Auto-managed)** project under `projects/codex` in
LiveAI’s settings directory. Existing projects keep their original folder and history. To show the project in Codex Desktop, choose **Settings → Chat →
Add to Codex sidebar**. This opens a blank draft and Desktop may ask you to trust the
folder. Startup, reconnects and prompt sync leave the sidebar alone.

LiveAI syncs the prompt to the project’s `AGENTS.md` so new chats started in Desktop
can use it too. Edit the text in LiveAI. Sync leaves an unrelated instructions file
untouched and reports a conflict. Editing the prompt keeps the same project and does
not send anything to existing chats.

LiveAI enables Codex’s local memory when starting or resuming a thread through its app server.
Codex shares this memory across local projects and can generate memories from eligible chats
in the background. This does not import ChatGPT memories or change your global Codex settings.
When Desktop handles a queued message, its own settings apply.

### Use Codex

LiveAI works with the local Codex chats that Codex Desktop and the Codex CLI share.
On Windows, LiveAI finds the installed Codex Desktop package and runs its bundled
`codex app-server`. Desktop can stay closed. No separate CLI installation or PATH
change is needed. If the bundled executable is unavailable, LiveAI looks for
`codex.exe` or `codex.cmd` on PATH.
Sign in to Codex first. LiveAI uses that login directly. Creating projects and applying
prompts requires no browser or separate ChatGPT sign-in.

1. In **Settings → Chat and browser**, set **Chat provider** to **Codex**. The page becomes **Chat**.
2. Choose **New chat** in the overlay, or click the conversation name
   to reopen a chat. LiveAI loads the last 10 turns of a chat.
3. Type a prompt or hold a talk shortcut. Speech is always recognized on this PC.
   Add screenshots with the camera button or **Right Shift**; typed prompts capture nothing automatically.
4. **Model** in the overlay applies to new chats and to messages LiveAI answers itself.

**Who answers.** LiveAI adds each message to the chat's Codex queue. If the chat is open in
Codex Desktop, Desktop answers it without coming to the front. LiveAI shows progress notes
and the final answer as Desktop saves them. Desktop may show its own notification.
LiveAI streams text directly for chats loaded in its own app server. For other chats, it
gives Desktop two seconds to pick up the message before trying to start the reply itself.
Stop withdraws a message that hasn't started, or stops a reply LiveAI is writing. It can't
stop a reply Codex Desktop is writing. In that case LiveAI stops following the old reply
and adds the new message to Desktop's queue. LiveAI declines any approval request in replies it writes,
so review approvals in Codex Desktop.

**Read aloud.** With a local voice selected, LiveAI skips tables and code blocks and reads the surrounding text.
For streamed replies, LiveAI waits for a paragraph or message to finish so it can recognize
tables and formatting. For Desktop replies, speech can begin when Desktop saves the first message.
Streaming voice models can start playing before the first sentence finishes synthesizing.

**Formatted replies.** Expand the overlay to see headings, emphasis, lists, tables,
links and code blocks. Subtitles and local speech use plain text.
Markdown images appear as links and open only when clicked.

The queue API is experimental in the Codex CLI, so a Codex update may change it.

## Building

Requires the .NET 10 SDK. Browser mode uses Chrome or Edge.

```powershell
dotnet build LiveAI.slnx
dotnet test tests/LiveAI.Tests
dotnet run --project src/LiveAI.App
```

### Testing a live chat

Close LiveAI first so its signed-in browser profile is available. The opt-in test syncs
your configured prompt to the managed ChatGPT project and checks that ChatGPT echoes
a random test label. It leaves one test conversation in the project.

```powershell
dotnet test tests/LiveAI.Tests --filter FullyQualifiedName~LiveChatCheck --environment LIVEAI_LIVE_CHAT=chatgpt
```

### Working on the UI

| Option | Effect |
| --- | --- |
| `--demo` | Fill the overlay with a sample conversation; no browser and no shortcuts |
| `--snapshot <folder>` | Render the overlay and every settings page (English and Chinese) to PNG, off-screen, then exit (`--keep` stays open) |
| `--config-dir <folder>` | Use a separate settings folder |
| `--minimized` | Start in the tray (used by Start with Windows) |

```powershell
dotnet run --project src/LiveAI.App -- --snapshot shots --config-dir demo-config
```

## Releasing

`tools/build-release.ps1` builds everything a release carries into `dist\`. It needs Inno Setup 6
unless you pass `-SkipSetup`.

```powershell
./tools/build-release.ps1 -Version 0.1.1
```

| File | What it is |
| --- | --- |
| `LiveAI-v<ver>-setup.exe` | The installer, for a new install or an upgrade |
| `LiveAI-v<ver>-full.zip` | The whole app: a portable copy, and what an update reads from |
| `LiveAI-v<ver>-files.json` | Every file of this version with its hash |
| `SHA256SUMS.txt` | Hashes of the files above |

There is no separate update package, and a release is built without looking at the one before it.

Add a `## vX.Y.Z` section to `CHANGELOG.md` and push the matching tag: `.github/workflows/build.yml`
builds the packages, writes the release notes from that section, and publishes the release. Any other
push only builds and tests.

### Updating in place

LiveAI updates itself from **Settings → About → Updates**, and it does not download the package to do
it. A zip keeps an index of its contents at the end and compresses every file on its own, so the
updater reads the index with one HTTP range request, compares the file list inside the package with
the installed files by hash, and fetches only the files that differ — neighbours in one request, six
at a time. Whatever version is installed, the newest release alone is enough: an update costs what
actually changed, not what a chain of releases changed. Updating LiveAI 0.1.0 to 0.1.1 above fetches
about **1.2 MB of a 140 MB package**.

It downloads the whole package instead when the server ignores range requests, when so much changed
that fetching it piece by piece saves nothing, or when anything about the package does not add up.
Every fetched file is checked against its hash from the package's own file list.

Files are swapped while the app runs — each one is moved aside to `*.old` and deleted on the next
start — and a failure anywhere undoes the whole update. Settings, logs and the browser profile live in
`%APPDATA%\LiveAI` and are never touched.

With a Mirror酱 CDK entered in the same place, updates come from [Mirror酱](https://mirrorchyan.com)
instead, which is reachable from China; GitHub takes over whenever the mirror cannot be reached. When
the mirror offers an incremental package of its own, that is downloaded as it comes; until it has
built one, its copy of the full package is range-read just like GitHub's.

Publishing a stable release uploads its installer and full package to the mirror and syncs the release
notes, from `.github/workflows/mirrorchyan_release.yml` and `mirrorchyan_release_note.yml`. Both need
the `MirrorChyanUploadToken` Actions secret; without it they fail and the GitHub release is unaffected.

Tests skip live release checks by default, even with a saved CDK. Each Mirror酱 query with a CDK
counts against its daily download quota. To run a live check, opt in for that command only.

- Mirror酱 uses `dotnet test --filter MirrorCdkCheck --environment LIVEAI_LIVE_MIRROR=1`. Supply a
  CDK in `LIVEAI_MIRROR_CDK` or `mirror-cdk.local.txt` in the repository root (gitignored, one key per line).
- GitHub uses `dotnet test --filter LiveReleaseCheck --environment LIVEAI_LIVE=1`.

The end-to-end upgrade tests also require `LIVEAI_LIVE_FROM` set to an older release tag. Both
download that release from GitHub, so the mirror upgrade requires both opt-ins.

## Architecture

```
src/
  LiveAI.Core               net10.0, no OS-specific code
    Chat/                   IChatBackend, ChatGPT Web and Codex backends
    Updates/                In-app update: GitHub and Mirror酱 sources, range reads, applying
    Voice/                  sherpa-onnx recognition and synthesis, audio.cpp server, streaming LocalVoice
    Configuration/          AppSettings (same snake_case keys as the Python config.json)
    Localization/           English source strings, Simplified Chinese catalog
    Pets/                   Codex-format pets (pet.json + 1536-px sprite sheet)
    Platform/               Interfaces each OS implements
  LiveAI.Platform.Windows   Win32 implementations
  LiveAI.App                Avalonia UI: overlay, settings, tray, controls
tests/LiveAI.Tests          xunit tests for Core
assets/pets                 Bundled pets, copied next to the executable
```

**Chat backends.** The overlay sends a `ChatRequest` to the active `IChatBackend`.
History, model selection and web composer features are optional interfaces.
`CodexAppServerBackend` talks JSON-RPC to `codex app-server` over stdio and runs its
calls on one worker loop. The Claude Code and Gemini integrations need work and are
disabled. Configurations that selected either provider fall back to ChatGPT Web.

**Threads.** `ChatBrowser` runs every page operation on one worker loop and reports back through
events; the view models post them to the UI thread. Hotkeys are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind interfaces in
`LiveAI.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; add-screenshot fires on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, lossless WebP via SkiaSharp |
| `IAudioOutput` | WASAPI through NAudio |
| `ISystemVoice` | Windows.Media.SpeechSynthesis |
| `IMicrophone` | Local microphone input for sherpa-onnx |
| `IDesktopIntegration` | Focus restore, capture exclusion, elevation check, Chrome/Edge discovery, Run key |

### Adding macOS or Linux

1. Add `src/LiveAI.Platform.MacOS` (or `.Linux`) implementing the platform interfaces. Likely choices:
   - Hotkeys: `CGEventSourceKeyState` on macOS, or evdev / X11 on Linux.
   - Screen capture: ScreenCaptureKit on macOS, or PipeWire / X11 on Linux.
   - Audio output: CoreAudio, or PulseAudio through a cross-platform library.
2. Pick the implementation in `Program.cs` where `App.PlatformFactory` is set.
3. Change `LiveAI.App`'s target framework from `net10.0-windows…` to a multi-target with
   per-OS project references.

Core and the UI need no changes. `AppPaths` already uses each OS's conventional config folder,
and `AudioCppInstallation` already looks for `audiocpp_server` without `.exe`.

## Not ported yet

- HDR tone mapping of screenshots (the Python app used Desktop Duplication on HDR monitors).
  GDI capture clips HDR highlights.
- Pet downloads from the web; add pets by copying them into the pets folder instead.
