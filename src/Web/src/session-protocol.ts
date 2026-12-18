import type { ExtensionUiRequestDto, SessionSnapshotDto, TranscriptBlockDto, TranscriptEntryDto, WorkspaceTreeDto } from "./protocol";

type Fields = Record<string, unknown>;
export const fields = (value: unknown): Fields => value && typeof value === "object" && !Array.isArray(value) ? value as Fields : {};
export const text = (value: unknown) => typeof value === "string" ? value : undefined;
export const strings = (value: unknown) => Array.isArray(value) ? value.filter((item): item is string => typeof item === "string") : undefined;
const jsonText = (value: unknown) => value == null ? undefined : text(value) ?? JSON.stringify(value);

// A 200 response can still be a lost approval race or an empty queue.
export function checkResult(value: unknown): Fields {
  const r = fields(value);
  if (r.ok === false || r.accepted === false || r.error) {
    throw new Error(text(r.error) || text(r.message) || "宿主拒绝了请求");
  }
  if (!Object.keys(r).length) throw new Error("宿主未返回有效响应");
  return r;
}

export type PanelRequest = Omit<ExtensionUiRequestDto, "method"> & { method: string };
export type PanelBlock = TranscriptBlockDto & { status?: string; statusText?: string };
export type PanelEntry = Omit<TranscriptEntryDto, "blocks"> & { blocks: PanelBlock[]; streaming?: boolean };
export type PanelSession = SessionSnapshotDto["session"] & { connection?: string; canSend?: boolean; canStop?: boolean };
export interface PanelSnapshot extends Omit<SessionSnapshotDto, "session" | "entries" | "pendingUi"> {
  session: PanelSession;
  seq: number;
  epoch?: string;
  entries: PanelEntry[];
  pendingUi: PanelRequest[];
}

export function normalizeRequest(value: unknown): PanelRequest | null {
  const r = fields(value), p = fields(r.payload);
  const id = text(r.id ?? r.approvalId ?? r.requestId);
  if (!id) return null;
  const method = text(r.method) ?? "confirm";
  const questions = Array.isArray(p.questions) ? p.questions.map(q => text(fields(q).question)).filter(Boolean).join("\n") : "";
  return {
    id, method,
    title: text(r.title ?? p.title),
    message: text(r.message ?? p.message ?? r.summary) || questions || text(r.payload),
    toolName: text(r.toolName ?? p.toolName),
    arguments: jsonText(r.arguments ?? p.arguments),
    directory: text(r.directory ?? p.directory), shell: text(r.shell ?? p.shell), command: text(r.command ?? p.command),
    allowSession: (r.allowSession ?? p.allowSession) === true,
    securityRequired: (r.securityRequired ?? p.securityRequired) === true,
    options: strings(r.options ?? p.options), placeholder: text(r.placeholder ?? p.placeholder),
    prefill: text(r.prefill ?? p.prefill), receivedAtUtc: text(r.receivedAtUtc),
    timeoutSec: typeof r.timeoutSec === "number" ? r.timeoutSec : undefined
  };
}

export function normalizeBlock(value: unknown): PanelBlock {
  const b = fields(value);
  const kind = text(b.kind) || "Text";
  return {
    kind: kind[0].toUpperCase() + kind.slice(1), text: text(b.text),
    toolName: text(b.toolName), toolCallId: text(b.toolCallId),
    arguments: jsonText(b.arguments ?? b.inputJson), output: jsonText(b.output),
    status: text(b.status), statusText: text(b.statusText), isError: b.isError === true || b.status === "Failed",
    mimeType: text(b.mimeType), data: text(b.data)
  };
}

export function normalizeEntry(value: unknown): PanelEntry | null {
  const m = fields(value), id = text(m.id);
  if (!id) return null;
  return {
    id, parentId: text(m.parentId) ?? null, role: text(m.role)?.toLowerCase() || "assistant",
    streaming: m.isComplete === false, timestampUtc: text(m.timestampUtc) ?? "",
    blocks: Array.isArray(m.blocks) ? m.blocks.map(normalizeBlock) : []
  };
}

