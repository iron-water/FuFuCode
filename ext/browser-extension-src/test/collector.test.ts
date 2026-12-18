import { describe, expect, it } from "bun:test";

/* ------------------------------------------------------------------ *
 * 极简假 DOM：只覆盖 collector 用到的 API（nodeType / textContent /
 * childNodes / getAttribute / querySelector(All) / closest / children /
 * shadowRoot / hidden），无需引入 jsdom。
 * ------------------------------------------------------------------ */

const NODE_ELEMENT = 1;
const NODE_TEXT = 3;

class FText {
  readonly nodeType = NODE_TEXT;
  parentElement: FEl | null = null;
  constructor(private readonly data: string) {}
  get textContent(): string { return this.data; }
  get childNodes(): FText[] { return []; }
}

class FEl {
  readonly nodeType = NODE_ELEMENT;
  parentElement: FEl | null = null;
  childNodes: (FEl | FText)[] = [];
  attrs = new Map<string, string>();
  hidden = false;
  shadowRoot: { textContent?: string } | null = null;

  constructor(public readonly tagName: string) {}

  get id(): string { return this.attrs.get("id") ?? ""; }
  get className(): string { return this.attrs.get("class") ?? ""; }
  get children(): FEl[] { return this.childNodes.filter((n): n is FEl => n instanceof FEl); }
  get textContent(): string { return this.childNodes.map((n) => n.textContent).join(""); }

  getAttribute(name: string): string | null { return this.attrs.get(name) ?? null; }

  append(...nodes: (FEl | FText | string)[]): this {
    for (const n of nodes) {
      const node = typeof n === "string" ? new FText(n) : n;
      node.parentElement = this;
      this.childNodes.push(node);
    }
    return this;
  }

  matches(selector: string): boolean { return splitSelector(selector).some((s) => matchesSimple(this, s)); }

  closest(selector: string): FEl | null {
    let cur: FEl | null = this;
    while (cur) {
      if (cur.matches(selector)) return cur;
      cur = cur.parentElement;
    }
    return null;
  }

  querySelectorAll(selector: string): FEl[] {
    const parts = splitSelector(selector);
    const out: FEl[] = [];
    const walk = (el: FEl) => {
      for (const c of el.children) {
        if (parts.some((p) => matchesSimple(c, p))) out.push(c);
        walk(c);
      }
    };
    walk(this);
    return out;
  }

  querySelector(selector: string): FEl | null { return this.querySelectorAll(selector)[0] ?? null; }
}

