# 扩展分级与封存边界

`future/` 是源码档案，不是扩展搜索根。这里的旧清单、工程与用例不进入解决方案、活动测试、原地载荷 `out/ext`、原生安装包或公开插件 ZIP。目录名和原有相对引用保留归档前的布局，**不保证能在此位置单独编译**。复用时先审查现行宿主契约、依赖和权限，迁回活动目录后再恢复工程引用、打包清单与回归用例。不能靠递归扫描本目录接回。

## 活动目录（在 `ext/`，不在本目录）

- **1 级 · 立即维护**：`diagram-drawio`、`diagram-plantuml`、`sidebar-info`、`sidebar-context`、`sidebar-plan`、`sidebar-jobs`（只读后台命令）、`notifications`（收件箱与通知共用 `workspace.notifications`）。这七个公开 SDK 扩展默认随包启用，可显式停用。`fufu-magpie` 是由 Magpie 发现的独立适配器，`enhanced-preview.local` 仅供本机；两者不进入公开 SDK 插件包。
- **2 级 · 后续分批接回**：`browser-extension-mv3` / `browser-extension-src` 保留浏览器端产物与源码的原有分工；`browser-use`（`agent.browser-use`）、`cron`、`headless-ui`、`memory`、`sidechat` 保留独立可选分发，不默认启用。侧聊的目标是继承当前上下文、无 `team`、用完即弃的临时镜像。

## 封存目录（在 `ext/future/`）

| 级别 | 含义 | 目录与材料 |
| --- | --- | --- |
| **3 级** | 与 Labmen 有关联，远期再接 | `desktop-browser`、`interactive-ui`、`layerfs`、`local-review`、`performance-monitor`、`reverse-lab`、`workspace-changes`、`workspace-files`、`backend-claude`、`backend-codex`、`backend-dsh`、`backend-omp`、`backend-pi`；独立盲审与仓库拓扑的参考材料在 `legacy-graph/` |
| **4 级** | 相对独立，远期再接 | `computer-use`、`sketch`、`speech`、`terminal`、`legacy-skins`、`library`、`sandbox-nvx` |
| **5 级** | 需重新设计，可能不再恢复 | `graph-panels`、`sidebar-agents`、`backend-core`、旧会话管理 `legacy-sessions/`。不保留旧第三方后端对接测试。 |

`desktop-browser/` 封存前由中央版本管理提供 `Microsoft.Web.WebView2` `1.0.4258.31`，该依赖已从活动版本表撤下。`legacy-graph-demo/` 保留旧演示的参考材料，不是另一个运行入口。`extension-tests/` 保留随 3–5 级实现移出的专用测试、夹具和混合用例原版；通用生命周期、分发、宿主图表和活动侧栏仍在 `tests/FuFuCode.Extensions.Tests/` 验证。这里没有用户会话或运行期数据。

公开插件目录见 `scripts/packaging/plugins-catalog.psd1`，并行构建入口见 `build/Plugins.Build.csproj`。可运行 `pwsh scripts/packaging/test-plugin-staging.ps1`，用临时载荷验证实际裁剪、清单、默认安装集合及独立分发集合。
