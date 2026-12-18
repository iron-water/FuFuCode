import { STORAGE_KEYS } from "../shared/constants";
import { redactText, redactUrl, requiresExtensionConfirmation } from "../shared/redaction";
import { detectDevSiteContext } from "../shared/selectors";
import { attachRpcServer } from "../shared/rpc";
import type { InspectProResult, PendingConfirmationRequest, RelayHostEndpoint, ShortcutWorkflow } from "../shared/protocol";
import type { TabGroupColor } from "./tab-groups";
import { NativeRelayClient } from "./native-relay";
import { PanelSession } from "./panel-session";
import { PendingDrafts } from "./pending-drafts";
import { collectOptions, collectTabMd } from "./page-context";
import { callHostHttp, discoverAllHosts, loadRemoteProfiles, pairHostWithCode, saveRemoteProfiles, toWebSocketUrl } from "./remote-relay";
import { pickReverseHost, reverseHostKey } from "./reverse-host";
import { isReadOnlyBrowserAction, isScriptRestrictionError, resolveTabContext, resolveCommandTimeoutMs } from "./tab-runtime";
import {
  clearWorkingTab,
  ensureScriptInjected,
  ensureTabInChatGroup,
  ensureTabStateHydrated,
  executeScriptSafe,
  findSessionTab,
  getTabOwner,
  groupTabsExplicit,
  isRestrictedTabUrl,
  listOpenTabs,
  notifyUser,
  openOrFocusFullTab,
  overlayCall,
  overlayIfPresent,
  removeTabClean,
  restoreWorkingOverlayIfNeeded,
  setTabOwner,
  setWorkingTab,
  tabToBrief,
  ungroupTabsExplicit
} from "./tab-groups";
import { encodeFramesToGif, getRunScreenshots, pickOnPage, runInspectProPick, runRegionCapturePick } from "./capture";
import {
  adoptOrphanDebuggers,
  detachAllHolders,
  detachDebugger,
  evaluateInTabViaDebugger,
  getTabDiagnostics,
  initDebuggerListeners,
  isDebuggerAttached,
  listAttachedDebuggerTabs,
  listChildCdpSessions,
  setDebuggerCallbacks,
  toggleErrorCapture
} from "./debugger-host";
import { initDownloadListeners, setDownloadEventListener } from "./downloads";
import { runCdpEnhancedAction, waitForTabNavigation } from "./cdp-actions";
import { appendRecordedStep, clearTeachRecording, deleteShortcut, ensureTeachHydrated, getTeachState, initScheduleListener, listShortcuts, saveShortcut, setTeachListener, startTeachRecording, stopTeachRecording, syncAllShortcutAlarms, synthesizeShortcutPrompt } from "./teach";

declare const FUFUCODE_EXT_VERSION: string | undefined;
declare const FUFUCODE_EXT_BUILD: string | undefined;

const draftInbox = new PendingDrafts(chrome.storage.session);
const KEEPALIVE_ALARM = "fufucode-relay-keepalive";
const RELOAD_PROTOCOL_VERSION = 1;
const RELAY_CAPS = ["dom", "collect", "cdp", "aria", "screenshot", "debugger", "downloads", "emulation", "cookies", "inspect-pro", "tab-groups", "tabs"];

const extensionVersion = () => (typeof FUFUCODE_EXT_VERSION === "string" ? FUFUCODE_EXT_VERSION : chrome.runtime.getManifest().version);
const extensionBuild = () => (typeof FUFUCODE_EXT_BUILD === "string" ? FUFUCODE_EXT_BUILD : undefined);

async function setReverseBadge(connected: boolean) {
  try {
    await chrome.action.setBadgeText({ text: connected ? "on" : "" });
    await chrome.action.setBadgeBackgroundColor({ color: connected ? "#1a7f37" : "#8b8b8b" });
    await chrome.action.setTitle({ title: connected ? "FuFuCode · 已连接 FUMO 浏览器中继" : "FuFuCode · 打开协同侧栏" });
  } catch { /* ignore */ }
}

const nativeRelay = new NativeRelayClient();
type Panel = { port: chrome.runtime.Port; view: PanelSession; windowId?: number };
const panelPorts = new Map<string, Panel>();
let hostsCache: RelayHostEndpoint[] = [], selectedHostId: string | null = null, activeSessionId: string | null = null, activeProjectPath: string | null = null;
let reverseWs: WebSocket | null = null, reverseHostId: string | null = null, reverseConnKey: string | null = null, lpAbort: AbortController | null = null;
let reverseReconnectTimer: ReturnType<typeof setTimeout> | null = null, reverseBackoffMs = 1000;
let hydrateOnce: Promise<void> | null = null;
type ApprovalTarget = { hostId: string; sessionId: string };
const pendingConfirms = new Map<string, { target: ApprovalTarget; request: PendingConfirmationRequest; resolve: (ok: boolean) => void; timer: ReturnType<typeof setTimeout> }>();
const notifActions = new Map<string, { windowId?: number; tabId?: number }>();

