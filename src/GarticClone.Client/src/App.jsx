import { useEffect, useState } from 'react'
import { GameSocket } from './net/GameSocket.js'
import { GameClient } from './game/GameClient.js'
import { useGame } from './game/useGame.js'
import Hud from './components/Hud.jsx'
import Home from './screens/Home.jsx'
import Lobby from './screens/Lobby.jsx'
import TextStep from './screens/TextStep.jsx'
import DrawStep from './screens/DrawStep.jsx'
import Waiting from './screens/Waiting.jsx'
import Reveal from './screens/Reveal.jsx'

const SERVER_URL = import.meta.env.VITE_WS_URL
  ?? (import.meta.env.DEV
    ? 'ws://localhost:8080/ws'
    : `${window.location.protocol === 'https:' ? 'wss:' : 'ws:'}//${window.location.host}/ws`)

function Screen({ game, state }) {
  if (state.syncing) return <div className="card center"><p className="muted">Rejoining your room…</p></div>
  switch (state.phase) {
    case 'Lobby': return <Lobby game={game} state={state} />
    case 'Prompting':
    case 'Guessing':
      return state.submitted ? <Waiting state={state} /> : <TextStep key={state.roundIndex} game={game} state={state} />
    case 'Drawing':
      return state.submitted ? <Waiting state={state} /> : <DrawStep key={state.roundIndex} game={game} state={state} />
    case 'Reveal': return <Reveal game={game} state={state} />
    default: return <Home game={game} state={state} />
  }
}

export default function App() {
  const [game] = useState(() => new GameClient({ socket: new GameSocket({ url: SERVER_URL, clientName: 'web' }) }))
  const state = useGame(game)

  useEffect(() => {
    game.connect()
    return () => game.disconnect()
  }, [game])

  return (
    <div className="app">
      <Hud game={game} conn={state.conn} roomId={state.roomId} />
      <main className="screen">
        <Screen game={game} state={state} />
      </main>
      {/* messages float over the page so they never push the layout and cause scrolling */}
      <div className="toasts">
        {state.conn === 'closed' && <div className="toast warn">Connection lost, retrying…</div>}
        {state.notices.map((n) => (
          <div key={n.id} className="toast" onClick={() => game.dismissNotice(n.id)}>{n.text}</div>
        ))}
      </div>
    </div>
  )
}
