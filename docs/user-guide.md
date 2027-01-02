# Skyreach user guide

[Overview](../README.md) · [Development](development.md)

## First run

On the first start, a setup wizard opens:

1. **Agent.** Choose Codex, Claude Code or Antigravity. The wizard shows which ones are installed and signed in, and links to the guide of one that is not.
2. **Permissions.** Decide about automatic screenshots, free mic and the other things Skyreach may do. Skyreach starts no agent, shortcut or microphone before
   you choose **Agree and continue**. If you close the wizard before that, Skyreach quits and asks again next time.
3. **Reading aloud.** Choose who reads replies: Codex Read Aloud, a Windows voice, Kokoro, audio.cpp, GPT-SoVITS, a voice server or nobody. **Test the voice** plays a sample. These are the
   options of **Settings → Reading aloud**. Voices that need a download can be set up here too.
4. **Microphone.** Ask “What can you do?” aloud. With free mic on, just speak and pause. With it off, hold the talk key that the page shows, speak and
   release it. Moving bars show how loud you are; if they stay flat, choose another microphone. As soon as the agent takes the
   question, the wizard closes and the answer appears in the overlay. You can also skip this.

**Settings → General → Run setup again** opens the wizard at any time.

| Shortcut (default) | What it does |
| --- | --- |
| Hold **Right Alt** | Talk; on release your words are sent |
| Press **Right Ctrl** | Turn free mic on or off |

