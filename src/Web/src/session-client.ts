import type { WorkspaceTreeDto } from "./protocol";
import { applyFrame, type RelayMessage } from "./session-events";
import type { PanelSnapshot } from "./session-protocol";
import type { WebApi } from "./platform";
import { checkResult, fields, initialSessionId, normalizeSnapshot, prependHistory, replaceSnapshot, strings, text } from "./session-protocol";

type SessionApi = Pick<WebApi, "workspaceTree" | "getModels" | "openSession" | "getSnapshot" | "getEntries">;

export interface SessionPanelState {
  hostId: string | null;
  tree: WorkspaceTreeDto | null;
  snapshot: PanelSnapshot | null;
  models: { provider: string; id: string; label: string }[];
  thinkingLevels: string[];
  error: string | null;
}

export const emptyPanel: SessionPanelState = {
  hostId: null, tree: null, snapshot: null, error: null, models: [], thinkingLevels: ["off", "low", "medium", "high", "xhigh", "max"]
};

// One owner for HTTP results and port events. Switching A → B → A must invalidate both previous visits.
export class SessionClient {
  private state = emptyPanel;
  private generation = 0;
  private waiting: RelayMessage[] | null = null;
  private metaVersion = 0;
  private pendingChanges = new Set<Promise<boolean>>();
  private sending = false;

  constructor(private api: SessionApi, private publish: (state: SessionPanelState) => void,
    private restoreDraft: (text: string) => void, private resetInputs: () => void) {}

  private update(changes: Partial<SessionPanelState>) {
    this.state = { ...this.state, ...changes };
    this.publish(this.state);
  }

  invalidate() {
    this.generation++;
    this.waiting = null;
    this.pendingChanges.clear();
    this.sending = false;
  }

  private reset(hostId: string | null, tree: WorkspaceTreeDto | null) {
    this.invalidate();
    this.resetInputs();
    this.update({ ...emptyPanel, hostId, tree });
  }

  private fail(error: unknown) {
    this.update({ error: error instanceof Error ? error.message : String(error) });
  }

  async run<T>(load: () => Promise<T>, done: (result: T) => void | Promise<void>) {
    const generation = this.generation;
    try {
      const result = await load();
      if (generation === this.generation) await done(result);
    } catch (error) {
      if (generation === this.generation) this.fail(error);
    }
  }

  async connect<T extends { selectedHostId: string | null; activeSessionId?: string | null }>(load: () => Promise<T>, init?: (res: T) => void) {
    this.reset(null, null);
    await this.run(load, async res => {
      if (!res) throw new Error("扩展后台未响应");
      const hostId = res.selectedHostId;
      this.update({ hostId });
      init?.(res);
      if (!hostId) return;
      await this.readTree(tree => {
        const id = initialSessionId(tree, res.activeSessionId);
        if (id) return this.open(() => this.api.openSession(id), id);
        this.readModels("");
      });
    });
  }

  private readTree(ready?: (tree: WorkspaceTreeDto) => void | Promise<void>) {
    const version = ++this.metaVersion;
    return this.run(() => this.api.workspaceTree(), raw => {
      if (version !== this.metaVersion) return;
      const result = checkResult(raw);
      if (!Array.isArray(result.projects) || !result.projects.every(p => Array.isArray(p?.sessions))) throw new Error("宿主返回的会话树无效");
      const tree = raw as WorkspaceTreeDto;
      this.update({ tree });
      return ready?.(tree);
    });
  }

  private readModels(id: string) {
    void this.run(() => this.api.getModels(id), raw => {
      const result = checkResult(raw);
      const models = Array.isArray(result.models) ? result.models.flatMap(m => {
        const { id, provider, label } = fields(m);
        return typeof id === "string" && typeof provider === "string" ? [{ id, provider, label: text(label) || id }] : [];
      }) : [];
      this.update({ models, thinkingLevels: strings(result.thinkingLevels) ?? emptyPanel.thinkingLevels });
    });
  }

