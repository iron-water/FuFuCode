import { describe, expect, it } from "bun:test";
import { SessionClient, emptyPanel } from "../src/session-client";
import { SessionDrafts, emptyDraft } from "../src/session-drafts";
import { checkResult, isBusy, normalizePage, normalizeSnapshot, prependHistory, replaceSnapshot } from "../src/session-protocol";

const user = (id: string) => ({ id, role: "user", model: null, isComplete: true, blocks: [{ kind: "text", text: "hello" }] });
const request = { id: "generation:tool", rawId: "tool", method: "confirm", allowSession: true,
  payload: { title: "工具确认", toolName: "read_file", message: "允许读取？", arguments: '{"path":"a"}' } };
const hostSnapshot = (id = "s", seq = 8) => ({
  seq, session: { id, projectId: "p", projectPath: "C:\\test", projectName: "test", name: "新会话", backend: "fumo",
    connection: "Connected", activity: "Running", canSend: true, canStop: true, model: "m", thinkingLevel: "high",
    executionMode: "auto", queuedCount: 2, queuedTexts: ["first", "second"] },
  hasEarlier: true, totalMessages: 32, messages: [user("history-3"), {
    id: "history-4", role: "assistant", isComplete: true, blocks: [{ kind: "thinking", text: "plan" },
      { kind: "toolCall", toolCallId: "t", toolName: "read_file", inputJson: "{}", status: "Failed", output: "missing", isError: true }]
  }], pendingUi: [request]
});

async function panel() {
  let state = emptyPanel;
  const restored: string[] = [], opened: string[] = [];
  const api = {
    workspaceTree: async () => ({ projects: [{ sessions: [] }, { sessions: [{ id: "s" }] }] }),
    getModels: async () => ({ models: [], thinkingLevels: ["off", "high"] }),
    openSession: async (id: string) => { opened.push(id); return hostSnapshot(id); },
    getSnapshot: async (id: string): Promise<unknown> => hostSnapshot(id),
    getEntries: async (): Promise<unknown> => ({ messages: [], hasEarlier: false })
  };
  const client = new SessionClient(api, value => { state = value; }, value => restored.push(value), () => {});
  const frame = (t: string, payload: unknown, seq?: number, hostId = "h", sessionId = "s") =>
    client.receive({ hostId, sessionId, frame: { t, payload, seq } });
  await client.connect(async () => ({ selectedHostId: "h", activeSessionId: "stale" }));
  return { api, client, frame, opened, restored, state: () => state, view: () => state.snapshot! };
}

