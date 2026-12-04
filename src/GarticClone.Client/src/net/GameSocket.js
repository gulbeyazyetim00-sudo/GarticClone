import {
  encodeMessage, decodeMessage, encodeJson, decodeJson, SystemOp,
} from '@shared/protocol.js';
import { SessionOp } from './sessionOps.js';
import { P2PTransport } from './P2PTransport.js';
import { DrawOp, encodeDrawFetch } from './drawProtocol.js';

const nowMs = () => performance.now();

/**
 * Thin client for the raw-WebSocket protocol in docs/protocol.md.
 * Events (via on/off): open, welcome, message, error, telemetry, rtt, close, reconnecting.
 *
 * Connection lifecycle: only one socket is ever live. connect() first closes and detaches any previous
 * socket, and every handler ignores events from a socket that has been replaced, so a quick
 * close/connect (React StrictMode, hot reload) or a late close event cannot open extra connections.
 * After an unexpected close it reconnects with backoff (500 ms doubling up to 5 s), a watchdog treats a
 * connection that has gone silent as dead, and the browser's 'online' event retries immediately.
 */
export class GameSocket {
  constructor({
    url = 'ws://localhost:8080/ws',
    clientName = 'web-client',
    pingIntervalMs = 2000,
    autoReconnect = true,
    deadAfterMs = pingIntervalMs * 4, // no message from the server for this long = connection is dead
    now = nowMs,
  } = {}) {
    this.url = url;
    this.clientName = clientName;
    this.pingIntervalMs = pingIntervalMs;
    this.autoReconnect = autoReconnect;
    this.deadAfterMs = deadAfterMs;
    this.now = now;
    this.lastRxAt = 0;
    this.reconnectTimer = null;

    this.ws = null;
    this.seq = 0;            // per-connection send counter, starts at 0
    this.clientId = null;
    this.closedByUser = false;
    this.retry = 0;
    this.listeners = new Map();
    this.pingTimer = null;
    this.drawContext = null;
    this.transportMode = 'websocket';
    this.p2pRoomId = null;
    this.p2p = new P2PTransport(this);
    this.stats = {
      bytesIn: 0, bytesOut: 0, msgsIn: 0, msgsOut: 0,
      srtt: null, rttvar: null, lastRtt: null,
    };
  }

  on(evt, fn) {
    if (!this.listeners.has(evt)) this.listeners.set(evt, new Set());
    this.listeners.get(evt).add(fn);
    return () => this.off(evt, fn);
  }
  off(evt, fn) { this.listeners.get(evt)?.delete(fn); }
  emit(evt, data) { this.listeners.get(evt)?.forEach((fn) => fn(data)); }

  get isOpen() { return this.ws?.readyState === WebSocket.OPEN; }

  connect() {
    this.closedByUser = false;
    clearTimeout(this.reconnectTimer);
    this.#dropSocket(); // never leave an old socket behind
    const ws = new WebSocket(this.url);
    ws.binaryType = 'arraybuffer';
    this.ws = ws;
    this.seq = 0;
    this.clientId = null;
    this.lastRxAt = this.now();
    this.#watchNetwork(true);

    // Each handler first checks that this socket is still the current one.
    ws.onopen = () => {
      if (this.ws !== ws) return;
      this.retry = 0;
      this.emit('open');
      this.sendJson(SystemOp.HELLO, { clientName: this.clientName });
    };
    ws.onmessage = (e) => {
      if (this.ws !== ws) return;
      this.lastRxAt = this.now();
      this.#onData(e.data);
    };
    ws.onerror = () => {};
    ws.onclose = (e) => {
      if (this.ws !== ws) return;
      this.#handleClosed(e.code, e.reason);
    };
  }

  /** Closes on purpose: no reconnect, and a pending reconnect is cancelled. */
  close() {
    this.closedByUser = true;
    clearTimeout(this.reconnectTimer);
    clearInterval(this.pingTimer);
    this.#watchNetwork(false);
    this.p2p.disable();
    this.ws?.close(1000); // its close event still arrives and is reported, but does not reconnect
  }

