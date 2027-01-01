# Providers of the main chat

Skyreach's main chat runs on one provider at a time. The user picks Codex (the default), Claude Code or Antigravity from `ChatProviders.All`
under **Settings → Chat**. Giving tasks to Claude Code and Antigravity is separate: it goes through `AgentTasks` and `IOtherAgent`.
Each agent has one model and thinking level for both (`ChatProvider.SavedModel`, `AppHost.ApplyModels`). `AppSettings.AgentModelOf` takes over the two choices of older versions.

## How the parts fit

| Part | Role |
| --- | --- |
| `ChatProvider` | Creates the backend and its workspace, and reads and saves the ID of the open chat and the model |
| `AgentSetup` | For the setup wizard: whether the program is installed, recent enough and signed in, the command that signs in, and the guide |
| `ILocalChatBackend` | What every provider needs: connect, open, send, stop, history, text to read, and the lifecycle (`IsConnecting`, `OwnsRunningTask`) |
| `ChatFeatures.cs` | One interface for each thing that only some providers can do |
| `IChatWorkspace` | The folder of Skyreach's own chats and a short file there, in the form the provider reads, that points to the user's `AGENTS.md` |
| `UserGuide` | The one `AGENTS.md` with the user's instructions and notes. Skyreach passes its text as `OpeningPrompt`, because Codex never reads a project file again in a chat that has begun. |
| `IReviewingChat` | Gives a private model without tools for the daily review of the notes |

`AppHost` and `OverlayViewModel` ask for the interfaces, never for a certain backend. `OverlayViewModel.Features.cs` connects them.

`AppHost.SwitchProvider` replaces the chat while Skyreach runs. It refuses while a message, a reply or a recording is under way.
`ChatChanging` lets the overlay close the old chat, and `ChatChanged` lets it connect the new one. Events that the old backend still
sends are dropped (`OverlayViewModel.PostFrom`). Delegated tasks belong to `AgentTasks` and go on. Texts name the agent through
`{l:Agent '… {0} …'}` and the `AgentName` of the view model.

| Interface | Without it |
| --- | --- |
| `ISteeringChat` | Spoken messages wait for the end of the reply |
| `IBackgroundWorkChat` | The overlay does not tell that something still runs after the answer |
| `IRecoveringChat` | No recovery after a restart and no Continue button |
| `IAudioChat` | Speech is transcribed on this PC, which needs a downloaded speech model |
| `IEarlySpeechChat` | A voice reads only what `LocalVoiceUpdated` reports |
| `ICodexVoiceChat` | A Windows voice stands in for Codex Read Aloud. Only Codex can have it |
| `IToolChat` | The chat cannot control Skyreach, the PC or other chats, and gets no automatic screenshots. The switch is hidden and no picture is taken |
| `IProactiveChat` | Skyreach cannot watch a window between messages |
| `ICompactingChat` | Skyreach never shortens the chat, and does not know when a new session is better |
| `IModelPicker` | No model picker |
| `IModelChoiceChat` | The picker works, but its choice is not saved. Needs `SavedModel` and `SaveModel` in the `ChatProvider` |

## Sessions behind the conversation

The user has one conversation, and `OverlayViewModel.Sessions.cs` moves it between sessions.

- **Shortening.** `ChatLength` has the numbers and `CompactionPlan` the decision. `CompactionRun` puts the work in the queue of the backend, so a message that is sent
  meanwhile waits behind it. Codex uses `thread/compact/start`, Claude Code and Antigravity get `/compact` between messages. In the middle of a long reply, Codex
  (`model_auto_compact_token_limit`) and Claude Code (`--autocompact`) do it by themselves, a good deal later. Antigravity's `AGY_CLI_AUTO_COMPACT_OVERRIDE` is not
  used, because the agent then forgets the question that it should answer.
- **The cache.** `CacheLife` has how long each provider keeps a chat: Claude 60 minutes, or 5 when the usage of its last call names only the short tier, Antigravity 40 minutes, Codex 3 hours.
  A backend tells it with `ICompactingChat.CacheLasts`. A chat is only shortened while that time runs, because the agent has to read all of it for that. Later, a large one
  is left for a new session with a note, which costs nothing before the next message.