function closeNativeIfUnused(id: string) {
  if ([...panelPorts.values()].some(({ view }) => view.hostId === "native:local" && view.sessionId === id)) return;
  if (nativeRelay.isConnected) void nativeRelay.request("closeSession", { sessionId: id }).catch(() => {});
}
function disconnectPanel(id: string, port: chrome.runtime.Port) {
  const entry = panelPorts.get(id);
  if (entry?.port !== port) return;
  panelPorts.delete(id);
  entry.view.dispose();
}
function postToPanel(panel: Panel, message: unknown) {
  try { panel.port.postMessage(message); return true; }
  catch { disconnectPanel(panel.port.sender?.documentId ?? "default", panel.port); return false; }
}
function broadcast(message: unknown) {
  for (const panel of panelPorts.values()) postToPanel(panel, message);
}
function draftPanel(windowId: number) {
  return [...panelPorts.values()].reverse().find(p => p.windowId === windowId);
}
function ownsApproval(view: PanelSession | undefined, target: ApprovalTarget) {
  if (!view || view.sessionId !== target.sessionId) return false;
  return view.hostId === target.hostId || (view.hostId === "native:local" &&
    hostsCache.some(h => h.id === target.hostId && h.hostType === "host"));
}
function showConfirmations(view: PanelSession) {
  const panel = [...panelPorts.values()].find(p => p.view === view);
  if (!panel) return;
  for (const { target, request } of pendingConfirms.values()) {
    if (ownsApproval(view, target)) postToPanel(panel, { t: "reverse:confirmRequested", request });
  }
}
async function tabContext() {
  const [focused, normal] = await Promise.all([
    chrome.tabs.query({ active: true, lastFocusedWindow: true }).catch(() => [] as chrome.tabs.Tab[]),
    chrome.tabs.query({ windowType: "normal" }).catch(() => [] as chrome.tabs.Tab[])
  ]);
  return resolveTabContext(focused[0] ?? null, normal);
}
const activeTab = async () => (await tabContext()).target;
async function readPanelTabs() {
  await ensureTabStateHydrated();
  const normal = await chrome.tabs.query({ windowType: "normal" });
  const pages = normal.filter(t => typeof t.id === "number" && !isRestrictedTabUrl(t.url)).map(t => {
    const brief = tabToBrief(t);
    return { ...brief, siteContext: detectDevSiteContext(brief.url) };
  });
  return (windowId?: number) => {
    const target = windowId === undefined ? null : resolveTabContext(null, normal, windowId).target;
    return pages.map(t => ({ ...t, active: t.tabId === target?.id }));
  };
}
let tabRevision = 0;
function updatePanelTabs() {
  if (!panelPorts.size) return;
  const revision = ++tabRevision;
  void readPanelTabs().then(forWindow => {
    if (tabRevision !== revision) return;
    for (const panel of panelPorts.values()) postToPanel(panel, { t: "tab:activeChanged", tabs: forWindow(panel.windowId) });
  }).catch(() => {});
}
const getHost = () => selectedHostId ? hostsCache.find(h => h.id === selectedHostId) ?? null : hostsCache[0] ?? null;
// A temporary gap in the local registry must not redirect browser control to a paired host.
const getReverseHost = () => {
  const host = pickReverseHost(hostsCache);
  return reverseHostId?.startsWith("host:local:") && host?.hostType !== "host" ? null : host;
};
const webHost = ({ id, hostType, label, url, sessionId, sessionTitle }: RelayHostEndpoint) =>
  ({ id, hostType, label, url, sessionId, sessionTitle });
const getSensitiveDomains = async (): Promise<string[]> => ((await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] as string[]) ?? [];

async function getClientInstanceId(): Promise<string> {
  const existing = (await chrome.storage.local.get(STORAGE_KEYS.clientId))[STORAGE_KEYS.clientId];
  if (typeof existing === "string" && existing.length >= 6) return existing;
  const browserPrefix = navigator.userAgent.includes("Edg/") ? "edge" : "chrome";
  const generated = `${browserPrefix}-${crypto.randomUUID().slice(0, 8)}`;
  await chrome.storage.local.set({ [STORAGE_KEYS.clientId]: generated });
  return generated;
}

function persistActiveTarget() {
  void chrome.storage.local.set({
    [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: activeSessionId, projectPath: activeProjectPath }
  }).catch(() => {});
}

async function ensureHydrated() {
  if (!hydrateOnce) {
    hydrateOnce = (async () => {
      await Promise.all([ensureTabStateHydrated(), ensureTeachHydrated()]);
      try {
        const saved = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget] as {
          hostId?: string | null; sessionId?: string | null; projectPath?: string | null;
        } | undefined;
        if (saved) {
          if (selectedHostId === null && saved.hostId) selectedHostId = saved.hostId;
          if (activeSessionId === null && saved.sessionId) activeSessionId = saved.sessionId;
          if (activeProjectPath === null && saved.projectPath) activeProjectPath = saved.projectPath;
        }
      } catch { /* ignore */ }
      if (!hostsCache.length) await refreshHosts();
    })().catch(error => { hydrateOnce = null; throw error; });
  }
  await hydrateOnce;
}

async function proxyRpcWithHost<T = unknown>(host: RelayHostEndpoint | null, method: string, httpPath: string, nativeAction: string, nativeParams: Record<string, unknown> = {}, httpBody?: unknown): Promise<T> {
  if (!host) throw new Error("尚未连接 FuFuCode 宿主");
  return host.hostType === "native" ? nativeRelay.request<T>(nativeAction, nativeParams) : callHostHttp<T>(host, method, httpPath, httpBody);
}

async function refreshHosts() {
  hostsCache = await discoverAllHosts(nativeRelay);
  for (const { view } of panelPorts.values()) view.refreshLocalEndpoint(hostsCache.find(h => h.id === view.hostId));
  const revHost = getReverseHost();
  if (revHost) void connectReverse(revHost);
  else if (reverseHostId?.startsWith("host:local:")) {
    // The previous gateway can vanish before its replacement registers. Keep only the logical id.
    disconnectReverseSocket();
    scheduleReverseReconnect(reverseHostId);
    if (selectedHostId === reverseHostId) return hostsCache;
  } else closeReverse();
  const desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget] as { hostId?: string; sessionId?: string; projectPath?: string } | undefined;
  // An existing installation may have saved the process-specific registry ID.
  const savedHost = desired?.hostId ? hostsCache.find(h => h.id === desired.hostId || h.hostId === desired.hostId) : undefined;
  if (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) {
    selectedHostId =
      savedHost?.id ??
      hostsCache.find((h) => h.hostType === "host")?.id ??
      hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ??
      hostsCache[0]?.id ??
      null;
  }
  if (savedHost?.id === selectedHostId) {
    activeSessionId ??= desired?.sessionId ?? null;
    activeProjectPath ??= desired?.projectPath ?? null;
  } else {
    activeSessionId = activeProjectPath = null;
  }
  return hostsCache;
}

function disconnectReverseSocket() {
  reverseConnKey = null;
  const previous = reverseWs;
  reverseWs = null;
  previous?.close();
  lpAbort?.abort(); lpAbort = null;
}

function closeReverse() {
  disconnectReverseSocket();
  reverseHostId = null;
  if (reverseReconnectTimer) { clearTimeout(reverseReconnectTimer); reverseReconnectTimer = null; }
  reverseBackoffMs = 1000;
}


function pushReverseTelemetry(t: string, payload: Record<string, unknown>) {
  if (reverseWs?.readyState === WebSocket.OPEN) {
    try { reverseWs.send(JSON.stringify({ t, ...payload })); } catch { /* ignore */ }
  }
}

