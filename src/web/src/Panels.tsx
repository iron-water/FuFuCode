import { useCallback, useEffect, useRef, useState } from "preact/hooks";
import type { GitChangeFileDto, GitDiffHunkDto, InspectProResult } from "./protocol";
import type { WebApi } from "./platform";

export function GitDiffPane({ projectPath, rpc }: { projectPath: string | null; rpc: WebApi }) {
  const [files, setFiles] = useState<GitChangeFileDto[]>([]);
  const [selected, setSelected] = useState<string | null>(null);
  const [hunks, setHunks] = useState<GitDiffHunkDto[]>([]);
  const [err, setErr] = useState<string | null>(null);
  // gitChanges / gitDiff 都是跨进程往返，先发的请求可能后到；只有最新一次请求可以写状态，
  // 否则切项目、切文件时会被较旧的内容回写覆盖（串页）。
  const filesSeq = useRef(0);
  const diffSeq = useRef(0);

  const load = useCallback(async () => {
    const seq = ++filesSeq.current;
    if (!projectPath) { setFiles([]); setErr(null); return; }
    setErr(null);
    try {
      const d = (await rpc.gitChanges(projectPath)) as { files?: GitChangeFileDto[]; error?: string };
      if (seq !== filesSeq.current) return;
      setFiles(d?.files ?? []); if (d?.error) setErr(d.error);
    } catch (e) { if (seq === filesSeq.current) setErr(e instanceof Error ? e.message : String(e)); }
  }, [projectPath]);

  // 切项目：作废在途的 diff 响应，并立刻清掉上一个项目的残留内容。
  useEffect(() => {
    diffSeq.current++;
    setSelected(null); setHunks([]); setFiles([]); setErr(null);
    void load();
  }, [load]);

  return (
    <div style={{ display: "flex", flexDirection: "column", flex: 1, minHeight: 0 }}>
      <div className="topbar" style={{ justifyContent: "space-between" }}>
        <strong>Git 变更 ({files.length})</strong>
        <button className="btn-ghost" onClick={load}>⟳</button>
      </div>
      {err && <div className="banner-warn" style={{ margin: 8 }}>{err}</div>}
      <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 5 }}>
        {!projectPath ? <span style={{ color: "var(--muted)" }}>打开会话后查看工作区变更</span> : files.map((f) => (
          <button key={f.path} className={`btn-ghost ${selected === f.path ? "active" : ""}`} style={{ justifyContent: "space-between", width: "100%" }}
            onClick={async () => {
              const seq = ++diffSeq.current;
              setSelected(f.path); setHunks([]); setErr(null);
              try {
                const d = (await rpc.gitDiff(projectPath, f.path)) as { hunks?: GitDiffHunkDto[]; error?: string };
                if (seq !== diffSeq.current) return;
                setHunks(d?.hunks ?? []); if (d?.error) setErr(d.error);
              } catch (e) { if (seq === diffSeq.current) setErr(e instanceof Error ? e.message : String(e)); }
            }}>
            <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{f.path}</span>
            <span style={{ fontSize: 11 }}><span style={{ color: "#34d399" }}>+{f.addedLines}</span> <span style={{ color: "#ef4444" }}>-{f.removedLines}</span></span>
          </button>
        ))}
        {selected && hunks.length > 0 && (
          <div className="card-box" style={{ padding: 0, overflow: "hidden", marginTop: 4 }}>
            <div style={{ padding: "4px 8px", borderBottom: "1px solid var(--border)", fontSize: 11.5, fontWeight: 600 }}>{selected}</div>
            <div style={{ maxHeight: 340, overflow: "auto", fontFamily: "Consolas,monospace", fontSize: 11.5 }}>
              {hunks.map((h, i) => (
                <div key={i}>
                  <div style={{ padding: "2px 8px", background: "var(--surface)", color: "var(--accent)" }}>{h.header}</div>
                  {h.lines.map((l, j) => <div key={j} className={l.kind === "Add" ? "diff-add" : l.kind === "Remove" ? "diff-rem" : "diff-ctx"} style={{ padding: "1px 8px", whiteSpace: "pre" }}>{l.kind === "Add" ? "+" : l.kind === "Remove" ? "-" : " "} {l.text}</div>)}
                </div>
              ))}
            </div>
          </div>
        )}
      </div>
    </div>
  );
}

export function InspectPane({ inspect, onInject, onCopy }: { inspect: InspectProResult | null; onInject: (r: InspectProResult) => void; onCopy: (s: string) => void }) {
  if (!inspect) return <div style={{ padding: 14, color: "var(--muted)" }}>点击“拾取”或按 Ctrl+Shift+X 查看盒模型、ARIA 与 React/Vue 源码线索。</div>;
  return (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <strong>Inspect Pro · &lt;{inspect.tagName}&gt;</strong>
        <button className="btn-primary" onClick={() => onInject(inspect)}>送入草稿</button>
      </div>
      {inspect.screenshotDataUrl && <img src={inspect.screenshotDataUrl} alt="el" style={{ maxWidth: "100%", borderRadius: 6, border: "1px solid var(--border)" }} />}
      <div className="card-box">
        <div style={{ display: "flex", justifyContent: "space-between" }}><b>CSS 选择器</b><button className="btn-ghost" onClick={() => onCopy(inspect.selector)}>复制</button></div>
        <pre className="code-block">{inspect.selector}</pre>
        <div style={{ display: "flex", justifyContent: "space-between" }}><b>Playwright</b><button className="btn-ghost" onClick={() => onCopy(inspect.playwrightSelector)}>复制</button></div>
        <pre className="code-block">{inspect.playwrightSelector}</pre>
      </div>
      {inspect.framework.kind !== "unknown" && (
        <div className="card-box">
          <b>{inspect.framework.kind.toUpperCase()} · {inspect.framework.componentName || "组件"}</b>
          {inspect.framework.sourceFile && <div>源码：<code>{inspect.framework.sourceFile}:{inspect.framework.lineNumber ?? 1}</code></div>}
          {inspect.framework.componentChain.length > 0 && <div style={{ color: "var(--muted)", marginTop: 3 }}>{inspect.framework.componentChain.slice(0, 6).join(" ← ")}</div>}
        </div>
      )}
      <div className="card-box" style={{ fontSize: 12, display: "flex", flexDirection: "column", gap: 3 }}>
        <div>尺寸：{inspect.rect.width}×{inspect.rect.height} (DPR {inspect.rect.dpr}) · 内容 {inspect.boxModel.content.width}×{inspect.boxModel.content.height}</div>
        <div>盒模型：Margin {inspect.boxModel.margin.join("/")} · Border {inspect.boxModel.border.join("/")} · Padding {inspect.boxModel.padding.join("/")}</div>
        {inspect.flexGrid && <div>布局：{inspect.flexGrid.display}{inspect.flexGrid.flexDirection ? ` (${inspect.flexGrid.flexDirection})` : ""}{inspect.flexGrid.gap && inspect.flexGrid.gap !== "normal" ? ` · gap ${inspect.flexGrid.gap}` : ""}{inspect.flexGrid.gridTemplateColumns ? ` · cols ${inspect.flexGrid.gridTemplateColumns}` : ""}</div>}
        <div>字体：{inspect.computedStyle.fontSize} · {inspect.computedStyle.color} · ARIA: {inspect.aria.role || "-"} "{inspect.aria.name}"</div>
      </div>
    </div>
  );
}
