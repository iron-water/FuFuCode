import { redactText, redactUrl } from "../shared/redaction";

/** collect 的取值域：page=只正文 / selection=只选区 / element=只命中元素。 */
export type CollectScope = "page" | "selection" | "element";

export interface CollectOptions {
  /**
   * 省略 scope（或整个 options 省略）= 原有手动模式：正文 + 当前选区 + 开发错误浮层。
   * 显式 page = 只出正文；selection = 只出选区；element = 只出命中元素（需 selector）。
   */
  scope?: CollectScope;
  /** 仅 scope="element" 使用；空 / 非法 / 未命中一律报错，绝不回落整页。 */
  selector?: string;
}

export interface CollectResult {
  title: string;
  url: string;
  selection: string;
  markdown: string;
  devErrors: string[];
}

declare global {
  interface Window {
    __fufucodeCollect?: (options?: CollectOptions) => CollectResult;
  }
}

const SELECTION_MAX = 12000;
const MARKDOWN_MAX = 48000;
const SKIP = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "SVG", "NAV", "FOOTER", "ASIDE", "IFRAME", "TEMPLATE"]);

/** 显式 scope 下的失败必须说清原因（空 / 无效 / 未命中），不允许静默回落整页。 */
function fail(message: string): never {
  throw new Error(`collect: ${message}`);
}

function scrapeDevErrorOverlays(): string[] {
  const out: string[] = [];
  document.querySelectorAll("vite-error-overlay, nextjs-portal").forEach((el) => {
    const t = el.shadowRoot?.textContent?.trim();
    if (t) out.push(`[${el.tagName.toLowerCase()}]\n${t.slice(0, 3000)}`);
  });
  const wp = document.getElementById("webpack-dev-server-client-overlay");
  if (wp) {
    try {
      const t = (wp.tagName === "IFRAME" ? (wp as HTMLIFrameElement).contentDocument?.body?.innerText : wp.textContent)?.trim();
      if (t) out.push(`[webpack-overlay]\n${t.slice(0, 3000)}`);
    } catch {
      out.push("[webpack-overlay active]");
    }
  }
  const blazor = document.getElementById("blazor-error-ui");
  if (blazor && getComputedStyle(blazor).display !== "none" && blazor.textContent?.trim()) {
    out.push(`[blazor-error]\n${blazor.textContent.trim().slice(0, 1500)}`);
  }
  return out.map(redactText);
}

function pickMainRoot(): Element {
  const explicit = document.querySelector("article, main, [role='main'], .markdown-body");
  if (explicit && (explicit.textContent?.trim().length ?? 0) > 180) return explicit;
  let best: Element = document.body || document.documentElement;
  let bestScore = -1;
  document.querySelectorAll("section, div, article, main").forEach((el) => {
    if (SKIP.has(el.tagName)) return;
    let textLen = 0, blockCount = 0;
    el.querySelectorAll("p, pre, h1, h2, h3").forEach((c) => {
      if (c.closest("nav, footer, aside")) return;
      const len = c.textContent?.trim().length ?? 0;
      if (len > 10) { textLen += Math.min(600, len); blockCount++; }
    });
    if (!blockCount) return;
    const total = Math.max(1, el.textContent?.length ?? 1);
    const density = textLen / total;
    const score = textLen * (0.4 + Math.min(1, density));
    if (score > bestScore) { bestScore = score; best = el; }
  });
  return best;
}

