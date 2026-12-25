# Changelog

The in-app updater shows the sections below for every version newer than the one installed, so each
release needs a `## vX.Y.Z` heading here before it is tagged.

## Unreleased

- You now have one conversation, and Skyreach looks after the chats behind it. Change the agent or the model with one button in the overlay header: the conversation stays, and a thin line shows where the other agent went on.
  The title and **New chat** are gone from the header. **Start fresh** and **Earlier chats** are under **More options**.
- A long conversation is shortened by itself in a pause after a reply, with Codex, Claude Code and Antigravity. That keeps answers fast and saves some of your plan. You still see every message. **Settings → Chat → Shorten the conversation from** sets the size,
  from 180,000 to 220,000 tokens, and you can also ask the chat to change it.
- When a chat was deleted, became too long, or contains a recording that the agent cannot read, the conversation goes on in a new one instead of failing. The same happens when a large chat has rested so long that its agent
  would read all of it again: after an hour with Claude Code, 40 minutes with Antigravity and three hours with Codex.
- Tasks in other chats use less of your plan. A long chat that has rested as long gets no more tasks: Skyreach starts a new one with a note about the latest work, and tells you. The agents are also asked to read only what they need.
- When a task simply succeeded, Skyreach reads you the result itself and at once, without a reply of the chat. Failures, questions and longer results still go through the chat.
- Skyreach can start tasks by itself, every day, on some days, at intervals, or once a day after it starts. Ask in the chat, such as “every workday at 9, have Claude Code review the open pull requests”. The chat chooses what you did not name,
  such as how late a run may still start, tells you everything it saved, and asks whether to change anything. When a run was missed because Skyreach was closed or the PC slept, it is made up for once, you are asked, or it is skipped, as fits the task.
  Each run is a normal task with its card, details and Stop button, marked as scheduled. **Settings → Other chats → Scheduled tasks** has the past runs and lets you run, pause, edit and delete. What a task should do is in a Markdown file of its own.
  Nothing runs while Skyreach is closed.
- Tasks that run, wait or need you now always have their entry in the opened overlay, and can no longer be folded away. Only finished and failed ones fold, into one line of their own. The entries are easier to scan:
  the state comes first and in color, what needs you is on top, and finished work is quieter.
- Free mic waits two seconds instead of one and a half before it sends what you said, so a short pause in the middle of a sentence cuts less off. After longer speech it still waits up to three seconds.
- A speaker button beside the message box turns reading aloud off and on again. Muted, Skyreach is silent at once and replies only show as text. It comes back with the voice you chose.
- Beside the message box, automatic screenshots are now a camera button with a tip instead of a text button, and the button that stopped a reply is gone. A new message still interrupts a reply, and tasks keep their own Stop.
- The small view beside the pet is tidier: what free mic does is a label above the words. It is also easier to open. The panel is larger, near it is enough, it does not vanish on the way from the pet, and a click on it or on the pet opens the full view.
- Beside the tokens of a task and of the whole conversation is now what they would cost at the API prices of the model that did the work, such as “~$0.42”. Skyreach works it out on your computer, without using a model, and shows no cost when it does not know the price.
- Point at the ring in the overlay header to see the limits of Codex, Claude Code and Antigravity together. The rings only show: a click no longer opens a panel.
- When the small view has nothing but the state of free mic, it is a slim label instead of a large box. Being near it is still enough to open the full view.
- The pet no longer gets lost behind a borderless game, off the screen or after Show desktop. The tray icon always opens the overlay on top of all windows, and Skyreach also puts it back there by itself.
- The pet and the overlay can no longer be dragged off the screen. The views open where there is room, so the pet does not move: to the left of a pet on the right half of the screen, to the right of one on the left half, and downwards near the top.
- What Skyreach's own chat should always know about you is now in one file, `AGENTS.md` in Skyreach's settings folder. Codex, Claude Code and Antigravity share it. Edit it under **Settings → Memory** or in any editor.
  Your prompt and learned preferences move there by themselves, and a copy of the old values is kept.
- Skyreach now learns from what you say, also when you speak. The chat notes lasting wishes, projects and names, and at the first start of a day the agent looks through your new messages once. Notes are saved without asking you.
  The settings show each change and can undo it, and what you delete is not learned again. This replaces the fixed rules that recognized only a few phrases.