function scheduleReverseReconnect(hostId: string) {
  if (reverseHostId !== hostId || reverseReconnectTimer) return;
  const delay = reverseBackoffMs;
  reverseBackoffMs = Math.min(10_000, reverseBackoffMs * 2);
  reverseReconnectTimer = setTimeout(() => {
    reverseReconnectTimer = null;
    if (reverseHostId === hostId && (!reverseWs || reverseWs.readyState > WebSocket.OPEN)) {
      // refreshHosts owns both discovery and connection. A missing local endpoint schedules the next attempt.
      void refreshHosts().catch(() => scheduleReverseReconnect(hostId));
    }
  }, delay);
}

async function connectReverse(host: RelayHostEndpoint) {
  const nextKey = reverseHostKey(host);
  if (!nextKey) return;
  if (reverseConnKey === nextKey && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
  const keepBackoff = reverseHostId === host.id && reverseConnKey === nextKey;
  if (!keepBackoff) reverseBackoffMs = 1000;
  if (reverseReconnectTimer) { clearTimeout(reverseReconnectTimer); reverseReconnectTimer = null; }
  disconnectReverseSocket();
  reverseHostId = host.id;
  reverseConnKey = nextKey;
  try {
    const clientId = await getClientInstanceId();
    if (reverseConnKey !== nextKey || (reverseWs && reverseWs.readyState <= WebSocket.OPEN)) return;
    const ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
    reverseWs = ws;
    ws.onopen = async () => {
      const tabs = await listOpenTabs().catch(() => []);
      if (reverseWs !== ws || ws.readyState !== WebSocket.OPEN) return;
      reverseBackoffMs = 1000;
      void setReverseBadge(true);
      ws.send(JSON.stringify({
        t: "handshake",
        clientId,
        browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
        browserVersion: "MV3",
        extensionVersion: extensionVersion(),
        extensionBuild: extensionBuild(),
        reloadProtocol: RELOAD_PROTOCOL_VERSION,
        tabCount: tabs.length,
        activeUrl: tabs.find((t) => t.active && !isRestrictedTabUrl(t.url))?.url || tabs.find((t) => t.active)?.url || "",
        capabilities: RELAY_CAPS,
        tabs
      }));
      broadcast({ t: "host:reverseState", connected: true });
    };
    ws.onmessage = (e) => {
      if (reverseWs !== ws) return;
      const m = JSON.parse(String(e.data));
      if (m?.t === "reload") {
        chrome.runtime.reload();
        return;
      }
      if (m?.t === "command") void runReverseCommand(host.id, m.action, m.arguments ?? {}, async (ok, result, error) => {
        if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error }));
        else await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {});
      });
    };
    ws.onclose = () => {
      if (reverseWs === ws) {
        reverseWs = null;
        void setReverseBadge(false);
        broadcast({ t: "host:reverseState", connected: false });
        if (reverseConnKey === nextKey) {
          scheduleReverseReconnect(host.id);
          void startLongPoll(host);
        }
      }
    };
  } catch {
    if (reverseConnKey !== nextKey) return;
    scheduleReverseReconnect(host.id);
    void startLongPoll(host);
  }
}

async function startLongPoll(host: RelayHostEndpoint) {
  lpAbort?.abort(); const ac = (lpAbort = new AbortController());
  const clientId = await getClientInstanceId();
  if (ac.signal.aborted) return;
  const browserName = navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome";
  try {
    await callHostHttp(host, "POST", "/api/extension/handshake", {
      clientId,
      browser: browserName,
      browserVersion: "MV3",
      extensionVersion: extensionVersion(),
      extensionBuild: extensionBuild(),
      reloadProtocol: RELOAD_PROTOCOL_VERSION,
      capabilities: RELAY_CAPS
    });
  } catch { return; }
  while (!ac.signal.aborted && reverseHostId === host.id && reverseWs?.readyState !== WebSocket.OPEN) {
    try {
      const r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal });
      const cmd = r.ok ? JSON.parse((await r.text()) || "null") : null;
      if (ac.signal.aborted) break;
      if (cmd?.id) await runReverseCommand(host.id, cmd.action, cmd.arguments ?? {}, async (ok, result, error) => { await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {}); });
    } catch { if (ac.signal.aborted) break; await new Promise((r) => setTimeout(r, 2000)); }
  }
}

async function openPanelOrFocus(windowId?: number, tabId?: number) {
  try {
    if (typeof tabId === "number") {
      const t = await chrome.tabs.update(tabId, { active: true }).catch(() => null);
      if (t?.windowId !== undefined) await chrome.windows.update(t.windowId, { focused: true }).catch(() => {});
    }
    if (typeof windowId === "number" && chrome.sidePanel?.open) {
      await chrome.sidePanel.open({ windowId });
      return;
    }
  } catch { /* fallback below */ }
  await openOrFocusFullTab(windowId);
}

async function waitConfirm(target: ApprovalTarget, tabId: number, windowId: number | undefined, url: string, action: string, reason: string, summary: string, deadline: number) {
  const confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
  const domain = (() => { try { return new URL(url).hostname; } catch { return "unknown"; } })();
  const request: PendingConfirmationRequest = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
  await overlayCall(tabId, { t: "overlay:needsYou", label: `需要确认：${action}` });
  const notifId = await notifyUser("FuFuCode 安全确认", `${domain}: ${reason}（点击打开侧栏确认）`, 2);
  if (notifId) notifActions.set(notifId, { windowId, tabId });
  try {
    return await new Promise<boolean>((resolve) => {
      const recipients = [...panelPorts.values()].filter(p => ownsApproval(p.view, target));
      if (!recipients.length) return resolve(false);
      const timer = setTimeout(() => { pendingConfirms.delete(confirmId); broadcast({ t: "reverse:confirmClosed", confirmId }); resolve(false); }, Math.max(0, deadline - Date.now()));
      pendingConfirms.set(confirmId, { target, request, resolve, timer });
      for (const panel of recipients) postToPanel(panel, { t: "reverse:confirmRequested", request });
    });
  } finally {
    if (notifId) notifActions.delete(notifId);
    await overlayIfPresent(tabId, { t: "overlay:clearNeedsYou" });
  }
}

