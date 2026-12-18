# antifufu 设计原则

> 用户 2026-12-18 定调：**以我为主 · 为我所用 · 面向 AI · 理念先进**
> 这四条是一切的仲裁标准：设计分歧时，按此顺序裁决。

## 1 · 以我为主

- **antifufu 是独立主体**：不是 REA 的插件、不是 seep 的附属、不绑任何宿主（Fumo/Pi/DSH 只是"壳"之一）。
- **自己的单一真源**：`setup/tool-registry.json`（工具从哪来）· `core/router`（用谁干活）· `core/evidence`（结果怎么记账）。
- **自己的语言**：工具叫 `af_*`，环境变量 `ANTIFUFU_*`，状态目录 `ANTIFUFU_HOME = C:\Tool\Reverse\Antifufu\data\`。
- **上游只是素材**：seep（骨架/技能/KB）、REA（证据/工作流/账本设计）、dsh-purge（自检/探针/回滚）——能抄的抄，抄不来或用不上的不引依赖。
- **一个人也能跑**：一个 MCP 服务 + 一个 CLI；不要求装任何"邻居"。

## 2 · 为我所用

- **一切引擎皆资源**：r2 · IDA · Ghidra · jadx · apktool · Frida · x64dbg · mitmproxy · angr · ilspy · pe/web/kb —— 谁在谁上，不用谁就退。
- **能力 × 引擎矩阵**：每种能力有候选引擎、质量分与降级链；显式 `engine=` 指定就不做静默替换。
- **能用现成的绝不自己写**：反编译器用 IDA/Ghidra，反编译前端用 jadx；**必须自己控的**（路由、证据、会话、预算）自己写死。
- **缺引擎是常态**：`af_doctor` 标出来，降级并写进 `limitations`，绝不假装成功。

## 3 · 面向 AI

- **工具面是动词，不是菜单**：≈40 个 `af_*`，差异全靠 `engine` 参数。
- **每个结果都是证据信封**：`ok / engine / target{sha256} / facts / limitations / unknowns / confidence / attempts` —— 让模型分得清"看到的、推的、猜的"。
- **契约稳定**：同输入同输出；只读才缓存；副作用显式声明。
- **预算意识**：输出有 cap（`truncated` / `full_output` / `evidence_id` 翻页）；工具族开关（`ANTIFUFU_FAMILIES`）与渐进注册，不把上百工具塞进上下文。
- **失败可说**：错误带 `code` + `hint`（装什么 / 换哪个引擎 / 放宽什么）。
- **工作流只渲染不代跑**：`af_workflow` 给指导文本，执行权在模型。

## 4 · 理念先进

- **Evidence-first**：结论必带局限与未知项；未知项有编号、不会自己消失。
- **Session 化**：Target（sha256）+ Task + EngineSession（Ghidra 只 import 一次的第二轮秒回、IDA 的 session 复用、TTL）。
- **可复验**：clean-room / obligation ledger（后续阶段）—— 结论必须能被"先封好的预言机"在固定语料上复验。
- **逐层证据的 doctor**：registry → path → version → 实跑，每一层给证据，不靠"应该装好了"。
- **家族裁剪 + 渐进目录**（借 REA）：按需暴露，不淹没模型。
- **可回滚**：git + 备份 + 试跑。

## 反面清单（明确不做）

- 不做 186 个工具的大而全；不做 GUI；不做云上传；不绑死任何宿主；不伪造成功；不把"我推的"写成"我看到的"。
