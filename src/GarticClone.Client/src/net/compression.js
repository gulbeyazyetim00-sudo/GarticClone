import { deflateRaw, inflateRaw } from 'pako';

/** Envelope flag bit 0 (see docs/protocol.md): the payload is raw Deflate (RFC 1951) data. */
export const COMPRESSED = 0x01;
const STROKE_DELTAS = 0x11;
/** Largest valid STROKE_DELTAS payload: 7-byte header + 255 steps of 2 bytes. */
export const MAX_INFLATED_BYTES = 7 + 2 * 255;

/** Inflate a compressed draw payload; refuses anything that would be larger than a valid batch. */
export function inflatePayload(bytes) {
  const out = inflateRaw(bytes);
  if (out.length > MAX_INFLATED_BYTES) throw new RangeError('compressed payload inflates to more than a valid batch');
  return out;
}

/**
 * Optional Deflate for STROKE_DELTAS payloads (the only large draw messages).
 * Dynamic: a batch is compressed only if the result is smaller, so tiny batches that would grow stay raw.
 * The relay prefix (chain | step | seq) is added by the server outside the compressed part.
 */
export class DrawCompressor {
  enabled = false;
  minBytes = 24; // below this Deflate cannot win, so do not even try
  /** Delta batches seen, how many were sent compressed, payload bytes before and after. */
  stats = { batches: 0, compressed: 0, rawBytes: 0, sentBytes: 0 };

  /** Returns { payload, flags } to hand to socket.send(). */
  encode(opcode, payload) {
    if (opcode !== STROKE_DELTAS) return { payload, flags: 0 };
    this.stats.batches++;
    this.stats.rawBytes += payload.length;
    if (this.enabled && payload.length >= this.minBytes) {
      const z = deflateRaw(payload, { level: 9 });
      if (z.length < payload.length) {
        this.stats.compressed++;
        this.stats.sentBytes += z.length;
        return { payload: z, flags: COMPRESSED };
      }
    }
    this.stats.sentBytes += payload.length;
    return { payload, flags: 0 };
  }

  reset() { this.stats = { batches: 0, compressed: 0, rawBytes: 0, sentBytes: 0 }; }
}