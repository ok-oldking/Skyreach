# LiveAI

Ask Codex a question, share your screen or get help without leaving your game.
Hold a key, speak and release, or just speak with free mic. LiveAI sends your words, keeps pictures of
your screen for Codex to look at when it needs them, shows the reply in a small overlay and can read it aloud.

This is the .NET / Avalonia rewrite of the Python app (`live-gpt`). It runs on Windows today
and is organised so macOS and Linux can be added without touching the chat logic.

## Using it

| Shortcut (default) | What it does |
| --- | --- |
| Hold **Right Alt** | Talk; on release your words are sent |
| Press **Right Ctrl** | Turn free mic on or off |

These are LiveAI's only two shortcuts. **Settings → Shortcuts** changes them, and **Restore default shortcuts** sets
these two again. An update keeps the keys you already have, also the earlier defaults Right Ctrl and Scroll Lock. Right Ctrl
only counts when you tap it alone: Right Ctrl+C or a click while you hold it does not turn free mic on or off. Keys you held before,
such as movement keys, do not matter. On keyboard layouts with AltGr, Right Alt is that key: characters you type with it are not
affected, but holding it for longer than 0.3 seconds starts a recording. Everything else, such as proactive mode
and automatic screenshots, has a button in the overlay.

While a reply is in progress, type a follow-up to switch **Stop** to **Send**.
Press **Enter** or click **Send** to interrupt the reply and send the new message in the
same chat. The partial reply stays in the overlay. Clear the text to bring **Stop** back.
If you stop a reply, **Continue** asks for the rest of it.

### Voice input

**Direct audio to Codex** is the default in **Settings → Recording**. LiveAI trims quiet
edges and sends the recording to the model as an Ogg Opus attachment (16 kHz mono,
24 kbps target). Use a Codex model that supports audio. The model answers the spoken
request in the same turn.

In managed chats, LiveAI displays the transcript from Codex when available.
LiveAI uses the selected Sherpa model, if installed, to caption direct audio in
the background. This also works when you reopen a chat with embedded Ogg Opus
recordings. The caption appears above any typed text and can contain recognition
errors. It stays on this PC and does not change what Codex receives. If no
transcript is available, the bubble keeps the **Voice message** label.

Codex can keep the audio and transcript in chat history. LiveAI removes its temporary
attachment after the turn.

Hold a shortcut to send on release. To prepare a draft, click the microphone to
start and click again to stop. Add text and press **Send**, or
remove the recording by clicking its **×**.

LiveAI opens the microphone in the communications mode of Windows, as calling apps
do. If the device supports it, Windows removes noise and the sound of your default
speakers. This applies only while LiveAI records and changes no Windows settings.

To keep microphone audio on this PC, select **Local transcription with Sherpa-ONNX**.
Choose a speech model and click **Download** once. A check mark means the model
is installed. LiveAI sends the transcript and any selected screenshots to Codex.
Switching to Sherpa discards any unsent audio draft.

| Dictation | Model | Download |
| --- | --- | ---: |
| Mandarin and English, including both in one sentence | X-ASR INT8 (default) | 168 MiB |
| Mandarin only | Paraformer | 213 MiB |
| English, prioritize accuracy | Parakeet 0.6B v2 | 631 MiB |
| English, prioritize speed | Parakeet 110M | 437 MiB |

Saved SenseVoice Small selections now use X-ASR. Saved Zipformer CTC selections now use
Paraformer. Download the replacement model if it has no check mark. NeMo Conformer
remains available while selected.

New profiles default to **Codex Read Aloud** in **Settings → Reading aloud** when Codex
Desktop is installed. With only the Codex CLI, they use a Windows voice if there is one.

Codex Read Aloud speaks through a Codex voice session, using your Codex sign-in and
no API key. LiveAI starts connecting when you send a message, so Codex Desktop can stay
closed and its window is left alone. OpenAI marks this Codex feature as experimental. It
was tested with Codex 0.167.1 and 0.179, and may count toward your plan's voice usage.
The voice is an AI model that is told to read the reply word for word, so it may
occasionally change a word. The session runs in a temporary read-only chat with your
MCP servers turned off, and LiveAI closes it if Codex tries to start a task.

If the voice session cannot start, for example because the network blocks UDP, LiveAI
uses the Read Aloud button in Codex Desktop. This works with Desktop set to English,
Chinese, Japanese, Korean, French, German, Italian, Spanish, Portuguese or Russian.
LiveAI looks for the reply in open Desktop windows. It can restore a minimized window,
select the chat from the project sidebar or open it by ID, which can switch the chat
shown in Desktop. LiveAI tries to keep the window in the background, although Windows
may briefly bring Desktop forward. LiveAI verifies the visible answer before pressing
Read Aloud, and the chat title unless it opened the thread by ID. Switching chats
during playback stops that audio.

