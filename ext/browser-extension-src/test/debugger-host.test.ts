import { expect, it } from "bun:test";
import { adoptOrphanDebuggers, detachDebugger, isDebuggerAttached } from "../src/background/debugger-host";

it("adopts only debugging sessions still owned by this extension after a worker restart", async () => {
  const old = globalThis.chrome;
  const calls: string[] = [];
  const mock = {
    debugger: {
      getTargets: async () => [{ tabId: 41, attached: true }, { tabId: 42, attached: true }, { tabId: 43, attached: false }],
      sendCommand: async ({ tabId }: { tabId: number }, method: string) => {
        calls.push(`${tabId}:${method}`);
        if (tabId === 41) throw new Error("Debugger is not attached to the tab");
      },
      detach: async () => {}
    }
  };
  globalThis.chrome = mock as unknown as typeof chrome;
  try {
    expect(await adoptOrphanDebuggers()).toEqual([42]);
    expect(isDebuggerAttached(41)).toBe(false);
    expect(isDebuggerAttached(42)).toBe(true);
    expect(calls.filter(c => !c.startsWith("42:"))).toEqual(["41:Target.getTargetInfo"]);
    expect(calls).toContain("42:Runtime.enable");
  } finally {
    await detachDebugger(42);
    globalThis.chrome = old;
  }
});