These are Skyreach's only two shortcuts. **Settings → Shortcuts** changes them, and **Restore default shortcuts** sets
these two again. An update keeps the keys you already have, also the earlier defaults Right Ctrl and Scroll Lock. Right Ctrl
only counts when you tap it alone: Right Ctrl+C or a click while you hold it does not turn free mic on or off. Keys you held before,
such as movement keys, do not matter. On keyboard layouts with AltGr, Right Alt is that key: characters you type with it are not
affected, but holding it for longer than 0.3 seconds starts a recording. Automatic screenshots have
a button in the overlay. To have Skyreach [watch a window](#watching-a-window), ask for it.

While a reply is in progress, type a follow-up and press **Enter** or click **Send** to interrupt the reply and
send the new message in the same chat. The partial reply stays in the overlay. To only silence the voice, click the
**speaker button** next to the message box.
The agent is told what was cut off, why, and which tasks it had already sent, so it can answer you first and then finish
what you still want. What you stop with **Stop** counts as cancelled until you ask for it again.
**Shift+Enter** starts a new line. A long message in the conversation shows its first lines, and **Show all** opens the rest.

### Place the overlay

Drag the pet, or an empty place of the opened overlay, to move it. All of it stays on the screen, and the pet can be anywhere on it, also in a
corner. The pet stays where you put it, and the views open beside it: to the left of a pet in the rightmost quarter of the screen and to the
right of one anywhere else, upwards, or downwards near the top of the screen. The full view comes along while you drag the pet, and changes its
side on the way where it has to. Otherwise an open view keeps its side until it closes. Where a view does not fit beside the pet, such as on a
small screen, the pet makes room while the view is open and goes back afterwards.

Drag the edges away from the pet to resize the full view, down to the width of a phone (360). Below a width of 520, the pet stands under the panel, or
over it near the top of the screen, and the panel has all of the width. The settings window also gets that narrow, and then lists its pages as symbols at the top.

The header has a button each for **Keep expanded** (the pin), **Hide the overlay when idle** (the eye) and **Lock position** (the lock). They are lit while on, and there at every width.
**Offline** in red means that the agent of the chat is not connected. Point at it to see why.

Point at the pet to open the small view, and move on to that view to open the full one. A click on the pet opens the full view directly. The
small view also opens by itself while something is going on, such as a reply or an error. The pet has no tooltip.

Use **Minimize** beside Close to put the whole overlay, including the pet and captions, on the Windows taskbar.
Speech, replies and task notifications stay in the background. Double-click the taskbar icon to restore the full view.
The pin, microphone and idle-hide preferences stay as you set them. Window observation ends when its indicator disappears.

Click the tray icon, or choose **Show Skyreach** in its menu, to open the full view on top of all windows, also when the overlay was
minimized. It stays for ten seconds or until you pointed at it. When a borderless game covers the overlay, Skyreach puts it back on top by
itself. After **Show desktop** (Win+D) it comes back once you continue in a window. A game in exclusive fullscreen mode can still
hide it, so choose borderless there.

### Paste pictures, files and text

Press **Ctrl+V** in the message box. What you pasted appears above the box, and its **×** removes it again. Send it with a question or
alone. This works the same with Codex, Claude Code and Antigravity as Skyreach's own chat:

| What you copied | What the agent gets |
| --- | --- |
| A screenshot or an image from a web page | The picture itself |
| PNG, JPEG, WebP, BMP, ICO and GIF files | The picture and the path of the file. Of an animation, the picture is the first frame. |
| Any other file, such as PDF, Word, Excel, code or ZIP | The path. The agent opens the file on this PC with its own tools, so what it can read depends on them. |
| A folder | The path |
| Text, also from Word, Excel or a web page | The text without its formatting. From 12 line breaks or more than 1,500 characters it becomes an attachment of its own. |

Neither agent can listen to audio, watch video or directly see pictures such as HEIC, AVIF, TIFF, SVG and PSD, or damaged ones. Skyreach attaches them
as files for the agent's tools and tells you so. It attaches nothing, and says why, when a file cannot be read, when the items are not files on this PC,
such as an attachment inside a mail program, or when an app copied something in a format of its own.

- A message takes up to 20 attachments, and up to 15 MB of pictures. Large pictures are scaled down to 2,000 pixels on the long edge.
- Files and folders are not copied. The agent reads them as they are when it works on your message.
- Click a picture to open the viewer. Use the arrows or the side buttons on your mouse to browse pictures in the same conversation, task or document. Opening another picture reuses the window.
- Click a pasted text above the box to edit it as normal text. Click a file to see it in its folder.
- Words you speak take along what you pasted, with the talk key and with free mic. Text you typed stays in the box when free mic sends.
- A ring around the send button turns while a message is on its way. Then the conversation shows what the reply does, and each task has its
  own card. Above the message box there are only errors, which you can close, a missing connection and short news that goes away by itself.
- If a message could not be sent, its attachments return to the box. The same happens when the agent ignores what free mic heard.
- Copied pictures and very long texts are kept in the `pasted` folder beside your settings, and deleted after 30 days.

### Voice input

**Direct audio to Codex** is the default in **Settings → Recording**. Skyreach trims quiet
edges and sends the recording to the model as an Ogg Opus attachment (16 kHz mono,
24 kbps target). Use a Codex model that supports audio. The model answers the spoken
request in the same turn. [Antigravity](#use-antigravity) takes recordings the same way with its Gemini models.

In managed chats, Skyreach displays the transcript from Codex when available.
Skyreach uses the selected Sherpa model, if installed, to caption direct audio in
the background. This also works when you reopen a chat with embedded Ogg Opus
recordings. The caption appears above any typed text and can contain recognition
errors. It stays on this PC and does not change what Codex receives. If no
transcript is available, the bubble keeps the **Voice message** label.

Codex can keep the audio and transcript in chat history. Skyreach removes its temporary
attachment after the turn.

Hold the talk key to record and release it to send. If Skyreach keeps a recording as a
draft, for example after a very long one, add text and press **Send**, or
remove the recording by clicking its **×**.

Skyreach opens the microphone in the communications mode of Windows, as calling apps
do. If the device supports it, Windows removes noise and the sound of your default
speakers. This applies only while Skyreach records and changes no Windows settings.

To keep microphone audio on this PC, select **Local transcription with Sherpa-ONNX**.
Choose a speech model and click **Download** once. A check mark means the model
is installed. Skyreach sends the transcript to Codex. [Claude Code](#use-claude-code) takes no recordings, so there Skyreach always works this way.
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

New profiles default to **Codex Read Aloud** in **Settings → Reading aloud**.
The **speaker button** next to the message box mutes reading at once, so replies only show as text, and turns it on again with
the same voice from the next reply on. Muting is the same as choosing **No automatic reading** there.

Codex Read Aloud speaks through a Codex voice session, using your Codex sign-in and
no API key. Skyreach starts connecting when you send a message. OpenAI marks this Codex feature as experimental. It
was tested with Codex 0.167.1 and 0.179, and may count toward your plan's voice usage.
The voice is an AI model that is told to read the reply word for word, so it may
occasionally change a word. The session runs in a temporary read-only chat with your
MCP servers turned off, and Skyreach closes it if Codex tries to start a task.

Select **Codex Read Aloud** and choose a speaker by name and language, such as
**Wutong (Mandarin Chinese)**. The current speaker appears first, followed by
voices matching Skyreach's interface language. Changing the selection updates your account's
ChatGPT Voice and Read Aloud setting. **Test the voice** plays the speaker's
sample in the Skyreach interface language without sending a chat message.
Use **Refresh** to pick up a change made in another app.

Local voices skip the link label and URL. Links stay clickable in chat.
Codex Read Aloud handles replies with links and may speak the link labels.
If the voice session cannot play the reply, for example because the network blocks UDP,
Skyreach shows the error in the overlay and leaves the answer visible. It never switches
to a local reader automatically. Select **Windows native** to use a system voice.
Existing reader choices are preserved.

For replies that mix Mandarin and English, choose **sherpa-onnx · Kokoro INT8** and
click **Download** once (168 MiB). It runs offline on the CPU. Pick a voice by name,
sex and accent, then try the bilingual preview. Skyreach gives the 100 numbered Mandarin
voices display names and keeps Kokoro's names for Maple, Sol and Vale.
**audio.cpp** reads with larger voice models, and can clone a voice. Skyreach shows your graphics card and the version of audio.cpp for it. Press **Download**
there and next to the voice model; nothing is downloaded before that.

| Graphics card | Version | Download |
|---|---|---|
| NVIDIA GTX 16, RTX 20 to RTX 50, with driver 580 or newer | CUDA 13.3 | 825 MiB |
| NVIDIA GTX 10, or an RTX 20 to RTX 40 with a driver from 551.61 | CUDA 12.4 | 1.0 GiB |
| AMD, Intel and others with a Vulkan 1.2 driver | Vulkan | 57 MiB |
| None of these | CPU | 40 MiB |

| Voice model | Download | Good for |
|---|---|---|
| Qwen3-TTS 1.7B | 2.6 GiB | Seven voices of its own, no sample needed. Graphics card with 4 GB or more |
| Magpie TTS 357M Q8 | 1.5 GiB | Five voices of its own, no sample needed. Rarely misreads words, but each sentence starts a little later |
| VoxCPM2 | 2.8 GiB | Clones a voice, fast and clear. 6 GB or more |
| Higgs Audio v3 4B | 4.7 GiB | Clones a voice most closely. 8 GB or more. Its license allows no commercial use |
| MOSS-TTS-Nano | 317 MiB | Clones a voice, also without a graphics card. Misreads words more often |

The list in **Settings** shows for each model whether it clones the voice of reference audio, its size on the disk, its peak graphics memory and its speed as a multiple of real time. Memory and speed were measured with 41 sentences on an
RTX 4070 Ti, without what other programs used. MOSS-TTS-Nano shows neither, because only another file of it was measured.

Qwen3-TTS and Magpie do not clone. Choose one of their own voices under **Voice**; each of the two keeps its choice when you switch the model.

All five read Chinese and English, also mixed. The three that clone need a **voice sample**, which they share with GPT-SoVITS, or each sentence can sound like somebody else.
With several graphics cards, Skyreach takes the one with the most memory; choose another one under **Advanced**.
The program is stored in `%APPDATA%\Skyreach\audio.cpp` and the models in `%APPDATA%\Skyreach\models\tts`. **Delete** removes them.
A folder with audio.cpp that you set up yourself is no longer used, and Skyreach leaves it as it is.

**Exact subtitles.** No voice reports when it says which word, so the subtitles normally follow an estimate: pauses in the sound are matched with the punctuation, and the characters
between them share the time. With Chinese speech from Qwen3-TTS, that was about 0.15 seconds off on average, and over a second at worst. Press **Download** next to **Exact subtitles**
(Qwen3 Forced Aligner, 1.1 GiB) to measure the times in the sound instead. Its times come in steps of 0.08 seconds. It takes about 0.05 seconds for each sentence on an RTX 4070 Ti and 1.2 GB of graphics memory.
A sentence starts with the estimate and changes to the measured times once all of its sound is there. It is not offered for the CPU version.

**GPT-SoVITS** copies a voice and reads Chinese, English and Japanese. Skyreach uses a GPT-SoVITS that is already on your PC and does not install one: it has to be the package for Windows
that is unpacked and started with `go-webui.bat`, with a Python of its own in `runtime`. Choose **A copied voice with GPT-SoVITS** and then its **GPT-SoVITS folder**.
Skyreach starts the Python there itself while it reads, so the web page of GPT-SoVITS need not run, and changes nothing in that folder.
Choose a **voice sample** of 3 to 10 seconds and enter word for word what is said in it. GPT-SoVITS has no voice of its own and cannot read without both.
**GPT weights** (.ckpt) and **SoVITS weights** (.pth) are optional: the two files of a voice that you trained, of any version that your GPT-SoVITS supports. They are used once both are chosen, without a restart. **Use the default model** goes back.
**Runs on** is the NVIDIA card with the most memory, or the processor when its PyTorch cannot use that card. Each sentence starts to play once it is complete, so the processor takes a few seconds for each.
Subtitles follow an estimate with this voice. If you want to have GPT-SoVITS installed, you can ask the chat for it like for any other task.

A program that wants to change settings while Skyreach runs can write them to `config.pending.json` beside `config.json`, with the same keys. Skyreach applies them once at its next start and deletes the file.

**A voice server** reads with any service that has the speech API of OpenAI (`POST /v1/audio/speech`), or with a server of your own such as audio.cpp on another computer.

| Field | Meaning |
|---|---|
| Address | Such as `https://api.openai.com/v1`. The full address of the speech endpoint works too |
| API key | Optional. Encrypted for your Windows account and only usable for this address. It is sent over https or to this PC, never over http to another computer |
| Model, Voice | The names that the server uses, such as `gpt-4o-mini-tts` and `alloy` |
| Alignment model | Optional, only for an audio.cpp server that has one: measures the times for exact subtitles through `/v1/audio/alignments` |

The server gets the text of everything that is read aloud, one sentence at a time. Nothing is sent before there is something to read. Skyreach asks for raw PCM and plays it as it arrives.
A server that refuses that is asked for WAV; one that sends a sentence only when it is finished then speaks later. MP3 and server-sent events are not supported.
If the server does not tell the sample rate of its PCM, Skyreach asks once for the word "Hello." as WAV to find out. You can also ask the chat to set the address, model and voice, for example "read aloud with the server at http://192.168.0.104:8080 and the model higgs-audio-v3-tts-4b". The chat never sees or sets the API key. If a key is saved for another server, the chat asks before it changes the address, because that removes the key.

**Recording** and **Reading aloud** share one **Download from** preference for all models. The audio.cpp program always comes from GitHub.
Choose ModelScope, Hugging Face or hf-mirror in either place. The default is ModelScope
for Simplified Chinese and Hugging Face otherwise. If a source lacks a file or fails
verification, Skyreach tries the other sources and checks each file's SHA-256 before installation.

### Connect

Skyreach needs Codex Desktop or the Codex CLI, with version 0.179.0 or later of the CLI, and your sign-in. To install the CLI yourself:

```powershell
npm install -g @openai/codex@latest
codex login
```

Codex Desktop brings its own copy of the CLI. Skyreach compares that copy with the one you installed and runs the newer one, for its
own chat and for tasks. A preview such as 0.180.0-alpha.5 counts as older than 0.180.0 and newer than 0.179.0. Desktop itself can stay
closed. Both copies share the sign-in and the chats in `~/.codex`. Skyreach looks again whenever it starts Codex, so an update of either
one counts from then on. It says whether Codex is missing, too old or not signed in. If Skyreach is already running, choose **Settings → Chat → Reconnect**.

Skyreach's own chat can also run on [Claude Code](#use-claude-code) or [Antigravity](#use-antigravity). Codex is the default, and the text below describes it.

### One conversation

You talk to Skyreach in one conversation, and there is nothing to manage. It is there again after a restart, and Skyreach looks after what is behind it:

- **Change the agent or the model** with the button at the top left of the overlay. The conversation goes on. A thin line, such as “Continued with Claude Code”,
  shows where the other agent took over.
- **A long conversation is shortened by itself.** Agents answer more slowly and use more of your plan when a chat is long. In a pause after a reply, Skyreach
  has the agent sum it up, which takes some seconds. You still see every message, and you can go on talking meanwhile. This happens from 180,000 tokens, with
  every agent. **Settings → Chat → Shorten the conversation from** goes up to 220,000, which keeps more detail and uses more of your plan. It does not happen again
  before 30,000 more tokens were added.
- **When a chat cannot go on**, because it was deleted, is too long or contains a recording that the agent cannot read, Skyreach continues in a new one. It also
  does that after a long rest when the chat has 60,000 tokens or more, because the agent would have to read all of it again at the full price. How long depends on
  how long the provider remembers a chat: an hour for Claude Code, 40 minutes for Antigravity and three hours for Codex.
  Your message is only sent again by itself when the agent had not done anything for it.

A new chat gets a hidden note with the latest part of the conversation, at most six of your messages with their answers and 8,000 characters, and with the tasks in other
chats. It knows nothing older, although you still see it. When Skyreach restarts, it shows at most 40 of the messages from before the last change. In Codex Desktop, the
note is visible at the end of your message.

**More options → Start fresh** empties the conversation, and the agent starts without what was said. **More options → Earlier chats** opens another one. The list
shows the chats of the current agent in the project **Skyreach (Auto-managed)**. Open chats from other folders in the agent's own app.

When upgrading from ChatGPT Web, Skyreach keeps your prompt and learned preferences in its [`AGENTS.md`](#instructions-and-memory)
and starts with a blank Codex draft. Existing Web conversations remain in ChatGPT.
Skyreach leaves browser profiles untouched.

### Free mic

Just speak: there is no key to hold. Each time you pause for about two seconds, Skyreach sends what you said.
After more than 5 seconds of speech the pause may be longer, up to 3 seconds after 25 seconds. Messages take along
[what you pasted](#paste-pictures-files-and-text), but no picture of the screen; see [Automatic screenshots](#automatic-screenshots). Free mic is on by
default. Press **Right Ctrl**, or click the **microphone button** next to the message box, to turn it off or on.
The button shows the current mode: a microphone with sound waves on both sides with **Free mic**, or a plain microphone with **Hold Right Alt to talk** and the talk
key that you chose. A click only switches between the two. The button never records, also when you hold it. During a
recording with the talk key a click changes nothing. If a click cannot change the mode, Skyreach says why, and you can click again.
While an iPhone is your microphone but is not connected, the button says **iPhone not connected**. Its icon still shows the mode, a click
still switches it, and the label comes back with the iPhone or when you choose another microphone.
Skyreach remembers your choice. A reply that is read aloud pauses while you speak, with free mic or the talk key, and
then continues where it was. A new reply waits until you are done and the one before it has ended. What you say joins the
task Codex is working on, without stopping it. If the task cannot take it, because another app runs it, your message is
sent after the reply. Only
a typed message ends a task.

A message that joins a task also tells Codex which of its own words you had just heard, at most the last two sentences
and the one you interrupted. So "let him test it" can refer to what was read aloud last. Codex gets them separately from
your message, and only from the open chat. Skyreach does not write them to its logs.

If another app has Skyreach's chat open, Skyreach cannot add to a reply there. It then continues in a
copy of the chat with the same history, so that you can keep talking while Codex works. The original stays as it is, and
both are under **Earlier chats**. If the other app is still replying, your message waits for that reply first. What the
other app runs has that app's permissions.

Quitting Skyreach stops a task that it runs, so Skyreach asks first. Hide it to let the task finish.

After a restart, Skyreach looks for the reply that was still open. If another app is writing it or it waits in Codex's
queue, Skyreach follows it and reads it out. If it ended meanwhile, it is in the chat. If it was cut off, press **Continue**:
Codex first checks what is already done, then finishes the rest. Skyreach never sends such a message again by itself. For
this it saves the IDs of the chat and the message in `open-reply.json` in its settings folder, never the text. Messages
that still waited in Skyreach are lost when it closes.

**Work runs without approvals.** Codex in Skyreach's chat runs any command on your PC without asking you. Skyreach requests this
for its own chats and tasks only and does not change the settings of Codex, Claude Code or Antigravity. Rules of your
organization still apply: if they do not allow it, Skyreach does not start the work or tells you what is limited. The programs
always run with your normal rights, also when Skyreach runs as administrator. If Windows cannot start them that way, Skyreach does
not start them. A target program can [ask Windows for administrator rights](#windows-elevation-requests).

Free mic keeps listening during playback, even when the playback reference is unavailable. In addition to echo cancellation
and noise suppression, Skyreach compares microphone audio with available speaker audio to filter out matching echoes.
With an installed speech model, it also drops what it heard during playback if there are no words in it, or only words that
the PC has just played.
A sound that is no louder than the speakers usually are in your microphone does not show a recording or pause a reply. Speak at
about the level of the speakers or louder to interrupt a reply at once. Quieter words are only checked when you stop.
The comparison runs in memory on this PC and saves nothing. Select **I use headphones** in **Settings → Recording**
to skip this extra comparison.

Windows 11 24H2 and later have an effect called Voice Clarity, which reduces echo, noise and reverb of microphones that support it.
If it is off for your microphone, **Settings → Recording** and the setup say so, with a button to its settings in Windows.
Skyreach only reads this choice and cannot change it. Windows keeps it for each microphone and USB port. It does not replace the
comparison above.

Free mic ignores sound below **Minimum voice level** in **Settings → Recording**. The default of -50 dB only drops faint
sound. Raise it to ignore people farther away, or move it all the way down to turn it off. The bar below it shows how
loud you are while the page is open, also when free mic is off: speak normally and set the level a little below that.
Measuring the level neither turns on free mic nor records, saves or sends anything. Hold-to-talk is not affected.

Other people near the microphone can still be heard:
Skyreach does not recognize who is speaking. In managed chats, Codex can drop speech that was clearly not meant for it
or makes no sense. Skyreach then hides the message and deletes it from the Codex chat. If it was said during another task,
Codex cannot delete it alone, so it is only hidden in Skyreach.
Every message sent this way uses a Codex turn, and it is sent as audio or text as chosen above.

The first start downloads a small speech detector (Silero VAD, 0.6 MiB, from GitHub). It runs on this PC, and sound
that is not speech never leaves it. If a dictation model is installed, Skyreach also uses it to drop filler sounds
and its own words.

While you speak, with free mic or the talk key, the overlay shows a waveform of your voice and the length of this recording. It
starts from 00:00 for each one and does not count the time in which free mic only listens.

The button is blue in free mic mode and shows the waveform while it hears you. The sound waves of its icon pulse slowly while free mic
can hear you. They are faint and still while it cannot, and they do not move when animations are turned off in Windows. The small view only
says **Free mic**, or **Recording** while you speak. The tooltip of the button tells why free mic waits. Skyreach closes the microphone while the
overlay is hidden to the tray, and after ten minutes without speech, mouse, keyboard or controller input. It opens
again when you are back. The overlay does not hide by itself while free mic listens. The talk keys keep working.
With an iPhone as the microphone, free mic can be on while the iPhone has closed its microphone, which iOS does not open again in the
background. After a few seconds without sound a message and the tooltip of the button say so. Open Skyreach Client on the iPhone, and free
mic continues by itself. Skyreach does not use the microphone of this PC instead.
With the talk key, Skyreach shows a recording only once sound from the phone's open microphone arrives for this press. If the iPhone cannot
open its microphone in the background, a message says so at once. Open Skyreach Client on the iPhone, then hold the key again. The message also
comes when nothing arrives within five seconds, and nothing is sent.

If the microphone is disconnected while free mic is on, free mic waits for that same microphone and continues by itself
within seconds after it is back. The tooltip of the button and a message above the message box name the microphone. Skyreach does not switch to another one meanwhile.
Turn free mic off to stop waiting, or choose another microphone in **Settings → Recording**. A sentence that the disconnection cut off is not sent.
After three minutes of speech without such a pause, Skyreach stops and keeps the recording as a draft for you to check.

### Watching a window

While you are in a game or app, ask in a managed chat, by typing or by voice: “Keep an eye on this and warn me
when my health is low”, “Coach me while I play”, “Just chat along”. Skyreach then watches the window you are in and
offers short hints between messages, while you can go on chatting. Change it the same way with “Watch the timer instead”.
To watch another open window, name it: “Watch the support chat in the Edge window and tell me when they answer”. Skyreach
stays with that window while you work in others, also when it is behind them, and the overlay shows its title. Browsers stop
drawing a page that is completely covered, so keep a part of such a window visible. The overlay tells you when this happens.
To stop, say “Stop watching” or click **Turn off** beside the watching status in the overlay. Codex uses Skyreach's MCP
tools to start, refocus or stop.

Hints improve as you talk. When you say which hints help, how often you want them, or what
you are working on, Codex updates its notes, up to 1,200 characters. Later sessions use the notes, your
recent messages in the open chat and the hints you dismissed. To read, edit or clear the notes, open
**Watching notes** from the **More options** menu in the overlay header. **Learn from your messages** in Settings turns them off.

Hints appear in the overlay for about 20 seconds and are read aloud by the voice you chose for replies.

Watching starts off. Skyreach compares window images locally and sends a settled first view and
significant changes to Codex, never the whole screen or other windows. Each check uses your
Codex account. Checks are at least 15 seconds apart and slow down to one every 30 seconds while there is
nothing to say. After about three quiet minutes Codex looks for something useful or friendly to say, unless
you asked for quiet. They pause after two minutes without mouse, keyboard or controller input and resume when
you are back. Skyreach only reads how long ago the last input was, never which keys. A session ends after 120 checks or an hour, when you hide the overlay, or when the
window has been closed or minimized for five minutes. Protected and some accelerated windows cannot be
captured. Your own messages take priority. The watcher uses a separate temporary thread in the
managed project, with Codex memory disabled.

If hints seem wrong or missing, the log shows the outcome of every check. Starting Skyreach with `--dev`
also saves each check's screenshot, question, answer and reason in
`logs/proactive`, for the last 100 checks. They can show private content and stay on your computer.

### Spoken and on-screen replies

Managed Skyreach chats automatically offer Codex MCP tools for presenting a reply and for
[watching a window](#watching-a-window). So does [controlling Skyreach](#control-skyreach-from-the-chat).

| Tool | What you see or hear |
| --- | --- |
| `display_message` | The full Markdown answer, including code and tables. |
| `show_transcript` | The original spoken request in your message bubble for direct audio. |
| `speak` | Short phrases played in order by the selected voice. Compact subtitles follow the spoken version during playback. |
| `set_progress` | A temporary description of the work in progress. |
| `notify` | A dismissible message in the overlay during this turn. |
| `start_proactive`, `stop_proactive` | Watching starts, changes its focus or its window, or stops. |
| `proactive_status` | Nothing. Codex reads whether it is on, the watched window and recent hints. |
| `update_proactive_notes` | The updated notes in the **Watching notes** panel. |

Codex's first short message, such as "I'll check the release notes", appears right away until
the answer replaces it. The selected voice speaks that message and then the `speak` phrases as
they arrive. Local voices also speak the later messages from before the answer. A message that still waits for the voice
is skipped when something newer arrives. Without `speak` phrases, it reads Codex's final answer. Words appear in
the subtitles as you hear them. Local voices do not report words, so Skyreach estimates them
within each sentence. **No automatic reading** keeps it silent.
Reopening a chat restores the latest successful display from the saved tool
record when available. Voice, progress and alerts do not replay. Other Codex apps may show
the shorter final summary.

### Control Skyreach from the chat

Ask Skyreach's own chat to change Skyreach: “Hide by yourself when I don't need you”, “Use the Kokoro voice”, “Make F9 the talk key”,
“Open the chat about the raid”. This works with Codex, Claude Code and Antigravity, and there is nothing to turn on.

| The chat does this at once | The chat asks you first |
| --- | --- |
| Show or hide the overlay, open settings, reconnect | Restart or quit Skyreach |
| Change ordinary settings, and undo that | Change a global shortcut |
| Turn **PC control** or **work in other chats** off | Turn one of them on |
| Choose an installed speech model or voice, cancel a download | Download or delete a speech model |
| Add, change, forget or restore a [note about you](#instructions-and-memory) | |
| Start or open a chat, stop reading, free mic, watching | Change the Codex voice, which applies to your whole ChatGPT account |
| Check for updates, export logs | Install an update |

The question comes in the chat, and you answer there by typing or speaking. No window opens. The agent is told to ask, but Skyreach does not
check that you answered. The result of a task in another chat can neither change Skyreach nor count as your answer.

A change that would interrupt a reply applies when the reply ends. Turning a permission off works
at once. Turning it on works from your next message. The chat cannot read your Mirror酱 CDK, only whether one is set.

Ask what something in Skyreach itself is, such as “What does the button beside Send do?” or “Where do I change this in the settings?”. The agent can then take
one picture of the overlay or of the settings window as you have it open, and explains it. The picture shows only that window, without its open menus, and never
another app. Codes for pairing a phone, keys and account addresses are covered. The agent cannot click there. This works with **automatic screenshots** and
**PC control** off as well, and changes neither of them. It is told to look only when you ask about Skyreach.

For **audio.cpp**, ask the chat to set it up. It asks you before it downloads the version for your graphics card and a voice model, the same ones as in
**Settings → Reading aloud**. Skyreach always starts the audio.cpp server with your normal rights, also when Skyreach runs as administrator.

Skyreach hosts MCP on a random loopback port and configures its own connection per chat. It leaves the global configuration of the agents alone.
A conversation owned by another app may continue with ordinary chat only. Try a fresh Skyreach chat in that case.

### Automatic screenshots

The **camera button** (自动截图) next to the message box turns them on or off. Its tip says which. It is on by default, and Skyreach remembers when you turn it
off. Your messages carry no picture of the screen by themselves, only [what you paste](#paste-pictures-files-and-text). There is nothing to choose:
Codex decides itself whether it needs to see your screen.

While the switch is on and you speak, with free mic or the talk key, Skyreach keeps pictures for Codex: a set the moment you
begin, then one every second until you stop. A set has the window you are in at that moment and each screen. When the
overlay itself is in front, the window you were in before it counts. So Codex sees what you meant, even after you switched
windows. Codex finds them with `list_snapshots` and reads one with `get_snapshot`. It can also take a new picture of any open
window or screen with `capture_window`, which shows the present, not the moment you spoke. Both give it a compact copy, at most 1024 pixels
wide or high, because every picture makes the chat longer. For code or small text it asks for that part, or for the whole picture, at most 2560
pixels wide or high. A message that joins a running
task also tells Codex which pictures belong to it.

The pictures stay in memory only, for your latest six utterances, at most an hour and at most 200 MB. They are lossy, about 400
to 550 KB each on a 5K screen, and taking a set costs roughly a third of one processor core each second while you speak. Speech that free mic ignores
keeps none. Turning the switch off discards captures still in progress, forgets those kept, and Codex's picture tools then
refuse. Earlier versions offered a screenshot picker; if you had chosen **No screenshot** there, the switch starts off.

### Let Codex control this PC

The settings name the agent that you chose for Skyreach's own chat. This section and the next one apply to Claude Code and Antigravity as well.

**Settings → Chat → Let Codex control this PC** is on by default. If you previously turned it off, it stays off.
When enabled, Codex can see and operate every window from Skyreach's own chats without asking you each time.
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
it is using. Turning the setting off ends it at once. Turning it on applies from your next message.

- What Codex reads from your windows goes to Codex. Text in a window or web page can try to mislead it. Codex is told to
  ask before it buys, sends or deletes something you did not ask for, but Skyreach does not enforce this.
- In these chats Skyreach turns off ok-use and Codex's own computer use. Your Codex settings stay unchanged, and both keep
  working elsewhere. Antigravity has no way to do this for one chat, so your own servers such as ok-use stay available there.
- Games and some custom apps ignore background input. Codex then has to bring the window to the front for a moment.
  It stops if you switch to another window or something covers the place it wants to click.
- A browser or Electron app that is completely covered carries out actions but does not show the result until it can be
  seen again.
- Apps that run as administrator can only be controlled when Skyreach runs as administrator too.
- Skyreach's own windows are off limits. To explain them, the agent has [a picture of its own](#control-skyreach-from-the-chat). A chat that another app is running does not get these tools.

#### Windows elevation requests

If a program needs administrator rights, its own launcher can request them through Windows. This works the same way
from either Skyreach shortcut. Windows policy determines whether you see a User Account Control (UAC) prompt.
Check the program and publisher before deciding. Only approve software you trust with your PC.
An elevated server can also run code on behalf of a task. Close it yourself when you finish.

Skyreach does not answer UAC prompts or retry denied requests. Its command, PC control and MCP approvals are separate.

#### Controls for a single task

Project tasks and side chats start without Skyreach controls. Code changes, log reviews and ordinary tests need no access.
With PC control and work in other chats enabled, main chat can grant the minimum access your request needs when it sends
one task. Side chats also need the side chat switch. The usual dispatch and action confirmation rules still apply.

- For “Read the TestFlight status in this tab”, give the exact HTTPS URL of an already open tab. Skyreach needs Chrome's
  existing local debugging connection in its default user data folder. Chrome may ask you to allow the connection.
  Skyreach requires one exact match, reuses that connection and tab, and returns only the main document's layout text.
  It cannot navigate, click, open or close tabs. A missing connection, ambiguous match or changed URL ends access.
- For “Test the Save button in this app”, open the window first. Main chat identifies one window. A task can read it and
  take isolated screenshots. Interaction adds background left clicks after a screenshot. No whole screen, keyboard, focus
  switch, separate dialogs, elevated apps, browser windows or Skyreach windows. A second controller must wait. Apps that
  cannot render in isolation or accept background clicks may be unavailable.
- A running task can explain why it needs local access through main chat. Answer there within 90 seconds. The task cannot
  grant itself access. Turning a required switch off revokes access. A failed or timed-out operation ends the grant,
  as does the end of the task. A new task, retry or restart needs a fresh grant.

This works in private Codex, Claude Code and Antigravity CLI sessions that Skyreach starts. An externally owned chat
or DeepSeek Harness cannot receive a grant. The scope applies to Skyreach's tools. It does not sandbox command execution
or third-party tools independently configured in an agent. Antigravity cannot disable your own servers for a single chat.

### Use Skyreach from your phone

This describes the PC implementation and intended pairing flow. We have no recorded end-to-end test on a physical phone.

Phone access is off by default. The PC can share its conversation and tasks with the separate Skyreach phone client (`skyreach-client`).
It accepts text and speech, requests to stop a reply, agent selections and task actions from a paired client.

1. Turn on **Use Skyreach from a phone** in **Settings → Phone**. When Windows asks, allow Skyreach in the kind of network you use, or phones in your Wi-Fi cannot reach it. Many home networks are set to **Public** in Windows; set yours to **Private** in the Windows network settings if you trust it.
2. Click **Pair a phone**. In the app, tap this PC in the list of computers in the same network, or scan the code. Pairing stays open for five minutes and for one phone.
3. Compare the characters on both screens before you click **Allow**. Nothing is paired without it, also not in the same network.

A paired phone finds this PC again by itself. It tries the ways to agree on a connection in this order:

| Way | When it works | What it needs |
| --- | --- | --- |
| Same network | The phone is in the same Wi-Fi. This PC announces itself with mDNS (`_skyreach._tcp`) and listens on the first free TCP port from 47831 to 47840 | The firewall lets Skyreach through, and the router lets devices see each other |
| Bluetooth LE | The phone is within a few meters | Bluetooth is on at both ends. The connection itself still needs a network path between them |
| Signaling service | Anywhere else | A running service (skyreach-server), with its address in **Settings → Phone**. On another computer the address starts with `wss://`; a service on this PC can use `ws://127.0.0.1:5480/v1/signal` |

The next way is tried only when one is unreachable or does not answer. A refusal, a removed phone or a wrong signature ends the attempt.

- **The connection is direct.** Text goes over a WebRTC data channel and sound over an Opus media track, both encrypted between the phone and this PC. There is no
  relay. When no direct path exists, the app says so and does not connect.
- **Another network.** A paired client can negotiate another connection after a network change without pairing again.
  Away from this PC that needs the signaling service, and a network that lets both ends reach each other.
- **No way is trusted.** The network, Bluetooth and the signaling service only pass on the signed messages that set up a connection. Each phone and this PC have a key of their own, and the
  signature covers the certificate of the encrypted connection. The private key of this PC is encrypted for your Windows account.
- **Remove** a phone in the same place. It is disconnected at once and cannot come back without a new pairing.
- **Hold to talk at the PC with the phone's microphone.** The phone opens its microphone when you press the key, which takes up
  to a second and a half. The button shows **Starting…** until then. What you say before is not recorded. A current iPhone app
  then keeps the microphone open for a minute, or as long as the iPhone is on power, so the next press starts at once. In
  between it only sends silence, and nothing is recorded. If the microphone is closed, Skyreach has to be open on the screen of the phone.
- **An iPhone as a virtual microphone can also play the replies.** Choose **iPhone** under **Reading aloud** in the audio menu. Turning
  **Virtual microphone** on or off keeps this choice. A headset on the iPhone cannot be chosen meanwhile, because iOS moves the microphone
  along with it. If the iPhone is away or cannot play, the replies stay silent until you choose another device.
  You can still hold to talk on the iPhone. This PC records it through the virtual microphone. Depending on the version of the app, other apps
  hear silence for a moment afterwards, until the iPhone has opened the virtual microphone again.
- **What stays apart.** A phone uses the same conversation, but not your draft, microphone or speakers. Speech from the phone is transcribed or sent as you chose in
  **Settings → Recording**. Whether replies are read on the phone is set there, with the voice of this PC or a Windows voice, and this PC stays quiet for them.
- **Tasks on the phone.** The phone shows the same tabs, order and project queues as this PC. It can pause or resume the queue of one project,
  move waiting tasks within their project, and choose the agent, account, model and effort of a draft. This PC checks each change again and
  refuses it when the task has moved on. Nothing is sent to an agent until you send the draft or its countdown ends.
- **Sound devices on the phone.** The device menu of the phone chooses where you record and where replies are read, like the audio menu here. It asks before it ends a recording.
- A paired phone can have the agents work on this PC, with the same rights as you have in Skyreach. Pair only your own.
- Free mic and automatic screenshots are not available from the phone.

### Give work to your Codex, Claude Code and Antigravity chats

This is on by default. To turn it off, say so in the chat. If it is off, also from an earlier version, it stays off until you choose **Settings → Tasks → Turn on** or ask for it.
Ask in your own words, by
text or voice: “In the website project, fix the login page”, “Ask the bot project which tests fail” or “Create a project
for a recipe app and set it up”. You do not need the exact name. Say “Claude”, “Codex” or “Antigravity” (or a named account such as `claude@work` or `codex@work`) to choose the app. Otherwise the
chat that fits decides, and a new chat uses automatic quota selection or the app that the project used last. All configured Codex and Claude Code accounts take part in that, each with its own quota. An account whose remaining quota does not cover the estimated need of the task is left out.

1. **Find.** Codex compares your words with your projects, chat titles and recent activity. If that is not enough, it reads
   the project's README and saves a short summary with the project's main language, which it uses from then on until the
   README changes. It asks you when
   several projects fit. Projects without activity for three weeks count as inactive, and it checks with you before it
   sends work to one.
2. **Send.** It writes a complete task in the language of that chat and sends it without asking. A new chat gets the
   project's main language, whatever language you speak to Skyreach. The agent also
   decides whether the task starts now or waits behind the work in a busy chat, unless you say so yourself.
3. **Report.** You can keep chatting. When the task ends, Skyreach brings the result to the open chat, once you are not
   talking and no reply is in progress. A card in the conversation says whether the task finished, failed or was stopped, with its title, app and
   project, and why it failed. Click the card to open the whole result.
   When a task simply succeeded, Skyreach reads you its closing sentence itself, without asking the chat's model, which saves some of your plan. The chat learns of it with
   your next message. Failures, questions and results that need more than a sentence still go through the chat.

**What the chat learns by itself.** A task that failed, left something open, waits for a usage limit or cannot be merged reaches the chat at once, also while you are away, but never in the middle of a reply or while you speak. Changes that
come close together are one message, and none is reported twice, also after a restart. Tasks that started, resumed or simply finished use none of your plan: the chat learns of them with your next message. The same goes for a limit that Skyreach
solves itself, such as by choosing another account for a Claude Code task that has not begun. Such a message never allows new work.

**What the chat looks up.** When the chat checks its tasks, it gets those that run, wait or need a decision, and only the number of the others. It finds ended tasks, their results and what they left open when you ask about them or it needs them. An optional check that nobody has settled is archived 7 days after its task ended. It then no longer counts as open, but the chat can still find it, and it is never shown as verified. Your decisions, work for an agent, reviews and what waits for something outside stay open until they are settled.

**What you are reminded of.** The task list only shows what you have to decide or do. The chat looks through everything else that ended tasks left open: it works through what an agent or a review still has to do, and closes a point only with evidence. It tells you once what is worth a
reminder, such as a test on a real device that nobody else can do, after its answer to one of your messages. It does not repeat that, also after a restart. A point that it does not mention stays open. The task's details and its history have all of them, and you can ask for them at any time.

**When something goes wrong while you are away.** The chat can handle the problem without you, within what you already asked for:

- It can go on with the same work in its chat, or in a new one, also on another account of the same provider. It does so at most twice for a piece of work, and restarting Skyreach does not start the count again. After that it needs you. Your own “go on” is always possible.
- It can set a failed task aside, so that the tasks that do not need it go on. The ones that need it wait. When the task left unfinished changes in the project, or Skyreach cannot tell, the queue stays paused, because the next task could
  mix them into its commit. The task list then names the files. Only what
  the task itself changed before it ended counts, so later changes by you or another task never make it pause the queue again. Skyreach never removes or moves such changes. In a project without Git, a failed task always pauses the queue.
- What you stopped stays stopped, and a message whose arrival nobody confirmed is not sent again.
- Approvals, refused actions, publishing, deleting, spending money, another provider and anything new wait for you.

When you are back, the reply to your next message sums up what went wrong, what was done and what still needs you.

A long chat (more than 100,000 tokens) that has rested as long as described in [One conversation](#one-conversation) gets no more tasks, because its agent would have to read all of it again.
Skyreach starts a new chat with a note about the latest work and says so. A task interrupted by a usage limit resumes in its own chat unless you switch accounts or agents.
Claude Code and Codex repeat a request themselves when the API of the provider fails for a moment, and the task list shows that. If such a turn still ends with an error that the provider calls temporary, Skyreach goes on in the same chat
after 30 seconds, 2 minutes and 4 minutes, at most three times for a task. The task keeps its account and its place in the queue. Skyreach does not go on by itself when it is not certain how far a command or background work got, and then says so.

**The task list.** The full view shows the tabs that have tasks above the conversation. Scroll the cards below the tabs. While no conversation has begun, drafts also use its room.
Everything that waits for you is at the top of this list as soon as it comes: requests for a permission, then drafts, also during their countdown, then questions and other decisions. Your other tasks stay below. When you settle one entry, only that one changes.
A task that is done and has a result to read, such as a review, comes next, above running and queued tasks, until you open that result. The newest is first.
Opening it takes only this card off the list. The task and its result stay in the conversation. A task that only says that it is done gets no such card.

- **Running** shows the agent and account doing the work, the project and the elapsed time. The timer pauses when the task waits for you. When nothing new has come for a while, it says for how long.
- **Needs you** shows questions, approvals, drafts, missed schedules and work that needs attention. Each card says what is needed, such as the question or the next open point. Removing an ended entry leaves any queue pause in place.
- **Queue** shows the selected project's waiting tasks. The button at the right end of the row of projects pauses or resumes the queue of the selected project only. A paused project stays there without tasks, so that you can resume it.
- **Completed** shows the same results as the conversation. Use × to the left of the ring to dismiss one. The conversations remain available.

What a task left open closes by itself once it is settled, also when that happens in another chat: when a task that goes on with it is done, when a later task of the same project names it with the evidence that it checked,
or when a public GitHub run, pull request or release that the task waited for is there. The chat can also close it after a check, or when you say that it is done. If only a part is settled, or nobody checked it, it stays open.
The result, and what settled it, stay in the history.

An entry only offers what the app allows: cancel a task that has not begun, stop one that runs, which asks once more on the card, or try again after a message that was certainly not delivered. Click a task to replace the list and conversation with its details. They stay open when you leave the full view and come back. Use the mouse Back button, Left Arrow or Backspace to return, and the mouse Forward button or Right Arrow to open the last details again. Text editing and configured shortcuts take precedence. The small view only shows what asks you now.

A ring shows once the limits of its agent are known. Point at the ring on an entry to see how many tokens the task used, with its new input, input from the cache and output, and what they would cost at API prices. The card of a finished task in the conversation has the same ring. Every model call counts,
so most of a large number is usually the same context read from the cache again. Only this task counts, not what its chat did before. “≥” means that some of the work is missing from the count, such as a Codex or
Antigravity subagent or work that was cut off, and “–” that the agent did not tell, or that the task is from before Skyreach kept its count. While a task runs, the number is what it used so far.
No agent tells which part of your subscription a single task took, so Skyreach does not show or guess that.

**The estimated cost.** Beside the tokens is what they would cost through the API of the provider, in US dollars, such as “$0.42”. A subscription is not charged this way, so it only compares tasks. New input, input read from the
cache, input written to it and output each have the price of the model that ran the call, also with the higher price of a very long prompt and of a fast mode. A note says when a part has no known price. Less than a cent shows as “$0.01”. There is no
cost when the model has no price in Skyreach's list or nobody recorded it, such as for tasks from before this version. Skyreach never guesses one. The prices are in `src/Skyreach.Core/Chat/ModelPrices.cs`, with their
sources and the day they were checked, and are only updated with Skyreach. Extra fees, such as for a web search, are not included.

**The whole conversation.** Point at the ring in the overlay header to see the tokens and the estimated cost of the conversation with its tasks, how long it was active, and the tokens and the estimated cost per hour. Active time is when you speak, when a reply is under
way and when a task of this conversation runs. What overlaps counts once, breaks of up to three minutes count too, and longer ones do not. Chats that Skyreach only follows for you are not part of it. A rate needs at least a
minute. At a number of tokens or a time, “≥” and “≈” mean that something could not be counted, such as tasks from before Skyreach kept their count. All of this comes from the files that the agents keep on your computer and from Skyreach's own clock.
It uses no model and no tokens. Skyreach keeps the counts and times of tasks for 90 days in `chat-usage.json` in its settings folder, without any text.

The header and task rings also show API cache hit rates when available. The session or task average divides all cached input tokens by all input tokens across requests, including those before compaction. The latest request appears separately. An incomplete history hides the average.

**Usage and limits.** The ring left of the arrow of a task is about the account of its agent, not about the task. It fills with the part that is used of the account's most used limit.
The card of a finished task in the conversation has the same ring. It is blue below 75%, amber from 75% and red from 90% on, and dashed while the limits are unknown. Point at it for a bar for each limit of that
agent: one for each time window that the provider names, usually 5 hours and a week, with the percentage used and left and how long it takes until it resets. A small ring marks the limit that the ring shows.
The ring in the overlay header is about the agent that runs the chat. Point at it to see the limits of Codex, Claude Code and Antigravity below each other, also why one has none, such as “Not signed in”. Antigravity has
separate limits for groups of models. The rings only show, and a click on them does nothing.
The popup of the header's ring marks the agent of the main chat and has a button at each other one that lets it take over. It stays open while the mouse is in it. With the keyboard, go to the ring with Tab and press Enter; Esc closes it.
While a reply or your message is under way, the agent does not change and the popup says so.

Everything that uses these accounts counts, not only Skyreach. Skyreach asks the command line version of each agent, which takes a few seconds and uses no model. Skyreach checks at startup and every ten minutes.
Pointing at a ring requests a refresh, with at least one minute between successful readings for the same agent. Concurrent requests share a read and failed checks back off.
When Skyreach chooses an agent automatically for a project task, it can favor quota likely to go unused before a reset. Accounts that pay by API key have no such limits.
Each applicable window has to cover the task. Skyreach estimates how many similar tasks fit in the tightest window when it has comparable measurements for at least two accounts.
It uses recent usage readings around repeated tasks with the same workload estimate, a known model and effort on each account, and similar input, cached and output token counts.
Other activity on the account can affect the estimate. Without comparable readings it uses the remaining percentages and reset times. It never infers capacity from account names or prices.
An added requirement inherits its group's provider. A queued Claude task still checks Claude accounts when it starts, using the combined request.

**Global resets.** When OpenAI has officially announced a time at which it resets the Codex limits of everyone, each Codex limit that would reset later by itself shows that time in blue, such as “global reset in 23h 12m”. A limit that
resets earlier by itself keeps its own time. The announced time can be the latest one, and a global reset does not always include every account, so it is not certain for yours. A reset that you redeem yourself does not count, and neither does a forecast.
A recent announcement from the usage display can break a tie in projected waste at account resets. It cannot make an account eligible or shorten a wait for quota.
The announcements come from [codex-resets.com](https://codex-resets.com), a website of the community, and a link to it is below the limits. While it is there, the tip of a task's ring stays open for the mouse as well.
Skyreach asks the website when it reads the limits of Codex, keeps an answer for five minutes, and sends nothing about you or your account. When it does not answer, you see the usual times. Claude Code and Antigravity always show their own times:
claude-resets.com, which collects their announcements, does not tell when a coming reset happens. A task that waits for a limit goes by the time of the provider.

**Manual resets.** Codex accounts can earn resets that you use yourself. When an account has some, a line below its limits says how many, such as “2 manual resets available”. The **Use reset** button beside it appears only when a reset helps:
the 5-hour or the weekly limit is used up, or a reset expires within 24 hours, which the line then says too. The button first asks you to confirm, because this spends one reset of that account and cannot be undone. When one is about to expire,
Skyreach uses the one that expires first. Afterwards the popup says what happened, and Skyreach reads the limits again. When the connection fails and nobody knows whether the reset was used, Skyreach says so. **Try again** then repeats the same attempt and cannot
use a second reset. Skyreach never uses a reset by itself, and the chat cannot do it either.

Click an entry to read the task in full, in place of the conversation. While it runs, you see what the other chat has written so far, and new text
appears within about a second. When it completes, the same view changes to the whole result, from its first line. You can scroll, select and copy it.
The message that was sent is folded under the title. Click the title or the arrow beside it to show or hide it. A long message scrolls in its own box.
The arrow or **Esc** goes back to the list, and a new question goes back to the conversation. Skyreach shows the messages of the other chat, not its commands or thinking.
Once a finished task is no longer in the list, its card in the conversation still opens the result, also after a restart. A very long result is then cut; the
rest is in the chat itself.

**Interrupted work.** When a task failed or was stopped, for example because Skyreach was closed, say “go on with it”. The list then keeps one entry for the work, under
its first name and marked “continued”. Open it to read **Before the interruption**: what was asked, how far the chat got and why it ended. This also works after Skyreach was
restarted, for a week. The agent in Skyreach's chat says that a message continues a task. Skyreach checks that this task was interrupted and belongs to the same chat, and
never guesses, so another request to the same chat gets its own entry. For this, Skyreach saves the request and the progress of the last 20 interrupted tasks on this PC.

**What comes next.** Ask for a follow-up in advance, such as “review it when the fix is done”. Skyreach sends it once, when the first task
has ended. Checks that are still missing, something only you can try, or a result from outside do not hold it: the new task gets what the first one reported, with its evidence and its open points.
It checks only what matters for its own work and never counts the rest as done. If the first task failed, was stopped or may not have arrived, the follow-up waits, and its card says why, until somebody finishes that work or
you tell the chat to send it anyway. The list shows it and can cancel it. A result alone never starts new work. At most, the chat goes on with work that failed.

**Work you started yourself.** Ask “How is the website chat doing?” and Skyreach only reads the chat. Say “Check on it and tell
me when it finishes” and Skyreach follows what is running there now and brings you the result once. It sends nothing to that
chat. If the work has already ended, you get the result at once. What you ask in that chat afterwards is not followed. Tell
Skyreach to stop following, and the work goes on without it. Skyreach also goes on following after a restart. A result says
whether the work was completed, stopped or failed, for example because its app was closed.

**Project queues.** Skyreach runs one development task at a time in each project. Different projects and independent
read-only checks can run together. For Git projects the agent works in the local `master` checkout, or the repository default
when there is no `master`. Name an existing local branch to use it for one task. Skyreach can open a linked checkout of that
branch without switching the branch in your folder. If an existing chat points at the wrong branch, use a new project chat.
The agent is asked to check and locally commit each finished change separately unless your instructions say otherwise.

- **Read-only work starts at once.** In a Git project, a new task that only reads gets a separate copy of the last commit. It takes no place
  in the queue, needs no clean checkout and runs beside a task that edits and beside other read-only tasks. The card and the answer name the
  commit. Staged changes, unstaged changes and new files are not in the copy. Logs and other files that Git ignores can still be read where
  they are. Nothing is merged, and Skyreach removes the copy afterwards unless somebody changed files in it. If no copy can be made, the task
  fails instead of reading your folder. A question about work that is not committed yet waits for that commit. An older chat that works in the
  project's folder, a linked diagnosis or repair, and a review of another task's files read those files as they are.
- **Change the order.** Drag the handle on a pending card above or below another in the same project. Or say “Move the
  login fix before the settings page.” The agent considers urgency, impact and dependencies when placing new requests.
  Your order takes priority. Moving a task leaves running work alone and cannot put it before its prerequisite.
- **Related requests.** The agent can add a compatible request to a pending card to share context or tests. The card
  explains the addition. Open the request to see the individual acceptance criteria, tested revisions and reported checks.
- **Fits a waiting task?** Before the card of a new request appears, the agent compares it with the tasks of that project
  that wait in the queue and could take it in. If one fits, the card names it with a short reason. **Combine with #2** adds the
  request to that task, which keeps its place. **Send separately** sends it as a task of its own, and so does a countdown that
  ends. Nothing is combined without you. If nothing fits, the agent gives no answer, or one of the two tasks has changed
  since, it is an ordinary card.
- **Review with each new task.** Whenever you add a task, the agent looks at all tasks of that project that have not
  started, checks whether to combine or reorder them, and tells you its conclusion in a sentence. Running work and the
  positions you chose stay as they are. The same happens when a task ends and at least two others of the project have not
  started, with what that task changed. The queue does not wait for this. The agent can also add to a waiting request, but
  never drops anything from it, and tells you only when it changed something. Work in parallel still needs your word.
- **Combine waiting tasks.** Say “do the login fix together with number 7”. That card keeps its position and takes over the full request with its own acceptance criteria.
  A draft can join a queued task too, once your click or your word confirms it, and nothing starts because of it. Tasks for
  different agents, models, branches or prerequisites stay separate, and the agent tells you why. If one of them starts
  at that moment, both stay as they were.
- **Change a waiting task.** Until a task starts, you can change its request, checks, agent or model by voice or text.
  On the queued card, **Edit** opens the agents and accounts with what each one has left. Choosing one applies it and closes the picker.
  Click **Edit** again to dismiss it. Use chat to change the request or the model. The task keeps its position, its prerequisites and
  its files, also when it waits for another task or for a usage limit. A model chosen for one account does not carry over to
  another. A task for an existing chat starts a new session with the other agent and takes along a summary of the last
  Skyreach task there. Switching back before the start returns it to its chat. Scheduled runs, tasks with access to a window
  and tasks still running stay with their agent. A task that finishes what an earlier one left open can change
  its agent too. The new session gets the earlier request, its open points, evidence and limits, and only a verified result
  settles the earlier task. A countdown comes before a task is sent, also when its project is busy. After that it waits in the
  queue without one.
- **Switch at a usage limit.** When an account has no quota left before a task has reached it, Skyreach names the agents and accounts
  that have enough, once for each limit. Choose one on the card or say so, or choose **Keep waiting**. Without an answer the
  task waits and resumes by itself. Skyreach reads the quota again before using a suggested account. If the limit
  interrupted work already in progress, use **Edit** on the waiting card to choose another agent or account.
  A new session receives the request, progress and acceptance criteria in the same workspace. Access grants stay
  with the original account. Dismissing the picker or choosing the current account keeps the scheduled retry.
- **Read a waiting row.** It shows the position, the account, a model or thinking level that was chosen, and a branch only
  when it is not the usual one of the project. The details name the branch, or say that it is selected at the start.
- **Run in parallel.** Work in a project is serial by default. Each queued card says whether it could run beside the
  others, with a reason such as different or shared files. Skyreach looks at this again when work starts or ends. Click
  **Run in parallel**, or ask the agent, to start that task at once in a worktree of its own. There is no limit on how many
  run. A task for an existing chat or a named branch, and one that belongs to another waiting task, stays in the queue.
  When such a task is done, its commits are merged as described under **Merging completed tasks**. A failure there does not
  pause the queue.
- **Start with a clean checkout.** Before dispatch, Skyreach checks the folder that the task will use.
  Staged changes, unstaged changes and new files outside Git's ignore rules keep the task queued, even when the files
  are unrelated. Unfinished changes in the project's folder do not hold up read-only copies or a task that you run in
  parallel. They still hold up its merge. Skyreach waits for an active writer. If ownership is unclear, the main
  chat reports the blocker. Ask for a separate diagnosis or repair linked to the waiting task. The original request
  keeps its place across restarts. Skyreach checks Git again before releasing it.
- **Start from the latest main branch.** Before new development from the main branch, Skyreach fetches its upstream
  and fast-forwards a branch that is only behind. It keeps local commits and never pushes. If the histories diverge,
  resolve them separately. Skyreach checks that both commits are present and the checkout is clean before dispatch.
  A task in its own worktree also waits for a clean checkout when the main branch has to move first.
  A failed fetch or an ignored file that would be overwritten needs attention before you retry. Read-only and scheduled
  work, other branches and projects without a remote skip the upstream update.
- **Repair blocked work.** Ask for a fix of a failed task or a blocked merge, in the same chat or a new one. The agent links
  the two. While the fix waits, the blocked card stays in the list. Once the fix has started, its card replaces the blocked
  one, names what it takes over and shows everything that follows: the merge that is tried again, another failure, or
  something you have to do, also after a restart. What was open stays open until there is evidence for it. If the fix is
  cancelled before it starts, nothing changes. A task without a link never hides a blocked one.
- **Recover.** When a failure pauses a project and the agent could not solve it by itself, ask it to continue the failed task. Use **Retry** when the message
  never arrived. **Resume queue** lets independent work continue without resending or accepting the failed task. Work
  that depends on it waits until it is finished, or until you tell the agent to go on without it. Open points of work that ended hold nothing. If delivery is uncertain, check the original chat before telling
  Skyreach that it is idle and asking to resume. The order and groups survive a restart. Unsent drafts wait for confirmation.

**Changes of mind.** Say what you want changed while a task runs, such as “tell it to keep the old button”.
The agent in Skyreach's chat adds that to the running task where the app allows it.

- Tasks that Skyreach runs itself and tasks in a chat that is open in Claude Code take a message while they work.
- Another app that has a Codex chat open takes none during its own turn, and only you can stop that turn. Skyreach then sends nothing by itself. The
  agent is told so and chooses: it can queue the message in the same chat, where it has no effect until the current reply ends, or start independent
  work in another chat.
- Skyreach tells apart whether the running work has your message, whether it still waits, whether nobody confirmed it, or whether
  nothing was sent. It does not send an unconfirmed message again by itself.

**Side chats.** Skyreach's own chat writes one reply at a time. For a question that takes a while, such as research on the
internet, it can start a side chat in its own project and stay free for your next question. Several side chats run at the
same time, and each brings its answer to the open chat when it is done. You find them under your recent
chats. A side chat cannot see the open chat and ends when you quit Skyreach. It can get [limited controls for one task](#controls-for-a-single-task). Codex decides when to use one. You can
also ask for it: “Look that up on the side”. Side chats use Codex's fast Economy model. **Settings → Chat → Side chats** lets you choose another one.
If Codex does not offer the model, they use what Codex is set to.

Up to 20 tasks run at once, counting side chats, and Skyreach follows up to 20 more chats. Ask how they are going, or ask to
stop one. New projects go beside your other projects
unless you name another folder.

- **Command line versions.** Tasks run in the Codex CLI (0.179.0 or later), in Claude Code (`claude`) and in the Antigravity CLI
  (`agy`), each signed in by you. You need only those that you use, besides Codex. For Codex, the CLI inside Codex
  Desktop will do, if it is the newer one. Skyreach does not control the desktop apps and installs nothing. It suggests installing the Antigravity CLI only when you choose Antigravity and it is missing.
- **Provider permissions.** Skyreach requests full access for Codex tasks. Claude Code runs with `bypassPermissions` and Antigravity
  with `--dangerously-skip-permissions`. This applies to the process of that task only, and a continued Codex chat keeps the setting. The
  agents start with your normal rights. A target program can request elevation through Windows. What the settings of an app or your organization still refuse stays
  refused. The result names it, and Skyreach does not look for a way around it.
- **Commands that need your approval.** If your settings or organization make a Codex task ask before a command, the request appears in the conversation, and you have five minutes to decide with the buttons, by voice or with
  `/approve` and `/deny`. **Settings → Tasks → Approve safe task commands automatically** lets Skyreach approve harmless ones without you. It is off by default. You can also ask the chat to turn it on, and it then asks you first.
  - **What it approves:** reading, listing and searching files of the project, looking at the Git state, creating a folder, and `git add` and `git commit`. A check on your PC has to recognize every part of the command, and the main chat has to
    find it clearly low risk and part of what you asked for. Each approval is for one command, once.
  - Skyreach checks first and only shows a request when you need to decide. This includes cleanup with `Remove-Item` when Skyreach saw the same task create a fresh temporary build directory and can verify it again. A folder name alone never qualifies.
  - Administrator starts, access to windows or browser tabs, and every external MCP invocation still require your consent. Enter any MCP token only in the local connection window.
  - **What always stays with you:** everything else, such as pushing, publishing, sending, other deletions, overwriting, secrets, administrator rights, system settings, installing, payments, and commands that cannot be read completely. That includes builds,
    tests and scripts, because the command does not show what their code does. So does a commit in a repository with hooks, and any case where the assessment fails or takes longer than 15 seconds.
  - **What you refused** is not approved automatically later: nothing more in that task, and no similar command in the same project, also after a restart.
  - The request says why it was not approved automatically. The details of the task list the decisions, and the log has them without the command.
  - The main chat has to run on Codex for this. With another agent you are always asked. What an app or your organization refuses stays refused.
- **Chats that are open elsewhere.** If another app has a Codex chat open, the task waits in the chat's queue, and that app runs it with
  its own permissions. A chat that is open in Claude Code gets the message there, and Skyreach reads the answer. If that chat skips
  permission checks, Claude Code takes no such messages. Close it first.
- **Antigravity chats.** Skyreach continues chats of the Antigravity CLI. It can find and read chats of the Antigravity app, but not
  continue them. Start a new chat, or import the old one with `/resume` in `agy` first. Skyreach reads chats from Antigravity's own files, whose
  format can change with an update.
- **Models.** Under **Settings → Chat → Agents and their models** each agent has one model and one thinking level, for the main chat when it runs that and for its tasks. **Default**
  names neither, so everything stays as each app decides. Side chats have their own choice, which starts with **Economy**. **Flagship**, **Balanced** and **Economy** show the model they stand for now and
  follow new versions within ten minutes. A model you pick yourself stays. This does not change any app's own settings.
  Older versions had a second choice for tasks. After the update, a model or level that you picked goes before Default, and the one of the main chat before the one for tasks.

  | | Flagship | Balanced | Economy | Who keeps this up to date |
  |---|---|---|---|---|
  | Claude Code | Fable | Opus | Sonnet | Claude Code itself |
  | Codex | Astra | Sol | Luna | Codex lists new versions. Skyreach has to learn a product line with a new name. |
  | Antigravity | Neon | Carbon | Helium | The Antigravity CLI lists new versions. Skyreach has to learn a product line with a new name. |

  The lists come from the programs themselves. If a choice is not offered or the model lacks the level, Skyreach sends nothing and says why. Only side chats go on without it.
  This also happens with a model that you once picked for the Antigravity app and that its CLI does not have. A chat that is open in another
  app keeps the model set there, and the result says so. A chat that Skyreach ran with another model stays on it afterwards.
- Codex reads the titles and recent messages of your other chats for this, also those of Claude Code. A result from another chat can never send a
  further task by itself.
- **Confirming tasks.** **Settings → Tasks → Confirm tasks before sending** decides whether a task waits for you. With **Smart**, Skyreach goes by risk and clarity, and not by size:
  - A task that is risky, unclear or misses something essential waits until you send it.
  - A safe task that more details would clearly improve is sent after 120 seconds.
  - A clear and safe task is sent after 30 seconds, also a large one. You can make this longer there or by voice, up to 300 seconds.
  - Only a very clear and safe task whose agent, account or chat you named in that message starts at once. When Skyreach or the agent chose the target, it always counts down. Lookups in a side chat
    change nothing and start at once.

  The agent reports what it knows about the request, and Skyreach itself decides. If that is missing, the task waits for you. Changing a draft decides anew, and after a restart
  only you send what was still waiting. A rule about this in the shared AGENTS.md has no effect, so an update removes such rules there once and keeps the old file beside it as
  `agents-before-dispatch-rules.md`. The countdown starts when the reply has been read aloud. It pauses while you speak and until your message has been handled,
  so you can still change or cancel the task. **Send now** and **Cancel** always work.
- **Review a draft in Needs you.** The card shows the title, the countdown or that it waits for you, and the beginning of its notes. **More** shows all of them.
  Open the task for details. Ask in chat to change the request, acceptance criteria or model.
  Click the agent on the card to choose another agent or account. This stops the countdown
  for that draft and leaves it waiting for **Send**. **Cancel** removes the whole draft.
  The checked account is selected. You can choose another one for ordinary follow-ups too. Switching from an existing chat starts a new session
  in the same project with the draft and task requirements. Add any context it needs to the request. The previous chat
  history stays private. The new agent uses the model and thinking level from its settings. The card explains when the task
  must stay with its original target.
- **What each account has left.** Beside each account, the card shows how much of its quota is left: green for plenty, orange for little, red for very little. The best
  choice comes first, by the same rules by which Skyreach chooses an account itself. **Quota unknown** means that nobody could read it, and you can still choose that account.
  Accounts with nothing left are not offered. The card names them and says when they reset. If the account of the task itself is used up, it stays selected until you choose another.
- **Merging completed tasks.** If you request parallel edits or a separate preview, Skyreach can give a task its own worktree and branch. **Settings → Tasks → Automatically merge completed tasks** is one switch for
  all projects, and it is on unless you turn it off.
  - Independent worktrees can run focused tests while a task edits the main checkout. Ready merges wait for the writer to finish and take priority over the next writer.
    Read-only work can continue. Skyreach combines eligible commits with the latest local target, checking again if it moves. It waits for a clean project checkout before merging and never pushes or deletes branches.
  - **Needs you** shows conflicts, uncommitted changes and unclear results with the available actions. A repair task takes over the original notice.
    Explicitly held work stays on its branch until you ask to merge it.
  - There is no required build or test command before a merge. Previous custom commands are ignored. A successful merge says nothing about test results.
    When a worktree task requests integrated regression, Skyreach groups ready changes and checks the resulting revision in a separate worktree.
    It reuses results only for the same code, environment and test scope. Failed tests and missing evidence are shown separately.
    Automatic regression currently supports recognized .NET build and test scopes. Other projects still need their own checks.
  - When it is off, commits stay on their branches until you ask the chat to bring them into the project. Skyreach never takes in worktrees from before automatic merging.
- Quitting Skyreach ends the tasks it runs itself, and it warns you first. Tasks in a chat that is open in another app go on, and Skyreach
  reports them after the next start.

A task report alone cannot authorize stopping tasks, changing project summaries, sending new tasks, creating projects or integrating changes. Ask for these actions in a user message. It only lets the chat go on with the work it is about, set that aside, and arrange the waiting tasks of its project, as described above.

### Scheduled tasks

Skyreach can start tasks by itself while it is open. Ask in the chat, by text or voice: “Every workday at 9, have Claude Code review the open pull requests in ok-manager”, “Remind me to stretch every two hours”
or “Once a day when I start the PC, sum up yesterday's commits”. This needs [work in other chats](#give-work-to-your-codex-claude-code-and-antigravity-chats), which is on by default.

The chat saves the task at once. It chooses what you did not name so that it fits this task, tells you all of it, and asks whether to change anything:

| Value | What it means |
| --- | --- |
| When | Every day or on some days at a time, again and again (at least every 15 minutes), or once a day after Skyreach starts |
| Where | A new chat in a project with Codex, Claude Code or Antigravity, an existing chat, a side chat, or Skyreach's own chat, for example for reminders |
| How late it may still start by itself | A daily review is just as good 8 hours later, a reminder to join a call is not |
| What happens to a later run | It runs without asking, you are asked in the chat, or it is skipped |
| When a late run is always skipped | For example after two days |
| If Skyreach stays open overnight | For a task that runs after the start: when you first use the PC that day, right after midnight, or only after the next start |

**Missed runs.** Nothing runs while Skyreach is closed or the PC sleeps, and Skyreach does not wake the PC or use the Windows Task Scheduler. It looks for missed runs when it starts and when the PC wakes. Several missed runs of one task
are made up for once. When you are asked, answer in the chat, or click **Run** or **Skip** in the task list. A question without an answer ends when the next run is due. Turn on **Start with Windows** under **General**, so that Skyreach is there in time.
When you quit while schedules are active, Skyreach reminds you, until you tick **Don’t ask again**.

**Each run is a normal task.** It has an entry in the task list and a card in the conversation, with its details, the usage ring and Stop, and a clock and “Scheduled” mark it. Results from before a restart come together in one short summary.
A run in Skyreach's own chat waits until nobody is talking. A run does not start while the one before it still goes on. After three failures in a row, the schedule is paused, and the report says so. A run is saved before it is sent. If Skyreach
is closed at that moment, it says that the result is not certain and does not send it again.

**Settings → Tasks → Scheduled tasks** shows each task with its next and last run and the past runs. You can run it now, pause, edit or delete it there. To give it to another project, chat or agent, ask in the chat. The result of a task
can never create, change or start a schedule.

**The instructions are Markdown files.** What a task should do is in a file of its own in `%APPDATA%\Skyreach\schedules`, such as `daily-review.md`. **Open instructions (.md)** opens it in your editor. The first heading is the name, and everything below
it is sent as it is. Skyreach takes over what you save within seconds and reads the file again right before each run. The files are not in your projects, so they never appear in Git, and tasks without a project have one too. Times, state and past runs are
in `schedules.json` beside the folder. The file of a deleted task moves to `schedules\deleted`.

### Instructions and memory

Open **Settings → Memory** or click the daily card in main chat. Both open the same editor.
Change the software name, set a main chat persona, add or edit preferences, or switch a line off without deleting it.
Save to apply changes, discard to reload, or undo the newest saved edit. Reset name restores Skyreach.
The persona applies only to main chat replies. The app name does not change project agents or file paths.

You can also say or type “Rename this app to Luna”, “Set your role to a patient tutor”,
“Add preference: use metric units” or “Replace preference use metric units with use US units”.
These commands work with automatic learning off. Use the editor for ambiguous values or untranscribed recordings.
Use **Show the file** to edit your own instructions in the settings folder’s `AGENTS.md` file.

### What Skyreach learns

Once a day during a pause, local rules check new user input in the open conversation. No additional model call is made.
For example, “I prefer short replies” can produce a suggestion. Review and accept or dismiss each change separately.
Only recent work can update automatically, for example “I'm working on issue #42” and “I finished issue #42”.
Editing a line protects it. Turning learning off leaves enabled preferences in effect.
The settings folder stores preferences, history, suggestions and fingerprints for matching new input in the open chat.

### When you upgrade

Skyreach moves your prompt to **My instructions** and your learned preferences to the notes once. The old values are saved in
`prompt-before-agents-md.json` in the settings folder. If you never changed the prompt, the built-in guide takes its place.

If the game runs as administrator, Windows hides its key presses from normal apps; run Skyreach
as administrator too (Skyreach warns when this happens).

### The Skyreach project

**Codex** uses one local **Skyreach (Auto-managed)** project under `projects/codex` in
Skyreach’s settings directory. Existing projects keep their original folder and history.

Skyreach gives [your instructions](#instructions-and-memory) to each chat itself. The project’s own `AGENTS.md` only says where they are, for a chat
that you open there with another Codex app. Skyreach leaves an unrelated instructions file untouched.

Codex’s own local memory is off in Skyreach's chat, so that there is one place for what is known about you. This does not change your global
Codex settings. When another app handles a queued message, its own settings apply.

### Use Codex

Skyreach runs `codex app-server` of the newest Codex CLI on your PC and works with the local chats that all Codex apps share.
1. Sign in to Codex. If needed, choose **Settings → Chat → Reconnect**.
2. Type a prompt or hold a talk shortcut. Check **Settings → Recording** to choose how speech is sent.
   Typed prompts take no pictures.
3. The button at the top left of the overlay sets the model and thinking level of the agent that runs the main chat. **Settings → Chat → Agents and their models** changes the
   same choice, which Skyreach keeps. It also counts for tasks that you give to Codex, and does not change Codex's settings.
   It applies to your next message and task, in new and open chats. A reply that is running keeps its model, also for what you add to it.
   **Flagship**, **Balanced** and **Economy** follow the list that Codex gives for each message. A model you pick yourself stays.
   With **Default**, an open chat stays on its model, and Codex's settings decide for new ones. If you never chose a model here, a new chat
   goes on with the model of the chat before it. If Codex does not offer the choice, Skyreach sends nothing and says why. A chat that another app
   answers keeps the model set there, and Skyreach tells you. Checks of a watched window do not use this choice.

**Who answers.** Skyreach writes the reply itself and streams its text. If another app has the chat open, Skyreach adds the message
to the chat's Codex queue, and that app may answer it. Skyreach then shows progress notes and the final answer as they are saved.
A new typed message withdraws one that hasn't started, or stops a reply Skyreach is writing. It can't stop a reply that another app is
writing. In that case Skyreach stops following the old reply and adds the new message to the queue.

**Read aloud.** In managed chats, Codex can send a short first phrase through
`speak` while it prepares the rest of the answer. Skyreach starts local synthesis
as each call completes and queues later phrases on the same playback stream.
It skips repeated sentences from earlier calls and limits speech to 800 characters
per turn. Windows voices and Kokoro synthesize a sentence at a time. Supported
audio.cpp models and voice servers can stream audio within a sentence. Mute the voice with the
speaker button to discard queued speech and interrupt playback.

If Codex omits `speak`, Skyreach reads the displayed answer at the end of the turn,
skipping tables and code. If the tools are unavailable, Skyreach can start reading
completed paragraphs of the standard Codex reply as they arrive.

**Formatted replies.** Expand the overlay to see headings, emphasis, lists, tables,
links and code blocks. Subtitles and local speech use plain text.
Markdown images appear as links and open only when clicked.

The queue API is experimental in the Codex CLI, so a Codex update may change it.

### Use Claude Code

1. Install the command line version of Claude Code and sign in with `claude auth login`.
2. Choose **Claude Code** with the button at the top left of the overlay, or in the popup of the ring in the overlay header, or under **Settings → Chat**. The change needs no restart. While a message or a
   reply is under way, Skyreach keeps the agent and says so. You can switch back at any time.

[The conversation goes on](#one-conversation) with the other agent. Each one has its own earlier chats and model. Your [instructions and notes](#instructions-and-memory), the shortcuts and the
tasks in other chats stay. Claude Code’s own automatic memory is off in this chat, so that there is one place for what is known about you.

Claude Code gets the same Skyreach tools as Codex: short spoken phrases and progress, automatic screenshots, PC control, watching a window
and work in your other chats. A message sent by voice joins a running reply, and a reply that was cut off can be continued.

- **No approvals.** Skyreach starts `claude` with `bypassPermissions` for its own chat, so it edits files and runs commands without asking. It
  has your normal rights, never those of an administrator. Deny rules, hooks and policies in your own Claude Code settings and those of
  your organization still apply. Skyreach does not change these settings.
- **Voice input.** Claude Code takes no recordings. Skyreach turns your speech into text on this PC, which needs a downloaded speech model
  (**Settings → Recording**). Free mic stays off without one.
- **Reading aloud.** Codex Read Aloud only reads replies from Codex. If you chose it, a Windows voice reads instead. You can choose
  another local voice. Your choice for Codex comes back with Codex, unless you pick another voice.
- **Model.** The button in the overlay and **Settings → Chat** change the same choice, which also counts for tasks in Claude Code and is apart from the one for Codex. With
  **Default**, Claude Code's own settings decide.
- **Multiple accounts.** Each folder `%USERPROFILE%\.claude-<name>` (for example `.claude-work`) appears automatically as **Claude Code (`<name>`)** (`claude@<name>`) alongside your default **Claude Code** (`claude`). Sign in once for that folder in a terminal—for example `$env:CLAUDE_CONFIG_DIR="$HOME\.claude-work"; claude auth login` in PowerShell—so its sign-in, chats, model choice and usage limits stay completely separate from your default `.claude` folder. Skyreach starts each account's processes using only that account's configuration folder, without passing ambient Claude or Anthropic credentials across accounts. You can choose an account explicitly for the main chat, for a project task or for a scheduled task. Work that has begun keeps its account across follow-ups, usage-limit resumes and restarts unless you explicitly change it. New project tasks use all accounts, each by its own quota. A Claude task that waits in the queue gets its account when its turn comes: the one that was set if it has enough quota, and otherwise another Claude Code account that has. If the limit only shows right after the start, before any work was done, the task starts on another Claude Code account in the same place. If no account has enough, it waits for the first reset. The task list says that the account is still open, and later which one was used and why. Turn off **Prefer quota likely to go unused before reset** to keep the account that was set. The main chat never switches to an additional Claude Code account by itself, and Skyreach shows an error without falling back if the folder of a chosen account is missing or not signed in.
- **Chats that are open elsewhere.** If a chat is also open in a terminal, Skyreach continues in a copy with the same history. If it is
  still replying there, wait for it to finish.
- **Each message starts Claude Code anew**, which takes a second or two. Skyreach sets no time limit for a reply. A new message interrupts it.
- Speech that was not meant for Skyreach is hidden in Skyreach but stays in Claude Code's own history.
- Side chats and new projects for your other chats still need Codex.

### Use Antigravity

1. Install the Antigravity CLI (`agy`) and sign in with `agy login`. Skyreach was tested with version 1.6.3.
2. Choose **Antigravity** with the button at the top left of the overlay or under **Settings → Chat**. As with Claude Code, this needs no restart, waits for a
   reply that is under way, and leaves the chat and model of the other agents alone.

Antigravity gets the same Skyreach tools as Codex: short spoken phrases and progress, automatic screenshots, PC control, watching a window
and work in your other chats. A message joins a running reply, also as a recording, and a reply that was cut off can be continued.

- **Voice input.** Your recording goes to the model as audio, as with Codex, and the transcript that the model writes appears as your
  message. This needs one of the **Gemini** models. The Claude models in Antigravity cannot hear, so Skyreach does not send them a recording
  and tells you. You can transcribe on this PC instead (**Settings → Recording**). Antigravity does not return old recordings, so a
  message keeps only its transcript when you open a chat again.
- **Reading aloud.** Antigravity gives other programs no voice output. As with Claude Code, a Windows voice stands in for Codex Read
  Aloud, or you choose another local voice.
- **No approvals.** Skyreach starts `agy acp` with `--dangerously-skip-permissions` for its own chat, with your normal rights. Rules in your
  Antigravity settings still apply. If one of them asks for your approval, the action does not run and Skyreach tells you. Skyreach does not
  change these settings.
- **Model.** With **Default**, Antigravity's own settings decide.
- **Quota.** Every message, spoken phrase and look at a watched window counts towards the limits of your Antigravity plan. When one is
  used up, Skyreach shows what Antigravity says about it.
- **Speed.** Skyreach keeps one `agy` process ready, which takes about 200 MB of memory. It ends after 10 minutes without use, and starting
  it again takes about three seconds.
- **Chats that are open elsewhere.** Skyreach reads a chat again if another program went on with it, and waits while a program is still
  replying there. A terminal that has the chat open does not see what Skyreach adds, so close it there first.
- **Watching a window** uses a temporary Antigravity folder without your settings, which is deleted afterwards.
- Its chats are in a project folder of their own, with an `AGENTS.md` that only points to [your instructions](#instructions-and-memory). Side chats and new projects for your other
  chats still need Codex.
