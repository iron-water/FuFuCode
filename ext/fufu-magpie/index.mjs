import { startChrixSyncWatcher } from "./chrix-sync.mjs"

const makeLogger = (input) => {
  const appLog = input?.client?.app?.log
  if (typeof appLog !== "function") return null
  return (level, message) => {
    try {
      const result = appLog({
        body: { service: "fufu-magpie", level, message }
      })
      if (result && typeof result.catch === "function") result.catch(() => {})
    } catch {}
  }
}

let activeWatcher = null

// Official Magpie companion runtime for an agent plugin:
// - Keeps fufucode.agent.js pure for moejs.
// - Returns {} (no provider hooks) so this package remains strictly an Agent plugin.
// - Projects %LOCALAPPDATA%\FuFuCode\settings.json -> chrix-magpie-sync.json
//   (loopback rewritten to host.chrix.internal, zero secrets) and live-pushes to
//   reachable running Chrix Linux environments.
export default {
  id: "fufu-magpie",
  server: async (input, options = {}) => {
    if (process.platform === "win32") {
      if (activeWatcher) {
        try { activeWatcher.close() } catch {}
        activeWatcher = null
      }
      activeWatcher = startChrixSyncWatcher({
        log: makeLogger(input),
        signal: options?.signal
      })
    }
    return {}
  }
}
