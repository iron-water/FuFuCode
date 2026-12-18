import { fields, normalizeBlock, normalizeEntry, normalizeRequest, normalizeSnapshot, replaceSnapshot, sessionStatus, strings, text, type PanelEntry, type PanelSnapshot } from "./session-protocol";

export interface RelayMessage {
  hostId: string;
  sessionId: string;
  frame: { t: string; seq?: number; payload?: unknown };
}

interface FrameUpdate {
  snapshot: PanelSnapshot;
  refresh?: boolean;
  restore?: string[];
  error?: string | null;
}

const aliases: Record<string, string> = {
  text_delta: "textDelta", thinking_delta: "thinkingDelta", tool_start: "blockStarted", tool_end: "blockFinished",
  turn_end: "turnSettled", ui_requested: "uiRequest", ui_closed: "uiRequestClosed", approval_decided: "uiRequestClosed",
  mode_changed: "status", session_error: "sessionError", queue_changed: "queueChanged", queue_cleared: "queueCleared"
};

function entryIndex(entries: PanelEntry[], id: string) {
  return entries.at(-1)?.id === id ? entries.length - 1 : entries.findIndex(m => m.id === id);
}

// A snapshot can end halfway through a message. Continue that exact entry, including its existing blocks.
function putEntry(entries: PanelEntry[], index: number, entry: PanelEntry) {
  if (index < 0) return [...entries, entry];
  const copy = entries.slice();
  copy[index] = entry;
  return copy;
}

export function applyFrame(hostId: string, snapshot: PanelSnapshot, message: RelayMessage): FrameUpdate | null {
  const { entries } = snapshot;
  const { frame, sessionId } = message;
  if (message.hostId !== hostId || sessionId !== snapshot.session.id || !frame) return null;
  const p = fields(frame.payload), kind = aliases[frame.t] ?? frame.t;
  if ((p.sessionId && p.sessionId !== sessionId) || (kind === "snapshot" && fields(p.session).id !== sessionId)) return null;
  // Initial WS snapshots carry seq in the payload, published snapshots also have an envelope seq.
  const seq = frame.seq ?? (kind === "snapshot" && typeof p.seq === "number" ? p.seq : undefined);
  // Only a snapshot from the active stream can reset the cursor after the host reloads a session.
  const reloaded = kind === "snapshot" && snapshot.epoch && text(p.epoch) && p.epoch !== snapshot.epoch;
  if (!reloaded && seq !== undefined && (seq < snapshot.seq || (seq === snapshot.seq && kind !== "snapshot"))) return null;
  const next = { ...snapshot, seq: seq ?? snapshot.seq };
  const result: FrameUpdate = { snapshot: next };
  switch (kind) {
    case "snapshot": {
      const incoming = normalizeSnapshot(p, sessionId);
      incoming.seq = next.seq;
      result.snapshot = reloaded ? incoming : replaceSnapshot(snapshot, incoming);
      if (reloaded) result.error = null;
      break;
    }
    case "status":
      next.session = sessionStatus(p, snapshot.session);
      next.queuedTexts = strings(p.queuedTexts) ?? (p.queuedCount === 0 ? [] : snapshot.queuedTexts);
      if (p.activity === "Running" && snapshot.session.activity !== "Running") result.error = null;
      break;
    case "queueChanged":
      next.queuedTexts = strings(p.queuedTexts) ?? [];
      break;
    case "queueCleared":
      next.queuedTexts = [];
      result.restore = strings(p.clearedTexts);
      break;
    case "uiRequest": {
      const req = normalizeRequest(p);
      if (req) next.pendingUi = [...snapshot.pendingUi.filter(x => x.id !== req.id), req];
      break;
    }
    case "uiRequestClosed":
      next.pendingUi = snapshot.pendingUi.filter(x => ![p.id, p.approvalId, p.requestId].includes(x.id));
      if (p.accepted === false) result.error = text(p.message) || "交互请求已失效";
      break;
    case "sessionError":
      result.error = text(p.message ?? p.error) || "会话发生错误";
      break;
    case "turnSettled":
      next.session = { ...next.session, activity: "Idle", canStop: false };
      next.entries = entries.map(e => e.streaming ? { ...e, streaming: false } : e);
      if (p.outcome === "Failed" || p.outcome === "Truncated") result.error = text(p.summary) || "回合未完成";
      result.refresh = true;
      break;
    case "history_sync":
      result.refresh = true;
      break;
    case "messageFinished": {
      const entry = normalizeEntry(p.message);
      if (!entry) return null;
      next.entries = putEntry(entries, entryIndex(entries, entry.id), entry);
      break;
    }
    case "messageStarted": case "blockStarted": case "blockFinished": case "textDelta": case "thinkingDelta": case "toolDelta": case "toolStatus": {
      const id = text(p.messageId) || "stream";
      const position = entryIndex(entries, id);
      const previous = entries[position];
      if (previous && !previous.streaming) break;
      const entry: PanelEntry = previous ? { ...previous, blocks: previous.blocks.slice() }
        : { id, role: text(p.role)?.toLowerCase() ?? "assistant", timestampUtc: "", blocks: [], streaming: true };
      const index = typeof p.contentIndex === "number" ? p.contentIndex
        : kind === "thinkingDelta" ? 1 : frame.t === "tool_start" || frame.t === "tool_end" ? 2 : 0;
      const block = entry.blocks[index];
      if (kind === "blockStarted") entry.blocks[index] = normalizeBlock({ ...p, kind: p.kind ?? "toolCall" });
      else if (kind === "blockFinished") entry.blocks[index] = p.block ? normalizeBlock(p.block) : { ...block, status: "Completed" };
      else if (kind === "textDelta" || kind === "thinkingDelta") {
        entry.blocks[index] = { kind: kind === "textDelta" ? "Text" : "Thinking", text: (block?.text ?? "") + (text(p.delta) ?? "") };
      } else if (kind === "toolDelta" || kind === "toolStatus") {
        entry.blocks[index] = {
          ...block, kind: "ToolCall", toolCallId: text(p.toolCallId) ?? block?.toolCallId,
          arguments: (block?.arguments ?? "") + (text(p.jsonFragment) ?? ""),
          status: text(p.status) ?? block?.status, statusText: text(p.statusText) ?? block?.statusText, isError: p.status === "Failed"
        };
      }
      next.entries = putEntry(entries, position, entry);
      break;
    }
    default: return null;
  }
  return result;
}
