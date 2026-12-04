import { useEffect, useState } from 'react'

/** Live connection stats from the socket: RTT, KB/s in/out, message counts, transport. */
export default function Hud({ game, conn, roomId }) {
  const [h, setH] = useState({ rtt: null, inKB: 0, outKB: 0, msgsIn: 0, msgsOut: 0 })
  const [transportMode, setTransportMode] = useState(game.socket.transportMode)
  const [lastDrawTransport, setLastDrawTransport] = useState(null)
  useEffect(() => {
    let last = { in: 0, out: 0, t: performance.now() }
    const id = setInterval(() => {
      const s = game.socket.stats
      const now = performance.now()
      const dt = (now - last.t) / 1000
      setH({
        rtt: s.srtt,
        inKB: (s.bytesIn - last.in) / 1024 / dt,
        outKB: (s.bytesOut - last.out) / 1024 / dt,
        msgsIn: s.msgsIn,
        msgsOut: s.msgsOut,
      })
      last = { in: s.bytesIn, out: s.bytesOut, t: now }
    }, 1000)
    const offMode = game.socket.on('transport-mode', setTransportMode)
    const offDrawTransport = game.socket.on('draw-transport', setLastDrawTransport)
    return () => {
      clearInterval(id)
      offMode()
      offDrawTransport()
    }
  }, [game])

  return (
    <div className="hud">
      <span>WebSocket · {conn}</span>
      <span>Draw mode · {transportMode === 'webrtc' ? 'WebRTC P2P' : 'WebSocket'}</span>
      <button
        type="button"
        className="transport-toggle"
        onClick={() => game.socket.setTransportMode(transportMode === 'webrtc' ? 'websocket' : 'webrtc')}
      >
        Switch to {transportMode === 'webrtc' ? 'WebSocket' : 'WebRTC P2P'}
      </button>
      {lastDrawTransport && <span>Last draw · {lastDrawTransport}</span>}
      {transportMode === 'webrtc' && <span title="Drawings go directly to peers and are mirrored to the server journal">P2P + server history</span>}
      <span>RTT {h.rtt != null ? h.rtt.toFixed(0) + ' ms' : '–'}</span>
      <span>↓ {h.inKB.toFixed(1)} KB/s</span>
      <span>↑ {h.outKB.toFixed(1)} KB/s</span>
      <span>msgs {h.msgsIn}/{h.msgsOut}</span>
      {roomId && <span>room {roomId}</span>}
    </div>
  )
}
