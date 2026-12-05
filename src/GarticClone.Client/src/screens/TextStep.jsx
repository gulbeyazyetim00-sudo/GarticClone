import { useEffect, useRef, useState } from 'react'
import StrokeView from '../components/StrokeView.jsx'
import Countdown from '../components/Countdown.jsx'

const MAX = 100
const AUTO_SUBMIT_LEAD_MS = 800 // send typed text just before the server's deadline so it is not lost

/** Prompting (write a prompt) and Guessing (describe the drawing you were given). */
export default function TextStep({ game, state }) {
  const a = state.assignment
  const [text, setText] = useState('')
  const textRef = useRef('')
  textRef.current = text

  useEffect(() => {
    if (!state.deadlineAt) return undefined
    const ms = state.deadlineAt - Date.now() - AUTO_SUBMIT_LEAD_MS
    const id = setTimeout(() => { if (textRef.current.trim()) game.submit(textRef.current) }, Math.max(0, ms))
    return () => clearTimeout(id)
  }, [game, state.deadlineAt, a])

  if (!a) return <div className="card center"><p className="muted">Loading your task…</p></div>

  const input = a.input
  const showsDrawing = a.kind === 'Guessing' && input.type === 'strokes'
  // A guess step on a chain with no drawing at all: nothing to describe, so the player writes a prompt.
  const noDrawings = a.kind === 'Guessing' && input.type !== 'strokes'
  const writesPrompt = a.kind === 'Prompting' || noDrawings
  const earlierDrawing = showsDrawing && input.sourceStep < a.step - 1 // the drawing just before was skipped
  return (
    <div className={'card ' + (showsDrawing ? 'fill' : 'center')}>
      <div className="step-head">
        <h2>{writesPrompt ? 'Write a prompt' : 'What is this?'}</h2>
        <Countdown deadlineAt={state.deadlineAt} />
      </div>
      {noDrawings && <p className="bubble">There are no previous drawings on the chain.</p>}
      {writesPrompt && <p className="muted">Write something for the next player to draw.</p>}
      {earlierDrawing && <p className="muted small">The last drawing was skipped, so this is an earlier one from the chain.</p>}
      {showsDrawing && <StrokeView game={game} chainId={a.chainId} step={input.sourceStep} lastSeq={input.lastSeq} />}
      <div className="row">
        <textarea className="grow" rows={2} value={text} maxLength={MAX} onChange={(e) => setText(e.target.value)}
          placeholder={writesPrompt ? 'A cat riding a skateboard…' : 'Describe what you see…'} />
        <button disabled={!text.trim()} onClick={() => game.submit(text)}>Submit</button>
      </div>
    </div>
  )
}