export function normalizePage(value: unknown) {
  const r = checkResult(value);
  const messages = Array.isArray(r.messages) ? r.messages : r.entries;
  if (!Array.isArray(messages)) throw new Error("宿主未返回会话记录");
  const entries = messages.map(normalizeEntry).filter((m): m is PanelEntry => m !== null);
  return { entries, hasMoreEntries: entries.length > 0 && (r.hasEarlier ?? r.hasMoreEntries ?? r.hasMore) === true };
}

export function sessionStatus(s: Fields, previous?: PanelSession): PanelSession {
  return {
    id: previous?.id ?? text(s.id) ?? "",
    projectId: text(s.projectId) ?? previous?.projectId ?? "",
    projectPath: text(s.projectPath) ?? previous?.projectPath ?? "",
    projectName: text(s.projectName) ?? previous?.projectName ?? "",
    name: text(s.name) ?? previous?.name ?? null, backend: text(s.backend) ?? previous?.backend ?? "fumo",
    activity: text(s.activity) ?? previous?.activity ?? "Idle",
    connection: text(s.connection) ?? previous?.connection,
    canSend: typeof s.canSend === "boolean" ? s.canSend : previous?.canSend,
    canStop: typeof s.canStop === "boolean" ? s.canStop : previous?.canStop,
    model: text(s.model) ?? previous?.model ?? null,
    thinking: text(s.thinkingLevel ?? s.thinking) ?? previous?.thinking ?? "off",
    executionMode: text(s.executionMode ?? s.mode) ?? previous?.executionMode ?? "manual"
  };
}

export function normalizeSnapshot(value: unknown, expectedId?: string): PanelSnapshot {
  const r = checkResult(value), s = fields(r.session);
  const session = sessionStatus(s);
  if (!session.id || (expectedId && session.id !== expectedId)) throw new Error("宿主返回的会话 ID 无效或与请求不符");
  return {
    session, epoch: text(r.epoch), seq: typeof r.seq === "number" ? r.seq : -1,
    pendingUi: Array.isArray(r.pendingUi) ? r.pendingUi.map(normalizeRequest).filter((p): p is PanelRequest => p !== null) : [],
    queuedTexts: strings(s.queuedTexts) ?? strings(r.queuedTexts) ?? [],
    ...normalizePage(r)
  };
}

export function prependHistory(snapshot: PanelSnapshot, before: string, value: unknown): PanelSnapshot {
  const epoch = text(fields(value).epoch);
  if (snapshot.entries[0]?.id !== before || (epoch && snapshot.epoch && epoch !== snapshot.epoch)) return snapshot;
  const page = normalizePage(value);
  const ids = new Set(snapshot.entries.map(e => e.id));
  const older = page.entries.filter(e => !ids.has(e.id) && ids.add(e.id));
  return { ...snapshot, entries: [...older, ...snapshot.entries], hasMoreEntries: older.length > 0 && page.hasMoreEntries };
}

// Snapshots only contain the latest 30 messages. Preserve a loaded prefix only at a known overlap.
export function replaceSnapshot(current: PanelSnapshot, next: PanelSnapshot): PanelSnapshot {
  if (next.session.id !== current.session.id || (next.seq >= 0 && next.seq < current.seq)) return current;
  if (current.epoch && next.epoch && current.epoch !== next.epoch) return current;
  const first = next.hasMoreEntries ? current.entries.findIndex(e => e.id === next.entries[0]?.id) : -1;
  return first < 0 ? next : { ...next, entries: [...current.entries.slice(0, first), ...next.entries], hasMoreEntries: current.hasMoreEntries };
}

export const isBusy = (activity?: string) => ["Running", "Compacting", "Retrying", "Cancelling"].includes(activity ?? "");

export function initialSessionId(tree: WorkspaceTreeDto, saved?: string | null) {
  const sessions = tree.projects.flatMap(project => project.sessions);
  return [saved, tree.activeSessionId].find(id => id && sessions.some(s => s.id === id))
    ?? sessions.find(s => s.isActiveHostSession)?.id
    ?? tree.projects.find(p => p.path === tree.activeProjectPath)?.sessions[0]?.id
    ?? sessions[0]?.id;
}
