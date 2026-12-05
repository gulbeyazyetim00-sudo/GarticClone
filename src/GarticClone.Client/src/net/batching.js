/** Batching rates the player can choose between (batches sent per second while drawing). */
export const BATCH_RATES = [30, 60];
export const DEFAULT_BATCH_RATE = 30;

/** Timer interval for a rate. Browsers use whole milliseconds, so 60 Hz really is about 59 Hz. */
export const tickIntervalMs = (hz) => Math.round(1000 / (BATCH_RATES.includes(hz) ? hz : DEFAULT_BATCH_RATE));

/**
 * With Deflate on, points are held until a batch is big enough to compress (a few points never shrink).
 * A batch is sent when it has minPoints points or maxMs has passed since the last one; the end of a stroke always flushes.
 */
export const DEFLATE_HOLD = { minPoints: 48, maxMs: 400 };

/** Whether the tick should send what is pending. */
export function shouldFlush(pendingPoints, waitedMs, holding) {
  if (pendingPoints === 0) return false;
  if (!holding) return true;
  return pendingPoints >= DEFLATE_HOLD.minPoints || waitedMs >= DEFLATE_HOLD.maxMs;
}