const SIMPLE_SELECTOR = /^([a-zA-Z][\w-]*)?((?:[#.][\w-]+|\[[a-zA-Z_][\w-]*(?:=(?:"[^"]*"|'[^']*'|[^\]"']*))?\])*)$/;

function splitSelector(selector: string): string[] {
  const parts = selector.split(",").map((p) => p.trim());
  for (const p of parts) {
    if (!p || !SIMPLE_SELECTOR.test(p)) throw new Error(`SyntaxError: '${selector}' is not a valid selector`);
  }
  return parts;
}

function matchesSimple(el: FEl, sel: string): boolean {
  const tag = /^[a-zA-Z][\w-]*/.exec(sel)?.[0] ?? "";
  if (tag && el.tagName.toLowerCase() !== tag.toLowerCase()) return false;
  const rest = sel.slice(tag.length);
  const token = /[#.][\w-]+|\[[a-zA-Z_][\w-]*(?:=(?:"[^"]*"|'[^']*'|[^\]"']*))?\]/g;
  let consumed = 0;
  let m: RegExpExecArray | null;
  while ((m = token.exec(rest))) {
    const t = m[0];
    consumed += t.length;
    if (t[0] === "#") {
      if (el.id !== t.slice(1)) return false;
    } else if (t[0] === ".") {
      if (!el.className.split(/\s+/).includes(t.slice(1))) return false;
    } else {
      const inner = /^\[([a-zA-Z_][\w-]*)(?:=(?:"([^"]*)"|'([^']*)'|([^\]"']*)))?\]$/.exec(t)!;
      const value = el.getAttribute(inner[1]);
      if (value === null) return false;
      const expected = inner[2] ?? inner[3] ?? inner[4];
      if (expected !== undefined && value !== expected) return false;
    }
  }
  return consumed === rest.length;
}

let docRoot: FEl | null = null;

function docQuery(selector: string): FEl[] {
  const parts = splitSelector(selector);
  const out: FEl[] = [];
  const walk = (el: FEl) => {
    if (parts.some((p) => matchesSimple(el, p))) out.push(el);
    for (const c of el.children) walk(c);
  };
  if (docRoot) walk(docRoot);
  return out;
}

function installDocument(title: string, html: FEl): void {
  docRoot = html;
  (globalThis as unknown as { document: unknown }).document = {
    title,
    documentElement: html,
    body: html.querySelector("body") ?? html,
    querySelector: (sel: string) => docQuery(sel)[0] ?? null,
    querySelectorAll: (sel: string) => docQuery(sel),
    getElementById: (id: string) => docQuery(`#${id}`)[0] ?? null
  };
}

function el(tag: string, attrs: Record<string, string> = {}, ...kids: (FEl | string)[]): FEl {
  const node = new FEl(tag.toUpperCase());
  for (const [k, v] of Object.entries(attrs)) node.attrs.set(k, v);
  node.append(...kids);
  return node;
}

/* ------------------------------------------------------------------ *
 * 全局桩 + 模块加载（挂载点 window.__fufucodeCollect）
 * ------------------------------------------------------------------ */

let selectedText = "";
const fakeWindow: { getSelection: () => { toString: () => string }; __fufucodeCollect?: (options?: unknown) => any } = {
  getSelection: () => ({ toString: () => selectedText })
};

Object.assign(globalThis, {
  window: fakeWindow,
  location: { href: "https://example.test/page?token=abc", hostname: "example.test" },
  Node: { ELEMENT_NODE: NODE_ELEMENT, TEXT_NODE: NODE_TEXT },
  getComputedStyle: () => ({ display: "block" })
});

const { collect } = await import("../src/content/collector");

const LONG_TEXT = "正文段落 ".repeat(40); // > 180 字符，命中 pickMainRoot 的显式主容器阈值

function mainPage(): void {
  const overlay = el("vite-error-overlay");
  overlay.shadowRoot = { textContent: "Vite dev server error: boom" };
  const html = el("html", {},
    el("body", {},
      el("nav", {}, "Home About Contact"),
      el("article", { class: "markdown-body" },
        el("h1", {}, "Demo Title"),
        el("p", {}, LONG_TEXT),
        el("p", {}, "链接 ", el("a", { href: "/docs?token=abc123" }, "docs")),
        el("img", { src: "/pic.png?api_key=zzz", alt: "pic" })
      ),
      el("div", { id: "target" },
        el("h2", {}, "Target Heading"),
        el("p", {}, "target body text")
      ),
      el("div", { id: "empty" }),
      overlay
    )
  );
  installDocument("Demo Page", html);
  selectedText = "hello selection";
}

describe("collector: __fufucodeCollect 作用域契约", () => {
  it("无参调用保留原有手动模式：正文 + 选区 + 开发错误，且固定五字段", () => {
    mainPage();
    const r = collect();
    expect(Object.keys(r).sort()).toEqual(["devErrors", "markdown", "selection", "title", "url"]);
    expect(r.title).toBe("Demo Page");
    expect(r.url).toBe("https://example.test/page?token=%5BREDACTED%5D");
    expect(r.selection).toBe("hello selection");
    expect(r.markdown).toContain("# Demo Title");
    expect(r.devErrors.length).toBe(1);
    expect(r.devErrors[0]).toContain("vite-error-overlay");
  });

  it("显式 page 只出正文（不带选区），仍读开发错误，链接与图片 URL 脱敏", () => {
    mainPage();
    const r = collect({ scope: "page" });
    expect(r.selection).toBe("");
    expect(r.markdown).toContain("# Demo Title");
    expect(r.markdown).toContain("[docs](https://example.test/docs?token=%5BREDACTED%5D)");
    expect(r.markdown).not.toContain("abc123");
    expect(r.markdown).toContain("![pic](https://example.test/pic.png?api_key=%5BREDACTED%5D)");
    expect(r.markdown).not.toContain("Home About");
    expect(r.devErrors.length).toBe(1);
  });

  it("显式 selection 只出选区（selection 字段），markdown 为空且不读开发错误", () => {
    mainPage();
    selectedText = "  only this snippet  ";
    const r = collect({ scope: "selection" });
    expect(r.selection).toBe("only this snippet");
    expect(r.markdown).toBe("");
    expect(r.devErrors).toEqual([]);
  });

  it("selection 空选区报错，不回落整页", () => {
    mainPage();
    selectedText = "   ";
    expect(() => collect({ scope: "selection" })).toThrow(/没有选中文本/);
  });

  it("显式 element 只出命中元素，不读开发错误", () => {
    mainPage();
    const r = collect({ scope: "element", selector: "#target" });
    expect(r.markdown).toContain("## Target Heading");
    expect(r.markdown).toContain("target body text");
    expect(r.markdown).not.toContain("Demo Title");
    expect(r.selection).toBe("");
    expect(r.devErrors).toEqual([]);
  });

  it("element 的缺 selector / 空 selector / 非法 / 未命中 / 空内容都报错，不回落整页", () => {
    mainPage();
    expect(() => collect({ scope: "element" })).toThrow(/需要提供非空的 CSS selector/);
    expect(() => collect({ scope: "element", selector: "   " })).toThrow(/需要提供非空的 CSS selector/);
    expect(() => collect({ scope: "element", selector: "div[" })).toThrow(/无效的 CSS selector/);
    expect(() => collect({ scope: "element", selector: "#nope" })).toThrow(/未命中任何元素/);
    expect(() => collect({ scope: "element", selector: "#empty" })).toThrow(/没有可读内容/);
  });

  it("非法 scope 与「只给 selector 不给 scope」都报错", () => {
    mainPage();
    expect(() => collect({ scope: "full" as never })).toThrow(/不支持的 scope/);
    expect(() => collect({ selector: "#target" })).toThrow(/scope="element"/);
  });

  it("page 空正文报错，无参手动模式仍按旧行为返回空 markdown", () => {
    installDocument("Blank", el("html", {}, el("body", {}, el("p", {}, ""))));
    expect(() => collect({ scope: "page" })).toThrow(/未提取到正文内容/);
    expect(collect().markdown).toBe("");
  });

  it("保留限长：markdown ≤ 48000、selection ≤ 12000", () => {
    installDocument("Huge", el("html", {}, el("body", {}, el("article", {}, el("p", {}, "A".repeat(60000))))));
    expect(collect({ scope: "page" }).markdown.length).toBe(48000);

    selectedText = "B".repeat(20000);
    expect(collect({ scope: "selection" }).selection.length).toBe(12000);
  });

  it("window.__fufucodeCollect 挂载并可带 options 调用", () => {
    mainPage();
    expect(typeof fakeWindow.__fufucodeCollect).toBe("function");
    selectedText = "via window";
    expect(fakeWindow.__fufucodeCollect?.({ scope: "selection" }).selection).toBe("via window");
    expect(fakeWindow.__fufucodeCollect?.().selection).toBe("via window");
  });
});
