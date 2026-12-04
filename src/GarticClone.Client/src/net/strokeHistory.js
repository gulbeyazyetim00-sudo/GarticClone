/**
 * The strokes currently on the player's own canvas, in drawing order.
 * Undo pops the last stroke; the board repaints locally and sends one STROKE_UNDO message with its id.
 */
export class StrokeHistory {
  #strokes = [];

  get size() { return this.#strokes.length; }

  #find(strokeId) {
    for (let i = this.#strokes.length - 1; i >= 0; i--) if (this.#strokes[i].strokeId === strokeId) return this.#strokes[i];
    return null;
  }

  /** Start a stroke drawn on this page ({ strokeId, color, thickness, x, y } from StrokeEncoder.begin). */
  begin({ strokeId, color, thickness, x, y }) {
    this.#strokes.push({ strokeId, color, thickness, x, y, steps: [], local: true });
  }

  /** Append the steps StrokeEncoder.addPoint produced to the stroke being drawn. */
  addSteps(strokeId, steps) {
    const s = this.#find(strokeId);
    if (s) for (const st of steps) s.steps.push(st);
  }

  /** Remove and return the most recent stroke (null if there is none). */
  undo() { return this.#strokes.pop() ?? null; }

  clear() { this.#strokes = []; }

  /** Clear the canvas and redraw every stroke in the list. */
  paint(renderer) {
    renderer.apply({ type: 'clear' });
    for (const s of this.#strokes) {
      renderer.setStyle(s.strokeId, s.color, s.thickness);
      renderer.drawDot(s.strokeId, s.x, s.y);
      renderer.drawSteps(s.strokeId, s.x, s.y, s.steps);
    }
  }

  /**
   * Apply a message that came back from the server (page reload or reconnect catch-up): paint it and
   * remember it, so Undo works on those strokes too. Strokes this page drew itself are skipped, since
   * they are already on the canvas. An undo removes its stroke and repaints; if the stroke is not in the
   * list (it was already undone here) it is ignored.
   */
  applyRemote(msg, renderer) {
    switch (msg.type) {
      case 'clear':
        this.#strokes = [];
        break;
      case 'start':
        if (this.#find(msg.strokeId)) return;
        this.#strokes.push({
          strokeId: msg.strokeId, color: msg.color, thickness: msg.thickness, x: msg.x, y: msg.y, steps: [], local: false,
        });
        break;
      case 'deltas': {
        const s = this.#find(msg.strokeId);
        if (s?.local) return;
        if (s) for (const st of msg.steps) s.steps.push(st);
        break;
      }
      case 'undo': {
        const i = this.#strokes.findIndex((s) => s.strokeId === msg.strokeId);
        if (i < 0) return;
        this.#strokes.splice(i, 1);
        this.paint(renderer);
        return;
      }
      default:
        break;
    }
    renderer.apply(msg);
  }
}
