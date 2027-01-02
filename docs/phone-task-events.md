# Desktop phone task events

These additions use the existing paired v1 session. Send `hello.data.board=true`.
Keep handling missing fields on older desktops. Ignore unknown fields and pending
types. No new pairing, approval, answer or access controls are involved.

## Expanded task list and handoff for mobile re-verification 464fba88

For interoperability with client 13376e7 and desktop b59e188, keep protocol
version 1. Discover features independently in `welcome.data.capabilities`.
They require an authenticated phone and `hello.data.board=true`.

### Expanded list

With `taskTopOrder`, read `snapshot.data.topOrder` and
`board.changed.data.topOrder`. Each is a replacement array of task IDs,
first card first. For example, `["blocked","draft","ask","result","run","queue"]`
selects exactly those six cards. An empty array clears the list. Use
the expanded desktop list even while the PC is compact or showing details.
Local permission dialogs stay local. Task requests keep their existing
`pendingActions` identities.

* Index `snapshot.data.tasks` by ID. Replace an entry on `task.changed`.
  Drop its row and ID on `task.removed`. Apply frames in sequence. The host
  sends new rows before the list that references them. It can send
  `board.changed` just for a reorder, or remove an ID from `topOrder` while
  retaining the row for history. All top cards survive the 200-row history
  cutoff. Keep `board.changed.data.order` for the complete board and queues.
* On resume, retain the previous index and list and replay missed events.
  On a snapshot replace both. A change in board negotiation forces a snapshot.
  Request `sync.request` if the local baseline is lost. Without the capability
  or field, fall back to the older stage, tab, blocker and unread rules below.
  With the field, never re-sort or filter by those rules.
* Optional true flags on task rows describe `pausesProject` (ended work still
  holding the project), `approvalTimedOut` (a resumable approval timeout), and
  `lookup` (checking information). Missing means false on each replacement.
  A finished uncertain delivery still has stage `unverified`. A timeout can be
  `stopped`. Neither implies removal. These flags grant no actions. The temporary
  `main-search` lookup is a display-only main chat row with no task detail.
* Preserve `topReport` and the read acknowledgement below. An ordered ID alone
  never marks a result read. Blocker transitions may replace the task ID.

### Interrupted work at a usage limit

With `taskHandoff`, offer a choice only when the current task includes
`handoffChoices` in a snapshot or `task.changed.data.task`. Discard a previous
offer on replacement. A sample choice is
`{"id":"opaque","agentId":"claude","name":"Claude Code (work)","quota":"62%","level":"plenty"}`.
Keep desktop ranking. Display the account label and remaining quota.
Levels are `plenty`, `low`, `critical`, or `unknown` (empty quota). The current
account, exhausted accounts and ineligible targets are excluded. The opaque
choice ID binds this task, wait and destination. Never send account names,
credentials, chat IDs, raw provider keys, models or draft selection IDs.

Show that a new session will receive the request and progress in this
project and that access grants stay behind. Only after an explicit user
choice, send `task.handoff` with a new envelope ID and data
`{"taskId":"…","choiceId":"…"}`. There is no default, timer or generic
`actions` entry. Without capability or choices, leave the task waiting and
hide the control. Ordinary queued edits and never-started quota offers are
outside this operation.

The host rechecks permissions, the current hold, project, target and quota
through the desktop assignment path. `ack` means the scheduler accepted one
continuation. Wait for the authoritative updates, including a possible new
task ID. Retry a lost reply with the same request ID. Never send a second
choice automatically. `unavailable` means no negotiated board, `bad_message`
means missing or invalid fields, `not_found` means the task disappeared, and
`conflict` covers stale choices, denied access, changed eligibility and
failure to save. Refresh the board on conflict. A definite failure before
delivery can restore the original wait. Uncertain delivery must never be
retried automatically. Dependencies follow the existing desktop continuation.

### Free mic and recording

Use existing `snapshot.data.options.scenes.free` and
`options.changed.data.scenes.free` for the desktop state. `off` disables free
mic, `starting` is preparation, `waiting` means input is unavailable or
switching, `listening` is ready, `hearing` indicates speech and `transcribing`
is processing. Keep per-turn `voice.state` and the selected route separate.

`snapshot.data.voice` and `voice.changed.data` add optional boolean
`takingSpeech` for the desktop recording button (also hold-to-talk). While
true, `level` is the newest smoothed desktop wave sample in [0,1], rounded to
three decimals. Sample changes are observed on session updates (normally
120 ms ticks). Clear the meter on false or missing level. Zero can be a quiet
recording. The meter proves neither device capture nor packet arrival.
Older hosts lack the meter. Use the existing scenes and voice indicators
and omit the wave. Older clients can ignore both fields.

## Reports

* `snapshot.data.tasks[]` and `task.changed.data.task` include `topReport` (boolean).
  Show a true item below pending decisions and above running and queued work.
  The desktop applies its own unread, detail or proposal, completion and tab checks.
  Brief routine successes can have output without a top card. Never infer a pin
  from completion or the length of the text.
* Open from either the task or the chat's `message.report.id` using `task.get`
  with `{"taskId":"…"}`. The reply is `task.detail` with `taskId`, `request`, `text`
  and `isResult`. Fetching, receiving or preloading does not mark anything read.
* Only after successfully displaying a result (`isResult=true`), if
  `welcome.data.capabilities` contains `taskMarkRead`, send `task.action` with
  `{"taskId":"…","action":"markRead"}` and a fresh request ID. This capability
  is independent of the existing task button list. The desktop cannot observe
  the phone screen. The action acknowledges that the client rendered the result.