async function runReverseCommand(hostId: string, action: string, rawArgs: Record<string, unknown>, rawReply: (ok: boolean, res: unknown, err?: string) => Promise<void>) {
  let replied = false;
  const reply = async (ok: boolean, res: unknown, err?: string) => {
    if (replied) return;
    replied = true;
    await rawReply(ok, res, err);
  };
  const deadlineMs = resolveCommandTimeoutMs(action, rawArgs);
  const deadline = Date.now() + deadlineMs;
  const watchdog = setTimeout(() => {
    void reply(false, null, `扩展执行 '${action}' 超时（${Math.round(deadlineMs / 1000)}s），目标标签页可能无响应或已休眠。`);
  }, deadlineMs);
  try {
    await ensureHydrated();
    const args: Record<string, unknown> = { ...(rawArgs || {}) };
    const owner = typeof args.__owner === "string" ? args.__owner : undefined;
    const caller = typeof args.__sessionId === "string" ? args.__sessionId.trim() : "";
    delete args.__sessionId;
    const preApproved = args.__preApproved === true;
    const hostConfirmed = args.__confirmed === true || args.confirmed === true;
    delete args.__owner; delete args.__preApproved; delete args.__confirmed; delete args.confirmed;

    const act = action.toLowerCase();
    const isHostAgent = owner !== "browser-extension";
    const sessionKey = caller || (isHostAgent ? "agent" : activeSessionId || "default");
    const respectOwner = Boolean(caller) || !isHostAgent;
    if (act === "collect" && args.tabId !== undefined && (!Number.isInteger(args.tabId) || Number(args.tabId) <= 0)) {
      return reply(false, null, "无效的 tabId");
    }

    // Tab management & global CDP inspection actions work even when the focused tab is a restricted browser page.
    if (act === "tabs") {
      return await reply(true, { ok: true, tabs: await listOpenTabs() });
    }
    if (act === "cdp_targets") {
      const explicitTabId = typeof args.tabId === "number" ? args.tabId : null;
      const targetTab = explicitTabId !== null
        ? await chrome.tabs.get(explicitTabId).catch(() => null)
        : await activeTab();
      const tid = targetTab?.id && !isRestrictedTabUrl(targetTab.url) ? targetTab.id : null;
      return await reply(true, {
        ok: true,
        tabId: tid,
        attached: tid !== null ? isDebuggerAttached(tid) : false,
        attachedTabIds: listAttachedDebuggerTabs(),
        childSessions: tid !== null ? listChildCdpSessions(tid) : listChildCdpSessions()
      });
    }
    if (act === "cdp_detach" && args.all === true) {
      await detachAllHolders("automation");
      return await reply(true, { ok: true, detachedAll: true, attachedTabIds: listAttachedDebuggerTabs() });
    }
    if (act === "group_tabs") {
      const ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
      return reply(true, await groupTabsExplicit(ids, typeof args.title === "string" ? args.title : undefined, typeof args.color === "string" ? (args.color as TabGroupColor) : undefined));
    }
    if (act === "ungroup_tabs") {
      const ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
      return reply(true, await ungroupTabsExplicit(ids));
    }
    if (act === "open_tab") {
      const url = String(args.url || "");
      if (!/^https?:\/\//i.test(url)) return reply(false, null, "仅允许 http/https 地址");
      const created = await chrome.tabs.create({ url, active: args.active !== false });
      if (created.id) {
        await ensureTabInChatGroup(created.id, sessionKey);
        if (args.wait !== false) await waitForTabNavigation(created.id, String(args.waitUntil || "load"), Number(args.timeoutMs) || 8000);
      }
      const finalTab = created.id ? await chrome.tabs.get(created.id).catch(() => created) : created;
      return reply(true, { ok: true, tabId: finalTab?.id, url: redactUrl(finalTab?.url || url), title: finalTab?.title || "" });
    }
    if (act === "activate_tab") {
      const tid = Number(args.tabId);
      if (!Number.isFinite(tid)) return reply(false, null, "缺少有效的 tabId");
      const tabOwner = getTabOwner(tid);
      if (respectOwner && tabOwner && tabOwner !== sessionKey) return reply(false, null, `标签页正被另一会话 (${tabOwner}) 占用`);
      const t = await chrome.tabs.update(tid, { active: true }).catch(() => null);
      if (!t) return reply(false, null, `未找到标签页 ${tid}`);
      if (t.windowId !== undefined) await chrome.windows.update(t.windowId, { focused: true }).catch(() => {});
      return reply(true, { ok: true, tabId: t.id, title: t.title || "", url: redactUrl(t.url || "") });
    }
    if (act === "close_tab") {
      const tid = Number(args.tabId);
      if (!Number.isFinite(tid)) return reply(false, null, "缺少有效的 tabId");
      const tabOwner = getTabOwner(tid);
      if (respectOwner && tabOwner && tabOwner !== sessionKey) return reply(false, null, `标签页正被另一会话 (${tabOwner}) 占用`);
      await detachDebugger(tid).catch(() => {});
      await removeTabClean(tid);
      return reply(true, { ok: true, closedTabId: tid });
    }

    let tab = typeof args.tabId === "number" ? await chrome.tabs.get(args.tabId).catch(() => null) : await activeTab();
    if (typeof args.tabId !== "number" && (!tab?.id || isRestrictedTabUrl(tab.url) || (respectOwner && getTabOwner(tab.id) && getTabOwner(tab.id) !== sessionKey))) {
      const ownTab = await findSessionTab(sessionKey);
      if (ownTab) tab = ownTab;
    }

    if (act === "open_url" || act === "navigate") {
      const navDir = String(args.direction || args.action || (args.url ? "goto" : "")).toLowerCase();
      if (navDir === "back" || navDir === "forward" || navDir === "reload") {
        if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(false, null, "无可用的非受保护标签页");
        const activeOwner = getTabOwner(tab.id);
        if (respectOwner && activeOwner && activeOwner !== sessionKey) return reply(false, null, `目标标签页正被另一会话 (${activeOwner}) 占用`);
        const gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
        await setWorkingTab(tab.id, `FuFuCode · ${navDir}`, gLabel);
        try {
          const res = await runCdpEnhancedAction(tab as chrome.tabs.Tab & { id: number }, navDir, args, sessionKey);
          return reply(res.ok !== false, res, res.error);
        } finally { await clearWorkingTab(tab.id); }
      }
      const url = String(args.url || "");
      if (!/^https?:\/\//i.test(url)) return reply(false, null, "仅允许 http/https 地址");
      const activeOwner = tab?.id ? getTabOwner(tab.id) : null;
      const shouldCreate = !tab?.id || isRestrictedTabUrl(tab.url) || (respectOwner && activeOwner && activeOwner !== sessionKey);
      tab = shouldCreate ? await chrome.tabs.create({ url, active: true }) : ((await chrome.tabs.update(tab!.id!, { url })) ?? tab);
      if (tab?.id) {
        const navTabId = tab.id;
        const gLabel = await ensureTabInChatGroup(navTabId, sessionKey);
        await setWorkingTab(navTabId, `FuFuCode · navigate`, gLabel);
        try {
          await waitForTabNavigation(navTabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 12_000);
          tab = await chrome.tabs.get(navTabId).catch(() => tab);
        } finally {
          await clearWorkingTab(navTabId);
        }
      }
      return reply(true, { ok: true, tabId: tab?.id, url: redactUrl(tab?.url || url), title: tab?.title || "" });
    }

    if (!tab?.id || isRestrictedTabUrl(tab.url)) {
      if (act === "state" || act === "snapshot") {
        return reply(true, {
          ok: true,
          state: {
            restrictedActiveTab: true,
            tabId: tab?.id ?? null,
            url: tab?.url || "",
            title: tab?.title || "",
            message: "当前活动标签页为浏览器受保护页面（无法注入脚本）；请调用 navigate 打开网页，或指定下方普通标签页的 tabId。",
            tabs: await listOpenTabs()
          }
        });
      }
      return reply(false, null, "无可用的非受保护标签页（请先调用 navigate / open_tab 或指定普通网页的 tabId）");
    }
    const existingOwner = getTabOwner(tab.id);
    if (respectOwner && existingOwner && existingOwner !== sessionKey) {
      return reply(false, null, `目标标签页正被另一会话 (${existingOwner}) 占用，请使用 open_tab 新建标签页或在面板点击「接管」。`);
    }

    // Pre-inspect resolved DOM target (e.g. { ref } / (x,y) / aria-ref / text/ selector) so dangerous buttons cannot bypass keyword/submit checks.
    let peek: { found: boolean; selector?: string; text?: string; type?: string; isSubmitLike?: boolean } | undefined;
    if (["click", "dblclick", "rightclick", "drag", "type", "fill", "input", "press_key", "key", "submit"].includes(act)) {
      await ensureScriptInjected(tab.id, ["content/dom-agent.js"]);
      const targetArgs = act === "drag" ? { selector: args.fromSelector ?? args.toSelector, ref: args.fromRef ?? args.toRef, x: args.fromX ?? args.toX, y: args.fromY ?? args.toY } : args;
      peek = (await executeScriptSafe(tab.id, { args: [targetArgs], func: (b: Record<string, unknown>) => window.__fufucodeDomAgent?.peekTarget(b) ?? { found: false } }))?.[0]?.result as typeof peek;
    }

    const risk = requiresExtensionConfirmation({
      action,
      argumentsObj: args,
      url: tab.url,
      selector: (args.selector as string) || peek?.selector,
      targetText: (args.targetText as string) || peek?.text,
      targetType: peek?.type,
      isSubmitLike: peek?.isSubmitLike,
      customSensitiveDomains: await getSensitiveDomains()
    });

    if (risk.required && !hostConfirmed) {
      if (isHostAgent) {
        // A host-owned turn asks the host for the decision.
        return await reply(true, { ok: false, needsConfirmation: true, reason: risk.reason, text: peek?.text || risk.reason, url: redactUrl(tab.url || "") });
      }
      if (!preApproved || risk.highRisk) {
        const summary = typeof args.method === "string"
          ? `${action} ${args.method} ${JSON.stringify(args.params ?? {}).slice(0, 80)}`
          : Array.isArray(args.files)
            ? `${action} ${(args.files as unknown[]).join(", ").slice(0, 100)}`
            : `${action} ${JSON.stringify(args).slice(0, 120)}`;
        const approved = await waitConfirm({ hostId, sessionId: sessionKey }, tab.id, tab.windowId, tab.url || "", action, risk.reason, summary, deadline);
        if (replied || Date.now() >= deadline) return reply(false, null, "安全确认已超时");
        if (!approved) return await reply(false, null, `扩展侧安全拦截：${risk.reason}`);
        if ((await chrome.tabs.get(tab.id)).url !== tab.url || getTabOwner(tab.id) !== existingOwner)
          return reply(false, null, "确认期间目标网页或所属会话已切换，请重试");
      }
    }

    // 只读/诊断动作不强制把用户标签页拖入分组、也不向目标页注入悬浮提示栏（参照 OMP 零侵入隔离）。
    const readOnly = isReadOnlyBrowserAction(act, args);
    if (!readOnly) {
      const gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
      await setWorkingTab(tab.id, `FuFuCode · ${action}`, gLabel);
    }
    try {
      if (act === "collect") {
        const options = collectOptions(args);
        const data = await collectTabMd(tab.id, options, tab.url);
        return await reply(true, { ok: true, tabId: tab.id, scope: options.scope, ...data });
      }
      if (act === "evaluate") return await reply(true, { ok: true, value: await evaluateInTabViaDebugger(tab.id, String(args.script || args.expression || ""), typeof args.sessionId === "string" ? args.sessionId : undefined) });
      try {
        const res = await runCdpEnhancedAction(tab as chrome.tabs.Tab & { id: number }, action, args, sessionKey);
        return await reply(res.ok !== false, res, res.error);
      } catch (actionErr) {
        // 顶层兜底：即使浏览器引入新的内置不可注入 URL（如 Edge 新标签页/扩展商店），未显式指定 tabId 的 state 查询也自动切到下一个普通页或返回受限提示 + 全量 tabs。
        if ((act === "state" || act === "snapshot") && typeof args.tabId !== "number" && isScriptRestrictionError(actionErr)) {
          const allNormal = await chrome.tabs.query({ windowType: "normal" }).catch(() => [] as chrome.tabs.Tab[]);
          const customSensitiveDomains = await getSensitiveDomains();
          const alt = allNormal.find(t => {
            if (!t.id || t.id === tab!.id || isRestrictedTabUrl(t.url) || t.discarded) return false;
            const tabOwner = getTabOwner(t.id);
            if (respectOwner && tabOwner && tabOwner !== sessionKey) return false;
            // Any confirmation already obtained was for the original tab only.
            return !requiresExtensionConfirmation({ action, argumentsObj: args, url: t.url, customSensitiveDomains }).required;
          });
          if (alt?.id) {
            try {
              const altRes = await runCdpEnhancedAction(alt as chrome.tabs.Tab & { id: number }, action, args, sessionKey);
              return await reply(altRes.ok !== false, altRes, altRes.error);
            } catch { /* fall through to restrictedActiveTab summary */ }
          }
          return await reply(true, {
            ok: true,
            state: {
              restrictedActiveTab: true,
              tabId: tab.id,
              url: tab.url || "",
              title: tab.title || "",
              message: "当前活动标签页为浏览器受保护页面（无法注入脚本）；请调用 navigate 打开网页，或指定下方普通标签页的 tabId。",
              tabs: await listOpenTabs()
            }
          });
        }
        throw actionErr;
      }
    } finally {
      if (!readOnly) await clearWorkingTab(tab.id);
    }
  } catch (e) {
    await reply(false, null, e instanceof Error ? e.message : String(e));
  } finally {
    clearTimeout(watchdog);
  }
}

type DraftInput = { tabId?: number; title: string; url?: string; kind?: string; selector?: string; content: string; images?: { data: string; mimeType: string; caption?: string }[] };

async function deliverCollect(p: DraftInput, view?: PanelSession) {
  const hostId = view?.hostId, sessionId = view?.sessionId;
  if (view && (!hostId || !sessionId)) throw new Error("请先新建或打开会话");
  await ensureHydrated();
  if (view && (view.hostId !== hostId || view.sessionId !== sessionId)) throw new Error("目标会话已切换，请重新采集");
  const host = view ? hostsCache.find(h => h.id === hostId) : getHost();
  if (!host) throw new Error("当前无可用宿主");
  const body = { ...p, url: p.url || "", targetSessionId: (view ? sessionId : activeSessionId) || undefined };
  return proxyRpcWithHost<{ ok: boolean; message?: string }>(host, "POST", "/api/extension/collect", "collect", body, body);
}

function createRpcHandlers(panel?: Panel, from?: chrome.tabs.Tab) {
  const view = panel?.view;
  const windowId = () => from?.windowId ?? panel?.windowId;
  const panelTabs = async () => (await readPanelTabs())(windowId());
  const targetTabId = async (tabId?: number) => {
    const id = tabId ?? (await panelTabs()).find(t => t.active)?.tabId;
    if (!id) throw new Error("无活动标签页");
    return id;
  };
  const currentHost = () => view ? hostsCache.find(h => h.id === view.hostId) ?? null : getHost();
  const proxyRpc = (method: string, path: string, action: string, params: Record<string, unknown> = {}, body?: unknown) =>
    proxyRpcWithHost(currentHost(), method, path, action, params, body);
  const activate = async (method: string, path: string, action: string, params: Record<string, unknown>, expectedId?: string) => {
    const host = currentHost();
    if (!view || !host) throw new Error("会话面板已断开，请刷新后重试");
    const snap = await view.open(host, () => proxyRpcWithHost(host, method, path, action, params, method === "GET" ? undefined : params), expectedId);
    selectedHostId = host.id;
    activeSessionId = view.sessionId;
    activeProjectPath = view.projectPath;
    persistActiveTarget();
    showConfirmations(view);
    return snap;
  };
  return {
    initPanel: async (receiveDrafts = true, documentWindowId?: number) => {
      if (panel && typeof documentWindowId === "number") panel.windowId = from?.windowId ?? documentWindowId;
      await ensureHydrated();
      const hosts = (await refreshHosts()).map(webHost);
      const [tabs, shortcuts, sensitiveDomains, pendingDrafts] = await Promise.all([
        panelTabs(), listShortcuts(), getSensitiveDomains(),
        draftInbox.drain(receiveDrafts && view ? windowId() : undefined)
      ]);
      const h = currentHost() ?? getHost();
      if (view && view.hostId !== h?.id) view.select(h?.id ?? null);
      const saved = h?.id === selectedHostId ? activeSessionId : null;
      return { hosts, selectedHostId: h?.id ?? null, activeSessionId: view?.sessionId ?? saved, activeProjectPath: view?.projectPath ?? h?.projectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingDrafts };
    },
    refreshHosts: async () => { await ensureHydrated(); return (await refreshHosts()).map(webHost); },
    selectHost: async (hostId: string) => {
      await ensureHydrated();
      const host = hostsCache.find(h => h.id === hostId);
      if (!view || !host) throw new Error("未找到指定宿主");
      view.select(host.id);
      selectedHostId = host.id;
      activeSessionId = activeProjectPath = null;
      persistActiveTarget();
      return webHost(host);
    },
    pairRemote: async (url: string, code: string, label: string): Promise<{ ok: boolean; error?: string; profile?: unknown }> => {
      const clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
      if (!r.ok || !r.token) return { ok: false, error: r.error || "配对失败" };
      const prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: new Date().toISOString() };
      await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]);
      await refreshHosts();
      view?.select(prof.id);
      selectedHostId = prof.id;
      activeSessionId = activeProjectPath = null;
      persistActiveTarget();
      return { ok: true };
    },
    removeRemote: async (id: string) => { await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)); await refreshHosts(); },
    workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
    getModels: (sessionId?: string) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
    createSession: (project: string, name?: string, backend?: string) =>
      activate("POST", "/api/sessions", "createSession", { project, backend, name }),
    openSession: (sessionId: string) =>
      activate("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId }, sessionId),
    getSnapshot: (sessionId: string) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "getSnapshot", { sessionId }),
    forkSession: (sessionId: string, entryId?: string) =>
      activate("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }),
    getEntries: (sessionId: string, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
    patchSession: (sessionId: string, name?: string, archived?: boolean) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
    deleteSession: async (sessionId: string) => {
      const host = currentHost();
      const result = await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId });
      for (const panel of panelPorts.values()) {
        const target = panel.view;
        if (target.hostId !== host?.id) continue;
        if (target.sessionId === sessionId) target.select(target.hostId);
        if (target !== view) postToPanel(panel, { t: "session:deleted", hostId: target.hostId, sessionId });
      }
      if (selectedHostId === host?.id && activeSessionId === sessionId) {
        activeSessionId = null;
        persistActiveTarget();
      }
      return result;
    },
    sendPrompt: (sessionId: string, text: string, images: unknown[] = [], steer = false, followUp = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/${steer ? "steer" : "prompt"}`, steer ? "steer" : "prompt", { sessionId, text, images, steer, followUp }, { text, images, steer, followUp }),
    stopSession: (sessionId: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/stop`, "stop", { sessionId }),
    dequeueLast: (sessionId: string) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/queue/last`, "dequeueLast", { sessionId }),
    setModel: (sessionId: string, provider: string, modelId: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/model`, "setModel", { sessionId, provider, modelId }, { provider, modelId }),
    setThinking: (sessionId: string, level: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/thinking`, "setThinking", { sessionId, level }, { level }),
    setMode: (sessionId: string, mode: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/mode`, "setMode", { sessionId, mode }, { mode }),
    compactSession: (sessionId: string, force = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/compact`, "compact", { sessionId, force }, { force }),
    uiResponse: (sessionId: string, requestId: string, decision?: string, value?: string, cancelled = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/ui-response`, "uiResponse", { sessionId, requestId, decision, value, cancelled }, { requestId, decision, value, cancelled }),
    gitChanges: (project: string) => proxyRpc("GET", `/api/git/changes?project=${encodeURIComponent(project)}`, "gitChanges", { project }),
    gitDiff: (project: string, file: string) => proxyRpc("GET", `/api/git/diff?project=${encodeURIComponent(project)}&file=${encodeURIComponent(file)}`, "gitDiff", { project, file }),
    listTabs: panelTabs,
    takeOverTab: async (tabId: number, chatKey: string, label?: string) => {
      if (!view?.sessionId || view.sessionId !== chatKey) throw new Error("请选择接管标签页的会话");
      setTabOwner(tabId, chatKey);
      await ensureTabInChatGroup(tabId, chatKey, label);
      updatePanelTabs();
      return panelTabs();
    },
    inspectPro: async (tabId?: number) => pickOnPage(await targetTabId(tabId), from, runInspectProPick),
    captureRegion: async (tabId?: number) => pickOnPage(await targetTabId(tabId), from, runRegionCapturePick),
    collectMarkdown: async (tabId?: number, scope?: "selection") => {
      return collectTabMd(await targetTabId(tabId), scope ? { scope } : undefined);
    },
    toggleErrorCapture: async (tabId?: number) => {
      const id = await targetTabId(tabId);
      return { attached: await toggleErrorCapture(id), diagnostics: getTabDiagnostics(id) };
    },
    getDiagnostics: async (tabId?: number) => getTabDiagnostics(await targetTabId(tabId)),
    panelCollect: (draft: DraftInput) => deliverCollect(draft, view),
    startTeach: async () => { await startTeachRecording(await targetTabId()); return getTeachState(); },
    stopTeach: stopTeachRecording,
    clearTeach: clearTeachRecording,
    saveShortcut: async (sc: Partial<ShortcutWorkflow>) => {
      await ensureHydrated();
      return saveShortcut({
        id: sc.id || `sc_${Date.now().toString(36)}`,
        slash: String(sc.slash || "workflow").replace(/^\/+/, ""),
        title: sc.title || "工作流",
        domain: sc.domain || "*",
        prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""),
        hostId: sc.hostId ?? (view ? view.hostId : selectedHostId) ?? undefined,
        projectPath: sc.projectPath ?? (view ? view.projectPath : activeProjectPath) ?? undefined,
        sessionId: sc.sessionId ?? (view ? view.sessionId : activeSessionId) ?? undefined,
        steps: sc.steps,
        narration: sc.narration,
        schedule: sc.schedule,
        createdAtMs: sc.createdAtMs || Date.now(),
        updatedAtMs: Date.now()
      });
    },
    deleteShortcut,
    exportGif: async (sessionKey: string) => { const frames = await getRunScreenshots(sessionKey || "default"); return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length }; },
    decideConfirm: (confirmId: string, approved: boolean) => {
      const p = pendingConfirms.get(confirmId);
      if (!p || !ownsApproval(view, p.target)) return false;
      clearTimeout(p.timer); pendingConfirms.delete(confirmId); broadcast({ t: "reverse:confirmClosed", confirmId }); p.resolve(approved); return true;
    },
    setSensitiveDomains: (patterns: string[]) => chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns }),
    openFullTab: () => openOrFocusFullTab(windowId())
  };
}

