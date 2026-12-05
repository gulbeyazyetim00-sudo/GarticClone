import StrokeView from '../components/StrokeView.jsx'
import DrawingBoard from '../components/DrawingBoard.jsx'
import Countdown from '../components/Countdown.jsx'

export default function DrawStep({ game, state }) {
  const a = state.assignment
  if (!a) return <div className="card center"><p className="muted">Loading your task…</p></div>
  const input = a.input
  const prompt = input.type === 'text' ? input.text : input.type === 'none' ? 'Draw anything you like!' : 'Nobody guessed the last drawing. Redraw it!'
  return (
    <div className="card fill">
      <div className="step-head">
        <h2>Draw</h2>
        <p className="prompt grow" title={prompt}>{prompt}</p>
        {input.type === 'text' && input.sourceStep < a.step - 1 && (
          <span className="badge" title="The prompt or guess just before was skipped, so this is an earlier one from the chain">earlier prompt</span>
        )}
        {!state.streamingEnabled && <span className="badge" title="The server has no drawing module yet">strokes not shared</span>}
        <Countdown deadlineAt={state.deadlineAt} />
        <button onClick={() => game.submit('')}>Done</button>
      </div>
      {input.type === 'strokes' && (
        <StrokeView thumb game={game} chainId={a.chainId} step={input.sourceStep} lastSeq={input.lastSeq} />
      )}
      <DrawingBoard game={game} chainId={a.chainId} step={a.step} disabled={state.submitted} />
    </div>
  )
}
