// Opt-in integration test. See src/web/README.md for the two Release builds.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as sleep } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const mv3 = fileURLToPath(new URL("../../browser-extension-mv3/", import.meta.url));
const browserPath = process.env.CHROME_PATH ?? [process.env["ProgramFiles(x86)"], process.env.ProgramFiles]
  .filter(Boolean).map(dir => path.join(dir, "Microsoft/Edge/Application/msedge.exe")).find(file => fs.existsSync(file));
assert(browserPath && fs.existsSync(browserPath), "Set CHROME_PATH to a browser supporting unpacked MV3 extensions");
assert(process.argv[2], "Usage: node test/real-browser.mjs <artifacts-path> [--local-restart]");
const release = project => path.resolve(process.argv[2], "bin", project, "release");
const localRestart = process.argv.includes("--local-restart");
const cli = path.join(release("FuFuCode.Cli"), "FuFuCode.Cli.dll");
const dll = path.join(release("FuFuCode.Host.Tests"), "FuFuCode.Host.Tests.dll");
const plugin = release("FuFuCode.Extensions.BrowserUse");
if (localRestart) fs.accessSync(cli);
for (const file of [dll, path.join(plugin, "FuFuCode.Extensions.BrowserUse.dll"), path.join(mv3, "panel.js")]) fs.accessSync(file);
const work = fs.mkdtempSync(path.join(os.tmpdir(), "fufucode-mv3-"));
const profile = path.join(work, "profile"), ext = path.join(work, "extension");
const env = { ...process.env, FUFUCODE_DATA_ROOT: path.join(work, "data") };
const host = spawn("dotnet", [dll, "--browser-fixture", plugin], { env, stdio: ["pipe", "pipe", "inherit"] });
const lines = createInterface({ input: host.stdout })[Symbol.asyncIterator]();
const server = http.createServer((req, res) => {
  res.setHeader("Content-Type", "text/html; charset=utf-8");
  if (req.url !== "/fixture") return res.end("<title>Other page</title><main>OTHER_PAGE_MARKER</main>");
  res.end(`<!doctype html><title>Local fixture</title><main><h1>PAGE_ONLY_MARKER</h1>
    <p id="chosen">ELEMENT_MARKER</p><p id="piece">SELECTION_MARKER</p>
    <button type="button" id="count" onclick="this.textContent=Number(this.textContent)+1">0</button>
    <p>${"This is a synthetic test page. ".repeat(8)}</p></main>`);
});
let browser, socket, sequence = 0;
const pending = new Map();

async function wait(test, label, ms = 12000) {
  let error;
  for (const end = Date.now() + ms; Date.now() < end; await sleep(100)) {
    try { const result = await test(); if (result) return result; }
    catch (e) { error = e; }
  }
  throw new Error(`Timeout waiting for ${label}`, { cause: error });
}

// Commands are serialized over stdio. The pairing code stays inside this test process.
async function command(op, params = {}) {
  if (op) host.stdin.write(JSON.stringify({ op, ...params }) + "\n");
  for (;;) {
    const { value, done } = await lines.next();
    if (done) throw new Error("Host fixture terminated");
    if (value.startsWith("E2E ")) return JSON.parse(value.slice(4));
  }
}

function cdp(method, params = {}, sessionId) {
  const id = ++sequence;
  const promise = new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
  socket.send(JSON.stringify({ id, method, params, sessionId }));
  return promise;
}

async function attach(targetId) {
  const { sessionId } = await cdp("Target.attachToTarget", { targetId, flatten: true });
  const run = (method, params) => cdp(method, params, sessionId);
  const evaluate = async expression => {
    const { result, exceptionDetails } = await run("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
    if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text);
    return result.value;
  };
  return { run, evaluate, targetId, detach: () => cdp("Target.detachFromTarget", { sessionId }) };
}

