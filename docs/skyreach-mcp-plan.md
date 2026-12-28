# Skyreach and Codex integration plan

## Implementation and verification

The [user guide](user-guide.md#watching-a-window) covers setup. Managed turns enable the
five presentation tools and the four app control tools automatically. Observation starts
when the user asks for it in chat. Skyreach uses its existing
app-server connection for chat and a separate disposable process for observation.

| Component | Implementation |
|---|---|
| Local server | `CodexMcpHost` runs Kestrel on a random loopback port. A process environment variable carries the token. Each tool call also needs the bound thread ID and an active Skyreach turn. |
| Presentation | The MCP host validates each output and acknowledges accepted calls. Skyreach consumes the completed call on the matching turn. The rich answer and any direct-audio transcript are restored when reopening history. |
| Observation | `WindowsScreenCapture.CaptureIsolated`, `ObservationRun` and `CodexObserver` implement window-only capture, throttling and ephemeral decision turns. |
| Memory | `UserGuide` keeps one `AGENTS.md` for all agents. The chat adds, replaces, forgets and restores notes with the `remember` tool, and a review at the first start of a day adds what it missed. |
| App control | `AppTools` defines `app_status`, `list_settings`, `change_settings` and `app_action`. `AppControl` runs them on the UI thread. See [App control](#app-control). |
| Sessions | `CodexAppServerBackend` attaches tools on new or resumed threads. Work in other chats goes through [tasks](#tasks-in-other-chats). |

A live disposable Codex chat successfully invoked two tools on consecutive turns,
then replied normally after disconnect. The temporary chats were archived. The active-writer
fallback was tested with a simulated Desktop owner. No global Desktop MCP server was
registered. Native capture was tested on overlapping offscreen windows. Live model
checks used only synthetic images. Responsiveness in real gameplay, protected windows
and physical audio output still need hands-on evaluation.

To repeat the implementation checks, run these commands from the repository root.
The last test sends a generated solid-color image through signed-in Codex.
It cannot read the desktop.

```powershell
dotnet test tests/Skyreach.Tests -c Release --filter "FullyQualifiedName~CompanionTests|FullyQualifiedName~CodexAppServerTests|FullyQualifiedName~GuideTests"
dotnet test tests/Skyreach.App.Tests -c Release --environment SKYREACH_TEST_WINDOW=1 --filter "FullyQualifiedName~IsolatedCaptureCheck|FullyQualifiedName~CompanionOverlayTests|FullyQualifiedName~WatchingNever"
dotnet test tests/Skyreach.App.Tests -c Release --environment SKYREACH_TEST_OBSERVER=1 --filter "FullyQualifiedName~SyntheticWindowNotifies"
```

## Decision

Skyreach should host a local MCP server for app controls. Keep a small Codex app-server client to start or resume conversations, deliver user messages, wake an idle observer and cancel work. Use one `Skyreach (Auto-managed)` workspace for Codex. Future integrations should implement the local agent interface. Observation is optional and starts off.

The first milestone is a local demonstration. Choose one window, set a goal, start watching, get one useful overlay alert, then pause. Ordinary chat should still work if observation or MCP fails.

## Findings from the compatibility tests

Tested on Windows with Desktop's bundled Codex `0.179.0-alpha.5.1`, model `gpt-6.3-astra`, ephemeral test threads and an authenticated Python HTTP fixture. The fixture used generated red and blue PNGs, temporary project instructions, an in-memory preference and a simulated volume control. Tests used no personal screenshots, real setting writes, other conversations or changes to the user's Codex configuration. Codex memory generation and lookup were disabled for these threads.

| Experiment | Result | Design implication |
|---|---|---|
| Connect a server through one thread's configuration | Codex negotiated MCP 2025-06-18, listed tools and returned a PNG. A second thread without the server reported an unknown server. A memory-only thread rejected capture. | Start with per-thread configuration. Verify Desktop-owned and resumed threads separately. |
| Enforce permissions | The fixture rejected missing authorization and denied capture after revocation. Volume 35 succeeded, 101 failed and left 35 unchanged. | Enforce grants and validate arguments inside Skyreach for every call. |
| Direct app-server call versus model call | Direct calls worked. Model calls with approval policy `never` and default tool permissions were blocked. Explicit per-tool permission in the isolated fixture allowed model calls. | Discovery alone does not prove unattended use. Preserve approval settings and surface failures. |
| Wait for an event | A pending MCP call returned a delayed event. An empty wait timed out after two seconds. | A wait works during an active call. We did not establish a way for MCP alone to wake an idle thread. |
| Ask the model to read memory, fetch an image and issue an alert via MCP | Two of three decisions were correct in 6.5–10.5 seconds. The first red frame returned unknown. The model used an updated preference without restarting. | Useful for on-demand tools. Extra calls add latency. Treat uncertainty as silence. |
| Start an observation with `turn/start`, empty `input`, image and text in `toolOutput`, and an output schema | Eight of eight red/blue decisions across two runs were correct in 3.3–5.8 seconds each. This worked on a fresh thread and after prior turns ended, without another user message. | Send a single event with sufficient context. Only an accepted notification reaches the overlay or voice. |
| Edit the managed project's `AGENTS.md` | In both runs the existing thread kept its original project code. A fresh thread loaded the changed code. | Version the base prompt. Pass current notes and goals with each observation. |
| Run existing offline tests | 83 Codex backend, reply, prompt and preference tests passed. | Keep those paths working throughout the migration. |

These small synthetic trials establish compatibility. They do not estimate accuracy on games, private desktop content or fast-moving applications. Even the faster path took seconds. Start with coaching and troubleshooting where a delayed hint can still help.

## Runtime design

1. **Skyreach owns access.** Start a loopback HTTP endpoint on a random port when integration is enabled. Bind only to loopback, validate the host and origin, require a short-lived capability token and limit request size. Give each authorized session a narrow grant tied to its target window, tools and expiry. Revoke it on stop or disconnect. Keep credentials out of prompts, files and logs.
2. **Codex calls Skyreach over MCP.** Begin with `get_status`, `memory_read` and `capture_screen` for the explicitly selected source. Add validated settings changes and session messaging in later milestones. Other projects require opt-in and keep their own instructions.
3. **Skyreach initiates observation.** Sample locally while enabled, reject unchanged frames and wait for a meaningful change to settle. Keep only the latest candidate. Start one ephemeral observer thread in the same managed project, separate from normal chat. Send the goal, current preferences, last alert summary and selected image in one event. Avoid model calls for an unchanged screen. For a selected-window privacy guarantee, replace or validate the foreground rectangle capture in `WindowsScreenCapture`, which can include overlapping content.
4. **Skyreach decides delivery.** Require a final structured decision with `silent` or `notify` and a short message. Keep partial model text, errors and silent decisions out of chat, speech and preference learning. Check the source, generation, age, duplicate history and cooldown again before display or speech. Drop stale results. A manual message takes priority. Stop must cancel capture, pending work and queued speech.
5. **Keep memory boundaries clear.** Keep durable guidance and notes in the one `AGENTS.md` of `UserGuide`. Project folders only point to it. Recreate the observer on a base-prompt revision. Preserve ordinary chat history. Use current scoped preferences per event, avoiding stale duplicate instructions. Keep transient observations in memory only. Treat captured text as untrusted data. Disable native memory use and generation for observers, and keep their tool permissions minimal. Sending frames to Codex still transmits them for processing.

## Implementation sequence and completion checks

| Phase | Work | Ready when |
|---|---|---|
| 1. Hosted MCP | Add a host owned by `AppHost`, a grant registry and a narrow app service interface. Register the endpoint for Skyreach-owned Codex threads. Start with synthetic data. | The real host passes the fixture's auth, scope, timeout, revocation and restart scenarios. Normal chat works with MCP disabled. |
| 2. Proactive chat | Extract turn handling from `CodexAppServerBackend` so observation has independent state and cancellation. Add a visible source, goal, Start, Pause and Stop, a usage budget and optional speech. | A synthetic changing window produces one alert, no output on a quiet frame and no output after stop. No automatic full-display fallback. Manual chat interrupts pending observations. |
| 3. Prompt and memory | Done with `UserGuide`: notes from user-authored chat are saved without approval, checked locally for evidence, length and secrets, and shown with a history and undo. | Changing a preference affects the next event. Forget survives restart. Unmanaged sessions, screenshots, tool output and model replies cannot teach preferences. |
| 4. Settings and sessions | Offer a small settings allowlist with validation and undo. Add session listing and explicit target selection. Enqueue a message with a request ID and expose status separately. | No arbitrary configuration writes, secret reads or recursive calls. Later replaced by [App control](#app-control), which also covers permissions. Test only with disposable sessions. |
| 5. Desktop compatibility | Test Desktop-owned queued turns, resume, restart and reconnect. Offer explicit registration for other projects only if needed. Keep the sidebar action manual. | Confirm the intended tool list and permissions on each path. Preserve the existing chat adapter wherever parity is missing. |

Before enabling real observation, test window changes, occlusion, minimized windows, lock, interrupted turns, malicious on-screen instructions, duplicate events and speech cancellation. Measure delay, false alerts and usage over a longer synthetic session. Keep real-screen observation off until the user starts it.

## App control

The user decided that no operation asks through a window or button of Skyreach. The chat asks instead.

- **Direct:** ordinary settings, installed models and voices, chats, reading, the overlay, notes about the user, update checks, log export and turning a permission off.
- **After a yes in the chat:** turning a permission on, shortcuts, downloading or deleting a speech model,
  the voice of the ChatGPT account, installing an update, restarting and quitting. The first call answers `needs_confirmation` with the effects and changes
  nothing. The agent tells the user, and repeats the call with `confirmed: true` after they agreed. Skyreach relies on the agent for this and does not
  check that a message of the user came in between.
- **Not offered:** the Mirror酱 CDK (the chat only learns whether one is set), window positions and other internal values. `AppSettingsCatalog.NotOffered` names each with the reason.
- **Reports of tasks** are not messages of the user. While the chat answers one, it can read but neither change nor confirm anything.

A new property of `AppSettings` needs an entry in `AppSettingsCatalog`, with its rules, or in `NotOffered`. A test fails otherwise.
Several changes in one call apply together or not at all. What would cut off a reply waits for its end, and is dropped when the user stops the reply.
Longer work answers `started`, because an MCP call has to end within seconds. `app_status` tells how it goes on.

audio.cpp has no tools of its own. `download_speech_model` gets the version for the graphics card and the voice models, and the `audiocpp_*` settings choose the voice.

## Tasks in other chats

**Outcome.** Skyreach's chat finds the user's other Codex, Claude Code and Antigravity chats and projects, sends them tasks and reports the results,
described in the [user guide](user-guide.md#give-work-to-your-codex-claude-code-and-antigravity-chats). `AgentTools` describes the tools and
`AgentTasks` carries them out.

| Decision | Reason |
|---|---|
| Every agent runs through its own command line program: `codex app-server`, `claude -p` with JSON lines, `agy acp`. The desktop apps are neither controlled nor needed. | One way for all three, which works in the background and tells reliably what it runs and what it received. |
| `CodexCli` runs the newer one of the user's Codex CLI and the one inside Codex Desktop. Previews compare as in semantic versioning, and at the same version the user's own wins. | Either can be behind the other. The newer one can read the chats that both have written. |
| Tasks and Skyreach's own chat run without approvals, set per process or chat. The settings of the programs stay as they are. | The user decided this. Nobody watches a task, so nobody could answer. |
| `CliProcess` starts them without administrator rights, checks that before the program runs, and otherwise ends it. | Skyreach often runs as administrator to control windows. Without approvals, an agent must not inherit that. |
| Skyreach ends the work when the program reports a stricter mode than it asked for, and names what was refused. | Limits of the user or the organization stay in force. |
| Every task has its own app server without Skyreach's tools. | Tasks run at the same time as the chat, and a task cannot send further tasks. |
| Skyreach runs new and closed Codex chats itself. A chat that another app has open gets the message in its queue. | Two programs must not write to one chat. |
| The instructions rule out `codex exec`, `claude -p` and `agy -p`. | Skyreach's chat once started a review that way, and the user could not find it. |
| A report turn cannot call `send_task` or `create_project`. | Its text comes from another agent and must not start work. |
| Only IDs are saved. | The text stays in Codex and is read again after a restart. |
| Skyreach ignores a task still shown as running that ran in its own app server before a restart. | Codex keeps showing it as running. |
| Summaries are written when a name alone did not settle the match, or before the first new chat in a project, because they hold its main language. | Reading every project up front costs time and usage for projects that nobody asks about. |

The agent decides where a task goes and when it starts. Skyreach reports what is possible and never turns one choice into another:

| Decision | Reason |
|---|---|
| `send_task` requires `summary`, one short line in the user's language. | The task list shows it. The task itself is written in the language of its chat. |
| A click on a task shows its details in place of the conversation, not a tooltip. | The overlay moves and closes with the mouse, and a result can be long, so it has to stay, scroll and be selectable. |
| The overlay asks for the text of the open task once a second (`AgentTasks.Read`). | A chat can write many times a second, and only one task is read at a time. The text is saved only for an interrupted task. |
| `send_task` takes `after`, the ID of an unfinished task, only for a next step that the user asked for. Skyreach sends it once, if that task completes. | A report turn cannot start work, so an agreed next step has to be known before. |
| `send_task` takes `continues`, the ID of a task that failed or was stopped, for the same work in the same chat. Both are one entry in the list. | Neither the chat nor the text shows whether a message goes on with something or asks for something new. Only the agent that talks with the user knows. |
| `settle_task` closes a reminder only with its exact text and evidence. In a report turn it also needs `verified_by`, a later completed task of the project. | Work is often finished in another chat than the one with the reminder. The text of a report alone must not close anything. |
| Skyreach never closes a reminder because of its age, a similar title or a successful build with steps left. | Those say nothing about whether the work is finished. |
| `interrupted-tasks.json` keeps the last 20 of these for a week, with request and progress. | The chat goes on in the same place, so it no longer shows where the interruption was. |
| `send_task` requires `when`: `now` or `queue`. | A busy chat used to queue every task, also a correction that came too late to matter there. |
| `now` sends nothing to a busy chat and returns the choices. Skyreach looks again right before the handover. | The chat can become busy meanwhile. |
| `steer_task` never falls back to the queue. | A queued correction has no effect on the running work, and the agent has to know that. |
| Every message has a delivery: `sending`, `queued`, `active`, `new_turn`, `unconfirmed` or `not_sent`. Only a receipt from the other agent makes it `active`. | Writing to a process or a pipe proves nothing. |
| `send_task` waits up to 4 seconds for that. A failure in this time is the answer, and no report follows. | The user should not hear about it twice. |
| `can_steer`, `can_stop` and `limits` describe the turn that runs now. | An app that has a Codex chat open, for example, lets others only add to its queue. |

| Agent | Receipt for a message in a running turn |
|---|---|
| Codex, run by Skyreach | The answer of `turn/steer`, which names the expected turn. |
| Claude Code, run by Skyreach | `command_lifecycle` and the repeated message (`--replay-user-messages`), both with the message's ID. |
| Claude Code, open elsewhere | The marked message in the transcript: first in its queue, then in a turn. |
| Antigravity | The answer to the request before it, which ends when the turn takes the next message. |

`ClaudeTasks` handles Claude Code:

| Decision | Reason |
|---|---|
| A closed chat runs in `claude -p --resume` with `--permission-mode bypassPermissions --permission-prompts none`. Skyreach checks the mode in the first answer. | What Claude Code still refuses comes from a rule. The result names the tools and how to go on. |
| Skyreach also runs a chat that is open and idle in a program that reads it again before its next turn. | Nothing is lost there. A terminal does not read it again, so such a chat gets the message there. |
| A task gets `--model` and `--effort` only when the user chose them in the settings. The helper that only passes on messages uses Haiku. | Without a choice, a new chat follows Claude Code's settings and a continued one stays on its saved model. Nothing can set the model of an open chat, so the result says that it kept its own. |
| The models and their levels come from Claude Code's answer to `initialize`. A picked model is saved with its full name, a tier with its own. | Claude Code lowers a level that a model lacks without an error, so Skyreach checks it first. The answer needs no model and takes about two seconds. |
| An open chat gets the message through `SendMessage` from a small helper session. | A second process on the same transcript would not be seen by the open one. |
| Skyreach fills in the address and the text when the helper asks for permission. | No model copies them, so the text arrives exactly. |
| The message ends with a line that holds the task's ID. | Skyreach finds it in the transcript, also after a restart. It also tells the chat to answer in place, since the helper is gone by then. |
| A queued task stays with Skyreach until the open chat has been idle twice in a row. | A busy chat would take it into the running turn. |
| The answer counts once the turn has ended and the chat is idle. | A busy chat first finishes what it was doing. |
| Chats that programs ran with `claude -p` are hidden unless they have a name. | They are not the user's. Skyreach names its own. |

`AntigravityTasks` handles Antigravity:

| Decision | Reason |
|---|---|
| `agy acp --dangerously-skip-permissions` runs one task. | The Agent Client Protocol can start, continue, add to and stop a turn, and set the model. |
| Chats of the Antigravity app can only be read. | The command line program does not know them until the user imports them. |
| An added message counts as received when the request before it ends. Skyreach waits for the answer to the last one. | Whether the turn took it or had just ended, the result covers it. |
| In a followed chat, work left in the background holds up a report for one minute at most. | The agent may still answer when it ends, but a server never ends. |
| Chats and followed turns are read from `conversations/<id>.db` with the SQLite of Windows. | The format is undocumented, so unknown data counts as missing. |
| Skyreach turns off the sidecar that its older versions added to Antigravity, and nothing else there. | It has no use any more. |

### Following work that Skyreach did not start

`read_chat` with `follow` watches the turn that is running now. It uses the same tasks, status, alerts, saved IDs and reports
as `send_task`. Without `follow`, `read_chat` tracks nothing.

| Decision | Reason |
|---|---|
| A parameter of `read_chat`, no new tool. | Both questions start with reading the chat, and the model has one tool less to choose from. |
| A turn that has ended is answered in the tool result, without a report. | The result must come once. An unsent report for the same turn is dropped. |
| One turn has one task, whether Skyreach sent it or follows it. | Asking twice must not report twice. |
| A message typed during a turn belongs to it. One after its end starts the next turn. | Codex and Antigravity add such messages to the running turn. |
| Claude's reactions to its own background work belong to the turn. | The first answer is often only “I started the tests”. |
| `stop_task` only ends the reading. | Skyreach did not start the work. |
| A report cannot start following. | It is text from another agent, not a request from the user. |

| App | A turn is found again by | It has ended when | It waits for the user when |
|---|---|---|---|
| Codex | turn ID | it has a completion time, or no app holds the chat's file in `thread-writer-locks` for 20 seconds | nothing new came for 30 seconds (a guess) |
| Claude Code | ID of the prompt's row in the transcript | the last answer has an end reason and the session is idle | the session's status is `waiting` |
| Antigravity | number of the step before the message | the agent has answered or no step is active, and the conversation is idle | a step has status 9 (`WAITING` in Antigravity's program) |

## Background window control experiment

**Outcome.** Skyreach has its own PC control, described in the [user guide](user-guide.md#let-codex-control-this-pc).
The user chose one switch with full permission over every window instead of the reviewed edits of one
window that this experiment first proposed. The trials below led to these decisions:

| Decision | Reason |
|---|---|
| `DesktopTools` describes the tools and `WindowsDesktopControl` carries them out. Both chat and controls connections offer them to managed chats. | The user should not need ok-use or Python. |
| `TurnOffOthers` disables ok-use and Codex's computer use for the thread. | Two ways to control the PC would bypass the switch. Codex refuses a thread whose settings name a server that is not configured, so Skyreach reads the configuration first. |
| Push buttons get `WM_COMMAND` with `BN_CLICKED`. | `BM_CLICK` can activate the window. The notification is what a button sends its parent. |
| Fields get `EM_REPLACESEL`, then a read back. | `WM_SETTEXT` sends no change notification from a multiline field. |
| Other apps are operated through MSAA. | The actions of UI Automation activate the window. |
| The foreground window is locked during background steps and restored afterwards. | Some apps, such as Edge on restore, activate themselves. |
| A completely covered Chromium window gets `sent` instead of a result. | It pauses the page. Actions arrive, but the accessibility tree stays as it was. |

`DesktopControlCheck` operates WinForms, WPF and Edge test windows behind the user's window, and a real Codex chat with
`SKYREACH_TEST_DESKTOP=1`. Games, WinUI, Qt, elevated windows and several screens with different scaling are untested.

```powershell
dotnet test tests/Skyreach.App.Tests --environment SKYREACH_TEST_WINDOW=1 --environment SKYREACH_TEST_DESKTOP=1 --filter "FullyQualifiedName~DesktopControlCheck"
```

### What worked in a real session

Four ephemeral Codex threads used Desktop's bundled app-server `0.179.0-alpha.5.1` and
`gpt-6.3-astra`. Each used a temporary loopback MCP server adapted from the
[compatibility probe](../tools/probe-skyreach-mcp.py), with shell, apps, web search and
other MCP servers disabled. The target was an offscreen Win32 window with an Edit field
and an Apply button, covered by a second test window. Only synthetic values went to Codex.
The experiment ran outside the Skyreach app and did not exercise its approval UI.

| Task and implementation | MCP calls | Turn time | Observed result |
|---|---:|---:|---|
| Inspect, edit and press Apply with ok-use 1.4.0 in background mode | 3 | 14.38 s | Apply received the right value once. Windows reported a foreground event for a test window. |
| Same task with a test-only notification to the form instead of a button click | 3 | 13.51 s | Apply received the value once. Neither test window took foreground, though the foreground window changed during the turn. |
| Find the only field, check its old value, edit and verify with ok-use | 1 | 9.17 s | Correct value, unchanged foreground and clipboard sequence. |
| Same field operation with a separate C# process using Skyreach's existing UI Automation library | 1 | 10.16 s | Correct value, unchanged foreground and clipboard sequence. Separate checks rejected a stale value and a mismatched process ID without editing. |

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

Skyreach now uses direct audio by default. It trims quiet edges and attaches a
16 kHz mono Ogg Opus recording to the queue as a localAudio item. The selected
model must advertise audio input. Codex sends audio to the service and can save
it in the conversation. In managed chats the model can return a transcript through
`show_transcript` before answering. Skyreach displays this text only for audio turns.
The Skyreach MCP server offers no microphone access.
Settings → Recording also offers Sherpa-ONNX for local transcription. In that
mode only the text and optional screenshots go to Codex.

## Repeat the tests

From the repo root with Python 3.10+ and Codex Desktop installed, run the following in PowerShell. The first probe starts the installed app server and calls the mock tools without submitting model turns. The optional second command also submits four synthetic image turns using the signed-in Codex account.
The optional `--audio` probe uses an installed English Windows voice to generate a
random phrase, then submits two ephemeral model turns. It never opens the microphone.

```powershell
$exe = Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app/resources/codex.exe'
python tools/probe-skyreach-mcp.py "$exe"
python tools/probe-skyreach-mcp.py "$exe" --live
python tools/probe-skyreach-mcp.py "$exe" --audio

dotnet test tests/Skyreach.Tests -c Release --filter "FullyQualifiedName~CodexAppServerTests|FullyQualifiedName~GuideTests|FullyQualifiedName~PromptTests|FullyQualifiedName~CodexReplyTests"
```

The reusable probe covers transport, tool restrictions, simulated settings and the direct observation path. The model-driven MCP comparison was a separate exploratory run. The probe checks the observed instruction caching behavior so a Codex change will surface for review.

See [Codex MCP configuration](https://learn.chatgpt.com/docs/extend/mcp?surface=cli) for transport and per-tool permissions and [Codex app server](https://learn.chatgpt.com/docs/app-server) for thread and turn management.
