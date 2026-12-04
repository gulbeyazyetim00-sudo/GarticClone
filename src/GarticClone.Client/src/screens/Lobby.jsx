export default function Lobby({ game, state }) {
  const me = state.players.find((p) => p.playerId === state.playerId)
  const connected = state.players.filter((p) => p.isConnected).length
  return (
    <div className="card center">
      <h2>Lobby</h2>
      <p>Share this code: <strong className="code">{state.roomId}</strong></p>
      <ul className="roster">
        {state.players.map((p) => (
          <li key={p.playerId} className={p.isConnected ? '' : 'off'}>
            {p.name}{p.playerId === state.playerId ? ' (you)' : ''}{p.isHost ? ' ★' : ''}{p.isConnected ? '' : ' – offline'}
          </li>
        ))}
      </ul>
      <div className="row">
        {me?.isHost ? (
          <button disabled={connected < 2} onClick={() => game.startGame()}>
            {connected < 2 ? 'Need at least 2 players' : 'Start game'}
          </button>
        ) : (
          <p className="muted grow">Waiting for the host to start…</p>
        )}
        <button className="link" onClick={() => game.leaveRoom()}>Leave</button>
      </div>
    </div>
  )
}
