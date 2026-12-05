// Drawing payloads (opcodes 0x10-0x1F). All integers big-endian.
//
//  C->S  STROKE_START  0x10: strokeId u16 | color u8 | thickness u8 | x u16 | y u16        (8 B)
//  C->S  STROKE_DELTAS 0x11: strokeId u16 | originX u16 | originY u16 | n u8 | n*(dx i8, dy i8)
//  C->S  STROKE_END    0x12: strokeId u16                                                  (2 B)
//  C->S  DRAW_FETCH    0x13: chain u8 | step u8 | afterSeq u32
//  C->S  STROKE_UNDO   0x14: strokeId u16                                                  (2 B)
//  C->S  CANVAS_CLEAR  0x1F: (empty)
//  S->C  relay of 0x10/0x11/0x12/0x1F: chain u8 | step u8 | seq u32 | <client payload>
//  S->C  DRAW_DUMP     0x1C: chain u8 | step u8 | count u32 | count * (seq u32 | len u16 | entry)
//  S->C  DRAW_ACK      0x1D: seq u32  (to the drawer, after STROKE_END / CANVAS_CLEAR)
//  entry (journal) = opcode u8 | flags u8 | <client payload>

import { COMPRESSED, inflatePayload } from './compression.js';

export const DrawOp = Object.freeze({
  STROKE_START: 0x10,
  STROKE_DELTAS: 0x11,
  STROKE_END: 0x12,
  DRAW_FETCH: 0x13,
  STROKE_UNDO: 0x14,
  DRAW_DUMP: 0x1c,
  DRAW_ACK: 0x1d,
  CANVAS_CLEAR: 0x1f,
});

export const isDrawOp = (op) => op >= 0x10 && op <= 0x1f;
export const MAX_POINTS_PER_BATCH = 255;
export const CANVAS_W = 800;
export const CANVAS_H = 600;
// The wire carries the color as one byte (an index into PALETTE), so there are exactly 256 colors.
// Entries 0-7 are the quick swatches (unchanged); then a 6x6x6 color cube; then 32 greys.
const BASE_COLORS = ['#111111', '#ffffff', '#e53935', '#fb8c00', '#fdd835', '#43a047', '#1e88e5', '#8e24aa'];
const hex2 = (n) => n.toString(16).padStart(2, '0');
function buildPalette() {
  const out = [...BASE_COLORS];
  const levels = [0, 51, 102, 153, 204, 255];
  for (const r of levels) for (const g of levels) for (const b of levels) out.push(`#${hex2(r)}${hex2(g)}${hex2(b)}`);
  for (let i = 0; i < 32; i++) { const v = Math.round((255 * (i + 1)) / 33); out.push(`#${hex2(v)}${hex2(v)}${hex2(v)}`); }
  return out;
}
export const PALETTE = buildPalette();
const PALETTE_RGB = PALETTE.map((h) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16)));

/** Index of the palette color closest to a #rrggbb color (what a color picker value is snapped to). */
export function nearestPaletteIndex(hex) {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex ?? '');
  if (!m) return 0;
  const [r, g, b] = [0, 2, 4].map((i) => parseInt(m[1].slice(i, i + 2), 16));
  let best = 0;
  let bestD = Infinity;
  PALETTE_RGB.forEach(([pr, pg, pb], i) => {
    const d = (pr - r) ** 2 + (pg - g) ** 2 + (pb - b) ** 2;
    if (d < bestD) { bestD = d; best = i; }
  });
  return best;
}

export function encodeStrokeStart({ strokeId, color, thickness, x, y }) {
  const b = new Uint8Array(8);
  const v = new DataView(b.buffer);
  v.setUint16(0, strokeId);
  v.setUint8(2, color);
  v.setUint8(3, thickness);
  v.setUint16(4, x);
  v.setUint16(6, y);
  return b;
}

export function encodeStrokeDeltas({ strokeId, originX, originY, steps }) {
  if (steps.length > MAX_POINTS_PER_BATCH) throw new RangeError('too many points in one batch');
  const b = new Uint8Array(7 + 2 * steps.length);
  const v = new DataView(b.buffer);
  v.setUint16(0, strokeId);
  v.setUint16(2, originX);
  v.setUint16(4, originY);
  v.setUint8(6, steps.length);
  steps.forEach(([dx, dy], i) => {
    v.setInt8(7 + 2 * i, dx);
    v.setInt8(8 + 2 * i, dy);
  });
  return b;
}

