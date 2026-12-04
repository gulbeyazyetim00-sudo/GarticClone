Add to the draw opcode table (§3.2):

| Op | Name | Dir | Payload |
|---|---|---|---|
| 0x14 | STROKE_UNDO | C→S | `strokeId u16` (2 B) |

- Removes the stroke with that `strokeId` from the sender's drawing. It is journaled as its own entry
  (`opcode | flags | payload`) and relayed like any other draw message: `chain u8 | step u8 | seq u32 | strokeId u16`.
- The sender gets a `DRAW_ACK` with the undo's journal seq (as after STROKE_END and CANVAS_CLEAR) and is not sent its own undo back.
- Clients replaying a journal (reload, reconnect, fetch, Reveal) skip the stroke's start / delta / end messages that come
  before the undo. A stroke id reused after an undo is a new stroke.
- Undoing every stroke leaves the journal with strokes plus undos; the drawing still counts as input. Use CANVAS_CLEAR to empty it.
