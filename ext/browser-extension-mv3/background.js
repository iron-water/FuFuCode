const FUFUCODE_EXT_VERSION = "2.2.0";
const FUFUCODE_EXT_BUILD = "a3f93047533a2211";
"use strict";
(() => {
  // src/shared/constants.ts
  var NATIVE_HOST_NAME = "sh.fufucode.browser";
  var STORAGE_KEYS = {
    remoteHosts: "fufucode.remoteHosts.v2",
    activeTarget: "fufucode.activeTarget.v2",
    shortcuts: "fufucode.shortcuts.v2",
    sensitiveDomains: "fufucode.sensitiveDomains.v2",
    clientId: "fufucode.clientId.v2"
  }, DEFAULT_SENSITIVE_DOMAIN_PATTERNS = [
    "paypal.com",
    "stripe.com",
    "checkout.stripe.com",
    "alipay.com",
    "pay.weixin.qq.com",
    "tenpay.com",
    "unionpay.com",
    "accounts.google.com",
    "login.microsoftonline.com",
    "console.aws.amazon.com",
    "portal.azure.com",
    "console.cloud.google.com",
    "dash.cloudflare.com",
    "*bank*",
    "*.gov",
    "*.gov.*"
  ], SENSITIVE_ACTION_KEYWORDS = [
    "submit",
    "checkout",
    "pay",
    "purchase",
    "order",
    "delete",
    "remove",
    "destroy",
    "transfer",
    "revoke",
    "drop",
    "confirm"
  ];

  // src/shared/redaction.ts
  var SECRET_HEADERS = /* @__PURE__ */ new Set([
    "authorization",
    "proxy-authorization",
    "cookie",
    "set-cookie",
    "x-api-key",
    "x-auth-token",
    "x-csrf-token",
    "x-xsrf-token",
    "x-session-token",
    "x-access-token"
  ]), SECRET_QUERY = /* @__PURE__ */ new Set([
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
  function redactHeaders(headers) {
    let out = {};
    if (!headers) return out;
    let pairs = Array.isArray(headers) ? headers.map((h) => [h.name, h.value]) : Object.entries(headers);
    for (let [k, v] of pairs)
      k && (out[k] = SECRET_HEADERS.has(k.toLowerCase()) ? "[REDACTED]" : redactText(String(v ?? "")));
    return out;
  }
  function isSensitiveUrl(rawUrl, custom = []) {
    if (!rawUrl) return { sensitive: !1 };
    try {
      let { hostname, pathname } = new URL(rawUrl), host = hostname.toLowerCase().replace(/^www\./, ""), target = `${host}${pathname.toLowerCase()}`;
      for (let pat of [...DEFAULT_SENSITIVE_DOMAIN_PATTERNS, ...custom]) {
        let p = pat.trim().toLowerCase();
        if (!p) continue;
        let re = new RegExp(`^${p.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*")}$`, "i");
        if (p.includes("/") ? re.test(target) : re.test(host) || !p.includes("*") && host.endsWith(`.${p}`))
          return { sensitive: !0, matchedPattern: pat };
      }
    } catch {
    }
    return { sensitive: !1 };
  }
  function requiresExtensionConfirmation(p) {
    let act = p.action.toLowerCase(), dom = isSensitiveUrl(p.url, p.customSensitiveDomains);
    if (dom.sensitive) return { required: !0, highRisk: !0, reason: `\u654F\u611F\u57DF\u540D\u4FDD\u62A4\u547D\u4E2D "${dom.matchedPattern}"` };
    if (act === "evaluate" || act === "eval") return { required: !0, highRisk: !0, reason: "\u8FDC\u7A0B\u6267\u884C\u9875\u9762 JavaScript (evaluate)" };
    if (act === "cdp")
      return { required: !0, highRisk: !0, reason: `\u8FDC\u7A0B\u8C03\u7528\u5E95\u5C42 CDP (${typeof p.argumentsObj?.method == "string" && p.argumentsObj.method ? p.argumentsObj.method : "unknown"})` };
    if (act === "cookies") return { required: !0, highRisk: !0, reason: "\u8BFB\u53D6\u6216\u4FEE\u6539\u7AD9\u70B9 Cookies" };
    if (act === "upload" || act === "file_upload") return { required: !0, highRisk: !0, reason: "\u4E0A\u4F20\u672C\u5730\u6587\u4EF6" };
    if (act === "dialog" && p.argumentsObj?.accept !== !1 && String(p.argumentsObj?.decision || "").toLowerCase() !== "dismiss")
      return { required: !0, highRisk: !0, reason: "\u786E\u8BA4\u7F51\u9875\u5F39\u7A97 (dialog accept)" };
    if (act === "submit" || p.argumentsObj?.submit || p.isSubmitLike || (act === "click" || act === "dblclick") && (p.targetType || "").toLowerCase() === "submit")
      return { required: !0, highRisk: !0, reason: "\u89E6\u53D1\u8868\u5355\u63D0\u4EA4 (submit)" };
    if (act === "click" || act === "dblclick" || act === "rightclick" || act === "drag" || act === "press_key" || act === "key") {
      let hint = `${p.selector ?? ""} ${p.targetText ?? ""}`.toLowerCase(), kw = SENSITIVE_ACTION_KEYWORDS.find((w) => hint.includes(w));
      if (kw) return { required: !0, highRisk: !0, reason: `\u76EE\u6807\u63A7\u4EF6\u542B\u9AD8\u98CE\u9669\u52A8\u4F5C "${kw}"` };
      if (p.targetText && /提交|确认|付款|支付|购买|下单|删除|注销|清空|转账|撤销/.test(p.targetText))
        return { required: !0, highRisk: !0, reason: `\u76EE\u6807\u6309\u94AE\u542B\u654F\u611F\u52A8\u4F5C "${p.targetText.slice(0, 20)}"` };
    }
    return { required: !1, reason: "" };
  }

  // src/shared/selectors.ts
  function detectDevSiteContext(rawUrl) {
    if (!rawUrl) return null;
    try {
      let u = new URL(rawUrl), host = u.hostname.toLowerCase(), s = u.pathname.split("/").filter(Boolean);
      if ((host === "github.com" || host.endsWith(".github.com")) && s.length >= 4) {
        let [owner, repo, sec, id1, sec2] = s;
        if (sec === "pull") return { provider: "github", kind: "pr", owner, repo, number: id1, label: `PR #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "issues") return { provider: "github", kind: "issue", owner, repo, number: id1, label: `Issue #${id1} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "actions" && id1 === "runs" && sec2) return { provider: "github", kind: "actions", owner, repo, runId: sec2, label: `Actions #${sec2} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sec === "commit") return { provider: "github", kind: "commit", owner, repo, number: id1.slice(0, 8), label: `Commit ${id1.slice(0, 7)} \xB7 ${owner}/${repo}`, url: rawUrl };
      }
      let dash = s.indexOf("-");
      if (dash >= 2 && s[dash + 2]) {
        let owner = s.slice(0, dash - 1).join("/"), repo = s[dash - 1], sub = s[dash + 1], id = s[dash + 2];
        if (sub === "merge_requests") return { provider: "gitlab", kind: "mr", owner, repo, number: id, label: `MR !${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "issues") return { provider: "gitlab", kind: "issue", owner, repo, number: id, label: `Issue #${id} \xB7 ${owner}/${repo}`, url: rawUrl };
        if (sub === "pipelines" || sub === "jobs") return { provider: "gitlab", kind: "pipeline", owner, repo, runId: id, label: `GitLab ${sub === "jobs" ? "Job" : "Pipeline"} #${id}`, url: rawUrl };
      }
    } catch {
    }
    return null;
  }

  // src/shared/rpc.ts
  function attachRpcServer(resolve, fallback) {
    chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
      if (!msg || typeof msg != "object" || msg.target === "offscreen") return !1;
      let handlers = resolve(sender);
      if (typeof msg.$rpc == "string" && Object.hasOwn(handlers, msg.$rpc))
        return Promise.resolve().then(() => handlers[msg.$rpc](...Array.isArray(msg.args) ? msg.args : [])).then(($res) => sendResponse({ $res })).catch((e) => sendResponse({ $err: e instanceof Error ? e.message : String(e) })), !0;
      let fb = fallback?.(msg, sender);
      return fb ? (fb.then(sendResponse).catch(
        (e) => sendResponse({ ok: !1, error: e instanceof Error ? e.message : String(e) })
      ), !0) : !1;
    });
  }

  // src/background/native-relay.ts
  var CHUNK_CHARS = 220 * 1024, NativeRelayClient = class {
    port = null;
    pending = /* @__PURE__ */ new Map();
    chunks = /* @__PURE__ */ new Map();
    isConnected = !1;
    error = null;
    onEvent = null;
    onReverseCommand = null;
    onStateChanged = null;
    connect() {
      if (this.port) return !0;
      try {
        let p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
        return this.port = p, this.isConnected = !0, this.error = null, p.onMessage.addListener((raw) => this.onRaw(raw)), p.onDisconnect.addListener(() => {
          let msg = chrome.runtime.lastError?.message || "Native Host \u5DF2\u65AD\u5F00";
          this.port = null, this.isConnected = !1, this.error = msg;
          for (let w of this.pending.values())
            clearTimeout(w.timer), w.reject(new Error(msg));
          this.pending.clear(), this.onStateChanged?.(!1, msg);
        }), this.onStateChanged?.(!0, null), !0;
      } catch (e) {
        return this.isConnected = !1, this.error = e instanceof Error ? e.message : String(e), this.onStateChanged?.(!1, this.error), !1;
      }
    }
    async request(action, params = {}, ms = 25e3) {
      if (!this.port && !this.connect()) throw new Error(this.error || "\u672A\u5B89\u88C5 FuFuCode Native Messaging");
      let id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 7)}`;
      return new Promise((resolve, reject) => {
        let timer = setTimeout(() => {
          this.pending.delete(id), reject(new Error(`Native "${action}" \u8D85\u65F6`));
        }, ms);
        this.pending.set(id, { resolve: (v) => resolve(v), reject, timer });
        try {
          this.sendChunked({ id, action, params });
        } catch (e) {
          clearTimeout(timer), this.pending.delete(id), reject(e instanceof Error ? e : new Error(String(e)));
        }
      });
    }
    sendReverseResult(requestId, result) {
      if (this.port) try {
        this.sendChunked({ id: `rr_${Date.now()}`, action: "reverseResult", params: { requestId, result } });
      } catch {
      }
    }
    sendChunked(obj) {
      let s = JSON.stringify(obj);
      if (s.length <= CHUNK_CHARS) return this.port.postMessage(obj);
      let id = `c_${Date.now().toString(36)}`;
      for (let off = 0, i = 0; off < s.length; off += CHUNK_CHARS, i++)
        this.port.postMessage({ t: "chunk", id, index: i, data: s.slice(off, off + CHUNK_CHARS), last: off + CHUNK_CHARS >= s.length });
    }
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    onRaw(m) {
      if (!m || typeof m != "object") return;
      if (m.t === "chunk") {
        let b = this.chunks.get(m.id) ?? { parts: /* @__PURE__ */ new Map(), len: 0 };
        if (this.chunks.set(m.id, b), b.parts.set(m.index, m.data), b.len += String(m.data).length, b.len > 16 * 1024 * 1024) return void this.chunks.delete(m.id);
        if (!m.last) return;
        let merged = [...b.parts.entries()].sort((a, x) => a[0] - x[0]).map((x) => x[1]).join("");
        this.chunks.delete(m.id);
        try {
          m = JSON.parse(merged);
        } catch {
          return;
        }
      }
      if (m.t === "relayEvent") return void this.onEvent?.(m);
      if (m.t === "reverseCommand") return void this.onReverseCommand?.(m);
      let w = this.pending.get(m.id);
      w && (clearTimeout(w.timer), this.pending.delete(m.id), m.ok === !1 ? w.reject(new Error(m.error || "\u5931\u8D25")) : w.resolve(m.data ?? m));
    }
  };

  // src/background/remote-relay.ts
  var loadRemoteProfiles = async () => (await chrome.storage.local.get(STORAGE_KEYS.remoteHosts))[STORAGE_KEYS.remoteHosts] ?? [], saveRemoteProfiles = (list) => chrome.storage.local.set({ [STORAGE_KEYS.remoteHosts]: list });
  async function pairHostWithCode(p) {
    let base = p.url.trim().replace(/\/+$/, ""), r = await fetch(`${base}/api/pair`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code: p.code.trim(), pin: p.code.trim(), label: p.label || "FuFuCode Chrome Extension" })
    }), text = await r.text();
    try {
      let d = JSON.parse(text);
      return r.ok && d.ok ? { ok: !0, token: d.token, deviceId: d.deviceId } : { ok: !1, error: d.error || `HTTP ${r.status}` };
    } catch {
      return { ok: !1, error: `HTTP ${r.status}: ${text.slice(0, 100)}` };
    }
  }
  async function registeredHosts(dataRoot, entries) {
    let primary = entries.find((ep) => ep.hostType === "host"), localId;
    if (primary && dataRoot) {
      let digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(dataRoot));
      localId = "host:local:" + Array.from(new Uint8Array(digest, 0, 16), (b) => b.toString(16).padStart(2, "0")).join("");
    }
    return entries.map((ep) => ({
      ...ep,
      id: ep === primary && localId ? localId : ep.hostId || `${ep.hostType}:${ep.pid}:${ep.port}`,
      label: `[${ep.hostType.toUpperCase()}] ${ep.projectName || ep.projectPath}`,
      url: `http://127.0.0.1:${ep.port}`
    }));
  }
  async function discoverAllHosts(nativeRelay2) {
    let hosts = [];
    if (nativeRelay2.connect()) {
      try {
        let res = await nativeRelay2.request("listHosts", {}, 5e3);
        hosts.push(...await registeredHosts(res?.dataRoot, res?.hosts ?? []));
      } catch {
      }
      hosts.push({ id: "native:local", hostType: "native", label: "\u672C\u673A FumoHost (Native)", url: "native://sh.fufucode.browser", token: "", capabilities: ["sessions", "reverse-browser", "git-diff"], isDefaultNative: !0 });
    }
    let saved = await loadRemoteProfiles();
    for (let p of saved) hosts.push({ id: p.id, hostType: "remote", label: p.label || p.url, url: p.url.replace(/\/+$/, ""), token: p.token, capabilities: ["remote", "reverse-browser", "git-diff", "collect"] });
    try {
      let cfgResp = await fetch(chrome.runtime.getURL("config.json"));
      if (cfgResp.ok) {
        let cfg = await cfgResp.json(), cleanUrl = cfg.host?.replace(/\/+$/, "");
        if (cleanUrl && cfg.pin && !hosts.some((h) => h.url === cleanUrl)) {
          let paired = await pairHostWithCode({ url: cleanUrl, code: cfg.pin, label: "Desktop Bridge" }).catch(() => null);
          if (paired?.ok && paired.token) {
            let prof = { id: `legacy:${cleanUrl}`, label: `Desktop (${cleanUrl})`, url: cleanUrl, token: paired.token, deviceId: paired.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
            await saveRemoteProfiles([prof, ...saved]), hosts.push({ id: prof.id, hostType: "app", label: prof.label, url: cleanUrl, token: paired.token, capabilities: ["remote", "reverse-browser", "collect"] });
          }
        }
      }
    } catch {
    }
    return hosts;
  }
  async function callHostHttp(ep, method, path, body) {
    let headers = {};
    ep.token && (headers.Authorization = `Bearer ${ep.token}`), body !== void 0 && (headers["Content-Type"] = "application/json");
    let r = await fetch(`${ep.url}${path}`, { method, headers, body: body !== void 0 ? JSON.stringify(body) : void 0 }), raw = await r.text(), data = raw ? (() => {
      try {
        return JSON.parse(raw);
      } catch {
        throw new Error(`HTTP ${r.status}: ${raw.slice(0, 120)}`);
      }
    })() : {};
    if (!r.ok) throw new Error(data.error || `HTTP ${r.status}`);
    return data;
  }
  var toWebSocketUrl = (httpUrl, path) => {
    let u = new URL(httpUrl);
    return u.protocol = u.protocol === "https:" ? "wss:" : "ws:", u.pathname = path, u.toString();
  };

  // src/background/panel-session.ts
  var MAX_EARLY_FRAMES = 512, PanelSession = class {
    constructor(post, closeNative) {
      this.post = post;
      this.closeNative = closeNative;
    }
    hostId = null;
    sessionId = null;
    projectPath = null;
    generation = 0;
    disposed = !1;
    socket = null;
    endpoint = null;
    reconnect;
    native = !1;
    pending = null;
    select(hostId) {
      this.generation++, this.release(), this.hostId = hostId;
    }
    dispose() {
      this.disposed = !0, this.select(null);
    }
    release() {
      let previous = this.sessionId;
      this.sessionId = this.projectPath = null, this.pending = null, this.native && previous && this.closeNative(previous), this.native = !1, this.endpoint = null, this.closeSocket();
    }
    closeSocket() {
      clearTimeout(this.reconnect), this.reconnect = void 0;
      let ws = this.socket;
      this.socket = null, ws?.close();
    }
    async open(host, load, expectedId) {
      if (this.disposed || this.hostId !== host.id) throw new Error("\u4F1A\u8BDD\u5BBF\u4E3B\u5DF2\u5207\u6362");
      let version = ++this.generation;
      (!expectedId || expectedId !== this.sessionId) && this.release();
      let pending = { native: host.hostType === "native", expectedId: expectedId ?? null, frames: [] };
      this.pending = pending;
      let snap;
      try {
        snap = await load();
      } catch (error) {
        throw this.pending === pending && (this.pending = null), version === this.generation && this.release(), error;
      }
      this.pending === pending && (this.pending = null);
      let id = snap?.session?.id;
      if (version !== this.generation || snap?.ok === !1 || !id || expectedId && id !== expectedId)
        throw host.hostType === "native" && id && id !== this.sessionId && this.closeNative(id), version === this.generation && this.release(), new Error(snap?.error || (version !== this.generation ? "\u4F1A\u8BDD\u5DF2\u5207\u6362" : "\u5BBF\u4E3B\u8FD4\u56DE\u4E86\u65E0\u6548\u4F1A\u8BDD"));
      if (this.sessionId = id, this.projectPath = snap.session?.projectPath ?? null, this.native = host.hostType === "native", this.native)
        for (let ev of pending.frames) ev.sessionId === id && this.postNative(ev);
      else this.socket || this.connect(host, id, snap.seq, snap.epoch);
      return snap;
    }
    nativeFrame(ev) {
      if (this.hostId !== "native:local") return;
      if (this.sessionId) {
        this.sessionId === ev.sessionId && this.postNative(ev);
        return;
      }
      let pending = this.pending;
      !pending?.native || pending.expectedId && pending.expectedId !== ev.sessionId || (pending.frames.length >= MAX_EARLY_FRAMES && pending.frames.shift(), pending.frames.push(ev));
    }
    postNative(ev) {
      this.post({
        t: "relay:frame",
        hostId: this.hostId,
        sessionId: ev.sessionId,
        frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc }
      });
    }
    refreshLocalEndpoint(host) {
      let previous = this.endpoint;
      if (!(previous?.hostType !== "host" || !this.sessionId)) {
        if (host?.hostType !== "host" || host.id !== this.hostId) {
          this.closeSocket();
          return;
        }
        (this.socket || this.reconnect) && previous.url === host.url && previous.token === host.token && previous.hostId === host.hostId && previous.startedAtUtc === host.startedAtUtc || (this.closeSocket(), this.connect(host, this.sessionId));
      }
    }
    connect(host, sessionId, lastSeq, epoch) {
      if (this.disposed || this.sessionId !== sessionId || this.hostId !== host.id) return;
      clearTimeout(this.reconnect), this.reconnect = void 0, this.endpoint = host;
      let url = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sessionId)}/events`));
      lastSeq && lastSeq > 0 && (url.searchParams.set("lastSeq", String(lastSeq)), epoch && url.searchParams.set("epoch", epoch));
      let socket = new WebSocket(url.toString(), host.token ? ["fufucode", host.token] : ["fufucode"]);
      this.socket = socket, socket.onmessage = (event) => {
        if (this.socket !== socket) return;
        let frame = JSON.parse(String(event.data)), seq = frame.seq ?? (frame.t === "snapshot" ? frame.payload?.seq : void 0);
        frame.t === "snapshot" && frame.payload?.epoch && frame.payload.epoch !== epoch && (epoch = frame.payload.epoch, lastSeq = void 0), typeof seq == "number" && (lastSeq = Math.max(lastSeq ?? 0, seq)), this.post({ t: "relay:frame", hostId: host.id, sessionId, frame });
      }, socket.onclose = () => {
        this.socket === socket && (this.socket = null, this.reconnect = setTimeout(() => this.connect(host, sessionId, lastSeq, epoch), 2500));
      };
    }
  };

  // src/background/pending-drafts.ts
  var PendingDrafts = class {
    constructor(store) {
      this.store = store;
    }
    tail = Promise.resolve();
    access(windowId, patch) {
      let key = `fufucode.pendingDrafts.${windowId}`, task = this.tail.then(async () => {
        let value = (await this.store.get(key))[key], current = value ?? { attachments: [] };
        return patch ? ("attachment" in patch ? current.attachments = [...current.attachments, patch.attachment].slice(-8) : current.inspect = patch.inspect, await this.store.set({ [key]: current })) : value && await this.store.remove(key), current;
      });
      return this.tail = task.then(() => {
      }, () => {
      }), task;
    }
    enqueue(windowId, patch) {
      return this.access(windowId, patch);
    }
    drain(windowId) {
      return windowId === void 0 ? Promise.resolve({ attachments: [] }) : this.access(windowId);
    }
  };

  // src/background/downloads.ts
  var willBeginQueue = [], downloadsById = /* @__PURE__ */ new Map(), downloadWaiters = /* @__PURE__ */ new Set(), pendingRenames = /* @__PURE__ */ new Map(), listenersReady = !1, onEventCallback = null;
  function setDownloadEventListener(cb) {
    onEventCallback = cb;
  }
  function recordDownloadWillBegin(tabId, guid, url, suggestedFilename) {
    let now = Date.now();
    for (; willBeginQueue.length > 32 || willBeginQueue[0] && now - willBeginQueue[0].at > 3e4; ) willBeginQueue.shift();
    willBeginQueue.push({ tabId, guid, url, suggestedFilename, at: now });
  }
  function pairWillBegin(url, filename) {
    let now = Date.now(), baseName = filename.split(/[\\/]/).pop() || "";
    for (let i = willBeginQueue.length - 1; i >= 0; i--) {
      let q = willBeginQueue[i];
      if (!(now - q.at > 3e4) && (q.url === url || q.suggestedFilename && baseName && baseName === q.suggestedFilename))
        return willBeginQueue.splice(i, 1), { tabId: q.tabId, guid: q.guid };
    }
    return {};
  }
  function resolveWaiters(item) {
    if (!(item.state !== "complete" && item.state !== "interrupted"))
      for (let w of [...downloadWaiters])
        typeof w.tabId == "number" && item.tabId !== void 0 && w.tabId !== item.tabId || w.filename && !item.filename.toLowerCase().includes(w.filename.toLowerCase()) || (clearTimeout(w.timer), downloadWaiters.delete(w), item.state === "interrupted" ? w.reject(new Error(`\u4E0B\u8F7D\u4E2D\u65AD\uFF1A${item.error || item.filename}`)) : w.resolve(item));
  }
  function initDownloadListeners() {
    listenersReady || !chrome.downloads || (listenersReady = !0, chrome.downloads.onCreated.addListener((item) => {
      let paired = pairWillBegin(item.finalUrl || item.url, item.filename || ""), tracked = {
        id: item.id,
        tabId: paired.tabId,
        guid: paired.guid,
        url: redactUrl(item.finalUrl || item.url),
        finalUrl: item.finalUrl ? redactUrl(item.finalUrl) : void 0,
        filename: item.filename || "",
        mime: item.mime,
        state: item.state || "in_progress",
        totalBytes: item.totalBytes >= 0 ? item.totalBytes : void 0,
        bytesReceived: item.bytesReceived,
        error: item.error,
        startedAt: item.startTime || (/* @__PURE__ */ new Date()).toISOString(),
        endedAt: item.endTime
      };
      if (downloadsById.set(item.id, tracked), downloadsById.size > 100) {
        let first = downloadsById.keys().next().value;
        first !== void 0 && downloadsById.delete(first);
      }
      onEventCallback?.("download", { phase: "created", ...tracked });
    }), chrome.downloads.onChanged.addListener((delta) => {
      let prev = downloadsById.get(delta.id);
      prev && (delta.filename?.current && (prev.filename = delta.filename.current), delta.state?.current && (prev.state = delta.state.current), delta.error?.current && (prev.error = delta.error.current), delta.endTime?.current && (prev.endedAt = delta.endTime.current), onEventCallback?.("download", { phase: "changed", ...prev }), resolveWaiters(prev));
    }), chrome.downloads.onDeterminingFilename && chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
      let now = Date.now(), target = pendingRenames.get(item.url) ?? pendingRenames.get("*");
      if (target && target.expiresAt > now) {
        pendingRenames.delete(item.url), target === pendingRenames.get("*") && pendingRenames.delete("*");
        let cleanName = target.filename.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, "");
        suggest({ filename: cleanName, conflictAction: "uniquify" });
        return;
      }
      suggest();
    }));
  }
  async function startTabDownload(tabId, url, opts) {
    if (initDownloadListeners(), !/^https?:\/\//i.test(url)) throw new Error("\u4E0B\u8F7D\u4EC5\u5141\u8BB8 http/https URL");
    let cleanName = opts?.filename?.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, ""), id = await chrome.downloads.download({
      url,
      filename: cleanName || void 0,
      conflictAction: opts?.conflictAction || "uniquify",
      saveAs: !1
    }), [info] = await chrome.downloads.search({ id }).catch(() => []), tracked = {
      id,
      tabId,
      url: redactUrl(url),
      filename: info?.filename || cleanName || "",
      mime: info?.mime,
      state: info?.state || "in_progress",
      totalBytes: info?.totalBytes,
      bytesReceived: info?.bytesReceived,
      error: info?.error,
      startedAt: info?.startTime || (/* @__PURE__ */ new Date()).toISOString(),
      endedAt: info?.endTime
    };
    return downloadsById.set(id, tracked), tracked;
  }
  async function listTrackedDownloads(tabId) {
    initDownloadListeners();
    let recent = await chrome.downloads.search({ limit: 30, orderBy: ["-startTime"] }).catch(() => []);
    for (let item of recent) {
      let existing = downloadsById.get(item.id);
      existing ? (existing.filename = item.filename || existing.filename, existing.state = item.state, existing.totalBytes = item.totalBytes >= 0 ? item.totalBytes : existing.totalBytes, existing.bytesReceived = item.bytesReceived, existing.error = item.error, existing.endedAt = item.endTime || existing.endedAt) : downloadsById.set(item.id, {
        id: item.id,
        url: redactUrl(item.finalUrl || item.url),
        filename: item.filename || "",
        mime: item.mime,
        state: item.state,
        totalBytes: item.totalBytes >= 0 ? item.totalBytes : void 0,
        bytesReceived: item.bytesReceived,
        error: item.error,
        startedAt: item.startTime || (/* @__PURE__ */ new Date()).toISOString(),
        endedAt: item.endTime
      });
    }
    let all = [...downloadsById.values()];
    return typeof tabId == "number" ? all.filter((d) => d.tabId === void 0 || d.tabId === tabId) : all;
  }
  function armNextDownloadFilename(filename, url = "*") {
    pendingRenames.set(url, { filename, expiresAt: Date.now() + 6e4 });
  }
  async function waitForTrackedDownload(tabId, opts) {
    initDownloadListeners();
    let timeoutMs = Math.min(6e4, Math.max(500, opts?.timeoutMs || 15e3));
    return new Promise((resolve, reject) => {
      let waiter = {
        tabId,
        filename: opts?.filename,
        resolve,
        reject,
        timer: setTimeout(() => {
          downloadWaiters.delete(waiter), reject(new Error(`\u7B49\u5F85\u4E0B\u8F7D\u8D85\u65F6 (${timeoutMs}ms)`));
        }, timeoutMs)
      };
      downloadWaiters.add(waiter);
    });
  }
  async function allowAutomaticDownloadsForOrigin(urlOrOrigin, allow = !0) {
    if (!chrome.contentSettings?.automaticDownloads)
      throw new Error("\u5F53\u524D\u6D4F\u89C8\u5668\u73AF\u5883\u4E0D\u652F\u6301 contentSettings.automaticDownloads \u6743\u9650\u3002");
    let pattern = `${new URL(urlOrOrigin).origin}/*`, setting = allow ? "allow" : "ask";
    return await new Promise((resolve, reject) => {
      chrome.contentSettings.automaticDownloads.set({ primaryPattern: pattern, setting }, () => {
        let err = chrome.runtime.lastError;
        err ? reject(new Error(err.message)) : resolve();
      });
    }), { ok: !0, pattern, setting };
  }

  // src/background/tab-runtime.ts
  function withTimeout(promise, ms, label) {
    return !Number.isFinite(ms) || ms <= 0 ? promise : new Promise((resolve, reject) => {
      let timer = setTimeout(() => {
        reject(new Error(`${label} \u8D85\u65F6\uFF08${Math.round(ms / 1e3)}s\uFF09`));
      }, ms);
      promise.then(
        (v) => {
          clearTimeout(timer), resolve(v);
        },
        (e) => {
          clearTimeout(timer), reject(e);
        }
      );
    });
  }
  function isTabFrozen(tab) {
    return !!(tab && tab.frozen === !0);
  }
  var isRestrictedTabUrl = (url) => !url || /^(chrome|edge|about|chrome-extension|extension|devtools|view-source|chrome-untrusted|edge-untrusted):|^https:\/\/(chromewebstore\.google\.com|chrome\.google\.com\/webstore|microsoftedge\.microsoft\.com\/addons|ntp\.msn\.(com|cn)\/)/i.test(url);
  function isScriptRestrictionError(err) {
    let msg = err instanceof Error ? err.message : String(err ?? "");
    return /cannot be scripted|extensions gallery|Cannot access (?:a |contents of )|受保护|restricted/i.test(msg);
  }
  var ALWAYS_READONLY_ACTIONS = /* @__PURE__ */ new Set([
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
    "network"
  ]);
  function isReadOnlyBrowserAction(action, args) {
    let act = action.toLowerCase();
    return ALWAYS_READONLY_ACTIONS.has(act) ? !0 : act === "cookies" || act === "storage" ? String(args?.op || "get").toLowerCase() === "get" : act === "downloads" ? String(args?.op || "list").toLowerCase() === "list" : act === "dialog" ? args?.status === !0 : !1;
  }
  function resolveCommandTimeoutMs(action, args) {
    let act = action.toLowerCase(), extraMs = 0;
    if (["wait", "navigate", "open_url", "open_tab", "back", "forward", "reload", "download", "downloads"].includes(act)) {
      let candidate = Number(args?.timeoutMs ?? args?.ms ?? 0);
      Number.isFinite(candidate) && candidate > 0 && (extraMs = candidate);
    }
    return extraMs > 0 ? Math.min(75e3, Math.max(2e4, extraMs + 12e3)) : 22e3;
  }
  function pickPreferredActiveTab(focused, normalActives, allNormalTabs, isRestricted) {
    let isUsable = (t) => !!(t && typeof t.id == "number" && !isRestricted(t.url)), isAwake = (t) => !isTabFrozen(t) && t.discarded !== !0;
    if (isUsable(focused) && isAwake(focused)) return focused;
    let awakeActive = normalActives.find((t) => isUsable(t) && isAwake(t));
    if (awakeActive) return awakeActive;
    if (isUsable(focused)) return focused;
    let anyActive = normalActives.find((t) => isUsable(t));
    if (anyActive) return anyActive;
    let anyAwake = allNormalTabs.find((t) => isUsable(t) && isAwake(t));
    if (anyAwake) return anyAwake;
    let anyUsable = allNormalTabs.find((t) => isUsable(t));
    return anyUsable || (focused ?? normalActives[0] ?? null);
  }
  function resolveTabContext(focused, normal, windowId) {
    let candidates = windowId === void 0 ? normal : normal.filter((t) => t.windowId === windowId), active = candidates.filter((t) => t.active), current = windowId === void 0 ? focused : active[0] ?? null, previous = current?.url?.startsWith("chrome-extension://") ? candidates.filter((t) => t.windowId === current.windowId && !isRestrictedTabUrl(t.url)).sort((a, b) => (b.lastAccessed ?? 0) - (a.lastAccessed ?? 0))[0] : void 0;
    return { target: pickPreferredActiveTab(previous ?? current, active, candidates, isRestrictedTabUrl), pages: normal.filter((t) => typeof t.id == "number" && !isRestrictedTabUrl(t.url)) };
  }
  async function reloadDiscardedTab(tabId, timeoutMs = 8e3) {
    let settled = !1, onUpdated = null, loaded = new Promise((resolve) => {
      let finish = () => {
        settled || (settled = !0, onUpdated && chrome.tabs.onUpdated.removeListener(onUpdated), resolve());
      };
      onUpdated = (id, change) => {
        id === tabId && change.status === "complete" && finish();
      }, chrome.tabs.onUpdated.addListener(onUpdated), setTimeout(finish, timeoutMs);
    });
    try {
      await chrome.tabs.reload(tabId), await loaded;
    } finally {
      onUpdated && chrome.tabs.onUpdated.removeListener(onUpdated);
    }
    return chrome.tabs.get(tabId).catch(() => null);
  }

  // src/background/debugger-host.ts
  var AUTOMATION_IDLE_MS = 9e4, ATTACH_ERROR_HINT = "\u9644\u52A0\u8C03\u8BD5\u5668\u5931\u8D25\uFF1A\u5F53\u524D\u6807\u7B7E\u9875\u5DF2\u88AB F12 DevTools \u6216\u5176\u4ED6\u6269\u5C55\u5360\u7528\u8C03\u8BD5\u6743\u9650\uFF0C\u8BF7\u5173\u95ED F12 / \u51B2\u7A81\u6269\u5C55\u540E\u91CD\u8BD5\u3002", tabs = /* @__PURE__ */ new Map(), tabQueues = /* @__PURE__ */ new Map(), childSessions = /* @__PURE__ */ new Map(), pendingDialogs = /* @__PURE__ */ new Map(), cErrs = /* @__PURE__ */ new Map(), nErrs = /* @__PURE__ */ new Map(), consoleLog = /* @__PURE__ */ new Map(), netLog = /* @__PURE__ */ new Map(), reqMap = /* @__PURE__ */ new Map(), inflightReqs = /* @__PURE__ */ new Map(), cdpEventCallback = null, detachedCallback = null;
  function setDebuggerCallbacks(cb) {
    cdpEventCallback = cb.onCdpEvent ?? null, detachedCallback = cb.onDetached ?? null;
  }
  var pushCapped = (m, id, v, cap = 120) => {
    let l = m.get(id) ?? [];
    l.push(v), l.length > cap && l.shift(), m.set(id, l);
  };
  function serializeTab(tabId, fn) {
    let next = (tabQueues.get(tabId) ?? Promise.resolve()).then(fn, fn), settled = next.catch(() => {
    });
    return tabQueues.set(tabId, settled), settled.then(() => {
      tabQueues.get(tabId) === settled && tabQueues.delete(tabId);
    }), next;
  }
  function cleanupTabAttachment(tabId) {
    let st = tabs.get(tabId);
    st?.autoReleaseTimer && clearTimeout(st.autoReleaseTimer), tabs.delete(tabId);
    for (let [sid, info] of childSessions.entries())
      info.tabId === tabId && childSessions.delete(sid);
    pendingDialogs.delete(tabId), reqMap.delete(tabId), inflightReqs.delete(tabId);
  }
  var isDebuggerAttached = (tabId) => tabs.has(tabId), listAttachedDebuggerTabs = () => [...tabs.keys()], getTabDiagnostics = (tabId) => ({
    attached: tabs.has(tabId),
    consoleErrors: [...cErrs.get(tabId) ?? []],
    networkFailures: [...nErrs.get(tabId) ?? []]
  }), getTabConsoleEntries = (tabId, level, limit = 100) => {
    let list = consoleLog.get(tabId) ?? [];
    return (level ? list.filter((x) => x.level.toLowerCase() === level.toLowerCase()) : list).slice(-Math.max(1, Math.min(200, limit)));
  }, clearTabConsoleEntries = (tabId) => {
    consoleLog.delete(tabId), cErrs.delete(tabId);
  }, getTabNetworkEntries = (tabId, opts) => {
    let list = [...netLog.get(tabId) ?? []];
    if (opts?.errorsOnly && (list = list.filter((x) => x.failed || x.status !== void 0 && x.status >= 400)), opts?.filter) {
      let f = opts.filter.toLowerCase();
      list = list.filter((x) => x.url.toLowerCase().includes(f) || x.method.toLowerCase().includes(f));
    }
    return list.slice(-Math.max(1, Math.min(250, opts?.limit ?? 100)));
  }, clearTabNetworkEntries = (tabId) => {
    netLog.delete(tabId), nErrs.delete(tabId);
  }, getPendingDialog = (tabId) => pendingDialogs.get(tabId) ?? null, getInflightNetworkCount = (tabId) => inflightReqs.get(tabId)?.size ?? 0;
  function listChildCdpSessions(tabId) {
    let all = [...childSessions.values()];
    return typeof tabId == "number" ? all.filter((s) => s.tabId === tabId) : all;
  }
  var FOREIGN_FRAME_RETRIES_MS = [50, 100, 200, 400];
  async function clearForeignExtensionIframes(tabId) {
    try {
      return (await withTimeout(
        chrome.scripting.executeScript({
          target: { tabId, allFrames: !0 },
          injectImmediately: !0,
          args: [chrome.runtime.id],
          func: (selfId) => {
            let removed = 0, visit = (root) => {
              let walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
              for (let node = walker.nextNode(); node; node = walker.nextNode()) {
                let el = node, tag = el.tagName.toUpperCase();
                if (tag === "IFRAME" || tag === "FRAME") {
                  let src = el.getAttribute("src") || "";
                  src.startsWith("chrome-extension://") && !src.startsWith(`chrome-extension://${selfId}/`) && (tag === "FRAME" ? el.setAttribute("src", "about:blank") : el.getAttribute("srcdoc") === null && el.setAttribute("srcdoc", ""), el.style.setProperty("display", "none", "important"), removed++);
                }
                el.shadowRoot && visit(el.shadowRoot);
              }
            };
            return visit(document), removed;
          }
        }),
        3e3,
        "clearForeignExtensionIframes"
      ) ?? []).reduce((sum, item) => sum + Number(item?.result ?? 0), 0);
    } catch {
      return 0;
    }
  }
  async function enableBaseCdpDomains(tabId, st) {
    let target = { tabId }, commands = [
      ["Runtime.enable"],
      ["Log.enable"],
      ["Network.enable"],
      ["Page.enable"],
      ["Page.setLifecycleEventsEnabled", { enabled: !0 }],
      ["DOM.enable"]
    ];
    for (let [method, params] of commands)
      st.domainsEnabled.has(method) || (await withTimeout(chrome.debugger.sendCommand(target, method, params), 4e3, `CDP ${method}`).catch(() => {
      }), st.domainsEnabled.add(method));
    st.domainsEnabled.has("Target.setAutoAttach") || (await withTimeout(
      chrome.debugger.sendCommand(target, "Target.setAutoAttach", {
        autoAttach: !0,
        waitForDebuggerOnStart: !1,
        flatten: !0
      }),
      4e3,
      "CDP Target.setAutoAttach"
    ).catch(() => {
    }), st.domainsEnabled.add("Target.setAutoAttach"));
  }
  function scheduleAutomationIdleDetach(tabId, st) {
    st.autoReleaseTimer && clearTimeout(st.autoReleaseTimer), st.holders.has("automation") && (st.autoReleaseTimer = setTimeout(() => {
      detachDebuggerHolder(tabId, "automation");
    }, AUTOMATION_IDLE_MS));
  }
  async function ownsDebugger(tabId) {
    return withTimeout(chrome.debugger.sendCommand({ tabId }, "Target.getTargetInfo"), 2e3, "CDP Target.getTargetInfo").then(() => !0).catch(() => !1);
  }
  async function acquireDebuggerHolder(tabId, holderKey, opts) {
    return serializeTab(tabId, async () => {
      let st = tabs.get(tabId), target = { tabId };
      if (!st) {
        let attached = !1;
        try {
          await withTimeout(chrome.debugger.attach(target, "1.3"), 15e3, "chrome.debugger.attach"), attached = !0;
        } catch (e) {
          let raw = e instanceof Error ? e.message : String(e);
          if (/Another debugger is already attached/i.test(raw))
            if (await ownsDebugger(tabId)) attached = !0;
            else throw new Error(ATTACH_ERROR_HINT);
          else if (/different extension|chrome-extension:\/\//i.test(raw)) {
            if (opts?.clearForeignFrames === !0)
              for (let delay of FOREIGN_FRAME_RETRIES_MS) {
                if (await clearForeignExtensionIframes(tabId) <= 0) break;
                await new Promise((r) => setTimeout(r, delay));
                try {
                  await withTimeout(chrome.debugger.attach(target, "1.3"), 15e3, "chrome.debugger.attach"), attached = !0;
                  break;
                } catch {
                }
              }
            if (!attached) throw new Error(ATTACH_ERROR_HINT);
          } else
            throw e instanceof Error ? e : new Error(raw);
        }
        st = { holders: /* @__PURE__ */ new Set(), domainsEnabled: /* @__PURE__ */ new Set(), lastLifecycle: /* @__PURE__ */ new Set() }, tabs.set(tabId, st);
      }
      return st.holders.add(holderKey), await enableBaseCdpDomains(tabId, st), opts?.focusEmulation && !st.domainsEnabled.has("Emulation.setFocusEmulationEnabled") && (await chrome.debugger.sendCommand(target, "Emulation.setFocusEmulationEnabled", { enabled: !0 }).catch(() => {
      }), st.domainsEnabled.add("Emulation.setFocusEmulationEnabled")), opts?.interceptFileChooser && !st.domainsEnabled.has("Page.setInterceptFileChooserDialog") && (await chrome.debugger.sendCommand(target, "Page.setInterceptFileChooserDialog", { enabled: !0 }).catch(() => {
      }), st.domainsEnabled.add("Page.setInterceptFileChooserDialog")), holderKey === "automation" && scheduleAutomationIdleDetach(tabId, st), st;
    });
  }
  async function attachDebuggerWithSweep(tabId, clearForeignFrames = !1) {
    await acquireDebuggerHolder(tabId, "manual", { clearForeignFrames });
  }
  async function detachDebuggerHolder(tabId, holderKey) {
    return serializeTab(tabId, async () => {
      let st = tabs.get(tabId);
      st && (st.holders.delete(holderKey), holderKey === "automation" && st.autoReleaseTimer && (clearTimeout(st.autoReleaseTimer), st.autoReleaseTimer = void 0), !(st.holders.size > 0) && (cleanupTabAttachment(tabId), await chrome.debugger.detach({ tabId }).catch(() => {
      })));
    });
  }
  async function detachDebugger(tabId) {
    return serializeTab(tabId, async () => {
      tabs.has(tabId) && (cleanupTabAttachment(tabId), await chrome.debugger.detach({ tabId }).catch(() => {
      }));
    });
  }
  async function detachAllHolders(holderKey) {
    await Promise.all([...tabs.keys()].map((id) => detachDebuggerHolder(id, holderKey)));
  }
  async function toggleErrorCapture(tabId) {
    return tabs.get(tabId)?.holders.has("manual") ? (await detachDebuggerHolder(tabId, "manual"), !1) : (await attachDebuggerWithSweep(tabId), !0);
  }
  async function sendCdpCommand(tabId, method, params = {}, opts) {
    let holder = opts?.holderKey || "automation";
    return await acquireDebuggerHolder(tabId, holder, {
      clearForeignFrames: opts?.clearForeignFrames,
      interceptFileChooser: opts?.interceptFileChooser,
      focusEmulation: opts?.focusEmulation
    }), serializeTab(tabId, async () => {
      let st = tabs.get(tabId);
      st && holder === "automation" && scheduleAutomationIdleDetach(tabId, st);
      let target = opts?.sessionId ? { tabId, sessionId: opts.sessionId } : { tabId };
      return await withTimeout(
        chrome.debugger.sendCommand(target, method, params),
        15e3,
        `CDP ${method}`
      );
    });
  }
  async function wakeFrozenTabViaCdp(tabId) {
    try {
      return await sendCdpCommand(tabId, "Page.setWebLifecycleState", { state: "active" }), !0;
    } catch {
      return !1;
    }
  }
  async function evaluateInTabViaDebugger(tabId, expression, sessionId) {
    let res = await sendCdpCommand(
      tabId,
      "Runtime.evaluate",
      { expression, awaitPromise: !0, returnByValue: !0 },
      { sessionId }
    );
    if (res.exceptionDetails)
      throw new Error(res.exceptionDetails.exception?.description || res.exceptionDetails.text || "evaluate \u6267\u884C\u5F02\u5E38");
    return res.result?.value ?? res.result?.description ?? null;
  }
  async function adoptOrphanDebuggers() {
    if (!chrome.debugger?.getTargets) return [];
    let targets = await chrome.debugger.getTargets().catch(() => []), adopted = [];
    for (let t of targets) {
      let id = t.tabId;
      !t.attached || id === void 0 || tabs.has(id) || await serializeTab(id, async () => {
        if (tabs.has(id) || !await ownsDebugger(id)) return;
        let st = { holders: /* @__PURE__ */ new Set(["automation"]), domainsEnabled: /* @__PURE__ */ new Set(), lastLifecycle: /* @__PURE__ */ new Set() };
        tabs.set(id, st), scheduleAutomationIdleDetach(id, st), await enableBaseCdpDomains(id, st), adopted.push(id);
      });
    }
    return adopted;
  }
  async function fetchResponseSnippet(tabId, requestId, mimeType) {
    if (!(mimeType && !/json|text|xml|javascript|html|x-www-form-urlencoded/i.test(mimeType)))
      try {
        let res = await chrome.debugger.sendCommand({ tabId }, "Network.getResponseBody", { requestId });
        return !res?.body || res.base64Encoded ? void 0 : redactText(res.body.slice(0, 1200));
      } catch {
        return;
      }
  }
  function initDebuggerListeners() {
    chrome.debugger.onDetach.addListener((s, reason) => {
      s.tabId && (cleanupTabAttachment(s.tabId), detachedCallback?.(s.tabId, reason || "detached"));
    }), chrome.tabs.onRemoved.addListener((id) => {
      cleanupTabAttachment(id), cErrs.delete(id), nErrs.delete(id), consoleLog.delete(id), netLog.delete(id);
    }), chrome.debugger.onEvent.addListener((src, method, raw) => {
      let id = src.tabId;
      if (!id || !tabs.has(id)) return;
      let p = raw ?? {}, ts = (/* @__PURE__ */ new Date()).toISOString(), sessionId = src.sessionId;
      if (method === "Target.attachedToTarget" && p.sessionId ? (childSessions.set(String(p.sessionId), {
        sessionId: String(p.sessionId),
        tabId: id,
        targetId: String(p.targetInfo?.targetId || ""),
        type: String(p.targetInfo?.type || "iframe"),
        url: redactUrl(String(p.targetInfo?.url || ""))
      }), (p.targetInfo?.type === "iframe" || p.targetInfo?.type === "page") && (chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "Runtime.enable").catch(() => {
      }), chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "DOM.enable").catch(() => {
      }))) : method === "Target.detachedFromTarget" && p.sessionId ? childSessions.delete(String(p.sessionId)) : method === "Page.javascriptDialogOpening" ? pendingDialogs.set(id, {
        open: !0,
        type: p.type || "alert",
        message: redactText(String(p.message || "")),
        defaultPrompt: typeof p.defaultPrompt == "string" ? p.defaultPrompt : void 0,
        url: redactUrl(String(p.url || "")),
        hasBrowserHandler: !!p.hasBrowserHandler,
        timestamp: ts
      }) : method === "Page.javascriptDialogClosed" ? pendingDialogs.delete(id) : method === "Page.downloadWillBegin" && p.guid ? recordDownloadWillBegin(id, String(p.guid), String(p.url || ""), typeof p.suggestedFilename == "string" ? p.suggestedFilename : void 0) : method === "Page.lifecycleEvent" && p.name ? tabs.get(id)?.lastLifecycle.add(String(p.name)) : (method === "Page.frameStartedNavigating" || method === "Page.frameNavigated") && (!p.frameId || p.frame?.parentId === void 0) && tabs.get(id)?.lastLifecycle.clear(), method === "Network.requestWillBeSent" && p.requestId) {
        let rid = String(p.requestId), m = reqMap.get(id);
        m || (m = /* @__PURE__ */ new Map(), reqMap.set(id, m));
        let entry = { requestId: rid, method: p.request?.method || "GET", url: redactUrl(p.request?.url || ""), timestamp: ts };
        m.set(rid, { method: entry.method, url: entry.url, startTs: Date.now(), entry }), pushCapped(netLog, id, entry, 250);
        let inf = inflightReqs.get(id);
        if (inf || (inf = /* @__PURE__ */ new Set(), inflightReqs.set(id, inf)), inf.add(rid), m.size > 500) {
          let first = m.keys().next().value;
          first && m.delete(first);
        }
      } else if (method === "Network.loadingFinished" && p.requestId) {
        let rid = String(p.requestId);
        inflightReqs.get(id)?.delete(rid);
        let tracked = reqMap.get(id)?.get(rid);
        tracked?.entry && (tracked.entry.durationMs = Date.now() - tracked.startTs);
      } else if (method === "Runtime.exceptionThrown") {
        let text = redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception"), url = redactUrl(p.exceptionDetails?.url || ""), line = typeof p.exceptionDetails?.lineNumber == "number" ? p.exceptionDetails.lineNumber + 1 : void 0;
        pushCapped(consoleLog, id, { level: "exception", text, url, line, timestamp: ts }, 200), pushCapped(cErrs, id, { level: "exception", text, url, line, timestamp: ts }, 80);
      } else if (method === "Runtime.consoleAPICalled") {
        let text = redactText((p.args || []).map((a) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2e3), level = String(p.type || "log");
        pushCapped(consoleLog, id, { level, text, timestamp: ts }, 200), (level === "error" || level === "assert") && pushCapped(cErrs, id, { level, text, timestamp: ts }, 80);
      } else if (method === "Log.entryAdded" && p.entry) {
        let level = String(p.entry.level || "log"), text = redactText(String(p.entry.text || "")).slice(0, 2e3), url = redactUrl(p.entry.url || "");
        pushCapped(consoleLog, id, { level: `log.${level}`, text, url, timestamp: ts }, 200), level === "error" && pushCapped(cErrs, id, { level: "log.error", text, url, timestamp: ts }, 80);
      } else if (method === "Network.responseReceived" && p.requestId) {
        let rid = String(p.requestId), reqInfo = reqMap.get(id)?.get(rid);
        if (reqInfo?.entry && (reqInfo.entry.status = p.response?.status, reqInfo.entry.statusText = p.response?.statusText, reqInfo.entry.mimeType = p.response?.mimeType, reqInfo.entry.failed = (p.response?.status ?? 0) >= 400), (p.response?.status ?? 0) >= 400) {
          let item = {
            method: reqInfo?.method || "HTTP",
            url: redactUrl(p.response.url || reqInfo?.url || ""),
            status: p.response.status,
            statusText: p.response.statusText,
            mimeType: p.response.mimeType,
            requestHeaders: redactHeaders(p.response.requestHeaders),
            timestamp: ts
          };
          pushCapped(nErrs, id, item, 80), fetchResponseSnippet(id, rid, p.response.mimeType).then((snip) => {
            snip && (item.responseBodySnippet = snip);
          });
        }
      } else if (method === "Network.loadingFailed" && p.requestId) {
        let rid = String(p.requestId);
        inflightReqs.get(id)?.delete(rid);
        let reqInfo = reqMap.get(id)?.get(rid);
        reqInfo?.entry && (reqInfo.entry.failed = !0, reqInfo.entry.errorText = p.errorText || "Failed", reqInfo.entry.durationMs = Date.now() - reqInfo.startTs), pushCapped(nErrs, id, {
          method: reqInfo?.method || "NETWORK",
          url: reqInfo?.url || redactUrl(rid),
          status: 0,
          statusText: p.errorText || "Failed",
          timestamp: ts
        }, 80);
      }
      cdpEventCallback?.({ tabId: id, sessionId, method, params: p });
    });
  }

  // src/background/tab-groups.ts
  var TAB_STATE_KEY = "fufucode.tabState.v1", tabOwners = /* @__PURE__ */ new Map(), chatGroups = /* @__PURE__ */ new Map(), workingTabs = /* @__PURE__ */ new Map(), lastNotifAt = 0, hydratePromise = null;
  function ensureTabStateHydrated() {
    return hydratePromise || (hydratePromise = (async () => {
      try {
        let stored = (await chrome.storage.session.get(TAB_STATE_KEY))[TAB_STATE_KEY];
        if (stored?.owners)
          for (let [k, v] of Object.entries(stored.owners)) {
            let id = Number(k);
            Number.isFinite(id) && typeof v == "string" && tabOwners.set(id, v);
          }
        if (stored?.groups)
          for (let [k, v] of Object.entries(stored.groups))
            typeof v == "number" && chatGroups.set(k, v);
        if (stored?.working) {
          let now = Date.now();
          for (let [k, v] of Object.entries(stored.working)) {
            let id = Number(k);
            Number.isFinite(id) && v && now - (v.at || 0) < 12e4 && workingTabs.set(id, v);
          }
        }
      } catch {
      }
    })(), hydratePromise);
  }
  function persistTabState() {
    chrome.storage.session.set({
      [TAB_STATE_KEY]: {
        owners: Object.fromEntries([...tabOwners.entries()].map(([k, v]) => [String(k), v])),
        groups: Object.fromEntries(chatGroups.entries()),
        working: Object.fromEntries([...workingTabs.entries()].map(([k, v]) => [String(k), v]))
      }
    }).catch(() => {
    });
  }
  async function notifyUser(title, message, priority = 1, id) {
    let now = Date.now();
    if (!id && now - lastNotifAt < 1200 && priority < 2) return null;
    lastNotifAt = now;
    let notifId = id || `fufu-${now}-${Math.random().toString(36).slice(2, 6)}`;
    return chrome.notifications.create(notifId, {
      type: "basic",
      iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
      title,
      message: message.slice(0, 300),
      priority
    }, () => void chrome.runtime.lastError), notifId;
  }
  async function ensureTabReadyForScript(tabId) {
    let tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(tab.url)) throw new Error(`\u7CFB\u7EDF\u9875\u9762\u53D7\u4FDD\u62A4\uFF0C\u65E0\u6CD5\u6CE8\u5165\uFF1A${tab.url || "(empty)"}`);
    if (tab.discarded === !0) {
      let reloaded = await reloadDiscardedTab(tabId);
      reloaded && (tab = reloaded);
    }
    return isTabFrozen(tab) && await wakeFrozenTabViaCdp(tabId), tab;
  }
  async function executeScriptSafe(tabId, injection, timeoutMs = 8e3) {
    await ensureTabReadyForScript(tabId);
    let run = (ms) => withTimeout(
      chrome.scripting.executeScript({
        target: { tabId },
        ...injection
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
      }),
      ms,
      "scripting.executeScript"
    );
    try {
      return await run(timeoutMs);
    } catch (err) {
      if (!(err instanceof Error ? err.message : String(err)).includes("\u8D85\u65F6") || !await wakeFrozenTabViaCdp(tabId)) throw err;
      return await run(Math.min(timeoutMs, 6e3));
    }
  }
  async function ensureScriptInjected(tabId, files) {
    await executeScriptSafe(tabId, { files });
  }
  async function overlayIfPresent(tabId, msg, timeoutMs = 800) {
    try {
      return await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayIfPresent");
    } catch {
      return null;
    }
  }
  async function ensureOverlay(tabId, timeoutMs = 800) {
    (await overlayIfPresent(tabId, { t: "overlay:ping" }, timeoutMs))?.ok || await executeScriptSafe(tabId, { files: ["content/overlay.js"] }, Math.max(timeoutMs, 2500));
  }
  var overlayCall = async (tabId, msg, timeoutMs = 800) => {
    try {
      let tab = await chrome.tabs.get(tabId).catch(() => null);
      return !tab || isRestrictedTabUrl(tab.url) || tab.discarded === !0 || isTabFrozen(tab) ? null : (await ensureOverlay(tabId, timeoutMs), await withTimeout(chrome.tabs.sendMessage(tabId, msg, { frameId: 0 }), timeoutMs, "overlayCall"));
    } catch {
      return null;
    }
  }, getTabOwner = (tabId) => tabOwners.get(tabId) ?? null, setTabOwner = (tabId, chatKey) => {
    tabOwners.set(tabId, chatKey), persistTabState();
  }, findSessionTab = async (chatKey) => {
    await ensureTabStateHydrated();
    for (let [id, owner] of tabOwners.entries()) {
      if (owner !== chatKey) continue;
      let t = await chrome.tabs.get(id).catch(() => null);
      if (t && !isRestrictedTabUrl(t.url)) return t;
      t || (tabOwners.delete(id), persistTabState());
    }
    return null;
  };
  async function ensureTabInChatGroup(tabId, chatKey, label) {
    await ensureTabStateHydrated();
    try {
      let tab = await chrome.tabs.get(tabId);
      if (isRestrictedTabUrl(tab.url) || tab.pinned) return;
      tabOwners.set(tabId, chatKey);
      let groupKey = `${chatKey}:${tab.windowId}`, gid = chatGroups.get(groupKey);
      if (gid !== void 0)
        try {
          (await chrome.tabGroups.get(gid)).windowId !== tab.windowId ? (gid = void 0, chatGroups.delete(groupKey)) : await chrome.tabs.group({ tabIds: [tabId], groupId: gid });
        } catch {
          gid = void 0, chatGroups.delete(groupKey);
        }
      return gid === void 0 && (gid = await chrome.tabs.group({ tabIds: [tabId], createProperties: { windowId: tab.windowId } }), await chrome.tabGroups.update(gid, { title: `FuFuCode \xB7 ${(label || "\u534F\u540C").slice(0, 18)}`, color: "cyan" }), chatGroups.set(groupKey, gid)), persistTabState(), (await chrome.tabGroups.get(gid)).title || "FuFuCode";
    } catch {
      persistTabState();
      return;
    }
  }
  async function setWorkingTab(tabId, label, groupLabel) {
    workingTabs.set(tabId, { label, groupLabel, at: Date.now() }), persistTabState();
    let tab = await chrome.tabs.get(tabId).catch(() => null);
    !tab?.active || tab.discarded || isTabFrozen(tab) || await overlayCall(tabId, { t: "overlay:showWorking", label, groupLabel });
  }
  async function clearWorkingTab(tabId) {
    workingTabs.delete(tabId), persistTabState(), await overlayIfPresent(tabId, { t: "overlay:hideWorking" });
  }
  async function restoreWorkingOverlayIfNeeded(tabId) {
    await ensureTabStateHydrated();
    let state = workingTabs.get(tabId);
    if (state) {
      if (Date.now() - state.at > 12e4) {
        workingTabs.delete(tabId), persistTabState();
        return;
      }
      await overlayCall(tabId, { t: "overlay:showWorking", label: state.label, groupLabel: state.groupLabel });
    }
  }
  async function groupTabsExplicit(tabIds, title, color) {
    let validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
    if (!validIds.length) throw new Error("\u7F3A\u5C11\u6709\u6548\u7684 tabIds");
    let tabs2 = (await Promise.all(validIds.map((id) => chrome.tabs.get(id).catch(() => null)))).filter((t) => !!t?.id), byWindow = /* @__PURE__ */ new Map();
    for (let t of tabs2) {
      let wid = t.windowId ?? -1, arr = byWindow.get(wid) ?? [];
      arr.push(t.id), byWindow.set(wid, arr);
    }
    let groupIds = [];
    for (let [windowId, ids] of byWindow.entries()) {
      let gid = await chrome.tabs.group(windowId >= 0 ? { tabIds: ids, createProperties: { windowId } } : { tabIds: ids });
      (title || color) && await chrome.tabGroups.update(gid, {
        ...title ? { title: title.slice(0, 32) } : {},
        ...color ? { color } : {}
      }).catch(() => {
      }), groupIds.push(gid);
    }
    return { ok: !0, groupIds, tabIds: tabs2.map((t) => t.id) };
  }
  async function ungroupTabsExplicit(tabIds) {
    let validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
    if (!validIds.length) throw new Error("\u7F3A\u5C11\u6709\u6548\u7684 tabIds");
    return await chrome.tabs.ungroup(validIds), { ok: !0, ungrouped: validIds };
  }
  async function removeTabClean(tabId) {
    await chrome.tabs.ungroup(tabId).catch(() => {
    });
    let lastErr;
    for (let i = 0; i < 3; i++)
      try {
        await chrome.tabs.remove(tabId), workingTabs.delete(tabId), tabOwners.delete(tabId), persistTabState();
        return;
      } catch (e) {
        lastErr = e, i < 2 && await new Promise((r) => setTimeout(r, 80 * (i + 1)));
      }
    throw lastErr instanceof Error ? lastErr : new Error(String(lastErr));
  }
  function tabToBrief(t) {
    return {
      tabId: t.id ?? -1,
      title: t.title || t.url || `Tab ${t.id}`,
      url: redactUrl(t.url || ""),
      favIconUrl: t.favIconUrl,
      active: t.active,
      windowId: t.windowId,
      pinned: t.pinned,
      discarded: t.discarded,
      frozen: isTabFrozen(t),
      groupId: t.groupId,
      status: t.status,
      openerTabId: t.openerTabId,
      inChatKey: typeof t.id == "number" ? tabOwners.get(t.id) ?? null : null
    };
  }
  async function listOpenTabs() {
    return await ensureTabStateHydrated(), (await chrome.tabs.query({})).filter((t) => typeof t.id == "number").map(tabToBrief);
  }
  async function openOrFocusFullTab(windowId) {
    let url = chrome.runtime.getURL("panel.html?mode=fulltab");
    windowId ??= (await chrome.windows.getLastFocused()).id;
    let hit = (await chrome.tabs.query({ url, windowId }))[0];
    if (hit?.id !== void 0) {
      let tab = await chrome.tabs.update(hit.id, { active: !0 });
      return tab?.windowId !== void 0 && await chrome.windows.update(tab.windowId, { focused: !0 }).catch(() => {
      }), tab;
    }
    return chrome.tabs.create({ url, windowId, active: !0 });
  }
  chrome.tabs.onRemoved.addListener((id) => {
    (tabOwners.delete(id) || workingTabs.delete(id)) && persistTabState();
  });

  // src/background/page-context.ts
  function collectOptions(args) {
    let scope = args.scope === void 0 ? "page" : args.scope;
    if (scope !== "page" && scope !== "selection" && scope !== "element") throw new Error("scope \u5FC5\u987B\u662F page\u3001selection \u6216 element");
    if (scope !== "element") {
      if (args.selector !== void 0) throw new Error('\u6307\u5B9A selector \u65F6\u8BF7\u4F7F\u7528 scope="element"');
      return { scope };
    }
    if (typeof args.selector != "string" || !args.selector.trim()) throw new Error("\u91C7\u96C6\u5143\u7D20\u9700\u8981 CSS selector");
    return { scope, selector: args.selector.trim() };
  }
  async function collectTabMd(tabId, options, authorizedUrl) {
    let tab = await chrome.tabs.get(tabId);
    if (authorizedUrl && authorizedUrl !== tab.url) throw new Error("\u76EE\u6807\u7F51\u9875\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
    if (isRestrictedTabUrl(tab.url)) throw new Error("\u65E0\u6CD5\u91C7\u96C6\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762");
    await ensureScriptInjected(tabId, ["content/collector.js"]);
    let [{ result } = {}] = await executeScriptSafe(tabId, {
      args: [options ?? null, tab.url],
      func: (spec, expectedUrl) => {
        try {
          return location.href !== expectedUrl ? { error: "\u76EE\u6807\u7F51\u9875\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6" } : { value: window.__fufucodeCollect?.(spec ?? void 0) };
        } catch (err) {
          return { error: err instanceof Error ? err.message : String(err) };
        }
      }
    }), col = result?.value;
    if (!col) throw new Error(result?.error || "\u9875\u9762\u63D0\u7EAF\u5931\u8D25");
    let content = options?.scope === "selection" ? col.selection : options ? col.markdown : [
      col.devErrors.length ? `## \u5F00\u53D1\u670D\u52A1\u5668\u62A5\u9519
` + col.devErrors.join(`
`) : "",
      col.selection ? `## \u9009\u4E2D\u6587\u672C
` + col.selection : "",
      col.markdown ? `## \u6B63\u6587 Markdown
` + col.markdown : ""
    ].filter(Boolean).join(`

`);
    return { title: col.title, url: col.url, content, devErrors: col.devErrors };
  }

  // src/background/reverse-host.ts
  function isReverseCapableHost(host) {
    return !!(host && host.hostType !== "native" && /^https?:\/\//i.test(host.url || ""));
  }
  function reverseHostKey(host) {
    return isReverseCapableHost(host) ? `${host.id}|${host.url}|${host.token || ""}` : null;
  }
  function pickReverseHost(hosts, preferredHostId) {
    let candidates = hosts.filter(isReverseCapableHost);
    if (!candidates.length) return null;
    if (preferredHostId) {
      let preferred = candidates.find((h) => h.id === preferredHostId);
      if (preferred) return preferred;
    }
    return candidates.find((h) => h.hostType === "host") ?? candidates.find((h) => h.hostType === "app" || h.hostType === "fui") ?? candidates[0] ?? null;
  }

  // src/background/capture.ts
  var GIF_FRAMES_KEY = "fufucode.gifFrames.v1", gifFrames = /* @__PURE__ */ new Map(), gifHydrate = null, offscreenInit = null;
  async function ensureGifHydrated() {
    return gifHydrate || (gifHydrate = (async () => {
      try {
        let s = (await chrome.storage.session.get(GIF_FRAMES_KEY))[GIF_FRAMES_KEY];
        if (s && typeof s == "object")
          for (let [k, arr] of Object.entries(s))
            Array.isArray(arr) && gifFrames.set(k, arr.filter((x) => typeof x == "string"));
      } catch {
      }
    })(), gifHydrate);
  }
  function persistGifFrames() {
    let totalChars = 0;
    for (let arr of gifFrames.values()) for (let f of arr) totalChars += f.length;
    if (totalChars > 65e5)
      for (let arr of gifFrames.values())
        for (; totalChars > 6e6 && arr.length > 1; ) totalChars -= arr.shift().length;
    chrome.storage.session.set({ [GIF_FRAMES_KEY]: Object.fromEntries(gifFrames.entries()) }).catch(() => {
    });
  }
  async function recordRunScreenshot(key, url) {
    await ensureGifHydrated();
    let arr = gifFrames.get(key) ?? [];
    arr.push(url), arr.length > 30 && arr.shift(), gifFrames.set(key, arr), persistGifFrames();
  }
  async function getRunScreenshots(key) {
    return await ensureGifHydrated(), [...gifFrames.get(key) ?? []];
  }
  async function captureVisibleTabPng(tabId) {
    let tab = await chrome.tabs.get(tabId);
    if (tab.windowId === void 0) throw new Error("\u6807\u7B7E\u9875\u7F3A\u5C11\u6240\u5C5E\u7A97\u53E3");
    await overlayIfPresent(tabId, { t: "overlay:conceal" });
    let verify = async () => {
      let now = await chrome.tabs.get(tabId);
      if (!now.active || now.windowId !== tab.windowId || now.url !== tab.url || isRestrictedTabUrl(now.url))
        throw new Error("\u622A\u56FE\u76EE\u6807\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u9009\u62E9");
    };
    try {
      await verify();
      let image = await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" });
      return await verify(), image;
    } finally {
      await overlayIfPresent(tabId, { t: "overlay:reveal" });
    }
  }
  async function cropAndAnnotate(srcUrl, rect, strokes) {
    let bmp = await createImageBitmap(await (await fetch(srcUrl)).blob());
    try {
      let scaleX = rect.vw && rect.vw > 0 ? bmp.width / rect.vw : rect.dpr && rect.dpr > 0 ? rect.dpr : 1, scaleY = rect.vh && rect.vh > 0 ? bmp.height / rect.vh : scaleX, sx = Math.max(0, Math.min(bmp.width - 1, Math.round(rect.x * scaleX))), sy = Math.max(0, Math.min(bmp.height - 1, Math.round(rect.y * scaleY))), sw = Math.max(1, Math.min(bmp.width - sx, Math.round(rect.width * scaleX))), sh = Math.max(1, Math.min(bmp.height - sy, Math.round(rect.height * scaleY))), cv = new OffscreenCanvas(sw, sh), ctx = cv.getContext("2d");
      if (ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh), strokes?.length) {
        let avgScale = (scaleX + scaleY) / 2;
        ctx.lineCap = "round", ctx.lineJoin = "round", ctx.lineWidth = Math.max(2, 3 * avgScale);
        for (let s of strokes)
          if (ctx.strokeStyle = s.color || "#4BBCE0", ctx.fillStyle = s.color || "#4BBCE0", s.kind === "pen" && s.points.length)
            ctx.beginPath(), s.points.forEach((p, i) => ctx[i ? "lineTo" : "moveTo"](p.x * scaleX - sx, p.y * scaleY - sy)), ctx.stroke();
          else if (s.kind === "rect" && s.points.length >= 2) {
            let [a, b] = s.points;
            ctx.strokeRect(
              Math.min(a.x, b.x) * scaleX - sx,
              Math.min(a.y, b.y) * scaleY - sy,
              Math.abs(b.x - a.x) * scaleX,
              Math.abs(b.y - a.y) * scaleY
            );
          } else if (s.kind === "text" && s.text && s.points.length) {
            let tx = s.points[0].x * scaleX - sx, ty = s.points[0].y * scaleY - sy;
            ctx.font = `600 ${Math.round(14 * avgScale)}px "Segoe UI", system-ui, sans-serif`, ctx.lineWidth = Math.max(2.5, 3.5 * avgScale), ctx.strokeStyle = "rgba(15, 23, 34, 0.9)", ctx.strokeText(s.text, tx, ty), ctx.fillText(s.text, tx, ty), ctx.lineWidth = Math.max(2, 3 * avgScale);
          }
      }
      let buf = await (await cv.convertToBlob({ type: "image/png" })).arrayBuffer(), bytes = new Uint8Array(buf), bin = "";
      for (let i = 0; i < bytes.length; i += 32768) bin += String.fromCharCode(...bytes.subarray(i, i + 32768));
      return `data:image/png;base64,${btoa(bin)}`;
    } finally {
      bmp.close?.();
    }
  }
  async function probeMainWorldFramework(tabId, x, y, selector) {
    try {
      return (await chrome.scripting.executeScript({
        target: { tabId },
        world: "MAIN",
        args: [x, y, selector || ""],
        func: (px, py, sel) => {
          let el = ((cx, cy) => {
            let doc = document, lx = cx, ly = cy;
            for (let d = 0; d < 8; d++) {
              let hit = doc.elementFromPoint(lx, ly);
              if (!hit || hit.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
              if (hit.shadowRoot) {
                let inner = hit.shadowRoot.elementFromPoint(lx, ly);
                if (inner && inner !== hit) {
                  doc = hit.shadowRoot;
                  continue;
                }
              }
              if (hit.tagName === "IFRAME")
                try {
                  let idoc = hit.contentDocument;
                  if (idoc) {
                    let ir = hit.getBoundingClientRect();
                    lx -= ir.left, ly -= ir.top, doc = idoc;
                    continue;
                  }
                } catch {
                }
              return hit;
            }
            return null;
          })(px, py) || (sel ? (() => {
            try {
              return document.querySelector(sel);
            } catch {
              return null;
            }
          })() : null);
          if (!el) return { kind: "unknown", componentChain: [] };
          let chain = [], sourceFile, lineNumber, fk = Object.keys(el).find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$")), f = fk ? el[fk] : null;
          if (f) {
            for (let i = 0; i < 24 && f; i++, f = f.return) {
              let t = f.type, n = typeof t == "function" ? t.displayName || t.name : t?.displayName || t?.type?.displayName || t?.type?.name || t?.render?.displayName || t?.render?.name;
              if (n && !chain.includes(n) && chain.push(n), !sourceFile && f._debugSource && (sourceFile = f._debugSource.fileName, lineNumber = f._debugSource.lineNumber), !sourceFile && typeof f._debugStack?.stack == "string") {
                let m = /\((?:https?:\/\/[^/]+)?([^():\s]+):(\d+):\d+\)/.exec(f._debugStack.stack);
                m && (sourceFile = m[1], lineNumber = Number(m[2]));
              }
            }
            return { kind: "react", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          let v = el.__vueParentComponent || el.__vue__;
          if (v) {
            for (let i = 0; i < 16 && v; i++, v = v.parent || v.$parent) {
              let opts = v.type || v.$options, n = opts?.name || opts?.__name;
              n && !chain.includes(n) && chain.push(n), !sourceFile && opts?.__file && (sourceFile = opts.__file);
            }
            return { kind: "vue", componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
          }
          return { kind: "unknown", componentChain: [] };
        }
      }))?.[0]?.result ?? { kind: "unknown", componentChain: [] };
    } catch {
      return { kind: "unknown", componentChain: [] };
    }
  }
  async function pickOnPage(tabId, from, pick) {
    let page = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(page.url)) throw new Error("\u65E0\u6CD5\u5728\u53D7\u4FDD\u62A4\u7684\u6807\u7B7E\u9875\u4E0A\u62FE\u53D6");
    page.active || await chrome.tabs.update(tabId, { active: !0 }), await chrome.windows.update(page.windowId, { focused: !0 });
    try {
      return await pick(tabId);
    } finally {
      if (from?.id && from.active && from.url?.startsWith(chrome.runtime.getURL("panel.html"))) {
        let [current, origin] = await Promise.all([chrome.tabs.get(tabId).catch(() => null), chrome.tabs.get(from.id).catch(() => null)]);
        current?.active && origin?.url === from.url && (await chrome.windows.getLastFocused()).id === page.windowId && (await chrome.tabs.update(from.id, { active: !0 }).catch(() => {
        }), from.windowId !== page.windowId && await chrome.windows.update(from.windowId, { focused: !0 }).catch(() => {
        }));
      }
    }
  }
  async function runInspectProPick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" });
    if (!picked || picked.cancelled || !picked.rect || !picked.point) return { cancelled: !0 };
    await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
    let base = (await chrome.scripting.executeScript({ target: { tabId }, args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }], func: (p) => window.__fufucodeInspectPro?.(p) ?? null }))?.[0]?.result;
    if (!base) return { cancelled: !0 };
    let [framework, shot] = await Promise.all([probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector), captureVisibleTabPng(tabId)]), screenshotDataUrl = await cropAndAnnotate(shot, {
      x: Math.max(0, picked.rect.x - 10),
      y: Math.max(0, picked.rect.y - 10),
      width: picked.rect.width + 20,
      height: picked.rect.height + 20,
      dpr: picked.rect.dpr,
      vw: picked.rect.vw,
      vh: picked.rect.vh
    });
    return { ...base, framework, screenshotDataUrl, screenshotMimeType: "image/png" };
  }
  async function runRegionCapturePick(tabId) {
    await ensureOverlay(tabId);
    let picked = await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" });
    if (!picked || picked.cancelled || !picked.rect) return { cancelled: !0 };
    let shot = await captureVisibleTabPng(tabId);
    return { dataUrl: picked.fullViewport && !picked.strokes?.length ? shot : await cropAndAnnotate(shot, picked.rect, picked.strokes), note: picked.note, rect: picked.rect };
  }
  async function encodeFramesToGif(frames, delayMs = 700, maxWidth = 960) {
    if (!frames.length) throw new Error("\u6682\u65E0\u8FD0\u884C\u622A\u56FE\u53EF\u751F\u6210 GIF");
    await chrome.offscreen.hasDocument() || await (offscreenInit ??= chrome.offscreen.createDocument({ url: "offscreen.html", reasons: [chrome.offscreen.Reason.DOM_SCRAPING], justification: "GIF encode" }).finally(() => {
      offscreenInit = null;
    }));
    let r = await chrome.runtime.sendMessage({ target: "offscreen", t: "gif:encode", frames, delayMs, maxWidth });
    if (!r?.ok || !r.dataUrl) throw new Error(r?.error || "GIF \u7F16\u7801\u5931\u8D25");
    return r.dataUrl;
  }

  // src/background/cdp-actions.ts
  var VK_MAP = {
    backspace: { code: "Backspace", vk: 8 },
    tab: { code: "Tab", vk: 9 },
    enter: { code: "Enter", vk: 13, text: "\r" },
    return: { code: "Enter", vk: 13, text: "\r" },
    escape: { code: "Escape", vk: 27 },
    esc: { code: "Escape", vk: 27 },
    space: { code: "Space", vk: 32, text: " " },
    " ": { code: "Space", vk: 32, text: " " },
    pageup: { code: "PageUp", vk: 33 },
    pagedown: { code: "PageDown", vk: 34 },
    end: { code: "End", vk: 35 },
    home: { code: "Home", vk: 36 },
    arrowleft: { code: "ArrowLeft", vk: 37 },
    left: { code: "ArrowLeft", vk: 37 },
    arrowup: { code: "ArrowUp", vk: 38 },
    up: { code: "ArrowUp", vk: 38 },
    arrowright: { code: "ArrowRight", vk: 39 },
    right: { code: "ArrowRight", vk: 39 },
    arrowdown: { code: "ArrowDown", vk: 40 },
    down: { code: "ArrowDown", vk: 40 },
    insert: { code: "Insert", vk: 45 },
    delete: { code: "Delete", vk: 46 }
  };
  for (let i = 1; i <= 12; i++) VK_MAP[`f${i}`] = { code: `F${i}`, vk: 111 + i };
  function modifierMask(a) {
    return (a.alt ? 1 : 0) | (a.ctrl ? 2 : 0) | (a.meta ? 4 : 0) | (a.shift ? 8 : 0);
  }
  function resolveKeyDef(rawKey) {
    let mapped = VK_MAP[rawKey.trim().toLowerCase()];
    if (mapped)
      return {
        key: mapped.code === "Space" ? " " : mapped.code,
        code: mapped.code,
        windowsVirtualKeyCode: mapped.vk,
        text: mapped.text ?? ""
      };
    if (rawKey.length === 1) {
      let ch = rawKey, upper = ch.toUpperCase(), isAlpha = upper >= "A" && upper <= "Z", isDigit = ch >= "0" && ch <= "9";
      return {
        key: ch,
        code: isAlpha ? `Key${upper}` : isDigit ? `Digit${ch}` : "",
        windowsVirtualKeyCode: ch.charCodeAt(0) <= 127 ? upper.charCodeAt(0) : 0,
        text: ch
      };
    }
    return { key: rawKey, code: rawKey, windowsVirtualKeyCode: 0, text: "" };
  }
  async function dispatchCdpKey(tabId, rawKey, modifiers = 0) {
    let def = resolveKeyDef(rawKey), text = (modifiers & 7) === 0 ? def.text : "";
    await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
      type: text ? "keyDown" : "rawKeyDown",
      key: def.key,
      code: def.code || void 0,
      windowsVirtualKeyCode: def.windowsVirtualKeyCode,
      modifiers,
      ...text ? { text, unmodifiedText: text } : {}
    }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchKeyEvent", {
      type: "keyUp",
      key: def.key,
      code: def.code || void 0,
      windowsVirtualKeyCode: def.windowsVirtualKeyCode,
      modifiers
    }, { focusEmulation: !0 });
  }
  function throwIfDialogOpen(tabId, action) {
    let dlg = getPendingDialog(tabId);
    if (dlg?.open)
      throw new Error(`${action}: \u9875\u9762\u5B58\u5728\u672A\u5904\u7406\u7684 ${dlg.type} \u5F39\u7A97 ("${dlg.message.slice(0, 100)}")\uFF0C\u8BF7\u5148\u8C03\u7528 dialog \u52A8\u4F5C\u5904\u7406\u3002`);
  }
  async function resolveTargetInDom(tabId, args, opts) {
    await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
    let probeArgs = { ...args, ...opts?.focus ? { focus: !0 } : {}, ...opts?.selectAll ? { selectAll: !0 } : {}, ...opts?.collapseEnd ? { collapseEnd: !0 } : {} }, res = (await executeScriptSafe(tabId, {
      args: [probeArgs],
      func: (a) => window.__fufucodeDomAgent?.prepareTarget(a) ?? { found: !1 }
    }))?.[0]?.result;
    if (res?.found && typeof res.x == "number" && typeof res.y == "number") return res;
    let selector = typeof args.selector == "string" ? args.selector.trim() : "";
    if (selector && !/^(aria-ref=|text\/|aria\/|xpath\/|e\d+$)/i.test(selector)) {
      let children = listChildCdpSessions(tabId);
      for (let child of children) {
        let val = (await sendCdpCommand(
          tabId,
          "Runtime.evaluate",
          {
            expression: `((s,f)=>{const el=document.querySelector(s);if(!el)return {found:false};el.scrollIntoView({block:'center',inline:'center',behavior:'instant'});if(f)el.focus?.();const r=el.getBoundingClientRect();return {found:r.width>0&&r.height>0,x:r.left+r.width/2,y:r.top+r.height/2,width:r.width,height:r.height,text:(el.innerText||el.textContent||'').trim().slice(0,80)};})(${JSON.stringify(selector)},${opts?.focus ? "true" : "false"})`,
            returnByValue: !0
          },
          { sessionId: child.sessionId }
        ).catch(() => null))?.result?.value;
        if (val?.found && typeof val.x == "number" && typeof val.y == "number") {
          let owner = await sendCdpCommand(tabId, "DOM.getFrameOwner", { frameId: child.targetId }).catch(() => null);
          if (owner?.backendNodeId) {
            let q = (await sendCdpCommand(tabId, "DOM.getBoxModel", { backendNodeId: owner.backendNodeId }).catch(() => null))?.model?.content;
            if (q && q.length >= 2) return { ...val, x: val.x + q[0], y: val.y + q[1] };
          }
          return val;
        }
      }
    }
    return null;
  }
  async function resolvePointerCoordinates(tabId, args, suffix) {
    let scoped = suffix ? {
      selector: args[`${suffix}Selector`],
      ref: args[`${suffix}Ref`],
      x: args[`${suffix}X`],
      y: args[`${suffix}Y`]
    } : args;
    if (scoped.selector === void 0 && scoped.ref === void 0 && typeof scoped.x == "number" && typeof scoped.y == "number")
      return { x: scoped.x, y: scoped.y };
    let hit = await resolveTargetInDom(tabId, scoped);
    if (!hit || typeof hit.x != "number" || typeof hit.y != "number")
      throw new Error(`\u672A\u627E\u5230\u76EE\u6807\u9875\u9762\u5143\u7D20${suffix ? ` (${suffix})` : ""}\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u6216 aria_snapshot\u3002`);
    return { x: hit.x, y: hit.y, text: hit.text };
  }
  async function waitForTabNavigation(tabId, waitUntil = "load", timeoutMs = 15e3) {
    let deadline = Date.now() + Math.min(3e4, Math.max(500, timeoutMs)), target = waitUntil.toLowerCase(), quietSince = 0;
    for (; Date.now() < deadline; ) {
      throwIfDialogOpen(tabId, "wait");
      let t = await chrome.tabs.get(tabId).catch(() => null);
      if (!t) throw new Error(`\u6807\u7B7E\u9875 ${tabId} \u5DF2\u5173\u95ED`);
      if (target === "domcontentloaded") {
        let rs = await executeScriptSafe(tabId, { func: () => document.readyState }, 2e3).then((r) => r?.[0]?.result).catch(() => "");
        if (rs === "interactive" || rs === "complete") return;
      } else if (t.status === "complete") {
        if (!target.startsWith("networkidle")) return;
        if ((isDebuggerAttached(tabId) ? getInflightNetworkCount(tabId) : 0) <= (target === "networkidle2" ? 2 : 0)) {
          if (quietSince || (quietSince = Date.now()), Date.now() - quietSince >= 450) return;
        } else
          quietSince = 0;
      } else
        quietSince = 0;
      await new Promise((r) => setTimeout(r, 80));
    }
  }
  async function resolveFileInputObjectId(tabId, args) {
    let selector = typeof args.selector == "string" ? args.selector : "", expr = selector ? `document.querySelector(${JSON.stringify(selector)})` : `(function(){const list=document.querySelectorAll('input[type="file"]');return list.length===1?list[0]:null;})()`, evalRes = await sendCdpCommand(
      tabId,
      "Runtime.evaluate",
      { expression: expr, returnByValue: !1 }
    ), objectId = evalRes?.result?.objectId;
    if (!objectId || evalRes.result?.subtype === "null")
      throw new Error(selector ? `\u672A\u627E\u5230\u5339\u914D\u6587\u4EF6\u8F93\u5165\u6846\uFF1A${selector}` : "\u672A\u627E\u5230\u552F\u4E00\u7684 input[type=file] \u5143\u7D20\uFF0C\u8BF7\u63D0\u4F9B selector\u3002");
    return objectId;
  }
  async function runCdpEnhancedAction(tab, action, args, sessionKey) {
    let tabId = tab.id, act = action.toLowerCase();
    if (act === "cdp_targets")
      return {
        ok: !0,
        tabId,
        attached: isDebuggerAttached(tabId),
        attachedTabIds: listAttachedDebuggerTabs(),
        childSessions: listChildCdpSessions(tabId)
      };
    if (act === "cdp_detach")
      return await detachDebuggerHolder(tabId, "automation"), { ok: !0, detachedTabId: tabId, stillAttached: isDebuggerAttached(tabId) };
    if (act === "cdp") {
      let method = typeof args.method == "string" ? args.method.trim() : "";
      if (!method) return { ok: !1, error: "cdp \u52A8\u4F5C\u7F3A\u5C11 method \u53C2\u6570" };
      let params = args.params && typeof args.params == "object" && !Array.isArray(args.params) ? args.params : {}, sessionId = typeof args.sessionId == "string" && args.sessionId ? args.sessionId : void 0, result = await sendCdpCommand(tabId, method, params, {
        sessionId,
        clearForeignFrames: args.clearForeignFrames === !0
      });
      return { ok: !0, method, sessionId, result };
    }
    if (act === "state" || act === "snapshot") {
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let raw = (await executeScriptSafe(tabId, {
        func: () => window.__fufucodeDomAgent?.getState() ?? null
      }))?.[0]?.result;
      if (!raw) return { ok: !1, error: "\u8BFB\u53D6\u9875\u9762\u72B6\u6001\u5931\u8D25" };
      let zoom = await chrome.tabs.getZoom(tabId).catch(() => 1), vp = raw.viewport && typeof raw.viewport == "object" ? raw.viewport : {}, pendingDialog = getPendingDialog(tabId), diag = getTabDiagnostics(tabId), aria;
      return args.aria === !0 && (aria = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
      }))?.[0]?.result), {
        ok: !0,
        state: {
          ...raw,
          tabId,
          viewport: { ...vp, zoom },
          cdpAttached: diag.attached,
          pendingDialog,
          consoleErrorCount: diag.consoleErrors.length,
          networkFailureCount: diag.networkFailures.length,
          childFrames: listChildCdpSessions(tabId).length,
          ...aria ? { ariaSnapshot: aria } : {}
        }
      };
    }
    if (act === "aria_snapshot") {
      throwIfDialogOpen(tabId, act), await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let aria = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.ariaSnapshot(a) ?? null
      }))?.[0]?.result;
      return aria ? { ok: !0, tabId, pendingDialog: getPendingDialog(tabId), ...aria } : { ok: !1, error: "aria_snapshot \u751F\u6210\u5931\u8D25" };
    }
    if (act === "back" || act === "forward" || act === "reload") {
      act === "back" ? await chrome.tabs.goBack(tabId) : act === "forward" ? await chrome.tabs.goForward(tabId) : await chrome.tabs.reload(tabId, { bypassCache: args.bypassCache === !0 }), await waitForTabNavigation(tabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 15e3).catch(() => {
      });
      let updated = await chrome.tabs.get(tabId).catch(() => tab);
      return { ok: !0, action: act, tabId, url: redactUrl(updated.url || ""), title: updated.title || "" };
    }
    if (act === "dialog") {
      let dlg = getPendingDialog(tabId);
      if (args.status === !0) return { ok: !0, dialog: dlg ?? { open: !1 } };
      let accept = args.accept !== void 0 ? args.accept !== !1 : String(args.decision || "accept").toLowerCase() !== "dismiss", promptText = typeof args.promptText == "string" ? args.promptText : typeof args.text == "string" ? args.text : void 0;
      try {
        await sendCdpCommand(tabId, "Page.handleJavaScriptDialog", {
          accept,
          ...promptText !== void 0 ? { promptText } : {}
        });
      } catch (e) {
        let msg = e instanceof Error ? e.message : String(e);
        if (/No dialog is showing/i.test(msg)) return { ok: !1, error: "\u5F53\u524D\u6807\u7B7E\u9875\u6CA1\u6709\u6253\u5F00\u7684 JS \u5F39\u7A97\uFF08\u6CE8\u610F\uFF1A\u82E5\u5F39\u7A97\u5728 CDP \u9644\u52A0\u524D\u5DF2\u5F39\u51FA\uFF0C\u9700\u624B\u52A8\u5173\u95ED\u540E\u64CD\u4F5C\uFF09\u3002" };
        throw e;
      }
      return { ok: !0, accepted: accept, previousDialog: dlg };
    }
    if (act === "upload" || act === "file_upload") {
      throwIfDialogOpen(tabId, act);
      let files = Array.isArray(args.files) ? args.files.map(String).filter(Boolean) : [], payloads = Array.isArray(args.filePayloads) ? args.filePayloads : [];
      if (!files.length && !payloads.length) return { ok: !1, error: "upload \u9700\u8981 files\uFF08\u672C\u5730\u8DEF\u5F84\u6570\u7EC4\uFF09\u6216 filePayloads \u53C2\u6570\u3002" };
      let objectId = await resolveFileInputObjectId(tabId, args);
      return files.length ? (await sendCdpCommand(tabId, "DOM.setFileInputFiles", { objectId, files }), { ok: !0, tabId, uploadedCount: files.length, files }) : (await sendCdpCommand(tabId, "Runtime.callFunctionOn", {
        objectId,
        arguments: [{ value: payloads }],
        functionDeclaration: "function(items){const dt=new DataTransfer();for(const it of items){const bin=atob(it.dataBase64||'');const u8=new Uint8Array(bin.length);for(let i=0;i<bin.length;i++)u8[i]=bin.charCodeAt(i);dt.items.add(new File([u8],it.name||'upload.bin',{type:it.mimeType||'application/octet-stream'}));}this.files=dt.files;this.dispatchEvent(new Event('input',{bubbles:true}));this.dispatchEvent(new Event('change',{bubbles:true}));return this.files.length;}"
      }), { ok: !0, tabId, uploadedCount: payloads.length });
    }
    if (act === "screenshot") {
      let format = String(args.format || "png").toLowerCase() === "jpeg" ? "jpeg" : "png", quality = typeof args.quality == "number" ? Math.min(100, Math.max(10, args.quality)) : 85;
      await ensureTabReadyForScript(tabId).catch(() => {
      }), await overlayIfPresent(tabId, { t: "overlay:conceal" });
      try {
        let dataUrl;
        if (args.fullPage === !0 || !!(args.selector || args.ref || args.clip) || typeof args.tabId == "number" || !tab.active) {
          let clip = args.clip;
          if (!clip && (args.selector || args.ref)) {
            let hit = await resolveTargetInDom(tabId, args);
            if (!hit || typeof hit.x != "number" || typeof hit.y != "number")
              return { ok: !1, error: "\u672A\u627E\u5230\u8981\u622A\u56FE\u7684\u76EE\u6807\u5143\u7D20\u3002" };
            let scroll = await sendCdpCommand(
              tabId,
              "Runtime.evaluate",
              { expression: "({sx:window.scrollX,sy:window.scrollY})", returnByValue: !0 }
            ), sx = scroll?.result?.value?.sx ?? 0, sy = scroll?.result?.value?.sy ?? 0, w = Math.max(1, hit.width || 100), h = Math.max(1, hit.height || 40);
            clip = { x: Math.max(0, hit.x - w / 2 + sx), y: Math.max(0, hit.y - h / 2 + sy), width: w, height: h, scale: 1 };
          }
          try {
            let shot = await sendCdpCommand(tabId, "Page.captureScreenshot", {
              format,
              ...format === "jpeg" ? { quality } : {},
              fromSurface: !0,
              captureBeyondViewport: args.fullPage === !0 || !!clip,
              ...clip ? { clip: { ...clip, scale: clip.scale || 1 } } : {}
            });
            dataUrl = `data:image/${format};base64,${shot.data}`;
          } catch (cdpErr) {
            if (args.fullPage === !0 || args.selector || args.ref || args.clip || !tab.active) throw cdpErr;
            dataUrl = await captureVisibleTabPng(tabId);
          }
        } else
          dataUrl = await captureVisibleTabPng(tabId);
        return await recordRunScreenshot(sessionKey, dataUrl), { ok: !0, tabId, url: redactUrl(tab.url || ""), title: tab.title || "", image: dataUrl };
      } finally {
        await overlayIfPresent(tabId, { t: "overlay:reveal" });
      }
    }
    if (act === "pdf") {
      let res2 = await sendCdpCommand(tabId, "Page.printToPDF", {
        landscape: args.landscape === !0,
        printBackground: args.printBackground !== !1,
        preferCSSPageSize: args.preferCSSPageSize === !0,
        ...typeof args.scale == "number" ? { scale: Math.min(2, Math.max(0.1, args.scale)) } : {}
      });
      return { ok: !0, url: redactUrl(tab.url || ""), mimeType: "application/pdf", base64: res2.data };
    }
    if (act === "console")
      return args.clear === !0 ? (clearTabConsoleEntries(tabId), { ok: !0, cleared: !0 }) : (await sendCdpCommand(tabId, "Runtime.enable").catch(() => {
      }), {
        ok: !0,
        tabId,
        attached: isDebuggerAttached(tabId),
        entries: getTabConsoleEntries(tabId, typeof args.level == "string" ? args.level : void 0, typeof args.limit == "number" ? args.limit : 100)
      });
    if (act === "network")
      return args.clear === !0 ? (clearTabNetworkEntries(tabId), { ok: !0, cleared: !0 }) : (await sendCdpCommand(tabId, "Network.enable").catch(() => {
      }), {
        ok: !0,
        tabId,
        attached: isDebuggerAttached(tabId),
        entries: getTabNetworkEntries(tabId, {
          errorsOnly: args.errorsOnly === !0,
          filter: typeof args.filter == "string" ? args.filter : void 0,
          limit: typeof args.limit == "number" ? args.limit : 100
        })
      });
    if (act === "cookies") {
      let op = String(args.op || "get").toLowerCase();
      if (op === "get") {
        let urls = Array.isArray(args.urls) ? args.urls.map(String) : tab.url ? [tab.url] : void 0;
        return { ok: !0, cookies: (await sendCdpCommand(tabId, "Network.getCookies", urls ? { urls } : {})).cookies };
      }
      if (op === "set") {
        let cookies = Array.isArray(args.cookies) ? args.cookies : args.name ? [args] : [];
        return cookies.length ? (await sendCdpCommand(tabId, "Network.setCookies", { cookies }), { ok: !0, setCount: cookies.length }) : { ok: !1, error: "cookies set \u9700\u8981 cookies \u6570\u7EC4\u6216 name/value\u3002" };
      }
      if (op === "delete") {
        let name = String(args.name || "");
        return name ? (await sendCdpCommand(tabId, "Network.deleteCookies", {
          name,
          ...typeof args.url == "string" ? { url: args.url } : tab.url ? { url: tab.url } : {},
          ...typeof args.domain == "string" ? { domain: args.domain } : {}
        }), { ok: !0, deleted: name }) : { ok: !1, error: "cookies delete \u9700\u8981 name\u3002" };
      }
      return op === "clear" ? (await sendCdpCommand(tabId, "Network.clearBrowserCookies", {}), { ok: !0, cleared: !0 }) : { ok: !1, error: `\u672A\u77E5 cookies \u64CD\u4F5C\uFF1A${op}` };
    }
    if (act === "storage") {
      let kind = String(args.kind || "local").toLowerCase() === "session" ? "sessionStorage" : "localStorage", op = String(args.op || "get").toLowerCase(), key = typeof args.key == "string" ? args.key : null, val = args.value !== void 0 ? String(args.value) : null, expr = `((knd,op,k,v)=>{const st=window[knd];if(op==='get'){if(k!==null)return {[k]:st.getItem(k)};const o={};for(let i=0;i<st.length;i++){const x=st.key(i);if(x!==null)o[x]=st.getItem(x);}return o;}if(op==='set'&&k!==null){st.setItem(k,v??'');return {ok:true};}if(op==='remove'&&k!==null){st.removeItem(k);return {ok:true};}if(op==='clear'){st.clear();return {ok:true};}return {error:'invalid op'};})(${JSON.stringify(kind)},${JSON.stringify(op)},${JSON.stringify(key)},${JSON.stringify(val)})`, r = await sendCdpCommand(tabId, "Runtime.evaluate", { expression: expr, returnByValue: !0 });
      return { ok: !0, kind, op, data: r?.result?.value ?? null };
    }
    if (act === "emulate") {
      if (args.viewport && typeof args.viewport == "object") {
        let v = args.viewport;
        await sendCdpCommand(tabId, "Emulation.setDeviceMetricsOverride", {
          width: v.width || 1280,
          height: v.height || 800,
          deviceScaleFactor: v.deviceScaleFactor ?? v.scale ?? 1,
          mobile: v.mobile === !0
        });
      } else args.viewport === null && await sendCdpCommand(tabId, "Emulation.clearDeviceMetricsOverride", {});
      if (typeof args.userAgent == "string" && await sendCdpCommand(tabId, "Emulation.setUserAgentOverride", {
        userAgent: args.userAgent,
        ...typeof args.locale == "string" ? { acceptLanguage: args.locale } : {}
      }), typeof args.timezone == "string" && await sendCdpCommand(tabId, "Emulation.setTimezoneOverride", { timezoneId: args.timezone }), typeof args.locale == "string" && await sendCdpCommand(tabId, "Emulation.setLocaleOverride", { locale: args.locale }), args.geolocation && typeof args.geolocation == "object") {
        let g = args.geolocation;
        await sendCdpCommand(tabId, "Emulation.setGeolocationOverride", { latitude: g.latitude, longitude: g.longitude, accuracy: g.accuracy ?? 50 });
      } else args.geolocation === null && await sendCdpCommand(tabId, "Emulation.clearGeolocationOverride", {});
      if (typeof args.colorScheme == "string" && await sendCdpCommand(tabId, "Emulation.setEmulatedMedia", {
        features: [{ name: "prefers-color-scheme", value: args.colorScheme }]
      }), typeof args.offline == "boolean" || args.network !== void 0) {
        let preset = args.network === "slow3g" ? { downloadThroughput: 5e4, uploadThroughput: 2e4, latency: 400 } : args.network === "fast3g" ? { downloadThroughput: 18e4, uploadThroughput: 8e4, latency: 150 } : { downloadThroughput: -1, uploadThroughput: -1, latency: 0 };
        await sendCdpCommand(tabId, "Network.emulateNetworkConditions", {
          offline: args.offline === !0,
          ...preset
        });
      }
      return { ok: !0, emulated: !0 };
    }
    if (act === "download") {
      let url = String(args.url || "");
      if (!url) return { ok: !1, error: "download \u9700\u8981 url\u3002" };
      let dl = await startTabDownload(tabId, url, { filename: typeof args.filename == "string" ? args.filename : void 0 });
      return args.wait === !0 ? { ok: !0, download: await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15e3, filename: typeof args.filename == "string" ? args.filename : void 0 }) } : { ok: !0, download: dl };
    }
    if (act === "downloads") {
      let op = String(args.op || "list").toLowerCase();
      if (op === "list") return { ok: !0, downloads: await listTrackedDownloads(args.allTabs === !0 ? void 0 : tabId) };
      if (op === "start")
        return { ok: !0, download: await startTabDownload(tabId, String(args.url || ""), { filename: typeof args.filename == "string" ? args.filename : void 0 }) };
      if (op === "wait")
        return { ok: !0, download: await waitForTrackedDownload(tabId, { timeoutMs: Number(args.timeoutMs) || 15e3, filename: typeof args.filename == "string" ? args.filename : void 0 }) };
      if (op === "rename" && typeof args.filename == "string")
        return armNextDownloadFilename(args.filename, typeof args.url == "string" ? args.url : "*"), { ok: !0, armedFilename: args.filename };
      if (op === "allow_automatic") {
        let origin = typeof args.origin == "string" && args.origin ? args.origin : tab.url || "";
        return await allowAutomaticDownloadsForOrigin(origin, args.allow !== !1);
      }
      return { ok: !1, error: `\u672A\u77E5 downloads \u64CD\u4F5C\uFF1A${op}` };
    }
    if (act === "wait") {
      if (throwIfDialogOpen(tabId, act), typeof args.loadState == "string" && args.loadState)
        return await waitForTabNavigation(tabId, args.loadState, Number(args.timeoutMs) || 15e3), { ok: !0, loadState: args.loadState };
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let waitBudget = Math.min(35e3, Math.max(8e3, (Number(args.timeoutMs ?? args.ms) || 5e3) + 4e3));
      return (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.waitCondition(a)
      }, waitBudget))?.[0]?.result ?? { ok: !1, error: "wait \u6267\u884C\u5931\u8D25" };
    }
    throwIfDialogOpen(tabId, act);
    let mods = modifierMask(args);
    if (act === "click" || act === "dblclick" || act === "rightclick" || act === "hover") {
      tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
      let pt = await resolvePointerCoordinates(tabId, args);
      if (await overlayCall(tabId, { t: "overlay:pointerMove", x: pt.x, y: pt.y, label: act }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: pt.x, y: pt.y, modifiers: mods }, { focusEmulation: !0 }), act === "hover") return { ok: !0, point: { x: pt.x, y: pt.y } };
      let button = act === "rightclick" ? "right" : typeof args.button == "string" ? args.button : "left", clicks = act === "dblclick" ? 2 : typeof args.clickCount == "number" ? Math.max(1, Math.min(3, args.clickCount)) : 1;
      for (let c = 1; c <= clicks; c++)
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: pt.x, y: pt.y, button, clickCount: c, modifiers: mods }, { focusEmulation: !0 });
      return await overlayCall(tabId, { t: "overlay:pointerClick", x: pt.x, y: pt.y, label: act }), { ok: !0, point: { x: pt.x, y: pt.y }, text: pt.text, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} };
    }
    if (act === "drag") {
      tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
      let from = await resolvePointerCoordinates(tabId, args, "from"), to = await resolvePointerCoordinates(tabId, args, "to");
      await overlayCall(tabId, { t: "overlay:pointerMove", x: from.x, y: from.y, label: "drag" }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: from.x, y: from.y, modifiers: mods }, { focusEmulation: !0 }), await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mousePressed", x: from.x, y: from.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: !0 });
      for (let i = 1; i <= 6; i++) {
        let ix = from.x + (to.x - from.x) * i / 6, iy = from.y + (to.y - from.y) * i / 6;
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseMoved", x: ix, y: iy, button: "left", modifiers: mods }, { focusEmulation: !0 });
      }
      return await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseReleased", x: to.x, y: to.y, button: "left", clickCount: 1, modifiers: mods }, { focusEmulation: !0 }), await overlayCall(tabId, { t: "overlay:pointerClick", x: to.x, y: to.y, label: "drag" }), { ok: !0, from: { x: from.x, y: from.y }, to: { x: to.x, y: to.y } };
    }
    if (act === "scroll" || act === "wheel") {
      let dx = Number(args.deltaX ?? args.dx ?? args.x ?? 0), dy = Number(args.deltaY ?? args.dy ?? args.y ?? (args.direction === "up" ? -480 : 480));
      if (args.selector || args.ref || typeof args.atX == "number" && typeof args.atY == "number") {
        let pt = typeof args.atX == "number" && typeof args.atY == "number" ? { x: args.atX, y: args.atY } : await resolvePointerCoordinates(tabId, args);
        await sendCdpCommand(tabId, "Input.dispatchMouseEvent", { type: "mouseWheel", x: pt.x, y: pt.y, deltaX: dx, deltaY: dy });
        let pos = await sendCdpCommand(
          tabId,
          "Runtime.evaluate",
          { expression: "({scrollX:window.scrollX,scrollY:window.scrollY})", returnByValue: !0 }
        );
        return { ok: !0, deltaX: dx, deltaY: dy, ...pos?.result?.value ?? {} };
      }
      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      let res2 = (await executeScriptSafe(tabId, {
        args: [args],
        func: (a) => window.__fufucodeDomAgent?.performAction("scroll", a)
      }))?.[0]?.result;
      return { ok: res2?.ok !== !1, ...res2 ?? {} };
    }
    if (act === "type" || act === "fill" || act === "input" || act === "clear") {
      tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
      let shouldClear = act === "clear" || args.clear === !0 || act === "fill" && args.clear !== !1, text = act === "clear" ? "" : String(args.text ?? args.value ?? ""), target = await resolveTargetInDom(tabId, args, { focus: !0, selectAll: shouldClear, collapseEnd: !shouldClear });
      return !target || typeof target.x != "number" || typeof target.y != "number" ? { ok: !1, error: "\u672A\u627E\u5230\u76EE\u6807\u8F93\u5165\u5143\u7D20\uFF0C\u8BF7\u5237\u65B0\u72B6\u6001\u3002" } : target.disabled || target.readOnly ? { ok: !1, error: "\u76EE\u6807\u8F93\u5165\u5143\u7D20\u5904\u4E8E disabled \u6216 readonly \u72B6\u6001\u3002" } : (await overlayCall(tabId, { t: "overlay:pointerMove", x: target.x, y: target.y, label: act }), shouldClear && (target.valueLength ?? 0) > 0 && await dispatchCdpKey(tabId, "Backspace"), text.length > 0 && await sendCdpCommand(tabId, "Input.insertText", { text }, { focusEmulation: !0 }), args.submit === !0 && await dispatchCdpKey(tabId, "Enter"), { ok: !0, point: { x: target.x, y: target.y }, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} });
    }
    if (act === "key" || act === "press_key") {
      tab.active || await acquireDebuggerHolder(tabId, "automation", { focusEmulation: !0 });
      let key = String(args.key ?? "Enter");
      return (args.selector !== void 0 || args.ref !== void 0) && !await resolveTargetInDom(tabId, args, { focus: !0 }) ? { ok: !1, error: "\u672A\u627E\u5230\u6309\u952E\u76EE\u6807\u5143\u7D20\u3002" } : (await dispatchCdpKey(tabId, key, mods), { ok: !0, key, ...getPendingDialog(tabId) ? { pendingDialog: getPendingDialog(tabId) } : {} });
    }
    await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
    let res = (await executeScriptSafe(tabId, {
      args: [action, args],
      func: (a, b) => window.__fufucodeDomAgent?.performAction(a, b)
    }))?.[0]?.result;
    return res?.point && await overlayCall(tabId, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: act }), { ok: res?.ok !== !1, ...res ?? {} };
  }

  // src/shared/schedules.ts
  var parseHm = (s) => {
    let m = /^(\d{1,2}):(\d{2})$/.exec(s.trim());
    return m ? [Math.min(23, +m[1]), Math.min(59, +m[2])] : [9, 0];
  }, maxDay = (y, m0) => new Date(y, m0 + 1, 0).getDate();
  function computeNextRunMs(s, nowMs = Date.now()) {
    if (!s.enabled) return null;
    if (s.mode === "once" && s.runAtMs && s.runAtMs > nowMs) return s.runAtMs;
    let [h, m] = parseHm(s.time), base = new Date(nowMs);
    if (base.setHours(h, m, 0, 0), s.mode === "once" || s.mode === "daily")
      return base.getTime() <= nowMs && base.setDate(base.getDate() + 1), base.getTime();
    if (s.mode === "weekly") {
      let diff = ((s.dayOfWeek ?? base.getDay()) - base.getDay() + 7) % 7;
      return diff === 0 && base.getTime() <= nowMs && (diff = 7), base.setDate(base.getDate() + diff), base.getTime();
    }
    if (s.mode === "monthly") {
      let dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1)), cur = new Date(nowMs);
      for (let k = 0; k < 24; k++) {
        let y = cur.getFullYear() + Math.floor((cur.getMonth() + k) / 12), mo = (cur.getMonth() + k) % 12, c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    if (s.mode === "yearly") {
      let mo = Math.min(11, Math.max(0, (s.month ?? 1) - 1)), dom = Math.min(31, Math.max(1, s.dayOfMonth ?? 1));
      for (let y = new Date(nowMs).getFullYear(), end = y + 5; y < end; y++) {
        let c = new Date(y, mo, Math.min(dom, maxDay(y, mo)), h, m, 0, 0);
        if (c.getTime() > nowMs) return c.getTime();
      }
    }
    return null;
  }

  // src/background/teach.ts
  var ALARM_PREFIX = "fufucode:sched:", TEACH_STATE_KEY = "fufucode.teachState.v1", recording = !1, recTabId = null, steps = [], onTeachUpdate = null, teachHydrate = null;
  function ensureTeachHydrated() {
    return teachHydrate || (teachHydrate = (async () => {
      try {
        let s = (await chrome.storage.session.get(TEACH_STATE_KEY))[TEACH_STATE_KEY];
        s && (recording = !!s.recording, recTabId = typeof s.recordingTabId == "number" ? s.recordingTabId : null, steps = Array.isArray(s.steps) ? s.steps : []);
      } catch {
      }
    })(), teachHydrate);
  }
  function persistTeachState() {
    chrome.storage.session.set({
      [TEACH_STATE_KEY]: { recording, recordingTabId: recTabId, steps }
    }).catch(() => {
    });
  }
  var setTeachListener = (cb) => {
    onTeachUpdate = cb;
  }, getTeachState = () => ({ recording, recordingTabId: recTabId, steps: [...steps] });
  async function startTeachRecording(tabId) {
    await ensureTeachHydrated(), steps = [], recTabId = tabId, recording = !0, persistTeachState(), await ensureScriptInjected(tabId, ["content/recorder.js"]), await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }), onTeachUpdate?.();
  }
  async function stopTeachRecording() {
    return await ensureTeachHydrated(), recording = !1, recTabId !== null && await chrome.tabs.sendMessage(recTabId, { t: "recorder:stop" }).catch(() => {
    }), recTabId = null, persistTeachState(), onTeachUpdate?.(), [...steps];
  }
  var clearTeachRecording = async () => {
    await ensureTeachHydrated(), steps = [], persistTeachState(), onTeachUpdate?.();
  }, appendRecordedStep = async (s) => {
    await ensureTeachHydrated(), recording && (steps.push(s), steps.length > 200 && steps.shift(), persistTeachState(), onTeachUpdate?.());
  };
  chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
    (async () => {
      if (await ensureTeachHydrated(), !recording || recTabId !== tabId || changeInfo.status !== "complete" || !tab.url || isRestrictedTabUrl(tab.url)) return;
      let clean = redactUrl(tab.url), prev = steps[steps.length - 1];
      (!prev || prev.kind !== "navigate" || prev.url !== clean) && (steps.push({ kind: "navigate", timestamp: Date.now(), url: clean }), steps.length > 200 && steps.shift(), persistTeachState(), onTeachUpdate?.()), await ensureScriptInjected(tabId, ["content/recorder.js"]).catch(() => {
      }), await chrome.tabs.sendMessage(tabId, { t: "recorder:start" }).catch(() => {
      });
    })();
  });
  chrome.tabs.onRemoved.addListener((tabId) => {
    (async () => (await ensureTeachHydrated(), recording && recTabId === tabId && (recording = !1, recTabId = null, persistTeachState(), onTeachUpdate?.())))();
  });
  var synthesizeShortcutPrompt = (arr, narration) => [
    ...narration.trim() ? ["\u4EFB\u52A1\u8BF4\u660E\uFF1A", narration.trim(), ""] : [],
    "\u8BF7\u6309\u5F55\u5236\u6B65\u9AA4\u5728\u6D4F\u89C8\u5668\u4E2D\u590D\u73B0\u5E76\u9A8C\u8BC1\uFF1A",
    ...arr.map((s, i) => `${i + 1}. ${s.kind} ${s.name ? `"${s.name}" ` : ""}${s.selector ? `(\`${s.selector}\`)` : s.url}${s.value ? ` = \`${s.value}\`` : ""}`)
  ].join(`
`), listShortcuts = async () => (await chrome.storage.local.get(STORAGE_KEYS.shortcuts))[STORAGE_KEYS.shortcuts] ?? [];
  async function saveShortcut(wf) {
    let next = [wf, ...(await listShortcuts()).filter((w) => w.id !== wf.id)];
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function deleteShortcut(id) {
    let next = (await listShortcuts()).filter((w) => w.id !== id);
    return await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: next }), await syncAllShortcutAlarms(), next;
  }
  async function syncAllShortcutAlarms() {
    let list = await listShortcuts(), keep = /* @__PURE__ */ new Set();
    for (let sc of list) {
      if (!sc.schedule?.enabled) continue;
      let next = computeNextRunMs(sc.schedule);
      if (!next) continue;
      let name = `${ALARM_PREFIX}${sc.id}`;
      keep.add(name), sc.schedule.nextRunMs = next, await chrome.alarms.create(name, { when: next });
    }
    await chrome.storage.local.set({ [STORAGE_KEYS.shortcuts]: list });
    for (let al of await chrome.alarms.getAll())
      al.name.startsWith(ALARM_PREFIX) && !keep.has(al.name) && await chrome.alarms.clear(al.name);
  }
  function initScheduleListener(onRun) {
    chrome.alarms.onAlarm.addListener(async (alarm) => {
      if (!alarm.name.startsWith(ALARM_PREFIX)) return;
      let sc = (await listShortcuts()).find((w) => `${ALARM_PREFIX}${w.id}` === alarm.name);
      if (!sc?.schedule?.enabled) return;
      let ok = !1;
      try {
        await notifyUser("FuFuCode \u5B9A\u65F6\u4EFB\u52A1\u89E6\u53D1", `/${sc.slash} \xB7 ${sc.title}`, 1), await onRun(sc), sc.schedule.lastRunMs = Date.now(), sc.schedule.lastError = void 0, ok = !0;
      } catch (e) {
        sc.schedule.lastError = e instanceof Error ? e.message : String(e), await notifyUser("\u5B9A\u65F6\u4EFB\u52A1\u5931\u8D25", sc.schedule.lastError, 2);
      }
      ok && sc.schedule.mode === "once" && (sc.schedule.enabled = !1), await saveShortcut(sc);
    });
  }

  // src/background/main.ts
  var draftInbox = new PendingDrafts(chrome.storage.session), KEEPALIVE_ALARM = "fufucode-relay-keepalive", RELOAD_PROTOCOL_VERSION = 1, RELAY_CAPS = ["dom", "collect", "cdp", "aria", "screenshot", "debugger", "downloads", "emulation", "cookies", "inspect-pro", "tab-groups", "tabs"], extensionVersion = () => typeof FUFUCODE_EXT_VERSION == "string" ? FUFUCODE_EXT_VERSION : chrome.runtime.getManifest().version, extensionBuild = () => typeof FUFUCODE_EXT_BUILD == "string" ? FUFUCODE_EXT_BUILD : void 0;
  async function setReverseBadge(connected) {
    try {
      await chrome.action.setBadgeText({ text: connected ? "on" : "" }), await chrome.action.setBadgeBackgroundColor({ color: connected ? "#1a7f37" : "#8b8b8b" }), await chrome.action.setTitle({ title: connected ? "FuFuCode \xB7 \u5DF2\u8FDE\u63A5 FUMO \u6D4F\u89C8\u5668\u4E2D\u7EE7" : "FuFuCode \xB7 \u6253\u5F00\u534F\u540C\u4FA7\u680F" });
    } catch {
    }
  }
  var nativeRelay = new NativeRelayClient(), panelPorts = /* @__PURE__ */ new Map(), hostsCache = [], selectedHostId = null, activeSessionId = null, activeProjectPath = null, reverseWs = null, reverseHostId = null, reverseConnKey = null, lpAbort = null, reverseReconnectTimer = null, reverseBackoffMs = 1e3, hydrateOnce = null, pendingConfirms = /* @__PURE__ */ new Map(), notifActions = /* @__PURE__ */ new Map();
  function closeNativeIfUnused(id) {
    [...panelPorts.values()].some(({ view }) => view.hostId === "native:local" && view.sessionId === id) || nativeRelay.isConnected && nativeRelay.request("closeSession", { sessionId: id }).catch(() => {
    });
  }
  function disconnectPanel(id, port) {
    let entry = panelPorts.get(id);
    entry?.port === port && (panelPorts.delete(id), entry.view.dispose());
  }
  function postToPanel(panel, message) {
    try {
      return panel.port.postMessage(message), !0;
    } catch {
      return disconnectPanel(panel.port.sender?.documentId ?? "default", panel.port), !1;
    }
  }
  function broadcast(message) {
    for (let panel of panelPorts.values()) postToPanel(panel, message);
  }
  function draftPanel(windowId) {
    return [...panelPorts.values()].reverse().find((p) => p.windowId === windowId);
  }
  function ownsApproval(view, target) {
    return !view || view.sessionId !== target.sessionId ? !1 : view.hostId === target.hostId || view.hostId === "native:local" && hostsCache.some((h) => h.id === target.hostId && h.hostType === "host");
  }
  function showConfirmations(view) {
    let panel = [...panelPorts.values()].find((p) => p.view === view);
    if (panel)
      for (let { target, request } of pendingConfirms.values())
        ownsApproval(view, target) && postToPanel(panel, { t: "reverse:confirmRequested", request });
  }
  async function tabContext() {
    let [focused, normal] = await Promise.all([
      chrome.tabs.query({ active: !0, lastFocusedWindow: !0 }).catch(() => []),
      chrome.tabs.query({ windowType: "normal" }).catch(() => [])
    ]);
    return resolveTabContext(focused[0] ?? null, normal);
  }
  var activeTab = async () => (await tabContext()).target;
  async function readPanelTabs() {
    await ensureTabStateHydrated();
    let normal = await chrome.tabs.query({ windowType: "normal" }), pages = normal.filter((t) => typeof t.id == "number" && !isRestrictedTabUrl(t.url)).map((t) => {
      let brief = tabToBrief(t);
      return { ...brief, siteContext: detectDevSiteContext(brief.url) };
    });
    return (windowId) => {
      let target = windowId === void 0 ? null : resolveTabContext(null, normal, windowId).target;
      return pages.map((t) => ({ ...t, active: t.tabId === target?.id }));
    };
  }
  var tabRevision = 0;
  function updatePanelTabs() {
    if (!panelPorts.size) return;
    let revision = ++tabRevision;
    readPanelTabs().then((forWindow) => {
      if (tabRevision === revision)
        for (let panel of panelPorts.values()) postToPanel(panel, { t: "tab:activeChanged", tabs: forWindow(panel.windowId) });
    }).catch(() => {
    });
  }
  var getHost = () => selectedHostId ? hostsCache.find((h) => h.id === selectedHostId) ?? null : hostsCache[0] ?? null, getReverseHost = () => {
    let host = pickReverseHost(hostsCache);
    return reverseHostId?.startsWith("host:local:") && host?.hostType !== "host" ? null : host;
  }, webHost = ({ id, hostType, label, url, sessionId, sessionTitle }) => ({ id, hostType, label, url, sessionId, sessionTitle }), getSensitiveDomains = async () => (await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] ?? [];
  async function getClientInstanceId() {
    let existing = (await chrome.storage.local.get(STORAGE_KEYS.clientId))[STORAGE_KEYS.clientId];
    if (typeof existing == "string" && existing.length >= 6) return existing;
    let generated = `${navigator.userAgent.includes("Edg/") ? "edge" : "chrome"}-${crypto.randomUUID().slice(0, 8)}`;
    return await chrome.storage.local.set({ [STORAGE_KEYS.clientId]: generated }), generated;
  }
  function persistActiveTarget() {
    chrome.storage.local.set({
      [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: activeSessionId, projectPath: activeProjectPath }
    }).catch(() => {
    });
  }
  async function ensureHydrated() {
    hydrateOnce || (hydrateOnce = (async () => {
      await Promise.all([ensureTabStateHydrated(), ensureTeachHydrated()]);
      try {
        let saved = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget];
        saved && (selectedHostId === null && saved.hostId && (selectedHostId = saved.hostId), activeSessionId === null && saved.sessionId && (activeSessionId = saved.sessionId), activeProjectPath === null && saved.projectPath && (activeProjectPath = saved.projectPath));
      } catch {
      }
      hostsCache.length || await refreshHosts();
    })().catch((error) => {
      throw hydrateOnce = null, error;
    })), await hydrateOnce;
  }
  async function proxyRpcWithHost(host, method, httpPath, nativeAction, nativeParams = {}, httpBody) {
    if (!host) throw new Error("\u5C1A\u672A\u8FDE\u63A5 FuFuCode \u5BBF\u4E3B");
    return host.hostType === "native" ? nativeRelay.request(nativeAction, nativeParams) : callHostHttp(host, method, httpPath, httpBody);
  }
  async function refreshHosts() {
    hostsCache = await discoverAllHosts(nativeRelay);
    for (let { view } of panelPorts.values()) view.refreshLocalEndpoint(hostsCache.find((h) => h.id === view.hostId));
    let revHost = getReverseHost();
    if (revHost) connectReverse(revHost);
    else if (reverseHostId?.startsWith("host:local:")) {
      if (disconnectReverseSocket(), scheduleReverseReconnect(reverseHostId), selectedHostId === reverseHostId) return hostsCache;
    } else closeReverse();
    let desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget], savedHost = desired?.hostId ? hostsCache.find((h) => h.id === desired.hostId || h.hostId === desired.hostId) : void 0;
    return (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) && (selectedHostId = savedHost?.id ?? hostsCache.find((h) => h.hostType === "host")?.id ?? hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null), savedHost?.id === selectedHostId ? (activeSessionId ??= desired?.sessionId ?? null, activeProjectPath ??= desired?.projectPath ?? null) : activeSessionId = activeProjectPath = null, hostsCache;
  }
  function disconnectReverseSocket() {
    reverseConnKey = null;
    let previous = reverseWs;
    reverseWs = null, previous?.close(), lpAbort?.abort(), lpAbort = null;
  }
  function closeReverse() {
    disconnectReverseSocket(), reverseHostId = null, reverseReconnectTimer && (clearTimeout(reverseReconnectTimer), reverseReconnectTimer = null), reverseBackoffMs = 1e3;
  }
  function pushReverseTelemetry(t, payload) {
    if (reverseWs?.readyState === WebSocket.OPEN)
      try {
        reverseWs.send(JSON.stringify({ t, ...payload }));
      } catch {
      }
  }
  function scheduleReverseReconnect(hostId) {
    if (reverseHostId !== hostId || reverseReconnectTimer) return;
    let delay = reverseBackoffMs;
    reverseBackoffMs = Math.min(1e4, reverseBackoffMs * 2), reverseReconnectTimer = setTimeout(() => {
      reverseReconnectTimer = null, reverseHostId === hostId && (!reverseWs || reverseWs.readyState > WebSocket.OPEN) && refreshHosts().catch(() => scheduleReverseReconnect(hostId));
    }, delay);
  }
  async function connectReverse(host) {
    let nextKey = reverseHostKey(host);
    if (!nextKey || reverseConnKey === nextKey && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
    reverseHostId === host.id && reverseConnKey === nextKey || (reverseBackoffMs = 1e3), reverseReconnectTimer && (clearTimeout(reverseReconnectTimer), reverseReconnectTimer = null), disconnectReverseSocket(), reverseHostId = host.id, reverseConnKey = nextKey;
    try {
      let clientId = await getClientInstanceId();
      if (reverseConnKey !== nextKey || reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
      let ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
      reverseWs = ws, ws.onopen = async () => {
        let tabs2 = await listOpenTabs().catch(() => []);
        reverseWs !== ws || ws.readyState !== WebSocket.OPEN || (reverseBackoffMs = 1e3, setReverseBadge(!0), ws.send(JSON.stringify({
          t: "handshake",
          clientId,
          browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
          browserVersion: "MV3",
          extensionVersion: extensionVersion(),
          extensionBuild: extensionBuild(),
          reloadProtocol: RELOAD_PROTOCOL_VERSION,
          tabCount: tabs2.length,
          activeUrl: tabs2.find((t) => t.active && !isRestrictedTabUrl(t.url))?.url || tabs2.find((t) => t.active)?.url || "",
          capabilities: RELAY_CAPS,
          tabs: tabs2
        })), broadcast({ t: "host:reverseState", connected: !0 }));
      }, ws.onmessage = (e) => {
        if (reverseWs !== ws) return;
        let m = JSON.parse(String(e.data));
        if (m?.t === "reload") {
          chrome.runtime.reload();
          return;
        }
        m?.t === "command" && runReverseCommand(host.id, m.action, m.arguments ?? {}, async (ok, result, error) => {
          ws.readyState === WebSocket.OPEN ? ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error })) : await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {
          });
        });
      }, ws.onclose = () => {
        reverseWs === ws && (reverseWs = null, setReverseBadge(!1), broadcast({ t: "host:reverseState", connected: !1 }), reverseConnKey === nextKey && (scheduleReverseReconnect(host.id), startLongPoll(host)));
      };
    } catch {
      if (reverseConnKey !== nextKey) return;
      scheduleReverseReconnect(host.id), startLongPoll(host);
    }
  }
  async function startLongPoll(host) {
    lpAbort?.abort();
    let ac = lpAbort = new AbortController(), clientId = await getClientInstanceId();
    if (ac.signal.aborted) return;
    let browserName = navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome";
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
    } catch {
      return;
    }
    for (; !ac.signal.aborted && reverseHostId === host.id && reverseWs?.readyState !== WebSocket.OPEN; )
      try {
        let r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal }), cmd = r.ok ? JSON.parse(await r.text() || "null") : null;
        if (ac.signal.aborted) break;
        cmd?.id && await runReverseCommand(host.id, cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
          await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {
          });
        });
      } catch {
        if (ac.signal.aborted) break;
        await new Promise((r) => setTimeout(r, 2e3));
      }
  }
  async function openPanelOrFocus(windowId, tabId) {
    try {
      if (typeof tabId == "number") {
        let t = await chrome.tabs.update(tabId, { active: !0 }).catch(() => null);
        t?.windowId !== void 0 && await chrome.windows.update(t.windowId, { focused: !0 }).catch(() => {
        });
      }
      if (typeof windowId == "number" && chrome.sidePanel?.open) {
        await chrome.sidePanel.open({ windowId });
        return;
      }
    } catch {
    }
    await openOrFocusFullTab(windowId);
  }
  async function waitConfirm(target, tabId, windowId, url, action, reason, summary, deadline) {
    let confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`, domain = (() => {
      try {
        return new URL(url).hostname;
      } catch {
        return "unknown";
      }
    })(), request = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
    await overlayCall(tabId, { t: "overlay:needsYou", label: `\u9700\u8981\u786E\u8BA4\uFF1A${action}` });
    let notifId = await notifyUser("FuFuCode \u5B89\u5168\u786E\u8BA4", `${domain}: ${reason}\uFF08\u70B9\u51FB\u6253\u5F00\u4FA7\u680F\u786E\u8BA4\uFF09`, 2);
    notifId && notifActions.set(notifId, { windowId, tabId });
    try {
      return await new Promise((resolve) => {
        let recipients = [...panelPorts.values()].filter((p) => ownsApproval(p.view, target));
        if (!recipients.length) return resolve(!1);
        let timer = setTimeout(() => {
          pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), resolve(!1);
        }, Math.max(0, deadline - Date.now()));
        pendingConfirms.set(confirmId, { target, request, resolve, timer });
        for (let panel of recipients) postToPanel(panel, { t: "reverse:confirmRequested", request });
      });
    } finally {
      notifId && notifActions.delete(notifId), await overlayIfPresent(tabId, { t: "overlay:clearNeedsYou" });
    }
  }
  async function runReverseCommand(hostId, action, rawArgs, rawReply) {
    let replied = !1, reply = async (ok, res, err) => {
      replied || (replied = !0, await rawReply(ok, res, err));
    }, deadlineMs = resolveCommandTimeoutMs(action, rawArgs), deadline = Date.now() + deadlineMs, watchdog = setTimeout(() => {
      reply(!1, null, `\u6269\u5C55\u6267\u884C '${action}' \u8D85\u65F6\uFF08${Math.round(deadlineMs / 1e3)}s\uFF09\uFF0C\u76EE\u6807\u6807\u7B7E\u9875\u53EF\u80FD\u65E0\u54CD\u5E94\u6216\u5DF2\u4F11\u7720\u3002`);
    }, deadlineMs);
    try {
      await ensureHydrated();
      let args = { ...rawArgs || {} }, owner = typeof args.__owner == "string" ? args.__owner : void 0, caller = typeof args.__sessionId == "string" ? args.__sessionId.trim() : "";
      delete args.__sessionId;
      let preApproved = args.__preApproved === !0, hostConfirmed = args.__confirmed === !0 || args.confirmed === !0;
      delete args.__owner, delete args.__preApproved, delete args.__confirmed, delete args.confirmed;
      let act = action.toLowerCase(), isHostAgent = owner !== "browser-extension", sessionKey = caller || (isHostAgent ? "agent" : activeSessionId || "default"), respectOwner = !!caller || !isHostAgent;
      if (act === "collect" && args.tabId !== void 0 && (!Number.isInteger(args.tabId) || Number(args.tabId) <= 0))
        return reply(!1, null, "\u65E0\u6548\u7684 tabId");
      if (act === "tabs")
        return await reply(!0, { ok: !0, tabs: await listOpenTabs() });
      if (act === "cdp_targets") {
        let explicitTabId = typeof args.tabId == "number" ? args.tabId : null, targetTab = explicitTabId !== null ? await chrome.tabs.get(explicitTabId).catch(() => null) : await activeTab(), tid = targetTab?.id && !isRestrictedTabUrl(targetTab.url) ? targetTab.id : null;
        return await reply(!0, {
          ok: !0,
          tabId: tid,
          attached: tid !== null ? isDebuggerAttached(tid) : !1,
          attachedTabIds: listAttachedDebuggerTabs(),
          childSessions: tid !== null ? listChildCdpSessions(tid) : listChildCdpSessions()
        });
      }
      if (act === "cdp_detach" && args.all === !0)
        return await detachAllHolders("automation"), await reply(!0, { ok: !0, detachedAll: !0, attachedTabIds: listAttachedDebuggerTabs() });
      if (act === "group_tabs") {
        let ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
        return reply(!0, await groupTabsExplicit(ids, typeof args.title == "string" ? args.title : void 0, typeof args.color == "string" ? args.color : void 0));
      }
      if (act === "ungroup_tabs") {
        let ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
        return reply(!0, await ungroupTabsExplicit(ids));
      }
      if (act === "open_tab") {
        let url = String(args.url || "");
        if (!/^https?:\/\//i.test(url)) return reply(!1, null, "\u4EC5\u5141\u8BB8 http/https \u5730\u5740");
        let created = await chrome.tabs.create({ url, active: args.active !== !1 });
        created.id && (await ensureTabInChatGroup(created.id, sessionKey), args.wait !== !1 && await waitForTabNavigation(created.id, String(args.waitUntil || "load"), Number(args.timeoutMs) || 8e3));
        let finalTab = created.id ? await chrome.tabs.get(created.id).catch(() => created) : created;
        return reply(!0, { ok: !0, tabId: finalTab?.id, url: redactUrl(finalTab?.url || url), title: finalTab?.title || "" });
      }
      if (act === "activate_tab") {
        let tid = Number(args.tabId);
        if (!Number.isFinite(tid)) return reply(!1, null, "\u7F3A\u5C11\u6709\u6548\u7684 tabId");
        let tabOwner = getTabOwner(tid);
        if (respectOwner && tabOwner && tabOwner !== sessionKey) return reply(!1, null, `\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${tabOwner}) \u5360\u7528`);
        let t = await chrome.tabs.update(tid, { active: !0 }).catch(() => null);
        return t ? (t.windowId !== void 0 && await chrome.windows.update(t.windowId, { focused: !0 }).catch(() => {
        }), reply(!0, { ok: !0, tabId: t.id, title: t.title || "", url: redactUrl(t.url || "") })) : reply(!1, null, `\u672A\u627E\u5230\u6807\u7B7E\u9875 ${tid}`);
      }
      if (act === "close_tab") {
        let tid = Number(args.tabId);
        if (!Number.isFinite(tid)) return reply(!1, null, "\u7F3A\u5C11\u6709\u6548\u7684 tabId");
        let tabOwner = getTabOwner(tid);
        return respectOwner && tabOwner && tabOwner !== sessionKey ? reply(!1, null, `\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${tabOwner}) \u5360\u7528`) : (await detachDebugger(tid).catch(() => {
        }), await removeTabClean(tid), reply(!0, { ok: !0, closedTabId: tid }));
      }
      let tab = typeof args.tabId == "number" ? await chrome.tabs.get(args.tabId).catch(() => null) : await activeTab();
      if (typeof args.tabId != "number" && (!tab?.id || isRestrictedTabUrl(tab.url) || respectOwner && getTabOwner(tab.id) && getTabOwner(tab.id) !== sessionKey)) {
        let ownTab = await findSessionTab(sessionKey);
        ownTab && (tab = ownTab);
      }
      if (act === "open_url" || act === "navigate") {
        let navDir = String(args.direction || args.action || (args.url ? "goto" : "")).toLowerCase();
        if (navDir === "back" || navDir === "forward" || navDir === "reload") {
          if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(!1, null, "\u65E0\u53EF\u7528\u7684\u975E\u53D7\u4FDD\u62A4\u6807\u7B7E\u9875");
          let activeOwner2 = getTabOwner(tab.id);
          if (respectOwner && activeOwner2 && activeOwner2 !== sessionKey) return reply(!1, null, `\u76EE\u6807\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${activeOwner2}) \u5360\u7528`);
          let gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
          await setWorkingTab(tab.id, `FuFuCode \xB7 ${navDir}`, gLabel);
          try {
            let res = await runCdpEnhancedAction(tab, navDir, args, sessionKey);
            return reply(res.ok !== !1, res, res.error);
          } finally {
            await clearWorkingTab(tab.id);
          }
        }
        let url = String(args.url || "");
        if (!/^https?:\/\//i.test(url)) return reply(!1, null, "\u4EC5\u5141\u8BB8 http/https \u5730\u5740");
        let activeOwner = tab?.id ? getTabOwner(tab.id) : null;
        if (tab = !tab?.id || isRestrictedTabUrl(tab.url) || respectOwner && activeOwner && activeOwner !== sessionKey ? await chrome.tabs.create({ url, active: !0 }) : await chrome.tabs.update(tab.id, { url }) ?? tab, tab?.id) {
          let navTabId = tab.id, gLabel = await ensureTabInChatGroup(navTabId, sessionKey);
          await setWorkingTab(navTabId, "FuFuCode \xB7 navigate", gLabel);
          try {
            await waitForTabNavigation(navTabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 12e3), tab = await chrome.tabs.get(navTabId).catch(() => tab);
          } finally {
            await clearWorkingTab(navTabId);
          }
        }
        return reply(!0, { ok: !0, tabId: tab?.id, url: redactUrl(tab?.url || url), title: tab?.title || "" });
      }
      if (!tab?.id || isRestrictedTabUrl(tab.url))
        return act === "state" || act === "snapshot" ? reply(!0, {
          ok: !0,
          state: {
            restrictedActiveTab: !0,
            tabId: tab?.id ?? null,
            url: tab?.url || "",
            title: tab?.title || "",
            message: "\u5F53\u524D\u6D3B\u52A8\u6807\u7B7E\u9875\u4E3A\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762\uFF08\u65E0\u6CD5\u6CE8\u5165\u811A\u672C\uFF09\uFF1B\u8BF7\u8C03\u7528 navigate \u6253\u5F00\u7F51\u9875\uFF0C\u6216\u6307\u5B9A\u4E0B\u65B9\u666E\u901A\u6807\u7B7E\u9875\u7684 tabId\u3002",
            tabs: await listOpenTabs()
          }
        }) : reply(!1, null, "\u65E0\u53EF\u7528\u7684\u975E\u53D7\u4FDD\u62A4\u6807\u7B7E\u9875\uFF08\u8BF7\u5148\u8C03\u7528 navigate / open_tab \u6216\u6307\u5B9A\u666E\u901A\u7F51\u9875\u7684 tabId\uFF09");
      let existingOwner = getTabOwner(tab.id);
      if (respectOwner && existingOwner && existingOwner !== sessionKey)
        return reply(!1, null, `\u76EE\u6807\u6807\u7B7E\u9875\u6B63\u88AB\u53E6\u4E00\u4F1A\u8BDD (${existingOwner}) \u5360\u7528\uFF0C\u8BF7\u4F7F\u7528 open_tab \u65B0\u5EFA\u6807\u7B7E\u9875\u6216\u5728\u9762\u677F\u70B9\u51FB\u300C\u63A5\u7BA1\u300D\u3002`);
      let peek;
      if (["click", "dblclick", "rightclick", "drag", "type", "fill", "input", "press_key", "key", "submit"].includes(act)) {
        await ensureScriptInjected(tab.id, ["content/dom-agent.js"]);
        let targetArgs = act === "drag" ? { selector: args.fromSelector ?? args.toSelector, ref: args.fromRef ?? args.toRef, x: args.fromX ?? args.toX, y: args.fromY ?? args.toY } : args;
        peek = (await executeScriptSafe(tab.id, { args: [targetArgs], func: (b) => window.__fufucodeDomAgent?.peekTarget(b) ?? { found: !1 } }))?.[0]?.result;
      }
      let risk = requiresExtensionConfirmation({
        action,
        argumentsObj: args,
        url: tab.url,
        selector: args.selector || peek?.selector,
        targetText: args.targetText || peek?.text,
        targetType: peek?.type,
        isSubmitLike: peek?.isSubmitLike,
        customSensitiveDomains: await getSensitiveDomains()
      });
      if (risk.required && !hostConfirmed) {
        if (isHostAgent)
          return await reply(!0, { ok: !1, needsConfirmation: !0, reason: risk.reason, text: peek?.text || risk.reason, url: redactUrl(tab.url || "") });
        if (!preApproved || risk.highRisk) {
          let summary = typeof args.method == "string" ? `${action} ${args.method} ${JSON.stringify(args.params ?? {}).slice(0, 80)}` : Array.isArray(args.files) ? `${action} ${args.files.join(", ").slice(0, 100)}` : `${action} ${JSON.stringify(args).slice(0, 120)}`, approved = await waitConfirm({ hostId, sessionId: sessionKey }, tab.id, tab.windowId, tab.url || "", action, risk.reason, summary, deadline);
          if (replied || Date.now() >= deadline) return reply(!1, null, "\u5B89\u5168\u786E\u8BA4\u5DF2\u8D85\u65F6");
          if (!approved) return await reply(!1, null, `\u6269\u5C55\u4FA7\u5B89\u5168\u62E6\u622A\uFF1A${risk.reason}`);
          if ((await chrome.tabs.get(tab.id)).url !== tab.url || getTabOwner(tab.id) !== existingOwner)
            return reply(!1, null, "\u786E\u8BA4\u671F\u95F4\u76EE\u6807\u7F51\u9875\u6216\u6240\u5C5E\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u8BD5");
        }
      }
      let readOnly = isReadOnlyBrowserAction(act, args);
      if (!readOnly) {
        let gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
        await setWorkingTab(tab.id, `FuFuCode \xB7 ${action}`, gLabel);
      }
      try {
        if (act === "collect") {
          let options = collectOptions(args), data = await collectTabMd(tab.id, options, tab.url);
          return await reply(!0, { ok: !0, tabId: tab.id, scope: options.scope, ...data });
        }
        if (act === "evaluate") return await reply(!0, { ok: !0, value: await evaluateInTabViaDebugger(tab.id, String(args.script || args.expression || ""), typeof args.sessionId == "string" ? args.sessionId : void 0) });
        try {
          let res = await runCdpEnhancedAction(tab, action, args, sessionKey);
          return await reply(res.ok !== !1, res, res.error);
        } catch (actionErr) {
          if ((act === "state" || act === "snapshot") && typeof args.tabId != "number" && isScriptRestrictionError(actionErr)) {
            let allNormal = await chrome.tabs.query({ windowType: "normal" }).catch(() => []), customSensitiveDomains = await getSensitiveDomains(), alt = allNormal.find((t) => {
              if (!t.id || t.id === tab.id || isRestrictedTabUrl(t.url) || t.discarded) return !1;
              let tabOwner = getTabOwner(t.id);
              return respectOwner && tabOwner && tabOwner !== sessionKey ? !1 : !requiresExtensionConfirmation({ action, argumentsObj: args, url: t.url, customSensitiveDomains }).required;
            });
            if (alt?.id)
              try {
                let altRes = await runCdpEnhancedAction(alt, action, args, sessionKey);
                return await reply(altRes.ok !== !1, altRes, altRes.error);
              } catch {
              }
            return await reply(!0, {
              ok: !0,
              state: {
                restrictedActiveTab: !0,
                tabId: tab.id,
                url: tab.url || "",
                title: tab.title || "",
                message: "\u5F53\u524D\u6D3B\u52A8\u6807\u7B7E\u9875\u4E3A\u6D4F\u89C8\u5668\u53D7\u4FDD\u62A4\u9875\u9762\uFF08\u65E0\u6CD5\u6CE8\u5165\u811A\u672C\uFF09\uFF1B\u8BF7\u8C03\u7528 navigate \u6253\u5F00\u7F51\u9875\uFF0C\u6216\u6307\u5B9A\u4E0B\u65B9\u666E\u901A\u6807\u7B7E\u9875\u7684 tabId\u3002",
                tabs: await listOpenTabs()
              }
            });
          }
          throw actionErr;
        }
      } finally {
        readOnly || await clearWorkingTab(tab.id);
      }
    } catch (e) {
      await reply(!1, null, e instanceof Error ? e.message : String(e));
    } finally {
      clearTimeout(watchdog);
    }
  }
  async function deliverCollect(p, view) {
    let hostId = view?.hostId, sessionId = view?.sessionId;
    if (view && (!hostId || !sessionId)) throw new Error("\u8BF7\u5148\u65B0\u5EFA\u6216\u6253\u5F00\u4F1A\u8BDD");
    if (await ensureHydrated(), view && (view.hostId !== hostId || view.sessionId !== sessionId)) throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
    let host = view ? hostsCache.find((h) => h.id === hostId) : getHost();
    if (!host) throw new Error("\u5F53\u524D\u65E0\u53EF\u7528\u5BBF\u4E3B");
    let body = { ...p, url: p.url || "", targetSessionId: (view ? sessionId : activeSessionId) || void 0 };
    return proxyRpcWithHost(host, "POST", "/api/extension/collect", "collect", body, body);
  }
  function createRpcHandlers(panel, from) {
    let view = panel?.view, windowId = () => from?.windowId ?? panel?.windowId, panelTabs = async () => (await readPanelTabs())(windowId()), targetTabId = async (tabId) => {
      let id = tabId ?? (await panelTabs()).find((t) => t.active)?.tabId;
      if (!id) throw new Error("\u65E0\u6D3B\u52A8\u6807\u7B7E\u9875");
      return id;
    }, currentHost = () => view ? hostsCache.find((h) => h.id === view.hostId) ?? null : getHost(), proxyRpc = (method, path, action, params = {}, body) => proxyRpcWithHost(currentHost(), method, path, action, params, body), activate = async (method, path, action, params, expectedId) => {
      let host = currentHost();
      if (!view || !host) throw new Error("\u4F1A\u8BDD\u9762\u677F\u5DF2\u65AD\u5F00\uFF0C\u8BF7\u5237\u65B0\u540E\u91CD\u8BD5");
      let snap = await view.open(host, () => proxyRpcWithHost(host, method, path, action, params, method === "GET" ? void 0 : params), expectedId);
      return selectedHostId = host.id, activeSessionId = view.sessionId, activeProjectPath = view.projectPath, persistActiveTarget(), showConfirmations(view), snap;
    };
    return {
      initPanel: async (receiveDrafts = !0, documentWindowId) => {
        panel && typeof documentWindowId == "number" && (panel.windowId = from?.windowId ?? documentWindowId), await ensureHydrated();
        let hosts = (await refreshHosts()).map(webHost), [tabs2, shortcuts, sensitiveDomains, pendingDrafts] = await Promise.all([
          panelTabs(),
          listShortcuts(),
          getSensitiveDomains(),
          draftInbox.drain(receiveDrafts && view ? windowId() : void 0)
        ]), h = currentHost() ?? getHost();
        view && view.hostId !== h?.id && view.select(h?.id ?? null);
        let saved = h?.id === selectedHostId ? activeSessionId : null;
        return { hosts, selectedHostId: h?.id ?? null, activeSessionId: view?.sessionId ?? saved, activeProjectPath: view?.projectPath ?? h?.projectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs: tabs2, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingDrafts };
      },
      refreshHosts: async () => (await ensureHydrated(), (await refreshHosts()).map(webHost)),
      selectHost: async (hostId) => {
        await ensureHydrated();
        let host = hostsCache.find((h) => h.id === hostId);
        if (!view || !host) throw new Error("\u672A\u627E\u5230\u6307\u5B9A\u5BBF\u4E3B");
        return view.select(host.id), selectedHostId = host.id, activeSessionId = activeProjectPath = null, persistActiveTarget(), webHost(host);
      },
      pairRemote: async (url, code, label) => {
        let clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
        if (!r.ok || !r.token) return { ok: !1, error: r.error || "\u914D\u5BF9\u5931\u8D25" };
        let prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: (/* @__PURE__ */ new Date()).toISOString() };
        return await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]), await refreshHosts(), view?.select(prof.id), selectedHostId = prof.id, activeSessionId = activeProjectPath = null, persistActiveTarget(), { ok: !0 };
      },
      removeRemote: async (id) => {
        await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)), await refreshHosts();
      },
      workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
      getModels: (sessionId) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
      createSession: (project, name, backend) => activate("POST", "/api/sessions", "createSession", { project, backend, name }),
      openSession: (sessionId) => activate("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId }, sessionId),
      getSnapshot: (sessionId) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "getSnapshot", { sessionId }),
      forkSession: (sessionId, entryId) => activate("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }),
      getEntries: (sessionId, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
      patchSession: (sessionId, name, archived) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
      deleteSession: async (sessionId) => {
        let host = currentHost(), result = await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId });
        for (let panel2 of panelPorts.values()) {
          let target = panel2.view;
          target.hostId === host?.id && (target.sessionId === sessionId && target.select(target.hostId), target !== view && postToPanel(panel2, { t: "session:deleted", hostId: target.hostId, sessionId }));
        }
        return selectedHostId === host?.id && activeSessionId === sessionId && (activeSessionId = null, persistActiveTarget()), result;
      },
      sendPrompt: (sessionId, text, images = [], steer = !1, followUp = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/${steer ? "steer" : "prompt"}`, steer ? "steer" : "prompt", { sessionId, text, images, steer, followUp }, { text, images, steer, followUp }),
      stopSession: (sessionId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/stop`, "stop", { sessionId }),
      dequeueLast: (sessionId) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/queue/last`, "dequeueLast", { sessionId }),
      setModel: (sessionId, provider, modelId) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/model`, "setModel", { sessionId, provider, modelId }, { provider, modelId }),
      setThinking: (sessionId, level) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/thinking`, "setThinking", { sessionId, level }, { level }),
      setMode: (sessionId, mode) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/mode`, "setMode", { sessionId, mode }, { mode }),
      compactSession: (sessionId, force = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/compact`, "compact", { sessionId, force }, { force }),
      uiResponse: (sessionId, requestId, decision, value, cancelled = !1) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/ui-response`, "uiResponse", { sessionId, requestId, decision, value, cancelled }, { requestId, decision, value, cancelled }),
      gitChanges: (project) => proxyRpc("GET", `/api/git/changes?project=${encodeURIComponent(project)}`, "gitChanges", { project }),
      gitDiff: (project, file) => proxyRpc("GET", `/api/git/diff?project=${encodeURIComponent(project)}&file=${encodeURIComponent(file)}`, "gitDiff", { project, file }),
      listTabs: panelTabs,
      takeOverTab: async (tabId, chatKey, label) => {
        if (!view?.sessionId || view.sessionId !== chatKey) throw new Error("\u8BF7\u9009\u62E9\u63A5\u7BA1\u6807\u7B7E\u9875\u7684\u4F1A\u8BDD");
        return setTabOwner(tabId, chatKey), await ensureTabInChatGroup(tabId, chatKey, label), updatePanelTabs(), panelTabs();
      },
      inspectPro: async (tabId) => pickOnPage(await targetTabId(tabId), from, runInspectProPick),
      captureRegion: async (tabId) => pickOnPage(await targetTabId(tabId), from, runRegionCapturePick),
      collectMarkdown: async (tabId, scope) => collectTabMd(await targetTabId(tabId), scope ? { scope } : void 0),
      toggleErrorCapture: async (tabId) => {
        let id = await targetTabId(tabId);
        return { attached: await toggleErrorCapture(id), diagnostics: getTabDiagnostics(id) };
      },
      getDiagnostics: async (tabId) => getTabDiagnostics(await targetTabId(tabId)),
      panelCollect: (draft) => deliverCollect(draft, view),
      startTeach: async () => (await startTeachRecording(await targetTabId()), getTeachState()),
      stopTeach: stopTeachRecording,
      clearTeach: clearTeachRecording,
      saveShortcut: async (sc) => (await ensureHydrated(), saveShortcut({
        id: sc.id || `sc_${Date.now().toString(36)}`,
        slash: String(sc.slash || "workflow").replace(/^\/+/, ""),
        title: sc.title || "\u5DE5\u4F5C\u6D41",
        domain: sc.domain || "*",
        prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""),
        hostId: sc.hostId ?? (view ? view.hostId : selectedHostId) ?? void 0,
        projectPath: sc.projectPath ?? (view ? view.projectPath : activeProjectPath) ?? void 0,
        sessionId: sc.sessionId ?? (view ? view.sessionId : activeSessionId) ?? void 0,
        steps: sc.steps,
        narration: sc.narration,
        schedule: sc.schedule,
        createdAtMs: sc.createdAtMs || Date.now(),
        updatedAtMs: Date.now()
      })),
      deleteShortcut,
      exportGif: async (sessionKey) => {
        let frames = await getRunScreenshots(sessionKey || "default");
        return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length };
      },
      decideConfirm: (confirmId, approved) => {
        let p = pendingConfirms.get(confirmId);
        return !p || !ownsApproval(view, p.target) ? !1 : (clearTimeout(p.timer), pendingConfirms.delete(confirmId), broadcast({ t: "reverse:confirmClosed", confirmId }), p.resolve(approved), !0);
      },
      setSensitiveDomains: (patterns) => chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns }),
      openFullTab: () => openOrFocusFullTab(windowId())
    };
  }
  chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: !0 }).catch(() => {
  });
  initDebuggerListeners();
  initDownloadListeners();
  setDebuggerCallbacks({
    onCdpEvent: (ev) => pushReverseTelemetry("cdpEvent", ev),
    onDetached: (tabId, reason) => pushReverseTelemetry("cdpDetached", { tabId, reason })
  });
  setDownloadEventListener((event, payload) => pushReverseTelemetry(event, { payload }));
  adoptOrphanDebuggers();
  chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  chrome.alarms?.onAlarm?.addListener((alarm) => {
    alarm.name === KEEPALIVE_ALARM && ensureHydrated().then(async () => {
      if (reverseWs?.readyState === WebSocket.OPEN) {
        pushReverseTelemetry("ping", { ts: Date.now() });
        return;
      }
      await refreshHosts();
    });
  });
  setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
  nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
  nativeRelay.onEvent = (ev) => {
    for (let { view } of panelPorts.values()) view.nativeFrame(ev);
  };
  nativeRelay.onReverseCommand = (cmd) => void runReverseCommand("native:local", cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: !1, error: err }));
  chrome.notifications.onClicked.addListener((notifId) => {
    let act = notifActions.get(notifId);
    act && notifActions.delete(notifId), chrome.notifications.clear(notifId, () => {
    }), openPanelOrFocus(act?.windowId, act?.tabId);
  });
  chrome.runtime.onConnect.addListener((port) => {
    if (port.name !== "fufucode-panel") return;
    let id = port.sender?.documentId ?? "default", old = panelPorts.get(id);
    old && disconnectPanel(id, old.port);
    let view = new PanelSession((message) => {
      try {
        port.postMessage(message);
      } catch {
        disconnectPanel(id, port);
      }
    }, closeNativeIfUnused), panel = { port, view, windowId: port.sender?.tab?.windowId };
    panelPorts.set(id, panel), port.onMessage.addListener((message) => {
      message?.t !== "panel:focus" || panelPorts.get(id) !== panel || (typeof message.windowId == "number" && panel.windowId !== message.windowId && (panel.windowId = message.windowId, updatePanelTabs()), panelPorts.delete(id), panelPorts.set(id, panel));
    }), port.onDisconnect.addListener(() => disconnectPanel(id, port));
  });
  chrome.tabs.onCreated.addListener(updatePanelTabs);
  chrome.tabs.onRemoved.addListener(updatePanelTabs);
  chrome.tabs.onActivated.addListener(updatePanelTabs);
  chrome.windows.onFocusChanged.addListener(updatePanelTabs);
  chrome.tabs.onCreated.addListener((t) => pushReverseTelemetry("tabCreated", { tab: tabToBrief(t) }));
  chrome.tabs.onRemoved.addListener((tabId) => pushReverseTelemetry("tabRemoved", { tabId }));
  chrome.tabs.onUpdated.addListener((tabId, info, t) => {
    info.status === "complete" && restoreWorkingOverlayIfNeeded(tabId), (info.url || info.title || info.discarded !== void 0 || info.groupId !== void 0) && updatePanelTabs(), (info.status || info.url || info.title || info.discarded !== void 0) && pushReverseTelemetry("tabUpdated", { tab: tabToBrief(t) });
  });
  attachRpcServer((sender) => createRpcHandlers(panelPorts.get(sender.documentId ?? "default"), sender.tab), async (msg, sender) => {
    if (msg.t === "overlay:stopRequested") {
      await ensureHydrated();
      let id = sender.tab?.id ? getTabOwner(sender.tab.id) : null, host = getReverseHost();
      return id && host && await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(id)}/stop`, "stop", { sessionId: id }).catch(() => {
      }), { ok: !0 };
    }
    if (msg.t === "overlay:viewConfirmRequested")
      return await openPanelOrFocus(sender.tab?.windowId, sender.tab?.id), { ok: !0 };
    if (msg.t === "recorder:step")
      return await appendRecordedStep(msg.step), { ok: !0 };
  });
  var triggerCmdOrMenu = async (kind, tab, selText) => {
    if (!tab.id || isRestrictedTabUrl(tab.url)) return;
    let panel = draftPanel(tab.windowId), sessionId = panel?.view.sessionId, hostId = panel?.view.hostId, sameTarget = () => panel?.view.sessionId === sessionId && panel?.view.hostId === hostId, postDraft = (message) => {
      if (!panel) return !1;
      if (!sameTarget() || !postToPanel(panel, { ...message, hostId, sessionId }))
        throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\u6216\u5173\u95ED\uFF0C\u8BF7\u91CD\u65B0\u62FE\u53D6");
      return !0;
    };
    if (kind === "capture-region") {
      let c = await pickOnPage(tab.id, void 0, runRegionCapturePick);
      if (!c.cancelled && c.dataUrl) {
        let att = { dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") };
        if (!postDraft({ t: "draft:attachment", ...att })) {
          await draftInbox.enqueue(tab.windowId, { attachment: att });
          let opened = !1;
          if (tab.windowId !== void 0 && chrome.sidePanel?.open && (opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => !0).catch(() => !1)), !opened) {
            let nid = await notifyUser("\u622A\u56FE\u5DF2\u653E\u5165\u5F85\u53D1\u8349\u7A3F", "\u70B9\u51FB\u901A\u77E5\u6253\u5F00 FuFuCode \u4FA7\u680F\u67E5\u770B\u5E76\u53D1\u9001", 1);
            nid && notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
          }
        }
      }
    } else if (kind === "inspect-element") {
      let i = await pickOnPage(tab.id, void 0, runInspectProPick);
      if (!("cancelled" in i) && !postDraft({ t: "draft:inspect", inspect: i })) {
        await draftInbox.enqueue(tab.windowId, { inspect: i });
        let opened = !1;
        if (tab.windowId !== void 0 && chrome.sidePanel?.open && (opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => !0).catch(() => !1)), !opened) {
          let nid = await notifyUser("\u5143\u7D20\u62FE\u53D6\u5DF2\u653E\u5165\u5F85\u53D1\u8349\u7A3F", `<${i.tagName}> ${i.selector}\uFF08\u70B9\u51FB\u901A\u77E5\u6253\u5F00\u4FA7\u680F\uFF09`, 1);
          nid && notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    } else if (kind === "send-selection" && selText) await deliverCollect({ title: tab.title || "\u9009\u4E2D", url: redactUrl(tab.url || ""), kind: "\u5212\u8BCD", content: redactText(selText) }, panel?.view);
    else if (kind === "collect-page") {
      let page = await collectTabMd(tab.id);
      if (!sameTarget()) throw new Error("\u76EE\u6807\u4F1A\u8BDD\u5DF2\u5207\u6362\uFF0C\u8BF7\u91CD\u65B0\u91C7\u96C6");
      await deliverCollect({ ...page, kind: "\u6574\u9875 Markdown" }, panel?.view);
    }
  };
  chrome.commands.onCommand.addListener(async (cmd) => {
    if (cmd === "open-fulltab") return void openOrFocusFullTab();
    let t = await activeTab();
    t && triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("\u64CD\u4F5C\u5931\u8D25", String(e), 2));
  });
  var regMenus = () => chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "send-selection", title: "\u53D1\u9001\u9009\u4E2D\u5185\u5BB9\u5230 FuFuCode", contexts: ["selection"] }), chrome.contextMenus.create({ id: "collect-page", title: "\u91C7\u96C6\u6574\u9875 Markdown \u5230 FuFuCode", contexts: ["page"] }), chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro \u62FE\u53D6\u5143\u7D20", contexts: ["page", "selection"] }), chrome.contextMenus.create({ id: "capture-region", title: "\u533A\u57DF\u622A\u56FE\u4E0E\u6807\u6CE8", contexts: ["page"] });
  }), onBootOrInstall = () => {
    regMenus(), chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 }), ensureHydrated().then(() => refreshHosts());
  };
  chrome.runtime.onInstalled.addListener(onBootOrInstall);
  chrome.runtime.onStartup.addListener(onBootOrInstall);
  chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("\u91C7\u96C6\u5931\u8D25", String(e), 2)));
  initScheduleListener(async (sc) => {
    await ensureHydrated(), await refreshHosts();
    let host = sc.hostId ? hostsCache.find((h) => h.id === sc.hostId || h.hostId === sc.hostId) : getHost(), sid = sc.sessionId || activeSessionId;
    if (!host) throw new Error("\u672A\u627E\u5230\u53EF\u7528\u7684 FuFuCode \u5BBF\u4E3B\uFF08\u8BF7\u68C0\u67E5\u8FDE\u63A5\u72B6\u6001\uFF09");
    if (!sid) throw new Error("\u672A\u7ED1\u5B9A\u6216\u6253\u5F00\u4EFB\u4F55\u76EE\u6807\u4F1A\u8BDD\uFF08\u8BF7\u5728\u4FA7\u680F\u6253\u5F00\u4E00\u6B21\u4F1A\u8BDD\u540E\u91CD\u65B0\u4FDD\u5B58\u5B9A\u65F6\u4EFB\u52A1\uFF09");
    let t = await activeTab(), pre = t && !isRestrictedTabUrl(t.url) ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />

` : "";
    await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(sid)}/prompt`, "prompt", {
      sessionId: sid,
      text: pre + sc.prompt,
      images: [],
      steer: !1,
      followUp: !1
    }, { text: pre + sc.prompt, images: [], steer: !1, followUp: !1 });
  });
  syncAllShortcutAlarms();
  ensureHydrated();
})();