async function findTarget(url) {
  const target = await wait(async () => (await cdp("Target.getTargets")).targetInfos.find(t => t.url === url), url);
  return attach(target.targetId);
}

// Only the optional restart test replaces Chrome's OS port. The data comes from the actual CLI's
// listHosts response, stays in memory, and never travels over the test page's HTTP server.
function installFixtureDiscovery() {
  let ready, dataRoot;
  const pending = () => new Promise(resolve => { ready = resolve; });
  let registry = pending();
  globalThis.setFixtureRegistry = data => {
    dataRoot = data.dataRoot;
    ready(data);
  };
  globalThis.startFixtureRestart = () => {
    // The old registration has gone. A real discovery can finish before the new gateway is ready.
    registry = null;
    globalThis.fixtureGapObserved = false;
  };
  Object.defineProperty(chrome.runtime, 'connectNative', { value: () => {
    let receive;
    return {
      onMessage: { addListener(fn) { receive = fn; } }, onDisconnect: { addListener() {} },
      async postMessage({ id, action }) {
        if (action !== 'listHosts') throw new Error('The discovery fixture only handles listHosts');
        if (!registry) {
          registry = pending();
          globalThis.fixtureGapObserved = true;
          return receive({ id, ok: true, data: { dataRoot, hosts: [] } });
        }
        receive({ id, ok: true, data: await registry });
      }
    };
  } });
}

async function publishRegistry(worker, port) {
  const native = spawn('dotnet', [cli, 'browser-relay', 'native-host', '--data-root', env.FUFUCODE_DATA_ROOT],
    { env, stdio: ['pipe', 'pipe', 'inherit'] });
  const request = Buffer.from(JSON.stringify({ id: 'fixture', action: 'listHosts', params: {} }));
  const header = Buffer.alloc(4);
  header.writeUInt32LE(request.length);
  const limit = setTimeout(() => native.kill(), 10000);
  try {
    native.stdin.write(Buffer.concat([header, request]));
    let frame = Buffer.alloc(0);
    for await (const chunk of native.stdout) {
      frame = Buffer.concat([frame, chunk]);
      if (frame.length < 4 || frame.length < frame.readUInt32LE(0) + 4) continue;
      const { data } = JSON.parse(frame.subarray(4, frame.readUInt32LE(0) + 4));
      assert.equal(path.resolve(data.dataRoot), env.FUFUCODE_DATA_ROOT);
      assert.equal(data.hosts.length, 1);
      assert.equal(data.hosts[0].port, port);
      await worker.evaluate(`setFixtureRegistry(${JSON.stringify(data)})`);
      return;
    }
    throw new Error('Missing Native Messaging discovery response');
  } finally {
    clearTimeout(limit);
    native.stdin.end();
    await stop(native);
  }
}

