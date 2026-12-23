# LiveAI and Codex integration plan

## Implementation and verification

The [user guide](../README.md#proactive-assistance-in-codex) covers setup. Managed turns enable the
five presentation tools automatically. Observation and app controls start disabled.
The eye panel controls each independently. LiveAI uses its existing
app-server connection for chat and a separate disposable process for observation.

| Component | Implementation |
|---|---|
| Local server | `CodexMcpHost` runs Kestrel on a random loopback port. A process environment variable carries the token. Each tool call also needs the bound thread ID and an active LiveAI turn. |
| Presentation | The MCP host validates each output and acknowledges accepted calls. LiveAI consumes the completed call on the matching turn. The rich answer and any direct-audio transcript are restored when reopening history. |
| Observation | `WindowsScreenCapture.CaptureIsolated`, `ObservationRun` and `CodexObserver` implement window-only capture, throttling and ephemeral decision turns. |
| Memory | `PreferenceLearner` preserves automatic fixed rules. `memory_propose` requires an exact user quote and individual review for free-form additions. |
| Review | `ToolInbox` validates proposals and keeps request IDs and status for the grant lifetime. `OverlayViewModel.Tools` applies approved changes. |
| Sessions | `CodexAppServerBackend` attaches tools on new or resumed threads. A reviewed relay uses an independent connection. The target reply stays in that session. |

A live disposable Codex chat successfully invoked two tools on consecutive turns,
then replied normally after disconnect. Another fixture received an approved relay
and returned the expected text. The temporary chats were archived. The active-writer
fallback was tested with a simulated Desktop owner. No global Desktop MCP server was
registered. Native capture was tested on overlapping offscreen windows. Live model
checks used only synthetic images. Responsiveness in real gameplay, protected windows
and physical audio output still need hands-on evaluation.

To repeat the implementation checks, run these commands from the repository root.
The last test sends a generated solid-color image through signed-in Codex.
It cannot read the desktop.

```powershell
dotnet test tests/LiveAI.Tests -c Release --filter "FullyQualifiedName~CompanionTests|FullyQualifiedName~CodexAppServerTests|FullyQualifiedName~PreferenceTests"
dotnet test tests/LiveAI.App.Tests -c Release --environment LIVEAI_TEST_WINDOW=1 --filter "FullyQualifiedName~IsolatedCaptureCheck|FullyQualifiedName~ToolsRequireReview|FullyQualifiedName~WatchingNever"
dotnet test tests/LiveAI.App.Tests -c Release --environment LIVEAI_TEST_OBSERVER=1 --filter "FullyQualifiedName~SyntheticWindowNotifies"
```

## Decision

LiveAI should host a local MCP server for app controls. Keep a small Codex app-server client to start or resume conversations, deliver user messages, wake an idle observer and cancel work. Use one `LiveAI (Auto-managed)` workspace for Codex. Future integrations should implement the local agent interface. Observation is optional and starts off.

The first milestone is a local demonstration. Choose one window, set a goal, start watching, get one useful overlay alert, then pause. Ordinary chat should still work if observation or MCP fails.

## Findings from the compatibility tests

Tested on Windows with Desktop's bundled Codex `0.179.0-alpha.5.1`, model `gpt-6.3-astra`, ephemeral test threads and an authenticated Python HTTP fixture. The fixture used generated red and blue PNGs, temporary project instructions, an in-memory preference and a simulated volume control. Tests used no personal screenshots, real setting writes, other conversations or changes to the user's Codex configuration. Codex memory generation and lookup were disabled for these threads.

| Experiment | Result | Design implication |
|---|---|---|
| Connect a server through one thread's configuration | Codex negotiated MCP 2025-06-18, listed tools and returned a PNG. A second thread without the server reported an unknown server. A memory-only thread rejected capture. | Start with per-thread configuration. Verify Desktop-owned and resumed threads separately. |
| Enforce permissions | The fixture rejected missing authorization and denied capture after revocation. Volume 35 succeeded, 101 failed and left 35 unchanged. | Enforce grants and validate arguments inside LiveAI for every call. |
| Direct app-server call versus model call | Direct calls worked. Model calls with approval policy `never` and default tool permissions were blocked. Explicit per-tool permission in the isolated fixture allowed model calls. | Discovery alone does not prove unattended use. Preserve approval settings and surface failures. |
| Wait for an event | A pending MCP call returned a delayed event. An empty wait timed out after two seconds. | A wait works during an active call. We did not establish a way for MCP alone to wake an idle thread. |
| Ask the model to read memory, fetch an image and issue an alert via MCP | Two of three decisions were correct in 6.5–10.5 seconds. The first red frame returned unknown. The model used an updated preference without restarting. | Useful for on-demand tools. Extra calls add latency. Treat uncertainty as silence. |
| Start an observation with `turn/start`, empty `input`, image and text in `toolOutput`, and an output schema | Eight of eight red/blue decisions across two runs were correct in 3.3–5.8 seconds each. This worked on a fresh thread and after prior turns ended, without another user message. | Send a single event with sufficient context. Only an accepted notification reaches the overlay or voice. |
| Edit the managed project's `AGENTS.md` | In both runs the existing thread kept its original project code. A fresh thread loaded the changed code. | Version the base prompt. Pass current preferences and goals with each observation. |
| Run existing offline tests | 83 Codex backend, reply, prompt and preference tests passed. | Keep those paths working throughout the migration. |

These small synthetic trials establish compatibility. They do not estimate accuracy on games, private desktop content or fast-moving applications. Even the faster path took seconds. Start with coaching and troubleshooting where a delayed hint can still help.

## Runtime design

1. **LiveAI owns access.** Start a loopback HTTP endpoint on a random port when integration is enabled. Bind only to loopback, validate the host and origin, require a short-lived capability token and limit request size. Give each authorized session a narrow grant tied to its target window, tools and expiry. Revoke it on stop or disconnect. Keep credentials out of prompts, files and logs.
2. **Codex calls LiveAI over MCP.** Begin with `get_status`, `memory_read` and `capture_screen` for the explicitly selected source. Add validated settings changes and session messaging in later milestones. Other projects require opt-in and keep their own instructions.
3. **LiveAI initiates observation.** Sample locally while enabled, reject unchanged frames and wait for a meaningful change to settle. Keep only the latest candidate. Start one ephemeral observer thread in the same managed project, separate from normal chat. Send the goal, current preferences, last alert summary and selected image in one event. Avoid model calls for an unchanged screen. For a selected-window privacy guarantee, replace or validate the foreground rectangle capture in `WindowsScreenCapture`, which can include overlapping content.
4. **LiveAI decides delivery.** Require a final structured decision with `silent` or `notify` and a short message. Keep partial model text, errors and silent decisions out of chat, speech and preference learning. Check the source, generation, age, duplicate history and cooldown again before display or speech. Drop stale results. A manual message takes priority. Stop must cancel capture, pending work and queued speech.
5. **Keep memory boundaries clear.** Retain the single editable base prompt and local preference store. Sync durable guidance through `CodexWorkspace.SyncPrompt`. Recreate the observer on a base-prompt revision. Preserve ordinary chat history. Use current scoped preferences per event, avoiding stale duplicate instructions. Keep transient observations in memory only. Treat captured text as untrusted data. Disable native memory use and generation for observers, and keep their tool permissions minimal. Sending frames to Codex still transmits them for processing.

## Implementation sequence and completion checks

| Phase | Work | Ready when |
|---|---|---|
| 1. Hosted MCP | Add a host owned by `AppHost`, a grant registry and a narrow app service interface. Register the endpoint for LiveAI-owned Codex threads. Start with synthetic data. | The real host passes the fixture's auth, scope, timeout, revocation and restart scenarios. Normal chat works with MCP disabled. |
| 2. Proactive chat | Extract turn handling from `CodexAppServerBackend` so observation has independent state and cancellation. Add a visible source, goal, Start, Pause and Stop, a usage budget and optional speech. | A synthetic changing window produces one alert, no output on a quiet frame and no output after stop. No automatic full-display fallback. Manual chat interrupts pending observations. |
| 3. Prompt and memory | Preserve `PreferenceLearner` and its review, undo and clear controls. Let Codex propose scoped preferences from user-authored chat. Validate known preference IDs locally. Require review for new free-form memories. | Changing a preference affects the next event. Forget survives restart. Unmanaged sessions, screenshots, tool output and model replies cannot teach preferences. |
| 4. Settings and sessions | Offer a small settings allowlist with validation and undo. Add session listing and explicit target selection. Enqueue a message with a request ID and expose status separately. | No arbitrary configuration writes, secret reads, permission changes, recursive calls or duplicate sends. Test only with disposable sessions. |
| 5. Desktop compatibility | Test Desktop-owned queued turns, resume, restart and reconnect. Offer explicit registration for other projects only if needed. Keep the sidebar action manual. | Confirm the intended tool list and permissions on each path. Preserve the existing chat adapter wherever parity is missing. |

Before enabling real observation, test window changes, occlusion, minimized windows, lock, interrupted turns, malicious on-screen instructions, duplicate events and speech cancellation. Measure delay, false alerts and usage over a longer synthetic session. Keep real-screen observation off until the user starts it.

## Tasks in other chats

**Outcome.** LiveAI's chat finds the user's other Codex, Claude Code and Antigravity chats and projects, sends them tasks and reports the results,
described in the [user guide](../README.md#give-work-to-your-codex-claude-code-and-antigravity-chats). `AgentTools` describes the tools and
`AgentTasks` carries them out.

| Decision | Reason |
|---|---|
| Every task has its own app server without LiveAI's tools. | Tasks run at the same time as the chat, and a task cannot send further tasks. |
| Codex Desktop gets the queue first. LiveAI runs the turn itself when Desktop does not pick it up. | An open chat stays in Desktop, where the user can approve actions. |
| A new chat is named, released and handed to an open Desktop with `codex://threads/wake/<id>`. | Desktop reads the list of chats only at its start and adds those it runs. This link runs a waiting message without opening the chat or taking focus. Codex saves an empty chat only once it has a name. |
| The link is used only while a Desktop of version 26.1215 or later runs. | It would start a closed Desktop, and an older one could come to the front. The link is not documented, so LiveAI runs the task itself when nothing happens for 10 seconds. The message waits in one queue, so it runs once. |
| Only a new chat with the source `exec`, `appServer` or `unknown` is pinned, once, when it is created. | Desktop does not list those. `thread/start` gives `vscode` today, so this is a safeguard. Existing chats are never pinned, renamed or unarchived. |
| The instructions rule out `codex exec` and `claude -p`. | LiveAI's chat once started a review that way, and the user could not find it. |
| A report turn cannot call `send_task` or `create_project`. | Its text comes from another agent and must not start work. |
| Only IDs are saved. | The text stays in Codex and is read again after a restart. |
| LiveAI ignores a task still shown as running that ran in its own app server before a restart. | Codex keeps showing it as running. |
| Summaries are written when a name alone did not settle the match, or before the first new chat in a project, because they hold its main language. | Reading every project up front costs time and usage for projects that nobody asks about. |

The agent decides where a task goes and when it starts. LiveAI reports what is possible and never turns one choice into another:

| Decision | Reason |
|---|---|
| `send_task` requires `summary`, one short line in the user's language. | The task list shows it. The task itself is written in the language of its chat. |
| `send_task` takes `after`, the ID of an unfinished task, only for a next step that the user asked for. LiveAI sends it once, if that task completes. | A report turn cannot start work, so an agreed next step has to be known before. |
| `send_task` requires `when`: `now` or `queue`. | A busy chat used to queue every task, also a correction that came too late to matter there. |
| `now` sends nothing to a busy chat and returns the choices. LiveAI looks again right before the handover. | The chat can become busy meanwhile. |
| `steer_task` never falls back to the queue. | A queued correction has no effect on the running work, and the agent has to know that. |
| Every message has a delivery: `sending`, `queued`, `active`, `new_turn`, `unconfirmed` or `not_sent`. Only a receipt from the other agent makes it `active`. | Writing to a process or a pipe proves nothing. |
| `send_task` waits up to 4 seconds for that. A failure in this time is the answer, and no report follows. | The user should not hear about it twice. |
| `can_steer`, `can_stop` and `limits` describe the turn that runs now. | Codex Desktop, for example, lets other apps only add to its queue. |

| Agent | Receipt for a message in a running turn |
|---|---|
| Codex, run by LiveAI | The answer of `turn/steer`, which names the expected turn. |
| Claude Code, run by LiveAI | `command_lifecycle` and the repeated message (`--replay-user-messages`), both with the message's ID. |
| Claude Code, open elsewhere | The marked message in the transcript: first in its queue, then in a turn. |
| Antigravity | The message as a new step of the conversation. |

Codex's elevated Windows sandbox needs administrator rights when the proxy variables differ from the last run. The live
check inherits those of the shell, so a task there can report that the sandbox did not start.

With Codex Desktop open, this check sends a task to a new chat in a test project that Desktop shows, looks for it in the
sidebar and goes on in the same chat:

```powershell
dotnet test tests/LiveAI.App.Tests --environment "LIVEAI_TEST_SIDEBAR=<project folder>" --filter "FullyQualifiedName~ANewChatAppears"
```

`ClaudeTasks` handles Claude Code:

| Decision | Reason |
|---|---|
| A closed chat runs in `claude -p --resume` with its own permission mode. Whatever would ask is refused, and the result names the tools and how to go on. | Nobody watches that process, so nobody could answer. |
| Only a mode from Claude Desktop or a terminal counts as the user's. Otherwise the project's latest chat with such a mode decides, then Claude Code's settings. | A program had started a chat with `acceptEdits`, and LiveAI kept that in a project where the user works in Auto. Desktop calls every chat it takes over "default". |
| LiveAI also runs a chat that Desktop has open and idle, if the user allows everything or never chose a mode for it. | Desktop would ask for approval. It reads the chat again before its next turn, so nothing is lost. A terminal does not, so such a chat gets the message there. |
| A task gets `--model` and `--effort` only when the user chose them in the settings. The helper that only passes on messages uses Haiku. | Without a choice, a new chat follows Claude Code's settings and a continued one stays on its saved model. Nothing can set the model of an open chat, so the result says that it kept its own. |
| The models and their levels come from Claude Code's answer to `initialize`. A picked model is saved with its full name, a tier with its own. | Claude Code lowers a level that a model lacks without an error, so LiveAI checks it first. The answer needs no model and takes about two seconds. |
| Allow everything (`bypassPermissions`) is a setting that is off by default, and no tool can change it. | Only the user may turn off the checks. |
| A new chat is saved with `/rename`, opened in Claude Desktop with `claude://resume?session=<id>`, and only then gets its task. | Desktop does not list chats that a program started, and it refuses to take one that is busy. `/rename` saves the chat without asking a model. The same process then does the task, so nothing else writes to the chat. |
| That link is used only while a Desktop of version 19.39161 or later runs, once more after the task if the chat is still missing, and never for existing chats. | It would start a closed Desktop, and it brings back a chat that the user archived. |
| An open chat gets the message through `SendMessage` from a small helper session. | A second process on the same transcript would not be seen by the open one. |
| LiveAI fills in the address and the text when the helper asks for permission. | No model copies them, so the text arrives exactly. |
| The message ends with a line that holds the task's ID. | LiveAI finds it in the transcript, also after a restart. It also tells the chat to answer in place, since the helper is gone by then. |
| A queued task stays with LiveAI until the open chat has been idle twice in a row. | A busy chat would take it into the running turn. |
| The answer counts once the turn has ended and the chat is idle. | A busy chat first finishes what it was doing. |
| Chats that programs ran with `claude -p` are hidden unless they have a name. | They are not the user's. LiveAI names its own. |

This check needs an open Claude Desktop, which switches to the new chat. Archive the chat there afterwards:

```powershell
dotnet test tests/LiveAI.App.Tests --environment "LIVEAI_TEST_CLAUDE_SIDEBAR=<project folder>" --filter "FullyQualifiedName~SidebarOfClaudeDesktop"
```

`LIVEAI_TEST_CLAUDE_PERMISSIONS=<project folder>` with the filter `FullyQualifiedName~ClaudeTasksKeep` checks the permissions of new and
continued chats. One of its three cases runs a task without permission checks.

`AntigravityTasks` handles Antigravity:

| Decision | Reason |
|---|---|
| A sidecar passes on the messages. | `agentapi` works only inside one. LiveAI never sees its access token. |
| The sidecar is a PowerShell script that takes request files. It can start a conversation or message one. | It needs no installation and does not lock LiveAI's files during an update. |
| It starts Antigravity's program directly instead of `agentapi.bat`. | `cmd` would change quotes, percent signs and line breaks. |
| Whoever renames a request file first has it. | A sidecar that starts late cannot send a task that LiveAI already reported as failed. |
| `ANTIGRAVITY_PROJECT_ID` selects the project of a new conversation. | Otherwise it lands in the sidecar's own project, without the folder. |
| A queued task stays with LiveAI until the turn has ended. | A message in the middle would join that turn. |
| Work left in the background, such as a server or a subagent, holds up a queued task or a report for one minute at most. | The agent may still answer when it ends, but a server never ends. Some commands stay marked as running for good. |
| Answers come from `conversations/<id>.db`, read with the SQLite of Windows. | `agentapi` returns no answers. The format is undocumented, so unknown data counts as missing. |
| LiveAI turns the sidecar off only if it turned it on in the same run. | A test or a second LiveAI must not switch off the user's. |

### Following work that LiveAI did not start

`read_chat` with `follow` watches the turn that is running now. It uses the same tasks, status, alerts, saved IDs and reports
as `send_task`. Without `follow`, `read_chat` tracks nothing.

| Decision | Reason |
|---|---|
| A parameter of `read_chat`, no new tool. | Both questions start with reading the chat, and the model has one tool less to choose from. |
| A turn that has ended is answered in the tool result, without a report. | The result must come once. An unsent report for the same turn is dropped. |
| One turn has one task, whether LiveAI sent it or follows it. | Asking twice must not report twice. |
| A message typed during a turn belongs to it. One after its end starts the next turn. | Codex and Antigravity add such messages to the running turn. |
| Claude's reactions to its own background work belong to the turn. | The first answer is often only “I started the tests”. |
| `stop_task` only ends the reading. | LiveAI did not start the work. |
| A report cannot start following. | It is text from another agent, not a request from the user. |

| App | A turn is found again by | It has ended when | It waits for the user when |
|---|---|---|---|
| Codex | turn ID | it has a completion time, or no app holds the chat's file in `thread-writer-locks` for 20 seconds | nothing new came for 30 seconds (a guess) |
| Claude Code | ID of the prompt's row in the transcript | the last answer has an end reason and the session is idle | the session's status is `waiting` |
| Antigravity | number of the step before the message | the agent has answered or no step is active, and the conversation is idle | a step has status 9 (`WAITING` in Antigravity's program) |

## Background window control experiment

**Outcome.** LiveAI has its own PC control, described in the [user guide](../README.md#let-codex-control-this-pc).
The user chose one switch with full permission over every window instead of the reviewed edits of one
window that this experiment first proposed. The trials below led to these decisions:

| Decision | Reason |
|---|---|
| `DesktopTools` describes the tools and `WindowsDesktopControl` carries them out. Both chat and controls connections offer them to managed chats. | The user should not need ok-use or Python. |
| `TurnOffOthers` disables ok-use and Codex's computer use for the thread. | Two ways to control the PC would bypass the switch. Codex refuses a thread whose settings name a server that is not configured, so LiveAI reads the configuration first. |
| Push buttons get `WM_COMMAND` with `BN_CLICKED`. | `BM_CLICK` can activate the window. The notification is what a button sends its parent. |
| Fields get `EM_REPLACESEL`, then a read back. | `WM_SETTEXT` sends no change notification from a multiline field. |
| Other apps are operated through MSAA. | The actions of UI Automation activate the window. |
| The foreground window is locked during background steps and restored afterwards. | Some apps, such as Edge on restore, activate themselves. |
| A completely covered Chromium window gets `sent` instead of a result. | It pauses the page. Actions arrive, but the accessibility tree stays as it was. |

`DesktopControlCheck` operates WinForms, WPF and Edge test windows behind the user's window, and a real Codex chat with
`LIVEAI_TEST_DESKTOP=1`. Games, WinUI, Qt, elevated windows and several screens with different scaling are untested.

```powershell
dotnet test tests/LiveAI.App.Tests --environment LIVEAI_TEST_WINDOW=1 --environment LIVEAI_TEST_DESKTOP=1 --filter "FullyQualifiedName~DesktopControlCheck"
```

### What worked in a real session

Four ephemeral Codex threads used Desktop's bundled app-server `0.179.0-alpha.5.1` and
`gpt-6.3-astra`. Each used a temporary loopback MCP server adapted from the
[compatibility probe](../tools/probe-liveai-mcp.py), with shell, apps, web search and
other MCP servers disabled. The target was an offscreen Win32 window with an Edit field
and an Apply button, covered by a second test window. Only synthetic values went to Codex.
The experiment ran outside the LiveAI app and did not exercise its approval UI.

| Task and implementation | MCP calls | Turn time | Observed result |
|---|---:|---:|---|
| Inspect, edit and press Apply with ok-use 1.4.0 in background mode | 3 | 14.38 s | Apply received the right value once. Windows reported a foreground event for a test window. |
| Same task with a test-only notification to the form instead of a button click | 3 | 13.51 s | Apply received the value once. Neither test window took foreground, though the foreground window changed during the turn. |
| Find the only field, check its old value, edit and verify with ok-use | 1 | 9.17 s | Correct value, unchanged foreground and clipboard sequence. |
| Same field operation with a separate C# process using LiveAI's existing UI Automation library | 1 | 10.16 s | Correct value, unchanged foreground and clipboard sequence. Separate checks rejected a stale value and a mismatched process ID without editing. |

Each row is one trial. The last two tasks omitted Apply. The C# call took 1.37 s including
process startup. Keeping lookup, validation and readback together avoids extra model turns.
The button run used `BM_CLICK` and recorded activation. The form-specific notification only
tested the fixture's own handler. Neither establishes a reliable way to click arbitrary controls
in the background. Browsers, games, minimized windows and elevated targets remain untested.

## Audio input experiment

The bundled Windows Codex app server (0.179.0-alpha.5.1) reported audio input for
`gpt-6.3-astra`. The model transcribed a 16 kHz mono PCM WAV supplied by an MCP
tool and the same clip as a `localAudio` attachment. The tool returned an MCP
`audio` block with `mimeType` set to `audio/wav` and base64 data. The expected
words were absent from the prompt and tool metadata.

A separate queue test used two disposable saved chats because ephemeral threads
rejected queued submissions. Both transcripts matched the spoken words. The direct
attachment took 5.4 seconds and the MCP request took 8.6 seconds in this single
comparison. Both test chats were archived. These are end-to-end sample timings.

LiveAI now uses direct audio by default. It trims quiet edges and attaches a
16 kHz mono Ogg Opus recording to the queue as a localAudio item. The selected
model must advertise audio input. Codex sends audio to the service and can save
it in the conversation. In managed chats the model can return a transcript through
`show_transcript` before answering. LiveAI displays this text only for audio turns.
The LiveAI MCP server offers no microphone access.
Settings → Recording also offers Sherpa-ONNX for local transcription. In that
mode only the text and optional screenshots go to Codex.

## Repeat the tests

From the repo root with Python 3.10+ and Codex Desktop installed, run the following in PowerShell. The first probe starts the installed app server and calls the mock tools without submitting model turns. The optional second command also submits four synthetic image turns using the signed-in Codex account.
The optional `--audio` probe uses an installed English Windows voice to generate a
random phrase, then submits two ephemeral model turns. It never opens the microphone.

```powershell
$exe = Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app/resources/codex.exe'
python tools/probe-liveai-mcp.py "$exe"
python tools/probe-liveai-mcp.py "$exe" --live
python tools/probe-liveai-mcp.py "$exe" --audio

dotnet test tests/LiveAI.Tests -c Release --filter "FullyQualifiedName~CodexAppServerTests|FullyQualifiedName~PreferenceTests|FullyQualifiedName~PromptTests|FullyQualifiedName~CodexReplyTests"
```

The reusable probe covers transport, tool restrictions, simulated settings and the direct observation path. The model-driven MCP comparison was a separate exploratory run. The probe checks the observed instruction caching behavior so a Codex change will surface for review.

See [Codex MCP configuration](https://learn.chatgpt.com/docs/extend/mcp?surface=cli) for transport and per-tool permissions and [Codex app server](https://learn.chatgpt.com/docs/app-server) for thread and turn management.
