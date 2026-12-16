import assert from "node:assert/strict"
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

import { _internal, agent, connect } from "../fufucode.agent.js"
import * as runtimeEntry from "../index.mjs"
import {
  CHRIX_HOST_GATEWAY,
  SYNC_FILENAME,
  buildChrixSyncPayload,
  findChrixExecutable,
  listRunningNetworkedChrixEnvs,
  mergeGuestSettings,
  pushSyncToRunningChrixEnvs,
  rewriteLoopbackForChrix,
  startChrixSyncWatcher,
  syncOnce,
  writeChrixSyncFile
} from "../chrix-sync.mjs"

const root = dirname(dirname(fileURLToPath(import.meta.url)))

test("package declares the unified fufu-magpie connect-only agent plugin, companion runtime, icon, and files", () => {
  const manifest = JSON.parse(readFileSync(join(root, "package.json"), "utf8"))
  assert.equal(manifest.name, "fufu-magpie")
  assert.equal(manifest.version, "0.4.0")
  assert.equal(manifest.type, "module")
  assert.equal(manifest.main, "./index.mjs")
  assert.equal(manifest.exports, undefined)
  assert.deepEqual(manifest.files, ["fufucode.agent.js", "index.mjs", "chrix-sync.mjs", "README.md", "LICENSE"])
  assert.equal(manifest.magpie?.agent, "./fufucode.agent.js")
  assert.equal(manifest.magpie?.icon, agent.icon)
  assert.equal(manifest.repository?.url, "git+https://github.com/iron-water/fufu-magpie.git")
})

test("companion runtime entry exports only OpenCode v1 default { id, server } with no provider hooks", async () => {
  assert.deepEqual(Object.keys(runtimeEntry), ["default"])
  assert.equal(runtimeEntry.default.id, "fufu-magpie")
  assert.equal(typeof runtimeEntry.default.server, "function")
  const controller = new AbortController()
  controller.abort()
  const hooks = await runtimeEntry.default.server({}, { signal: controller.signal })
  assert.deepEqual(hooks, {})
})

test("agent and manifest expose a valid inline JPEG data URI icon within Magpie limits", () => {
  assert.equal(typeof agent.icon, "string")
  assert.ok(agent.icon.startsWith("data:image/jpeg;base64,"))
  const raw = Buffer.from(agent.icon.slice("data:image/jpeg;base64,".length), "base64")
  assert.ok(raw.length > 1000 && raw.length < 1024 * 1024)
  assert.equal(raw[0], 0xff)
  assert.equal(raw[1], 0xd8)
  assert.equal(raw[2], 0xff)
})

test("agent metadata configures connect-only wiring over FuFuCode shared settings", () => {
  assert.equal(agent.id, "fufucode")
  assert.equal(agent.name, "FuFuCode")
  assert.deepEqual(agent.aliases, ["fui", "fufu", "fumo", "fufucode-app"])
  assert.equal(agent.bin, "fufucode")
  assert.equal(agent.dir, "$LOCALAPPDATA/FuFuCode")
  assert.equal(agent.config, "$LOCALAPPDATA/FuFuCode/settings.json")
  assert.equal(agent.format, "json")
  assert.equal(agent.model, undefined)
  assert.equal(agent.startup, undefined)
  assert.equal(agent.launch, undefined)
  assert.deepEqual(agent.ua, ["fufucode", "fui", "fumo"])
  assert.equal(agent.settings.length, 1)
  assert.equal(agent.settings[0].key, "thinking")
  assert.equal(agent.settings[0].path, "thinkingLevel")
  assert.equal(agent.settings[0].type, "choice")
  assert.equal(agent.settings[0].default, "off")
  assert.deepEqual(
    agent.settings[0].options.map((o) => o.value),
    ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"]
  )
  assert.deepEqual(
    agent.settings[0].options.find((o) => o.value === "persistent")?.labels,
    { zh: "持续", "zh-TW": "持續" }
  )
})

