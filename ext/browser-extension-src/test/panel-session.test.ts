import { describe, expect, it } from "bun:test";
import { PanelSession } from "../src/background/panel-session";
import { registeredHosts } from "../src/background/remote-relay";
import type { NativeRelayEvent } from "../src/background/native-relay";
import type { RelayHostEndpoint } from "../src/shared/protocol";

const local: RelayHostEndpoint = {
  id: "daemon", hostType: "host", label: "Local", url: "http://127.0.0.1:1234", token: "", capabilities: []
};
const native: RelayHostEndpoint = { ...local, id: "native:local", hostType: "native" };
const snap = (id: string, seq = 0) => ({ session: { id, projectPath: "C:\\project" }, seq });
const event = (sessionId: string, seq: number): NativeRelayEvent =>
  ({ t: "relayEvent", eventType: "snapshot", sessionId, payload: snap(sessionId, seq), timestampUtc: "", seq });
const relayed = (sessionId: string, seq: number) =>
  ({ t: "relay:frame", hostId: native.id, sessionId, frame: { seq, t: "snapshot", payload: snap(sessionId, seq), ts: "" } });

class Socket {
  static opened: Socket[] = [];
  closed = false;
  onclose?: () => void;
  onmessage?: (ev: { data: string }) => void;
  constructor(readonly url: string, readonly protocols: string[]) { Socket.opened.push(this); }
  emit(seq: number) { this.onmessage?.({ data: JSON.stringify({ t: "status", seq }) }); }
  close() { this.closed = true; this.onclose?.(); }
}

async function withSockets(run: () => Promise<void>) {
  const original = globalThis.WebSocket;
  Socket.opened.length = 0;
  globalThis.WebSocket = Socket as unknown as typeof WebSocket;
  try { await run(); } finally { globalThis.WebSocket = original; }
}

// PanelSession only schedules reconnects through setTimeout, so capture the timer instead of waiting 2.5s.
async function withTimers(run: (flush: () => void) => Promise<void>) {
  const originalSet = globalThis.setTimeout, originalClear = globalThis.clearTimeout;
  const scheduled: { fn: () => void; cleared: boolean }[] = [];
  globalThis.setTimeout = ((fn: () => void) => {
    const entry = { fn, cleared: false };
    scheduled.push(entry);
    return entry as unknown as ReturnType<typeof setTimeout>;
  }) as unknown as typeof setTimeout;
  globalThis.clearTimeout = ((handle: unknown) => {
    if (handle && typeof handle === "object" && "cleared" in handle) (handle as { cleared: boolean }).cleared = true;
  }) as unknown as typeof clearTimeout;
  const flush = () => { for (const entry of scheduled.splice(0)) if (!entry.cleared) entry.fn(); };
  try { await run(flush); } finally { globalThis.setTimeout = originalSet; globalThis.clearTimeout = originalClear; }
}

