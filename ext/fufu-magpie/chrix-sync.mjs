import { execFileSync as defaultExecFileSync } from "node:child_process"
import {
  existsSync as defaultExistsSync,
  mkdirSync,
  readFileSync,
  renameSync,
  unlinkSync,
  watch,
  writeFileSync
} from "node:fs"
import { join } from "node:path"

export const CHRIX_HOST_GATEWAY = "host.chrix.internal"
export const SYNC_FILENAME = "chrix-magpie-sync.json"
const MAGPIE_PROVIDER = "Magpie"
const DEFAULT_API = "openai-completions"
const DEFAULT_API_KEY_ENV = "MAGPIE_API_KEY"

const LOOPBACK_HOSTS = new Set(["127.0.0.1", "localhost", "::1", "[::1]"])

function uniqueTrimmedStrings(values) {
  const out = []
  const seen = new Set()
  for (const raw of Array.isArray(values) ? values : []) {
    const item = typeof raw === "string" ? raw.trim() : ""
    if (!item || seen.has(item)) continue
    seen.add(item)
    out.push(item)
  }
  return out
}

export function rewriteLoopbackForChrix(rawUrl) {
  if (typeof rawUrl !== "string") return null
  const trimmed = rawUrl.trim()
  if (!trimmed) return null
  let parsed
  try {
    parsed = new URL(trimmed)
  } catch {
    return null
  }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null
  if (parsed.username || parsed.password || parsed.search || parsed.hash) return null
  const host = parsed.hostname.toLowerCase()
  if (LOOPBACK_HOSTS.has(host)) {
    parsed.hostname = CHRIX_HOST_GATEWAY
  }
  const cleanPath = parsed.pathname.replace(/\/+$/, "")
  return `${parsed.protocol}//${parsed.host}${cleanPath}`
}

export function buildChrixSyncPayload(hostSettings, { now = () => new Date().toISOString() } = {}) {
  if (!hostSettings || typeof hostSettings !== "object") return null
  const endpoint = hostSettings.endpoint
  if (!endpoint || typeof endpoint !== "object") return null
  const providerName = typeof endpoint.providerName === "string" ? endpoint.providerName.trim() : ""
  if (providerName.toLowerCase() !== "magpie") return null

  const baseUrl = rewriteLoopbackForChrix(endpoint.baseUrl)
  if (!baseUrl) return null

  const apiKeyEnvironmentVariable =
    typeof endpoint.apiKeyEnvironmentVariable === "string" && endpoint.apiKeyEnvironmentVariable.trim()
      ? endpoint.apiKeyEnvironmentVariable.trim()
      : DEFAULT_API_KEY_ENV
  const api =
    typeof endpoint.api === "string" && endpoint.api.trim()
      ? endpoint.api.trim()
      : DEFAULT_API
  const models = uniqueTrimmedStrings(endpoint.models)

  const payload = {
    schemaVersion: 1,
    updatedAtUtc: now(),
    endpoint: {
      providerName: MAGPIE_PROVIDER,
      baseUrl,
      apiKeyEnvironmentVariable,
      models,
      api
    }
  }

  if (typeof hostSettings.thinkingLevel === "string" && hostSettings.thinkingLevel.trim()) {
    payload.thinkingLevel = hostSettings.thinkingLevel.trim()
  }

  return payload
}

function comparableSyncProjection(payload) {
  if (!payload || typeof payload !== "object") return null
  return {
    schemaVersion: payload.schemaVersion ?? 1,
    endpoint: payload.endpoint ?? null,
    thinkingLevel: payload.thinkingLevel ?? null
  }
}