* A matching result fetch must still be in the same session's ten-minute
  response cache. Expect `ack` for a current completed result, including a repeat.
  `unavailable` means board support was not negotiated, `bad_message` means
  the ID is missing, `conflict` covers missing/expired result fetches, disabled
  tasks and non-results, and `not_found` covers a task gone from the board.
  Chat-only results remain readable. Never dismiss a task to clear a pin.
  Apply `task.changed`, `task.removed` or a fresh snapshot from either device.

## Pending requests

`pendingActions` on each task is a replacement array of objects such as
`{"type":"approval","id":"…" }`. An empty array clears the pending entries.
Track each opaque ID independently, including simultaneous requests on one task.
Command reviews use `approval`, device access requests use `access` and agent
questions use `question`. Each new request has its own identity even if two
commands have identical text. Local review codes stay on the PC.
Other types identify a draft (`draft`), merge (`merge`), quota reset offer
(`quota`) or remaining task stage needing attention (`attention`).
These IDs are for display and deduplication only. Continue using the old
`actions` and negotiated capabilities for controls.

## Messages

`snapshot.data.messages[]`, `history.page.data.messages[]` and
`message.added.data.message` carry `eventId` (opaque string). Use it to
deduplicate presentation and notifications. Keep `message.id` for
`history.get.beforeId` and streaming `messageId` updates. Rebuild that mapping
on snapshots. The envelope ID, stream sequence and client send ID are separate.
User messages carry `isVoice` (boolean). Speech also has `input="voice"`.
For older desktops fall back to `input` and the old message ID.
IDs follow the loaded desktop conversation through refresh, insertion, moves,
caption correction, archival and phone reconnect. A new desktop process or a
freshly loaded transcript can allocate new identities.

## Interoperability checks

For 464fba88, compare `PhoneTopOrderFollowsDesktopAcrossPausesReorderingAndReconnect`,
`PhoneHandoffNeedsAnExplicitCurrentChoiceAndStartsOneContinuation` and
`PhoneVoiceFramesReplaceTheMeterAndClearItWhenSpeechEnds` with the client.
Use simulated accounts and audio. Include a pre-board peer, empty list,
replayed request, disabled agent tools and quota exhausted after selection.

Desktop headless tests in `PhoneBoardTests` use a simulated paired peer with
real session framing, task dispatch and view models. They cover routine and
detailed completions, progress, acknowledgement and desktop reads, chat access,
identical sequential and concurrent approvals, question changes, duplicate text,
history moves, insertion, paging and reconnect. `PhoneOverlayTests` and
`MessageStampOverlayTests` cover streaming, voice corrections and archival.
`PhoneTests` covers the pre-board handshake and unavailable actions.

For the Client comparison, check that a failed or cancelled display sends no
acknowledgement, a successful display clears only its own top card on both
devices, and reconnect does not replay notifications. Exercise desktop reads
in the opposite direction as well. The optional Flutter loopback test
`TheAppForPhonesWorksWithThisDesk` requires `SKYREACH_CLIENT` and Flutter.

## Work that holds up other tasks

`snapshot.data.tasks[]` and `task.changed.data.task` can have an optional
`blocker` object. It is only there while work that ended without being settled,
or the task that settles it now, keeps queued tasks from starting. When the
field is missing, the task is an ordinary one again. Replace the whole object
with each update and never keep an earlier one.

```json
"blocker": {
  "state": "needsAttention",
  "reason": "Unverified · blocks 2 tasks",
  "count": 2,
  "canVerify": true,
  "tasks": [{"id": "…", "title": "…", "direct": true}]
}
```

* `state` is `needsAttention` or `recovering`. Show a yellow exclamation mark for
  the first and a recheck glyph for the second. Treat an unknown value like
  `needsAttention`.
* `reason` is one short line in the language of the desktop, with the number.
* `count` has each affected queued task once, also those that wait indirectly.
  `tasks` names at most 50 of them. `direct` is false for one that only waits for
  something behind the blocker. These tasks keep their own cards without a mark.
* Show these cards above all other tasks, also above drafts and questions, and
  also when `stage` is `completed`. The order of `tasks[]` is no pin. Without the
  field, the card goes back to its usual place.
* While somebody settles the work, the card can change its `id`: `task.removed`
  for the old one and `task.changed` for the task that took it over. There is one
  card for both.
* If `canVerify` is true and `welcome.data.capabilities` contains `taskVerify`,
  the details can offer to verify again. Send `task.action` with
  `{"taskId":"…","action":"verify"}` and a fresh request ID, only after the user
  pressed the button. `ack` means that the desktop accepted it, and the next
  updates show what came of it. `conflict` means that it no longer applies,
  `not_found` that the task is gone, and `unavailable` that the board was not
  negotiated. `verify` is never in `actions`, which older apps show as buttons.
* `needsUser`, `tab`, `pendingActions`, `reason` and `detail` have their usual
  meaning. `detail` also lists the affected tasks, so older apps show them too.
  While an ended card only waits for its check, `tab` is `none`.
* `tasks.clear` leaves blockers in the list. `dismiss` still removes one.

`APhoneSeesTheBlockerAndStartsTheCheckThroughTheSameTaskFlow` covers the fields,
the action and a phone that did not negotiate the board. `BlockingTaskTests`
covers what counts as a blocker.