Select **Codex Read Aloud** and choose a speaker by name and language, such as
**Wutong (Mandarin Chinese)**. The current speaker appears first, followed by
voices matching LiveAI's interface language. Changing the selection updates your account's
ChatGPT Voice and Read Aloud setting. **Test the voice** plays the speaker's
sample in the LiveAI interface language without sending a chat message.
Use **Refresh** to pick up a change made in another app.

Local voices skip the link label and URL. Links stay clickable in chat.
Codex Read Aloud handles replies with links and may speak the link labels.
If neither the voice session nor Desktop can play the reply,
LiveAI shows the error in the overlay and leaves the answer visible. It never switches
to a local reader automatically. Select **Windows native** to use a system voice.
Existing reader choices are preserved.

For replies that mix Mandarin and English, choose **sherpa-onnx · Kokoro INT8** and
click **Download** once (168 MiB). It runs offline on the CPU. Pick a voice by name,
sex and accent, then try the bilingual preview. LiveAI gives the 100 numbered Mandarin
voices display names and keeps Kokoro's names for Maple, Sol and Vale.
**audio.cpp** remains available for voice cloning.

**Recording** and **Reading aloud** share one **Download from** preference for sherpa-onnx.
Choose ModelScope, Hugging Face or hf-mirror in either place. The default is ModelScope
for Simplified Chinese and Hugging Face otherwise. If a source lacks a file or fails
verification, LiveAI tries the other sources and checks each file's SHA-256 before installation.

### Connect and choose a conversation

Sign in to Codex Desktop or the Codex CLI. If LiveAI is already running, choose
**Settings → Chat → Reconnect**. Codex is the only supported agent.

LiveAI reopens the Codex conversation you last used in LiveAI. If there is no saved
conversation or it is unavailable, LiveAI opens an empty draft in **LiveAI (Auto-managed)**.
Click the conversation title for **Recent chats**. The list only shows the chats in this
managed project, and LiveAI only opens those. Open chats from other folders in Codex.

When upgrading from ChatGPT Web, LiveAI keeps your prompt and learned preferences
and starts with a blank Codex draft. Existing Web conversations remain in ChatGPT.
LiveAI leaves browser profiles untouched.

### Free mic

