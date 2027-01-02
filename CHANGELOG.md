# Changelog

The in-app updater shows the sections below for every version newer than the one installed, so each
release needs a `## vX.Y.Z` heading here before it is tagged.

## v0.8.1

- Approvals, drafts (including countdowns), questions and unsettled tasks that hold up queued work stay pinned at the top of one unified task list, followed by completed tasks with unread results until opened.
- Compact two-line task and draft cards show remaining quota per account in quota-ranking order, apply agent and account picks immediately, hide redundant controls when only one account is available and let you reorder queued cards directly. Raw delegated task output stays out of the main chat timeline.
- Read-only tasks now run immediately in a detached copy of the last commit alongside active edits. Queued tasks can change their agent or account at any time before starting, tasks interrupted by usage limits can be handed off from the usage limit card, and followers proceed when a predecessor ends with open points.
- Tasks can bring a diverged or blocked main branch up to date before starting, preserve staged and working edits across safe landings and free folders held by paused tasks so waiting merges can proceed. Dispatched agents launch with ordinary desktop rights and leave UAC prompts to the target program.
- Long free-mic turns are checked in overlapping parts against speaker playback, and unclear short turns stay in the draft box instead of sending automatically. Single-modifier hold-to-talk on Windows allows holding `Shift` during recording, user voice messages show a microphone indicator, and Chinese reading aloud uses “两” for task counts and durations.
- Paired phones sync with the desktop task list, unread reports, quota handoffs, project queues, draft assignments, single audio devices and recording meter, with improved virtual microphone recovery during stalls.
- Installed updates stay ready for restart and stale update offers clear on check failure, Codex main chat tools stay bound while an active reply makes progress, and public release waits count uploaded assets toward the requested minimum. Thanks to @zhbhub for [#6](https://github.com/ok-oldking/Skyreach/pull/6), [#7](https://github.com/ok-oldking/Skyreach/pull/7) and [#8](https://github.com/ok-oldking/Skyreach/pull/8).

## v0.8.0

- Edit and reorder queued tasks, pause a project's queue or run independent tasks in parallel. Follow each task's latest steps and see which tests failed when Skyreach checks a merge into your local main branch.
- Review drafts in **Needs you** and choose the agent and account on the card. Compact task cards show the project first and leave more room for running tasks and chat on narrow screens.
- In **Settings → Memory**, change the app name and main chat persona, review suggested preferences and turn individual preferences off. Manual edits stay protected during automatic reviews.
- Use multiple Claude Code accounts or choose DeepSeek Harness for chats and project tasks. Skyreach checks account quotas when tasks start and can resume work after temporary provider errors. Main chat can connect to MCP servers you approve.
- Voice messages can show recognition corrections while keeping the original transcript in chat history. Free mic uses the first transcription for the message bubble.
- Click the microphone button to switch between Free mic and hold-to-talk. Choose recording and playback devices independently or switch both to a paired phone. Voice previews play through the selected output.
- Improved echo filtering helps keep speaker playback from interrupting replies on PC and iPhone inputs. Phone input works directly in Skyreach. The bundled VB-CABLE installer is available for sharing the phone microphone with other Windows apps.

## v0.7.0

- Direct Windows recordings and free mic now clean up speech with local echo cancellation and noise suppression against live speaker playback, replacing the Windows Voice Clarity prompts. Free mic waits if your selected microphone is disconnected at startup, and pauses reading aloud as soon as you start speaking.
- **Settings → Recording** and the message toolbar add an optional **Virtual microphone** over VB-CABLE (`CABLE Output`), fed by your PC microphone or a paired iPhone microphone after you allow it on the phone, without changing your Windows default audio devices. You can check or download VB-CABLE and run a five-second level comparison there.
- Switch audio between your PC and a paired phone from the message toolbar or the pet, and keep your paired audio choices across reconnects without replaying temporary microphone state. While the phone owns audio, PC capture controls step aside and opted-in phone streams run desktop free-mic detection and echo checks.
- Paired phones keep their current session alive while testing a replacement network path and can renegotiate WebRTC over authenticated IPv6 TLS.
- Tasks now track open follow-up items by who owns the next step: only items that need your action or failed stay in the active list above the conversation, while routine follow-ups and external waits group under the finished tasks bar.
- Open reminders close automatically when settled in another chat with verified evidence, when a continued task finishes across a chat switch or restart, or when all tracked public GitHub Actions runs, pull requests and release assets are ready.
- Single-command review requests from Codex tasks appear in the conversation so you can approve or decline them by button, reply or voice, and single-use local test approvals stay scoped to the exact command you granted. Switching to Claude Code rechecks the command-approval warning, and Codex tool sessions stay alive until an active reply finishes.
- **Settings → Reading aloud** adds four benchmarked voice-cloning models for audio.cpp (**OmniVoice**, **Qwen3-TTS 1.7B Base**, **VoxCPM 0.5B** and **Chatterbox**) and lists **Higgs Audio v3 4B** first. You can also ask the chat to change the address of a remote voice server.
- Usage rings and automatic agent selection use Gemini quota by default for Antigravity and match the active Antigravity model, show announced Codex global resets for secondary accounts using each account's own quota windows, and report main-chat and dispatched-task token counts and estimated costs separately.
- Empty areas of the overlay let clicks pass through to windows behind it. Task details keep the overlay bounds and stay open through new messages until you leave the full view, spoken messages scroll into view with their transcript, main-chat agents receive local message times and speech origin, and Skyreach has a new airplane icon.

## v0.6.1

- You can send Claude Code another message as soon as it answers, even while a command keeps running in the background.
- The main chat uses fewer tokens by fetching shorter chat previews and task summaries. It can still request details when it needs them.
- Skyreach keeps working notes from Claude Code, Codex and Antigravity on screen without reading them aloud. You can still hear the first response to a new message.
- Older tasks that need your attention stay visible. Skyreach clears reminders that a later answer in the same chat replaces and can clear a build wait when it verifies that the specified public GitHub Actions run succeeded.

## v0.6.0

- The task list now sits above the conversation. Open a task to see just its details. They stay open when you leave the full view and come back. Use the mouse Back button, Left Arrow or Backspace to return to the conversation.
- When Skyreach chooses an agent for a project task, it favors quota that would otherwise go unused before the next reset. It checks accounts at startup and every ten minutes. Point at a usage ring for a fresh reading. Rings for the same agent share the check.
- Tasks that need your attention come first. Skyreach brings requests for input to the main chat, including questions from Claude Code while it works. It distinguishes work waiting on something else from failures and remembers which requests were resolved by a follow-up, even after a restart.
- Tasks can work separately even without Git. Skyreach asks agents that edit a repository to commit the changes they checked. Side chats follow the main account, and each agent remembers its own model and thinking preferences.
- Open local Markdown files in a separate window with links and pictures relative to the document. The picture viewer fits each image to one window. Browse pictures from the same conversation, task or document with the arrows or mouse side buttons. Right-click links and pictures for more options.
- Ask the agent to watch an open window, even one behind another window. The overlay keeps the pet in place as panels open and close. Scroll over the pet to resize it up to 320%. Skyreach remembers the size and now bundles only DeepSeek Whale.
- The recording waveform takes the place of the message hint. Free mic keeps manual recording shortcuts out of the way, and typed instructions travel with recordings to other Codex providers. audio.cpp adds Magpie TTS, remembers a voice per model and shows which models can copy a voice.
- **Settings → Phone** lets you pair a separate phone client for chat and tasks. Nearby devices can negotiate a direct connection without a signaling service. Check the characters on both devices before allowing access. We have no recorded test on a physical phone.
- MirrorChyan settings appear only in Simplified Chinese. English and Simplified Chinese quick starts now include screenshots and link to the full guides.
- Turning off automatic screenshots also discards captures already in progress. Thanks to @zhbhub for [#2](https://github.com/ok-oldking/Skyreach/pull/2).
- A task report can no longer stop tasks or change a project summary. Thanks to @zhbhub for [#3](https://github.com/ok-oldking/Skyreach/pull/3).

## v0.5.0

- Free mic checks for speaker audio even when Windows reports that echo cancellation is on. If playback keeps leaking into the microphone, free mic pauses while the speakers play.
- **Settings → Recording** shows the microphone level even with free mic off. Both setup and recording settings can point you to Windows Voice Clarity when your microphone supports it and it is off.
- A waveform and timer show each recording as you speak, with free mic or hold-to-talk.
- Task cards show the model and reasoning effort. You can choose both for a single task. The blue dot pulses while the agent works.
- You can open local file links and copy commands from replies. Codex project tasks can use desktop controls for checks when you ask.
- Skyreach can read and change an OBS scene item's scale filter without opening menus when the optional OBS bridge is installed.

- Several tasks can now change the same Git repository at once without getting in each other's way, from any mix of Claude Code, Codex (also with several accounts) and Antigravity. The first works in the project's folder, and each independent one beside it in a worktree and branch of its own, next to the project in `.skyreach-worktrees`.
  Follow-ups, reviews and handovers stay with the files of their task and wait for their turn, and only one task at a time uses the desktop. When you ask for it, Skyreach combines the changes with the current project, runs the project's own check and only then writes them there, without a commit. On a conflict it stops and changes nothing.
- The chat can now look up what you said earlier in the same conversation, also after it was shortened, after a restart, or after another agent, model or Codex account took over. It reads the chats that your agents keep on this PC, and only when it needs them.
  Skyreach itself only notes which chats belong together, never their text. **New chat** still starts without any of it.
- The subtitles now follow a local voice more closely: they wait during pauses, meet it again at each comma, and allow for the delay of your speakers.
  For audio.cpp, **Settings → Reading aloud → Exact subtitles** downloads a model (1.1 GiB) that measures when each character is said. Without it, the position is an estimate.
- **GPT-SoVITS** can now read replies with a copied voice. Choose the folder of a GPT-SoVITS that is already on your PC, in the package with a Python of its own, in **Settings → Reading aloud**. Skyreach does not install it and changes nothing in its folder. A voice that you trained yourself can be used too: choose its GPT (.ckpt) and SoVITS (.pth) weights there.
- audio.cpp and GPT-SoVITS share one voice sample and its text. If you had two different ones, the one of the engine that was reading is used, and `config.json` keeps the other.
- **A voice server** can now read replies: enter the address, model and voice of any service with the speech API of OpenAI in **Settings → Reading aloud**. It plays while the sound is still arriving.
  An API key is encrypted for your Windows account, is only sent to that address, and never over an unencrypted connection to another computer.
- A finished task now shows how long its agent worked on it, without the time it waited in a queue or for a usage limit. Without a known start, such as after a restart of Skyreach, it shows no time.
- The chat can now read small text on large screens. Automatic screenshots and pictures you paste keep more detail, and the chat can enlarge just the part it needs, which uses less of your plan than the whole picture.
  Automatic screenshots are also forgotten an hour after you spoke.

## v0.4.0

- **audio.cpp** and its voice models are now downloaded in Skyreach. **Settings → Reading aloud** shows your graphics card and the version for it, and offers four voice models that read Chinese and English.
  This replaces the folder that you had to choose. If you used audio.cpp before, download it there once. Your old folder is left as it is, and you can delete it yourself.
- Skyreach can work with several Codex accounts. Each folder `.codex-<name>` in your user folder that has a Codex setup of its own is offered as another agent, for the main chat and for tasks, with its own chats, model and limits.
  An account that pays by API key reports no limits, so Skyreach says that what is left is not known.
- A new project task for which you name no agent now goes to the one with the most of its limits left. Scheduled tasks that choose their agent themselves do the same.
  Turn off **Settings → Other chats → Prefer the agent with the most remaining quota** to use the most recent agent of the project instead.
- Codex, Claude Code and Antigravity now have one model each, for the main chat and for tasks. What you picked before is kept. The popup of the ring at the top also lets another agent take over the chat, and stays open while you move the mouse into it.
- The countdown before a medium task is now 20 seconds. It starts when the reply has been read aloud and pauses while you speak. **Settings → Other chats** or a word in the chat changes its length.
- The whole conversation stays in view while you drag the overlay by the pet. Before, only the pet moved, and the rest came back afterwards.
- A task that an error or a used-up limit cut off is no longer shown as done. It says what went wrong, and a task that ended without a final answer now says **Not confirmed** instead.
- A task that was cut off can now go on after a restart of Skyreach, also in a new chat, and stays one entry with everything it did before. When it is not certain that a message arrived, Skyreach looks into the chat before it sends anything again.
- The task list now shows what each task is doing, such as the command it runs, and tells you when nothing has come from it for 5 minutes.
- Stopping a task now also ends the programs it left running in the background. Tasks are told to stop and report instead of waiting for a long time.
  That includes commands that Codex and Claude Code run in the PowerShell from the Microsoft Store, which used to go on.
- Side chats, which look something up while you go on talking, now use a fast model. **Settings → Chat** lets you choose another one.
  If your account cannot use that model, the side chat runs on what Codex is set to.
- The chat now gets smaller pictures of your screen and asks for all details only when it needs them, such as for code. That saves some of your plan.
- Every message now costs less: the chat reads the rules for settings, schedules, PC control, watching and projects only when it needs them. That cuts what Skyreach adds to each message by about 44%.
- Programs that Skyreach opens for you now start in your user folder. Before, one that was still open could keep Skyreach from being updated.
- When OpenAI has officially announced a global reset of the Codex limits, the limits that would reset later by themselves show its time, marked as a **global reset**. The announcements come from codex-resets.com, which is linked there.
  Claude Code and Antigravity have no source for coming resets yet and show their own times.

## v0.3.0

- You now have one conversation, and Skyreach looks after the chats behind it. Change the agent or the model with one button in the overlay header: the conversation stays, and a thin line shows where the other agent went on.
  The title, **New chat** and the menu with more options are gone from the header. To start fresh or to open an earlier chat, ask the chat.
- A long conversation is shortened by itself in a pause after a reply, with Codex, Claude Code and Antigravity. That keeps answers fast and saves some of your plan. You still see every message. **Settings → Chat → Shorten the conversation from** sets the size,
  from 180,000 to 220,000 tokens, and you can also ask the chat to change it.
- When a chat was deleted, became too long, or contains a recording that the agent cannot read, the conversation goes on in a new one instead of failing. The same happens when a large chat has rested so long that its agent
  would read all of it again: after an hour with Claude Code, 40 minutes with Antigravity and three hours with Codex.
- Skyreach can start tasks by itself, every day, on some days, at intervals, or once a day after it starts. Ask in the chat, such as “every workday at 9, have Claude Code review the open pull requests”. The chat tells you everything it saved.
  A run that was missed because Skyreach was closed or the PC slept is made up for once, you are asked, or it is skipped, as fits the task. **Settings → Other chats → Scheduled tasks** has the past runs and lets you run, pause, edit and delete.
  Nothing runs while Skyreach is closed.
- Larger or unclear tasks for your projects now wait for your **Send**, and medium ones start after 15 seconds unless you cancel or change them. Simple ones still start at once.
  **Settings → Other chats → Confirm tasks before sending** can also send everything immediately or always ask.
- A task that stops at a usage limit goes on by itself in the same chat after the limit resets, if that is within 12 hours. Its entry shows the time left, and you can cancel it.
- Tasks in other chats use less of your plan. A large chat that has rested for long gets no more tasks: Skyreach starts a new one with a note about the latest work, and tells you. The agents are also asked to read only what they need.
- When a task simply succeeded, Skyreach reads you the result itself and at once, without a reply of the chat. Failures, questions and longer results still go through the chat.
- Tasks that run, wait or need you always have their entry in the opened overlay. Only finished and failed ones fold, into one line of their own. The state comes first and in color, and what needs you is on top.
- Rings show how much of the account limits of Codex, Claude Code and Antigravity is used: one for the chat's agent in the overlay header, and one on each task. Their color changes at 75% and 90%. Point at one for a bar for each limit and the time until it resets;
  the ring in the header shows all three agents.
- The rings also tell how many tokens a task or the whole conversation used, and what they would cost at API prices, such as “~$0.42”. Skyreach works it out on your computer, without using a model. “≥” marks a count that is known to be incomplete.
- When a usage limit is used up, the message always names the agent. That includes Codex reading replies aloud, which only said that it stopped, and tasks of Claude Code and Antigravity, which failed without the reason or were shown as finished.
- What Skyreach's own chat should always know about you is now in one file, `AGENTS.md` in Skyreach's settings folder. Codex, Claude Code and Antigravity share it. Edit it under **Settings → Memory** or in any editor.
  Your prompt and learned preferences move there by themselves, and a copy of the old values is kept.
- Skyreach now learns from what you say, also when you speak. The chat notes lasting wishes, projects and names, and at the first start of a day the agent looks through your new messages once. Notes are saved without asking you.
  The settings show each change and can undo it, and what you delete is not learned again. The separate **Watching notes** panel is gone.
- The built-in guide for dictation and games is no longer mixed with your own text, so it stays up to date. You can turn it off.
- The pet stays where you put it, and the views open beside it: to its right, or to its left once the pet is in the rightmost quarter of the screen, and downwards near the top. The pet and the overlay can no longer be dragged off the screen.
- The pet no longer gets lost behind a borderless game, off the screen or after Show desktop. The tray icon always opens the overlay on top of all windows, and Skyreach also puts it back there by itself.
- The overlay header has buttons to keep the full view open, to hide the overlay when idle and to lock its position.
- The small view beside the pet is tidier and easier to open: being near it is enough, it does not vanish on the way from the pet, and a click on it or on the pet opens the full view. With nothing but the state of free mic to show, it is a slim label.
- A speaker button beside the message box turns reading aloud off and on again. Muted, Skyreach is silent at once and replies only show as text. Automatic screenshots are now a camera button there,
  and the button that stopped a reply is gone. A new message still interrupts a reply, and tasks keep their own Stop.
- Free mic waits two seconds instead of one and a half before it sends what you said, so a short pause in the middle of a sentence cuts less off. After longer speech it still waits up to three seconds.
- With Antigravity, the rest of an earlier answer is no longer read aloud when you add a message while it works.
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