async function launch(fixture, port, code) {
  fs.cpSync(mv3, ext, { recursive: true });
  const manifestPath = path.join(ext, "manifest.json");
  const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8"));
  // The real user's registered Native Messaging host must not be contacted.
  manifest.permissions = manifest.permissions.filter(p => p !== "nativeMessaging");
  fs.writeFileSync(manifestPath, JSON.stringify(manifest));
  if (localRestart) {
    const script = path.join(ext, 'background.js');
    fs.writeFileSync(script, `(${installFixtureDiscovery.toString()})();\n` + fs.readFileSync(script, 'utf8'));
  } else {
    fs.writeFileSync(path.join(ext, "config.json"), JSON.stringify({ host: `http://127.0.0.1:${port}`, pin: code }));
  }
  browser = spawn(browserPath, ["--headless=new", `--user-data-dir=${profile}`, "--remote-debugging-port=0",
    "--disable-background-networking", "--disable-notifications", "--disable-sync", "--no-first-run", "--no-default-browser-check", "--window-size=1280,900",
    "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", `--disable-extensions-except=${ext}`, `--load-extension=${ext}`, fixture],
    { env, stdio: "ignore" });
  const [debugPort, route] = await wait(() => {
    const values = fs.readFileSync(path.join(profile, "DevToolsActivePort"), "utf8").trim().split(/\r?\n/);
    return values[1] && values;
  }, "isolated browser");
  socket = new WebSocket(`ws://127.0.0.1:${debugPort}${route}`);
  socket.onmessage = e => {
    const { id, error, result } = JSON.parse(e.data), request = pending.get(id);
    if (!request) return;
    pending.delete(id);
    if (error) request.reject(new Error(error.message)); else request.resolve(result);
  };
  socket.onclose = () => { for (const p of pending.values()) p.reject(new Error("Browser disconnected")); pending.clear(); };
  await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
  const id = createHash("sha256").update(Buffer.from(manifest.key, "base64")).digest("hex").slice(0, 32)
    .replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
  const origin = `chrome-extension://${id}/`;
  const worker = await findTarget(origin + "background.js");
  if (localRestart) await publishRegistry(worker, port);
  const page = await findTarget(fixture);
  await wait(() => page.evaluate('document.readyState === "complete" && !!document.querySelector("#piece")'), "fixture document");
  await wait(async () => (await command("status")).browsers === 1, "reverse relay connection");
  const tabId = await worker.evaluate(`chrome.tabs.query({}).then(tabs => tabs.find(t => t.url === ${JSON.stringify(fixture)}).id)`);
  return { origin, page, tabId, worker };
}

async function verifyCollection(page, tabId) {
  await page.evaluate(`(() => {
    const range = document.createRange(); range.selectNodeContents(document.querySelector('#piece'));
    getSelection().removeAllRanges(); getSelection().addRange(range);
  })()`);
  const collect = args => command("dispatch", { action: "collect", args: { tabId, ...args } });
  for (const [args, marker, excluded] of [
    [{ scope: "page" }, "PAGE_ONLY_MARKER"],
    [{ scope: "selection" }, "SELECTION_MARKER", "PAGE_ONLY_MARKER"],
    [{ scope: "element", selector: "#chosen" }, "ELEMENT_MARKER", "SELECTION_MARKER"]
  ]) {
    const result = await collect(args);
    assert(result.success && result.text.includes(marker) && (!excluded || !result.text.includes(excluded)), result.text);
  }
  for (const args of [{ scope: "element", selector: "#missing" }, { scope: "selection", tabId: -7 }]) {
    const result = await collect(args);
    assert(!result.success && !result.text.includes("PAGE_ONLY_MARKER"));
  }
  console.log("PASS FUMO collection without WEB, including invalid targets");
}

async function openPanel(origin) {
  const { targetId } = await cdp("Target.createTarget", { url: origin + "panel.html?mode=fulltab" });
  const panel = await attach(targetId);
  await wait(() => panel.evaluate('document.body.innerText.includes("Fixture desktop") && !!document.querySelector(".composer textarea")'), "desktop snapshot");
  return panel;
}