- **Tasks in other chats** follow the same times with `IOtherAgent.RestAsync`. A chat with more than 100,000 tokens that has rested longer gets no more tasks: `AgentTasks.Rest.cs` starts a new one with
  `HandoverNote.ForTask`. Work that a usage limit cut off always goes on in its own chat.
- **A new session.** `ChatProblem.EndsSession` tells which errors no further message can get past. A backend reports a missing chat with such an error, not by opening
  another one. `ChatRequest.Handover` is the note for the first message, by `HandoverNote`. A backend sends it once, apart from the user's words, and hides it in the history.
- When a reply is cut off, `InterruptionNote` goes the same way with the next message of the user, also one that joins a running reply, so `SteerAsync` has to pass `ChatRequest.Handover` on too. It has the
  words of the user, why the reply ended and the calls of the task tools from that reply (`AgentTasks.BeginTurn`) with their delivery now. It stays with the conversation until a reply that had it is completed.
  Reports never get it. Skyreach sends nothing again by itself. The note is not kept over a restart, where **Continue** does that work.
- `SavedConversation` keeps the messages from before the last change in `conversation.json`, because the new session does not have them.
- **The earlier conversation.** `ConversationLedger` (`conversations.json`) lists the sessions of each conversation, with the agent or Codex account that has them, and no text. All of it is the history of
  one user: an account only tells where a session is. A new session joins the conversation when it goes on with it, as a handover or a copy. New chat starts another one, and a known chat stays in its own.
- `search_history` and `read_history` (`HistoryTools`, group `history` of `more_tools`) let the agent look things up. `ConversationHistory` limits them to the conversation on the screen, and `PastChats`
  reads the record of each agent. A new provider needs a reader there. What cannot be read is listed as `not_read`, never as an empty result.

## Attachments

A backend sends `ChatRequest.Message`, not `Text`. It ends with a note by `AttachmentNote` that lists what the user pasted: paths on this PC, and long texts in
full. The images are also in `Pictures`, as WebP. When a backend reads its history, `AgentReport.Message` takes the note apart again. An agent that cannot open
local paths needs another way to get files.

## Claude Code

`ClaudeCodeBackend` has every interface above except `IAudioChat` and `ICodexVoiceChat`.

- `ClaudeCli.ChatCommand` starts `claude -p` with stream JSON for each message, `--resume` for a saved chat and `bypassPermissions`.
  `CliProcess` gives it normal rights, also when Skyreach runs as administrator. `AdminMcp` is the only way to start something with more. A process that reports another permission mode is stopped.
- `ClaudeTurn` turns the stream into the events of the overlay. `ClaudeTranscript` reads the history from Claude Code's own file.
- `CodexMcpHost.BindProcess` gives each process its own key for Skyreach's tools. The key ends with the turn. Codex sends its thread ID instead.
- A message that joins a running reply goes to the input of the same process.
- A command or an agent in the background ends with its process. So `ClaudeCodeBackend` keeps a process that has any (`background_tasks_changed`) open
  after the answer and gives it the next messages (`IBackgroundWorkChat`). Checked with 2.1.354: a message after a `result` starts a turn at once, and
  the command goes on. Two messages that wait together get one turn. `interrupt` ends only the turn, and `/compact`, `set_model` and
  `apply_flag_settings` work too. When the command ends, Claude Code starts a turn of its own, whose `result` has the origin `task-notification`.
  A message that joins this turn does not change that origin, so only the receipt for the ID of a message tells what is an answer to it.
- A chat that was cut off during a background command first gets a turn of its own for the lost command when it is resumed. Its empty `result`
  comes before the message is taken. `ClaudeTurnOrder` tells the two apart by the ID that Skyreach gives the message.
- `ReplyScope` decides for all three agents whether text after `ignore_utterance` is an answer or a comment on ignored speech. Do not count the calls
  for that: an agent gets joined messages later than Skyreach's receipt says, and can take several with one call.
- `ClaudeObserver` checks a watched window in a separate process without tools or a saved chat.

## Antigravity

`AntigravityBackend` has every interface above except `ICodexVoiceChat`. It speaks the Agent Client Protocol with `agy acp`, through the
same `AntigravityCli` as the tasks. What follows was found out with version 1.6.3.

