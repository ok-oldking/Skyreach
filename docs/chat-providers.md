# Providers of the main chat

LiveAI's main chat runs on one provider. Today that is Codex, the only entry in `ChatProviders.All`. Giving tasks to
Claude Code and Antigravity is separate: it goes through `AgentTasks` and `IOtherAgent`, and does not make an app a provider here.

## How the parts fit

| Part | Role |
| --- | --- |
| `ChatProvider` | Creates the backend and its workspace, and reads and saves the ID of the open chat |
| `ILocalChatBackend` | What every provider needs: connect, open, send, stop, history, text to read, and the lifecycle (`IsConnecting`, `OwnsRunningTask`) |
| `ChatFeatures.cs` | One interface for each thing that only some providers can do |
| `IChatWorkspace` | The folder of LiveAI's own chats and the user's prompt in the form the provider reads |

`AppHost` and `OverlayViewModel` ask for the interfaces, never for a certain backend. `OverlayViewModel.Features.cs` connects them.

| Interface | Without it |
| --- | --- |
| `ISteeringChat` | Spoken messages wait for the end of the reply |
| `IRecoveringChat` | No recovery after a restart and no Continue button |
| `IAudioChat` | Speech is transcribed on this PC, which needs a downloaded speech model |
| `IEarlySpeechChat` | A voice reads only what `LocalVoiceUpdated` reports |
| `ICodexVoiceChat` | Codex Read Aloud stays silent for replies. Only Codex can have it |
| `IToolChat` | No PC control, tasks in other chats or automatic screenshots. The switch is hidden and no picture is taken |
| `IProactiveChat` | No proactive mode. The button is hidden |
| `IApprovalChat` | The approval setting is not applied |
| `IReviewedToolsChat` | No tools panel |
| `IModelPicker` | No model picker |
| `IModelChoiceChat` | The picker works, but its choice is not saved. Needs `SavedModel` and `SaveModel` in the `ChatProvider` |

## Adding a provider

1. Implement `ILocalChatBackend`. Add a feature interface only when it really works, including how it ends when the user takes a permission away.
2. Implement `IChatWorkspace`, such as a managed `CLAUDE.md` for Claude Code. `CodexWorkspace` shows how to leave a user's own file alone.
3. Add a setting for its open chat. Never reuse `codex_chat`.
4. Add the `ChatProvider` to `ChatProviders.All` only once a user can rely on it. Until then `AppSettings.Normalize` falls back to Codex.
5. Extend `ChatProviderTests` in both test projects.

## Still tied to Codex

- `CodexMcpHost`, LiveAI's MCP server, writes Codex configuration and recognizes its chat by the `threadId` that Codex sends with a call.
  Another agent needs its own configuration and an equally strict way to tell which chat calls.
- `CodexPresentation` and the tool instructions name Codex and expect its tool items in the reply.
- `AgentTasks` starts and follows Codex tasks through `CodexAppServerBackend`, not through `IOtherAgent`.
- The settings pages and the dialogs about running work name Codex, and show all options without asking for the features.
- The provider is read once at start. There is no picker, because there is nothing to pick yet.

`ClaudeCodeBackend` can chat, but implements only `IModelPicker` of the above. It sends the prompt as a first message, because it
has no managed project instructions. Antigravity has no main chat backend at all, only `AntigravityTasks` for tasks.