export function mergeGuestSettings(existingGuestSettings, syncPayload) {
  if (!syncPayload || typeof syncPayload !== "object" || !syncPayload.endpoint) {
    return { changed: false, skippedReason: "empty-payload", settings: existingGuestSettings ?? {} }
  }

  const existing =
    existingGuestSettings && typeof existingGuestSettings === "object" && !Array.isArray(existingGuestSettings)
      ? JSON.parse(JSON.stringify(existingGuestSettings))
      : {}

  const existingEndpoint =
    existing.endpoint && typeof existing.endpoint === "object" && !Array.isArray(existing.endpoint)
      ? existing.endpoint
      : null

  const existingProvider =
    typeof existingEndpoint?.providerName === "string" ? existingEndpoint.providerName.trim() : ""
  if (existingProvider && existingProvider.toLowerCase() !== "magpie") {
    return { changed: false, skippedReason: "non-magpie-endpoint", settings: existing }
  }

  const before = JSON.stringify(existing)
  const merged = JSON.parse(JSON.stringify(existing))
  merged.version = typeof merged.version === "number" && merged.version >= 1 ? merged.version : 1

  const nextEndpoint = existingEndpoint ? { ...existingEndpoint } : {}
  nextEndpoint.providerName = MAGPIE_PROVIDER
  nextEndpoint.baseUrl = syncPayload.endpoint.baseUrl
  nextEndpoint.apiKeyEnvironmentVariable = syncPayload.endpoint.apiKeyEnvironmentVariable || DEFAULT_API_KEY_ENV
  nextEndpoint.models = uniqueTrimmedStrings(syncPayload.endpoint.models)
  nextEndpoint.api = syncPayload.endpoint.api || DEFAULT_API
  merged.endpoint = nextEndpoint

  if (typeof syncPayload.thinkingLevel === "string" && syncPayload.thinkingLevel.trim()) {
    merged.thinkingLevel = syncPayload.thinkingLevel.trim()
  }

  const after = JSON.stringify(merged)
  return { changed: before !== after, skippedReason: null, settings: merged }
}

export function writeChrixSyncFile(dataDir, payload) {
  const target = join(dataDir, SYNC_FILENAME)
  if (!payload) {
    try {
      unlinkSync(target)
      return { action: "removed", path: target }
    } catch (err) {
      if (err?.code === "ENOENT") return { action: "absent", path: target }
      throw err
    }
  }

  try {
    const current = JSON.parse(readFileSync(target, "utf8").replace(/^\uFEFF/, ""))
    if (JSON.stringify(comparableSyncProjection(current)) === JSON.stringify(comparableSyncProjection(payload))) {
      return { action: "unchanged", path: target }
    }
  } catch {
    // Missing or unreadable existing sync file; rewrite cleanly.
  }

  mkdirSync(dataDir, { recursive: true })
  const temp = join(dataDir, `${SYNC_FILENAME}.tmp-${process.pid}-${Math.random().toString(16).slice(2, 10)}`)
  const serialized = JSON.stringify(payload, null, 2) + "\n"
  writeFileSync(temp, serialized, "utf8")
  try {
    renameSync(temp, target)
  } catch (err) {
    try {
      writeFileSync(target, serialized, "utf8")
    } finally {
      try { unlinkSync(temp) } catch {}
    }
    if (err?.code && err.code !== "EPERM" && err.code !== "EACCES" && err.code !== "EXDEV") {
      throw err
    }
  }
  return { action: "written", path: target }
}

