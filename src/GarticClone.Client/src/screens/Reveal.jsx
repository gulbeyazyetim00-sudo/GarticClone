import { useState } from 'react'
import StrokeView from '../components/StrokeView.jsx'

const KIND_LABEL = { Prompting: 'prompt', Drawing: 'drawing', Guessing: 'guess' }

function StepBody({ game, chainId, s }) {
  if (s.kind === 'Drawing') {
    return s.carriedForward || s.lastSeq === 0
      ? <p className="muted center-text">(no drawing)</p>
      : <StrokeView game={game} chainId={chainId} step={s.step} lastSeq={s.lastSeq} />
  }
  return s.text ? <p className="bubble big">{s.text}</p> : <p className="muted center-text">(no input)</p>
}

/** One step at a time, so a whole chain fits on the screen: Next / Prev walk through every chain in order. */
export default function Reveal({ game, state }) {
  const [pos, setPos] = useState({ c: 0, s: 0 })
  const result = state.result
  const me = state.players.find((p) => p.playerId === state.playerId)
  if (!result) return <div className="card center"><p className="muted">Loading results…</p></div>

  const chains = result.chains
  const c = Math.min(pos.c, chains.length - 1)
  const chain = chains[c]
  const s = Math.min(pos.s, chain.steps.length - 1)
  const step = chain.steps[s]
  // A guess written on a chain with no drawing was really a prompt.
  const hasEarlierDrawing = chain.steps.slice(0, s).some((x) => x.kind === 'Drawing' && !x.carriedForward && x.lastSeq > 0)
  const label = step.kind === 'Guessing' && !hasEarlierDrawing ? 'prompt' : (KIND_LABEL[step.kind] ?? step.kind)
  const atStart = c === 0 && s === 0
  const atEnd = c === chains.length - 1 && s === chain.steps.length - 1

  const next = () => setPos(s < chain.steps.length - 1 ? { c, s: s + 1 } : { c: Math.min(c + 1, chains.length - 1), s: 0 })
  const prev = () => setPos(s > 0 ? { c, s: s - 1 } : { c: Math.max(c - 1, 0), s: chains[Math.max(c - 1, 0)].steps.length - 1 })

  return (
    <div className="card fill">
      <div className="step-head">
        <h2>Reveal</h2>
        <select value={c} onChange={(e) => setPos({ c: +e.target.value, s: 0 })} aria-label="chain">
          {chains.map((ch, i) => <option key={ch.chainId} value={i}>{ch.steps[0]?.authorName ?? `Chain ${ch.chainId}`}’s chain</option>)}
        </select>
        <span className="muted grow">step {s + 1} / {chain.steps.length}</span>
        <button disabled={atStart} onClick={prev}>◀ Prev</button>
        <button disabled={atEnd} onClick={next}>Next ▶</button>
      </div>
      <div className="step-author">
        {step.authorName} · {label}
        {step.carriedForward && step.step === 0 && step.text ? ' (default prompt)' : ''}
      </div>
      <div className="reveal-view">
        <StepBody key={`${chain.chainId}-${step.step}`} game={game} chainId={chain.chainId} s={step} />
      </div>
      <div className="row">
        {me?.isHost
          ? <button onClick={() => game.startGame()}>Play again</button>
          : <p className="muted grow">Waiting for the host to start a new game…</p>}
        <button className="link" onClick={() => game.leaveRoom()}>Leave</button>
      </div>
    </div>
  )
}
