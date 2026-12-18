# 扩展分级与封存边界

`future/` 是源码档案，不是扩展搜索根。这里的旧清单、工程与用例不进入解决方案、活动测试、原地载荷 `out/ext`、原生安装包或公开插件 ZIP。目录名和原有相对引用保留归档前的布局，**不保证能在此位置单独编译**。复用时先审查现行宿主契约、依赖和权限，迁回活动目录后再恢复工程引用、打包清单与回归用例。不能靠递归扫描本目录接回。

## 活动目录（在 `ext/`，不在本目录）

- **随安装包默认启用（9 项公开 SDK 2）**：`agent.browser-use`、`diagram.drawio`、`diagram.plantuml`、`tool.antifufu`、`sidebar.sessions`（跨端 `Core` + 桌面 `Avalonia` 覆写）、`sidebar.info`（限 `fui`）、`sidebar.context`（限 `fui`）、`sidebar.plan`（限 `fui`）、`island.token-meter`（限 `app`）。均在 `scripts/packaging/plugins-catalog.psd1` 标为 `BundledInNativeSetup = $true` 与 `enabledByDefault: true`，用户仍可显式停用。
- **可选扩展与独立伴随件**：`tool.headless-ui`（`headless-ui`，独立可选分发 ZIP）；`browser-extension-mv3` / `browser-extension-src`（Chrome/Edge MV3 伴随扩展）；`fufu-magpie`（Magpie JS 适配器）；`enhanced-preview.local`（仅本机商业包，不进公开仓）。

## 封存目录（在 `ext/future/`）

| 级别 | 含义 | 目录与材料 |
| --- | --- | --- |
| **暂缓 / 待重设计** | 自活动目录迁出的早期扩展或拆分卡槽 | `cron`、`memory`、`notifications`、`sidechat`、`sidebar-jobs`、`island-session-cards` |
| **3 级** | 与 Labmen 有关联，远期再接 | `desktop-browser`、`interactive-ui`、`layerfs`、`local-review`、`performance-monitor`、`reverse-lab`、`workspace-changes`、`workspace-files`、`backend-claude`、`backend-codex`、`backend-dsh`、`backend-omp`、`backend-pi`；独立盲审与仓库拓扑的参考材料在 `legacy-graph/` |
| **4 级** | 相对独立，远期再接 | `computer-use`、`sketch`、`speech`、`terminal`、`legacy-skins`、`library`、`sandbox-nvx` |
| **5 级** | 需重新设计，可能不再恢复 | `graph-panels`、`sidebar-agents`、`backend-core`、旧会话管理 `legacy-sessions/`。不保留旧第三方后端对接测试。 |

`desktop-browser/` 封存前由中央版本管理提供 `Microsoft.Web.WebView2` `1.0.4258.31`，该依赖已从活动版本表撤下。`legacy-graph-demo/` 保留旧演示的参考材料，不是另一个运行入口。`extension-tests/` 保留随 3–5 级实现移出的专用测试、夹具和混合用例原版；通用生命周期、分发、宿主图表和活动侧栏仍在 `tests/FuFuCode.Extensions.Tests/` 验证。这里没有用户会话或运行期数据。

公开插件目录见 `scripts/packaging/plugins-catalog.psd1`，并行构建入口见 `build/Plugins.Build.csproj`。可运行 `pwsh scripts/packaging/test-plugin-staging.ps1`，用临时载荷验证实际裁剪、清单、默认安装集合及独立分发集合。
