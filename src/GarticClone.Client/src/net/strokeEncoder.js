const clampCoord = (n) => Math.max(0, Math.min(65535, Math.round(n)));
const BATCH_MAX = 255;
const STEP_MAX = 127;       // a step is two signed 8-bit values; 127 keeps both in range
const SMOOTH_ALPHA = 0.5;   // exponential smoothing weight of the newest sample (only when smoothing is on)
const MIN_MOVE = 1;         // px: with smoothing on, samples closer than this to the last kept one are dropped

/**
 * Turns pointer positions into integer steps of at most [-128,127] per axis.
 * - Long jumps are split into equal straight steps, so a jump is drawn as the straight line it is.
 * - Smoothing is optional (off by default): a light exponential filter and dropping sub-pixel moves.
 *   The last point of a stroke is always sent exactly where the pointer was released (see finish()).
 */
export class StrokeEncoder {
  #nextId = Math.floor(Math.random() * 65536);

  /** Set before begin(); a stroke keeps the setting it started with. */
  smoothing = false;
  /** Cumulative counters: pointer samples received, samples dropped by smoothing, steps produced. */
  stats = { samples: 0, dropped: 0, steps: 0 };

  begin(x, y, color, thickness) {
    this.strokeId = this.#nextId = (this.#nextId + 1) & 0xffff;
    this.smooth = this.smoothing;
    this.x = clampCoord(x);
    this.y = clampCoord(y);
    this.anchorX = this.x;
    this.anchorY = this.y;
    this.steps = [];
    this.fx = x; this.fy = y;       // smoothed position
    this.ax = x; this.ay = y;       // last kept raw sample
    this.lastRaw = [x, y];
    return { strokeId: this.strokeId, color, thickness, x: this.x, y: this.y };
  }

  /** Returns the new steps (and where they start) so the caller can draw them locally right away. */
  addPoint(x, y) {
    this.stats.samples++;
    this.lastRaw = [x, y];
    if (!this.smooth) return this.#moveTo(x, y);
    if (Math.hypot(x - this.ax, y - this.ay) < MIN_MOVE) {
      this.stats.dropped++;
      return { fromX: this.x, fromY: this.y, steps: [] };
    }
    this.ax = x; this.ay = y;
    this.fx += SMOOTH_ALPHA * (x - this.fx);
    this.fy += SMOOTH_ALPHA * (y - this.fy);
    return this.#moveTo(this.fx, this.fy);
  }

  /** Call when the pointer is released: with smoothing on, adds the exact last position so the line ends where the pointer did. */
  finish() {
    if (!this.smooth || !this.lastRaw) return { fromX: this.x, fromY: this.y, steps: [] };
    return this.#moveTo(this.lastRaw[0], this.lastRaw[1]);
  }

  #moveTo(px, py) {
    const tx = clampCoord(px);
    const ty = clampCoord(py);
    const fromX = this.x;
    const fromY = this.y;
    const dx = tx - fromX;
    const dy = ty - fromY;
    const n = Math.ceil(Math.max(Math.abs(dx), Math.abs(dy)) / STEP_MAX);
    const steps = [];
    let cx = fromX;
    let cy = fromY;
    for (let i = 1; i <= n; i++) {
      const ix = fromX + Math.round((dx * i) / n);
      const iy = fromY + Math.round((dy * i) / n);
      steps.push([ix - cx, iy - cy]);
      cx = ix;
      cy = iy;
    }
    this.x = tx;
    this.y = ty;
    for (const s of steps) this.steps.push(s);
    this.stats.steps += steps.length;
    return { fromX, fromY, steps };
  }

  /** Called on the 30 Hz tick: returns zero or more self-contained batches (each carries its origin). */
  flush() {
    const batches = [];
    let ox = this.anchorX;
    let oy = this.anchorY;
    for (let i = 0; i < this.steps.length; i += BATCH_MAX) {
      const chunk = this.steps.slice(i, i + BATCH_MAX);
      batches.push({ strokeId: this.strokeId, originX: ox, originY: oy, steps: chunk });
      for (const [dx, dy] of chunk) { ox += dx; oy += dy; }
    }
    this.anchorX = ox;
    this.anchorY = oy;
    this.steps = [];
    return batches;
  }
}