async function verifySeparateWindows(panel, origin, fixture) {
  // Open the sidebar layout as an ordinary extension document in another real browser window.
  const second = await panel.evaluate(`chrome.windows.create({url:${JSON.stringify(fixture + '-window')},focused:true}).then(w => w.id)`);
  const follows = (doc, title) => doc.evaluate(`document.querySelector('.composer')?.innerText.includes(${JSON.stringify(title)})`);
  try {
    const url = origin + 'panel.html';
    await panel.evaluate(`chrome.tabs.create({windowId:${second},url:${JSON.stringify(url)}}).then(t => t.id)`);
    const sidebar = await findTarget(url);
    await wait(() => follows(sidebar, 'Other page'), 'second window follows its own page');
    assert(await follows(panel, 'Local fixture'), 'opening another window changed the original WEB reference');
    await cdp('Target.activateTarget', { targetId: panel.targetId });
    await wait(() => follows(panel, 'Local fixture'), 'first window follows its own page');
    const read = doc => doc.evaluate(`chrome.runtime.sendMessage({$rpc:'listTabs',args:[]}).then(r => r.$res.find(t => t.active)?.url)`);
    assert.equal(await read(panel), fixture);
    assert.equal(await read(sidebar), fixture + '-window');
    await sidebar.evaluate(`[...document.querySelectorAll('.composer button')].find(b => b.textContent.includes('正文 MD')).click()`);
    await wait(() => sidebar.evaluate(`document.querySelector('.composer textarea').value.includes('OTHER_PAGE_MARKER')`), 'second window references its own text');
    assert.equal(await panel.evaluate(`document.querySelector('.composer textarea').value`), '');
  } finally {
    await panel.evaluate(`chrome.windows.remove(${second})`);
    await cdp('Target.activateTarget', { targetId: panel.targetId });
  }
  console.log('PASS two windows independently follow and collect their own pages');
}