  /** Detaches and closes the current socket, if any, so that none of its events can arrive later. */
  #dropSocket() {
    clearInterval(this.pingTimer);
    const old = this.ws;
    if (!old) return;
    old.onopen = old.onmessage = old.onerror = old.onclose = null;
    this.ws = null;
    this.p2p.disable();
    try { old.close(1000); } catch { /* already closed */ }
  }

  #handleClosed(code, reason) {
    clearInterval(this.pingTimer);
    this.ws = null;
    this.p2p.disable();
    this.emit('close', { code, reason });
    if (this.autoReconnect && !this.closedByUser) this.#scheduleReconnect();
  }

  #scheduleReconnect() {
    const delay = Math.min(500 * 2 ** this.retry++, 5000);
    clearTimeout(this.reconnectTimer);
    this.reconnectTimer = setTimeout(() => this.connect(), delay);
    this.emit('reconnecting', { attempt: this.retry, delayMs: delay });
  }

  /** No data from the server for deadAfterMs (e.g. Wi-Fi dropped without a close): give up on this socket and reconnect. */
  #declareDead() {
    const ws = this.ws;
    if (!ws) return;
    ws.onopen = ws.onmessage = ws.onerror = ws.onclose = null;
    try { ws.close(); } catch { /* ignore */ }
    this.#handleClosed(4000, 'no data from server');
  }

  /** When the browser comes back online, retry at once instead of waiting out the backoff. */
  #onOnline = () => {
    if (this.closedByUser || !this.autoReconnect) return;
    if (this.ws && this.ws.readyState !== WebSocket.CLOSED) return;
    clearTimeout(this.reconnectTimer);
    this.retry = 0;
    this.connect();
  };

  #watchNetwork(on) {
    if (typeof window === 'undefined') return;
    window.removeEventListener('online', this.#onOnline);
    if (on) window.addEventListener('online', this.#onOnline);
  }

  send(opcode, payload = new Uint8Array(0), flags = 0) {
    if (!this.isOpen) return false;
    const msg = encodeMessage({
      opcode, flags, payload,
      seq: this.seq++ >>> 0,
      timestamp: Math.round(nowMs()) >>> 0,
    });
    let usedP2P = false;
    let bytesSent = msg.byteLength;
    if (this.transportMode === 'webrtc'
      && [DrawOp.STROKE_START, DrawOp.STROKE_DELTAS, DrawOp.STROKE_END, DrawOp.STROKE_UNDO, DrawOp.CANVAS_CLEAR].includes(opcode)
      && this.p2p.enabled && this.drawContext) {
      const { chain, step } = this.drawContext;
      const drawSeq = this.drawContext.seq = (this.drawContext.seq + 1) >>> 0;
      const p2pPayload = new Uint8Array(6 + payload.byteLength);
      p2pPayload[0] = chain;
      p2pPayload[1] = step;
      new DataView(p2pPayload.buffer).setUint32(2, drawSeq);
      p2pPayload.set(payload, 6);
      const p2pMessage = encodeMessage({
        opcode, flags, payload: p2pPayload,
        seq: msg.seq, timestamp: msg.timestamp,
      });
      usedP2P = this.p2p.send(p2pMessage);
      if (usedP2P) bytesSent += p2pMessage.byteLength;
    }
    // Keep the server journal authoritative for replay and reveal, even when peers receive strokes directly.
    this.ws.send(msg);
    this.stats.bytesOut += bytesSent;
    this.stats.msgsOut++;
    const transport = usedP2P ? 'webrtc' : 'websocket';
    this.emit('transport', transport);
    if ([DrawOp.STROKE_START, DrawOp.STROKE_DELTAS, DrawOp.STROKE_END, DrawOp.STROKE_UNDO, DrawOp.CANVAS_CLEAR].includes(opcode))
      this.emit('draw-transport', transport);
    return true;
  }

  sendJson(opcode, obj, flags = 0) { return this.send(opcode, encodeJson(obj), flags); }

  // --- session helpers (JSON payloads are camelCase on the server) ---
  createRoom(playerName, maxPlayers = 8, roundDurationSec = 60) {
    return this.sendJson(SessionOp.ROOM_CREATE, { playerName, maxPlayers, roundDurationSec });
  }
  joinRoom(roomId, playerName) {
    return this.sendJson(SessionOp.ROOM_JOIN, { roomId, playerName });
  }
  requestSync(roomId, playerId, lastAckSeq) {
    return this.sendJson(SessionOp.SYNC_REQUEST, { roomId, playerId, lastAckSeq });
  }
  startGame() { return this.send(SessionOp.GAME_START); }
  leaveRoom() { return this.send(SessionOp.ROOM_LEAVE); }
  /** content = text for Prompting/Guessing, '' for "done" while drawing. roundIndex guards against stale submits. */
  submit(content, roundIndex) { return this.sendJson(SessionOp.PHASE_SUBMIT, { content, roundIndex }); }
  fetchDrawing(chain, step, afterSeq) { return this.send(DrawOp.DRAW_FETCH, encodeDrawFetch(chain, step, afterSeq)); }
  requestTelemetry() { return this.send(SystemOp.TELEMETRY_REQUEST); }
  setDrawContext(chain, step, seq = 0) { this.drawContext = { chain, step, seq: seq >>> 0 }; }
  clearDrawContext() { this.drawContext = null; }
  ackDrawSeq(seq) {
    if (this.drawContext && seq > this.drawContext.seq) this.drawContext.seq = seq;
  }
  enableP2P(roomId) {
    this.p2pRoomId = roomId;
    if (this.transportMode === 'webrtc') this.p2p.enable(roomId);
    else this.p2p.disable();
  }
  disableP2P() {
    this.p2pRoomId = null;
    this.p2p.disable();
  }
  setTransportMode(mode) {
    if (mode !== 'webrtc' && mode !== 'websocket') throw new RangeError(`unsupported transport mode: ${mode}`);
    if (mode === this.transportMode) return;

    this.transportMode = mode;
    if (mode === 'webrtc' && this.p2pRoomId) this.p2p.enable(this.p2pRoomId);
    else this.p2p.disable();
    this.emit('transport-mode', mode);
  }

  #onData(data) {
    const bytes = new Uint8Array(data);
    this.stats.bytesIn += bytes.byteLength;
    this.stats.msgsIn++;
    let msg;
    try { msg = decodeMessage(bytes); } catch (err) { this.emit('error', { code: 'LOCAL_DECODE', message: err.message }); return; }

    switch (msg.opcode) {
      case SystemOp.WELCOME: {
        const w = decodeJson(msg.payload);
        this.clientId = w.clientId;
        this.#startPing();
        this.emit('welcome', w);
        break;
      }
      case SystemOp.PONG_APP:
        this.#onPong(msg.payload);
        break;
      case SystemOp.ERROR:
        this.emit('error', decodeJson(msg.payload));
        break;
      case SystemOp.TELEMETRY_REPORT:
        this.emit('telemetry', decodeJson(msg.payload));
        break;
      default:
        break;
    }
    this.emit('message', msg); // everything, including the system ones above
  }

  #startPing() {
    clearInterval(this.pingTimer);
    this.pingTimer = setInterval(() => {
      if (this.now() - this.lastRxAt > this.deadAfterMs) { this.#declareDead(); return; }
      const p = new Uint8Array(8);
      new DataView(p.buffer).setFloat64(0, nowMs());
      this.send(SystemOp.PING_APP, p);
    }, this.pingIntervalMs);
  }

  #onPong(payload) {
    if (payload.byteLength !== 8) return;
    const sent = new DataView(payload.buffer, payload.byteOffset, 8).getFloat64(0);
    const rtt = nowMs() - sent;
    const s = this.stats;
    s.lastRtt = rtt;
    if (s.srtt == null) { s.srtt = rtt; s.rttvar = rtt / 2; }   // RFC 6298
    else {
      s.rttvar = 0.75 * s.rttvar + 0.25 * Math.abs(s.srtt - rtt);
      s.srtt = 0.875 * s.srtt + 0.125 * rtt;
    }
    this.emit('rtt', { rtt, srtt: s.srtt, rttvar: s.rttvar });
  }
}
