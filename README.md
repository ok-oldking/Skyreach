# Skyreach

English · [简体中文](README.zh-CN.md)

Skyreach puts **Codex, Claude Code and Antigravity** in a floating window on Windows. Ask a question while playing a game, listen to the answer, or send work to a project chat and follow its progress without switching windows.

![Full Skyreach window in English with DeepSeek Whale, a puzzle design conversation, a running task and a draft message](docs/screenshots/skyreach-en.png)

*The demo uses a fictional puzzle game. One task is running, one has finished, and the next message is still a draft.*

## Start your first conversation

1. **Install Skyreach.** From [GitHub Releases](https://github.com/ok-oldking/Skyreach/releases), choose the setup executable or extract the full ZIP and run `Skyreach.exe`. You can also [build from source](docs/development.md#building) with the .NET 10 SDK.
2. **Sign in to one agent** on this PC. The setup wizard checks which agents it can find. Pick one to start with.

   | Agent | What to install and sign in to |
   | --- | --- |
   | [Codex](docs/user-guide.md#connect) | Codex Desktop or the Codex CLI (`codex login`) |
   | [Claude Code](docs/user-guide.md#use-claude-code) | Claude Code CLI (`claude auth login`) |
   | [Antigravity](docs/user-guide.md#use-antigravity) | Antigravity CLI (`agy login`) |

3. **Review permissions.** Decide whether to enable automatic screenshots and free mic. Choose a voice for replies or leave reading aloud off. You can revisit these choices under **Settings → General → Run setup again**.
4. **Ask a question.** Type in the message box, or try the microphone step in setup. To switch agents after a reply, use the button at the top left.

## Talk, listen and share context

| To do this | Use this control |
| --- | --- |
| Send one voice message | With free mic off, hold **Right Alt**, speak and release. |
| Talk hands-free | Tap **Right Ctrl** on its own to toggle free mic. Pause after speaking. |
| Share a specific picture | Paste it into the message box and send it with your question. |
| Move or reopen the window | Drag the pet to move it. Click the tray icon to bring back the full window. |

These are the default keys. Change them in **Settings → Shortcuts**. If a game hides the overlay in exclusive fullscreen, try borderless mode.

**What can Codex see?** With automatic screenshots on, Skyreach keeps recent pictures of the active window and screens in memory while you speak. Codex can request them when needed. Typing alone takes no screenshot. Turning off the camera button clears the saved pictures and discards captures still in progress. [How screen capture works](docs/user-guide.md#automatic-screenshots)

## Follow work across chats

Try asking *“In the puzzle game project, build a tutorial with one mirror. When it’s ready, test all three levels.”* Skyreach can send work to other chats and make one task wait for another. Open a task to see its details. If a task needs your input, the overlay shows what’s missing.

You can also [schedule a recurring task](docs/user-guide.md#scheduled-tasks), such as a morning summary of yesterday’s commits. A task report alone cannot stop another task or change a project summary.

## Connect a phone

Phone access is off by default. The PC side supports a separate phone client. In **Settings → Phone**, enable access and choose **Pair a phone**. Check that the characters match on both screens before selecting **Allow**. A paired phone can request work on this PC, so pair only your own device.

There is no recorded end-to-end test on a physical phone. See [pairing and network requirements](docs/user-guide.md#use-skyreach-from-your-phone).

## Guides and source

- [User guide](docs/user-guide.md) covers voice models, window watching, PC control, tasks, instructions and memory.
- [Development guide](docs/development.md) covers builds, tests, packaging, updates, architecture and current limitations.
- [Chat provider integration](docs/chat-providers.md) explains how to add an agent.

## License and artwork

The code is licensed under [AGPL-3.0](LICENSE). [Skyreach Navigator 8E](docs/pet-prototype/skyreach-navigator/) is the built-in default pet. The repository also contains the former DeepSeek Whale artwork, which is excluded from app builds. **Redistribution permission for DeepSeek Whale is unverified.** See its [artwork notice](assets/pets/deepseek-whale/NOTICE.md) before distributing the source.