export type BackgroundRpc = ReturnType<typeof createRpcHandlers>;

chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: true }).catch(() => {});
initDebuggerListeners();
initDownloadListeners();
setDebuggerCallbacks({
  onCdpEvent: (ev) => pushReverseTelemetry("cdpEvent", ev),
  onDetached: (tabId, reason) => pushReverseTelemetry("cdpDetached", { tabId, reason })
});
setDownloadEventListener((event, payload) => pushReverseTelemetry(event, { payload }));
void adoptOrphanDebuggers();

chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
chrome.alarms?.onAlarm?.addListener((alarm) => {
  if (alarm.name !== KEEPALIVE_ALARM) return;
  void ensureHydrated().then(async () => {
    if (reverseWs?.readyState === WebSocket.OPEN) {
      pushReverseTelemetry("ping", { ts: Date.now() });
      return;
    }
    await refreshHosts();
  });
});

setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
nativeRelay.onEvent = ev => {
  for (const { view } of panelPorts.values()) view.nativeFrame(ev);
};
nativeRelay.onReverseCommand = (cmd) => void runReverseCommand("native:local", cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: false, error: err }));

chrome.notifications.onClicked.addListener((notifId) => {
  const act = notifActions.get(notifId);
  if (act) notifActions.delete(notifId);
  chrome.notifications.clear(notifId, () => {});
  void openPanelOrFocus(act?.windowId, act?.tabId);
});