export function findChrixExecutable({ env = process.env, existsSync = defaultExistsSync } = {}) {
  const candidates = []
  if (typeof env.CHRIX_EXE === "string" && env.CHRIX_EXE.trim()) {
    candidates.push(env.CHRIX_EXE.trim())
  }
  if (typeof env.CHRIX_RUNTIME === "string" && env.CHRIX_RUNTIME.trim()) {
    const rt = env.CHRIX_RUNTIME.trim()
    candidates.push(join(rt, "chrix.exe"))
    candidates.push(join(rt, "..", "chrix.exe"))
  }
  const pathEnv = env.PATH || env.Path || ""
  for (const segment of pathEnv.split(process.platform === "win32" ? ";" : ":")) {
    const dir = segment.trim().replace(/^"|"$/g, "")
    if (!dir) continue
    candidates.push(join(dir, "chrix.exe"))
  }
  if (env.LOCALAPPDATA) {
    candidates.push(join(env.LOCALAPPDATA, "Chrix", "runtime", "chrix.exe"))
    candidates.push(join(env.LOCALAPPDATA, "Chrix", "chrix.exe"))
  }
  if (env.USERPROFILE) {
    candidates.push(join(env.USERPROFILE, ".local", "bin", "chrix.exe"))
  }

  const seen = new Set()
  for (const candidate of candidates) {
    const key = candidate.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    try {
      if (existsSync(candidate)) return candidate
    } catch {}
  }
  return null
}

export function listRunningNetworkedChrixEnvs(chrixExe, { execFileSync = defaultExecFileSync, env = process.env } = {}) {
  if (!chrixExe) return []
  let stdout = ""
  try {
    stdout = execFileSync(chrixExe, ["list"], {
      encoding: "utf8",
      timeout: 5000,
      windowsHide: true,
      env
    })
  } catch {
    return []
  }

  let parsed
  try {
    parsed = JSON.parse(stdout)
  } catch {
    return []
  }
  if (!Array.isArray(parsed)) return []

  const names = []
  for (const item of parsed) {
    if (!item || typeof item !== "object") continue
    const rawName = item.name ?? item.Name
    const rawState = item.state ?? item.State
    const rawNetwork = item.network ?? item.Network
    const name = typeof rawName === "string" ? rawName.trim() : ""
    const state = typeof rawState === "string" ? rawState.trim().toLowerCase() : ""
    if (!name || state !== "running-or-locked") continue
    if (rawNetwork === false) continue
    names.push(name)
  }
  return names
}

export function buildGuestMergeScript() {
  return [
    "import json, os, pwd, sys, tempfile",
    "sync = json.loads(sys.stdin.read())",
    "ep = sync.get('endpoint') or {}",
    "if not isinstance(ep, dict) or str(ep.get('providerName', '')).strip().lower() != 'magpie':",
    "    sys.exit(0)",
    "targets = []",
    "for p in pwd.getpwall():",
    "    if p.pw_uid >= 1000 and p.pw_name != 'nobody' and p.pw_dir.startswith('/home/') and os.path.isdir(p.pw_dir):",
    "        targets.append((p.pw_dir, p.pw_uid, p.pw_gid))",
    "if os.path.isdir('/root/.local/share/FuFuCode') or not targets:",
    "    targets.append(('/root', 0, 0))",
    "for home_dir, uid, gid in targets:",
    "    cur_dir = home_dir",
    "    for seg, mode in (('.local', 0o755), ('share', 0o755), ('FuFuCode', 0o700)):",
    "        cur_dir = os.path.join(cur_dir, seg)",
    "        if not os.path.isdir(cur_dir):",
    "            os.makedirs(cur_dir, mode=mode, exist_ok=True)",
    "            try: os.chown(cur_dir, uid, gid)",
    "            except OSError: pass",
    "            try: os.chmod(cur_dir, mode)",
    "            except OSError: pass",
    "        elif uid != 0 and os.stat(cur_dir).st_uid == 0:",
    "            try: os.chown(cur_dir, uid, gid)",
    "            except OSError: pass",
    "    data_dir = cur_dir",
    "    settings_path = os.path.join(data_dir, 'settings.json')",
    "    cur = {}",
    "    if os.path.exists(settings_path):",
    "        try:",
    "            with open(settings_path, 'r', encoding='utf-8') as f:",
    "                loaded = json.load(f)",
    "                if isinstance(loaded, dict): cur = loaded",
    "        except Exception:",
    "            continue",
    "    cur_ep = cur.get('endpoint')",
    "    if isinstance(cur_ep, dict):",
    "        cur_prov = str(cur_ep.get('providerName') or '').strip()",
    "        if cur_prov and cur_prov.lower() != 'magpie':",
    "            continue",
    "        next_ep = dict(cur_ep)",
    "    else:",
    "        next_ep = {}",
    "    before = json.dumps(cur, sort_keys=True)",
    "    cur['version'] = max(1, int(cur.get('version') or 1))",
    "    next_ep['providerName'] = 'Magpie'",
    "    next_ep['baseUrl'] = ep['baseUrl']",
    "    next_ep['apiKeyEnvironmentVariable'] = ep.get('apiKeyEnvironmentVariable') or 'MAGPIE_API_KEY'",
    "    next_ep['models'] = ep.get('models') or []",
    "    next_ep['api'] = ep.get('api') or 'openai-completions'",
    "    cur['endpoint'] = next_ep",
    "    if sync.get('thinkingLevel'):",
    "        cur['thinkingLevel'] = sync['thinkingLevel']",
    "    if json.dumps(cur, sort_keys=True) == before:",
    "        continue",
    "    fd, tmp = tempfile.mkstemp(prefix='.settings.', suffix='.tmp', dir=data_dir)",
    "    try:",
    "        os.fchmod(fd, 0o600)",
    "        with os.fdopen(fd, 'w', encoding='utf-8') as f:",
    "            json.dump(cur, f, ensure_ascii=False, indent=2)",
    "            f.write('\\n')",
    "        try: os.chown(tmp, uid, gid)",
    "        except OSError: pass",
    "        os.replace(tmp, settings_path)",
    "    except Exception:",
    "        try: os.unlink(tmp)",
    "        except OSError: pass"
  ].join("\n")
}

