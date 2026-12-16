import type { RelayHostEndpoint } from "../shared/protocol";

export function isReverseCapableHost(host: RelayHostEndpoint | null | undefined): host is RelayHostEndpoint {
  return Boolean(host && host.hostType !== "native" && /^https?:\/\//i.test(host.url || ""));
}

export function reverseHostKey(host: RelayHostEndpoint | null | undefined): string | null {
  if (!isReverseCapableHost(host)) return null;
  return `${host.id}|${host.url}|${host.token || ""}`;
}

/**
 * 为反向浏览器控制选择目标宿主（与侧栏会话宿主解耦）：
 * Labmen 统一由 FumoHost 托管 /api/reverse-browser，Native Host 不再推送反向命令；
 * 因此永远优先选择活跃的 HTTP/WS 宿主（host > app/fui > remote），绝不卡死在 native:local。
 */
export function pickReverseHost(
  hosts: RelayHostEndpoint[],
  preferredHostId?: string | null
): RelayHostEndpoint | null {
  const candidates = hosts.filter(isReverseCapableHost);
  if (!candidates.length) return null;
  if (preferredHostId) {
    const preferred = candidates.find((h) => h.id === preferredHostId);
    if (preferred) return preferred;
  }
  return (
    candidates.find((h) => h.hostType === "host") ??
    candidates.find((h) => h.hostType === "app" || h.hostType === "fui") ??
    candidates[0] ??
    null
  );
}