- The built-in guide for dictation and games is no longer mixed with your own text, so it stays up to date. You can turn it off.
- Point at the ring of a task, in the list or on its card in the conversation, to see how many tokens it used, for Codex, Claude Code and Antigravity. “≥” marks a count that is known to be incomplete.
- Point at the ring in the overlay header to see what the whole conversation used with its tasks, how long it was active, and its tokens per hour. Skyreach reads this from files on your computer, without using a model.
- A ring left of the arrow of each task, and of its card in the conversation when it is finished, shows how much of its agent’s account limit is used, and its color changes at 75% and 90%. Point at it for a bar for each limit: what is used and left of your Codex, Claude Code
  and Antigravity subscriptions, for each time window that the provider names, such as 5 hours and a week, and when it resets. The ring of the chat’s agent is always in the overlay header.
- When a usage limit is used up, the message always names the agent: Codex, Claude Code or Antigravity. That includes Codex reading replies aloud, which only said that it stopped, and tasks of Claude Code and
  Antigravity, which failed without the reason or were shown as finished.
- The download is about 23% smaller. The bundled pets are saved with high-quality compression, and Skyreach carries only the parts of the Windows API library that it uses.
  Pets that you add yourself can still be PNG, GIF, JPEG or WebP files.

## v0.2.1

- A setup wizard welcomes you on the first start. You choose Codex, Claude Code or Antigravity and see whether each one is ready, decide what Skyreach may do, choose and test the voice that reads replies,
  check your microphone and ask your first question aloud: just speak with free mic, or hold your talk key. Moving bars show that you are heard. The agent answers in the overlay. No agent, shortcut or microphone starts before you agree.
  **Settings → General → Run setup again** opens it at any time.
- Ask Skyreach's own chat to change Skyreach itself: its settings, shortcuts, speech models and voices, chats, updates, and restarting or quitting. The chat
  asks you first about what matters, such as turning PC control on, a new shortcut, a download or quitting. You answer in the chat, and no window opens.
- The **Advanced: app controls (MCP)** panel with its approval buttons is gone, because the chat no longer needs it. Its menu entry is now **Watching notes**.
- The audio.cpp server now starts with your normal rights when Skyreach runs as administrator. If it fails to start, the message names the reason more reliably.
- A restart from Skyreach keeps the options that Skyreach was started with, such as another settings folder.
- Free mic now sends the pictures, files and texts you pasted along with what you say. They return to the message box if the message could not be sent or was ignored.
- When free mic picks up several things that were not meant for Skyreach during one reply, a closing remark such as “Ignored background talk” is no longer shown or read aloud.
- The card that tells how a task ended looks like an entry of the task list, and a click anywhere on it opens the result.
- An interrupted Claude Code task can be continued again when it was cut off during a background command. Before, it failed at once.
- What you say while Antigravity works is no longer left waiting when an error ends its work. Skyreach has it go on with your message.
- The settings window has a title bar in Skyreach's own style, and its pages are in a new order: what you change most comes first. Work in other chats
  and its models moved from **Chat** to a page of their own, **Other chats**. On **Recording**, the microphone and free mic come first.
- **Developer mode** is gone from the settings, together with the **Advanced** page. Start Skyreach with `--dev` to save what each check of a watched window saw.
- Skyreach has a new icon.

## v0.2.0

- LiveAI is now **Skyreach**, licensed under the GNU Affero General Public License v3.0 (AGPL-3.0).
- Paste pictures, files, folders and long texts into the message box with Ctrl+V. They appear above the box, where you can remove them, and
  reach Codex, Claude Code and Antigravity. Skyreach tells you when something cannot be attached, and when the agent only gets it as a file, such as
  audio, video or HEIC pictures.
- Shift+Enter starts a new line in the message box, which grows with your text.
- Messages you sent are easier to read: pictures, files and pasted texts have their own places, and a long message is folded.
- When a task ends, a card in the conversation shows whether it finished, failed or was stopped. **View result** opens the whole result.
- Interrupted work that you let go on stays one entry in the task list, also after a restart. Open it to read what was asked and done before the
  interruption. After a restart, an interrupted Claude Code task now shows this too.
- Click a task in the task list to read it in full: what was asked, what the other chat has written while it works, and then the whole result.
  The view changes to the result by itself when the task completes.
