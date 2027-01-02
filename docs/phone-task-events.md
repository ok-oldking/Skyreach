# Desktop phone protocol for 287b889d and 31924863

These additions use the existing paired v1 session. Send `hello.data.board=true`.
Keep handling missing fields on older desktops. Ignore unknown fields and pending
types. No new pairing, approval, answer or access controls are involved.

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