test("connect writes the Magpie gateway endpoint and model list without locking modelId or selectedModel", () => {
  const patch = connect({
    gateway: {
      url: "http://127.0.0.1:3425",
      v1: "http://127.0.0.1:3425/v1",
      key: "magpie-fufucode"
    },
    models: [
      { id: "anthropic/claude-sonnet-4-6" },
      { id: "openai/gpt-5.4" },
      { id: "group/auto-fast" }
    ]
  })

  assert.deepEqual(patch, {
    version: 1,
    "endpoint.providerName": "Magpie",
    "endpoint.baseUrl": "http://127.0.0.1:3425/v1",
    "endpoint.apiKeyEnvironmentVariable": "MAGPIE_API_KEY",
    "endpoint.models": [
      "anthropic/claude-sonnet-4-6",
      "openai/gpt-5.4",
      "group/auto-fast"
    ],
    "endpoint.api": "openai-completions"
  })
  assert.equal("selectedModel" in patch, false)
  assert.equal("endpoint" in patch, false)
  assert.equal("endpoint.modelId" in patch, false)
  assert.equal(JSON.stringify(patch).includes("magpie-fufucode"), false)
})

test("connect preserves model order, trims values, and removes duplicates or blanks", () => {
  const patch = connect({
    gateway: { v1: " http://127.0.0.1:3425/v1 " },
    models: [
      { id: "first/model" },
      { id: " first/model " },
      { id: "   " },
      null,
      { id: "second/model" }
    ]
  })

  assert.equal(patch["endpoint.baseUrl"], "http://127.0.0.1:3425/v1")
  assert.deepEqual(patch["endpoint.models"], [
    "first/model",
    "second/model"
  ])
})

test("connect rejects missing gateway.v1 or empty model catalog", () => {
  assert.throws(
    () => connect({ gateway: {}, models: [{ id: "a/b" }] }),
    /gateway\.v1/
  )
  assert.throws(
    () => connect({ gateway: { v1: "http://127.0.0.1:3425/v1" }, models: [] }),
    /any models/
  )
  assert.throws(
    () => connect({ gateway: { v1: "http://127.0.0.1:3425/v1" }, models: [{ id: "   " }] }),
    /any models/
  )
})

test("internal helper is pure and tolerates missing model lists", () => {
  assert.deepEqual(_internal.uniqueModelIds(null), [])
  assert.deepEqual(_internal.uniqueModelIds(undefined), [])
  assert.deepEqual(_internal.uniqueModelIds([{ id: " a/b " }, { id: "a/b" }, { id: "c/d" }]), ["a/b", "c/d"])
})

test("rewriteLoopbackForChrix rewrites loopback gateways to host.chrix.internal and preserves remote URLs", () => {
  assert.equal(rewriteLoopbackForChrix("http://127.0.0.1:3425/v1"), `http://${CHRIX_HOST_GATEWAY}:3425/v1`)
  assert.equal(rewriteLoopbackForChrix("http://localhost:3425/v1/"), `http://${CHRIX_HOST_GATEWAY}:3425/v1`)
  assert.equal(rewriteLoopbackForChrix("http://[::1]:4000/v1"), `http://${CHRIX_HOST_GATEWAY}:4000/v1`)
  assert.equal(rewriteLoopbackForChrix("https://magpie.example.com/v1/"), "https://magpie.example.com/v1")
  assert.equal(rewriteLoopbackForChrix("http://user:pass@127.0.0.1:3425/v1"), null)
  assert.equal(rewriteLoopbackForChrix("file:///tmp/x"), null)
})