export function pushSyncToRunningChrixEnvs(
  payload,
  { chrixExe, execFileSync = defaultExecFileSync, env = process.env, log = null } = {}
) {
  if (!payload || !chrixExe) return { pushed: [], skipped: [] }
  const envs = listRunningNetworkedChrixEnvs(chrixExe, { execFileSync, env })
  if (envs.length === 0) return { pushed: [], skipped: [] }

  const script = buildGuestMergeScript()
  const stdinJson = JSON.stringify(payload)
  const pushed = []
  const skipped = []

  for (const name of envs) {
    try {
      execFileSync(
        chrixExe,
        ["run", name, "--stdin", "--timeout", "10", "--", "python3", "-c", script],
        {
          input: stdinJson,
          encoding: "utf8",
          timeout: 12000,
          windowsHide: true,
          env
        }
      )
      pushed.push(name)
    } catch (err) {
      skipped.push({ name, reason: err?.message || "exec-failed" })
      if (typeof log === "function") {
        log("debug", `Chrix live sync skipped for '${name}': ${err?.message || "unreachable"}`)
      }
    }
  }
  return { pushed, skipped }
}

export function resolveHostDataDir(env = process.env) {
  if (typeof env.FUFUCODE_DATA_ROOT === "string" && env.FUFUCODE_DATA_ROOT.trim()) {
    return env.FUFUCODE_DATA_ROOT.trim()
  }
  if (typeof env.LOCALAPPDATA === "string" && env.LOCALAPPDATA.trim()) {
    return join(env.LOCALAPPDATA.trim(), "FuFuCode")
  }
  return null
}

