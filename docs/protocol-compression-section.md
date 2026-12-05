Add to §2 (flags) and §3.2 (draw opcodes):

- `COMPRESSED` (flag bit 0) on a draw message means the payload is raw Deflate (RFC 1951) data. Only `STROKE_DELTAS`
  may carry it; the server accepts a compressed delta batch of 1–1024 bytes without inflating it.
- Relay: the envelope carries the same flags and the payload is `chain u8 | step u8 | seq u32 | compressed payload`; the
  prefix is never compressed.
- Journal: the entry is `opcode u8 | flags u8 | payload`, so a fetch dump or a reload catch-up carries the flag and clients inflate.
- Clients compress a batch only when the result is smaller (batches under 24 bytes are never compressed) and refuse to
  inflate to more than a valid batch (517 bytes).
