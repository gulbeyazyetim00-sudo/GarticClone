import { useEffect, useRef, useState } from 'react'
import {
  DrawOp, PALETTE, CANVAS_W, CANVAS_H, nearestPaletteIndex,
  encodeStrokeStart, encodeStrokeDeltas, encodeStrokeEnd, encodeStrokeUndo,
} from '../net/drawProtocol.js'
import { StrokeEncoder } from '../net/strokeEncoder.js'
import { StrokeHistory } from '../net/strokeHistory.js'
import { DrawRenderer } from '../net/drawRenderer.js'
import { useFit } from './useFit.js'
import { useDebug, effectiveSettings } from '../debug.js'
import { BATCH_RATES, DEFAULT_BATCH_RATE, tickIntervalMs, shouldFlush } from '../net/batching.js'

const SMOOTHING_DEFAULT = false // off: lines are sent exactly as drawn
let rememberedSmoothing = SMOOTHING_DEFAULT // keeps the player's choice across steps
let rememberedRate = DEFAULT_BATCH_RATE      // batching rate (Hz), also kept across steps
let rememberedDeflate = false                // Deflate for stroke batches, off by default

/** Interactive canvas for the current Drawing step. Strokes are sent live as start / delta batches / end. */
export default function DrawingBoard({ game, chainId, step, disabled }) {
  const debug = useDebug()
  const canvasRef = useRef(null)
  const rendererRef = useRef(null)
  const encRef = useRef(new StrokeEncoder())
  const historyRef = useRef(new StrokeHistory())
  const drawingRef = useRef(false)
  const timerRef = useRef(null)
  const rateRef = useRef(rememberedRate)
  const tickInfoRef = useRef({ start: 0, ticks: 0 })
  const deflateRef = useRef(rememberedDeflate)
  const lastFlushRef = useRef(0)
  const msgRef = useRef({ ticks: 0, sent: 0 }) // ticks that had data vs messages actually sent (Deflate holds points)
  const appliedRef = useRef(0)
  const undoRef = useRef(() => {})
  const [stageRef, size] = useFit(CANVAS_W / CANVAS_H)
  const [color, setColor] = useState(0)          // palette index, this is what goes on the wire
  const [picked, setPicked] = useState(PALETTE[0]) // raw value of the color input (kept unsnapped so the picker does not jump)
  const [thickness, setThickness] = useState(4)
  const [strokeCount, setStrokeCount] = useState(0)
  const [isDrawing, setIsDrawing] = useState(false)
  const [smooth, setSmooth] = useState(rememberedSmoothing)
  const [stats, setStats] = useState({ samples: 0, dropped: 0 })
  const [rate, setRate] = useState(rememberedRate)
  const [deflate, setDeflate] = useState(rememberedDeflate)
  const [saved, setSaved] = useState(null)
  const [msgRatio, setMsgRatio] = useState(null)
  const [measuredHz, setMeasuredHz] = useState(null)

  // Own strokes are drawn locally; this only applies journal entries that came back from the server
  // (after a reload or reconnect). They also go into the stroke history so Undo covers them.
  useEffect(() => {
    const r = new DrawRenderer(canvasRef.current.getContext('2d'))
    rendererRef.current = r
    historyRef.current.clear()
    setStrokeCount(0)
    appliedRef.current = 0
    const apply = () => {
      for (const m of game.store.messages(chainId, step)) {
        if (m.seq > appliedRef.current) {
          historyRef.current.applyRemote(m, r)
          appliedRef.current = m.seq
        }
      }
      setStrokeCount(historyRef.current.size)
    }
    apply()
    return game.store.subscribe(chainId, step, apply)
  }, [game, chainId, step])

  useEffect(() => () => clearInterval(timerRef.current), [])

  // Debug off = normal game behavior (30 Hz, no Deflate, no smoothing). The choices below only apply while debug is on.
  const eff = effectiveSettings(debug, { smooth, rate, deflate })
  useEffect(() => { encRef.current.smoothing = eff.smooth; rememberedSmoothing = smooth }, [eff.smooth, smooth])
  useEffect(() => { rateRef.current = eff.rate; rememberedRate = rate }, [eff.rate, rate])
  useEffect(() => {
    game.compressor.enabled = eff.deflate
    deflateRef.current = eff.deflate
    rememberedDeflate = deflate
    if (eff.deflate) { game.compressor.reset(); msgRef.current = { ticks: 0, sent: 0 }; setSaved(null); setMsgRatio(null) } // numbers cover only the time it is on
  }, [game, eff.deflate, deflate])

  // Ctrl/Cmd+Z, unless the user is typing in a form control.
  useEffect(() => {
    const onKey = (e) => {
      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && e.key.toLowerCase() === 'z' && !/^(input|textarea)$/i.test(e.target.tagName)) {
        e.preventDefault()
        undoRef.current()
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const pickSwatch = (i) => { setColor(i); setPicked(PALETTE[i]) }
  const pickCustom = (hex) => { setPicked(hex); setColor(nearestPaletteIndex(hex)) }

  // Sends what is pending. With Deflate on, small batches are held back until there is enough to compress.
  const flush = (force = false) => {
    const enc = encRef.current
    const now = performance.now()
    if (!force && !shouldFlush(enc.steps.length, now - lastFlushRef.current, deflateRef.current)) return
    lastFlushRef.current = now
    for (const b of enc.flush()) {
      msgRef.current.sent++
      game.sendDraw(DrawOp.STROKE_DELTAS, encodeStrokeDeltas(b))
    }
  }

  const pos = (ev) => {
    const c = canvasRef.current
    const r = c.getBoundingClientRect()
    return [((ev.clientX - r.left) * c.width) / r.width, ((ev.clientY - r.top) * c.height) / r.height]
  }

  const onDown = (e) => {
    if (disabled || e.button !== 0) return
    canvasRef.current.setPointerCapture(e.pointerId)
    const [x, y] = pos(e.nativeEvent)
    const start = encRef.current.begin(x, y, color, thickness)
    historyRef.current.begin(start)
    rendererRef.current.setStyle(start.strokeId, color, thickness)
    rendererRef.current.drawDot(start.strokeId, start.x, start.y)
    game.sendDraw(DrawOp.STROKE_START, encodeStrokeStart(start))
    drawingRef.current = true
    setIsDrawing(true)
    // The rate chosen when the stroke starts is used for the whole stroke.
    tickInfoRef.current = { start: performance.now(), ticks: 0 }
    lastFlushRef.current = performance.now()
    timerRef.current = setInterval(() => {
      tickInfoRef.current.ticks++
      if (encRef.current.steps.length) msgRef.current.ticks++
      flush()
    }, tickIntervalMs(rateRef.current))
  }

  const onMove = (e) => {
    if (!drawingRef.current) return
    const coalesced = e.nativeEvent.getCoalescedEvents?.() ?? []
    const evs = coalesced.length ? coalesced : [e.nativeEvent]
    const enc = encRef.current
    for (const ev of evs) {
      const [x, y] = pos(ev)
      const { fromX, fromY, steps } = enc.addPoint(x, y)
      historyRef.current.addSteps(enc.strokeId, steps)
      rendererRef.current.drawSteps(enc.strokeId, fromX, fromY, steps)
    }
  }

  const onUp = () => {
    if (!drawingRef.current) return
    drawingRef.current = false
    clearInterval(timerRef.current)
    // With smoothing on, end the line exactly where the pointer was released.
    const enc = encRef.current
    const tail = enc.finish()
    if (tail.steps.length) {
      historyRef.current.addSteps(enc.strokeId, tail.steps)
      rendererRef.current.drawSteps(enc.strokeId, tail.fromX, tail.fromY, tail.steps)
    }
    if (enc.steps.length) msgRef.current.ticks++
    flush(true)
    game.sendDraw(DrawOp.STROKE_END, encodeStrokeEnd(encRef.current.strokeId))
    setIsDrawing(false)
    setStrokeCount(historyRef.current.size)
    setStats({ samples: enc.stats.samples, dropped: enc.stats.dropped })
    const { start, ticks } = tickInfoRef.current
    const secs = (performance.now() - start) / 1000
    if (secs > 0.4) setMeasuredHz(ticks / secs)
    const c = game.compressor.stats
    if (c.rawBytes) setSaved(Math.round(100 * (1 - c.sentBytes / c.rawBytes)))
    if (msgRef.current.sent) setMsgRatio(msgRef.current.ticks / msgRef.current.sent)
  }

  const clear = () => {
    if (disabled || drawingRef.current) return
    historyRef.current.clear()
    rendererRef.current.apply({ type: 'clear' })
    game.sendDraw(DrawOp.CANVAS_CLEAR)
    setStrokeCount(0)
  }

  // Undo: drop the last stroke, repaint, and tell the server which one with a single STROKE_UNDO message.
  const undo = () => {
    const h = historyRef.current
    if (disabled || drawingRef.current || h.size === 0) return
    const removed = h.undo()
    h.paint(rendererRef.current)
    game.sendDraw(DrawOp.STROKE_UNDO, encodeStrokeUndo(removed.strokeId))
    setStrokeCount(h.size)
  }
  undoRef.current = undo

  return (
    <div className="board-wrap">
      <div className="toolbar">
        {PALETTE.slice(0, 8).map((c, i) => (
          <button key={c} className={'swatch' + (i === color ? ' on' : '')} style={{ background: c }}
            onClick={() => pickSwatch(i)} aria-label={`color ${i + 1}`} />
        ))}
        <label className="picker" title="Pick any color (snapped to the nearest of 256)">
          <input type="color" value={picked} onChange={(e) => pickCustom(e.target.value)} />
        </label>
        <span className="current" style={{ background: PALETTE[color] }} title={`In use: ${PALETTE[color]}`} />
        <input type="range" min="1" max="24" value={thickness} onChange={(e) => setThickness(+e.target.value)} aria-label="brush size" />
        {debug && (
          <>
            <label className="check" title="How often your strokes are sent to the other players. 60 Hz = finer batches, more messages.">
              <select value={rate} onChange={(e) => setRate(+e.target.value)} aria-label="batching rate">
                {BATCH_RATES.map((r) => <option key={r} value={r}>{r} Hz</option>)}
              </select>
            </label>
            {measuredHz && <span className="muted small" title="Measured over your last stroke">~{measuredHz.toFixed(0)} Hz</span>}
            <label className="check" title="Deflate-compress stroke batches. Points are held for up to 0.4 s so each batch is big enough to shrink. Off = batches are sent every tick as they are.">
              <input type="checkbox" checked={deflate} onChange={(e) => setDeflate(e.target.checked)} /> Deflate
            </label>
            {deflate && saved !== null && (
              <span className="muted small2" title="Bytes: stroke payload saved by Deflate. Messages: sent compared with one per tick.">
                {saved}% smaller{msgRatio && msgRatio >= 1.5 ? ` · ${msgRatio.toFixed(1)}× fewer msgs` : ''}
              </span>
            )}
            <label className="check" title="Lightly smooth your lines and drop sub-pixel jitter. Off = lines are sent exactly as drawn.">
              <input type="checkbox" checked={smooth} onChange={(e) => setSmooth(e.target.checked)} /> Smooth
            </label>
            {smooth && stats.samples > 0 && <span className="muted small2">{stats.dropped}/{stats.samples} points dropped</span>}
          </>
        )}
        <button onClick={undo} disabled={disabled || isDrawing || strokeCount === 0}>Undo</button>
        <button onClick={clear} disabled={disabled || isDrawing}>Clear</button>
      </div>
      <div className="stage" ref={stageRef}>
        <canvas ref={canvasRef} width={CANVAS_W} height={CANVAS_H} className="board" style={{ width: size.w, height: size.h }}
          onPointerDown={onDown} onPointerMove={onMove} onPointerUp={onUp} onPointerCancel={onUp} />
      </div>
    </div>
  )
}
