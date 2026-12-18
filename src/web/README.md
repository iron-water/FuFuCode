# FuFuCode WEB

WEB 与 APP、CLI、FUI 共用 FumoHost。`src/App.tsx` 渲染侧栏和整页工作台，`src/session-client.ts` 处理会话切换、设置确认、历史分页及事件。`src/platform.ts` 描述宿主请求和用户主动引用网页的接口。Chrome 适配入口位于 `ext/browser-extension-src/src/panel/main.tsx`。

FUMO 通过 `agent.browser-use` 调用系统浏览器扩展后台。关闭全部 WEB 界面后，浏览器控制和采集仍可工作。FUMO 可用 `external_browser_action` 采集指定网页的元素。

```json
{"action":"collect","arguments":{"tabId":42,"scope":"element","selector":"main h1"}}
```

`scope` 也支持 `page` 和 `selection`。WEB 自动跟随当前窗口的普通网页，可以显式固定其他窗口的标签。固定标签决定用户引用和消息中附带的标签信息。工具需要精确指定目标时应传入 `tabId`。标签已被其他会话占用时，用户可在输入区手动接管。

每个侧栏或整页文档独立订阅会话。正文、附件、拾取结果和固定标签按宿主与会话保存在当前文档内存中，切回原会话即可继续编辑。关闭或刷新文档会丢弃尚未投递的草稿。桌面改名和模式变化由 FumoHost 主动推送。宿主重启后，扩展通过同一数据目录重新发现本机网关，重新订阅并读取新一代快照。

## 构建与离线回归

两个前端入口共用扩展目录锁定的 Preact、esbuild 和 TypeScript。在仓库根目录运行以下命令。独立构建输出模块和样式到 `src/web/dist/`。分发构建将 WEB、平台适配和后台一起输出到 `ext/browser-extension-mv3/`，会重建该目录。

```powershell
bun install --cwd ext/browser-extension-src --frozen-lockfile
node ext/browser-extension-src/node_modules/typescript/lib/tsc.js --noEmit -p src/web
node ext/browser-extension-src/node_modules/typescript/lib/tsc.js --noEmit -p ext/browser-extension-src
bun test ./src/web/test ./ext/browser-extension-src/test
node src/web/build.mjs
node ext/browser-extension-src/build.mjs
```

## 真实浏览器联调

使用提供内置 WebSocket 的 Node.js、仓库的 .NET SDK 和支持命令行加载未打包扩展的浏览器。脚本默认查找 Windows 版 Edge，也可用 `CHROME_PATH` 指向合适的可执行文件。在仓库根完成上面的分发构建后运行。

```powershell
$artifacts = Join-Path 'tmp' ('artifacts-browser-' + [guid]::NewGuid().ToString('N'))
dotnet build tests/FuFuCode.Host.Tests/FuFuCode.Host.Tests.csproj -c Release --artifacts-path $artifacts
dotnet build ext/browser-use/FuFuCode.Extensions.BrowserUse.csproj -c Release --artifacts-path $artifacts
node ext/browser-extension-src/test/real-browser.mjs $artifacts
node ext/browser-extension-src/test/real-browser.mjs $artifacts --local-restart
```

脚本自动创建和清理浏览器用户目录、`FUFUCODE_DATA_ROOT`、网页、扩展副本及临时配对配置。`--browser-fixture` 加载官方 BrowserUse 程序集，启动真实 HostRuntime 和仅监听回环地址的 FakeModelServer。临时扩展副本移除 `nativeMessaging` 权限，避免访问已注册的系统宿主。`.NET` 构建产物保存在 `$artifacts`，用完可清理该目录。

默认模式用一次性配对码连接宿主。`--local-restart` 从真实 CLI 的 Native Messaging 标准输入输出读取 `listHosts`，在临时扩展副本里模拟浏览器的系统端口和重启期间的一次空登记表。测试会在单个文档打开时和两个文档各自打开不同会话时分别重启 HostRuntime，检查换端口后的控制连接、会话订阅、历史和未发草稿。系统 Native Messaging 注册不在该测试范围内。

两种模式都验证未打开 WEB 时的采集、两个浏览器窗口各自跟随网页、桌面实时改名、双文档订阅、设置后立即发送、审批归属、工具结果回传、刷新后历史、固定标签拾取和截图、会话切换时的草稿隔离，以及关闭 WEB 后原会话的读取和点击。第二个窗口以普通扩展页承载侧栏布局。真实浏览器联调按需执行，常规离线回归包含两个前端项目的 Bun 测试。