describe("BrowserRelay session panel", () => {
  it("keeps text, screenshots and pinned tabs in the original host and session, and forgets deleted drafts", () => {
    let visible = emptyDraft;
    const drafts = new SessionDrafts(next => { visible = next; });
    drafts.select("h", "a");
    drafts.setDraft("only A");
    drafts.setTabMode("pin");
    drafts.setPinnedTabId(41);
    drafts.setAttachments(items => [...items, { id: "shot", dataUrl: "data:image/png;base64,AA==", mimeType: "image/png" }]);
    const a = visible;
    drafts.select("h");
    drafts.select("h", "b");
    expect(visible).toEqual(emptyDraft);
    expect(drafts.matches("h", "a")).toBe(false);
    drafts.setDraft("only B");
    drafts.select("second", "a");
    expect(visible).toEqual(emptyDraft);
    drafts.select("h", "a");
    expect(visible).toEqual(a);
    drafts.forget("h", "b");
    drafts.select("h", "b");
    expect(visible).toEqual(emptyDraft);
  });

  it("binds a draft made before session selection only once and only to the same host", () => {
    let visible = emptyDraft;
    const drafts = new SessionDrafts(next => { visible = next; });
    drafts.select("h");
    drafts.setDraft("first picker");
    drafts.select("other", "s");
    expect(visible).toEqual(emptyDraft);
    drafts.select("h", "s");
    expect(visible.text).toBe("first picker");
    drafts.select("h");
    drafts.select("h", "another");
    expect(visible).toEqual(emptyDraft);
  });

  it("normalizes FumoHost snapshots and older pages, retaining the loaded prefix on settings changes", () => {
    const snap = normalizeSnapshot(hostSnapshot());
    expect(snap.session.thinking).toBe("high");
    expect(snap.queuedTexts).toEqual(["first", "second"]);
    expect(snap.entries[1].blocks.map(b => b.kind)).toEqual(["Thinking", "ToolCall"]);
    expect(snap.entries[1].blocks[1].arguments).toBe("{}");
    expect(snap.entries[1].blocks[1].isError).toBe(true);
    expect(snap.pendingUi[0].arguments).toBe(request.payload.arguments);
    const older = prependHistory(snap, "history-3", { hasEarlier: false, total: 32, messages: [user("history-1"), user("history-2")] });
    const updated = replaceSnapshot(older, normalizeSnapshot(hostSnapshot("s", 9)));
    expect(updated.entries.map(e => e.id)).toEqual(["history-1", "history-2", "history-3", "history-4"]);
    expect(updated.hasMoreEntries).toBe(false);
    expect(normalizePage({ entries: [user("old")], hasMore: true }).hasMoreEntries).toBe(true);
    expect(prependHistory(snap, "history-3", { messages: [], hasEarlier: false }).hasMoreEntries).toBe(false);
    expect(() => normalizeSnapshot({ ok: false, message: "denied" })).toThrow(/denied/);
    expect(() => normalizeSnapshot(hostSnapshot(), "other")).toThrow(/ID/);
  });

  it("applies queue and status updates once, including cancellation and recovery", async () => {
    const { frame, view, restored, client, state } = await panel();
    const initial = view().queuedTexts;
    frame("queueChanged", { queuedCount: 1, queuedTexts: ["first"], steering: [true] }, 9);
    client.dequeued(initial, { ok: true, text: "second" });
    frame("status", { sessionId: "s", activity: "Retrying", queuedCount: 1, thinkingLevel: "low" }, 10);
    expect(isBusy(view().session.activity)).toBe(true);
    expect(view().queuedTexts).toEqual(["first"]);
    frame("queueCleared", { clearedTexts: ["first"] }, 11);
    frame("queueCleared", { clearedTexts: ["first"] }, 11);
    expect(restored).toEqual(["second", "first"]);
    expect(view().queuedTexts).toEqual([]);
    frame("sessionError", { kind: "ModelFailed", message: "模型出错" }, 12);
    expect(view().session.thinking).toBe("low");
    expect(state().error).toBe("模型出错");
  });

  it("uses the generation-qualified approval ID and keeps failed replies visible until closed", async () => {
    const { client, frame, view, state } = await panel();
    frame("uiRequest", { ...request, summary: "确认" }, 9);
    expect(view().pendingUi.map(r => r.id)).toEqual([request.id]);
    await client.run(async () => ({ ok: false, accepted: false, message: "已由其他端处理" }), r => client.responded(request.id, r));
    expect(state().error).toBe("已由其他端处理");
    expect(view().pendingUi.length).toBe(1);
    frame("uiRequestClosed", { id: request.id, accepted: true, approved: false }, 10);
    expect(view().pendingUi.length).toBe(0);
    expect(checkResult({ ok: true, accepted: true, approved: false }).approved).toBe(false);
  });

  it("separates user and assistant streams and replaces deltas with authoritative messages", async () => {
    const { frame, view } = await panel();
    frame("messageStarted", { messageId: "u", role: "user" }, 9);
    frame("textDelta", { messageId: "u", contentIndex: 0, delta: "hel" }, 10);
    frame("messageFinished", { message: user("u") }, 11);
    frame("thinkingDelta", { messageId: "a", contentIndex: 0, delta: "plan" }, 12);
    frame("blockStarted", { messageId: "a", contentIndex: 1, kind: "ToolCall", toolName: "read_file" }, 13);
    frame("blockFinished", { messageId: "a", contentIndex: 1, block: { kind: "toolCall", inputJson: "{}", status: "Completed" } }, 14);
    const recent = view().entries.slice(2);
    expect(recent.map(m => m.role)).toEqual(["user", "assistant"]);
    expect(recent[0].blocks[0].text).toBe("hello");
    expect(recent[1].blocks[1].arguments).toBe("{}");
    frame("snapshot", hostSnapshot("s", 7));
    expect(view().seq).toBe(14);
  });

  it("continues in-flight host messages once across WS snapshots, settings and turn refresh", async () => {
    const { api, client, frame, opened, view } = await panel();
    const reply = (text: string, done = false) => ({ id: "a", role: "assistant", isComplete: done, blocks: [{ kind: "text", text }] });
    const snap = (seq: number, text: string, done = false) => ({ ...hostSnapshot("s", seq), epoch: "live",
      hasEarlier: false, messages: [user("u"), reply(text, done)] });
    frame("snapshot", snap(10, "一"));
    expect(view().entries[1].streaming).toBe(true);
    frame("textDelta", { messageId: "a", contentIndex: 0, delta: "一" }, 10);
    frame("textDelta", { messageId: "a", contentIndex: 0, delta: "二" }, 11);
    expect(view().entries.map(e => e.blocks[0]?.text)).toEqual(["hello", "一二"]);
    await client.change("s", async () => snap(12, "一二三"));
    frame("textDelta", { messageId: "a", contentIndex: 0, delta: "四" }, 13);
    expect(view().entries[1].blocks[0].text).toBe("一二三四");
    frame("messageFinished", { message: reply("完整回复", true) }, 14);
    frame("textDelta", { messageId: "a", delta: "重复" }, 15);
    expect(view().entries[1].blocks[0].text).toBe("完整回复");
    expect(view().entries[1].streaming).toBe(false);
    api.getSnapshot = async () => ({ ...snap(16, "最终回复", true), session: { ...hostSnapshot().session, activity: "Idle" } });
    frame("turnSettled", { outcome: "Completed" }, 16);
    await Promise.resolve();
    expect(view().entries.map(e => e.id)).toEqual(["u", "a"]);
    expect(view().entries[1].blocks[0].text).toBe("最终回复");
    expect(opened).toEqual(["s"]);
  });

  it("resets the cursor on host reload and discards previous-epoch HTTP results", async () => {
    const { client, frame, view } = await panel();
    const old = { ...hostSnapshot("s", 41), epoch: "old" };
    frame("snapshot", old);
    const delayed = client.change("s", async () => ({ ...old, seq: 50 }));
    frame("snapshot", { ...hostSnapshot("s", 0), epoch: "new", messages: [user("history-1")] });
    await delayed;
    expect(view().epoch).toBe("new");
    expect(view().seq).toBe(0);
    expect(view().entries.map(e => e.id)).toEqual(["history-1"]);
    const older = prependHistory(view(), "history-1", { epoch: "old", messages: [user("old")] });
    expect(older).toBe(view());
    frame("messageStarted", { messageId: "new-a" }, 1);
    expect(view().entries.map(e => e.id)).toEqual(["history-1", "new-a"]);
  });

  it("rejects stale host, session, embedded ID and late HTTP results even after A → B → A", async () => {
    const { api, client, frame, view, state, opened, restored } = await panel();
    expect(opened).toEqual(["s"]);
    let complete!: (value: unknown) => void;
    const late = new Promise<unknown>(resolve => { complete = resolve; });
    api.getEntries = () => late;
    const loading = client.earlier();
    const settings = client.change("s", () => late);
    const previous = client.open(() => late, "old");
    await client.open(async () => hostSnapshot("s"), "s");
    frame("turnSettled", {}, 10, "other");
    frame("queueCleared", { clearedTexts: ["wrong"] }, 10, "h", "old");
    frame("snapshot", hostSnapshot("old", 11));
    frame("status", { sessionId: "old", activity: "Cancelling" }, 12);
    complete(hostSnapshot("old", 30));
    await Promise.all([loading, settings, previous]);
    expect(view().session.id).toBe("s");
    expect(view().seq).toBe(8);
    expect(opened).toEqual(["s"]);
    expect(restored).toEqual([]);
    expect(state().error).toBeNull();
  });

  it("clears a deleted session only on its own host and ignores its late frames", async () => {
    const { client, frame, state, view } = await panel();
    client.deleted("s", "other-host");
    client.deleted("different-session", "h");
    expect(view().session.id).toBe("s");
    client.deleted("s", "h");
    frame("snapshot", hostSnapshot("s", 99));
    expect(state().snapshot).toBeNull();
  });

  it("waits for the setting response before sending once, even if the new mode was already broadcast", async () => {
    const { client, frame } = await panel();
    let finish!: (result: unknown) => void;
    const changing = client.change("s", () => new Promise(r => { finish = r; }));
    frame("status", { executionMode: "full" }, 9);
    const sent: string[] = [];
    const send = () => client.send(async () => sent.push("submit"), () => sent.push("clear"), true);
    const pending = [send(), send()];
    expect(sent).toEqual([]);
    finish(hostSnapshot("s", 10));
    await Promise.all([changing, ...pending]);
    expect(sent).toEqual(["submit", "clear"]);
  });

  it("keeps a draft unsent on failed settings or switch while awaiting confirmation", async () => {
    const { client, state } = await panel();
    const sent: string[] = [];
    const send = () => client.send(async () => sent.push("submit"), () => sent.push("clear"), true);
    await Promise.all([client.change("s", async () => ({ ok: false, error: "设置失败" })), send()]);
    expect(state().error).toBe("设置失败");
    expect(sent).toEqual([]);
    let finish!: (result: unknown) => void;
    const changing = client.change("s", () => new Promise(r => { finish = r; }));
    const sending = send();
    await client.open(async () => hostSnapshot("other"));
    finish(hostSnapshot("s", 15));
    await Promise.all([changing, sending]);
    expect(sent).toEqual([]);
  });

  it("buffers early events, renders creation before WS snapshot and clears a failed switch", async () => {
    const { client, frame, view, state } = await panel();
    const opening = client.open(async () => hostSnapshot("child"));
    frame("queueChanged", { queuedTexts: ["new"] }, 9, "h", "child");
    await opening;
    expect(view().queuedTexts).toEqual(["new"]);
    await client.open(async () => { throw new Error("打开失败"); }, "bad");
    frame("snapshot", hostSnapshot("child", 10), undefined, "h", "child");
    expect(state().snapshot).toBeNull();
    expect(state().error).toBe("打开失败");
  });
});
