<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icon/icon-dark.svg" />
  <img src="assets/icon/icon-light.svg" width="72" height="72" alt="FuFuCode" />
</picture>

# FuFuCode

**A local-first coding agent, terminal workbench, and extensible desktop environment powered by the pure-C# FUMO microkernel.**

Give FuFuCode a repository and any OpenAI-compatible, Anthropic Messages, or Google Gemini endpoint. Start a session in the **CLI**, continue interactively inside the **FUI** full-screen terminal workbench (with SIXEL graphics, KaTeX math, TikZ, 15 Mermaid diagram engines, and live diffs), or open the exact same shared **`FumoHost`** session in the **Avalonia Desktop App** with multi-zone docking, the Chrome MV3 companion extension, Labmen teams, and Git/ReFS checkpoints.

**English** · [简体中文](README.zh-CN.md) · [Documentation Wiki](https://github.com/iron-water/FuFuCode/wiki) · [Latest Releases](https://github.com/iron-water/FuFuCode/releases) · [Third-Party Notices](THIRD-PARTY-NOTICES.md)

> **User Handbook (Wiki)**: [Home (中文)](https://github.com/iron-water/FuFuCode/wiki) · [English Quick Start](https://github.com/iron-water/FuFuCode/wiki/English) · [Models](https://github.com/iron-water/FuFuCode/wiki/Models) · [Permissions](https://github.com/iron-water/FuFuCode/wiki/Permissions) · [Desktop](https://github.com/iron-water/FuFuCode/wiki/Desktop) · [FUI](https://github.com/iron-water/FuFuCode/wiki/FUI) · [CLI](https://github.com/iron-water/FuFuCode/wiki/CLI) · [Labmen](https://github.com/iron-water/FuFuCode/wiki/Labmen) · [Workspaces](https://github.com/iron-water/FuFuCode/wiki/Workspaces) · [Extensions](https://github.com/iron-water/FuFuCode/wiki/Extensions) · [FUMO](https://github.com/iron-water/FuFuCode/wiki/FUMO) · [Build & Test](https://github.com/iron-water/FuFuCode/wiki/Build-and-Test) · [Troubleshooting](https://github.com/iron-water/FuFuCode/wiki/Troubleshooting)

---

## Table of Contents

- [Architecture Overview](#architecture-overview)
- [Installation & Runtime Requirements](#installation--runtime-requirements)
- [Quick Start](#quick-start)
- [FUMO Microkernel Deep Dive](#fumo-microkernel-deep-dive)
- [Security, Permissions & Sandboxing](#security-permissions--sandboxing)
- [Dynamic Extensibility: Scripting, Skills & MCP](#dynamic-extensibility-scripting-skills--mcp)
- [Model Protocols, Thinking Effort & Credentials](#model-protocols-thinking-effort--credentials)
- [Shared Host Daemon (`FumoHost`)](#shared-host-daemon-fumohost)
- [Interfaces: Desktop App, FUI & CLI](#interfaces-desktop-app-fui--cli)
- [Labmen Teams and Workspaces](#labmen-teams-and-workspaces)
- [`sdk: 2` Extension Ecosystem (`ext/`)](#sdk-2-extension-ecosystem-ext)
- [Decoupled Install Layout & Data Directory (`AppDataLayout`)](#decoupled-install-layout--data-directory-appdatalayout)
- [Building, Packaging, Testing & CI](#building-packaging-testing--ci)
- [Privacy & Operational Boundaries](#privacy--operational-boundaries)
- [License](#license)

---

## Architecture Overview

FuFuCode separates its core agent runtime, UI clients, background daemon, and extensions along strict lower-triangular dependency boundaries targeting **`.NET 11` (`net11.0`)**:

```mermaid
flowchart TB
    subgraph Heads["Interfaces & Host Processes"]
        APP["FuFuCode.App<br/>Avalonia 12.1.3"]
        FUI["FuFuCode.Fui (fui)<br/>SIXEL + CSharpMath + TUI"]
        CLI["FuFuCode.Cli (fufucode / ffc)<br/>Automation & Headless Entry"]
        DAEMON["FuFuCode.Daemon (FumoHost)<br/>127.0.0.1 WebSocket IPC v3"]
    end

    subgraph FeatureHosts["Feature & Extension Contracts"]
        EXTUI["FuFuCode.App.ExtensionUi<br/>Avalonia Extension Surface"]
    end

    CORE["FuFuCode.Core<br/>Session Persistence, SQLite Metadata, RemoteHostClient, ToolchainCatalog"]
    IMG["FuFuCode.Imaging<br/>SkiaSharp + Pure-C# Codecs + SIXEL"]
    FUMO["FuFuCode.Fumo<br/>Harness, Primitives, Security, Shadow Git, MCP, Skills"]

    subgraph Microkernel["Pure-C# Agent Foundations"]
        PROTO["FuFuCode.Fumo.Protocols<br/>OpenAI / Responses / Anthropic / Gemini"]
        SCRIPT["FuFuCode.Fumo.Scripting<br/>Jint + LuaCSharp + Roslyn Budget Rewriter"]
        KERNEL["FuFuCode.Fumo.Kernel<br/>Zero-Dep Capabilities, Scheduler, Event Log, Bus"]
        ABST["FuFuCode.App.Abstractions<br/>Zero-Dep UI Session & Harness Contracts"]
        REFS["vendor/FuFuReFS (net8.0)<br/>ReFS Block Cloning & POSIX Delete"]
    end

    APP --> EXTUI & CORE & ABST
    FUI --> CORE & IMG
    CLI --> CORE
    DAEMON --> CORE & IMG
    EXTUI --> CORE
    CORE --> FUMO & ABST
    IMG --> FUMO
    FUMO --> KERNEL & PROTO & SCRIPT & REFS
    PROTO --> KERNEL
    SCRIPT --> KERNEL
```

### Repository Map

| Directory / Project | Role | Key Dependencies |
| --- | --- | --- |
| [`src/FuFuCode.Fumo.Kernel/`](src/FuFuCode.Fumo.Kernel/) | Zero-dependency microkernel: capability descriptors, effect flags, scheduler pools, JSONL event storage primitives, service registry, event bus | Pure BCL |
| [`src/FuFuCode.Fumo.Protocols/`](src/FuFuCode.Fumo.Protocols/) | Native HTTP/SSE drivers for `openai-completions`, `openai-responses`, `anthropic-messages`, `google-generative-ai`, and `/models` catalog discovery | `Fumo.Kernel` |
| [`src/FuFuCode.Fumo.Scripting/`](src/FuFuCode.Fumo.Scripting/) | Budget-guarded in-process tool execution (declarative JSON, `Jint`, `LuaCSharp`, Roslyn C# AST rewriter) + built-in Markdown skills | `Fumo.Kernel`, `Jint` `4.18.2`, `LuaCSharp` `0.5.8`, `Microsoft.CodeAnalysis.CSharp` `5.12.0` |
| [`src/FuFuCode.Fumo/`](src/FuFuCode.Fumo/) | Full agent harness: 9 primitive tools, meta-tools, prefix-cached generation engine, compaction + `recall`, Shadow Git history, security evaluator, Windows write sandbox, MCP client, team role templates | `Fumo.Kernel`, `Fumo.Protocols`, `Fumo.Scripting`, `FuFuReFS` |
| [`src/FuFuCode.Imaging/`](src/FuFuCode.Imaging/) | Cross-platform image decoding (`PNG`, `JPEG`, `WebP`, `GIF`, `BMP`, `ICO`, `SVG`, `QOI`, `TGA`, `Netpbm`, `Farbfeld`, `Radiance HDR`, Windows WIC), model image normalization, SIXEL quantizer | `Fumo`, `SkiaSharp` `2.88.9`, `Svg.Skia` `4.0.0` |
| [`src/FuFuCode.App.Abstractions/`](src/FuFuCode.App.Abstractions/) | UI-agnostic session interfaces, timeline rebuilders, and harness contracts | Pure BCL |
| [`src/FuFuCode.Core/`](src/FuFuCode.Core/) | `AppDataLayout`, SQLite metadata store, `FumoHostClient`, WebSocket framing, `CapabilityRegistry`, `PermissionLockStore` (`locks.json`), `SurfaceStore` (`surfaces.json`), `ExtensionCatalog`/`ExtensionRuntime` (`sdk: 2`), `ToolchainCatalog`, `BuildInfo`, browser relay bridge | `Fumo`, `App.Abstractions`, `Microsoft.Data.Sqlite` `11.0.0` |
| [`src/FuFuCode.App.ExtensionUi/`](src/FuFuCode.App.ExtensionUi/) | Shared Avalonia extension surface (`UiExtensionRegistry`, `IWorkspacePage`, file preview plugins, export plugins, widgets) | `Core`, `Avalonia` `12.1.3`, `CommunityToolkit.Mvvm` `8.4.2` |
| [`src/FuFuCode.Daemon/`](src/FuFuCode.Daemon/) | `FumoHost` single-instance localhost WebSocket server owning live sessions, resource pools, extension schedules, browser relay & autostart | `Core`, `Imaging` |
| [`src/FuFuCode.Cli/`](src/FuFuCode.Cli/) | Headless CLI (`fufucode`, short alias `ffc`) covering chat, sessions, approvals, settings, runtimes, extensions, Labmen teams, browser relay, host lifecycle, updates & UI automation | `Core` |
| [`src/FuFuCode.Fui/`](src/FuFuCode.Fui/) | Full-screen terminal workbench (`fui`) with differential surface rendering, slash commands, Vim subset, LaTeX math, Mermaid, TikZ, Typst, charts, SIXEL graphics | `Core`, `Imaging`, `CSharpMath.SkiaSharp` `0.5.1` |
| [`src/FuFuCode.App/`](src/FuFuCode.App/) | Desktop App (`FuFuCode.App`) built with Avalonia Fluent v2 tokens, multi-dock & floating windows, tray, single-instance | `App.Abstractions`, `App.ExtensionUi`, `Core` |
| [`vendor/FuFuReFS/`](vendor/FuFuReFS/) | ReFS block-cloning (`FSCTL_DUPLICATE_EXTENTS_TO_FILE`) and fast bottom-up parallel deletion library (`net8.0`) | Pure BCL + Win32 P/Invoke |
| [`ext/`](ext/) | `sdk: 2` plugins and companion extensions (headless host modules, Avalonia panels, headless UI runner, Chrome/Edge MV3 companion, Magpie plugin) | `Private="false"` host-shared refs |
| [`tools/`](tools/) | Native Windows C binaries: in-process `hostfxr` launcher (`host.c`) supporting atomic `current.txt` pointers + GUI/console subsystem dispatcher (`fufucode.c`) | MinGW / MSVC + `windows.h` |

---

## Installation & Runtime Requirements

| Platform | Package / Entry | Bundled Runtime | Notes |
| --- | --- | --- | --- |
| **Windows x64 (Latest)** | [`v2.4.0` Releases](https://github.com/iron-water/FuFuCode/releases/tag/v2.4.0) — `FuFuCode-Native-Setup.exe` / `FuFuCodeNative.zip` | **`.NET 11`** (shared under `cli\dotnet\`) | Builds from `main` bundle 9 extensions (`sidebar.*`, `diagram.*`, `agent.browser-use`, `tool.antifufu`, `island.token-meter`); optional `tool.headless-ui` is packaged separately. Installer is unsigned; verify with `SHA256SUMS.txt`. Open a **new** terminal after setup for `fui`, `fufucode` and `ffc`. |
| **Linux x64 (Latest Major)** | [`v2.0.0` Releases](https://github.com/iron-water/FuFuCode/releases/tag/v2.0.0) — `FuFuCode-2.0.0-linux-x64.tar.gz` | **`.NET 10`** (v2.0.0 archive) / **`.NET 11`** when built from `main` | No `sudo` required (`./fufucode-linux-x64/install.sh` installs to `~/.local/lib/fufucode` & links `~/.local/bin/{fufucode,fui}`). Desktop App requires a graphical session; CLI/FUI work headless. Requires x86-64-v2+ on x64. |

- **External dependencies**:
  - **Git** is required on `PATH` for FUMO shadow workspace checkpoints and Git worktree forks.
  - FUMO core does **not** require Node.js, Bun, or Python. Optional runtimes (`node`, `bun`, `python`, `git-bash`) can be managed automatically via `fufucode runtime` only when specific plugins or user workflows need them.
  - Builds from `main` use the [Chrome/Edge MV3 companion](ext/browser-extension-mv3/README.md) for browser integration, not an embedded browser.
- **Upgrading from 1.x**: Back up your data directory or test via an isolated `FUFUCODE_DATA_ROOT`. FUMO 2.x writes append-only `.jsonl` event logs and does **not** migrate or resume 1.x `.json` snapshots.

---

## Quick Start

### 1. Configure an Endpoint (FUI, Desktop, or CLI)

Supported protocols: **OpenAI Chat Completions** (`openai-completions`), **OpenAI Responses** (`openai-responses`), **Anthropic Messages** (`anthropic-messages`), and **Google Gemini** (`google-generative-ai`). FuFuCode does not supply models.

**In FUI**:
```sh
cd /path/to/trusted-repo
fui
```
Run `/connect`, pick your provider protocol or a Magpie gateway, enter the base URL and model ID, and configure an API key via Windows Credential Manager or environment variable indirection (`env:MY_MODEL_KEY`). Use `/mode plan` for read-only inspection first.

**In CLI (headless JSON setup)**:
```sh
fufucode settings set endpoint '{"providerName":"local","baseUrl":"http://127.0.0.1:8000/v1","api":"openai-completions","modelId":"your-model-id","apiKeyEnvironmentVariable":"MY_MODEL_KEY"}'
fufucode status --json
```

CLI commands also answer to the short alias **`ffc`** (`ffc status --json`, `ffc chat`) — same binary, less typing.

**In Desktop App**: Launch `FuFuCode.exe` -> **Settings → Models / Network & endpoints**.

### 2. Everyday Workflows

```sh
# Pipe a diff into a one-shot read-only Plan review
git diff | fufucode --new --plan "Review this diff for regressions."

# Continue the most recent FUMO session in this project from CLI or FUI
fufucode --continue "Which test covers the case we just discussed?"
fui --continue

# Cross-interface continuity: inspect sessions in JSON and export transcripts
fufucode sessions list --json
fufucode sessions export <SESSION_ID> --format md -o review.md

# Check & apply GitHub updates with SHA-256 verification and atomic fui/host switching
fufucode update
```

---

## FUMO Microkernel Deep Dive

### Linked Dual History (Conversation Events + Shadow Git Checkpoints)

FUMO maintains two strictly decoupled yet mutually indexed histories:

1. **Append-only Event Log (`KernelEventLog`)**: Every message, tool call, pruned tool result, checkpoint ID, generation boundary, and metadata delta is appended to `sessions/<projectId>/fumo/<sessionId>.jsonl` with a monotonic `Sequence` number. Inline tool images are automatically externalized under `<session>.jsonl.assets/`.
2. **Shadow Git Workspace History (`ShadowGitHistory`)**: Stored separately inside `<dataRoot>/workspace-history/<sha256(key)>` on private branch `refs/heads/history` (using `fumo.lock`), **never modifying your repo's `.git`** and strictly respecting `.gitignore`. It ignores user/system gitconfig, hooks, GPG signing, `core.autocrlf`, and `gc.auto`, and rejects nested gitlinks (`160000`) and directory reparse points.
   - Controlled via CLI (`--checkpoints=auto|on|off`, `--no-checkpoints`), `<project>/.fumo/workspace.json`, or `FumoSettings.Checkpoints` (`auto` default).
   - Automatic size caps apply in `auto` mode (`350,000` files / `2 GiB` in Git repos; `10,000` files / `512 MiB` in non-Git dirs).
   - Every checkpoint carries a `CheckpointId` (`baseline`, `before`, `checkpoint`, `round-checkpoint`, `restore-point`, `restored`, `replayed`) cross-linked to the JSONL event log. Forking a session forks both conversation lineage and the matching workspace checkpoint.

### Prefix Caching & Generation Model ("Push Small, Pull Everything Else")

FUMO treats prompt prefix stability as a first-class invariant:
- **Once per Generation (`BuildGenerationPrompt`)**: The stable system prefix combines the base FUMO prompt, `APPEND_SYSTEM.md`, project instruction files (`AGENTS.override.md` > `AGENTS.md` > `CLAUDE.md` > `GEMINI.md`, up to 32,000 chars), `RULES.md` / `rules/*.md` (`alwaysApply: true` up to 8,000 chars, `globs:` as catalog), and stable capability catalogs (skills, MCP, team role templates, extension sections).
- **Consistent Across Clients & Worktrees**: Workspace paths and volatile turn state are **never** baked into the system prompt prefix. App, FUI, CLI, and worktree clones of the same project share byte-identical prompt prefixes to maximize provider KV-cache hit rates.
- **Append-Only Tail Deltas**: Within a generation, changing working directories, `update_plan` updates, skill/MCP/team template changes, or dynamic tools append lightweight `User`-role `【…】` delta notes at the message tail rather than mutating earlier prompt blocks.
- **Bounded Compaction & Lossless `recall`**: When prompt tokens reach `CompactionThreshold` (`0.85` of model context window, or `PhysicalHistoryChars = 2,000,000` chars when unknown), on context-overflow retry, or via `/compact`, FUMO summarizes older complete history groups, preserves a deterministic `[压缩时保留的状态台账]` (touched files, last 8 shell exit codes, failed tool count, active plan snapshot, and pinned user instructions), trims huge tool results beyond `48 KB` head / `16 KB` tail, and emits `\n[原文：recall from=X to=Y]` pointers so the model can pull exact original events via `recall(from, to)`.
- **`/reload` vs `/kernel rollback`**: `/reload` starts a clean new generation (promoting mounted session tools or candidate renderers into the new prefix); `/kernel rollback` is intercepted pre-hook in the seed layer to revert an active candidate `IContextRenderer` or step back to the previous generation.

### Built-in Tools & Kernel Meta-Tools

All tools declare explicit `CapabilityDescriptor` metadata (`ToolEffect` flags, `ResourceClaim` locks, concurrency pools, `Detachable`, `TrustTier`, and `IsReadOnlyCall`):

| Category | Name | Effects | Key Behavior & Hard Limits |
| --- | --- | --- | --- |
| **Primitive** | `read_file` | `Read` | Line selectors (`path:N`, `:A-B`, `:A+C`, `:-N`, `:1-3,8`), `offset`/`limit` (default `2000`, max `5000`), caps `48 KB` text / `10 MB` read / `8 KB` line; PDF page ranges & images up to `20 MiB` (`16384 px`, `64M px`) normalized cleanly |
| **Primitive** | `write_file` | `Write` | Single file (`append` or overwrite) or atomic multi-file `files[]` with sorted write claims; preserves BOM & line endings (`CRLF`/`LF`); follows targets via `File.Replace`; blocks reserved DOS names (`CON`, `NUL`, `COM1-9`, `LPT1-9`) |
| **Primitive** | `edit_file` | `Write` | Exact text replacement, `edits[]` batch, `start_line`/`end_line` slice, `regex: true`, `replace_all`, or atomic multi-file `files[]`; `100 KB` output cap |
| **Primitive** | `list_dir` | `Read` | Sorted directory listing capped at `500` entries, filtered by security read rules |
| **Primitive** | `grep_search` | `Read` | Ripgrep semantics (`pattern`, `literal`, `multiline`, `glob`, `type`, `ignore_case`, `word`, `only_matching`, `invert_match`, `output_mode`, `context_lines` 0–20, `max_filesize` default `5M`, `cursor`), adaptive parallel scan (32–1024), 30s workspace index excluding `bin`/`obj`/`node_modules`/`.git`/`out` |
| **Primitive** | `glob_files` | `Read` | `.gitignore`-aware pattern matching (`max_results` default `100`, max `1000`) |
| **Primitive** | `run_command` | `Execute` | `pwsh\|powershell\|cmd\|git-bash\|sh\|bash`, timeout `1–3600s` (default `300s`), `40 KB` head/tail output cap, `Detachable`, optional `escalate` + `prefix_rule`, wrapped in Windows Job Object (`KILL_ON_JOB_CLOSE`) or `ISandboxExecutionService` |
| **Primitive** | `update_plan` | `Session` | Up to `50` structured steps (`pending`, single `in_progress`, `completed`) + `2000`-char `notes` |
| **Primitive** | `ask_user` | `Session` | Interactive prompt with `1–4` questions, up to `8` options each, `multi_select`, and `allow_custom` |
| **Meta** | `kernel` | `Session` | `inspect`, `models`, `context`, `permissions` / `search` / `get`, `set_permission` / `set`, `lock` (self-lock/narrow only), `configure` (timeout/threshold/renderer gated by `ModelGrant`), `tighten_approval` |
| **Meta** | `surface` | `Session` | `inspect`, `layout`, `mount`, `update`, `test`, `unmount`, `compile_native` — inspects/arranges App & FUI meta-sidebars and `SessionIsland` slots under `ui.*` locks |
| **Meta** | `script` | `Unknown` | `scaffold`, `test`, `mount`, `unmount`, `call` for dynamic JSON / JS / Lua / C# tools |
| **Meta** | `workspace` | `Write` | `diff(from, to)` and `restore(id)` on Shadow Git checkpoints (requires ancestry verification & creates safety `"before"` checkpoint) |
| **Meta** | `recall` | `Read` | Fetches uncompacted JSONL events by inclusive sequence bounds (`from`, `to`, `offset`, `limit` max `32,000`) |
| **Meta** | `skill` | `External` | `list`, `get`, `upsert`, `delete`, `reload` across layered Markdown skill directories |
| **Meta** | `mcp` | `External` | `list_servers`, `list_tools`, `call`, `upsert_server`, `remove_server`, `toggle_server`, `reload` (pool limit `4`) |
| **Meta** | `team` | `Session` | Summon and coordinate Labmen members, inspect status, and collect results through `FumoHost` |
| **Meta** | `msg`, `board` | `Session` | Team members can exchange messages over connected edges (`ask`/`reply`/`send`/`steer`) and post or read shared notes |

> Deep dive: [FUMO Microkernel & FumoHost (Wiki)](https://github.com/iron-water/FuFuCode/wiki/FUMO)

---

## Security, Permissions & Sandboxing

FuFuCode follows a **geek-tool explicit-responsibility baseline** while providing strict, composable defense layers:

- **Execution Modes & 4-Tier Approval Ladder (`ApprovalLevel`)**:
  - `plan`: Read-only mode (`PermissionMode.Plan`); blocks all non-`PlanSafe` tools inside `ProductionToolDispatcher`.
  - `manual` (`Human`): Interactive confirmation for tool calls (`F2` allow, `F3`/`Esc` deny, `F4` directory grant in FUI; Desktop approval modal/toast; `fufucode approve` in CLI).
  - `rules` (`Rules`): Auto-approves reads, session tools, and `PlanSafe` calls unless explicitly gated by `security.json` rules.
  - `auto` (`Automatic`): Auto-approves internal reads/writes while prompting on external effects (`Execute`, `Network`, `Device`, `Unknown`).
  - `full` (`Full`): Bypasses routine prompts (subject to explicit deny rules and immutable `<dataRoot>` protections).
- **Monotonic Security Guarantees (`ModelGrant` & `KernelPermissions`)**:
  - The model may call `kernel(action="tighten_approval")` to raise requirements, but can **never** relax approvals, weaken `KernelPermissions.Minimum`, edit `<dataRoot>` security files, or disable sandboxing.
  - All host/model authority grants use explicit `ModelGrant` bitflags (`SessionScripts`, `SessionCSharp`, `SaveProject`, `SaveGlobal`, `Parameters`, `Scheduling`, `Timeout`, `Renderer`, `Model`), configured in `<dataRoot>/security.json` and intersected with host ceilings.
- **Policy Evaluator & TOCTOU Re-verification (`SecurityPolicyEvaluator`, `SecurityToolDispatcher`)**:
  - Evaluates path rules (including 10 sensitive presets covering `**/.ssh/**`, `**/.aws/**`, `**/.azure/**`, `**/.gnupg/**`, `**/.kube/**`, `**/.env*`, `**/secrets/**`, `**/*credentials*`, `**/.config/**`, `**/.fumo/**`), command regex/prefix rules, remote/local HTTP rules, blocked binaries, and 5 secret-leakage regexes.
  - Re-checks the live policy snapshot **after** human approval (5-minute approval timeout) to prevent time-of-check/time-of-use drift.
- **Unified Capability Registry & Two-Lock Model (`CapabilityRegistry`, `locks.json`)**:
  - Every exposed setting, policy, grant, and dynamic surface gate is declared once with three governance gates (`ModelExposed`, `PromptVisible`, `Lockable`), optional range bounds (`minimum`/`maximum`/`enum`), and advisory risk notes across `<dataRoot>/locks.json`, `<project>/.fumo/locks.json`, and session self-locks.
  - Unlocked items can be queried or tuned by the model via `kernel(action="permissions" | "set_permission" | "lock")`; human-locked entries or bounds require human unlock in App/FUI Settings (both share the exact isomorphic permission catalog).
- **Optional Windows Write-Restricted Sandbox (`WindowsWriteSandbox`)**:
  - Enabled via `fumo.write-isolation` (`security.json`). Generates a fresh synthetic `SecurityIdentifier`, calls Win32 `CreateRestrictedToken`, creates an isolated `Winsta0\Fumo-<guid>` desktop, grants temporary `Modify | Synchronize` ACLs strictly to the active workspace plus explicit validated `WritableRoots` (rejecting drive roots, home folders, `%TEMP%`, `<dataRoot>`, and reparse points), launches processes suspended, and revokes ACLs immediately on teardown.

> Handbook: [Permissions, Trust & Approval Modes (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Permissions)

---

## Dynamic Extensibility: Scripting, Skills & MCP

### 1. Four In-Process Scripted Tool Languages (`FuFuCode.Fumo.Scripting`)

Layered with strict precedence: `session` > `<project>/.fumo/tools/*.json` (trusted projects only) > `<dataRoot>/tools/*.json`. Scripts communicate strictly via JSON (`input` and return values; `service("kernel"|"events")` and `emit(topic, json)` only when declared in the manifest). After **3 consecutive failures** in a generation, a script tool is automatically disabled until remounted or reloaded.

| Language | Engine / Compiler | Hard Execution Limits | Capabilities & Guardrails |
| --- | --- | --- | --- |
| **`json`** | Pure declarative projector | `128 KB` manifest | Constant / field projection (`requires ModelGrant.SessionScripts`) |
| **`js`** | `Jint` `4.18.2` | `100,000` statements, depth `48`, `8 MiB` alloc, `1000 ms`, `32 KB` source | Strict mode; auto-generates runtime `.d.ts` via `script(action="scaffold", language="js")` |
| **`lua`** | `LuaCSharp` `0.5.8` | Instruction, memory, depth & clock hooks | Zero standard libraries (`io`, `os`, `package`, `debug`, `load`, coroutines stripped); auto-generates EmmyLua annotations |
| **`csharp`** | Roslyn `Microsoft.CodeAnalysis.CSharp` `5.12.0` (C# 15) | Same budget caps injected into loops/methods via `BudgetRewriter` | Compiles `ICSharpTool` against strict AST/type whitelist (`string`, primitives, `Math`, `JsonDocument`, `IScriptServices`); bans `unsafe`, `lock`, `try`, `goto`, lambdas, `dynamic`, extra types; no extra ALC overhead (`fumo.dyn.<name>.g<gen>.v<attempt>`); requires `ModelGrant.SessionCSharp` |

See the built-in [Tool Authoring Skill](src/FuFuCode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md) (`scaffold` -> `test` -> `mount` -> `call`).

### 2. Markdown Skills & Built-in Skill Pack

- **Resolution precedence**: `session` > `<project>/.fumo/skills` > `.agents/skills` / `.claude/skills` (trusted projects & ancestors) > `~/.fumo/skills` / `~/.agents/skills` / `~/.claude/skills` > built-in `<app>/skills`.
- **Built-in skills**:
  - [`fumo-plugin-author`](src/FuFuCode.Fumo.Scripting/skills/fumo-plugin-author/SKILL.md) — workflow & safety rules for dynamic JSON/JS/Lua/C# tools.
  - [`rich-rendering`](src/FuFuCode.Fumo.Scripting/skills/rich-rendering/SKILL.md) — compact syntax reference for FUI GFM+ tables, colors, chemical/LaTeX/Typst formulas, TikZ, 15 Mermaid diagrams, Graphviz, Vega-Lite, WaveDrom, Plot, Venn/UpSet, sized images, and `<audio>` cards.

### 3. Model Context Protocol (`McpGateway`)

- Configured across `<project>/.fumo/mcp.json` (requires project trust + global `trustProjectConfig: true`) and `~/.fumo/mcp.json`.
- Transports:
  - **`stdio`**: Newline-delimited JSON-RPC 2.0 subprocess (`StdioMcpTransport`).
  - **`http`**: Streamable HTTP POST (`HttpMcpTransport`, handles JSON & `text/event-stream`, `Mcp-Session-Id`, `MCP-Protocol-Version: 2025-06-18`).
- Auth: Static Bearer / `tokenEnv` or full OAuth 2.0 (`authorization_code` + S256 PKCE via loopback `http://127.0.0.1:<port>/callback`, or `client_credentials`, tokens cached under `~/.fumo/mcp-tokens/`). Hot config diffing, lazy connection, 5-minute idle disconnect, concurrency pool of 4.

---

## Model Protocols, Thinking Effort & Credentials

| `ModelApi` ID | Endpoint Path | Streaming & Caching Features | Reasoning / Thinking Mapping |
| --- | --- | --- | --- |
| `openai-completions` | `{baseUrl}/chat/completions` | `stream_options.include_usage`, DeepSeek `reasoning_content` round-trip, `deepseek_web_search` / `web_search` fallback | Sends `reasoning_effort` (`off`..`max`) |
| `openai-responses` | `{baseUrl}/responses` | `store=false`, includes `reasoning.encrypted_content` & `web_search_call.action.sources`, schema `strict=false` | `reasoning.effort` (`max->xhigh`, auto-downgrades `xhigh->high` if rejected) |
| `anthropic-messages` | `{baseUrl}/v1/messages` | `anthropic-version: 2023-06-01`, top-level `cache_control: {type:"ephemeral"}`, `eager_input_streaming`, raw thinking `ProviderState` replay | Adaptive `output_config.effort` (Claude 4.6+/5/Fable/Mythos) or `thinking.budget_tokens` (`4k`–`48k` for 3.7/4.x) |
| `google-generative-ai` | `{root}/models/{model}:streamGenerateContent?alt=sse` | Default `/v1beta`, `google_search` grounding tool, `thoughtSignature` `ProviderState` replay | `thinkingConfig.includeThoughts` + `thinkingBudget` (`2048`–`32768`) |

- **Credential chain**: Windows Credential Manager (`FuFuCode.CompatibleEndpoint.<ENV>`) -> process environment variable -> Magpie local loopback gateway (`http://127.0.0.1:3425/v1` with `MAGPIE_API_KEY`, managed cleanly via [`ext/fufu-magpie`](ext/fufu-magpie/README.md)). Model discovery probes `GET /models` via `ModelCatalogClient`.

---

## Shared Host Daemon (`FumoHost`)

All clients (`App`, `FUI`, and `CLI`) talk to a single per-user, per-data-root `FumoHost.exe` daemon (`src/FuFuCode.Daemon`):

- **Transport & Locking**: Exclusive `host.lock` + `<dataRoot>/host/endpoint.json` (`Pid`, `Port`, `Token`, `Protocol=3`, `Epoch`, `StartedAtUtc`). Binds strictly to `127.0.0.1`, accepts only `/fumohost/v1` WebSocket upgrades with constant-time Bearer token check, and rejects browser `Origin` headers (`403`).
- **Seamless Reconnect**: Maintains a `4096`-frame ring buffer (`4–32 MiB` adaptive byte cap) per live session (`HubSession`) so FUI `/update relaunch`, CLI attach, or App restarts resume without breaking active turns.
- **Background Services**: Runs headless `IExtension` plugins, 2-second polled scheduled tasks (`HostScheduleRunner`), browser relay gateway (`HostBrowserRelayService`), shared workspace clone pool (`HostResourcePool`), and opt-in autostart (`HKCU\...\Run` on Windows, `~/.config/systemd/user/` on Linux).

---

## Interfaces: Desktop App, FUI & CLI

### Desktop App (`src/FuFuCode.App`)

- **Fluent v2 & Native Chrome**: Built on Avalonia `12.1.3` + `SkiaSharp` `3.119.4` + `LiveMarkdown.Avalonia` `2.4.3`, custom 48 px titlebar (`SessionIsland` header pill), Mica translucency support, and configurable `MemoryProfile` (software raster fallback & GPU cache bounds).
- **Flexible Workbench**: 3 collapsible dock regions (`Left`, `Right`, `Bottom` with animated transitions & narrow-screen overlay drawers), drag-out **Floating Windows** (single tab or entire dock region, optional `Topmost`, persistent bounds), multi-window shared live session (`window.new` / `window.session`), and **Scratch Workspace** mode.
- **Team, Surface & Extension Panels**: Open **Labmen** (`F6`) with the redesigned Ribbon toolbar, pan/zoom canvas, floating inspector card, lifetime selector (**存活策略**), and unified Notification Center inbox; toggle App/FUI isomorphic permission settings, `MetaSurface` dynamic tabs & `SessionIsland` cards (`island.token-meter`), plus bundled diagram renderers, `agent.browser-use` (with MV3 CDP focus emulation), and `tool.antifufu`. Earlier experimental plugins such as `sidechat`, `cron`, `memory`, `sidebar-jobs`, and `notifications` live in [`ext/future/`](ext/future/).
- **Command Palette (`Ctrl+K` / `Ctrl+Shift+P`)**: Searches actions, open sessions across projects, and settings categories; default global bindings include `Ctrl+P` (files), `Ctrl+J` (bottom dock), and `Alt+Left` (back). Single-instance activation and system tray (`CloseToTray`, session switcher, accent palette). See the [Desktop Guide (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Desktop).

### Terminal Workbench — FUI (`src/FuFuCode.Fui`)

A standalone full-screen terminal IDE (`fui.exe`) documented in full in [`src/FuFuCode.Fui/README.md`](src/FuFuCode.Fui/README.md) and the [FUI Guide (Wiki)](https://github.com/iron-water/FuFuCode/wiki/FUI):
- **Rendering**: Differential `TerminalSurface` at 80 ms animation cadence; CJK width-aware GFM tables with `||`/`^^` spans and inline formulas; alerts, footnotes, TOC, collapsible `<details>`, syntax-highlighted code blocks; **2x SSAA LaTeX** (`CSharpMath.SkiaSharp`) + mhchem `\ce{...}` + bounded macros; **Typst**; **pure-C# TikZ**; all **15 Mermaid** diagram kinds; built-in vector/Unicode **Graphviz DOT, Vega-Lite, Plot, Mindmap, WaveDrom, Relation, Decision Tree, Venn, UpSet** charts; **SIXEL (240-color Floyd-Steinberg) & half-block images** across 15+ formats (`PNG`, `JPEG`, `WebP`, `GIF`, `SVG/SVGZ`, `QOI`, `TGA`, `HDR`, `DDS`, Windows WIC `HEIC`/`AVIF`/`JXL`/`RAW`); and `<audio>`/`*.wav` RIFF cards.
- **Workflow & Keys**: Multi-tab sessions with background wake indicators; MRU frequency-sorted slash commands (`/connect`, `/mode`, `/model`, `/thinking`, `/resume [ID|all]` hiding untouched team member sessions by default, `/fork`, `/team`, `/compact`, `/kernel [reload|rollback]`, `/capabilities`, `/extensions`, `/steer`, `/queue`, `/jobs`, `/diff`, `/attach`, `/paste` incl. multi-format clipboard images, `/transcript`, `/copy`, `/retry`, `/history`, `/tools`, `/plan`, `/context`, `/panel`, `/settings` isomorphic to Desktop, `/doctor [terminal]`, `/update`, `/math-syntax`, `/math-size`, `/quit`, etc.) with scrollback inspection during active dialogs; configurable Enter-to-newline vs Enter-to-send profiles; 17 rebindable chords + built-in **Vim** subset (`Normal`/`Insert`); `@path` `Tab` attachment, `Ctrl+Space` local word completion, `:shortcode:` emoji completion, kill ring, OSC 8 hyperlinks, OSC 52 clipboard, and OSC 777/9/9;4/9;9/BEL alerts.

### Command-Line Interface (`src/FuFuCode.Cli`)

`fufucode` supports interactive REPL, piped CI diffs, JSON automation, and cross-process control (exit codes: `0` ok, `2` usage/arg error, `3` runtime error, `130` canceled):

```text
fufucode [chat] [PROMPT]             Send prompt or enter REPL (--new, -c, -r, -m, -y, --plan, --permission-mode, --max-turns, --thinking, --checkpoints, --project, --session, --app-data, --json)
fufucode status [--json]             Inspect endpoint, sessions, toolchains, and extensions
fufucode commands [--json]           Export command catalog
fufucode open [PATH] [--session ID]  Launch Desktop App on project/session
fufucode sessions <subcommand>       list | show [--live|--offline] | fork | export (--format md|json) | rename | delete | import-claude
fufucode approve <subcommand>        list | accept <id> [value] | reject <id>  (cross-process host approval responder)
fufucode models <subcommand>         list | set <provider/modelId> | thinking [level]
fufucode settings <get|set> [k] [v]  Configure model, thinking, theme, proxy, endpoint/credentials, fumo.* & security.* policies
fufucode runtime <subcommand>        status | install <node|bun|python|git-bash> --from <zip|url> [--sha256] | remove
fufucode extensions <subcommand>     status | enable | disable | reset <id>  (alias: ext)
fufucode changes <list|diff>         Inspect workspace or session-scoped file diffs
fufucode usage show                  Print reported token usage breakdown
fufucode team <subcommand>           help | list | summon | status | send | wait | read_result | board | publish | export | lifetime | mcp | ...
fufucode trust <trusted|untrusted>   Persist project trust decision for scripts/skills/MCP
fufucode browser-relay <subcommand>  install | sync | status | pair | devices [list|revoke] | serve | native-host
fufucode host <subcommand>           status | start | stop | restart | log | autostart [status|enable|disable]
fufucode update [check|apply]        Verify SHA-256 & atomically update components (--component all|fui|host|cli|app)
fufucode diag export [PATH]          Export diagnostic bundle
fufucode ui <subcommand>             snapshot | screenshot | invoke | click | focus | toggle | set  (via optional tool.headless-ui)
```

> Handbook: [CLI Guide (Wiki)](https://github.com/iron-water/FuFuCode/wiki/CLI)

---

## Labmen Teams and Workspaces

These examples require a matching client and FumoHost built from `main` (protocol 3). The Windows `v2.4.0` download uses protocol 2. Run them in a trusted project with a configured model.

```powershell
fufucode team summon --wait "Check test coverage"
'{"action":"summon","tasks":[{"name":"api","prompt":"Summarize public APIs","workspace":"shared_ro"},{"name":"tests","prompt":"Find missing tests","workspace":"shared_ro"}]}' | fufucode team invoke --wait --json
```

- **Follow progress**: Omit `--wait` for an immediate snapshot. `--wait` returns only the new members, in task order. Adding `--timeout 60` stops waiting after 60 seconds without canceling the members. Use `fufucode team list`, `fufucode team status <teamId>` and `fufucode team bill <teamId>` to inspect existing teams. A `?` means usage is unknown; `≥` indicates a known subtotal.
- **Organize**: `fufucode team connect <teamId> <memberId> <otherId>` introduces members. `fufucode team policy <teamId> <memberId>` reads a JSON patch such as `{"requirePublishCheck":true}` from stdin. See `fufucode team help` for more commands.
- **Inspect**: Open Labmen (`F6`) in the desktop app or type `/team` in FUI. In FUI, use `Space` to expand a subtree, `Tab` for the inbox, `L` for lifetime policy and `B` for the bill; in the desktop app, click nodes for the floating inspector, use the Ribbon toolbar for **存活策略** / stats / attach / delete, and open the sidebar inbox for notifications. `A` attaches the current conversation and `D` deletes a whole team, both after confirmation. Opening the topology does not close your existing conversation. If publication checks are enabled, review the exact checkpoint and acceptance criteria in the inbox before confirming.
- **Team lifetime**: In the App, select a team in Labmen, choose **存活策略** (Lifetime), review the effect and confirm. In FUI, open `/team`, press `L`, choose `1`–`4`, then `Y` to confirm or `Esc` to cancel. The choices are `1` auto, `2` run in the background until finished, `3` suspend or `4` cancel the root’s subtasks when the last interactive window closes. Viewing the topology alone does not count as an interactive window.
- **Schedule a new team**: When an extension providing `IScheduleStore` (e.g. the archived [cron](ext/future/cron/) prototype once re-enabled) is loaded, set `AutoRun: true` on a `scheduled-tasks.json` entry. Use `SessionId` for an existing idle session with no team or interactive subscribers, `Prompt` for the team goal, nonempty `Tasks` (e.g. `[{"Prompt":"Check coverage","Workspace":"shared_ro"}]`) and optional `DoneWhen`. The project must already be explicitly trusted. Scheduling can only start a new headless team. `accepted` records `TeamId` and `CreatedMemberIds` as a receipt, not completion or permission to reuse the team. Omit `Tasks` for ordinary single-session delivery; an empty array or failed summon never falls back to it.
- **Isolated work**: A member with `workspace: "fork"` works in a separate branch. `fufucode team publish <teamId> <memberId>` publishes a sealed checkpoint to the team branch, not to the project working tree. See the [Labmen host](src/FuFuCode.Daemon/Labmen/).
- **Export and retry**: A human runs `fufucode team export <teamId>` to fast-forward the bound local Git branch to a new commit without pushing. After an interruption, explicitly rerun the same command. At the original HEAD it rebuilds the export; at the verified export commit it finishes recording that commit without duplicating it. A dirty worktree or index, a different repository or branch, or any other HEAD blocks recovery.
- **Workspace backends**: Labmen uses [FuFuReFS](vendor/FuFuReFS/) when available and a shadow Git repository otherwise. A fork never silently switches to writing the shared project. Run the [ReFS regression script](scripts/test-refs-workspace.ps1) separately with `-DevDrive` to test a specific drive.

> Handbooks: [Labmen Teams (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Labmen) · [Workspaces & Checkpoints (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Workspaces)

---

## `sdk: 2` Extension Ecosystem (`ext/`)

FuFuCode uses a unified **`sdk: 2`** plugin contract (`manifest.json` + `IExtension` + LIFO `IExtensionScope` cleanup):
- **Core vs UI Split**: Headless `fumo` assemblies load in `FumoHost` (never referencing `Avalonia` or terminal types); cross-platform settings and dashboards use pure-data contracts (`ExtensionSettingsSection`, `ExtensionPanel`); desktop-only canvases ship optional `faces.app` assemblies via `FuFuCode.App.ExtensionUi`; standalone CLI tools expose `bin` + `command`. Shared host assemblies are stripped from plugin payloads by [`plugins-catalog.psd1`](scripts/packaging/plugins-catalog.psd1).

For builds from `main`, the catalog's `BundledInNativeSetup` flag controls which plugins ship in the native package. Separate plugin archives are written to `out/ext/`. The [archive](ext/future/) is not a source of installable plugins. See the [Extensions Guide (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Extensions).

| Folder | Extension ID | Version | Entrypoints | Purpose |
| --- | --- | --- | --- | --- |
| [`ext/browser-use`](ext/browser-use/) | `agent.browser-use` | `1.1.0` | `fumo` | Chrome/Edge browser relay & DOM/ARIA/CDP control tools |
| [`ext/diagram-drawio`](ext/diagram-drawio/) | `diagram.drawio` | `1.0.0` | `fumo` | Pure-C# renderer for `drawio`/`mxgraph` fences and `.drawio*` files ([README](ext/diagram-drawio/README.md)) |
| [`ext/diagram-plantuml`](ext/diagram-plantuml/) | `diagram.plantuml` | `1.0.0` | `fumo` | Pure-C# offline PlantUML renderer + optional local CLI fallback ([README](ext/diagram-plantuml/README.md)) |
| [`ext/antifufu`](ext/antifufu/) | `tool.antifufu` | `1.0.0` | `fumo` | Reverse-engineering workbench MCP bridge (`af_*` tools via local Python runtime) |
| [`ext/headless-ui`](ext/headless-ui/) | `tool.headless-ui` | `1.0.0` | `bin` (`ui`) | Optional `Avalonia.Headless` runner for `fufucode ui` snapshots, screenshots, and scripted UI checks |
| [`ext/sidebar-sessions`](ext/sidebar-sessions/) | `sidebar.sessions` | `1.0.0` | `fumo` + FUI + `faces.app` | Project session switcher (cross-platform core panel + Fluent desktop view) |
| [`ext/sidebar-info`](ext/sidebar-info/) | `sidebar.info` | `1.0.0` | `fumo` + `faces.fui` | Session details, model, permissions, and diagnostics (FUI) |
| [`ext/sidebar-context`](ext/sidebar-context/) | `sidebar.context` | `1.0.0` | `fumo` + `faces.fui` | Context usage, compaction, and pending messages (FUI) |
| [`ext/sidebar-plan`](ext/sidebar-plan/) | `sidebar.plan` | `1.0.0` | `fumo` + `faces.fui` | Task plan and progress (FUI) |
| [`ext/island-token-meter`](ext/island-token-meter/) | `island.token-meter` | `1.0.0` | `faces.app` | Live token-rate widget inside the Desktop `SessionIsland` |
| [`ext/browser-extension-src`](ext/browser-extension-src/) -> [`ext/browser-extension-mv3`](ext/browser-extension-mv3/) | `FuFuCode Browser Assistant` | `2.2.0` | Chrome/Edge MV3 | Side panel + 3-pane tab console, zero static content scripts, Chrome Native Messaging (`sh.fufucode.browser`) + pairing relay, Inspect Pro, F12 capture, Teach recorder + GIF export ([README](ext/browser-extension-mv3/README.md)) |
| [`ext/fufu-magpie`](ext/fufu-magpie/) | `fufu-magpie` | `0.2.0` | Magpie JS agent | Syncs Magpie gateway model & effort into FuFuCode's shared `settings.json` ([README](ext/fufu-magpie/README.md)) |

---

## Decoupled Install Layout & Data Directory (`AppDataLayout`)

### Install Topology & Native Host Loaders (`tools/`)

Windows installs and release archives share a single `.NET 11` runtime across all components and support hot-swapping `fui/` and `host/` while sessions stay open:

```text
<InstallRoot>/
├── FuFuCode.exe                  # GUI/CLI trampoline (tools/fufucode-launcher/fufucode.c)
├── FuFuCode.cmd / .ps1           # Shell wrappers
├── cli/
│   ├── FuFuCode.Cli.exe          # In-process hostfxr loader (tools/fufucode-dotnet-host/host.c)
│   ├── fufucode.exe              # Same binary, long CLI name
│   ├── ffc.exe / ffc.cmd         # Same binary, short CLI alias
│   └── dotnet/                   # Single shared .NET 11 runtime
├── fui/
│   ├── fui.exe                   # Reads current.txt atomically
│   ├── current.txt               # -> versions\<id>\fui.dll
│   └── versions/<id>/            # Versioned immutable payload
├── host/
│   ├── FumoHost.exe              # Reads current.txt atomically
│   ├── current.txt               # -> versions\<id>\FumoHost.dll
│   └── versions/<id>/
├── app/
│   ├── FuFuCode.App.exe          # Native hostfxr stub, reads current.txt atomically
│   ├── current.txt               # -> versions\<id>\FuFuCode.App.dll
│   └── versions/<id>/            # ReadyToRun payload, untrimmed for runtime extension safety
├── ext/<plugin-id>/              # Top-level extensions shared equally by App, FUI & CLI
├── licenses/                     # Runtime & third-party notices
└── integrity-native.sha256.json
```

Both `host.c` and `fufucode.c` support an optional `data-root.txt` beside `<InstallRoot>` (overriding `FUFUCODE_DATA_ROOT`) for portable deployments, falling back to `%LOCALAPPDATA%\FuFuCode` on Windows or `$XDG_DATA_HOME/FuFuCode` (`~/.local/share/FuFuCode`) on Linux.

### User Data Root (`<dataRoot>`)

```text
<dataRoot>/
├── settings.json                 # Global settings, endpoint (no raw secrets), security & teamReports toggles
├── security.json                 # Security rules, ModelGrants, WriteIsolation, audit settings
├── locks.json                    # Global CapabilityRegistry lock & range-bound overrides (+ project .fumo/locks.json)
├── surfaces.json                 # Global MetaSurface specs & semantic layout (+ project .fumo/surfaces.json)
├── mcp.json                      # Global MCP servers
├── desktop.db                    # SQLite project trust, workspace & session metadata
├── sessions/<projectId>/fumo/    # Append-only *.jsonl + .jsonl.assets/ + .locks/
├── workspace-history/            # Shadow Git checkpoint repos per workspace hash
├── extensions/<id>/              # Extension config/state (`extensions.json` under agent/)
├── runtime/<id>/                 # Managed optional toolchains (`node`, `bun`, `python`, `git-bash`)
├── host/                         # endpoint.json, host.lock, host.log
├── fui/settings.json             # FUI-isolated terminal preferences
├── teams/                        # <teamId hash>/team.jsonl and rebuildable index.sqlite
├── labmen-workspaces/            # Isolated team branches and checkpoints
├── tools/ & skills/              # Global dynamic tools & Markdown skills
├── exports/ & logs/ & updates/   # Exported transcripts, logs, staged update downloads
└── workspace/                    # Scratch workspace ("work without project")
```

---

## Building, Packaging, Testing & CI

### Prerequisites

- **Core build**: [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (`11.0.100+`, [`global.json`](global.json)) and **Git**.
- **Tests & packaging**: **PowerShell 7 (`pwsh`)**; MinGW (`gcc` + `windres`) or MSVC Build Tools (`cl` + `rc`) for native C host wrappers; **Inno Setup 6** for `FuFuCode-Native-Setup.exe`; **Bun** (`ext/browser-extension-src`) and **Node.js** (`ext/fufu-magpie`) for JS extension builds/tests.

### Build & Run from Source

```sh
git clone https://github.com/iron-water/FuFuCode.git
cd FuFuCode

# Build the solution (core, clients, daemon, public .NET plugins, and tests)
dotnet build FuFuCode.sln -c Release

# CLI smoke check (zero model calls)
dotnet run --project src/FuFuCode.Cli -- status --json

# Start interactive FUI or Desktop App against current repository
dotnet run --project src/FuFuCode.Fui -- --project .
dotnet run --project src/FuFuCode.App

# Build the public .NET plugins separately
dotnet build build/Plugins.Build.csproj -c Release

# Package on Windows (on Linux, use linux-x64 instead)
pwsh -NoProfile -File scripts/packaging/package-native.ps1 -AppVersion "$(dotnet msbuild src/FuFuCode.Cli/FuFuCode.Cli.csproj -nologo -getProperty:Version)" -RuntimeIdentifier win-x64
```

### Offline Verification Suites (`scripts/test-offline.ps1`)

Most test projects are standalone executables using isolated temporary directories (`FUFUCODE_DATA_ROOT`) and local fixtures (no API keys or model quota used; see also [Build & Test (Wiki)](https://github.com/iron-water/FuFuCode/wiki/Build-and-Test)):

```sh
# Build Debug and run the solution's test suites, workspace checks, packaging and available JS tests
pwsh -NoProfile -File scripts/test-offline.ps1

# After the Debug build, rerun Host (includes a separate --workspace job) or headless Avalonia tests
pwsh -NoProfile -File scripts/test-offline.ps1 -NoBuild -Suite FuFuCode.Host.Tests
pwsh -NoProfile -File scripts/test-offline.ps1 -NoBuild -Suite FuFuCode.App.Tests

# Build & test browser extension and Magpie plugin
(cd ext/browser-extension-src && bun install --frozen-lockfile && bun run typecheck && bun run build && bun test)
node --test ext/fufu-magpie/tests/fufucode.agent.test.js
```

### GitHub Actions Workflows

- **[`.github/workflows/privacy-guard.yml`](.github/workflows/privacy-guard.yml)**: Deterministic check (`scripts/ci/privacy-guard.ps1`) + SHA-256 verified **Gitleaks `8.30.1`** scanning tracked files and pushed commits for private paths, credentials, user home paths, and license keys.
- **[`.github/workflows/release.yml`](.github/workflows/release.yml)**: Driven solely by `X.Y.Z` in [`build/Version.props`](build/Version.props):
  - **Patch (`X.Y.Z` -> `X.Y.Z+1`)**: No automated release.
  - **Minor (`X.Y.Z` -> `X.Y+1.0`)**: Builds & packages **Windows x64** (`Setup.exe`, portable zip, symbols, plugins, `feed.json`, `SHA256SUMS.txt`) and verifies GitHub API SHA-256 readback before publishing.
  - **Major (`X.Y.Z` -> `X+1.0.0`)**: Runs full Linux offline regression (`linux-tests`), then builds, packages, verifies, and publishes both **Windows x64** and **Linux x64**.

---

## Privacy & Operational Boundaries

- **Local-first is not air-gapped**: Prompts, active file snippets, and tool outputs included in model turns are sent to your configured model endpoint (and optional MCP servers you enable).
- **Unredacted local event logs**: FUMO intentionally stores exact unredacted JSONL events locally so deterministic `recall` and session replay remain faithful; secrets inside logs/configs are protected by explicit security policies and diagnostic exporters (`fufucode diag export`), so review `.jsonl` transcripts before sharing them externally.
- **Workspaces & Sandboxes**: `workspace(action="restore", id="…")` restores checkpointed files, **not** running processes, external databases, or remote services. **Interactive tool approvals are not a security boundary** — enable Windows write isolation or OS/container isolation when running untrusted repositories.

---

## License

Released under the [MIT License](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and bundled runtime notices for upstream dependencies.