Just speak: there is no key to hold. Each time you pause for about a second and a half, LiveAI sends what you said.
After more than 5 seconds of speech the pause may be longer, up to 3 seconds after 25 seconds. Messages go without a
picture; see [Automatic screenshots](#automatic-screenshots). Free mic is on by
default. Press **Right Ctrl**, or click the **sound wave** beside the microphone button, to turn it off or on.
LiveAI remembers your choice. A reply that is read aloud pauses while you speak, with free mic or the talk key, and
then continues where it was. A new reply waits until you are done and the one before it has ended. When Codex Desktop
reads the reply, it cannot pause, so speaking stops it. What you say joins the task Codex is working on, without
stopping it. If the task cannot take it, because Codex Desktop runs it, your message is sent after the reply. Only
**Stop** and a typed message end a task.

A message that joins a task also tells Codex which of its own words you had just heard, at most the last two sentences
and the one you interrupted. So "let him test it" can refer to what was read aloud last. Codex gets them separately from
your message, and only from the open chat. LiveAI does not write them to its logs.

If another app such as Codex Desktop has LiveAI's chat open, LiveAI cannot add to a reply there. It then continues in a
copy of the chat with the same history, so that you can keep talking while Codex works. The original stays as it is, and
both are under your recent chats. If the other app is still replying, your message waits for that reply first.

Quitting LiveAI stops a task that it runs, so LiveAI asks first. Hide it to let the task finish. If a task was
interrupted while the chat is open in Codex Desktop, Desktop pauses the chat, and LiveAI tells you to click
**Resume** there.

After a restart, LiveAI looks for the reply that was still open. If Codex Desktop is writing it or it waits in Codex's
queue, LiveAI follows it and reads it out. If it ended meanwhile, it is in the chat. If it was cut off, press **Continue**:
Codex first checks what is already done, then finishes the rest. LiveAI never sends such a message again by itself. For
this it saves the IDs of the chat and the message in `open-reply.json` in its settings folder, never the text. Messages
that still waited in LiveAI are lost when it closes.

When a command in a LiveAI chat needs approval, a Codex reviewer checks its risk and allows or refuses it, so a task
does not wait for you. It can make mistakes. Change it with **Settings → Chat → Commands that need approval**.
**Ask me in Codex Desktop** makes LiveAI refuse such commands in tasks it runs itself. **Approve everything** gives
Codex full access: any command runs on your PC without a check. A chat with full access keeps it until you change it
in Codex Desktop. A chat that is already open in
Codex Desktop keeps its own setting until LiveAI runs a message in it.

LiveAI cannot see approval requests in Codex Desktop. When a task there shows no progress for 30 seconds, LiveAI looks at its
open step. If that step needs an approval, LiveAI says that Desktop may be waiting for it, also while an approved command
still runs. If it cannot tell, it says only that there is no progress. It says nothing while Codex thinks or
writes its answer, or when the chat never asks, such as with full access.

Windows removes the sound of your default speakers from the microphone, so videos, games and LiveAI's own voice do
not count as you speaking. If your microphone does not support this, free mic waits while anything plays. Select
**I use headphones** in **Settings → Recording** to keep it listening.

Free mic ignores sound below **Minimum voice level** in **Settings → Recording**. The default of -50 dB only drops faint
sound. Raise it to ignore people farther away, or move it all the way down to turn it off. While free mic listens, the bar
below it shows how loud you are: speak normally and set the level a little below that. Hold-to-talk is not affected.

Other people near the microphone can still be heard:
LiveAI does not recognize who is speaking. In managed chats, Codex can drop speech that was clearly not meant for it
or makes no sense. LiveAI then hides the message and deletes it from the Codex chat. If it was said during another task,
Codex cannot delete it alone, so it is only hidden in LiveAI.
Every message sent this way uses a Codex turn, and it is sent as audio or text as chosen above.

The first start downloads a small speech detector (Silero VAD, 0.6 MiB, from GitHub). It runs on this PC, and sound
that is not speech never leaves it. If a dictation model is installed, LiveAI also uses it to drop filler sounds
and its own words.

The button is blue while free mic listens, solid and pulsing while it hears you, and amber while it waits. The
status is in its tooltip. A blue dot on the pet shows that free mic is on. LiveAI closes the microphone while the
overlay is hidden or minimized, and after ten minutes without speech, mouse, keyboard or controller input. It opens
again when you are back. The overlay does not hide by itself while free mic listens. The talk keys keep working.
If the microphone is disconnected while free mic is on, free mic waits for that same microphone and continues by itself
within seconds after it is back. The button is amber and the status names the microphone. LiveAI does not switch to another one meanwhile.
Turn free mic off to stop waiting, or choose another microphone in **Settings → Recording**. A sentence that the disconnection cut off is not sent.
After three minutes of speech without such a pause, LiveAI stops and keeps the recording as a draft for you to check.

### Proactive mode

Click the **eye in a frame** beside the microphone button while you are in a game or app. LiveAI sends Codex a screenshot of that window, and Codex
says what it can offer with a few choices, such as warning you about something, coaching you or just
chatting along. Click a choice, or answer by typing or by voice (“the second one”, or something else).
LiveAI then starts watching the window. Click the button again to stop. There is nothing to set up.

You can also ask in a managed chat, by typing or by voice: “Keep an eye on this and warn me
when my health is low”, “Watch the timer instead”, “Stop watching”. Codex uses LiveAI's MCP
tools to start, refocus or stop.

Hints improve as you talk. When you say which hints help, how often you want them, or what
you are working on, Codex updates its notes, up to 1,200 characters. Later sessions use the notes, your
recent messages in the open chat and the hints you dismissed. To read, edit or clear the notes, open
**Proactive mode notes and tools** from the **More options** menu in the overlay header. **Learn preferences** in Settings turns them off.

Hints appear in the overlay for about 20 seconds and are read aloud by the voice you chose for replies.
A green dot on the pet shows that a window is being watched.

Watching starts off. LiveAI compares window images locally and sends a settled first view and
significant changes to Codex, never the whole screen or other windows. Each check uses your
Codex account. Checks are at least 15 seconds apart and slow down to one every 30 seconds while there is
nothing to say. After about three quiet minutes Codex looks for something useful or friendly to say, unless
you asked for quiet. They pause after two minutes without mouse, keyboard or controller input and resume when
you are back. LiveAI only reads how long ago the last input was, never which keys. A session ends after 120 checks or an hour, when you hide the overlay, or when the
window has been closed or minimized for five minutes. Protected and some accelerated windows cannot be
captured. Your own messages take priority. The watcher uses a separate temporary thread in the
managed project, with Codex memory disabled.

If hints seem wrong or missing, the log shows the outcome of every check. **Settings → Advanced → Developer mode**
(or starting LiveAI with `--dev`) also saves each check's screenshot, question, answer and reason in
`logs/proactive`, for the last 100 checks. They can show private content and stay on your computer.

### Spoken and on-screen replies

Managed LiveAI chats automatically offer Codex MCP tools for presenting a reply and for
[proactive mode](#proactive-mode). They work with app controls turned off.

| Tool | What you see or hear |
| --- | --- |
| `display_message` | The full Markdown answer, including code and tables. |
| `show_transcript` | The original spoken request in your message bubble for direct audio. |
| `speak` | Short phrases played in order by the selected voice. Compact subtitles follow the spoken version during playback. |
| `set_progress` | A temporary description of the work in progress. |
| `notify` | A dismissible message in the overlay during this turn. |
| `offer_choices` | Buttons with what proactive mode could do, for you to pick from. |
| `start_proactive`, `stop_proactive` | Proactive mode turns on, changes its focus or turns off. |
| `proactive_status` | Nothing. Codex reads whether it is on, its notes and recent hints. |
| `update_proactive_notes` | The updated notes in the sparkle panel. |

Codex's first short message, such as "I'll check the release notes", appears right away until
the answer replaces it. The selected voice speaks that message and then the `speak` phrases as
they arrive. Local voices also speak the later messages from before the answer. A message that still waits for the voice
is skipped when something newer arrives. Without `speak` phrases, it reads Codex's final answer. Words appear in
the subtitles as you hear them. Local voices do not report words, so LiveAI estimates them
within each sentence. When Codex Desktop has to do the reading, it waits for the finished
reply and the subtitles show the text from the start without following the voice. **No automatic reading** keeps it silent.
Reopening a chat restores the latest successful display from the saved tool
record when available. Voice, progress and alerts do not replay. Codex Desktop may show
the shorter final summary.

### Give the current Codex chat access to LiveAI

In the sparkle panel, select **Enable for this chat**. On the next message sent through
LiveAI, the chat can read basic settings and, in managed chats, enabled preferences.
During proactive mode it can request the selected window within the same check budget.
Sharing a window sends its contents to Codex. Choose a window without sensitive information.

- Ask to change auto-hide or the pet idle timeout. Review the proposal, then approve
  or decline it. The panel offers **Undo setting change** after approval.
- Choose **Allow messages to** to expose one other chat from the recent list. Check
  the destination and text before approving a send. The receiving session may act on
  that message. Its reply stays there.
- In a managed chat, Codex can propose an additional preference based on your latest
  message. Check the quoted evidence and the suggested wording before approving it.
  Up to 12 reviewed preferences are available in managed chats. Use **Settings →
  Prompt** to forget or undo them.

**Disconnect controls**, switching chats, hiding the overlay or waiting one hour revokes
access to controls. LiveAI hosts MCP on a random loopback port and configures its own Codex
connection per chat. It leaves global Codex configuration alone. A conversation owned
by Desktop may continue with ordinary chat only. Try a fresh LiveAI chat in that case.

### Automatic screenshots

The **Auto screenshots** switch (自动截图) next to the message box is on by default, and LiveAI remembers when you turn it
off. Your messages never carry a picture, and there is nothing to choose: Codex decides itself whether it needs to see
your screen.

While the switch is on and you speak, with free mic or the talk key, LiveAI keeps pictures for Codex: a set the moment you
begin, then one every second until you stop. A set has the window you are in at that moment and each screen. When the
overlay itself is in front, the window you were in before it counts. So Codex sees what you meant, even after you switched
windows. Codex finds them with `list_snapshots` and reads one with `get_snapshot`. It can also take a new picture of any open
window or screen with `capture_window`, which shows the present, not the moment you spoke. A message that joins a running
task also tells Codex which pictures belong to it.

The pictures stay in memory only, for your latest six utterances and at most 200 MB. They are lossy, about 100 KB each,
and taking a set costs roughly a third of one processor core each second while you speak. Speech that free mic ignores
keeps none. Turning the switch off stops any pictures being taken, forgets those kept, and Codex's picture tools then
refuse. Earlier versions offered a screenshot picker; if you had chosen **No screenshot** there, the switch starts off.

### Let Codex control this PC

**Settings → Chat → Let Codex control this PC** is on by default. If you previously turned it off, it stays off.
When enabled, Codex can see and operate every window from LiveAI's own chats without asking you each time.
You do not need ok-use or any other tool. Try “Open Notepad
and write a shopping list” or “What does the error in this window say?”.

| Tool | What it does |
| --- | --- |
| `list_windows` | Lists the open windows. |
| `inspect_window` | Reads a window's text and controls, also while it is covered. |
| `screenshot` | Takes a picture of a window, a screen or a part of one. |
| `control_window` | Presses buttons, fills fields, chooses items, clicks, types, scrolls and drags, with several steps in one call of up to 45 seconds. |
| `open_app` | Opens an app, file, folder or web address. |

Codex works in the background where it can, so you keep your mouse, keyboard and window. The overlay shows which window
it is using. **Stop** ends it, and so does turning the setting off. The setting applies from your next message.

- What Codex reads from your windows goes to Codex. Text in a window or web page can try to mislead it. Codex is told to
  ask before it buys, sends or deletes something you did not ask for, but LiveAI does not enforce this.
- In these chats LiveAI turns off ok-use and Codex's own computer use. Your Codex settings stay unchanged, and both keep
  working elsewhere. **Commands that need approval** covers commands only, not these tools.
- Games and some custom apps ignore background input. Codex then has to bring the window to the front for a moment.
  It stops if you switch to another window or something covers the place it wants to click.
- A browser or Electron app that is completely covered carries out actions but does not show the result until it can be
  seen again.
- Apps that run as administrator can only be controlled when LiveAI runs as administrator too.
- LiveAI's own windows are off limits. A chat that Codex Desktop is running does not get these tools.

### Give work to your Codex, Claude Code and Antigravity chats

**Settings → Chat → Let Codex give work to your other chats** is on by default. If you previously turned it off, it stays off.
With it enabled, ask in your own words, by
text or voice: “In the website project, fix the login page”, “Ask the bot project which tests fail” or “Create a project
for a recipe app and set it up”. You do not need the exact name. Say “Claude”, “Codex” or “Antigravity” to choose the app. Otherwise the
chat that fits decides, and a new chat uses the app that the project used last.

1. **Find.** Codex compares your words with your projects, chat titles and recent activity. If that is not enough, it reads
   the project's README and saves a short summary with the project's main language, which it uses from then on until the
   README changes. It asks you when
   several projects fit. Projects without activity for three weeks count as inactive, and it checks with you before it
   sends work to one.
2. **Send.** It writes a complete task in the language of that chat and sends it without asking. A new chat gets the
   project's main language, whatever language you speak to LiveAI. The agent also
   decides whether the task starts now or waits behind the work in a busy chat, unless you say so yourself.
3. **Report.** You can keep chatting. When the task ends, LiveAI brings the result to the open chat, once you are not
   talking and no reply is in progress.

**The task list.** While there are tasks, the overlay shows a line such as “Tasks · 1 running”. Click it for one entry per task, with a short
summary in your language, its state, the app, the project and the time. An entry only offers what the app allows: open the chat in Codex or Claude
Desktop, stop the task, or try again after a message that was certainly not delivered. It also says when a task needs you or when a correction has
not taken effect. An amber dot on the pet means that a task needs you.

**What comes next.** Ask for a follow-up in advance, such as “review it when the fix is done”. LiveAI sends it once, when the first task completes,
and drops it if that task fails or is stopped. The list shows it and can cancel it. A result alone never starts new work.

**Work you started yourself.** Ask “How is the website chat doing?” and LiveAI only reads the chat. Say “Check on it and tell
me when it finishes” and LiveAI follows what is running there now and brings you the result once. It sends nothing to that
chat. If the work has already ended, you get the result at once. What you ask in that chat afterwards is not followed. Tell
LiveAI to stop following, and the work goes on without it. LiveAI also goes on following after a restart. A result says
whether the work was completed, stopped or failed, for example because its app was closed.

**Several tasks and changes of mind.** Tasks run side by side, also in one project, and each brings its own result. Say what you
want changed while a task runs, such as “tell it to keep the old button”, and the agent in LiveAI's chat adds that to the running
task where the app allows it. It also decides whether new work joins a running task, waits behind it or gets a chat of its own. Two chats that change the same files at
once can overwrite each other. The agent is told to avoid that, but nothing enforces it.

- Tasks that LiveAI runs itself, tasks in Antigravity and tasks in a chat that is open in Claude take a message while they work.
- Codex Desktop takes none from other apps during its own turn, and only you can stop that turn. LiveAI then sends nothing by itself. The
  agent is told so and chooses: it can queue the message in the same chat, where it has no effect until the current reply ends, or start independent
  work in another chat.
- LiveAI tells apart whether the running work has your message, whether it still waits, whether nobody confirmed it, or whether
  nothing was sent. It does not send an unconfirmed message again by itself.

**Side chats.** LiveAI's own chat writes one reply at a time. For a question that takes a while, such as research on the
internet, it can start a side chat in its own project and stay free for your next question. Several side chats run at the
same time, and each brings its answer to the open chat when it is done. You find them under your recent
chats. A side chat does not see the open chat, your screen or LiveAI's tools, and it ends when you quit LiveAI. Codex decides when to use one. You can
also ask for it: “Look that up on the side”.

Up to 20 tasks run at once, counting side chats, and LiveAI follows up to 20 more chats. Ask how they are going, or ask to
stop one. New projects go beside your other projects
unless you name another folder.

- Each chat keeps its own permissions, and LiveAI never approves anything for it. A new Codex chat gets the permissions of the
  latest Codex chat that you started in that project, whether that is full access or read-only. Without one, it gets those of
  LiveAI's latest chat there, or else Codex's default. If Codex Desktop has the chat open, it
  runs the task and asks you there. LiveAI tells you when such a task may be waiting. Claude Code and Antigravity
  say so themselves. Codex does not, so LiveAI looks for an open step after 30 seconds without progress, and a long command can look the same. A task that LiveAI runs itself
  cannot ask, so an action that needs you is refused.
- **New Codex chats stay in the sidebar of Codex Desktop**, under their project, and you can go on there. If Desktop is open,
  it runs the new chat in the background, without switching to it. It then asks you for approvals, and only you can stop the
  task there. If Desktop is closed or older than version 26.1215, LiveAI runs the task, and Desktop shows the chat after its next start. In
  a project that Desktop has not loaded yet, the chat is under **Recents** until then.
- **Claude Code.** LiveAI continues a closed chat itself. If the chat is open in Claude, it gets the message there and
  LiveAI reads the answer. A chat that skips permission checks takes no such messages while it is open, and LiveAI runs
  it in auto mode when it is closed. You need Claude Code, or Claude Desktop, signed in.
- **New Claude Code chats appear in the sidebar of Claude Desktop**, under their project, while LiveAI works in them and
  afterwards, and you can go on there. Claude Desktop switches to the new chat but does not come to the front. If it is closed
  or older than version 19.39161 during the whole task, the chat is not added. Continue it through LiveAI or with `claude --resume`.
- **Permissions in Claude Code.** A chat keeps the permission mode you chose for it in Claude. A new chat, and one that only
  programs have used, gets the mode of your latest chat in the project. Nobody can approve anything in a task that LiveAI runs, so
  what would ask is refused, and the result says so. To go on, open the chat in Claude Desktop, ask it to continue and approve
  there. Or choose **Allow everything** under **Settings → Chat → Claude Code tasks that need approval**. LiveAI then runs new, closed and
  idle chats without any check. A chat that is working or open in a terminal keeps its own mode. Claude Desktop may show **Manual**
  for a chat that LiveAI started: that applies to what you send there yourself.
- **Models.** Under **Settings → Chat → Models for tasks in other chats** you choose a model and a thinking level for each app. **Default**
  names neither, so everything stays as each app decides. **Flagship**, **Balanced** and **Economy** show the model they stand for now and
  follow new versions within ten minutes. A model you pick yourself stays. This does not change any app's own settings or LiveAI's own chat,
  which has [its own choice](#use-codex).

  | | Flagship | Balanced | Economy | Who keeps this up to date |
  |---|---|---|---|---|
  | Claude Code | Fable | Opus | Sonnet | Claude Code itself |
  | Codex | Astra | Sol | Luna | Codex lists new versions. LiveAI has to learn a product line with a new name. |
  | Antigravity | `pro` | `flash` | `flash_lite` | Antigravity itself, with the thinking level |

  The lists come from Codex and Claude Code themselves. For Antigravity, LiveAI reads the list saved with your latest conversations, so it can be
  a little old. If a choice is not offered or the model lacks the level, LiveAI sends nothing and says why. A chat that is open in Codex Desktop
  or Claude Code keeps the model set there, and the result says so. A chat that LiveAI ran with another model stays on it afterwards.
- Codex reads the titles and recent messages of your other chats for this, also those of Claude Code. A result from another chat can never send a
  further task by itself.
- Quitting LiveAI ends the tasks it runs itself, and it warns you first. Tasks in Codex Desktop, in Antigravity or in a
  chat that is open in Claude go on, and LiveAI reports them after the next start.
- **Antigravity.** It has to be open. LiveAI adds a small sidecar named LiveAI to it, which the switch turns on and off.
  Antigravity runs a task with the permissions you set there. In Turbo mode it runs commands without asking anyone. A new
  chat needs a project in Antigravity for that folder. If a command such as a server goes on after an answer, LiveAI waits a
  minute for more, then goes on and says so in the result. LiveAI reads the answers from Antigravity's own files, whose format
  can change with an update.

### Edit the prompt

**Settings → Prompt** contains one editable prompt shared across interface languages. The general-purpose default handles dictation silently, gives quick directions
during gameplay and allows detailed answers for writing, programming and research.
Edits save automatically. **Sync now** applies them immediately. **Restore default** uses
the current interface language. Clearing the text disables instructions and learning.

### Learned preferences

**Learn preferences** is on by default. LiveAI checks short English and Chinese requests
after successful replies in the overlay’s managed chats. For example, “From now on, keep
coding answers short” takes effect after one reply. Two requests for the same style also
count, even across restarts. LiveAI skips one-off requests marked “this time”,
interrupted exchanges and imported history.

The learner uses local rules for length, formatting, examples, sources, units and answer
language. It can distinguish gaming, programming, research and comparisons. It stores up to
12 learned and 12 pending preference IDs in settings. Automatic learning saves only
these IDs. Reviewed additions store the wording you approved. Check **Settings → Prompt** to review
the rules, forget one, clear them or undo the last change. Turning learning off keeps the
saved preferences but stops applying them.

LiveAI syncs your prompt and preferences to the managed workspace and uses the latest
instructions when it starts or resumes a managed Codex thread. A chat already open
in another client may need a new conversation to pick up changes.

### Prompt migration and sync

When upgrading, LiveAI imports the selected prompt for the current language. It keeps the old
library in `legacy_prompts` in `config.json` for recovery. The active setting is `prompt`.
A custom prompt stays the same when you change the interface language.

If the game runs as administrator, Windows hides its key presses from normal apps; run LiveAI
as administrator too (LiveAI warns when this happens).

### Start a LiveAI project chat

Choose **New chat** in the overlay. Codex remembers its last saved chat.
Chats from other folders stay in Codex and do not appear in **Recent chats**.

**Codex** uses one local **LiveAI (Auto-managed)** project under `projects/codex` in
LiveAI’s settings directory. Existing projects keep their original folder and history. To show the project in Codex Desktop, choose **Settings → Advanced →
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
1. Sign in to Codex. If needed, choose **Settings → Chat → Reconnect**.
2. Choose **New chat** in the overlay, or click the conversation name
   to reopen a chat. LiveAI loads the last 10 turns of a chat.
3. Type a prompt or hold a talk shortcut. Check **Settings → Recording** to choose how speech is sent.
   Typed prompts take no pictures.
4. **Model** in the overlay sets the model and thinking level of LiveAI's own chat. **Settings → Chat → Model for LiveAI’s own chat** changes the
   same choice, which LiveAI keeps. It is separate from the models for tasks in other chats and does not change Codex's settings.
   It applies to your next message, in new and open chats. A reply that is running keeps its model, also for what you add to it.
   **Flagship**, **Balanced** and **Economy** follow the list that Codex gives for each message. A model you pick yourself stays.
   With **Default**, an open chat stays on its model, and Codex's settings decide for new ones. If you never chose a model here, a new chat
   goes on with the model of the chat before it. If Codex does not offer the choice, LiveAI sends nothing and says why. A chat that Codex Desktop
   answers keeps the model set there, and LiveAI tells you. Proactive checks do not use this choice.

**Who answers.** LiveAI adds each message to the chat's Codex queue. If the chat is open in
Codex Desktop, Desktop answers it without coming to the front. LiveAI shows progress notes
and the final answer as Desktop saves them. Desktop may show its own notification.
LiveAI streams text directly for chats loaded in its own app server. For other chats, it
gives Desktop two seconds to pick up the message before trying to start the reply itself.
Stop withdraws a message that hasn't started, or stops a reply LiveAI is writing. It can't
stop a reply Codex Desktop is writing. In that case LiveAI stops following the old reply
and adds the new message to Desktop's queue. LiveAI declines any approval request in replies it writes,
so review approvals in Codex Desktop.

**Read aloud.** In managed chats, Codex can send a short first phrase through
`speak` while it prepares the rest of the answer. LiveAI starts local synthesis
as each call completes and queues later phrases on the same playback stream.
It skips repeated sentences from earlier calls and limits speech to 800 characters
per turn. Windows voices and Kokoro synthesize a sentence at a time. Supported
audio.cpp models can stream audio within a sentence. Press **Stop** or start
talking to discard queued speech and interrupt playback.

If Codex omits `speak`, LiveAI reads the displayed answer at the end of the turn,
skipping tables and code. If the tools are unavailable, LiveAI can start reading
completed paragraphs of the standard Codex reply as they arrive.

**Formatted replies.** Expand the overlay to see headings, emphasis, lists, tables,
links and code blocks. Subtitles and local speech use plain text.
Markdown images appear as links and open only when clicked.

The queue API is experimental in the Codex CLI, so a Codex update may change it.

## Building

Requires the .NET 10 SDK.

```powershell
dotnet build LiveAI.slnx
dotnet test tests/LiveAI.Tests
dotnet run --project src/LiveAI.App
```

### Testing a live chat

To test the four text-reply outputs with synthetic text in an ephemeral Codex thread, use
the following command. This uses the signed-in account and checks two successive
spoken phrases before the turn ends without playing audio.

```powershell
dotnet test tests/LiveAI.App.Tests --filter FullyQualifiedName~PresentationCheck --environment LIVEAI_TEST_PRESENTATION=1
```

With the Codex CLI on PATH and signed in, the following opt-in test creates a chat in
the managed workspace, sends a random test label and checks the reply. It uses your
Codex account and leaves a test conversation in the project.

```powershell
dotnet test tests/LiveAI.Tests --filter FullyQualifiedName~CodexAppServerCheck.StartsARealCodexChat --environment LIVEAI_CODEX_LOCAL_PROJECT=1
```

To check tasks in other chats, run this. It creates small projects and chats, in Codex and Claude Code, and removes
them afterwards:

```powershell
dotnet test tests/LiveAI.App.Tests --environment LIVEAI_TEST_AGENTS=1 --filter "FullyQualifiedName~AgentTasksCheck"
```

To check which agent a short spoken message such as "let him test it" reaches, run this. The other agents are simulated.
`LIVEAI_FOLLOWUP_AUDIO=1` speaks the messages with the Kokoro voice:

```powershell
dotnet test tests/LiveAI.App.Tests --environment LIVEAI_TEST_FOLLOWUP=1 --filter "FullyQualifiedName~FollowUpCheck"
```

For Antigravity, set `LIVEAI_TEST_ANTIGRAVITY` to a folder that is a project in Antigravity, used only for tests, with
`Next: 19:35` in `heron.txt`. The test chats stay in that project. The check turns the LiveAI sidecar off at the end.

### Working on the UI

| Option | Effect |
| --- | --- |
| `--dev` | Save the screenshot and answer of each proactive check beside the logs |
| `--demo` | Fill the overlay with a sample conversation; no agent connection or shortcuts |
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
start — and a failure anywhere undoes the whole update. Settings, logs and the managed workspace live in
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
    Chat/                   Agent interfaces, Codex app server and MCP tools
    Updates/                In-app update: GitHub and Mirror酱 sources, range reads, applying
    Voice/                  Ogg Opus encoding, sherpa-onnx recognition and synthesis, audio.cpp server, streaming LocalVoice
    Configuration/          AppSettings (same snake_case keys as the Python config.json)
    Localization/           English source strings, Simplified Chinese catalog
    Pets/                   Codex-format pets (pet.json + 1536-px sprite sheet)
    Platform/               Interfaces each OS implements
  LiveAI.Platform.Windows   Win32 implementations
  LiveAI.App                Avalonia UI: overlay, settings, tray, controls
tests/LiveAI.Tests          xunit tests for Core
assets/pets                 Bundled pets, copied next to the executable
```

**Agent backends.** The overlay uses `ILocalChatBackend` for chat, history, prompt and
voice events. Model selection is optional through `IModelPicker`. Codex is the only
enabled agent. The experimental Claude Code implementation still needs work.

**Threads.** `CodexAppServerBackend` sends JSON-RPC requests to `codex app-server`
over stdio on one worker loop. View models post its events to the UI thread. Hotkeys
are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind interfaces in
`LiveAI.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; a modifier on its own toggles free mic on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, lossless WebP via SkiaSharp |
| `IAudioOutput` | WASAPI through NAudio |
| `ISystemVoice` | Windows.Media.SpeechSynthesis |
| `IMicrophone` | 16 kHz mono capture for direct audio or local transcription |
| `IDesktopIntegration` | Focus restore, capture exclusion, elevation check, Codex discovery, Run key |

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
