# Free Mic implementation plan

Turn Free Mic on once and speak naturally. When you start speaking, Skyreach
takes a fresh screenshot of the selected source and lowers its own voice. Once
it is sure that you are talking, it stops reading. After a pause it sends the
utterance and picture to the same chat. The microphone stays ready while Codex
answers and while Skyreach reads aloud.

For example, ask “Which way should I go?” and start turning the camera. If you
say “What about this door?” halfway through the answer, playback should stop
while you speak. The second message should include the door you were looking at
when you started the second question. The partial first answer stays visible.

## Status, 21 December 2026

Built, with these differences from the plan below:

- **No WebRTC and no loopback capture.** Windows communications mode alone let
  no playback through in the tests. If its echo cancellation is missing, Free
  Mic waits while the default output plays and for 500 ms afterwards.
- So there is no similarity check against the PC's output. The transcript check
  against Skyreach's own words remains.
- After 180 seconds of speech Free Mic turns off and keeps the recording as a draft.
- The buffer before speech is 500 ms, because the detector reacts late.
- A message ends after 1.5 s of silence instead of 800 ms, so a pause to think does
  not cut it.
- An accepted utterance joins the running task with `turn/steer` instead of
  interrupting it. If that is not possible, it is sent after the reply.
- Free Mic is on by default and its state is saved, instead of off at every launch.
- It does not turn off after 10 minutes. The microphone closes after 10 minutes
  without speech or input, and while the overlay is hidden or minimized, and
  opens again when the user is back.

Through the finished pipeline on the same PC, 19.5 s of Skyreach playback caused no
event. Real speech near the microphone was found and transcribed during playback.
Synthetic speech from distant second speakers was often removed by Windows while
playback ran. Still open: the 30-minute run, a real video, higher volume, and a
complete conversation in the app.

## Requirements

- Skyreach never answers or interrupts itself.
- A video, game or voice chat playing through the speakers never sends a
  message or stops a reply.
- A rejected sound never cancels a reply that is still being written.
- Filtering runs locally. Only accepted utterances go to Codex. The copy of the
  PC's audio output stays in memory and is never saved, logged or sent.

## How a sound becomes a message

| Stage | Evidence | Action |
|---|---|---|
| Possible speech | The voice detector reports about 200 ms of speech after echo cancellation. | Assign an utterance ID. Snapshot the chat, input mode and selected source. Start the screenshot and lower Skyreach's volume. Suspend window checks. |
| Confirmed speech | Speech continues for about 400 ms and does not follow the PC's output. | Stop playback with `StopPlayback`. Keep the reply being written. |
| Accepted utterance | Speech ended and the whole recording passes the filters below. | Interrupt pending generation once with `InterruptReply`, then send. |
| Rejected | Any check fails. | Delete the audio and image. Restore the volume if playback was not stopped. Resume window checks. Show a short reason, such as “Ignored: speaker audio”. |

Decide on shorter speech, such as “stop”, when it ends. The talk keys and the
Stop button always work.

### Filters

| Problem | Filter |
|---|---|
| Clicks, coughs and noise | Silero voice detector and a minimum speech length. |
| Skyreach, videos, games and teammates on the speakers | Echo cancellation with the PC's output as reference, then a similarity check between the remaining sound and that output. |
| Skyreach's words that remain after cancellation | Compare the local transcript with what Skyreach just said. Do not reject short overlaps such as “yes”. |
| Empty results and filler | Check the local transcript. |
| Other people, a TV or phone, or speech meant for someone else | No local filter. A Codex tool, `ignore_utterance`, that ends the turn without a spoken or displayed answer. |

The two transcript checks need an installed local speech model. Recommend one,
but do not require it. Direct audio still works without it.

`ignore_utterance` is a last resort. The utterance has already used a Codex
turn and interrupted any earlier reply. It is available only in managed chats,
which have the Skyreach tools. Codex should answer when it is unsure.

## Test results, 21 December 2026

Measured with throwaway code on one PC: Razer Seiren V3 Mini microphone, monitor
speakers at 41% volume, synthetic voices. A second set of speakers played the
“user”. A real voice, a real video and a long run are still to be tested.

| Test | Normal mode | Communications mode | Raw mode + WebRTC |
|---|---|---|---|
| Windows effects | Noise suppression, no echo cancellation | Echo cancellation, noise suppression, automatic gain | None |
| Video only, two volumes | Transcribed almost all of it | No speech detected | No speech detected |
| “User” over the video through the air: utterances found, of 7 | Merged with the video | 7, with some wrong words | 4, mostly wrong |
| “User” mixed into the recorded echo at −30 and −40 dB, after 6 s of video | Not tested | Cannot be tested this way | 7, 0 to 11% wrong characters |

- Each app stream chooses its own mode. Windows sound settings stay unchanged.
- WebRTC needs a moment to adapt. Speech that started together with the video
  lost its first words. It used about 1% of one CPU core.
- Speaker recognition was tested and dropped to keep the feature simple. It was
  weak on short commands, and the match fell sharply over a playing video.
- Windows only cancelled the default output. Sound sent to a second output came
  through as speech.

## Implementation order

### 1. Stream the microphone and the PC's output

- Add a streaming interface alongside [IMicrophone](../src/Skyreach.Core/Platform/IMicrophone.cs).
  Share WASAPI decoding with [WindowsMicrophone](../src/Skyreach.Platform.Windows/WindowsMicrophone.cs).
  The current recorder accumulates samples until stop. Use a bounded frame queue
  and a continuous resampler for Free Mic. Run detection off the capture thread.
- Capture the output device with WASAPI loopback and align it in time with the
  microphone. This covers Skyreach, the external Codex Desktop reader, videos,
  games and voice chat. Follow changes of the default output device.
