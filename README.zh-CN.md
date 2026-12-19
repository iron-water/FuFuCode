<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="FuFuCode" />
</picture>

# FuFuCode 3.0

**基于纯 C# FUMO 微内核、单宿主四端同源的本地优先编码 Agent 工作台。**

给 FuFuCode 一个代码仓库和任意 OpenAI 兼容、Anthropic Messages 或 Google Gemini 模型端点，它就会沿真实调用链定位根因、改写代码并验证结果。在 **FuFuCode 3.0** 中，**桌面端（App）**、**全屏终端（FUI）**、**命令行（CLI）** 与**浏览器伴随前端（WEB）** 共享同一个后台常驻守护进程 **`FumoHost`（协议 v3）**；曾经分裂的 `subagent` 与旧 `graph_*` 被彻底整合为 **Labmen** 多成员协作引擎；权限、工具、扩展与界面表面收口为 **CapabilityRegistry（一表 · 两锁 · 五面）** 并打通 **`ask_user` 人类直接提权闭环**。

[English](README.md) · **简体中文** · [使用手册 (Wiki)](https://github.com/iron-water/FuFuCode/wiki) · [v3.0.0 发布页](https://github.com/iron-water/FuFuCode/releases/tag/v3.0.0) · [第三方许可说明](THIRD-PARTY-NOTICES.md)

> **Wiki 手册**：[首页](https://github.com/iron-water/FuFuCode/wiki) · [快速上手](https://github.com/iron-water/FuFuCode/wiki/Getting-Started) · [Linux 3.0](https://github.com/iron-water/FuFuCode/wiki/Linux) · [Labmen 协作](https://github.com/iron-water/FuFuCode/wiki/Labmen) · [权限与双锁](https://github.com/iron-water/FuFuCode/wiki/Permissions) · [桌面端 App](https://github.com/iron-water/FuFuCode/wiki/Desktop) · [FUI 终端](https://github.com/iron-water/FuFuCode/wiki/FUI) · [CLI](https://github.com/iron-water/FuFuCode/wiki/CLI) · [模型与端点](https://github.com/iron-water/FuFuCode/wiki/Models) · [工作区与检查点](https://github.com/iron-water/FuFuCode/wiki/Workspaces) · [扩展与浏览器](https://github.com/iron-water/FuFuCode/wiki/Extensions) · [FUMO 与宿主](https://github.com/iron-water/FuFuCode/wiki/FUMO) · [构建与测试](https://github.com/iron-water/FuFuCode/wiki/Build-and-Test) · [故障排查](https://github.com/iron-water/FuFuCode/wiki/Troubleshooting) · [English](https://github.com/iron-water/FuFuCode/wiki/English)

---

## 3.0 核心变革

| 维度 | 2.x 之前 | FuFuCode 3.0 |
| --- | --- | --- |
| **协作内核** | `subagent` 与旧 `AutoDev`/`Graph` 并行分裂 | **Labmen 统一底座**：每个成员都是一条可恢复的 `FumoHost` 会话；`team` / `msg` / `board` 原生工具、事实板与游标拉取汇报、跨端同构拓扑（Ribbon 命令栏 + 悬浮信息块 + 侧栏收件箱） |
| **权限与设置** | 六套锁存储分散、开关与范围语义混杂、模型撞墙无出口 | **CapabilityRegistry（一表 · 两锁 · 五面）**：全局 `locks.json` + 项目 `.fumo/locks.json` 统一管理 **开关锁（`Locked`）** 与 **范围锁（`Bounded`）**；三闸门控显隐；**`ask_user(elevations)`** 支持模型申请 → 人类在 App/FUI/CLI 选择 `deny`/`session`/`project`/`global` 直接提权 |
| **四端同宿** | 桌面端/终端/浏览器各持状态 | **`FumoHost` 协议 v3**：App、FUI、CLI 与独立 `src/web/`（随 Chrome/Edge MV3 扩展分发）共享同一会话流、并发/Token 资源池与审批路由；浏览器方案 A 将控制与上下文采集统一归属 `agent.browser-use` |
| **桌面与终端视觉** | 早期三档暗色底色与自定义注入 | **App 对齐 Windows 11 Settings Fluent 2**（Mica、层级灰阶与叠加层、面包屑转场、`SessionIsland` 模块化卡片）；**FUI 对齐同构拓扑页面**（2D 导航、可展开操作卡片、退出续接命令复制、SIXEL / KaTeX / Typst / TikZ / 15 种 Mermaid） |
| **跨平台与 Linux** | 小版本仅发 Windows | **Windows x64 + Linux x64 双端 `.NET 11` 正式发包**（CI 强制先过 Linux 离线回归）；Linux 3.0 交付 **CLI + FUI + FumoHost + 随包扩展**，支持 `libsecret` / `0600` 凭据回退与 `systemd` 自启 |
| **扩展与测试** | 扩展杂陈、模型动辄全量跑测试 | **9 个公开随包扩展 + 1 个独立可选扩展**（历史原型封存至 `ext/future/`）；全新 **三档 TIA 测试体系**（`scripts/test.ps1`：T0 按变更最小快测、T1 扩围、T2 全量并发 + `LabmenSimTests` 纯内存确定性仿真） |

---

## 整体架构（严格下三角 `.NET 11`）

```mermaid
flowchart TB
    subgraph Clients["四端客户端 & 常驻守护宿主"]
        APP["FuFuCode.App<br/>Avalonia 12.1.3 · Win11 Fluent 2"]
        FUI["FuFuCode.Fui (fui)<br/>SIXEL · KaTeX · 2D 拓扑"]
        CLI["FuFuCode.Cli (fufucode / ffc)<br/>脚本 · 审批 · MCP"]
        WEB["src/web/<br/>MV3 伴随扩展同级 WEB 前端"]
        HOST["FuFuCode.Daemon (FumoHost)<br/>127.0.0.1 WebSocket IPC v3 · Labmen"]
    end

    CORE["FuFuCode.Core<br/>CapabilityRegistry · locks.json · surfaces.json · SQLite · ExtensionRuntime"]
    IMG["FuFuCode.Imaging<br/>SkiaSharp · 多格式解码 · SIXEL 量化"]
    FUMO["FuFuCode.Fumo<br/>Harness · 9 基础工具 · 安全评估 · 影子 Git · MCP · 技能"]

    subgraph Kernel["纯 C# 微内核底座"]
        PROTO["FuFuCode.Fumo.Protocols<br/>OpenAI / Responses / Anthropic / Gemini"]
        SCRIPT["FuFuCode.Fumo.Scripting<br/>Jint · LuaCSharp · Roslyn AST 预算注入"]
        K["FuFuCode.Fumo.Kernel<br/>零依赖能力总线 · 调度池 · 事件日志"]
        ABST["FuFuCode.App.Abstractions<br/>纯 BCL 会话与流式契约"]
        REFS["vendor/FuFuReFS<br/>Windows ReFS 区块克隆与快速删除"]
    end

    APP & FUI & CLI & WEB --> HOST
    APP --> CORE & ABST
    FUI & HOST --> CORE & IMG
    CLI --> CORE
    CORE --> FUMO & ABST
    IMG --> FUMO
    FUMO --> K & PROTO & SCRIPT & REFS
    PROTO & SCRIPT --> K
```

### 仓库核心目录

| 路径 | 职责 |
| --- | --- |
| `src/FuFuCode.Fumo.Kernel/` | 零外部依赖微内核：能力描述符、效应标志、`ModelAuthority`、`PermissionGovernance`、调度池与只追加事件日志 |
| `src/FuFuCode.Fumo.Protocols/` | 原生流式驱动：`openai-completions`、`openai-responses`、`anthropic-messages`、`google-generative-ai` 与 `/models` 目录发现 |
| `src/FuFuCode.Fumo.Scripting/` | 进程内限额动态工具（JSON / `Jint` / `LuaCSharp` / Roslyn C# AST 预算注入）及内建技能 |
| `src/FuFuCode.Fumo/` | Agent 底座：基础原语、元工具、代际前缀缓存、摘要压缩与 `recall`、影子 Git、安全评估、Windows 写入沙箱、MCP 与成员模板 |
| `src/FuFuCode.Core/` | `AppDataLayout`、`desktop.db`、`FumoHostClient`、`CapabilityRegistry`、`PermissionLockStore`（`locks.json`）、`SurfaceStore`（`surfaces.json`）、`sdk: 2` 扩展宿主、浏览器中继桥 |
| `src/FuFuCode.Daemon/` | `FumoHost` 单实例守护进程与 `Labmen/` 团队运行时（调集、路由、挂钩、投影、工作区、恢复与计量） |
| `src/FuFuCode.App/` / `FuFuCode.App.ExtensionUi/` | Avalonia 桌面端（Win11 Settings Fluent 2、Mica、`SessionIsland`、停靠与托盘）及桌面扩展 UI 契约（Windows） |
| `src/FuFuCode.Fui/` / `FuFuCode.Imaging/` | 全屏终端工作台（差异渲染、2D 拓扑、斜杠命令、Vim 子集、图表与 SIXEL）及跨平台图像管线 |
| `src/FuFuCode.Cli/` | 无头 CLI（`fufucode` / `ffc`）：对话、审批、设置、团队、MCP、扩展、工具链、宿主与更新 |
| `src/web/` | 与 App/FUI/CLI 同级的浏览器内会话前端，随 Chrome/Edge MV3 伴随扩展（`ext/browser-extension-src/`）分发 |
| `ext/` | `sdk: 2` 公开扩展（9 随包 + 1 独立可选 + `fufu-magpie` + MV3 扩展）；封存历史模块位于 `ext/future/` |
| `vendor/FuFuReFS/` & `tools/` | Windows ReFS 块克隆库与原生 C 宿主/启动器（`hostfxr` + `current.txt` 原子切换） |

---

## 安装与平台范围（v3.0.0）

| 平台 | 发布包（[v3.0.0 Releases](https://github.com/iron-water/FuFuCode/releases/tag/v3.0.0)） | 内置运行时 | 3.0 交付范围与说明 |
| --- | --- | --- | --- |
| **Windows x64** | `FuFuCode-Native-Setup.exe` / `FuFuCodeNative.zip` / `*-plugins.zip` / `*-Symbols.zip` | **`.NET 11`**（共享于 `cli\dotnet\`） | 完整交付 **App + FUI + CLI + FumoHost + 9 随包扩展** + `FuFuReFS` + Windows `WriteIsolation`。安装器未签名，请用 `SHA256SUMS.txt` 校验；装后**新开终端**使用 `fui` / `fufucode` / `ffc`。 |
| **Linux x64** | `FuFuCode-3.0.0-linux-x64.tar.gz` / `*-plugins.zip` / `*-symbols.zip` | **`.NET 11`**（共享于 `cli/dotnet/`） | 交付 **CLI + FUI + FumoHost + 随包扩展**。解压后执行 `./fufucode-linux-x64/install.sh` 免 `sudo` 安装至 `~/.local/lib/fufucode` 并软链 `~/.local/bin/{fufucode,ffc,fui}`。**3.0 暂不支持**：Avalonia 桌面 App、`FuFuReFS`（自动使用 `shadow-git`）、`WriteIsolation`。要求 x86-64-v2+ 与 `git`（图像渲染需 `libfontconfig1`）。 |

- **核心零脚本依赖**：FUMO 内核不依赖 Node.js、Bun 或 Python。
- **1.x 升级提示**：2.x/3.x 使用只追加 `.jsonl` 事件日志，不迁移 1.x `.json` 会话快照；升级前请备份数据目录。

---

## 快速上手

### 1. 配置模型端点

- **FUI / 桌面端**：启动后在设置页填入 OpenAI 兼容、Anthropic Messages 或 Gemini 的 `BaseUrl`、模型名与 API Key 环境变量名（或凭据）。
- **CLI**：

```sh
fufucode settings set --endpoint-url https://api.openai.com/v1 --model gpt-4.1 --api-key-env OPENAI_API_KEY
fufucode status --json
```

> 凭据默认只存环境变量名；Linux 上凭据存储优先走 FreeDesktop Secret Service（`libsecret`），无头/SSH/WSL 自动回退至 `0600` 本地凭据文件。

### 2. 启动多端同宿会话

```sh
# 终端全屏工作台（推荐）
fui --project .

# 命令行单轮/自动化对话（简写 ffc）
fufucode "沿调用链定位这个仓库里的构建警告并修复"
ffc sessions list --json

# 桌面端（Windows）
FuFuCode.exe
```

### 3. 使用 Labmen 团队协作

```sh
# 启动独立成员任务、查看拓扑与结果
fufucode team list --json
fufucode team mcp   # 外部 MCP 协作入口（与人类控制通道隔离）
```

在 App（`F6`）或 FUI 的 **topo（拓扑）** 页面中，可直接操作功能区命令栏、点击节点查看悬浮成员信息块，并在共享侧栏收件箱中处理 `ask` 答复、`approval` 审批、`publish_check` 与冲突解除。每个成员均拥有独立的 `FumoHost` 会话与可选隔离工作区（`FuFuReFS` 或 `shadow-git`），完成后默认按游标拉取汇报并在上级忙碌时于安全点消费。

---

## 关键架构详解

### 权限模型：一表 · 两锁 · 五面 + 人类提权闭环

1. **一表（`CapabilityRegistry`）**：工具、技能、扩展、面板、UI 表面（`ui.surface.<id>`）与系统设置统一入表；每个条目都有默认值（整体偏宽松/开）与风险等级建议。
2. **两锁（`locks.json` + `.fumo/locks.json`）**：
   - **开关锁（`Locked`）**：锁住后模型不可修改该项值（无论开/关），只有人类可解锁；
   - **范围锁（`Bounded`）**：限制枚举白名单或数值上下限，模型可在锁内自由收紧或放宽；子团队权限严格满足 `child ⊆ parent`。
3. **三闸门**：① 是否对模型开放（开放则查改工具默认可达）；② 是否显式写入系统提示词（`BuildPromptSummary()` 统一生成，否则按需拉取）；③ 权限锁裁决。
4. **`ask_user(elevations)` 直接提权**：当模型触及缺少 `ModelGrant` 的操作时，拒绝文案直接指明精确 `fumo.model-grant.<flag>` 键；模型可通过结构化 `ask_user(elevations)` 发起申请，人类在 App / FUI / CLI 界面当场选择 **`deny` / `session` / `project` / `global`**，严禁模型自提权。

### 浏览器方案 A（统一中继 + 同级 WEB 前端）

- 系统浏览器扩展（`ext/browser-extension-src/` → `ext/browser-extension-mv3/`）将**浏览器控制**与**网页上下文采集**合为统一底层能力，由官方 `sdk: 2` 扩展 `agent.browser-use` 向 FUMO 注册工具（不旁路直注核心，不污染系统提示词前缀缓存）。
- `src/web/` 为与 App、FUI、CLI 同级的浏览器会话前端，随扩展分发并直连本机 `FumoHost`；即便关闭 WEB 面板，所有端的 FUMO 会话依然可直接调用 `agent.browser-use`。
- 内置确定性构建哈希热重载协议（`reloadProtocol: 1`）、Edge Sleeping Tabs 无焦点 CDP 自动唤醒与有界命令超时。

### 官方 `sdk: 2` 扩展生态（`ext/`）

| 状态 | 目录 | 扩展 ID | 说明 |
| --- | --- | --- | --- |
| 随包启用 | `ext/browser-use` | `agent.browser-use` | Chrome/Edge MV3 伴随中继、DOM/ARIA 采集与 CDP 控制 |
| 随包启用 | `ext/diagram-drawio` | `diagram.drawio` | Draw.io 图表渲染（详情页状态面板，不泄露侧栏） |
| 随包启用 | `ext/diagram-plantuml` | `diagram.plantuml` | PlantUML 图表渲染（详情页状态面板） |
| 随包启用 | `ext/antifufu` | `tool.antifufu` | 并发多路复用 AntiFuFu MCP 桥接 |
| 随包启用 | `ext/sidebar-sessions` | `sidebar.sessions` | 会话侧栏（Core 无头 + Avalonia Fluent 原生覆写） |
| 随包启用 | `ext/sidebar-info` | `sidebar.info` | FUI 会话信息侧栏 |
| 随包启用 | `ext/sidebar-context` | `sidebar.context` | FUI 上下文与缓存命中率侧栏 |
| 随包启用 | `ext/sidebar-plan` | `sidebar.plan` | FUI 计划侧栏 |
| 随包启用 | `ext/island-token-meter` | `island.token-meter` | App `SessionIsland` 速率微件 |
| 独立可选 | `ext/headless-ui` | `tool.headless-ui` | 无头 UI 渲染与截图自动化工具 |
| 独立适配器 | `ext/fufu-magpie` | — | Magpie 网关配套 JS 插件（支持 Windows 与 `FUI on Chrix`） |
| 封存源码 | `ext/future/` | — | 历史实验与远期模块（不进 `.sln`、不进默认包） |

---

## 数据目录（`AppDataLayout`）

Windows 默认 `%LocalAppData%\FuFuCode`，Linux 默认 `~/.local/share/FuFuCode`（可用 `FUFUCODE_DATA_ROOT` 或安装根 `data-root.txt` 隔离覆盖）：

```text
<dataRoot>/
├── settings.json                 # 端点、模型、FUMO 高级设置、teamReports 汇报策略
├── security.json                 # 安全规则、ModelGrants、WriteIsolation
├── locks.json                    # 全局开关锁与范围锁（另有项目级 <project>/.fumo/locks.json）
├── surfaces.json                 # 元侧边栏与灵动岛配置（另有项目级 .fumo/surfaces.json）
├── mcp.json                      # 全局 MCP 服务
├── desktop.db                    # SQLite 信任决策、项目与会话索引
├── sessions/<projectId>/fumo/    # 只追加 *.jsonl + .jsonl.assets/ + .locks/
├── workspace-history/            # 影子 Git 检查点仓库
├── teams/                        # <团队哈希>/team.jsonl 与可重建 index.sqlite
├── labmen-workspaces/            # Labmen 隔离工作区分支与检查点
├── extensions/<id>/              # 扩展持久化状态与 agent/extensions.json
├── runtime/<id>/                 # 按需托管的 node / bun / python / git-bash
├── host/                         # endpoint.json、host.lock、host.log
└── fui/settings.json             # FUI 独立外观与按键偏好
```

---

## 构建、三档 TIA 测试与 CI

### 前置依赖

- [`.NET 11 SDK`](https://dotnet.microsoft.com/download/dotnet/11.0)（`11.0.100+`，见 `global.json`）、**Git**、**PowerShell 7（`pwsh`）**。
- Windows 打包另需 MinGW/MSVC（原生 C 宿主/启动器）与 **Inno Setup 6**；浏览器扩展与 `src/web/` 需 **Bun**；`fufu-magpie` 需 **Node.js**。

### 构建与打包

```sh
dotnet build FuFuCode.sln -c Release -p:TreatWarningsAsErrors=true

# Windows 打包（需在 Windows 上执行）
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -AppVersion 3.0.0 -RuntimeIdentifier win-x64

# Linux 打包（需在 Linux / WSL 上执行，自动跳过桌面 App 并校验共享运行时与 tar 权限位）
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -AppVersion 3.0.0 -RuntimeIdentifier linux-x64
```

### 三档 TIA 离线回归（`scripts/test.ps1` & `scripts/test-offline.ps1`）

全部 5 个测试工程（`Fumo` / `Host` / `Fui` / `App` / `Extensions`）均为自带隔离夹具的可执行控制台程序，**零联网、零付费额度**，统一支持 `--case a,b`、`--tag fast|heavy`、`--parallel N`、`--list`（未知 ID 或零命中一律返回退出码 `2`）：

```sh
# T0（日常默认）：按 git diff 经 scripts/test-map.psd1 增量构建并仅跑最小 fast 集（纯文档只跑 check-docs.ps1，0 .NET 测试）
pwsh -NoProfile -File scripts/test.ps1

# T1（扩展影响面）：追加关联 heavy 用例与 --workspace；核心共享契约或未映射路径自动升 T2
pwsh -NoProfile -File scripts/test.ps1 -Impact

# 定向跑指定套件与用例（含 Labmen 纯内存确定性仿真）
pwsh -NoProfile -File scripts/test.ps1 -Suite FuFuCode.Host.Tests -Case "daemon:labmen: deterministic simulation"
pwsh -NoProfile -File scripts/test.ps1 -Suite FuFuCode.Fumo.Tests -Case elevation,permission-locks

# T2（全量离线回归）：调用 scripts/test-offline.ps1 -MaxParallel 6
pwsh -NoProfile -File scripts/test.ps1 -Full

# JS / WEB 伴随测试
(cd ext/browser-extension-src && bun install --frozen-lockfile && bun run typecheck && bun run build && bun test)
(cd src/web && bun test)
node --test ext/fufu-magpie/tests/fufucode.agent.test.js
```

### GitHub Actions 流水线

- **`.github/workflows/privacy-guard.yml`**：确定性规则守卫（`scripts/ci/privacy-guard.ps1`）+ **Gitleaks `8.30.1`** 全历史扫描。
- **`.github/workflows/release.yml`**：仅由 `build/Version.props` 驱动——Patch 不发版；Minor 发 Windows；**Major（如 `3.0.0`）先跑 Linux 离线回归，再并发构建并发布 Windows x64 + Linux x64 双端资产与 `SHA256SUMS.txt`**，经 GitHub API 回读摘要校验后公开。

---

## 隐私与安全边界

- 工具命令默认以当前用户账户权限执行；仅在信任仓库时开启项目级工具、MCP 与安装钩子。
- 本地 `.jsonl` 事件日志与 `host.log` 可能包含模型交互正文与工作区摘录，请勿公开上传数据目录。
- 公开仓库不含任何私人文档、部署脚本、本机商业扩展或密钥。

## 开源许可

本项目以 [APACHE2.0NC-1.0](LICENSE) 开源（Apache 2.0 条款 + 排除 Anthropic 使用，见 https://github.com/tacticodotai/apache2.0nc）；随包第三方组件声明详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