function nodeToMd(node: Node, listDepth = 0): string {
  if (node.nodeType === Node.TEXT_NODE) return (node.textContent || "").replace(/\s+/g, " ");
  if (node.nodeType !== Node.ELEMENT_NODE) return "";
  const el = node as Element;
  if (SKIP.has(el.tagName) || (el as HTMLElement).hidden) return "";
  const children = (d = listDepth) => Array.from(el.childNodes).map((c) => nodeToMd(c, d)).join("");
  const tag = el.tagName;
  if (/^H[1-6]$/.test(tag)) return `\n\n${"#".repeat(+tag[1])} ${children().trim()}\n\n`;
  if (tag === "PRE") {
    const code = el.querySelector("code");
    const lang = /language-([\w-]+)/.exec(code?.className || el.className)?.[1] || "";
    return `\n\n\`\`\`${lang}\n${(code || el).textContent?.trim() || ""}\n\`\`\`\n\n`;
  }
  if (tag === "CODE") return `\`${el.textContent || ""}\``;
  if (tag === "A") {
    const href = el.getAttribute("href");
    const txt = children().trim();
    if (!href || href.startsWith("javascript:")) return txt;
    try { return `[${txt || href}](${redactUrl(new URL(href, location.href).href)})`; }
    catch { return txt; }
  }
  if (tag === "IMG") {
    const src = el.getAttribute("src");
    if (!src) return "";
    try { return `![${el.getAttribute("alt") || ""}](${redactUrl(new URL(src, location.href).href)})`; }
    catch { return `![${el.getAttribute("alt") || ""}](${redactText(src)})`; }
  }
  if (tag === "STRONG" || tag === "B") return `**${children().trim()}**`;
  if (tag === "EM" || tag === "I") return `*${children().trim()}*`;
  if (tag === "BR") return "\n";
  if (tag === "HR") return "\n\n---\n\n";
  if (tag === "BLOCKQUOTE") return `\n\n${children().trim().split("\n").map((l) => `> ${l}`).join("\n")}\n\n`;
  if (tag === "UL" || tag === "OL") return `\n${children(listDepth + 1)}\n`;
  if (tag === "LI") {
    const idx = el.parentElement?.tagName === "OL" ? `${Array.from(el.parentElement.children).indexOf(el) + 1}. ` : "- ";
    return `${"  ".repeat(Math.max(0, listDepth - 1))}${idx}${children().trim()}\n`;
  }
  if (tag === "TABLE") {
    const rows = Array.from(el.querySelectorAll("tr")).map((tr) =>
      Array.from(tr.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|"))
    ).filter((r) => r.length > 0);
    if (!rows.length) return "";
    const cols = Math.max(...rows.map((r) => r.length));
    const pad = (r: string[]) => `| ${Array.from({ length: cols }, (_, i) => r[i] ?? "").join(" | ")} |`;
    const sep = `| ${Array.from({ length: cols }, () => "---").join(" | ")} |`;
    return `\n\n${[pad(rows[0]), sep, ...rows.slice(1).map(pad)].join("\n")}\n\n`;
  }
  if (tag === "TR") {
    const cells = Array.from(el.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|"));
    return `| ${cells.join(" | ")} |\n`;
  }
  if (/^(P|DIV|SECTION|ARTICLE|HEADER)$/.test(tag)) return `\n\n${children().trim()}\n\n`;
  return children();
}

function capText(s: string, max: number): string {
  return s.length > max ? s.slice(0, max) : s;
}

/** 整页正文：主容器 → Markdown → 脱敏 → 限长。 */
function pageMarkdown(): string {
  return capText(redactText(nodeToMd(pickMainRoot()).replace(/\n{3,}/g, "\n\n").trim()), MARKDOWN_MAX);
}

/** 指定元素正文：同一套 Markdown 渲染与脱敏，不拼接页面其它区域。 */
function elementMarkdown(el: Element): string {
  return capText(redactText(nodeToMd(el).replace(/\n{3,}/g, "\n\n").trim()), MARKDOWN_MAX);
}

/** 当前选区：只取 window.getSelection()，空选区返回空串（由调用方决定是否报错）。 */
function currentSelection(): string {
  return capText(redactText((window.getSelection()?.toString() || "").trim()), SELECTION_MAX);
}

type ResolvedScope = CollectScope | "manual";

function normalizeOptions(options?: CollectOptions | null): { scope: ResolvedScope; selector: string } {
  if (options === undefined || options === null) return { scope: "manual", selector: "" };
  if (typeof options !== "object") fail("options 必须是对象，形如 { scope, selector }");
  const rawScope = (options as CollectOptions).scope;
  const rawSelector = (options as CollectOptions).selector;
  const selector = typeof rawSelector === "string" ? rawSelector.trim() : "";
  if (rawScope === undefined || rawScope === null) {
    if (selector) fail('传入 selector 时必须显式指定 scope="element"');
    return { scope: "manual", selector: "" };
  }
  if (rawScope !== "page" && rawScope !== "selection" && rawScope !== "element") {
    fail(`不支持的 scope "${String(rawScope)}"（可选 page / selection / element）`);
  }
  return { scope: rawScope, selector };
}

function resolveElement(selector: string): Element {
  if (!selector) fail('scope="element" 需要提供非空的 CSS selector');
  let el: Element | null = null;
  try {
    el = document.querySelector(selector);
  } catch (e) {
    fail(`无效的 CSS selector "${selector}"（${e instanceof Error ? e.message : String(e)}）`);
  }
  if (!el) fail(`选择器 "${selector}" 未命中任何元素`);
  return el;
}

/**
 * 页面取文唯一入口：返回固定五字段 { title, url, selection, markdown, devErrors }。
 *  - 无参 / {} / 无 scope：原有手动模式（正文 + 选区 + 开发错误浮层），行为与旧版一致。
 *  - scope="page"：只出正文（selection 为空），仍读开发错误浮层。
 *  - scope="selection"：只出选区（selection 字段，markdown 为空），不读开发错误。
 *  - scope="element"：只出命中元素（markdown 字段），不读开发错误。
 * 显式 scope 下的空 / 无效 / 未命中直接抛错，绝不回落整页。
 */
export function collect(options?: CollectOptions): CollectResult {
  const { scope, selector } = normalizeOptions(options);
  const title = document.title || location.hostname;
  const url = redactUrl(location.href);

  if (scope === "manual") {
    return { title, url, selection: currentSelection(), markdown: pageMarkdown(), devErrors: scrapeDevErrorOverlays() };
  }
  if (scope === "page") {
    const markdown = pageMarkdown();
    if (!markdown) fail('未提取到正文内容（scope="page"）');
    return { title, url, selection: "", markdown, devErrors: scrapeDevErrorOverlays() };
  }
  if (scope === "selection") {
    const selection = currentSelection();
    if (!selection) fail('当前页面没有选中文本（scope="selection"）');
    return { title, url, selection, markdown: "", devErrors: [] };
  }
  const element = resolveElement(selector);
  const markdown = elementMarkdown(element);
  if (!markdown) fail(`元素 "${selector}" 内没有可读内容`);
  return { title, url, selection: "", markdown, devErrors: [] };
}

if (typeof window !== "undefined") window.__fufucodeCollect = collect;