async function run() {
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  const fixture = `http://127.0.0.1:${server.address().port}/fixture`;
  const { port, code, desktop } = await command();
  const { origin, page, tabId, worker } = await launch(fixture, port, code);
  await verifyCollection(page, tabId);
  const other = await openPanel(origin);
  await wait(async () => (await command("status")).subscribed, "first panel subscription");
  await verifySeparateWindows(other, origin, fixture);
  let currentPort = port;
  async function restart(activeSessionId) {
    await worker.evaluate('startFixtureRestart()');
    const next = await command('restart');
    assert.equal(next.desktop, desktop);
    assert.notEqual(next.port, currentPort);
    currentPort = next.port;
    await wait(() => worker.evaluate('fixtureGapObserved'), 'empty gateway registry during restart');
    await publishRegistry(worker, next.port);
    await wait(async () => {
      const status = await command('status');
      return status.subscribed && status.browsers === 1 &&
        (activeSessionId === desktop || (await command('status', { id: activeSessionId })).subscribed);
    }, 'new gateway and WEB subscriptions without reopening the documents', 20000);
    assert.equal(await other.evaluate(`chrome.storage.local.get('fufucode.activeTarget.v2').then(r => r['fufucode.activeTarget.v2']?.sessionId)`), activeSessionId);
  }
  if (localRestart) {
    await restart(desktop);
    console.log('PASS direct WEB and FUMO reconnected after an empty registry and gateway port change using CLI discovery');
  }
  for (const name of ['Host changed title', 'Fixture desktop']) {
    await command('renameDesktop', { name });
    await wait(() => other.evaluate(`document.querySelector('.col-left').innerText.includes(${JSON.stringify(name)})`), 'live desktop rename');
  }
  console.log('PASS desktop title changes arrive in WEB without reopening');
  const panel = await openPanel(origin), ui = panel.evaluate;
  const activeId = () => ui(`chrome.storage.local.get('fufucode.activeTarget.v2').then(r => r['fufucode.activeTarget.v2']?.sessionId)`);
  await ui(`[...document.querySelectorAll('button')].find(b => b.textContent.trim() === '+').click()`);
  await wait(() => ui(`document.querySelectorAll('.col-left [title="分叉"]').length === 2`), "browser-created session");
  const id = await activeId();
  assert(id && id !== desktop);
  const state = () => command("status", { id });
  await wait(async () => (await state()).subscribed, "second panel subscription");
  assert(await ui(`document.querySelector('.composer').innerText.includes('Local fixture')`));
  // Mark only the synthetic page as sensitive to exercise extension-side consent.
  const protection = patterns => ui(`chrome.runtime.sendMessage({$rpc:'setSensitiveDomains',args:[${JSON.stringify(patterns)}]})`);
  await protection(["127.0.0.1/fixture"]);
  await command("arm", { action: "collect", args: { scope: "element", selector: "#chosen", tabId } });
  await ui(`(() => {
    const input = document.querySelector('.composer textarea');
    input.value = 'Use the browser on our fixture'; input.dispatchEvent(new Event('input', {bubbles:true}));
  })()`);
  await wait(() => ui(`!!document.querySelector('.composer button.btn-primary:not([disabled])')`), "send button");
  // Send in the same tick as the mode change. No sleep to hide a settings/prompt race.
  await ui(`(() => {
    const mode = document.querySelector('.composer select:has(option[value="full"])');
    mode.value = 'full'; mode.dispatchEvent(new Event('change', {bubbles:true}));
    document.querySelector('.composer button.btn-primary').click();
  })()`);
  const approval = `document.body.innerText.includes('扩展安全确认')`;
  await wait(() => ui(approval), "sensitive-page approval on the requesting session");
  assert.equal(await other.evaluate(approval), false);
  await ui(`[...document.querySelectorAll('button')].find(b => b.textContent === '允许一次').click()`);
  await wait(async () => {
    const s = await state();
    return s.mode === "full" && s.activity === "Idle" && s.calls >= 2;
  }, "browser tool turn");
  await protection([]);
  const messages = await command("messages");
  const sent = messages.find(m => m.role === "user" && JSON.stringify(m.content).includes("Use the browser on our fixture"));
  assert(sent, "missing WEB prompt in model request");
  const user = typeof sent.content === "string" ? sent.content : sent.content.map(part => part.text).join("\n");
  assert(user.includes(`<chrome-tab id="${tabId}"`) && user.includes(fixture) && !user.includes(origin), user);
  assert(JSON.stringify(messages.find(m => m.role === "tool")?.content).includes("ELEMENT_MARKER"));
  assert.doesNotMatch(JSON.stringify(messages), /PAGE_ONLY_MARKER|SELECTION_MARKER/);
  const turn = `document.querySelectorAll('.msg').length === 3 && document.body.innerText.includes('REAL_TOOL_TURN_FINISHED') && document.body.innerText.includes('Use the browser on our fixture')`;
  await wait(() => ui(turn), "settled turn");
  assert.equal(await other.evaluate(`document.querySelectorAll('.msg').length`), 0);
  assert((await command("status")).subscribed);
  console.log("PASS independent WEB subscriptions, scoped approval and tool turn with correct tab metadata");
  const history = await ui(`chrome.runtime.sendMessage({ $rpc:'getEntries', args:[${JSON.stringify(id)},'',30] }).then(r => r.$res)`);
  assert.equal(history.total, 3);
  assert.equal(new Set(history.messages.map(m => m.id)).size, 3);
  await ui("window.__beforeReload = true");
  await panel.run("Page.reload", { ignoreCache: true });
  await wait(() => ui(`!window.__beforeReload && ${turn}`), "three messages after reload");
  assert.equal(await activeId(), id);
  console.log("PASS three unique messages after refresh");
  await verifyUserReferences(panel, page, fixture, tabId, other);
  if (localRestart) {
    const readDraft = () => ui(`({ text: document.querySelector('.composer textarea').value,
      images: [...document.querySelectorAll('.composer img')].map(img => [img.naturalWidth, img.naturalHeight]),
      pin: document.querySelector('.composer select:has(option[value="${tabId}"])')?.value })`);
    await wait(() => ui(`document.querySelectorAll('.composer img').length === 2 && [...document.querySelectorAll('.composer img')].every(img => img.naturalWidth > 0)`), 'loaded draft images');
    const before = await readDraft();
    assert.equal(before.pin, String(tabId));
    const readEpoch = () => ui(`chrome.runtime.sendMessage({ $rpc:'getSnapshot', args:[${JSON.stringify(id)}] }).then(r => r.$res.epoch)`);
    const epoch = await readEpoch();
    assert(epoch);
    await restart(id);
    const reloaded = await readEpoch();
    assert(reloaded && reloaded !== epoch);
    await command('renameDesktop', { name: 'Recovered desktop' });
    await wait(() => other.evaluate(`document.querySelector('.col-left').innerText.includes('Recovered desktop')`), 'restored desktop title');
    // Rename through the other document. A stale local rendering of the old turn cannot satisfy this.
    await other.evaluate(`chrome.runtime.sendMessage({ $rpc:'patchSession', args:[${JSON.stringify(id)}, 'Recovered WEB'] })`);
    await wait(() => ui(`document.querySelector('.col-left').innerText.includes('Recovered WEB') && ${turn}`), 'live browser session and restored history');
    assert.equal(await other.evaluate(`document.querySelectorAll('.msg').length`), 0);
    assert.deepEqual(await readDraft(), before);
    console.log('PASS both WEB sessions resumed with a new epoch, preserving history, pinned page and unsent images');
  }
  for (const doc of [other, panel]) await cdp("Target.closeTarget", { targetId: doc.targetId });
  await wait(async () => !(await state()).subscribed && !(await command("status")).subscribed, "both subscriptions released");
  const result = await command("dispatch", { id, action: "collect", args: { scope: "element", selector: "#piece", tabId } });
  assert(result.success && result.text.includes("SELECTION_MARKER"), result.text);
  // The test driver has finished its pointer interactions. Leave debugging to the extension.
  await page.detach();
  const click = await command("dispatch", { id, action: "click", args: { selector: "#count", tabId } });
  assert(click.success, click.text);
  const readCount = { action: "collect", args: { scope: "element", selector: "#count", tabId } };
  const counter = await command("dispatch", { id, ...readCount });
  assert(counter.success, counter.text);
  assert.equal(JSON.parse(counter.text).content.trim(), "1");
  const denied = await command("dispatch", { id: desktop, ...readCount });
  assert(!denied.success && denied.text.includes("占用"), denied.text);
  console.log("PASS browser-created session can read and click after WEB is closed");
}