  async open(load: () => Promise<unknown>, expectedId?: string, opened?: () => void) {
    const { hostId, tree } = this.state;
    if (!hostId) return this.fail("请先连接宿主");
    this.reset(hostId, tree);
    const buffered: RelayMessage[] = [];
    this.waiting = buffered;
    await this.run(load, raw => {
      const snapshot = normalizeSnapshot(raw, expectedId);
      this.waiting = null;
      this.update({ snapshot });
      opened?.();
      this.readModels(snapshot.session.id);
      if (!expectedId) void this.readTree();
      for (const frame of buffered) this.receive(frame);
    });
    if (this.waiting === buffered) this.waiting = null;
  }

  receive(message: RelayMessage) {
    const { hostId, snapshot } = this.state;
    if (!hostId || hostId !== message.hostId) return;
    if (this.waiting) {
      if (this.waiting.length >= 512) this.waiting.shift();
      this.waiting.push(message);
      return;
    }
    if (!snapshot) return;
    try {
      const next = applyFrame(hostId, snapshot, message);
      if (!next) return;
      this.update({ snapshot: next.snapshot, error: next.error === undefined ? this.state.error : next.error });
      if (next.restore?.length) this.restoreDraft(next.restore.join("\n"));
      if (next.refresh) this.refresh();
    } catch (error) { this.fail(error); }
  }

  refresh() {
    const id = this.state.snapshot?.session.id;
    if (!id) return;
    // Reading a finished turn must not change the active target saved by another document.
    void this.run(() => this.api.getSnapshot(id), raw => {
      const current = this.state.snapshot;
      if (!current) return;
      const snapshot = replaceSnapshot(current, normalizeSnapshot(raw, id));
      if (snapshot !== current) this.update({ snapshot });
    });
    void this.readTree();
  }

  earlier() {
    const current = this.state.snapshot, before = current?.entries[0]?.id;
    if (!current?.hasMoreEntries || !before) return;
    return this.run(() => this.api.getEntries(current.session.id, before, 30), raw => {
      const { snapshot } = this.state;
      if (snapshot) this.update({ snapshot: prependHistory(snapshot, before, raw) });
    });
  }

  async change(id: string, load: () => Promise<unknown>, rename = false) {
    let applied = false;
    const change = this.run(load, raw => {
      const incoming = normalizeSnapshot(raw, id);
      const { snapshot } = this.state;
      if (snapshot?.session.id === id) {
        this.update({ snapshot: replaceSnapshot(snapshot, incoming) });
        applied = !snapshot.epoch || !incoming.epoch || snapshot.epoch === incoming.epoch;
      }
      if (rename) void this.readTree();
    }).then(() => applied);
    if (id === this.state.snapshot?.session.id) this.pendingChanges.add(change);
    try { await change; } finally { this.pendingChanges.delete(change); }
  }

  // The host broadcasts a new mode before it releases its settings lock. Wait for the RPC acknowledgement.
  async send(load: () => Promise<unknown>, done: (result: unknown) => void, immediate: boolean) {
    const generation = this.generation, epoch = this.state.snapshot?.epoch;
    if (this.sending || !this.state.snapshot) return;
    this.sending = true;
    try {
      while (this.pendingChanges.size) {
        const results = await Promise.all(this.pendingChanges);
        if (generation !== this.generation || results.includes(false)) return;
      }
      const current = this.state.snapshot;
      if (!current || current.epoch !== epoch) return;
      if (immediate && current.session.canSend === false) return this.fail("当前会话暂时无法发送消息");
      await this.run(load, done);
    } finally {
      if (generation === this.generation) this.sending = false;
    }
  }

  deleted(id: string, hostId = this.state.hostId) {
    if (hostId !== this.state.hostId) return;
    if (id === this.state.snapshot?.session.id) this.reset(this.state.hostId, this.state.tree);
    void this.readTree();
  }

  responded(id: string, raw: unknown) {
    checkResult(raw);
    const { snapshot } = this.state;
    if (!snapshot) return;
    const pendingUi = snapshot.pendingUi.filter(req => req.id !== id);
    this.update({ snapshot: { ...snapshot, pendingUi } });
  }

  dequeued(queue: string[], raw: unknown) {
    const result = checkResult(raw), { snapshot } = this.state;
    if (!snapshot) return;
    // queueChanged may already have removed the tail before the HTTP reply arrives.
    if (snapshot.queuedTexts === queue) this.update({ snapshot: { ...snapshot, queuedTexts: queue.slice(0, -1) } });
    if (typeof result.text === "string") this.restoreDraft(result.text);
  }
}