- One process stays ready for the open chat, because the first request takes three seconds. `session/resume` in the same process applies
  new instructions at once. Skyreach starts a new process when the set of tools changes, or when the chat has a step that this process did not
  make, because it never reads a chat again.
- Now and then the first request of a new process hangs while it signs in to Google. Nothing was sent by then, so Skyreach starts another
  process after 15 seconds.
- `CodexMcpHost.AdmitSession` gives the process one key. It can connect at any time, but calls work only between `Bind(key)` and the next
  `Bind`. A new key in the same process would show the model a second server, `skyreach_<hash>`.
- `_meta.antigravity.eagerMcpServers` offers Skyreach's tools as `mcp_skyreach_<tool>`. Without it, the model reads a schema file before its first
  call of each tool.
- A new process does not remember the model of a chat, so Skyreach sets the chosen one again.
- Recordings are `audio` parts. `VoiceMessage.WithoutEmptyEnd` removes the empty last page of Skyreach's Ogg files, which Gemini rejects. A
  rejected recording stays in the chat and makes every later request fail. Only `gemini` models hear. The others answer without a warning.
- Errors such as a used-up quota can arrive as a message that starts with ⚠, in a result without `usage`.
- A second `session/prompt` joins the running turn. Antigravity answers the first request at once and the newest one at the end.
- When an error ends the turn before Antigravity takes a joined message, the message stays in a saved queue and its request is never answered. Neither
  `session/cancel` nor a new process empties the queue, so sending the message again would do the work twice. The next prompt takes everything that
  waits. `AntigravityQueue` notices the failed step in the database and sends a short note as that prompt.
- `session/load` repeats a chat without recordings, pictures and message IDs. `AntigravityTranscript.Mark` ends each message with a tag that
  has them. The model is told to ignore it.
- `AntigravityStore` reads the undocumented database for the list of chats and whether another program is busy in one.
- `AntigravityObserver` gives the process a temporary `--gemini-dir`, because every conversation is saved. It gets no permissions, and a look
  that wants to use a tool is ended.
- There is no audio output. `/voice` exists only in the terminal interface.

## Tokens and limits

`IAgentRelay.Tokens` tells what one task used, and `UsageLimits` what the accounts have left. Neither starts a model. Nothing links the two: the limits are shared by everything that uses the
account, and Codex only tells whole percents. What follows was checked with Codex 0.167.1, Claude Code 2.1.354 and Antigravity 1.6.4.

| | A task that Skyreach runs | A task that another app runs | Limits |
| --- | --- | --- | --- |
| Codex | `thread/tokenUsage/updated`. Its total is for the whole chat, so `CodexTokens` takes off what was there before the turn | The `token_count` rows of the turn in the file of the chat | `account/rateLimits/read` |
| Claude Code | `usage` of each `result`, and the files of the subagents that the turn started | The rows of the turn in the transcript, one count for each message ID, and the same files | The control request `get_usage`, which is not documented |
| Antigravity | `usage` of the answer, or `_meta.antigravity.turnUsage` while it works | The rows of `gen_metadata` whose steps belong to the turn. They match what `usage` told | `agy usage --json` |

- `modelUsage` and `total_cost_usd` of Claude Code go on from earlier turns when a chat is resumed. `usage` does not, but leaves out subagents.
- The `usage` of Antigravity is only about the turn, also in a resumed chat. What it covers after a joined message is unknown, so `gen_metadata` is used then.
- Subagents of Codex and Antigravity have chats of their own. They are not counted, and `TokenUse.AtLeast` says so.

## Adding a provider

1. Implement `ILocalChatBackend`. Add a feature interface only when it really works, including how it ends when the user takes a permission away.
2. Implement `IChatWorkspace`, usually as a `ManagedWorkspace`, which leaves a user's own file alone.
3. Add a setting for its open chat. Never reuse the one of another provider.
4. Add the `ChatProvider` to `ChatProviders.All` only once a user can rely on it. Until then `AppSettings.Normalize` falls back to Codex.
5. Extend `ChatProviderTests` in both test projects.

## Still tied to Codex

- `AgentTasks` starts and follows Codex tasks through `CodexAppServerBackend`, not through `IOtherAgent`. Side chats, `find_chats` and
  `create_project` need Codex, whichever agent runs the main chat.
- `CodexMcpHost` and `CodexPresentation` serve all agents and keep their old names.