- Report a lost microphone or output device.

### 2. Prove echo cancellation on speakers

Do this before wiring automatic sends. The result decides how Free Mic behaves
on speakers.

- Capture the microphone in Windows communications mode, which did best through
  the air. Read its active effects through `IAudioEffectsManager`. If echo
  cancellation is missing or off, use raw mode with WebRTC. That adds a native
  library, so check its license, size and packaging.
- Play a talking video and a long Skyreach reply at normal and high volume. Test
  each with the user silent and with the user talking over it.
- Measure false detections, remaining echo, and how much of the user's speech
  is still transcribed correctly.
- Detect whether cancellation works on the current devices. If it does not,
  use the fallback: while the PC plays audio, and for about 500 ms afterwards,
  pause Free Mic and show **Paused: speaker audio**. Hold-to-talk still works.
  A game with constant sound would keep it paused, so recommend headphones.
- Offer an **I use headphones** setting that skips the fallback.

Known limits: loopback may miss protected or exclusive-mode audio, and very
loud speakers can drown out the user.

### 3. Detect speech

- Feed the cleaned 16 kHz mono audio to Sherpa-ONNX's local voice activity
  detector. Try Silero VAD first.
- Start with 300 ms of buffered audio before speech, 200 ms of speech for
  possible onset and 800 ms of silence to end a turn. Tune against short
  questions, natural pauses, clicks and game audio.
- Start with a 60-second buffer per turn. If it fills, preserve the recording
  for review and pause instead of automatically sending a truncated question.
- Verify the detector's license, pin its file and checksum, and use the existing
  [speech model download flow](../src/Skyreach.Core/Voice/SpeechModels.cs).

### 4. Connect each utterance to one chat turn

Add a Free Mic controller in Core and a dedicated partial for
[OverlayViewModel](../src/Skyreach.App/ViewModels/OverlayViewModel.cs). Keep the
listening state separate from manual dictation so an idle mic leaves the
composer, navigation and window watching usable.

| Event | Action |
|---|---|
| Speech stages | Follow the stages above. Capture the screenshot asynchronously while recording continues. |
| End of speech | Reuse the conversion code in [LocalDictation](../src/Skyreach.Core/Voice/LocalSpeech.cs) for Ogg Opus or local transcription. Skip the manual key-release delay. |
| Utterance accepted and screenshot ready | Validate the session and utterance ID. Send once through `StartReply` if no turn is running. Otherwise use the existing `FollowUp` and `FinishInterruption` path. Handle cancellation completing before or after conversion. |
| More speech during processing | Keep detecting speech. Process completed utterances in order with a bounded queue. Never overwrite a pending follow-up: `SendAsync` currently drops a message when one is waiting. If the queue fills, pause with a visible error. |
| Toggle off, chat change, device loss or shutdown | Cancel capture and conversion, release the mic and loopback, and discard unsent Free Mic work. Reject late callbacks. Switching off alone leaves an already sent reply running. |

Take exactly one fresh image per utterance with a selected source. Respect
**No screenshot**. If the selected window closes or the monitor disappears,
pause and report the failure. Do not let the source picker or the display
fallback in [WindowsScreenCapture](../src/Skyreach.Platform.Windows/WindowsScreenCapture.cs)
silently choose another display. Keep manual attachments, typed drafts and
audio drafts separate from automatic sends.

Add volume control to [IAudioOutput](../src/Skyreach.Core/Platform/IAudioOutput.cs)
streams for lowering the voice. Skyreach does not own the stream of the Codex
Desktop reader, so leave its volume unchanged until speech is confirmed.

### 5. Add controls and explain what gets sent

- Add a separate overlay toggle and a global shortcut in Settings, Right Ctrl
  by default (Scroll Lock before December 2026). Handle a single press in
  `WindowsHotkeyService`.
- Start off on every launch. Switch off after 10 minutes without accepted
  speech, and say so.
- Show the active mic, source and listening, recording or paused state even
  when the overlay collapses. Show why an utterance was ignored.
- Manual dictation takes priority. Release Free Mic capture before starting
  push-to-talk or click-to-draft. Resume after the manual turn or draft ends.
- Add English and Chinese labels and update the [voice input guide](../README.md#voice-input)
  and changelog. Explain that each accepted utterance uses a Codex turn and
  sends a screenshot, that nearby speech can still get through, how to stop
  immediately, and which mode sends audio versus text.

## Verification before release

1. **Core tests:** Replay deterministic frames through fake detectors. Check
   each stage and rejection, pause boundaries, first and last words, long
   silence, memory bounds, cancellation and both input modes. Repeat with the
   real models offline.
2. **Overlay tests:** Extend the [synthetic fixtures](../tests/Skyreach.App.Tests/CompanionOverlayTests.cs)
   with numbered images and delayed chat events. Verify two questions produce
   exactly two matching messages. Verify a rejected sound leaves the reply
   running and restores the volume. Cover interruption during generation,
   playback alone and both together, plus rapid speech, toggling off during
   capture, lost sources, draft preservation and watching alerts.
3. **Windows checks:** Use a synthetic game window, a talking video and scripted
   speech. Test each reader with headphones and speakers.
   - Start with targets of lowering the volume within 350 ms and stopping
     playback within about 1 second of the user starting to speak. Tune them
     from the results.
   - Require zero messages and zero interruptions during 30 minutes of Skyreach
     playback, talking video and game noise with the user silent.
   - Verify that speaking over a reply or a video sends the complete question
     and correct image.
   - Repeat the talk-over test with a real voice and a real video.
   - Verify that the fallback pauses and resumes when cancellation fails.

## Later

Add a wake word if unintended messages remain a problem. Sherpa-ONNX includes
a keyword spotter.
