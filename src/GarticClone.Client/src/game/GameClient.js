import { decodeJson } from '@shared/protocol.js';
import { SessionOp } from '../net/sessionOps.js';
import {
  DrawOp, isDrawOp, decodeBroadcast, decodeDump, decodeJournalEntry, base64ToBytes,
} from '../net/drawProtocol.js';
import { DrawStore } from '../net/drawStore.js';
import { DrawCompressor } from '../net/compression.js';

const STORAGE_KEY = 'b2b.session';

const INITIAL = {
  conn: 'connecting',      // connecting | ready | closed
  syncing: false,          // waiting for SYNC_SNAPSHOT after (re)connect
  clientId: null,
  playerId: null,
  name: '',
  roomId: null,
  phase: 'Home',           // Home | Lobby | Prompting | Drawing | Guessing | Reveal
  roundIndex: 0,
  players: [],
  seatOrder: [],
  assignment: null,        // RoundAssignment for the current step
  deadlineAt: null,        // Date.now()-based ms
  submitted: false,
  result: null,            // GameResult (Reveal)
  streamingEnabled: true,  // false once the server reports no drawing module
  notices: [],
};

function defaultStorage() {
  try { return globalThis.sessionStorage ?? null; } catch { return null; }
}

/**
 * Owns all game state. Components read it with useGame() and call the action methods.
 * Never touches the DOM, so it can be driven by a fake socket in tests.
 */
export class GameClient {
  #state = { ...INITIAL };
  #listeners = new Set();
  #session = null;          // { roomId, playerId, name } persisted for rejoin
  #pendingDeltas = null;    // own-journal catch-up from SYNC_SNAPSHOT, applied once the assignment is known
  #syncSubmitted = null;
  #noticeId = 0;
  #lastNotice = { text: '', at: 0 };
  #peerStatus = new Map();  // playerId -> last PLAYER_STATUS shown, so a repeated status is not announced twice