test("buildChrixSyncPayload projects sanitized Magpie settings and ignores non-Magpie endpoints", () => {
  const payload = buildChrixSyncPayload(
    {
      version: 1,
      selectedModel: "openai/gpt-5.4",
      thinkingLevel: "high",
      proxyUrl: "http://127.0.0.1:2081",
      endpoint: {
        providerName: "Magpie",
        baseUrl: "http://127.0.0.1:3425/v1",
        modelId: "openai/gpt-5.4",
        apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
        models: ["openai/gpt-5.4", "openai/gpt-5.4", "anthropic/claude-sonnet-4-6"],
        api: "openai-completions"
      }
    },
    { now: () => "2026-12-16T00:00:00.000Z" }
  )

  assert.deepEqual(payload, {
    schemaVersion: 1,
    updatedAtUtc: "2026-12-16T00:00:00.000Z",
    endpoint: {
      providerName: "Magpie",
      baseUrl: "http://host.chrix.internal:3425/v1",
      apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
      models: ["openai/gpt-5.4", "anthropic/claude-sonnet-4-6"],
      api: "openai-completions"
    },
    thinkingLevel: "high"
  })
  assert.equal("selectedModel" in payload, false)
  assert.equal("modelId" in payload.endpoint, false)
  assert.equal("proxyUrl" in payload, false)

  assert.equal(
    buildChrixSyncPayload({
      endpoint: { providerName: "openai", baseUrl: "https://api.openai.com/v1", models: ["gpt-5"] }
    }),
    null
  )
  assert.equal(buildChrixSyncPayload({}), null)
})

test("mergeGuestSettings preserves guest model selection and refuses to clobber non-Magpie endpoints", () => {
  const sync = buildChrixSyncPayload({
    thinkingLevel: "medium",
    endpoint: {
      providerName: "Magpie",
      baseUrl: "http://127.0.0.1:3425/v1",
      models: ["a/m1", "b/m2"]
    }
  })

  const first = mergeGuestSettings(
    {
      version: 1,
      selectedModel: "b/m2",
      theme: "dark",
      endpoint: { providerName: "Magpie", baseUrl: "http://host.chrix.internal:3425/v1", modelId: "b/m2", models: ["a/m1"] }
    },
    sync
  )
  assert.equal(first.changed, true)
  assert.equal(first.settings.selectedModel, "b/m2")
  assert.equal(first.settings.theme, "dark")
  assert.equal(first.settings.endpoint.modelId, "b/m2")
  assert.deepEqual(first.settings.endpoint.models, ["a/m1", "b/m2"])
  assert.equal(first.settings.thinkingLevel, "medium")

  const second = mergeGuestSettings(first.settings, sync)
  assert.equal(second.changed, false)

  const customGuest = {
    version: 1,
    selectedModel: "claude-sonnet",
    endpoint: { providerName: "anthropic", baseUrl: "https://api.anthropic.com/v1", modelId: "claude-sonnet" }
  }
  const protectedResult = mergeGuestSettings(customGuest, sync)
  assert.equal(protectedResult.changed, false)
  assert.equal(protectedResult.skippedReason, "non-magpie-endpoint")
  assert.deepEqual(protectedResult.settings, customGuest)
})

