import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import { renderSafeMarkdown } from "./markdown";
import type { WebHost, WebPlatform } from "./platform";
import type { InspectProResult, PendingConfirmationRequest, RecordedStep, ShortcutWorkflow, TabBrief } from "./protocol";
import { emptyDraft, SessionDrafts } from "./session-drafts";
import { emptyPanel, SessionClient } from "./session-client";
import { checkResult, isBusy } from "./session-protocol";
import { Composer } from "./Composer";
import { GitDiffPane, InspectPane } from "./Panels";
import "./panel.css";

export function App({ rpc, initPanel, subscribe, SettingsModal, TeachModal }: WebPlatform) {
  const isFullTab = useMemo(() => new URLSearchParams(location.search).get("mode") === "fulltab", []);
  const [drawerTab, setDrawerTab] = useState<"chat" | "tree" | "diff" | "inspect">("chat");
  const [rightTab, setRightTab] = useState<"diff" | "inspect">("diff");

  const [hosts, setHosts] = useState<WebHost[]>([]);
  const [nativeConnected, setNativeConnected] = useState(false);
  const [nativeError, setNativeError] = useState<string | null>(null);
  const [tabs, setTabs] = useState<TabBrief[]>([]);
  const [debugTabs, setDebugTabs] = useState<number[]>([]);
  const [inputs, setInputs] = useState(emptyDraft);
  const drafts = useMemo(() => new SessionDrafts(setInputs), []);
  const { text: draft, attachments, inspect: inspectResult, tabMode, pinnedTabId, multiTabIds } = inputs;
  const { setDraft, setAttachments, setInspectResult, setTabMode, setPinnedTabId, setMultiTabIds } = drafts;
  const [reverseConfirms, setReverseConfirms] = useState<PendingConfirmationRequest[]>([]);
  const [uiTexts, setUiTexts] = useState<Record<string, string>>({});

  const [teachOpen, setTeachOpen] = useState(false);
  const [teachState, setTeachState] = useState<{ recording: boolean; steps: RecordedStep[] }>({ recording: false, steps: [] });
  const [shortcuts, setShortcuts] = useState<ShortcutWorkflow[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [sensitiveDomains, setSensitiveDomains] = useState<string[]>([]);
  const [toast, setToast] = useState<string | null>(null);
  const bottomRef = useRef<HTMLDivElement>(null);

  const flash = useCallback((m: string) => { setToast(m); setTimeout(() => setToast((p) => (p === m ? null : p)), 3000); }, []);

  const [panel, setPanel] = useState(emptyPanel);
  const sessions = useMemo(() => new SessionClient(rpc, next => {
    drafts.select(next.hostId, next.snapshot?.session.id);
    setPanel(next);
  }, value => setDraft(d => d ? `${d}\n${value}` : value), () => {
    setUiTexts({}); setToast(null); setReverseConfirms([]);
  }), [rpc, drafts]);
  const deleted = useCallback((hostId: string, id: string) => {
    drafts.forget(hostId, id);
    sessions.deleted(id, hostId);
  }, [drafts, sessions]);

  const boot = useCallback(() => sessions.connect(initPanel, res => {
    setHosts(res.hosts ?? []); setNativeConnected(res.nativeConnected); setNativeError(res.nativeError);
    setTabs(res.tabs ?? []); setTeachState(res.teachState); setShortcuts(res.shortcuts ?? []);
    setSensitiveDomains(res.customSensitiveDomains ?? []);
    if (res.pendingDrafts?.attachments?.length) {
      setAttachments((p) => [
        ...p,
        ...res.pendingDrafts.attachments.map((a, idx) => ({ id: `att_${Date.now()}_${idx}`, dataUrl: a.dataUrl, mimeType: "image/png", caption: a.note }))
      ]);
      const notes = res.pendingDrafts.attachments.map((a) => a.note).filter(Boolean).join("\n");
      if (notes) setDraft((d) => (d ? `${d}\n${notes}` : notes));
    }
    if (res.pendingDrafts?.inspect) {
      const insp = res.pendingDrafts.inspect;
      setInspectResult(insp);
      setRightTab("inspect");
      if (!isFullTab) setDrawerTab("inspect");
      if (insp.screenshotDataUrl) setAttachments((p) => [...p, { id: `insp_${Date.now()}`, dataUrl: insp.screenshotDataUrl!, mimeType: "image/png", caption: insp.selector }]);
    }
  }), [initPanel, isFullTab, sessions]);

  useEffect(() => {
    const unsubscribe = subscribe(m => {
      if (!m?.t) return;
      if ((m.t === "draft:attachment" || m.t === "draft:inspect") && !drafts.matches(m.hostId, m.sessionId ?? undefined)) return;
      if (m.t === "native:state") { setNativeConnected(Boolean(m.connected)); setNativeError(m.error ?? null); }
      else if (m.t === "session:deleted") deleted(m.hostId, m.sessionId);
      else if (m.t === "tab:activeChanged") setTabs(m.tabs);
      else if (m.t === "teach:state") setTeachState(m.state);
      else if (m.t === "reverse:confirmRequested") setReverseConfirms((p) => [...p.filter((x) => x.confirmId !== m.request.confirmId), m.request]);
      else if (m.t === "reverse:confirmClosed") setReverseConfirms((p) => p.filter((x) => x.confirmId !== m.confirmId));
      else if (m.t === "draft:attachment") { setAttachments((p) => [...p, { id: `att_${Date.now()}`, dataUrl: m.dataUrl, mimeType: "image/png", caption: m.note }]); const note = m.note; if (note) setDraft(d => d ? `${d}\n${note}` : note); }
      else if (m.t === "draft:inspect") { const r = m.inspect; setInspectResult(r); setRightTab("inspect"); if (!isFullTab) setDrawerTab("inspect"); if (r.screenshotDataUrl) setAttachments((p) => [...p, { id: `i_${Date.now()}`, dataUrl: r.screenshotDataUrl!, mimeType: "image/png", caption: r.selector }]); }
      else if (m.t === "draft:collect") setDraft((d) => `${d ? d + "\n\n" : ""}【${m.payload.kind || "采集"} · ${m.payload.title}】\n${m.payload.url}\n\n${m.payload.content}`);
      else if (m.t === "relay:frame" && m.frame) sessions.receive(m);
    });
    void boot();
    return () => { sessions.invalidate(); unsubscribe(); };
  }, [boot, isFullTab, sessions, subscribe, deleted]);

  const { hostId: selectedHostId, tree, snapshot, models, thinkingLevels, error } = panel;
  const pendingUi = snapshot?.pendingUi ?? [];
  const entries = snapshot?.entries ?? [];
  const activeSessionId = snapshot?.session.id;
  const activeProjectPath = snapshot?.session.projectPath || tree?.activeProjectPath || null;
  const busy = isBusy(snapshot?.session.activity);
  const currentTab = tabs.find(t => tabMode === "pin" ? t.tabId === pinnedTabId : t.active);
  const referenceTabId = () => {
    if (!currentTab) throw new Error(tabMode === "pin" ? "请选择可用的固定标签页" : "请先打开可引用的网页");
    return currentTab.tabId;
  };
  const selectedHost = hosts.find((h) => h.id === selectedHostId);
  const online = Boolean(selectedHost && tree && (selectedHost.hostType !== "native" || nativeConnected)
    && (!snapshot?.session.connection || snapshot.session.connection === "Connected"));
  // Loading an older page changes the first message, not the last. Keep the reader's position.
  const lastEntry = entries.at(-1);
  useEffect(() => { bottomRef.current?.scrollIntoView({ behavior: "smooth" }); }, [activeSessionId, lastEntry?.id, lastEntry?.streaming && lastEntry]);

  const injectInspectToDraft = useCallback((r: InspectProResult) => {
    const lines = [
      `## Inspect Pro <${r.tagName}>`,
      `- CSS: \`${r.selector}\``,
      `- Playwright: \`${r.playwrightSelector}\``,
      ...(r.framework.componentName ? [`- 组件: \`${r.framework.componentName}\`${r.framework.sourceFile ? ` (${r.framework.sourceFile}:${r.framework.lineNumber ?? 1})` : ""}`] : []),
      `- 尺寸: ${r.rect.width}×${r.rect.height} (DPR ${r.rect.dpr}) · Margin ${r.boxModel.margin.join("/")} · Padding ${r.boxModel.padding.join("/")}`,
      ...(r.flexGrid ? [`- 布局: ${r.flexGrid.display}${r.flexGrid.flexDirection ? ` (${r.flexGrid.flexDirection})` : ""}${r.flexGrid.gap && r.flexGrid.gap !== "normal" ? ` · gap ${r.flexGrid.gap}` : ""}`] : []),
      `- ARIA: ${r.aria.role || "-"} "${r.aria.name}"`,
      `\`\`\`html\n${r.outerHtmlSnippet}\n\`\`\``
    ].join("\n");
    setDraft((d) => `${d ? d + "\n\n" : ""}${lines}`);
    if (r.screenshotDataUrl) {
      setAttachments((p) => p.some((x) => x.dataUrl === r.screenshotDataUrl) ? p : [...p, { id: `insp_${Date.now()}`, dataUrl: r.screenshotDataUrl!, mimeType: "image/png", caption: r.selector }]);
    }
    if (!isFullTab) setDrawerTab("chat");
  }, [isFullTab]);

  const withTabContext = (raw: string) => {
    const picked = tabMode === "follow" ? (currentTab ? [currentTab] : [])
      : tabMode === "pin" ? tabs.filter((t) => t.tabId === pinnedTabId)
      : tabMode === "add" ? tabs.filter((t) => multiTabIds.includes(t.tabId)) : [];
    if (!picked.length) return raw;
    const attr = (s: string) => s.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
    return `${picked.map(t => `<chrome-tab id="${t.tabId}" title="${attr(t.title)}" url="${attr(t.url)}" />`).join("\n")}\n\n${raw}`;
  };

  const showChat = () => { if (!isFullTab) setDrawerTab("chat"); };
  const createSession = (project: string, name?: string) => void sessions.open(() => rpc.createSession(project, name), undefined, showChat);
  const changeSetting = (change: (id: string) => Promise<unknown>) => {
    if (!activeSessionId) return flash("请先新建或打开会话");
    void sessions.change(activeSessionId, () => change(activeSessionId));
  };
  const respond = (id: string, decision?: string, value?: string, cancelled = false) => {
    if (!activeSessionId) return;
    void sessions.run(() => rpc.uiResponse(activeSessionId, id, decision, value, cancelled), r => sessions.responded(id, r));
  };
  const clearSentDraft = (result: unknown) => {
    checkResult(result);
    setDraft(current => current === draft ? "" : current);
    setAttachments(current => current.filter(item => !attachments.includes(item)));
  };

  const collectSite = (prefix: string) => void sessions.run(() => rpc.collectMarkdown(referenceTabId()), c => {
    setDraft(d => `${d ? d + "\n\n" : ""}${prefix} ${currentTab?.siteContext?.label}：\n${c.url}\n\n${c.content.slice(0, 6000)}`);
  });

  const renderTree = () => (
    <div className="scroll-y" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", justifyContent: "space-between" }}>
        <b>项目与会话</b>
        <button className="btn-ghost" onClick={() => {
          const p = prompt("项目本地路径（留空使用当前工作区）：", activeProjectPath || "");
          if (p !== null) createSession(p.trim() || activeProjectPath || "", "浏览器协同会话");
        }}>+ 新建</button>
      </div>
      {(tree?.projects ?? []).map((proj) => (
        <div key={proj.id} className="card-box" style={{ padding: 7 }}>
          <div style={{ fontWeight: 600, fontSize: 12, marginBottom: 4, display: "flex", justifyContent: "space-between" }}>
            <span title={proj.path}>{proj.name}</span>
            <button className="btn-ghost" style={{ padding: "1px 6px" }} onClick={() => createSession(proj.id)}>+</button>
          </div>
          {proj.sessions.map(s => {
            const active = s.id === activeSessionId;
            const running = isBusy(active ? snapshot?.session.activity : s.activity);
            const approvals = active ? pendingUi.length : s.pendingApprovals;
            return (
              <div key={s.id} onClick={() => void sessions.open(() => rpc.openSession(s.id), s.id, showChat)} style={{ display: "flex", alignItems: "center", gap: 4, padding: "4px 6px", borderRadius: 6, cursor: "pointer", background: active ? "var(--accent-soft)" : "transparent", border: active ? "1px solid var(--accent)" : "1px solid transparent" }}>
                <span className={running ? "dot-live" : "dot-off"} style={{ opacity: running ? 1 : 0.35 }} />
                <span style={{ flex: 1, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontSize: 12 }}>{active ? snapshot?.session.name || s.name : s.name}</span>
                {approvals > 0 && <span style={{ fontSize: 10, padding: "0 4px", borderRadius: 4, background: "var(--warn)", color: "#000", fontWeight: 700 }}>{approvals}</span>}
                <button className="btn-ghost" style={{ padding: "1px 4px" }} title="分叉" onClick={e => { e.stopPropagation(); void sessions.open(() => rpc.forkSession(s.id), undefined, showChat); }}>⑂</button>
                <button className="btn-ghost" style={{ padding: "1px 4px" }} title="重命名" onClick={e => { e.stopPropagation(); const n = prompt("重命名：", s.name)?.trim(); if (n) void sessions.change(s.id, () => rpc.patchSession(s.id, n), true); }}>✎</button>
                <button className="btn-ghost" style={{ padding: "1px 4px" }} title="删除" onClick={e => { e.stopPropagation(); if (selectedHostId && confirm(`删除“${s.name}”？`)) void sessions.run(() => rpc.deleteSession(s.id), () => deleted(selectedHostId, s.id)); }}>✕</button>
              </div>
            );
          })}
        </div>
      ))}
    </div>
  );

  return (
    <div className="shell">
      {/* Topbar */}
      <div className="topbar">
        <span className={online ? "dot-live" : "dot-off"} />
        <select className="select" style={{ flex: 1, minWidth: 0 }} value={selectedHostId ?? ""} onChange={e => {
          const id = e.currentTarget.value;
          void sessions.connect(async () => {
            const host = await rpc.selectHost(id);
            if (!host || host.id !== id) throw new Error("切换宿主失败，请刷新后重试");
            return { selectedHostId: host.id, activeSessionId: host.sessionId };
          });
        }}>
          {!selectedHostId && <option value="" disabled>{hosts.length ? "请选择宿主" : "未检测到运行中宿主"}</option>}
          {hosts.map((h) => <option key={h.id} value={h.id}>{h.label}{h.sessionTitle ? ` · ${h.sessionTitle}` : ""}</option>)}
        </select>
        <button className="btn-ghost" onClick={() => void boot()} title="刷新">⟳</button>
        {activeSessionId && <button className="btn-ghost" onClick={() => { const cmd = `fufucode --project "${activeProjectPath || "."}" --resume ${activeSessionId}`; void navigator.clipboard.writeText(cmd); flash("已复制：" + cmd); }} title="终端接力">&gt;_</button>}
        {!isFullTab && <button className="btn-ghost" onClick={() => void rpc.openFullTab()} title="全屏控制台">⊞</button>}
        <button className="btn-ghost" onClick={() => setSettingsOpen(true)} title="配对与安全设置">⚙</button>
      </div>

      {!isFullTab && (
        <div className="topbar" style={{ padding: "4px 10px", gap: 4 }}>
          {(["chat", "tree", "diff", "inspect"] as const).map((t) => (
            <button key={t} className={`btn-ghost ${drawerTab === t ? "active" : ""}`} onClick={() => setDrawerTab(t)}>
              {{ chat: "对话", tree: "会话树", diff: "Diff", inspect: "Inspect" }[t]}
            </button>
          ))}
        </div>
      )}

      {currentTab?.siteContext && (
        <div className="topbar" style={{ background: "var(--accent-soft)", justifyContent: "space-between", padding: "5px 10px" }}>
          <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontWeight: 500 }}>{currentTab.siteContext.label}</span>
          <div className="chip-row">
            <button className="btn-ghost" onClick={() => collectSite("请排查")}>排查</button>
            <button className="btn-ghost" onClick={() => collectSite("结合本地 Diff 审查")}>审 Diff</button>
          </div>
        </div>
      )}

      {error && <div role="alert" className="banner-warn" style={{ margin: "6px 10px 0", whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>{error}</div>}
      {toast && <div className="banner-info" style={{ margin: "6px 10px 0" }}>{toast}</div>}

      <div className="workspace-grid">
        {isFullTab && <div className="col-left">{renderTree()}</div>}
        <div className="col-center">
          {!isFullTab && drawerTab === "tree" && renderTree()}
          {!isFullTab && drawerTab === "diff" && <GitDiffPane rpc={rpc} projectPath={activeProjectPath} />}
          {!isFullTab && drawerTab === "inspect" && <InspectPane inspect={inspectResult} onInject={injectInspectToDraft} onCopy={(s) => { void navigator.clipboard.writeText(s); flash("已复制"); }} />}

          {(isFullTab || drawerTab === "chat") && (
            <>
              <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", padding: "5px 10px", borderBottom: "1px solid var(--border)", fontSize: 11.5, color: "var(--muted)" }}>
                <span title={snapshot?.session.name ?? ""}>{entries.length} 条记录{snapshot && ` · ${snapshot.session.activity}`}{snapshot?.session.connection && !online && ` · ${snapshot.session.connection}`}</span>
                <div className="chip-row">
                  {snapshot?.hasMoreEntries && <button className="btn-ghost" onClick={() => void sessions.earlier()}>更早</button>}
                  <button className="btn-ghost" onClick={() => { if (!entries.length) return; void navigator.clipboard.writeText(entries.map((e) => `### ${e.role}\n${e.blocks.map((b) => b.text || "").join("\n")}`).join("\n\n---\n\n")); flash("已复制对话 Markdown"); }}>导出 MD</button>
                  <button className="btn-ghost" onClick={async () => { try { const r = await rpc.exportGif(activeSessionId || "default"); Object.assign(document.createElement("a"), { href: r.dataUrl, download: `fufucode-${Date.now()}.gif` }).click(); flash(`已导出 ${r.frameCount} 帧 GIF`); } catch (e) { flash(e instanceof Error ? e.message : String(e)); } }}>导出 GIF</button>
                </div>
              </div>

              <div className="scroll-y">
                {entries.map((entry) => {
                  const tools = entry.blocks.filter((b) => b.kind === "ToolCall" || b.kind === "ToolResult");
                  const normal = entry.blocks.filter((b) => b.kind !== "ToolCall" && b.kind !== "ToolResult");
                  return (
                    <div key={entry.id} className={`msg ${entry.role === "user" ? "user" : ""}`}>
                      <div className="msg-role"><span>{entry.role === "user" ? "你" : entry.streaming ? "FuFuCode · 输出中" : "FuFuCode"}</span><span>{entry.timestampUtc ? new Date(entry.timestampUtc).toLocaleTimeString() : ""}</span></div>
                      {tools.length > 0 && <details className="tool-pill" open={entry.streaming}>
                        <summary>{tools.filter(b => b.kind === "ToolCall").length || tools.length} 步工具调用{tools.some(b => b.isError) && " · 有失败"}</summary>
                        {tools.map((b, i) => <pre key={i}><b>{b.toolName || b.kind}{b.status && ` · ${b.status}`}</b>{b.arguments ? `\n${b.arguments.slice(0, 600)}` : ""}{(b.output || b.statusText) && `\n→ ${(b.output || b.statusText || "").slice(0, 600)}`}</pre>)}
                      </details>}
                      {normal.map((b, i) => b.kind === "Thinking" && b.text ? <details key={i} className="tool-pill" open={entry.streaming}><summary>思考过程</summary><pre style={{ whiteSpace: "pre-wrap" }}>{b.text}</pre></details>
                        : b.kind === "Image" && b.data ? <img key={i} src={`data:${b.mimeType || "image/png"};base64,${b.data}`} style={{ maxWidth: "100%", borderRadius: 6, marginTop: 4 }} />
                        : b.text ? <div key={i} className="msg-body" dangerouslySetInnerHTML={{ __html: renderSafeMarkdown(b.text) }} /> : null)}
                    </div>
                  );
                })}
                <div ref={bottomRef} />
              </div>

              {(pendingUi.length > 0 || reverseConfirms.length > 0) && (
                <div style={{ display: "flex", flexDirection: "column", gap: 6, padding: "6px 10px 0", overflowY: "auto", maxHeight: "40vh" }}>
                  {reverseConfirms.map((c) => (
                    <div key={c.confirmId} className="card-box" style={{ borderColor: "var(--warn)", background: "rgba(245,158,11,0.1)" }}>
                      <b>扩展安全确认 · {c.domain}</b><div style={{ fontSize: 12 }}>{c.reason}</div>
                      <pre className="code-block">{c.summary}</pre>
                      <div className="chip-row" style={{ justifyContent: "flex-end" }}>
                        <button className="btn-danger" onClick={() => void rpc.decideConfirm(c.confirmId, false)}>拒绝</button>
                        <button className="btn-primary" onClick={() => void rpc.decideConfirm(c.confirmId, true)}>允许一次</button>
                      </div>
                    </div>
                  ))}
                  {pendingUi.map((req) => (
                    <div key={req.id} className="card-box" style={{ borderColor: "var(--accent)" }}>
                      <b>{req.title || req.toolName || "请求确认"}</b>
                      {req.message && <div style={{ fontSize: 12, marginTop: 3, whiteSpace: "pre-wrap" }}>{req.message}</div>}
                      {req.directory && <div>{req.directory}</div>}
                      {req.command && <pre className="code-block">{req.command}</pre>}
                      {req.arguments && !req.message?.includes(req.arguments) && <details><summary>{req.toolName || "工具参数"}</summary><pre className="code-block">{req.arguments}</pre></details>}
                      {req.method === "confirm" && (
                        <div className="chip-row" style={{ justifyContent: "flex-end", marginTop: 6 }}>
                          <button className="btn-danger" onClick={() => respond(req.id, "deny", undefined, true)}>拒绝</button>
                          {req.allowSession && <button className="btn-ghost" onClick={() => respond(req.id, "approve-session")}>本会话允许</button>}
                          <button className="btn-primary" onClick={() => respond(req.id, "approve")}>允许</button>
                        </div>
                      )}
                      {req.method === "select" && <div className="chip-row" style={{ marginTop: 6 }}>
                        {(req.options ?? []).map(o => <button key={o} className="btn-ghost" onClick={() => respond(req.id, undefined, o)}>{o}</button>)}
                        <button className="btn-danger" onClick={() => respond(req.id, undefined, undefined, true)}>取消</button>
                      </div>}
                      {!["confirm", "select", "input", "editor"].includes(req.method) && <div className="banner-warn">请在宿主端处理此交互请求（{req.method}）</div>}
                      {(req.method === "input" || req.method === "editor") && (
                        <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 6 }}>
                          {req.method === "input" ? <input className="input" value={uiTexts[req.id] ?? req.prefill ?? ""} onInput={(e) => setUiTexts((p) => ({ ...p, [req.id]: (e.target as HTMLInputElement).value }))} /> : <textarea className="textarea" rows={3} value={uiTexts[req.id] ?? req.prefill ?? ""} onInput={(e) => setUiTexts((p) => ({ ...p, [req.id]: (e.target as HTMLTextAreaElement).value }))} />}
                          <div className="chip-row" style={{ justifyContent: "flex-end" }}>
                            <button className="btn-danger" onClick={() => respond(req.id, undefined, undefined, true)}>取消</button>
                            <button className="btn-primary" onClick={() => respond(req.id, undefined, uiTexts[req.id] ?? req.prefill ?? "")}>提交</button>
                          </div>
                        </div>
                      )}
                    </div>
                  ))}
                </div>
              )}

              <Composer key={JSON.stringify([selectedHostId, activeSessionId])}
                draft={draft} onDraft={setDraft} attachments={attachments}
                onAddImg={i => { if (drafts.matches(selectedHostId, activeSessionId)) setAttachments(p => [...p, i]); }}
                onDelImg={id => setAttachments(p => p.filter(x => x.id !== id))}
                busy={busy} queuedTexts={snapshot?.queuedTexts ?? []} model={snapshot?.session.model ?? ""} models={models}
                thinking={snapshot?.session.thinking ?? "off"} thinkingLevels={thinkingLevels} executionMode={snapshot?.session.executionMode ?? "manual"}
                tabMode={tabMode} onTabMode={setTabMode} tabs={tabs} pinnedTabId={pinnedTabId} onPinTab={setPinnedTabId}
                multiTabIds={multiTabIds} onToggleMulti={(id) => setMultiTabIds((p) => p.includes(id) ? p.filter((x) => x !== id) : [...p, id])}
                targetTab={currentTab} sessionKey={activeSessionId}
                onTakeOver={id => activeSessionId && void sessions.run(() => rpc.takeOverTab(id, activeSessionId, snapshot?.session.name || "协同"), setTabs)}
                debuggerOn={!!currentTab && debugTabs.includes(currentTab.tabId)} shortcuts={shortcuts}
                onSend={({ steer, followUp }) => {
                  if (!activeSessionId) return flash("请先新建或打开会话");
                  if (tabMode === "pin" && !currentTab) return flash("请选择可用的固定标签页");
                  const images = attachments.map(a => ({ data: a.dataUrl.split(",")[1] || a.dataUrl, mimeType: a.mimeType }));
                  const text = withTabContext(draft.trim());
                  void sessions.send(() => rpc.sendPrompt(activeSessionId, text, images, Boolean(steer), Boolean(followUp)),
                    clearSentDraft, !steer && !followUp);
                }}
                onSaveDraft={() => {
                  if (!activeSessionId) return flash("请先新建或打开会话");
                  void sessions.run(() => rpc.panelCollect({
                    title: currentTab?.title || "草稿", url: currentTab?.url || "", kind: "直投", content: draft.trim(),
                    images: attachments.map((a) => ({ data: a.dataUrl, mimeType: a.mimeType, caption: a.caption }))
                  }), r => { clearSentDraft(r); flash(r.message || "已投递草稿"); });
                }}
                onStop={() => {
                  if (snapshot?.session.canStop === false) return flash("当前会话暂时无法停止");
                  if (activeSessionId) void sessions.run(() => rpc.stopSession(activeSessionId), r => { checkResult(r); });
                }}
                onDequeue={() => { if (activeSessionId && snapshot) void sessions.run(() => rpc.dequeueLast(activeSessionId), r => sessions.dequeued(snapshot.queuedTexts, r)); }}
                onModel={(prov, id) => changeSetting(sid => rpc.setModel(sid, prov, id))}
                onThinking={level => changeSetting(sid => rpc.setThinking(sid, level))}
                onMode={mode => changeSetting(sid => rpc.setMode(sid, mode))}
                onCompact={() => {
                  if (!activeSessionId) return flash("请先新建或打开会话");
                  void sessions.run(() => rpc.compactSession(activeSessionId), r => { checkResult(r); flash("已压缩上下文"); sessions.refresh(); });
                }}
                onInspect={() => void sessions.run(() => rpc.inspectPro(referenceTabId()), r => {
                  if ("cancelled" in r) return;
                  setInspectResult(r);
                  setRightTab("inspect");
                  if (!isFullTab) setDrawerTab("inspect");
                })}
                onCapture={() => void sessions.run(() => rpc.captureRegion(referenceTabId()), r => {
                  if (r.cancelled || !r.dataUrl) return;
                  const { dataUrl, note } = r;
                  setAttachments(p => [...p, { id: `c_${Date.now()}`, dataUrl, mimeType: "image/png", caption: note }]);
                  if (note) setDraft(d => d ? `${d}\n${note}` : note);
                })}
                onCollectMd={selection => void sessions.run(
                  () => rpc.collectMarkdown(referenceTabId(), selection ? "selection" : undefined),
                  c => {
                    const kind = selection ? "选区" : "整页";
                    setDraft(d => `${d ? d + "\n\n" : ""}【${kind} · ${c.title}】\n${c.url}\n\n${c.content.slice(0, 8000)}`);
                    flash(`已添加${kind}${c.content.length > 8000 ? "前 8000 字符" : ""}`);
                  })}
                onToggleDbg={() => void sessions.run(() => rpc.toggleErrorCapture(referenceTabId()), r => {
                  const id = referenceTabId();
                  setDebugTabs(ids => [...ids.filter(t => t !== id), ...(r.attached ? [id] : [])]);
                  flash(r.attached ? "已开启页面报错捕获" : "已停止报错捕获");
                })}
                onSendDbg={() => void sessions.run(() => rpc.getDiagnostics(referenceTabId()), d => {
                  const txt = [
                    ...(d.consoleErrors.length ? ["## 控制台报错", ...d.consoleErrors.map((e) => `- [${e.level}] ${e.text}${e.url ? ` (${e.url}${e.line ? `:${e.line}` : ""})` : ""}`)] : []),
                    ...(d.networkFailures.length ? ["## 异常请求", ...d.networkFailures.map((f) => `- [${f.status}${f.statusText ? ` ${f.statusText}` : ""}] ${f.method} \`${f.url}\`${f.responseBodySnippet ? `\n  \`\`\`\n  ${f.responseBodySnippet.slice(0, 500)}\n  \`\`\`` : ""}`)] : [])
                  ].join("\n");
                  if (!txt) return flash("暂未捕获到新的页面报错");
                  setDraft((p) => `${p ? p + "\n\n" : ""}${txt}`);
                })}
                onOpenTeach={() => setTeachOpen(true)}
                onRunShortcut={(sc) => setDraft(sc.prompt)}
              />
            </>
          )}
        </div>

        {isFullTab && (
          <div className="col-right">
            <div className="topbar" style={{ gap: 4 }}>
              <button className={`btn-ghost ${rightTab === "diff" ? "active" : ""}`} onClick={() => setRightTab("diff")}>Git Diff</button>
              <button className={`btn-ghost ${rightTab === "inspect" ? "active" : ""}`} onClick={() => setRightTab("inspect")}>Inspect Pro</button>
            </div>
            {rightTab === "diff" ? <GitDiffPane rpc={rpc} projectPath={activeProjectPath} /> : <InspectPane inspect={inspectResult} onInject={injectInspectToDraft} onCopy={(s) => { void navigator.clipboard.writeText(s); flash("已复制"); }} />}
          </div>
        )}
      </div>

      <TeachModal open={teachOpen} recording={teachState.recording} steps={teachState.steps} activeUrl={currentTab?.url || ""} onSave={async (sc) => { setShortcuts(await rpc.saveShortcut(sc)); flash(`已保存 /${sc.slash}`); }} onClose={() => setTeachOpen(false)} />
      <SettingsModal open={settingsOpen} hosts={hosts} nativeConnected={nativeConnected} nativeError={nativeError} sensitiveDomains={sensitiveDomains} onReload={boot} onClose={() => setSettingsOpen(false)} />
    </div>
  );
}
