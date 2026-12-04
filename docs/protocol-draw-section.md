### 3.2 Draw opcodes (`0x10–0x1F`, owner: client canvas / session)

Payloads are big-endian and ride inside the §2 envelope. Coordinates are canvas pixels (u16).

| Op | Name | Dir | Payload |
|---|---|---|---|
| 0x10 | STROKE_START | C→S | `strokeId u16, color u8, thickness u8, x u16, y u16` (8 B) |
| 0x11 | STROKE_DELTAS | C→S | `strokeId u16, originX u16, originY u16, n u8, n × (dx i8, dy i8)` |
| 0x12 | STROKE_END | C→S | `strokeId u16` |
| 0x13 | DRAW_FETCH | C→S | `chain u8, step u8, afterSeq u32` |
| 0x14 | STROKE_UNDO | C→S | `strokeId u16` (2 B) |
| 0x1C | DRAW_DUMP | S→C | `chain u8, step u8, count u32`, then `count × (seq u32, length u16, journal entry)` |
| 0x1D | DRAW_ACK | S→C | `journalSeq u32` — sent to the drawer after STROKE_END / CANVAS_CLEAR |
| 0x1F | CANVAS_CLEAR | C→S | empty |

- Each STROKE_DELTAS batch is self-contained: `origin` is the last point of the previous batch, and
  every step is within [-128, 127]. Larger jumps are split into several steps by the encoder.
- The client batches on a 30 Hz tick (≤ 255 points per message).
- **Relay (S→C):** same opcode, payload = `chain u8, step u8, journalSeq u32` + client payload.
  The sender is excluded. `journalSeq` is scoped to the chain step (not the envelope `seq`) and is what `LastAckSeq` refers to.
- **Journal:** each entry stores `opcode u8, flags u8, payload`. `SYNC_SNAPSHOT.missedDeltas[].payloadBase64`
  decodes to this format, with `seq` given alongside.
- CANVAS_CLEAR empties the journal, then appends itself as the first entry.
- DRAW_FETCH returns entries after `afterSeq` for completed steps or the caller's own active step.
- When WebRTC is connected, the sender also sends a direct DataChannel copy whose payload uses the same
  `chain, step, journalSeq` prefix. WebSocket remains authoritative for journaling and relay; duplicate
  direct/relayed packets are ignored by journal sequence. If any peer channel is unavailable, the direct
  copy is skipped and normal WebSocket delivery continues.
- STROKE_UNDO:
- Removes the stroke with that `strokeId` from the sender's drawing. It is journaled as its own entry
  (`opcode | flags | payload`) and relayed like any other draw message: `chain u8 | step u8 | seq u32 | strokeId u16`.
- The sender gets a `DRAW_ACK` with the undo's journal seq (as after STROKE_END and CANVAS_CLEAR) and is not sent its own undo back.
- Clients replaying a journal (reload, reconnect, fetch, Reveal) skip the stroke's start / delta / end messages that come
  before the undo. A stroke id reused after an undo is a new stroke.
- Undoing every stroke leaves the journal with strokes plus undos; the drawing still counts as input. Use CANVAS_CLEAR to empty it.