describe("extension document session streams", () => {
  it("isolates side panel and full tab and follows a fork without forwarding stale frames", () => withSockets(async () => {
    const left: unknown[] = [], right: unknown[] = [];
    const sidebar = new PanelSession(m => left.push(m), () => {});
    const tab = new PanelSession(m => right.push(m), () => {});
    for (const view of [sidebar, tab]) view.select(local.id);
    await sidebar.open(local, async () => ({ ...snap("s1", 20), epoch: "loaded-1" }), "s1");
    await tab.open(local, async () => snap("s2"));
    const [a, b] = Socket.opened;
    expect(a.url).toContain("/s1/events?lastSeq=20&epoch=loaded-1");
    await sidebar.open(local, async () => snap("fork"));
    expect(a.closed).toBe(true);
    a.emit(21);
    b.emit(7);
    Socket.opened[2].emit(1);
    expect(left).toEqual([{ t: "relay:frame", hostId: "daemon", sessionId: "fork", frame: { t: "status", seq: 1 } }]);
    expect(right).toEqual([{ t: "relay:frame", hostId: "daemon", sessionId: "s2", frame: { t: "status", seq: 7 } }]);
    sidebar.dispose();
    expect(Socket.opened[2].closed).toBe(true);
    expect(b.closed).toBe(false);
    tab.dispose();
    expect(b.closed).toBe(true);
  }));

  it("rejects late opens after A → B → A and never shares stream cursors across hosts", () => withSockets(async () => {
    const view = new PanelSession(() => {}, () => {});
    view.select(local.id);
    let done!: (value: ReturnType<typeof snap>) => void;
    const late = view.open(local, () => new Promise(resolve => { done = resolve; }), "s1");
    const second = { ...local, id: "daemon-2", url: "http://127.0.0.1:5678" };
    view.select(second.id);
    await view.open(second, async () => snap("s1", 44));
    view.select(local.id);
    await view.open(local, async () => snap("s1"));
    done(snap("s1", 78));
    await expect(late).rejects.toThrow(/切换/);
    expect(Socket.opened.length).toBe(2);
    expect(Socket.opened[1].url).toBe("ws://127.0.0.1:1234/api/sessions/s1/events");
    view.dispose();
  }));

  it("forwards native snapshots before HTTP completes and releases switched and abandoned subscriptions", async () => {
    const frames: unknown[] = [], closed: string[] = [];
    const view = new PanelSession(m => frames.push(m), id => closed.push(id));
    view.select(native.id);
    const loading = view.open(native, async () => snap("a", 8));
    const early = event("a", 9);
    view.nativeFrame(early);
    await loading;
    expect(frames).toEqual([relayed("a", 9)]);
    await view.open(native, async () => snap("b"));
    view.nativeFrame(early);
    expect(frames).toEqual([relayed("a", 9)]);
    const late = view.open(native, async () => snap("c"));
    view.dispose();
    await expect(late).rejects.toThrow(/切换/);
    expect(closed).toEqual(["a", "b", "c"]);
  });

  it("keeps native early frames with the document that opened the session", async () => {
    const sidebarFrames: unknown[] = [], tabFrames: unknown[] = [], otherFrames: unknown[] = [];
    const sidebar = new PanelSession(m => sidebarFrames.push(m), () => {});
    const tab = new PanelSession(m => tabFrames.push(m), () => {});
    const other = new PanelSession(m => otherFrames.push(m), () => {});
    for (const view of [sidebar, tab, other]) view.select(native.id);
    const opening = sidebar.open(native, async () => snap("a", 8));
    const openingOther = other.open(native, async () => snap("b", 1));
    const earlyA = event("a", 9), earlyB = event("b", 2);
    for (const view of [sidebar, tab, other]) { view.nativeFrame(earlyA); view.nativeFrame(earlyB); }
    await Promise.all([opening, openingOther]);
    expect(sidebarFrames).toEqual([relayed("a", 9)]);
    expect(otherFrames).toEqual([relayed("b", 2)]);
    expect(tabFrames).toEqual([]);
    // After the open settles, only the subscribed session keeps streaming.
    for (const view of [sidebar, tab, other]) { view.nativeFrame(earlyA); view.nativeFrame(earlyB); }
    expect(sidebarFrames).toEqual([relayed("a", 9), relayed("a", 9)]);
    expect(otherFrames).toEqual([relayed("b", 2), relayed("b", 2)]);
    expect(tabFrames).toEqual([]);
  });

  it("filters native early frames by expected id and drops the buffer when the open fails", async () => {
    const frames: unknown[] = [], closed: string[] = [];
    const view = new PanelSession(m => frames.push(m), id => closed.push(id));
    view.select(native.id);
    const opening = view.open(native, async () => snap("a"), "a");
    view.nativeFrame(event("b", 3));
    view.nativeFrame(event("a", 4));
    await opening;
    expect(frames).toEqual([relayed("a", 4)]);
    const failed = view.open(native, async () => ({ ok: false, error: "创建失败", session: { id: "c" } }));
    view.nativeFrame(event("c", 5));
    await expect(failed).rejects.toThrow("创建失败");
    expect(frames).toEqual([relayed("a", 4)]);
    expect(closed).toEqual(["a", "c"]);
    const mismatch = view.open(native, async () => snap("z"), "a");
    view.nativeFrame(event("z", 6));
    await expect(mismatch).rejects.toThrow(/无效会话/);
    expect(frames).toEqual([relayed("a", 4)]);
    expect(closed).toEqual(["a", "c", "z"]);
  });

  it("releases the kept stream when re-opening the same id fails", () => withSockets(async () => {
    const view = new PanelSession(() => {}, () => {});
    view.select(local.id);
    await view.open(local, async () => snap("a"));
    const first = Socket.opened[0];
    await expect(view.open(local, async () => ({ ok: false, error: "会话不存在" }), "a")).rejects.toThrow("会话不存在");
    expect(first.closed).toBe(true);
    expect(view.sessionId).toBeNull();
    await view.open(local, async () => snap("a"));
    const second = Socket.opened[1];
    await expect(view.open(local, () => Promise.reject(new Error("宿主超时")), "a")).rejects.toThrow("宿主超时");
    expect(second.closed).toBe(true);
    expect(view.sessionId).toBeNull();
    expect(Socket.opened.length).toBe(2);
    // A failed switch releases the previous stream too.
    await view.open(local, async () => snap("a"));
    const third = Socket.opened[2];
    await expect(view.open(local, async () => ({ ok: false, error: "无此会话" }), "b")).rejects.toThrow("无此会话");
    expect(third.closed).toBe(true);
    expect(view.sessionId).toBeNull();
    expect(view.projectPath).toBeNull();
    expect(Socket.opened.length).toBe(3);
  }));

  it("closes the native session when re-opening the same id fails", async () => {
    const closed: string[] = [];
    const view = new PanelSession(() => {}, id => closed.push(id));
    view.select(native.id);
    await view.open(native, async () => snap("a"));
    await expect(view.open(native, () => Promise.reject(new Error("宿主离线")), "a")).rejects.toThrow("宿主离线");
    expect(closed).toEqual(["a"]);
    expect(view.sessionId).toBeNull();
  });

  it("keeps the same local host across registry rotation without using the previous port, token or cursor", () => withSockets(() => withTimers(async flush => {
    const original = { ...local, hostId: 'host-1-1234', port: 1234, token: 'first' };
    const next = { ...original, hostId: 'host-2-2345', port: 2345, token: 'second' };
    const [a] = await registeredHosts('data-a', [original]);
    const [b, legacy] = await registeredHosts('data-a', [next, original]);
    const [other] = await registeredHosts('data-b', [next]);
    expect(a.id).toBe(b.id);
    expect(a.id).not.toBe(other.id);
    expect(legacy.id).toBe(original.hostId);
    const messages: unknown[] = [];
    const view = new PanelSession(m => messages.push(m), () => {});
    view.select(a.id);
    await view.open(a, async () => ({ ...snap('s', 42), epoch: 'old' }));
    view.refreshLocalEndpoint(a);
    expect(Socket.opened.length).toBe(1);
    const previous = Socket.opened[0];
    previous.close();
    view.refreshLocalEndpoint(undefined);
    view.refreshLocalEndpoint(other);
    flush();
    expect(Socket.opened.length).toBe(1);
    view.refreshLocalEndpoint(b);
    flush();
    expect(Socket.opened.length).toBe(2);
    expect(Socket.opened[1].url).toBe('ws://127.0.0.1:2345/api/sessions/s/events');
    expect(Socket.opened[1].protocols).toEqual(['fufucode', 'second']);
    previous.emit(99);
    expect(messages).toEqual([]);
    Socket.opened[1].emit(1);
    expect(messages.length).toBe(1);
    view.refreshLocalEndpoint({ ...b, token: 'third' });
    expect(Socket.opened[1].closed).toBe(true);
    expect(Socket.opened[2].protocols).toEqual(['fufucode', 'third']);
    view.dispose();
    view.refreshLocalEndpoint(b);
    flush();
    expect(Socket.opened.length).toBe(3);
  })));

  it("reconnects from the last cursor and stops after release or a failed re-open", () => withSockets(() => withTimers(async flush => {
    const view = new PanelSession(() => {}, () => {});
    view.select(local.id);
    await view.open(local, async () => ({ ...snap("a", 5), epoch: "loaded-1" }));
    const first = Socket.opened[0];
    first.emit(9);
    first.close();
    flush();
    expect(Socket.opened.length).toBe(2);
    expect(Socket.opened[1].url).toBe("ws://127.0.0.1:1234/api/sessions/a/events?lastSeq=9&epoch=loaded-1");
    Socket.opened[1].close();
    await expect(view.open(local, async () => ({ ok: false, error: "会话不存在" }), "a")).rejects.toThrow("会话不存在");
    flush();
    expect(Socket.opened.length).toBe(2);
    expect(view.sessionId).toBeNull();
    // Releasing through a host switch cancels a scheduled reconnect as well.
    await view.open(local, async () => snap("a"));
    Socket.opened[2].close();
    view.select(local.id);
    flush();
    expect(Socket.opened.length).toBe(3);
  })));
});
