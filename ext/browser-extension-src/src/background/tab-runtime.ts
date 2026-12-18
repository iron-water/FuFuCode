export const DEFAULT_SCRIPT_TIMEOUT_MS = 8_000;
export const DEFAULT_OVERLAY_TIMEOUT_MS = 800;
export const DEFAULT_CDP_TIMEOUT_MS = 15_000;
export const DEFAULT_WAKE_TIMEOUT_MS = 8_000;

export function withTimeout<T>(promise: Promise<T>, ms: number, label: string): Promise<T> {
  if (!Number.isFinite(ms) || ms <= 0) return promise;
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => {
      reject(new Error(`${label} 超时（${Math.round(ms / 1000)}s）`));
    }, ms);
    promise.then(
      (v) => { clearTimeout(timer); resolve(v); },
      (e) => { clearTimeout(timer); reject(e); }
    );
  });
}

export function isTabFrozen(tab: { frozen?: boolean } | null | undefined): boolean {
  return Boolean(tab && (tab as { frozen?: boolean }).frozen === true);
}

export const isRestrictedTabUrl = (url?: string) =>
  !url ||
  /^(chrome|edge|about|chrome-extension|extension|devtools|view-source|chrome-untrusted|edge-untrusted):|^https:\/\/(chromewebstore\.google\.com|chrome\.google\.com\/webstore|microsoftedge\.microsoft\.com\/addons|ntp\.msn\.(com|cn)\/)/i.test(url);

export function isScriptRestrictionError(err: unknown): boolean {
  const msg = err instanceof Error ? err.message : String(err ?? "");
  return /cannot be scripted|extensions gallery|Cannot access (?:a |contents of )|受保护|restricted/i.test(msg);
}

const ALWAYS_READONLY_ACTIONS = new Set([
  "state",
  "snapshot",
  "aria_snapshot",
  "get_dom",
  "collect",
  "cdp_targets",
  "cdp_detach",
  "tabs",
  "screenshot",
  "pdf",
  "console",
  "network",
]);

export function isReadOnlyBrowserAction(action: string, args?: Record<string, unknown>): boolean {
  const act = action.toLowerCase();
  if (ALWAYS_READONLY_ACTIONS.has(act)) return true;
  if (act === "cookies" || act === "storage") {
    const op = String(args?.op || "get").toLowerCase();
    return op === "get";
  }
  if (act === "downloads") {
    const op = String(args?.op || "list").toLowerCase();
    return op === "list";
  }
  if (act === "dialog") {
    return args?.status === true;
  }
  return false;
}

export function resolveCommandTimeoutMs(action: string, args?: Record<string, unknown>): number {
  const act = action.toLowerCase();
  let extraMs = 0;
  if (["wait", "navigate", "open_url", "open_tab", "back", "forward", "reload", "download", "downloads"].includes(act)) {
    const candidate = Number(args?.timeoutMs ?? args?.ms ?? 0);
    if (Number.isFinite(candidate) && candidate > 0) extraMs = candidate;
  }
  if (extraMs > 0) return Math.min(75_000, Math.max(20_000, extraMs + 12_000));
  return 22_000;
}

export interface TabCandidate {
  id?: number;
  url?: string;
  active?: boolean;
  frozen?: boolean;
  discarded?: boolean;
  lastAccessed?: number;
  windowId?: number;
}

/**
 * Multi-window active tab resolver:
 * 1) focused window's active non-restricted awake (non-frozen & non-discarded) tab
 * 2) any normal window's active non-restricted awake tab
 * 3) focused window's active non-restricted tab
 * 4) any normal window's active non-restricted tab
 * 5) any normal window's non-restricted awake tab, then any non-restricted tab
 * 6) focused tab / first active tab (lets `state` report restrictedActiveTab + full tab list)
 */
export function pickPreferredActiveTab<T extends TabCandidate>(
  focused: T | null,
  normalActives: readonly T[],
  allNormalTabs: readonly T[],
  isRestricted: (url?: string) => boolean
): T | null {
  const isUsable = (t: T | null | undefined): t is T => Boolean(t && typeof t.id === "number" && !isRestricted(t.url));
  const isAwake = (t: T): boolean => !isTabFrozen(t) && t.discarded !== true;

  if (isUsable(focused) && isAwake(focused)) return focused;
  const awakeActive = normalActives.find((t) => isUsable(t) && isAwake(t));
  if (awakeActive) return awakeActive;
  if (isUsable(focused)) return focused;
  const anyActive = normalActives.find((t) => isUsable(t));
  if (anyActive) return anyActive;
  const anyAwake = allNormalTabs.find((t) => isUsable(t) && isAwake(t));
  if (anyAwake) return anyAwake;
  const anyUsable = allNormalTabs.find((t) => isUsable(t));
  if (anyUsable) return anyUsable;
  return focused ?? normalActives[0] ?? null;
}

// WEB follows its own window. Explicit pins may still reference other windows.
// FUMO calls without a window keep the browser-wide active-tab policy.
export function resolveTabContext<T extends TabCandidate>(focused: T | null, normal: readonly T[], windowId?: number) {
  const candidates = windowId === undefined ? normal : normal.filter(t => t.windowId === windowId);
  const active = candidates.filter(t => t.active);
  const current = windowId === undefined ? focused : active[0] ?? null;
  const previous = current?.url?.startsWith("chrome-extension://")
    ? candidates.filter(t => t.windowId === current.windowId && !isRestrictedTabUrl(t.url))
        .sort((a, b) => (b.lastAccessed ?? 0) - (a.lastAccessed ?? 0))[0]
    : undefined;
  const target = pickPreferredActiveTab(previous ?? current, active, candidates, isRestrictedTabUrl);
  return { target, pages: normal.filter((t): t is T & { id: number } => typeof t.id === "number" && !isRestrictedTabUrl(t.url)) };
}

export async function reloadDiscardedTab(tabId: number, timeoutMs = DEFAULT_WAKE_TIMEOUT_MS): Promise<chrome.tabs.Tab | null> {
  let settled = false;
  let onUpdated: ((id: number, change: chrome.tabs.TabChangeInfo) => void) | null = null;
  const loaded = new Promise<void>((resolve) => {
    const finish = () => {
      if (settled) return;
      settled = true;
      if (onUpdated) chrome.tabs.onUpdated.removeListener(onUpdated);
      resolve();
    };
    onUpdated = (id, change) => {
      if (id !== tabId) return;
      if (change.status === "complete") finish();
    };
    chrome.tabs.onUpdated.addListener(onUpdated);
    setTimeout(finish, timeoutMs);
  });
  try {
    await chrome.tabs.reload(tabId);
    await loaded;
  } finally {
    if (onUpdated) chrome.tabs.onUpdated.removeListener(onUpdated);
  }
  return chrome.tabs.get(tabId).catch(() => null);
}
