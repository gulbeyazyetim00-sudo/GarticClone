import { useEffect, useState } from 'react'
import { GameSocket } from './net/GameSocket.js'
import { GameClient } from './game/GameClient.js'
import { useGame } from './game/useGame.js'
import Hud from './components/Hud.jsx'
import { useDebug, setDebug } from './debug.js'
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

// Put your logo in the client's public/ folder with this name (any image format works, just change the extension here).
const LOGO_SRC = `${import.meta.env.BASE_URL}logo.png`

function Logo() {
  const [failed, setFailed] = useState(false)
  return failed
    ? <span className="logo-text">Board to Board</span>
    : <img className="logo" src={LOGO_SRC} alt="Board to Board" onError={() => setFailed(true)} />
}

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

function Logomiddle({state}){
    switch (state.phase) {
        case 'Lobby':
        case 'Prompting':
        case 'Guessing':
          return <img className="logo-main" src={LOGO_SRC} alt="Board to Board" onError={() => setFailed(true)} />
        case 'Drawing':
          return null;
        case 'Reveal': return null;
        default: return <img className="logo-main" src={LOGO_SRC} alt="Board to Board" onError={() => setFailed(true)} />
    }
}

export default function App() {
  const [game] = useState(() => new GameClient({ socket: new GameSocket({ url: SERVER_URL, clientName: 'web' }) }))
  const state = useGame(game)
  const debug = useDebug()

  useEffect(() => {
    game.connect()
    return () => game.disconnect()
  }, [game])

  // Turning debug off puts the draw transport back to the default (WebSocket).
  useEffect(() => { if (!debug) game.socket.setTransportMode('websocket') }, [debug, game])

  return (
    <div className="app">
      <header className="topbar">
          <Logo />
        {debug && <Hud game={game} conn={state.conn} roomId={state.roomId} />}
        <label className="check debug-toggle">
          <input type="checkbox" checked={debug} onChange={(e) => setDebug(e.target.checked)} /> Debug
        </label>
      </header>
          <main className="screen" data-phase={state.phase}>
            <Logomiddle state={state} />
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
