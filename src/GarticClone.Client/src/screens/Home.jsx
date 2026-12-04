import { useState } from 'react'

export default function Home({ game, state }) {
  const [name, setName] = useState(state.name || '')
  const [code, setCode] = useState('')
  const ready = state.conn === 'ready'
  return (
    <div className="card center">
      <h2>Board to Board</h2>
      <input value={name} onChange={(e) => setName(e.target.value)} placeholder="Your name" maxLength={24} />
      <div className="row">
        <button disabled={!ready} onClick={() => game.createRoom(name)}>Create room</button>
      </div>
      <div className="row">
        <input className="grow" value={code} onChange={(e) => setCode(e.target.value.toUpperCase())} placeholder="Room code" maxLength={6} />
        <button disabled={!ready || code.length < 6} onClick={() => game.joinRoom(code, name)}>Join</button>
      </div>
      {!ready && <p className="muted">Connecting to the server…</p>}
    </div>
  )
}
