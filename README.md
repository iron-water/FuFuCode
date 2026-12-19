<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="FuFuCode" />
</picture>

# FuFuCode 3.0

**A local-first coding agent workbench powered by the pure-C# FUMO microkernel, uniting four clients over one shared daemon.**

Point FuFuCode at any repository and any OpenAI-compatible, Anthropic Messages, or Google Gemini endpoint. In **FuFuCode 3.0**, the **Desktop App**, **FUI** full-screen terminal workbench, **CLI**, and sibling **Browser WEB client (`src/web/`)** all share a single persistent **`FumoHost` (Protocol v3)** daemon. Previously split `subagent` and legacy `graph_*` workflows are unified under **Labmen**, permissions and UI surfaces converge onto **CapabilityRegistry (One Table · Two Locks · Five Surfaces)** with a direct **`ask_user(elevations)`** human elevation loop, and **Linux x64** ships alongside **Windows x64** on **`.NET 11`**.

**English** · [简体中文](README.zh-CN.md) · [Documentation Wiki](https://github.com/iron-water/FuFuCode/wiki) · [v3.0.0 Release](https://github.com/iron-water/FuFuCode/releases/tag/v3.0.0) · [Third-Party Notices](THIRD-PARTY-NOTICES.md)

> **Wiki Handbook**: [Home (中文)](https://github.com/iron-water/FuFuCode/wiki) · [English Guide](https://github.com/iron-water/FuFuCode/wiki/English) · [Getting Started](https://github.com/iron-water/FuFuCode/wiki/Getting-Started) · [Linux 3.0](https://github.com/iron-water/FuFuCode/wiki/Linux) · [Labmen](https://github.com/iron-water/FuFuCode/wiki/Labmen) · [Permissions](https://github.com/iron-water/FuFuCode/wiki/Permissions) · [Desktop](https://github.com/iron-water/FuFuCode/wiki/Desktop) · [FUI](https://github.com/iron-water/FuFuCode/wiki/FUI) · [CLI](https://github.com/iron-water/FuFuCode/wiki/CLI) · [Models](https://github.com/iron-water/FuFuCode/wiki/Models) · [Workspaces](https://github.com/iron-water/FuFuCode/wiki/Workspaces) · [Extensions](https://github.com/iron-water/FuFuCode/wiki/Extensions) · [FUMO](https://github.com/iron-water/FuFuCode/wiki/FUMO) · [Build & Test](https://github.com/iron-water/FuFuCode/wiki/Build-and-Test) · [Troubleshooting](https://github.com/iron-water/FuFuCode/wiki/Troubleshooting)

---

## What Changed in 3.0

| Area | Before 3.0 | FuFuCode 3.0 |
| --- | --- | --- |
| **Multi-Agent Engine** | Split `subagent` & legacy `AutoDev`/`Graph` | **Labmen**: every member is a resumable `FumoHost` session; native `team` / `msg` / `board` tools, cursor-based upward reports, shared isomorphic topology UI (Ribbon toolbar + floating Inspector + sidebar Inbox) |
| **Permissions & Settings** | Six separate lock stores, mixed lock semantics | **CapabilityRegistry (One Table · Two Locks · Five Surfaces)**: unified `locks.json` + `.fumo/locks.json` with **toggle lock (`Locked`)** and **range lock (`Bounded`)**, 3-gate visibility, and **`ask_user(elevations)`** (`deny` / `session` / `project` / `global`) |
| **Four-Head Shared Host** | Separate client states & legacy browser bridge | **`FumoHost` Protocol v3**: Desktop App, FUI, CLI, and `src/web/` (bundled with the Chrome/Edge MV3 companion) share one live session stream, concurrency pool, and approval router; Browser Plan A unifies relay & context under `agent.browser-use` |
| **Desktop & FUI UX** | Legacy three-tone dark palette | **Desktop aligned to Windows 11 Settings Fluent 2** (Mica, layered overlays, breadcrumb transitions, modular `SessionIsland`); **FUI aligned to isomorphic topology** (2D navigation, expandable action cards, resume-command clipboard, SIXEL / KaTeX / Typst / TikZ / 15 Mermaid engines) |
| **Cross-Platform Release** | Minor releases Windows-only | **Official Windows x64 + Linux x64 `.NET 11` release** (CI gates major releases on Linux offline tests); Linux 3.0 ships **CLI + FUI + FumoHost + bundled extensions** with `libsecret` / `0600` credential fallback and `systemd` autostart |
| **Extensions & Testing** | Sprawling legacy plugins & slow full-suite runs | **9 bundled + 1 optional public extensions** (`ext/future/` archives older prototypes); new **3-tier TIA test runner** (`scripts/test.ps1` T0/T1/T2, unified `--case`/`--tag`/`--parallel`, safe worker isolation, `LabmenSimTests` pure-memory simulation) |

---

## Architecture (Lower-Triangular `.NET 11`)

```mermaid
flowchart TB
    subgraph Clients["Four Clients & Persistent Daemon"]
        APP["FuFuCode.App<br/>Avalonia 12.1.3 · Win11 Fluent 2"]
        FUI["FuFuCode.Fui (fui)<br/>SIXEL · KaTeX · 2D Topology"]
        CLI["FuFuCode.Cli (fufucode / ffc)<br/>Headless · Approvals · MCP"]
        WEB["src/web/<br/>Sibling WEB Client in MV3 Extension"]
        HOST["FuFuCode.Daemon (FumoHost)<br/>127.0.0.1 WebSocket IPC v3 · Labmen"]
    end

    CORE["FuFuCode.Core<br/>CapabilityRegistry · locks.json · surfaces.json · SQLite · ExtensionRuntime"]
    IMG["FuFuCode.Imaging<br/>SkiaSharp · Multi-Format Codecs · SIXEL"]
    FUMO["FuFuCode.Fumo<br/>Harness · 9 Primitives · Security · Shadow Git · MCP · Skills"]

    subgraph Kernel["Pure-C# Microkernel"]
        PROTO["FuFuCode.Fumo.Protocols<br/>OpenAI / Responses / Anthropic / Gemini"]
        SCRIPT["FuFuCode.Fumo.Scripting<br/>Jint · LuaCSharp · Roslyn AST Rewriter"]
        K["FuFuCode.Fumo.Kernel<br/>Zero-Dep Capabilities · Scheduler · Event Log"]
        ABST["FuFuCode.App.Abstractions<br/>Pure-BCL Session & Streaming Contracts"]
        REFS["vendor/FuFuReFS<br/>Windows ReFS Block Cloning & Fast Delete"]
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

### Repository Map

| Path | Responsibility |
| --- | --- |
| `src/FuFuCode.Fumo.Kernel/` | Zero-dependency microkernel: capability descriptors, effect flags, `ModelAuthority`, `PermissionGovernance`, scheduler pools, append-only event log |
| `src/FuFuCode.Fumo.Protocols/` | Streaming HTTP/SSE drivers: `openai-completions`, `openai-responses`, `anthropic-messages`, `google-generative-ai`, and `/models` discovery |
| `src/FuFuCode.Fumo.Scripting/` | Budget-guarded in-process dynamic tools (JSON / `Jint` / `LuaCSharp` / Roslyn C# AST rewriter) + built-in Markdown skills |
| `src/FuFuCode.Fumo/` | Agent harness: primitives, meta-tools, prefix-cached loop, compaction + `recall`, Shadow Git, security evaluator, Windows write sandbox, MCP, role templates |
| `src/FuFuCode.Core/` | `AppDataLayout`, `desktop.db`, `FumoHostClient`, `CapabilityRegistry`, `PermissionLockStore` (`locks.json`), `SurfaceStore` (`surfaces.json`), `sdk: 2` extension runtime, browser relay bridge |
| `src/FuFuCode.Daemon/` | Single-instance `FumoHost` daemon + `Labmen/` team runtime (summon, routing, hooks, projection, workspaces, recovery, billing) |
| `src/FuFuCode.App/` / `FuFuCode.App.ExtensionUi/` | Avalonia Desktop App (Win11 Settings Fluent 2, Mica, `SessionIsland`, docking, tray) & extension UI contracts (Windows) |
| `src/FuFuCode.Fui/` / `FuFuCode.Imaging/` | Full-screen terminal workbench (differential renderer, 2D topology, slash commands, Vim subset, diagrams, SIXEL) & image pipeline |
| `src/FuFuCode.Cli/` | Headless CLI (`fufucode` / `ffc`): chat, approvals, settings, Labmen teams, MCP, extensions, toolchains, daemon lifecycle, updates |
| `src/web/` | Sibling browser-hosted session frontend shipped inside the Chrome/Edge MV3 companion (`ext/browser-extension-src/`) |
| `ext/` | Public `sdk: 2` extensions (9 bundled + 1 optional + `fufu-magpie` + MV3 companion); older prototypes live in `ext/future/` |
| `vendor/FuFuReFS/` & `tools/` | Windows ReFS block-cloning library and native C `hostfxr` wrappers supporting atomic `current.txt` pointers |

---

## Installation & Platform Scope (v3.0.0)

| Platform | Assets ([v3.0.0 Releases](https://github.com/iron-water/FuFuCode/releases/tag/v3.0.0)) | Runtime | 3.0 Scope & Notes |
| --- | --- | --- | --- |
| **Windows x64** | `FuFuCode-Native-Setup.exe` / `FuFuCodeNative.zip` / `*-plugins.zip` / `*-Symbols.zip` | **`.NET 11`** (shared under `cli\dotnet\`) | Full **App + FUI + CLI + FumoHost + 9 bundled extensions**, `FuFuReFS`, and Windows `WriteIsolation`. Unsigned installer — verify against `SHA256SUMS.txt`. Open a **new** terminal after install for `fui`, `fufucode`, and `ffc`. |
| **Linux x64** | `FuFuCode-3.0.0-linux-x64.tar.gz` / `*-plugins.zip` / `*-symbols.zip` | **`.NET 11`** (shared under `cli/dotnet/`) | Ships **CLI + FUI + FumoHost + bundled extensions**. Run `./fufucode-linux-x64/install.sh` (no `sudo`) to install to `~/.local/lib/fufucode` and link `~/.local/bin/{fufucode,ffc,fui}`. **Windows-only in 3.0**: Avalonia Desktop App, `FuFuReFS` (Linux uses `shadow-git`), and `WriteIsolation`. Requires x86-64-v2+ and `git` (`libfontconfig1` recommended for FUI rendering). |

- **No Node/Bun/Python required** for core FUMO execution.
- **Upgrading from 1.x**: 2.x/3.x uses append-only `.jsonl` logs and does not migrate 1.x `.json` snapshots. Back up your data directory first.

---

## Quick Start

```sh
# 1. Configure a model endpoint (stores env var name, not raw key)
fufucode settings set --endpoint-url https://api.openai.com/v1 --model gpt-4.1 --api-key-env OPENAI_API_KEY
fufucode status --json

# 2. Launch the full-screen terminal workbench
fui --project .

# 3. Run headless CLI automation (short alias: ffc)
fufucode "Trace this build warning to its root cause and fix it"
ffc sessions list --json

# 4. Desktop App (Windows)
FuFuCode.exe
```

On Linux, credentials prefer FreeDesktop Secret Service (`libsecret`) and automatically fall back to a `0600` local credential file in headless/SSH/WSL environments.

---

## Core Architecture Highlights

### Labmen Multi-Agent Collaboration

- Every member is a resumable `FumoHost` session with its own durable history, model/effort override, permissions ceiling (`child ⊆ parent`), and optional isolated workspace (`FuFuReFS` or `shadow-git`).
- Ordinary sessions expose `team`; enlisted members gain `msg` and `board`. Completion reports default to cursor-based **pull** delivery with unread host notices injected at natural safe points so idle roots aren't flooded.
- App (`F6`) and FUI share an isomorphic **topo** view featuring a Ribbon command bar, floating member Inspector, and sidebar Inbox for `ask`, `approval`, `publish_check`, and conflict resolution.

### CapabilityRegistry: One Table · Two Locks · Five Surfaces

- Tools, skills, extensions, panels, dynamic UI surfaces (`ui.surface.<id>`), and system settings live in one registry with permissive-by-default prefilled values and explicit risk hints.
- Two locks stored in `<dataRoot>/locks.json` (plus `<project>/.fumo/locks.json`):
  - **`Locked` (toggle lock)**: prevents model changes until a human unlocks it.
  - **`Bounded` (range lock)**: restricts enums or numeric bounds; models may adjust freely inside the lock.
- Three gates control model access, prompt visibility (`BuildPromptSummary()`), and lock enforcement.
- **`ask_user(elevations)`**: when blocked by a missing `ModelGrant`, error text names the exact `fumo.model-grant.<flag>` key; models can request elevation via structured `ask_user`, and humans choose **`deny` / `session` / `project` / `global`** in App, FUI, or CLI. Models can never self-elevate.

### Browser Plan A (`agent.browser-use` + `src/web/`)

- The Chrome/Edge MV3 companion (`ext/browser-extension-src/` → `ext/browser-extension-mv3/`) combines browser control and page-context capture behind the official `sdk: 2` extension `agent.browser-use` (zero core bypass, zero volatile URL prompt pollution).
- `src/web/` ships inside the extension as a sibling `FumoHost` client alongside App, FUI, and CLI.
- Includes deterministic build-hash hot reload (`reloadProtocol: 1`), focusless CDP wake for sleeping Edge tabs, and bounded command timeouts.

### Public `sdk: 2` Extension Ecosystem (`ext/`)

| Distribution | Directory | ID | Purpose |
| --- | --- | --- | --- |
| Bundled | `ext/browser-use` | `agent.browser-use` | Chrome/Edge MV3 relay, DOM/ARIA capture & CDP control |
| Bundled | `ext/diagram-drawio` | `diagram.drawio` | Draw.io diagram renderer (extension detail panel only) |
| Bundled | `ext/diagram-plantuml` | `diagram.plantuml` | PlantUML diagram renderer (extension detail panel only) |
| Bundled | `ext/antifufu` | `tool.antifufu` | Multiplexed AntiFuFu MCP bridge |
| Bundled | `ext/sidebar-sessions` | `sidebar.sessions` | Sessions sidebar (headless Core + Avalonia Fluent override) |
| Bundled | `ext/sidebar-info` | `sidebar.info` | FUI session info sidebar |
| Bundled | `ext/sidebar-context` | `sidebar.context` | FUI context & cache-hit sidebar |
| Bundled | `ext/sidebar-plan` | `sidebar.plan` | FUI plan sidebar |
| Bundled | `ext/island-token-meter` | `island.token-meter` | App `SessionIsland` throughput widget |
| Optional ZIP | `ext/headless-ui` | `tool.headless-ui` | Headless UI screenshot/automation tool |
| Companion | `ext/fufu-magpie` | — | Magpie gateway JS plugin (Windows & `FUI on Chrix`) |
| Archived | `ext/future/` | — | Historical/future prototypes (excluded from `.sln` & packages) |

---

## Building, 3-Tier TIA Testing & CI

```sh
# Build the solution (0 warnings policy)
dotnet build FuFuCode.sln -c Release -p:TreatWarningsAsErrors=true

# Package Windows x64 (on Windows) or Linux x64 (on Linux/WSL)
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -AppVersion 3.0.0 -RuntimeIdentifier win-x64
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -AppVersion 3.0.0 -RuntimeIdentifier linux-x64

# T0 (default): changed files -> minimal fast targeted tests (docs-only runs check-docs.ps1, 0 .NET tests)
pwsh -NoProfile -File scripts/test.ps1

# T1: impacted heavy tests + --workspace (auto-escalates shared contracts / unmapped files to T2)
pwsh -NoProfile -File scripts/test.ps1 -Impact

# Target specific suites/cases (all 5 suites support --case, --tag fast|heavy, --parallel N, --list)
pwsh -NoProfile -File scripts/test.ps1 -Suite FuFuCode.Host.Tests -Case "daemon:labmen: deterministic simulation"
pwsh -NoProfile -File scripts/test.ps1 -Suite FuFuCode.Fumo.Tests -Case elevation,permission-locks

# T2: full offline suite via scripts/test-offline.ps1 -MaxParallel 6
pwsh -NoProfile -File scripts/test.ps1 -Full

# Companion JS / WEB checks
(cd ext/browser-extension-src && bun install --frozen-lockfile && bun run typecheck && bun run build && bun test)
(cd src/web && bun test)
node --test ext/fufu-magpie/tests/fufucode.agent.test.js
```

**CI Pipelines**:
- **`.github/workflows/privacy-guard.yml`**: deterministic secret/path check (`scripts/ci/privacy-guard.ps1`) + **Gitleaks `8.30.1`**.
- **`.github/workflows/release.yml`**: driven by `X.Y.Z` in `build/Version.props` — Patch skips release, Minor ships Windows, **Major (`3.0.0`) gates on Linux offline tests then publishes Windows x64 + Linux x64 with verified SHA-256 digest readback**.

---

## Privacy, Security & License

- Tool commands execute with your user account's permissions by default; only trust repositories you control.
- Local `.jsonl` logs and `host.log` may contain sensitive conversation or workspace data.
- Public repository excludes private local docs, deployment scripts, local commercial extensions, and credentials.
- Licensed under [APACHE2.0NC-1.0](LICENSE) — Apache 2.0 terms with an Anthropic exclusion (https://github.com/tacticodotai/apache2.0nc). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