- Bold text next to Chinese punctuation, such as `**标题：**文字`, no longer shows its asterisks, and Chinese text after bold text is no longer bold too.
- Skyreach's own chat can now run on Claude Code instead of Codex. Choose it under **Settings → Chat**, without a restart. It works without
  approvals, with your normal rights, and gets Skyreach's tools: PC control, automatic screenshots, watching a window and work in other
  chats. Each agent keeps its own chat and model. Claude Code takes no recordings, so voice input needs a downloaded speech model, and
  a Windows voice stands in for Codex Read Aloud.
- Skyreach's own chat can also run on the Antigravity CLI (`agy`). Its Gemini models hear your recording directly, as Codex does, and it gets
  the same Skyreach tools. A Windows voice stands in for Codex Read Aloud.
- Skyreach now works only through the command line versions of Codex, Claude Code and Antigravity. It needs the Codex CLI
  0.179.0 or later. Skyreach runs the newer one of the CLI that you installed and the one inside Codex Desktop. The desktop apps
  are no longer controlled.
- Skyreach's own chat and all tasks run without asking for approval, with your normal rights and never as administrator. The
  settings for approvals are gone. Settings of the programs themselves stay unchanged.
- Antigravity tasks run through its CLI (`agy`). Chats of the Antigravity app can be read, but not continued there.
- Codex Read Aloud no longer falls back to Codex Desktop.
- The proactive mode button and its choices are gone. Ask by voice or text to have Skyreach watch the window you are in, change
  what it looks for or stop. The overlay still shows when a window is watched, with **Turn off** beside it. Your notes are kept.

## v0.1.5

- LiveAI now downloads each MirrorChyan update package in one request to save CDK quota.
  Older versions may still make multiple requests while upgrading to v0.1.5.
  GitHub updates continue to download just the changed files when possible.

## v0.1.4

- LiveAI finds the Codex app server bundled with Codex Desktop on Windows. Desktop can
  stay closed. The Codex CLI on PATH still works.
- New Codex chats use local memory and a project named after your prompt, such as
  `LiveAI - Default`. LiveAI applies the instructions without opening a browser or sending
  a setup message. Your global Codex settings stay unchanged.
- The project picker preloads local folders and reuses the list when reopened. Choosing
  **Project → None** opens a blank draft and keeps the previous conversation in Recent chats.
- Start with a general-purpose default prompt or add your own in Settings. Existing custom
  prompts and edited samples are preserved.
- X-ASR is the new default for local dictation. Saved SenseVoice Small and Zipformer CTC
  selections switch to X-ASR and Paraformer respectively. Download the replacement model
  in Settings if it has no check mark.
- New installations use Windows voices for read-aloud when available. You can also
  download Kokoro and choose a Mandarin or English voice by name.
- Fixed Settings getting hidden behind the overlay and added a retry when audio.cpp
  disconnects before playback starts.

## v0.1.3

- Use Codex or Claude Code from the overlay with local speech recognition, streaming replies,
  screenshots and recent chats. Choose a prompt and start a new chat to reuse its local
  `liveai-{prompt_name}` project.
- Send a follow-up while the assistant is replying. When you start typing, the Stop button
  changes to Send.
- Local read-aloud skips tables and code blocks. Fixed repeated speech as Codex replies stream in.
- Switching Codex projects clears the previous conversation from the overlay before showing
  the selected project's latest chat or an empty draft.
- Preview and remove screenshots before sending, zoom in on pictures, and copy code blocks
  directly from replies.
- Choose opening prompts separately for English and Simplified Chinese, and search for projects
  from the overlay.

## v0.1.2

- Updating through Mirror酱 downloaded the whole package instead of reading the changed files out of
  it: the mirror's download links carry no file name, and the updater decided whether a package could
  be read a piece at a time by looking for `.zip` in the URL. It now tries, and falls back to the whole
  download when that does not work. An update over the mirror costs what changed, as it does on GitHub.

## v0.1.1

- The updater names itself to GitHub on every request. Without that header GitHub's API answers 403,
  which stopped an update from being found at all.
- Checked end to end against the published releases: updating reads only the files that changed out of
  the newest release's package over HTTP range requests.

## v0.1.0

- The .NET / Avalonia rewrite of the Python app: hold a key, speak, and LiveAI sends your words with a
  screenshot to ChatGPT or Gemini in a browser window and shows the reply in an overlay.
- Speech recognized on this PC with downloadable sherpa-onnx models, or by the chat site's own dictation.
- Updates in place from GitHub or Mirror酱, reading only the files that changed out of the release's
  package with HTTP range requests, so any installed version updates from the newest release alone.