export function encodeStrokeEnd(strokeId) {
  const b = new Uint8Array(2);
  new DataView(b.buffer).setUint16(0, strokeId);
  return b;
}

export function encodeStrokeUndo(strokeId) {
  const b = new Uint8Array(2);
  new DataView(b.buffer).setUint16(0, strokeId);
  return b;
}

export function encodeDrawFetch(chain, step, afterSeq) {
  const b = new Uint8Array(6);
  const v = new DataView(b.buffer);
  v.setUint8(0, chain);
  v.setUint8(1, step);
  v.setUint32(2, afterSeq >>> 0);
  return b;
}

/** Decode a client-format draw payload (no prefix). */
export function decodeDrawPayload(opcode, p) {
  const v = new DataView(p.buffer, p.byteOffset, p.byteLength);
  switch (opcode) {
    case DrawOp.STROKE_START:
      if (p.byteLength !== 8) throw new RangeError('bad STROKE_START length');
      return { type: 'start', strokeId: v.getUint16(0), color: v.getUint8(2), thickness: v.getUint8(3), x: v.getUint16(4), y: v.getUint16(6) };
    case DrawOp.STROKE_DELTAS: {
      if (p.byteLength < 7) throw new RangeError('bad STROKE_DELTAS length');
      const n = v.getUint8(6);
      if (p.byteLength !== 7 + 2 * n) throw new RangeError('STROKE_DELTAS count mismatch');
      const steps = [];
      for (let i = 0; i < n; i++) steps.push([v.getInt8(7 + 2 * i), v.getInt8(8 + 2 * i)]);
      return { type: 'deltas', strokeId: v.getUint16(0), originX: v.getUint16(2), originY: v.getUint16(4), steps };
    }
    case DrawOp.STROKE_END:
      if (p.byteLength !== 2) throw new RangeError('bad STROKE_END length');
      return { type: 'end', strokeId: v.getUint16(0) };
    case DrawOp.STROKE_UNDO:
      if (p.byteLength !== 2) throw new RangeError('bad STROKE_UNDO length');
      return { type: 'undo', strokeId: v.getUint16(0) };
    case DrawOp.CANVAS_CLEAR:
      return { type: 'clear' };
    default:
      throw new RangeError(`not a draw opcode: 0x${opcode.toString(16)}`);
  }
}

/** Server->client relay / ack. Relay: chain|step|seq|payload. Ack: seq only. */
export function decodeBroadcast(opcode, payload, flags = 0) {
  const v = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  if (opcode === DrawOp.DRAW_ACK) {
    if (payload.byteLength < 4) throw new RangeError('DRAW_ACK too short');
    return { type: 'ack', seq: v.getUint32(0) };
  }
  if (payload.byteLength < 6) throw new RangeError('draw relay too short');
  const chain = v.getUint8(0);
  const step = v.getUint8(1);
  const seq = v.getUint32(2);
  const body = payload.subarray(6);
  return { chain, step, seq, ...decodeDrawPayload(opcode, flags & COMPRESSED ? inflatePayload(body) : body) };
}

/** One journal entry (opcode u8 | flags u8 | payload) with its journal seq. */
export function decodeJournalEntry(seq, bytes) {
  if (bytes.byteLength < 2) throw new RangeError('journal entry too short');
  const body = bytes.subarray(2);
  return { seq, ...decodeDrawPayload(bytes[0], bytes[1] & COMPRESSED ? inflatePayload(body) : body) };
}

/** DRAW_DUMP: chain u8 | step u8 | count u32 | count * (seq u32 | len u16 | entry). */
export function decodeDump(payload) {
  const v = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  if (payload.byteLength < 6) throw new RangeError('DRAW_DUMP too short');
  const chain = v.getUint8(0);
  const step = v.getUint8(1);
  const count = v.getUint32(2);
  const items = [];
  let off = 6;
  for (let i = 0; i < count; i++) {
    if (off + 6 > payload.byteLength) throw new RangeError('DRAW_DUMP truncated');
    const seq = v.getUint32(off);
    const len = v.getUint16(off + 4);
    off += 6;
    if (off + len > payload.byteLength) throw new RangeError('DRAW_DUMP entry truncated');
    items.push(decodeJournalEntry(seq, payload.subarray(off, off + len)));
    off += len;
  }
  return { chain, step, items };
}

export const base64ToBytes = (s) => Uint8Array.from(atob(s), (c) => c.charCodeAt(0));