export function syncOnce({
  dataDir,
  env = process.env,
  log = null,
  execFileSync = defaultExecFileSync,
  existsSync = defaultExistsSync,
  chrixExe = undefined,
  now = undefined
} = {}) {
  const resolvedDir = dataDir || resolveHostDataDir(env)
  if (!resolvedDir) return { status: "no-data-dir", pushed: [] }

  const settingsPath = join(resolvedDir, "settings.json")
  let hostSettings = null
  try {
    hostSettings = JSON.parse(readFileSync(settingsPath, "utf8").replace(/^\uFEFF/, ""))
  } catch (err) {
    if (err?.code === "ENOENT") {
      const fileResult = writeChrixSyncFile(resolvedDir, null)
      return { status: "no-settings", file: fileResult, pushed: [] }
    }
    if (typeof log === "function") {
      log("warn", `Failed to read FuFuCode settings.json for Chrix sync: ${err?.message || err}`)
    }
    return { status: "read-error", pushed: [] }
  }

  const payload = buildChrixSyncPayload(hostSettings, now ? { now } : undefined)
  const fileResult = writeChrixSyncFile(resolvedDir, payload)
  if (!payload) {
    return { status: "disconnected", file: fileResult, pushed: [] }
  }

  const resolvedChrix = chrixExe !== undefined ? chrixExe : findChrixExecutable({ env, existsSync })
  const pushResult = resolvedChrix
    ? pushSyncToRunningChrixEnvs(payload, { chrixExe: resolvedChrix, execFileSync, env, log })
    : { pushed: [], skipped: [] }

  if (typeof log === "function" && (fileResult.action === "written" || pushResult.pushed.length > 0)) {
    log(
      "info",
      `Chrix Magpie sync (${fileResult.action}): ${payload.endpoint.baseUrl} (${payload.endpoint.models.length} models, live pushed: ${pushResult.pushed.length})`
    )
  }

  return { status: "synced", file: fileResult, payload, ...pushResult }
}

export function startChrixSyncWatcher({
  dataDir = undefined,
  env = process.env,
  log = null,
  signal = undefined,
  debounceMs = 250,
  pollIntervalMs = 30000,
  execFileSync = defaultExecFileSync,
  existsSync = defaultExistsSync,
  chrixExe = undefined
} = {}) {
  if (signal?.aborted) {
    return { close: () => {}, syncOnce: () => null }
  }
  const resolvedDir = dataDir || resolveHostDataDir(env)
  let closed = false
  let watcher = null
  let debounceTimer = null
  let pollTimer = null

  const runSync = () => {
    if (closed) return null
    try {
      return syncOnce({ dataDir: resolvedDir, env, log, execFileSync, existsSync, chrixExe })
    } catch (err) {
      if (typeof log === "function") {
        log("warn", `Chrix Magpie sync error: ${err?.message || err}`)
      }
      return null
    }
  }

  const scheduleSync = () => {
    if (closed) return
    if (debounceTimer) clearTimeout(debounceTimer)
    debounceTimer = setTimeout(() => {
      debounceTimer = null
      runSync()
    }, debounceMs)
    if (typeof debounceTimer.unref === "function") debounceTimer.unref()
  }

  const attachWatch = () => {
    if (closed || watcher || !resolvedDir) return
    try {
      if (!existsSync(resolvedDir)) return
      watcher = watch(resolvedDir, (_eventType, filename) => {
        if (!filename || String(filename).toLowerCase() === "settings.json") {
          scheduleSync()
        }
      })
      watcher.on("error", () => {
        try { watcher?.close() } catch {}
        watcher = null
      })
    } catch {
      watcher = null
    }
  }

  runSync()
  attachWatch()

  if (pollIntervalMs > 0) {
    pollTimer = setInterval(() => {
      if (!watcher) attachWatch()
      runSync()
    }, pollIntervalMs)
    if (typeof pollTimer.unref === "function") pollTimer.unref()
  }

  const close = () => {
    if (closed) return
    closed = true
    if (debounceTimer) {
      clearTimeout(debounceTimer)
      debounceTimer = null
    }
    if (pollTimer) {
      clearInterval(pollTimer)
      pollTimer = null
    }
    if (watcher) {
      try { watcher.close() } catch {}
      watcher = null
    }
  }

  if (signal) {
    if (signal.aborted) {
      close()
    } else {
      signal.addEventListener("abort", close, { once: true })
    }
  }

  return { close, syncOnce: runSync }
}
