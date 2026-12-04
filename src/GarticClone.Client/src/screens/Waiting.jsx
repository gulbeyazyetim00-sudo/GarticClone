import Countdown from '../components/Countdown.jsx'

export default function Waiting({ state }) {
  return (
    <div className="card center">
      <h2>Submitted</h2>
      <p className="muted">Waiting for the other players… <Countdown deadlineAt={state.deadlineAt} /></p>
    </div>
  )
}
