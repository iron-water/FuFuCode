import type { CollectOptions, CollectResult } from "../content/collector";
import { ensureScriptInjected, executeScriptSafe, isRestrictedTabUrl } from "./tab-groups";

export function collectOptions(args: Record<string, unknown>): CollectOptions {
  const scope = args.scope === undefined ? "page" : args.scope;
  if (scope !== "page" && scope !== "selection" && scope !== "element") throw new Error("scope 必须是 page、selection 或 element");
  if (scope !== "element") {
    if (args.selector !== undefined) throw new Error('指定 selector 时请使用 scope="element"');
    return { scope };
  }
  if (typeof args.selector !== "string" || !args.selector.trim()) throw new Error("采集元素需要 CSS selector");
  return { scope, selector: args.selector.trim() };
}

// The agent and explicit user actions use the same isolated-world collector. No panel is needed.
export async function collectTabMd(tabId: number, options?: CollectOptions, authorizedUrl?: string) {
  const tab = await chrome.tabs.get(tabId);
  if (authorizedUrl && authorizedUrl !== tab.url) throw new Error("目标网页已切换，请重新采集");
  if (isRestrictedTabUrl(tab.url)) throw new Error("无法采集浏览器受保护页面");
  await ensureScriptInjected(tabId, ["content/collector.js"]);
  const [{ result } = {}] = await executeScriptSafe<{ value?: CollectResult; error?: string }>(tabId, {
    args: [options ?? null, tab.url],
    func: (spec: CollectOptions | null, expectedUrl: string) => {
      try {
        if (location.href !== expectedUrl) return { error: "目标网页已切换，请重新采集" };
        return { value: window.__fufucodeCollect?.(spec ?? undefined) };
      } catch (err) {
        return { error: err instanceof Error ? err.message : String(err) };
      }
    }
  });
  const col = result?.value;
  if (!col) throw new Error(result?.error || "页面提纯失败");
  const content = options?.scope === "selection" ? col.selection : options ? col.markdown : [
    col.devErrors.length ? "## 开发服务器报错\n" + col.devErrors.join("\n") : "",
    col.selection ? "## 选中文本\n" + col.selection : "",
    col.markdown ? "## 正文 Markdown\n" + col.markdown : ""
  ].filter(Boolean).join("\n\n");
  return { title: col.title, url: col.url, content, devErrors: col.devErrors };
}
