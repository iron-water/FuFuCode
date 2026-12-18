# FuFuCode Browser Assistant (MV3)

一个 Chrome / Edge MV3 扩展包含基础浏览器能力与 WEB 客户端。WEB 与 APP、CLI、FUI 共用 FumoHost 会话。FUMO 通过 `agent.browser-use` 调用扩展后台，关闭侧栏和整页后仍可使用浏览器工具。

## 核心能力
- **零静态 Content Script 污染**：`manifest.json` 零静态注入，所有页面覆层、录制器、Inspect Pro、Markdown 提取与反向代理脚本均按需动态注入。
- **双通道连接**：
  - 本机通过 Native Messaging `sh.fufucode.browser` 发现 FumoHost，在侧栏或整页新建、继续、分叉会话。每个文档独立订阅，桌面改名和模式变化会同步到当前会话。本机网关重启并更换端口时，已打开的工作台会重新发现同一数据目录下的网关，恢复订阅。
  - 远程 / 局域网多主机：6 位一次性配对码换取可撤销设备令牌，支持 `seq` 断线续传 WebSocket。
- **网页引用**支持用户主动添加选区、正文、元素与截图。自动跟随限于本窗口的普通网页，整页工作台使用本窗口最近访问的普通网页。可以显式固定其他窗口的标签。固定标签后，正文、选区、拾取、截图和报错诊断均指向该标签。FUMO 调用 `external_browser_action` 的 `collect` 动作时可指定 `tabId` 和 `scope`。`page` 读取正文，`selection` 只读选区，`element` 使用 CSS `selector`。空选区和未命中元素会返回错误。
- **双模式工作台**提供伴随侧栏和三栏全屏控制台，支持项目会话树、流式对话、交互弹窗和只读 Git Diff。切换会话会保留当前文档内各自的文字、图片、拾取结果和固定标签。关闭或刷新文档前请先发送或投递需要保留的草稿。
- **Inspect Pro & F12 诊断**：盒模型、Computed Style、Flex/Grid、ARIA 语义、React/Vue 组件与源码线索探测、F12 无黄条被动 HAR 抓错 + 按标签页显式授权 Debugger 报错捕获（自动脱敏 Authorization/Cookie/Token）。
- **Teach 工作流与定时任务**：操作录制 + 语音旁白生成可复用 `/shortcut`，支持 Chrome Alarms 定时巡检与运行截图导出 GIF。
- **受控反向 Browser-Use**：支持标签组视觉隔离（渐变边框 + 自动避让状态胶囊 + 平滑仿真光标），提交/支付/删除/`evaluate`/敏感域名强制扩展侧人工二次确认。

## 构建（仅扩展开发需要）
```bash
cd ext/browser-extension-src
bun install
bun run typecheck
bun run build
bun test
cd ../../src/web
bun run typecheck
bun test
```
扩展构建自动打包 `src/web/` 并输出到 `ext/browser-extension-mv3/`。单独在 `src/web/` 运行 `bun run build` 可生成 WEB 模块和样式。两个入口共用扩展的锁定依赖。`.NET` 构建不依赖 Node.js / Bun。

仓库内的 `src/web/README.md` 说明了如何从隔离目录启动真实浏览器与 FumoHost 的集成测试。该测试使用本地模拟模型，保留浏览器日常配置和系统 Native Messaging 注册。