test("syncOnce, writeChrixSyncFile, and startChrixSyncWatcher write, keep idempotent, and remove on disconnect", async () => {
  const dir = mkdtempSync(join(tmpdir(), "fufu-magpie-chrix-"))
  const settingsPath = join(dir, "settings.json")
  const syncPath = join(dir, SYNC_FILENAME)
  try {
    writeFileSync(
      settingsPath,
      JSON.stringify({
        version: 1,
        selectedModel: "auto/model",
        thinkingLevel: "high",
        endpoint: {
          providerName: "Magpie",
          baseUrl: "http://127.0.0.1:3425/v1",
          models: ["auto/model", "fast/model"],
          apiKeyEnvironmentVariable: "MAGPIE_API_KEY",
          api: "openai-completions"
        }
      }),
      "utf8"
    )

    const res1 = syncOnce({ dataDir: dir, chrixExe: null })
    assert.equal(res1.status, "synced")
    assert.equal(res1.file.action, "written")
    assert.equal(existsSync(syncPath), true)
    const written = JSON.parse(readFileSync(syncPath, "utf8"))
    assert.equal(written.endpoint.baseUrl, "http://host.chrix.internal:3425/v1")
    assert.deepEqual(written.endpoint.models, ["auto/model", "fast/model"])
    assert.equal("selectedModel" in written, false)

    const res2 = syncOnce({ dataDir: dir, chrixExe: null })
    assert.equal(res2.file.action, "unchanged")

    // Disconnecting from Magpie removes stale projection.
    writeFileSync(
      settingsPath,
      JSON.stringify({
        version: 1,
        endpoint: { providerName: "openai", baseUrl: "https://api.openai.com/v1", models: ["gpt-5"] }
      }),
      "utf8"
    )
    const res3 = syncOnce({ dataDir: dir, chrixExe: null })
    assert.equal(res3.status, "disconnected")
    assert.equal(res3.file.action, "removed")
    assert.equal(existsSync(syncPath), false)

    // Watcher reacts to updates and cleans up on AbortSignal.
    const ac = new AbortController()
    const watcher = startChrixSyncWatcher({
      dataDir: dir,
      chrixExe: null,
      debounceMs: 40,
      pollIntervalMs: 0,
      signal: ac.signal
    })
    writeFileSync(
      settingsPath,
      JSON.stringify({
        version: 1,
        endpoint: { providerName: "Magpie", baseUrl: "http://localhost:3425/v1", models: ["watched/model"] }
      }),
      "utf8"
    )
    // Trigger deterministic sync and verify cleanup works cleanly.
    watcher.syncOnce()
    assert.equal(existsSync(syncPath), true)
    assert.deepEqual(JSON.parse(readFileSync(syncPath, "utf8")).endpoint.models, ["watched/model"])
    ac.abort()
    assert.equal(writeChrixSyncFile(dir, null).action, "removed")
  } finally {
    rmSync(dir, { recursive: true, force: true })
  }
})

test("pushSyncToRunningChrixEnvs targets only running networked VMs and tolerates inaccessible VMs", () => {
  const calls = []
  const fakeExec = (exe, args, opts) => {
    calls.push({ exe, args, input: opts?.input })
    if (args[0] === "list") {
      return JSON.stringify([
        { Name: "stopped-vm", state: "stopped", Network: true },
        { Name: "offline-vm", state: "running-or-locked", Network: false },
        { Name: "elevated-vm", state: "running-or-locked", Network: true },
        { Name: "live-vm", state: "running-or-locked", Network: true }
      ])
    }
    if (args[0] === "run" && args[1] === "elevated-vm") {
      throw new Error("Access to the path is denied.")
    }
    return ""
  }

  const envs = listRunningNetworkedChrixEnvs("C:\\fake\\chrix.exe", { execFileSync: fakeExec })
  assert.deepEqual(envs, ["elevated-vm", "live-vm"])

  const payload = buildChrixSyncPayload({
    endpoint: { providerName: "Magpie", baseUrl: "http://127.0.0.1:3425/v1", models: ["m1"] }
  })
  const result = pushSyncToRunningChrixEnvs(payload, {
    chrixExe: "C:\\fake\\chrix.exe",
    execFileSync: fakeExec
  })
  assert.deepEqual(result.pushed, ["live-vm"])
  assert.equal(result.skipped.length, 1)
  assert.equal(result.skipped[0].name, "elevated-vm")
  const liveRun = calls.find((c) => c.args[0] === "run" && c.args[1] === "live-vm")
  assert.ok(liveRun)
  assert.equal(JSON.parse(liveRun.input).endpoint.baseUrl, "http://host.chrix.internal:3425/v1")
})

test("findChrixExecutable prefers CHRIX_EXE and falls back to LOCALAPPDATA runtime", () => {
  const hit = findChrixExecutable({
    env: { CHRIX_EXE: "C:\\custom\\chrix.exe", LOCALAPPDATA: "C:\\Users\\test\\AppData\\Local" },
    existsSync: (p) => p === "C:\\custom\\chrix.exe"
  })
  assert.equal(hit, "C:\\custom\\chrix.exe")

  const fallback = findChrixExecutable({
    env: { LOCALAPPDATA: "C:\\Users\\test\\AppData\\Local", PATH: "" },
    existsSync: (p) => p.endsWith("Chrix\\runtime\\chrix.exe") || p.endsWith("Chrix/runtime/chrix.exe")
  })
  assert.ok(fallback && fallback.includes("runtime"))
})