chrome.runtime.onConnect.addListener((port) => {
  if (port.name !== "fufucode-panel") return;
  const id = port.sender?.documentId ?? "default";
  const old = panelPorts.get(id);
  if (old) disconnectPanel(id, old.port);
  const view = new PanelSession(message => {
    try { port.postMessage(message); } catch { disconnectPanel(id, port); }
  }, closeNativeIfUnused);
  const panel: Panel = { port, view, windowId: port.sender?.tab?.windowId };
  panelPorts.set(id, panel);
  // A shortcut or a context-menu picker belongs to one document in the originating window.
  port.onMessage.addListener(message => {
    if (message?.t !== "panel:focus" || panelPorts.get(id) !== panel) return;
    if (typeof message.windowId === "number" && panel.windowId !== message.windowId) {
      panel.windowId = message.windowId;
      updatePanelTabs();
    }
    panelPorts.delete(id);
    panelPorts.set(id, panel);
  });
  port.onDisconnect.addListener(() => disconnectPanel(id, port));
});
chrome.tabs.onCreated.addListener(updatePanelTabs);
chrome.tabs.onRemoved.addListener(updatePanelTabs);
chrome.tabs.onActivated.addListener(updatePanelTabs);
chrome.windows.onFocusChanged.addListener(updatePanelTabs);
chrome.tabs.onCreated.addListener((t) => pushReverseTelemetry("tabCreated", { tab: tabToBrief(t) }));
chrome.tabs.onRemoved.addListener((tabId) => pushReverseTelemetry("tabRemoved", { tabId }));
chrome.tabs.onUpdated.addListener((tabId, info, t) => {
  if (info.status === "complete") void restoreWorkingOverlayIfNeeded(tabId);
  if (info.url || info.title || info.discarded !== undefined || info.groupId !== undefined) updatePanelTabs();
  if (info.status || info.url || info.title || info.discarded !== undefined) {
    pushReverseTelemetry("tabUpdated", { tab: tabToBrief(t) });
  }
});

