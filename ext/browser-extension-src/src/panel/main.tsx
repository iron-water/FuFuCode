import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import { App } from "../../../../src/web/src/App";
import type { WebHost, WebPlatform } from "../../../../src/web/src/platform";
import { DevToolsView, SettingsModal, TeachModal } from "./Panels";
import { createRpcProxy } from "../shared/rpc";
import type { BackgroundRpc } from "../background/main";

const rpc = createRpcProxy<BackgroundRpc>();
const platform: WebPlatform = {
  rpc, SettingsModal, TeachModal,
  async initPanel() {
    // Side panels have no sender.tab. Resolve the window before claiming any pending captures.
    const win = await chrome.windows?.getCurrent().catch(() => undefined);
    return rpc.initPanel(true, win?.id);
  },
  subscribe(listener) {
    const port = chrome.runtime.connect({ name: "fufucode-panel" });
    port.onMessage.addListener(listener);
    const focus = () => {
      if (document.hidden) return;
      void chrome.windows?.getCurrent().then(win => {
        if (!document.hidden) port.postMessage({ t: "panel:focus", windowId: win.id });
      }).catch(() => {});
    };
    focus();
    window.addEventListener("focus", focus);
    document.addEventListener("visibilitychange", focus);
    return () => {
      window.removeEventListener("focus", focus);
      document.removeEventListener("visibilitychange", focus);
      port.disconnect();
    };
  }
};

function StandaloneOptions() {
  const [state, setState] = useState<{ hosts: WebHost[]; ok: boolean; err: string | null; dom: string[] }>({ hosts: [], ok: false, err: null, dom: [] });
  const load = () => rpc.initPanel(false).then((r) => setState({ hosts: r.hosts, ok: r.nativeConnected, err: r.nativeError, dom: r.customSensitiveDomains }));
  useEffect(() => { void load(); }, []);
  return <SettingsModal open hosts={state.hosts} nativeConnected={state.ok} nativeError={state.err} sensitiveDomains={state.dom} onReload={load} onClose={() => window.close()} />;
}

const mode = document.body.dataset.mode;
render(mode === "devtools" ? <DevToolsView /> : mode === "options" ? <StandaloneOptions /> : <App {...platform} />, document.getElementById("root")!);
