import { describe, expect, it } from "bun:test";
import { isReverseCapableHost, pickReverseHost, reverseHostKey } from "../src/background/reverse-host";
import type { RelayHostEndpoint } from "../src/shared/protocol";

const makeHost = (patch: Partial<RelayHostEndpoint>): RelayHostEndpoint => ({
  id: "h1",
  hostType: "host",
  label: "Host",
  url: "http://127.0.0.1:54321",
  token: "tok-1",
  capabilities: ["remote", "reverse-browser"],
  ...patch
});

describe("reverse browser host selection", () => {
  it("never picks native:local even when selectedHostId points to native:local", () => {
    const nativeOnly = makeHost({ id: "native:local", hostType: "native", url: "native://sh.fufucode.browser", token: "" });
    const daemonHost = makeHost({ id: "host-100-54321", hostType: "host", url: "http://127.0.0.1:54321", token: "tok-a" });

    expect(isReverseCapableHost(nativeOnly)).toBe(false);
    expect(isReverseCapableHost(daemonHost)).toBe(true);
    expect(pickReverseHost([nativeOnly], "native:local")).toBeNull();
    expect(pickReverseHost([nativeOnly, daemonHost], "native:local")?.id).toBe("host-100-54321");
  });

  it("prefers FumoHost gateway over legacy app/fui/remote endpoints when no valid preference", () => {
    const remote = makeHost({ id: "remote:1", hostType: "remote", url: "http://10.0.0.2:54321", token: "r" });
    const app = makeHost({ id: "app:1", hostType: "app", url: "http://127.0.0.1:54322", token: "a" });
    const daemon = makeHost({ id: "host-200-54321", hostType: "host", url: "http://127.0.0.1:54321", token: "h" });

    expect(pickReverseHost([remote, app, daemon])?.id).toBe("host-200-54321");
    expect(pickReverseHost([remote, app, daemon], "remote:1")?.id).toBe("remote:1");
  });

  it("changes reverseHostKey when FumoHost rotates token or port on restart", () => {
    const oldHost = makeHost({ id: "host-1-54321", token: "tok-old" });
    const rotatedToken = makeHost({ id: "host-1-54321", token: "tok-new" });
    const rotatedPort = makeHost({ id: "host-1-54321", url: "http://127.0.0.1:54399", token: "tok-old" });

    expect(reverseHostKey(oldHost)).not.toBe(reverseHostKey(rotatedToken));
    expect(reverseHostKey(oldHost)).not.toBe(reverseHostKey(rotatedPort));
  });
});
