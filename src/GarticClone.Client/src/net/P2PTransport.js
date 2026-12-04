import { decodeMessage } from '@shared/protocol.js'

export const P2POp = Object.freeze({
  PEER_JOIN: 0x30,
  PEER_LIST: 0x31,
  OFFER: 0x32,
  ANSWER: 0x33,
  ICE_CANDIDATE: 0x34,
})

export class P2PTransport {
  constructor(socket) {
    this.socket = socket
    this.enabled = false
    this.roomId = null
    this.peers = new Map()
    this.pendingCandidates = new Map()
    this.socket.on('message', (m) => this.onSignal(m))
  }

  enable(roomId) {
    if (this.enabled && this.roomId === roomId) return
    this.disable()
    this.enabled = true
    this.roomId = roomId
    this.socket.sendJson(P2POp.PEER_JOIN, { roomId })
  }

  disable() {
    this.enabled = false
    this.roomId = null
    for (const pc of this.peers.values()) pc.close()
    this.peers.clear()
    this.pendingCandidates.clear()
  }

  send(message) {
    if (!this.enabled) return false
    const channels = [...this.peers.values()].map((pc) => pc._dataChannel)
    if (!channels.length || channels.some((channel) => channel?.readyState !== 'open')) return false
    try {
      for (const channel of channels) channel.send(message)
      return true
    } catch (error) {
      this.socket.emit('error', { code: 'P2P_SEND_FAILED', message: error.message })
      return false
    }
  }

  onSignal(m) {
    if (!this.enabled) return
    if (m.opcode < P2POp.PEER_JOIN || m.opcode > P2POp.ICE_CANDIDATE) return
    try {
      const dec = new TextDecoder()
      const d = JSON.parse(dec.decode(m.payload))
      if (m.opcode === P2POp.PEER_LIST) this.connectTo(d.peerIds)
      if (m.opcode === P2POp.OFFER) this.answer(d.fromId, d.data).catch((error) => this.failPeer(d.fromId, error))
      if (m.opcode === P2POp.ANSWER) this.setAnswer(d.fromId, d.data).catch((error) => this.failPeer(d.fromId, error))
      if (m.opcode === P2POp.ICE_CANDIDATE) this.addCandidate(d.fromId, d.data).catch((error) => this.failPeer(d.fromId, error))
    } catch (error) {
      this.socket.emit('error', { code: 'P2P_SIGNAL_FAILED', message: error.message })
    }
  }

  connectTo(peerIds) {
    for (const peerId of peerIds) {
      if (peerId !== this.socket.clientId) this.createPeer(peerId, this.socket.clientId < peerId)
    }
  }

  createPeer(peerId, initiator) {
    if (this.peers.has(peerId)) return this.peers.get(peerId)
    const pc = new RTCPeerConnection({ iceServers: [{ urls: 'stun:stun.l.google.com:19302' }] })
    this.peers.set(peerId, pc)
    pc.onicecandidate = ({ candidate }) => {
      if (candidate) this.socket.sendJson(P2POp.ICE_CANDIDATE, { targetId: peerId, fromId: this.socket.clientId, data: candidate })
    }
    pc.ondatachannel = (e) => this.openChannel(peerId, pc, e.channel)
    if (initiator) {
      pc._dataChannel = pc.createDataChannel('draw')
      this.openChannel(peerId, pc, pc._dataChannel)
    }
    pc.onconnectionstatechange = () => {
      if (['failed', 'closed', 'disconnected'].includes(pc.connectionState)) {
        this.peers.delete(peerId)
        this.pendingCandidates.delete(peerId)
        this.socket.emit('peer-state', { peerId, state: pc.connectionState })
      }
    }
    if (initiator) {
      pc.createOffer().then((offer) => pc.setLocalDescription(offer)).then(() => {
        this.socket.sendJson(P2POp.OFFER, { targetId: peerId, fromId: this.socket.clientId, data: pc.localDescription })
      }).catch((error) => this.failPeer(peerId, error))
    }
    return pc
  }

  async answer(peerId, offer) {
    const pc = this.createPeer(peerId, false)
    await pc.setRemoteDescription(offer)
    await this.flushCandidates(peerId, pc)
    const answer = await pc.createAnswer()
    await pc.setLocalDescription(answer)
    this.socket.sendJson(P2POp.ANSWER, { targetId: peerId, fromId: this.socket.clientId, data: pc.localDescription })
  }

  async setAnswer(peerId, answer) {
    const pc = this.peers.get(peerId)
    if (!pc) return
    await pc.setRemoteDescription(answer)
    await this.flushCandidates(peerId, pc)
  }

  async addCandidate(peerId, candidate) {
    const pc = this.peers.get(peerId)
    if (!pc || !pc.remoteDescription) {
      const queued = this.pendingCandidates.get(peerId) ?? []
      queued.push(candidate)
      this.pendingCandidates.set(peerId, queued)
      return
    }
    await pc.addIceCandidate(candidate)
  }

  async flushCandidates(peerId, pc) {
    const queued = this.pendingCandidates.get(peerId) ?? []
    this.pendingCandidates.delete(peerId)
    for (const candidate of queued) await pc.addIceCandidate(candidate)
  }

  failPeer(peerId, error) {
    this.peers.get(peerId)?.close()
    this.peers.delete(peerId)
    this.pendingCandidates.delete(peerId)
    this.socket.emit('error', { code: 'P2P_CONNECTION_FAILED', message: error.message })
  }

  openChannel(peerId, pc, channel) {
    pc._dataChannel = channel
    channel.binaryType = 'arraybuffer'
    channel.onmessage = (e) => {
      try {
        const bytes = new Uint8Array(e.data)
        const msg = decodeMessage(bytes)
        this.socket.stats.bytesIn += bytes.byteLength
        this.socket.stats.msgsIn++
        this.socket.emit('message', msg)
        this.socket.emit('transport', 'webrtc')
      } catch (error) {
        this.socket.emit('error', { code: 'P2P_DECODE_FAILED', message: error.message })
      }
    }
  }
}
