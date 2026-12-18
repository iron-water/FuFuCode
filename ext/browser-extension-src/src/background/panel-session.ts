import type { RelayHostEndpoint } from "../shared/protocol";
import { toWebSocketUrl } from "./remote-relay";
import type { NativeRelayEvent } from "./native-relay";

type Snapshot = { epoch?: string; session?: { id?: string; projectPath?: string }; seq?: number; error?: string; ok?: boolean };
type PendingOpen = { native: boolean; expectedId: string | null; frames: NativeRelayEvent[] };

// A native host publishes create/fork frames before it answers the request, so they belong to that request only.
// The cap mirrors the WEB client's own wait buffer: a slow response must not grow it without bound.
const MAX_EARLY_FRAMES = 512;

// Lifetime is one extension document. A full tab and a sidebar may display different sessions.
export class PanelSession {
  hostId: string | null = null;
  sessionId: string | null = null;
  projectPath: string | null = null;
  private generation = 0;
  private disposed = false;
  private socket: WebSocket | null = null;
  private endpoint: RelayHostEndpoint | null = null;
  private reconnect?: ReturnType<typeof setTimeout>;
  private native = false;
  private pending: PendingOpen | null = null;

  constructor(private post: (message: unknown) => void, private closeNative: (sid: string) => void) {}

  select(hostId: string | null) {
    this.generation++;
    this.release();
    this.hostId = hostId;
  }

  dispose() {
    this.disposed = true;
    this.select(null);
  }

  private release() {
    const previous = this.sessionId;
    this.sessionId = this.projectPath = null;
    this.pending = null;
    if (this.native && previous) this.closeNative(previous);
    this.native = false;
    this.endpoint = null;
    this.closeSocket();
  }

  private closeSocket() {
    clearTimeout(this.reconnect);
    this.reconnect = undefined;
    const ws = this.socket;
    this.socket = null;
    ws?.close();
  }

  async open(host: RelayHostEndpoint, load: () => Promise<Snapshot>, expectedId?: string) {
    if (this.disposed || this.hostId !== host.id) throw new Error("会话宿主已切换");
    const version = ++this.generation;
    // Re-opening the same id keeps its stream alive until the host confirms the session again.
    if (!expectedId || expectedId !== this.sessionId) this.release();
    const pending: PendingOpen = { native: host.hostType === "native", expectedId: expectedId ?? null, frames: [] };
    this.pending = pending;
    let snap: Snapshot;
    try {
      snap = await load();
    } catch (error) {
      if (this.pending === pending) this.pending = null;
      // A failed open must not leave the stream, the native session or a pending reconnect behind.
      if (version === this.generation) this.release();
      throw error;
    }
    if (this.pending === pending) this.pending = null;
    const id = snap?.session?.id;
    if (version !== this.generation || snap?.ok === false || !id || (expectedId && id !== expectedId)) {
      // The host may still have created a session for a request that can no longer be honoured.
      if (host.hostType === "native" && id && id !== this.sessionId) this.closeNative(id);
      if (version === this.generation) this.release();
      throw new Error(snap?.error || (version !== this.generation ? "会话已切换" : "宿主返回了无效会话"));
    }
    this.sessionId = id;
    this.projectPath = snap.session?.projectPath ?? null;
    this.native = host.hostType === "native";
    // Hand the buffered first frames to the WEB before the open response returns; it applies them after its snapshot.
    if (this.native) {
      for (const ev of pending.frames) if (ev.sessionId === id) this.postNative(ev);
    } else if (!this.socket) {
      this.connect(host, id, snap.seq, snap.epoch);
    }
    return snap;
  }

  nativeFrame(ev: NativeRelayEvent) {
    // Native Messaging can send the first frame before the open/create response.
    if (this.hostId !== "native:local") return;
    if (this.sessionId) {
      if (this.sessionId === ev.sessionId) this.postNative(ev);
      return;
    }
    const pending = this.pending;
    if (!pending?.native || (pending.expectedId && pending.expectedId !== ev.sessionId)) return;
    if (pending.frames.length >= MAX_EARLY_FRAMES) pending.frames.shift();
    pending.frames.push(ev);
  }

  private postNative(ev: NativeRelayEvent) {
    this.post({ t: "relay:frame", hostId: this.hostId, sessionId: ev.sessionId,
      frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc } });
  }

  refreshLocalEndpoint(host?: RelayHostEndpoint) {
    const previous = this.endpoint;
    if (previous?.hostType !== "host" || !this.sessionId) return;
    if (host?.hostType !== "host" || host.id !== this.hostId) {
      this.closeSocket();
      return;
    }
    if ((this.socket || this.reconnect) && previous.url === host.url && previous.token === host.token &&
        previous.hostId === host.hostId && previous.startedAtUtc === host.startedAtUtc) return;
    this.closeSocket();
    // The previous gateway's cursor is meaningless on the replacement. Request a full snapshot.
    this.connect(host, this.sessionId);
  }

  private connect(host: RelayHostEndpoint, sessionId: string, lastSeq?: number, epoch?: string) {
    if (this.disposed || this.sessionId !== sessionId || this.hostId !== host.id) return;
    clearTimeout(this.reconnect);
    this.reconnect = undefined;
    this.endpoint = host;
    const url = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sessionId)}/events`));
    if (lastSeq && lastSeq > 0) {
      url.searchParams.set("lastSeq", String(lastSeq));
      if (epoch) url.searchParams.set("epoch", epoch);
    }
    const socket = new WebSocket(url.toString(), host.token ? ["fufucode", host.token] : ["fufucode"]);
    this.socket = socket;
    socket.onmessage = event => {
      if (this.socket !== socket) return;
      const frame = JSON.parse(String(event.data));
      const seq = frame.seq ?? (frame.t === "snapshot" ? frame.payload?.seq : undefined);
      if (frame.t === "snapshot" && frame.payload?.epoch && frame.payload.epoch !== epoch) {
        epoch = frame.payload.epoch;
        lastSeq = undefined;
      }
      if (typeof seq === "number") lastSeq = Math.max(lastSeq ?? 0, seq);
      this.post({ t: "relay:frame", hostId: host.id, sessionId, frame });
    };
    socket.onclose = () => {
      if (this.socket !== socket) return;
      this.socket = null;
      this.reconnect = setTimeout(() => this.connect(host, sessionId, lastSeq, epoch), 2500);
    };
  }
}