  constructor({ socket, store = new DrawStore(), storage = defaultStorage(), now = () => Date.now() }) {
    this.socket = socket;
    this.store = store;
    this.storage = storage;
    this.now = now;
    this.compressor = new DrawCompressor(); // optional Deflate for stroke batches (toggled from the board)
    this.#session = this.#loadSession();
    if (this.#session) this.#state = { ...this.#state, name: this.#session.name ?? '' };

    socket.on('open', () => this.#set({ conn: 'connecting' }));
    socket.on('welcome', (w) => this.#onWelcome(w));
    socket.on('close', () => this.#set({ conn: 'closed' }));
    socket.on('error', (e) => this.#onError(e));
    socket.on('message', (m) => this.#onMessage(m));
  }

  // ---- store API for React (useSyncExternalStore) ----
  subscribe = (fn) => { this.#listeners.add(fn); return () => this.#listeners.delete(fn); };
  getSnapshot = () => this.#state;

  connect() { this.socket.connect(); }
  disconnect() { this.socket.close(); }

  // ---- actions ----
  createRoom(name) {
    this.#set({ name });
    this.socket.createRoom(name);
  }
  joinRoom(code, name) {
    this.#set({ name });
    this.socket.joinRoom(code.trim().toUpperCase(), name);
  }
  startGame() { this.socket.startGame(); }
  leaveRoom() {
    this.socket.leaveRoom();
    this.socket.disableP2P();
    this.socket.clearDrawContext();
    this.#resetToHome();
  }
  /** Submit text (Prompting/Guessing) or "done" (Drawing, text = ''). */
  submit(text = '') {
    const s = this.#state;
    if (!s.assignment || s.submitted) return false;
    const ok = this.socket.submit(text, s.roundIndex);
    if (ok) this.#set({ submitted: true });
    return ok;
  }
  sendDraw(opcode, payload) {
    if (!this.#state.streamingEnabled) return false;
    const { payload: body, flags } = this.compressor.encode(opcode, payload);
    return this.socket.send(opcode, body, flags);
  }
  /** Fetch a drawing we are missing (own drawings, or gaps) once per (chain, step). */
  ensureDrawing(chain, step, lastSeq) {
    const after = this.store.needsFetch(chain, step, lastSeq);
    if (after === null) return;
    if (this.socket.fetchDrawing(chain, step, after)) this.store.markFetched(chain, step);
  }
  dismissNotice(id) { this.#set({ notices: this.#state.notices.filter((n) => n.id !== id) }); }

  // ---- internals ----
  #set(patch) {
    this.#state = { ...this.#state, ...patch };
    this.#listeners.forEach((fn) => fn());
  }

  notify(text) {
    // The same message twice within 1.5 s is shown once.
    const at = this.now();
    if (text === this.#lastNotice.text && at - this.#lastNotice.at < 1500) return;
    this.#lastNotice = { text, at };
    const notices = [...this.#state.notices, { id: ++this.#noticeId, text }].slice(-3);
    this.#set({ notices });
  }

  #loadSession() {
    try { return JSON.parse(this.storage?.getItem(STORAGE_KEY) ?? 'null'); } catch { return null; }
  }
  #saveSession() {
    const { roomId, playerId, name } = this.#state;
    this.#session = roomId && playerId ? { roomId, playerId, name } : null;
    try {
      if (this.#session) this.storage?.setItem(STORAGE_KEY, JSON.stringify(this.#session));
      else this.storage?.removeItem(STORAGE_KEY);
    } catch { /* storage may be unavailable */ }
  }
  #resetToHome(message) {
    this.socket.disableP2P();
    this.socket.clearDrawContext();
    this.store.clearAll();
    this.#pendingDeltas = null;
    this.#peerStatus.clear();
    this.#set({ ...INITIAL, conn: this.#state.conn, clientId: this.#state.clientId, name: this.#state.name, streamingEnabled: this.#state.streamingEnabled, notices: this.#state.notices });
    this.#saveSession();
    if (message) this.notify(message);
  }

  /** A lower round index is stale, unless it starts a new game (Prompting from Home/Lobby/Reveal) or is a Lobby reset. */
  #isStale(phase, roundIndex) {
    const s = this.#state;
    if (roundIndex >= s.roundIndex || phase === 'Lobby') return false;
    if (phase === 'Prompting' && (s.phase === 'Home' || s.phase === 'Lobby' || s.phase === 'Reveal')) return false;
    return true;
  }

  /** Patch for a (possibly new) phase; resets per-step state when the step changes. */
  #phasePatch(phase, roundIndex) {
    const s = this.#state;
    if (phase === s.phase && roundIndex === s.roundIndex) return {};
    const patch = { phase, roundIndex, assignment: null, submitted: false };
    if (phase === 'Prompting' || phase === 'Lobby') {
      patch.result = null;           // new game
      this.store.clearAll();
    }
    if (phase === 'Reveal' || phase === 'Lobby') patch.deadlineAt = null;
    return patch;
  }

  #onWelcome(w) {
    this.#set({ conn: 'ready', clientId: w.clientId });
    // P2P is enabled after SYNC_SNAPSHOT (see #onSnapshot): until then the server does not know this session is in the room.
    if (this.#session) this.#requestSync();
  }

  #requestSync() {
    const s = this.#session;
    const a = this.#state.assignment;
    const ack = a && a.kind === 'Drawing' ? this.store.ackSeq(a.chainId, a.step) : 0;
    this.#set({ syncing: true, roomId: s.roomId, playerId: s.playerId });
    this.socket.requestSync(s.roomId, s.playerId, ack);
  }

  #onError(e) {
    switch (e.code) {
      case 'LOCAL_DECODE':
        console.warn('decode error', e.message);
        return;
      case 'SYNC_FAILED':
      case 'INVALID_SYNC':
        this.#resetToHome('Could not rejoin your room.');
        return;
      case 'UNKNOWN_OPCODE':
        if (/^(unknown\(0x1[0-9a-f]\)|draw\.)/i.test(e.message ?? '')) {
          if (this.#state.streamingEnabled) {
            this.#set({ streamingEnabled: false });
            this.notify('The server has no drawing module yet, so strokes are not shared.');
          }
          return;
        }
        break;
      default:
        break;
    }
    this.notify(`${e.code}: ${e.message}`);
  }

  #onMessage(m) {
    try {
      if (isDrawOp(m.opcode)) return this.#onDraw(m);
      switch (m.opcode) {
        case SessionOp.ROOM_STATE: return this.#onRoomState(decodeJson(m.payload));
        case SessionOp.PHASE_CHANGED: return this.#onPhaseChanged(decodeJson(m.payload));
        case SessionOp.ROUND_ASSIGNMENT: return this.#onAssignment(decodeJson(m.payload));
        case SessionOp.GAME_RESULT: return this.#onResult(decodeJson(m.payload));
        case SessionOp.SYNC_SNAPSHOT: return this.#onSnapshot(decodeJson(m.payload));
        case SessionOp.PLAYER_STATUS: return this.#onPlayerStatus(decodeJson(m.payload));
        default: return undefined;
      }
    } catch (err) {
      console.warn('failed to handle message', m.opcode, err);
      return undefined;
    }
  }

  #onRoomState(r) {
    if (r.roomId) this.socket.enableP2P(r.roomId);
    const stale = this.#isStale(r.phase, r.roundIndex);
    const patch = {
      roomId: r.roomId, playerId: r.yourPlayerId, players: r.players, seatOrder: r.seatOrder ?? [],
      ...(stale ? {} : this.#phasePatch(r.phase, r.roundIndex)),
    };
    this.#set(patch);
    this.#saveSession();
  }

  #onPhaseChanged(p) {
    if (this.#isStale(p.phase, p.roundIndex)) return;
    const patch = this.#phasePatch(p.phase, p.roundIndex);
    if (p.remainingSec) patch.deadlineAt = this.now() + p.remainingSec * 1000;
    this.#set(patch);
  }

  #onAssignment(a) {
    if (a.roundIndex < this.#state.roundIndex) return;
    const submitted = this.#syncSubmitted ?? false;
    this.#syncSubmitted = null;
    this.#set({
      ...this.#phasePatch(a.kind, a.roundIndex),
      assignment: a,
      phase: a.kind,
      roundIndex: a.roundIndex,
      submitted,
      deadlineAt: this.now() + a.remainingSec * 1000,
    });
    if (a.kind === 'Drawing') this.socket.setDrawContext(a.chainId, a.step, a.currentDrawSeq ?? 0);
    else this.socket.clearDrawContext();
    if (this.#pendingDeltas && a.kind === 'Drawing') {
      this.store.addMany(a.chainId, a.step, this.#pendingDeltas);
    }
    this.#pendingDeltas = null;
    if (a.input.type === 'strokes') this.ensureDrawing(a.chainId, a.input.sourceStep, a.input.lastSeq);
  }

  #onResult(r) {
    this.#set({ result: r });
    for (const chain of r.chains) {
      for (const st of chain.steps) {
        if (st.kind === 'Drawing' && !st.carriedForward && st.lastSeq > 0) this.ensureDrawing(chain.chainId, st.step, st.lastSeq);
      }
    }
  }

  #onSnapshot(s) {
    const me = s.players.find((p) => p.playerId === this.#state.playerId);
    this.#syncSubmitted = me?.hasSubmitted ?? false;
    this.#pendingDeltas = s.phase === 'Drawing'
      ? s.missedDeltas.map((d) => decodeJournalEntry(d.seq, base64ToBytes(d.payloadBase64)))
      : null;
    this.#set({ syncing: false, roomId: s.roomId, players: s.players, ...this.#phasePatch(s.phase, s.roundIndex) });
    this.#saveSession();
    this.socket.enableP2P(s.roomId);
    this.notify('Reconnected');
  }

  #onPlayerStatus(p) {
    const text = {
      DISCONNECTED: `${p.playerName} disconnected`,
      RECONNECTED: `${p.playerName} reconnected`,
      EVICTED: `${p.playerName} was removed (timed out)`,
      LEFT: `${p.playerName} left`,
    }[p.status];
    if (!text) return;
    if (this.#peerStatus.get(p.playerId) === p.status) return; // same status again for the same player
    this.#peerStatus.set(p.playerId, p.status);
    this.notify(text);
  }

  #onDraw(m) {
    if (m.opcode === DrawOp.DRAW_DUMP) {
      const d = decodeDump(m.payload);
      this.store.addMany(d.chain, d.step, d.items);
      return;
    }
    const msg = decodeBroadcast(m.opcode, m.payload, m.flags);
    if (msg.type === 'ack') {
      const a = this.#state.assignment;
      if (a && a.kind === 'Drawing') {
        this.store.ack(a.chainId, a.step, msg.seq);
        this.socket.ackDrawSeq(msg.seq);
      }
      return;
    }
    this.store.add(msg.chain, msg.step, msg);
  }
}