async function verifyUserReferences(panel, page, fixture, tabId, other) {
  const ui = panel.evaluate;
  const select = (selector, value) => ui(`(() => {
    const field = document.querySelector(${JSON.stringify(selector)});
    field.value = ${JSON.stringify(String(value))}; field.dispatchEvent(new Event('change', {bubbles:true}));
  })()`);
  const press = label => ui(`[...document.querySelectorAll('.composer button')].find(b => b.textContent.includes(${JSON.stringify(label)})).click()`);
  const mouse = (type, x, y) => page.run("Input.dispatchMouseEvent", { type, x, y, button: "left", clickCount: 1 });
  const overlayNode = async cls => {
    // The picker lives inside a closed shadow root. Use the browser's DOM and real pointer events.
    const { root } = await page.run("DOM.getDocument", { depth: -1, pierce: true });
    function find(node) {
      if (node.attributes?.includes(cls)) return node.nodeId;
      for (const child of [...(node.children ?? []), ...(node.shadowRoots ?? [])]) {
        const id = find(child);
        if (id) return id;
      }
    }
    return find(root);
  };
  await cdp("Target.createTarget", { url: fixture + "-other" });
  await cdp("Target.activateTarget", { targetId: panel.targetId });
  await select('.composer select:has(option[value="pin"])', 'pin');
  const picker = `.composer select:has(option[value="${tabId}"])`;
  await wait(() => ui(`document.querySelector('${picker}')?.options.length === 3`), "only the two ordinary tabs available for pinning");
  await select(picker, tabId);
  await press("选区");
  await wait(() => ui(`document.querySelector('.composer textarea').value.includes('SELECTION_MARKER')`), "pinned selection");
  assert(!await ui(`document.querySelector('.composer textarea').value.includes('PAGE_ONLY_MARKER')`));
  await press("正文 MD");
  await wait(() => ui(`document.querySelector('.composer textarea').value.includes('PAGE_ONLY_MARKER')`), "pinned page text");
  assert.equal(await other.evaluate(`document.querySelector('.composer textarea').value`), "");
  await press("拾取");
  await wait(() => overlayNode("tip"), "element picker on pinned page");
  const [x, y] = await page.evaluate(`(() => { const r = document.querySelector('#chosen').getBoundingClientRect(); return [r.x + 10, r.y + 5]; })()`);
  for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) await mouse(type, x, y);
  await wait(() => ui(`!document.hidden && document.querySelector('.col-right pre')?.textContent.includes('#chosen') && document.querySelector('.col-right img')?.naturalWidth > 0`), "Inspect Pro image and selector");
  await ui(`document.querySelector('.col-right .btn-primary').click()`);
  await wait(() => ui(`document.querySelector('.composer textarea').value.includes('#chosen')`), "inspect draft");
  await press("截图");
  await wait(() => overlayNode("bg"), "region picker on pinned page");
  await mouse("mousePressed", 100, 200);
  await mouse("mouseMoved", 300, 280);
  await mouse("mouseReleased", 300, 280);
  const { model } = await page.run("DOM.getBoxModel", { nodeId: await overlayNode("b pri") });
  const [left, top, , , right, bottom] = model.content;
  for (const type of ["mousePressed", "mouseReleased"]) await mouse(type, (left + right) / 2, (top + bottom) / 2);
  await wait(() => ui(`!document.hidden && document.querySelectorAll('.composer img').length === 2 && [...document.querySelectorAll('.composer img')].some(i => i.naturalWidth > 0 && Math.abs(i.naturalWidth / i.naturalHeight - 2.5) < 0.04)`), "cropped screenshot in draft");
  assert.equal(await other.evaluate(`document.querySelectorAll('.composer img').length`), 0);
  const switchSession = desktop => ui(`(() => {
    const rows = [...document.querySelectorAll('.col-left [title="分叉"]')].map(b => b.parentElement);
    rows.find(row => row.innerText.includes('Fixture desktop') === ${desktop}).click();
  })()`);
  const draft = () => ui(`({ text: document.querySelector('.composer textarea').value,
    images: document.querySelectorAll('.composer img').length, inspect: !!document.querySelector('.col-right img'),
    mode: document.querySelector('.composer select:has(option[value="pin"])').value })`);
  const original = await draft();
  assert.equal(original.mode, 'pin');
  assert(original.inspect && original.images === 2);
  await switchSession(true);
  await wait(() => ui(`document.querySelectorAll('.msg').length === 0 && document.querySelector('.composer select:has(option[value="full"])').value === 'full'`), 'desktop session active');
  assert.deepEqual(await draft(), { text: '', images: 0, inspect: false, mode: 'follow' });
  await switchSession(false);
  await wait(() => ui(`document.querySelectorAll('.msg').length === 3`), 'browser session active again');
  assert.deepEqual(await draft(), original);
  console.log("PASS pinned selection, page, Inspect Pro, region crop and draft isolation across documents and session switches");
}

async function stop(child) {
  if (!child || child.exitCode !== null || child.signalCode) return;
  const exited = new Promise(resolve => child.once("exit", resolve));
  await Promise.race([exited, sleep(2500, undefined, { ref: false })]);
  if (child.exitCode === null && !child.signalCode) { child.kill(); await exited; }
}

const watchdog = setTimeout(() => { browser?.kill(); host.kill(); }, 90000);
try {
  await run();
} finally {
  clearTimeout(watchdog);
  if (socket?.readyState === WebSocket.OPEN) {
    await Promise.race([cdp("Browser.close").catch(() => {}), sleep(500)]);
    socket.close();
  }
  host.stdin.end();
  server.close();
  await Promise.all([stop(browser), stop(host)]);
  fs.rmSync(work, { recursive: true, force: true, maxRetries: 8, retryDelay: 250 });
}
