/** Batching rates the player can choose between (batches sent per second while drawing). */
export const BATCH_RATES = [30, 60];
export const DEFAULT_BATCH_RATE = 30;

/** Timer interval for a rate. Browsers use whole milliseconds, so 60 Hz really is about 59 Hz. */
export const tickIntervalMs = (hz) => Math.round(1000 / (BATCH_RATES.includes(hz) ? hz : DEFAULT_BATCH_RATE));
