// Raw vs delta vs delta+Deflate, for the report. Run from the client folder:  node scripts/compression-report.mjs
// Strokes are simulated (mouse at 125 samples/s, 3-6 px per sample). Message cost includes the 16-byte envelope.
import { StrokeEncoder } from '../src/net/strokeEncoder.js'
import { encodeStrokeDeltas } from '../src/net/drawProtocol.js'
import { DrawCompressor } from '../src/net/compression.js'

const ENVELOPE = 16
let seed = 7
const rnd = () => ((seed = (seed * 1103515245 + 12345) & 0x7fffffff) / 0x7fffffff)
const gauss = () => Math.sqrt(-2 * Math.log(rnd() + 1e-9)) * Math.cos(2 * Math.PI * rnd())

const strokes = {
  'scribble (wandering)': () => { let x = 400, y = 300, h = 0; return Array.from({ length: 500 }, () => { h += gauss() * 0.3; const v = 3 + rnd() * 3; x += Math.cos(h) * v; y += Math.sin(h) * v; return [x, y] }) },
  'circle':               () => Array.from({ length: 480 }, (_, i) => { const a = (i / 480) * Math.PI * 2; return [400 + 120 * Math.cos(a) + gauss() * 0.4, 300 + 120 * Math.sin(a) + gauss() * 0.4] }),
  'wave':                 () => Array.from({ length: 400 }, (_, i) => [100 + i * 4, 300 + 60 * Math.sin(i / 8) + gauss() * 0.4]),
  'straight line':        () => Array.from({ length: 400 }, (_, i) => [100 + i * 4, 100 + i * 2.5]),
}
const windows = [['one tick (33 ms)', 4], ['100 ms', 12], ['250 ms', 31], ['500 ms', 62], ['whole stroke', Infinity]]

const run = (pts, perBatch) => {
  const enc = new StrokeEncoder(); enc.begin(pts[0][0], pts[0][1], 0, 4)
  const z = new DrawCompressor(); z.enabled = true
  let msgs = 0, raw = 0, delta = 0, deflate = 0, n = 0
  const send = () => { for (const b of enc.flush()) { const p = encodeStrokeDeltas(b); const e = z.encode(0x11, p)
    msgs++; raw += ENVELOPE + 3 + 4 * b.steps.length; delta += ENVELOPE + p.length; deflate += ENVELOPE + e.payload.length } }
  for (const [x, y] of pts.slice(1)) { enc.addPoint(x, y); if (++n % perBatch === 0) send() }
  send()
  return { msgs, raw, delta, deflate }
}
const pct = (a, b) => `${(100 * (1 - a / b)).toFixed(0)}%`.padStart(4)
for (const [name, make] of Object.entries(strokes)) {
  const pts = make()
  console.log(`\n${name}: ${pts.length} points`)
  console.log('batch window'.padEnd(18) + 'msgs'.padStart(5) + 'raw 16-bit'.padStart(12) + 'delta'.padStart(8) + ' (vs raw)' + 'delta+Deflate'.padStart(15) + ' (vs raw)')
  for (const [label, k] of windows) {
    const r = run(pts, k)
    console.log(label.padEnd(18) + String(r.msgs).padStart(5) + String(r.raw).padStart(12) + String(r.delta).padStart(8) + pct(r.delta, r.raw).padStart(9) + String(r.deflate).padStart(15) + pct(r.deflate, r.raw).padStart(9))
  }
}
