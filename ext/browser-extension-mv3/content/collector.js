"use strict";
(() => {
  // src/shared/redaction.ts
  var SECRET_QUERY = /* @__PURE__ */ new Set([
    "token",
    "access_token",
    "id_token",
    "refresh_token",
    "api_key",
    "apikey",
    "key",
    "secret",
    "password",
    "passwd",
    "code",
    "auth",
    "signature",
    "x-amz-signature",
    "x-amz-security-token"
  ]);
  function redactText(s) {
    return s && s.replace(/\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*/gi, "$1 [REDACTED]").replace(/\b(sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{24,}|AKIA[0-9A-Z]{16})\b/g, "[REDACTED_TOKEN]").replace(/("(?:password|passwd|secret|token|apiKey|api_key|accessToken|access_token|refreshToken|authorization|cookie)"\s*:\s*")([^"]*)(")/gi, "$1[REDACTED]$3").replace(/(https?:\/\/)([^/\s:@]+):([^/\s@]+)@/gi, "$1[REDACTED]:[REDACTED]@");
  }
  function redactUrl(rawUrl) {
    if (!rawUrl) return rawUrl;
    try {
      let u = new URL(rawUrl);
      (u.username || u.password) && (u.username = u.username ? "[REDACTED]" : "", u.password = u.password ? "[REDACTED]" : "");
      for (let k of Array.from(u.searchParams.keys()))
        SECRET_QUERY.has(k.toLowerCase()) && u.searchParams.set(k, "[REDACTED]");
      return redactText(u.toString());
    } catch {
      return redactText(rawUrl);
    }
  }

  // src/content/collector.ts
  var SELECTION_MAX = 12e3, MARKDOWN_MAX = 48e3, SKIP = /* @__PURE__ */ new Set(["SCRIPT", "STYLE", "NOSCRIPT", "SVG", "NAV", "FOOTER", "ASIDE", "IFRAME", "TEMPLATE"]);
  function fail(message) {
    throw new Error(`collect: ${message}`);
  }
  function scrapeDevErrorOverlays() {
    let out = [];
    document.querySelectorAll("vite-error-overlay, nextjs-portal").forEach((el) => {
      let t = el.shadowRoot?.textContent?.trim();
      t && out.push(`[${el.tagName.toLowerCase()}]
${t.slice(0, 3e3)}`);
    });
    let wp = document.getElementById("webpack-dev-server-client-overlay");
    if (wp)
      try {
        let t = (wp.tagName === "IFRAME" ? wp.contentDocument?.body?.innerText : wp.textContent)?.trim();
        t && out.push(`[webpack-overlay]
${t.slice(0, 3e3)}`);
      } catch {
        out.push("[webpack-overlay active]");
      }
    let blazor = document.getElementById("blazor-error-ui");
    return blazor && getComputedStyle(blazor).display !== "none" && blazor.textContent?.trim() && out.push(`[blazor-error]
${blazor.textContent.trim().slice(0, 1500)}`), out.map(redactText);
  }
  function pickMainRoot() {
    let explicit = document.querySelector("article, main, [role='main'], .markdown-body");
    if (explicit && (explicit.textContent?.trim().length ?? 0) > 180) return explicit;
    let best = document.body || document.documentElement, bestScore = -1;
    return document.querySelectorAll("section, div, article, main").forEach((el) => {
      if (SKIP.has(el.tagName)) return;
      let textLen = 0, blockCount = 0;
      if (el.querySelectorAll("p, pre, h1, h2, h3").forEach((c) => {
        if (c.closest("nav, footer, aside")) return;
        let len = c.textContent?.trim().length ?? 0;
        len > 10 && (textLen += Math.min(600, len), blockCount++);
      }), !blockCount) return;
      let total = Math.max(1, el.textContent?.length ?? 1), density = textLen / total, score = textLen * (0.4 + Math.min(1, density));
      score > bestScore && (bestScore = score, best = el);
    }), best;
  }
  function nodeToMd(node, listDepth = 0) {
    if (node.nodeType === Node.TEXT_NODE) return (node.textContent || "").replace(/\s+/g, " ");
    if (node.nodeType !== Node.ELEMENT_NODE) return "";
    let el = node;
    if (SKIP.has(el.tagName) || el.hidden) return "";
    let children = (d = listDepth) => Array.from(el.childNodes).map((c) => nodeToMd(c, d)).join(""), tag = el.tagName;
    if (/^H[1-6]$/.test(tag)) return `

${"#".repeat(+tag[1])} ${children().trim()}

`;
    if (tag === "PRE") {
      let code = el.querySelector("code");
      return `

\`\`\`${/language-([\w-]+)/.exec(code?.className || el.className)?.[1] || ""}
${(code || el).textContent?.trim() || ""}
\`\`\`

`;
    }
    if (tag === "CODE") return `\`${el.textContent || ""}\``;
    if (tag === "A") {
      let href = el.getAttribute("href"), txt = children().trim();
      if (!href || href.startsWith("javascript:")) return txt;
      try {
        return `[${txt || href}](${redactUrl(new URL(href, location.href).href)})`;
      } catch {
        return txt;
      }
    }
    if (tag === "IMG") {
      let src = el.getAttribute("src");
      if (!src) return "";
      try {
        return `![${el.getAttribute("alt") || ""}](${redactUrl(new URL(src, location.href).href)})`;
      } catch {
        return `![${el.getAttribute("alt") || ""}](${redactText(src)})`;
      }
    }
    if (tag === "STRONG" || tag === "B") return `**${children().trim()}**`;
    if (tag === "EM" || tag === "I") return `*${children().trim()}*`;
    if (tag === "BR") return `
`;
    if (tag === "HR") return `

---

`;
    if (tag === "BLOCKQUOTE") return `

${children().trim().split(`
`).map((l) => `> ${l}`).join(`
`)}

`;
    if (tag === "UL" || tag === "OL") return `
${children(listDepth + 1)}
`;
    if (tag === "LI") {
      let idx = el.parentElement?.tagName === "OL" ? `${Array.from(el.parentElement.children).indexOf(el) + 1}. ` : "- ";
      return `${"  ".repeat(Math.max(0, listDepth - 1))}${idx}${children().trim()}
`;
    }
    if (tag === "TABLE") {
      let rows = Array.from(el.querySelectorAll("tr")).map(
        (tr) => Array.from(tr.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|"))
      ).filter((r) => r.length > 0);
      if (!rows.length) return "";
      let cols = Math.max(...rows.map((r) => r.length)), pad = (r) => `| ${Array.from({ length: cols }, (_, i) => r[i] ?? "").join(" | ")} |`, sep = `| ${Array.from({ length: cols }, () => "---").join(" | ")} |`;
      return `

${[pad(rows[0]), sep, ...rows.slice(1).map(pad)].join(`
`)}

`;
    }
    return tag === "TR" ? `| ${Array.from(el.children).map((c) => nodeToMd(c, listDepth).trim().replace(/\|/g, "\\|")).join(" | ")} |
` : /^(P|DIV|SECTION|ARTICLE|HEADER)$/.test(tag) ? `

${children().trim()}

` : children();
  }
  function capText(s, max) {
    return s.length > max ? s.slice(0, max) : s;
  }
  function pageMarkdown() {
    return capText(redactText(nodeToMd(pickMainRoot()).replace(/\n{3,}/g, `

`).trim()), MARKDOWN_MAX);
  }
  function elementMarkdown(el) {
    return capText(redactText(nodeToMd(el).replace(/\n{3,}/g, `

`).trim()), MARKDOWN_MAX);
  }
  function currentSelection() {
    return capText(redactText((window.getSelection()?.toString() || "").trim()), SELECTION_MAX);
  }
  function normalizeOptions(options) {
    if (options == null) return { scope: "manual", selector: "" };
    typeof options != "object" && fail("options \u5FC5\u987B\u662F\u5BF9\u8C61\uFF0C\u5F62\u5982 { scope, selector }");
    let rawScope = options.scope, rawSelector = options.selector, selector = typeof rawSelector == "string" ? rawSelector.trim() : "";
    return rawScope == null ? (selector && fail('\u4F20\u5165 selector \u65F6\u5FC5\u987B\u663E\u5F0F\u6307\u5B9A scope="element"'), { scope: "manual", selector: "" }) : (rawScope !== "page" && rawScope !== "selection" && rawScope !== "element" && fail(`\u4E0D\u652F\u6301\u7684 scope "${String(rawScope)}"\uFF08\u53EF\u9009 page / selection / element\uFF09`), { scope: rawScope, selector });
  }
  function resolveElement(selector) {
    selector || fail('scope="element" \u9700\u8981\u63D0\u4F9B\u975E\u7A7A\u7684 CSS selector');
    let el = null;
    try {
      el = document.querySelector(selector);
    } catch (e) {
      fail(`\u65E0\u6548\u7684 CSS selector "${selector}"\uFF08${e instanceof Error ? e.message : String(e)}\uFF09`);
    }
    return el || fail(`\u9009\u62E9\u5668 "${selector}" \u672A\u547D\u4E2D\u4EFB\u4F55\u5143\u7D20`), el;
  }
  function collect(options) {
    let { scope, selector } = normalizeOptions(options), title = document.title || location.hostname, url = redactUrl(location.href);
    if (scope === "manual")
      return { title, url, selection: currentSelection(), markdown: pageMarkdown(), devErrors: scrapeDevErrorOverlays() };
    if (scope === "page") {
      let markdown2 = pageMarkdown();
      return markdown2 || fail('\u672A\u63D0\u53D6\u5230\u6B63\u6587\u5185\u5BB9\uFF08scope="page"\uFF09'), { title, url, selection: "", markdown: markdown2, devErrors: scrapeDevErrorOverlays() };
    }
    if (scope === "selection") {
      let selection = currentSelection();
      return selection || fail('\u5F53\u524D\u9875\u9762\u6CA1\u6709\u9009\u4E2D\u6587\u672C\uFF08scope="selection"\uFF09'), { title, url, selection, markdown: "", devErrors: [] };
    }
    let element = resolveElement(selector), markdown = elementMarkdown(element);
    return markdown || fail(`\u5143\u7D20 "${selector}" \u5185\u6CA1\u6709\u53EF\u8BFB\u5185\u5BB9`), { title, url, selection: "", markdown, devErrors: [] };
  }
  typeof window < "u" && (window.__fufucodeCollect = collect);
})();