attachRpcServer(sender => createRpcHandlers(panelPorts.get(sender.documentId ?? "default"), sender.tab), async (msg, sender) => {
  if (msg.t === "overlay:stopRequested") {
    await ensureHydrated();
    const id = sender.tab?.id ? getTabOwner(sender.tab.id) : null;
    const host = getReverseHost();
    if (id && host) await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(id)}/stop`, "stop", { sessionId: id }).catch(() => {});
    return { ok: true };
  }
  if (msg.t === "overlay:viewConfirmRequested") {
    await openPanelOrFocus(sender.tab?.windowId, sender.tab?.id);
    return { ok: true };
  }
  if (msg.t === "recorder:step") { await appendRecordedStep(msg.step as never); return { ok: true }; }
  return undefined;
});

const triggerCmdOrMenu = async (kind: string, tab: chrome.tabs.Tab, selText?: string) => {
  if (!tab.id || isRestrictedTabUrl(tab.url)) return;
  const panel = draftPanel(tab.windowId);
  const sessionId = panel?.view.sessionId, hostId = panel?.view.hostId;
  const sameTarget = () => panel?.view.sessionId === sessionId && panel?.view.hostId === hostId;
  const postDraft = (message: object) => {
    if (!panel) return false;
    if (!sameTarget() || !postToPanel(panel, { ...message, hostId, sessionId }))
      throw new Error("目标会话已切换或关闭，请重新拾取");
    return true;
  };
  if (kind === "capture-region") {
    const c = await pickOnPage(tab.id, undefined, runRegionCapturePick);
    if (!c.cancelled && c.dataUrl) {
      const att = { dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") };
      if (!postDraft({ t: "draft:attachment", ...att })) {
        await draftInbox.enqueue(tab.windowId, { attachment: att });
        let opened = false;
        if (tab.windowId !== undefined && chrome.sidePanel?.open) {
          opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => true).catch(() => false);
        }
        if (!opened) {
          const nid = await notifyUser("截图已放入待发草稿", "点击通知打开 FuFuCode 侧栏查看并发送", 1);
          if (nid) notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    }
  } else if (kind === "inspect-element") {
    const i = await pickOnPage(tab.id, undefined, runInspectProPick);
    if (!("cancelled" in i)) {
      if (!postDraft({ t: "draft:inspect", inspect: i })) {
        await draftInbox.enqueue(tab.windowId, { inspect: i });
        let opened = false;
        if (tab.windowId !== undefined && chrome.sidePanel?.open) {
          opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => true).catch(() => false);
        }
        if (!opened) {
          const nid = await notifyUser("元素拾取已放入待发草稿", `<${i.tagName}> ${i.selector}（点击通知打开侧栏）`, 1);
          if (nid) notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    }
  }
  else if (kind === "send-selection" && selText) await deliverCollect({ title: tab.title || "选中", url: redactUrl(tab.url || ""), kind: "划词", content: redactText(selText) }, panel?.view);
  else if (kind === "collect-page") {
    const page = await collectTabMd(tab.id);
    if (!sameTarget()) throw new Error("目标会话已切换，请重新采集");
    await deliverCollect({ ...page, kind: "整页 Markdown" }, panel?.view);
  }
};

chrome.commands.onCommand.addListener(async (cmd) => {
  if (cmd === "open-fulltab") return void openOrFocusFullTab();
  const t = await activeTab(); if (t) void triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("操作失败", String(e), 2));
});

const regMenus = () => chrome.contextMenus.removeAll(() => {
  chrome.contextMenus.create({ id: "send-selection", title: "发送选中内容到 FuFuCode", contexts: ["selection"] });
  chrome.contextMenus.create({ id: "collect-page", title: "采集整页 Markdown 到 FuFuCode", contexts: ["page"] });
  chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro 拾取元素", contexts: ["page", "selection"] });
  chrome.contextMenus.create({ id: "capture-region", title: "区域截图与标注", contexts: ["page"] });
});
const onBootOrInstall = () => {
  regMenus();
  chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  void ensureHydrated().then(() => refreshHosts());
};
chrome.runtime.onInstalled.addListener(onBootOrInstall);
chrome.runtime.onStartup.addListener(onBootOrInstall);
chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("采集失败", String(e), 2)));

initScheduleListener(async (sc) => {
  await ensureHydrated();
  await refreshHosts();
  const host = sc.hostId ? hostsCache.find(h => h.id === sc.hostId || h.hostId === sc.hostId) : getHost();
  const sid = sc.sessionId || activeSessionId;
  if (!host) throw new Error("未找到可用的 FuFuCode 宿主（请检查连接状态）");
  if (!sid) throw new Error("未绑定或打开任何目标会话（请在侧栏打开一次会话后重新保存定时任务）");
  const t = await activeTab();
  const pre = t && !isRestrictedTabUrl(t.url) ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />\n\n` : "";
  await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(sid)}/prompt`, "prompt", {
    sessionId: sid, text: pre + sc.prompt, images: [], steer: false, followUp: false
  }, { text: pre + sc.prompt, images: [], steer: false, followUp: false });
});
void syncAllShortcutAlarms();
void ensureHydrated();
