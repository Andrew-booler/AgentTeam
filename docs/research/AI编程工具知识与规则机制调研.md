# AI 编程工具知识与规则机制调研

> 用途：回答三件事——Trae 自身有哪些知识/规则机制、与其他工具同类机制如何对比、跨项目共享知识有哪些工程做法与取舍；结论服务于[文档管理制度](../文档管理制度.md)的跨项目扩展。
> 状态：有效（信息时点 2026-12-18）｜更新：2026-12-18
> 唯一负责：外部机制事实与做法对比 ｜ 不负责：本仓库文档规则（见[文档管理制度](../文档管理制度.md)）、工具选型决定（应进 `docs/adr/`）
> 一句话结论：主流工具只提供"单项目规则 + 本地或账号级偏好 + 有限自动记忆"，没有任何一家提供可审查的跨项目知识库；跨项目共享只能自己用 Git 仓库 + 索引 + 结论卡做，检索升级要等条目数量与真实问答需求越过阈值。

本文只回答用户提出的四个问题。**官方文档（A 类）、社区与厂商自述（B 类）、个人推测（C 类）在文中逐条标注**，来源编号见[第 7 节](#7-参考资料)。产品机制会变化，落地前应复核原文。

## 0. 结论摘要

1. **Trae 有两套规则、一套记忆、一套技能、一套 Hook**：项目规则在 `.trae/rules/`，全局规则在 `~/.trae/user_rules`（Windows 为 `%userprofile%/.trae/user_rules`）；记忆分全局与项目，全部存本地 [T1][T2]。生效方式有"始终/指定文件/智能/手动 `@Rule`"四档，**只有"始终生效"是真自动，其余按条件或按需触发** [T1]。
2. **Trae 没有公开的团队级规则下发，也没有跨设备同步**：官方明确写"记忆数据存储于本地，无法跨电脑共享" [T2]；企业版提供的是**企业技能**与**企业文档集**（管理控制台下发、可设可见范围），不是团队规则库 [T6][T8]。全局规则与全局记忆是"本机所有项目"，不是"账号级"。
3. **`AGENTS.md` / `CLAUDE.md` 在 Trae 里不是默认生效**：必须到"设置 > 规则与记忆 > 导入设置"打开"将 AGENTS.md 包含在上下文中"开关 [T1]。这一点决定了跨工具共用的规则文件不会自动起作用。
4. **上下文压缩是有损摘要，不是记忆**：超出窗口自动触发、可手动"压缩"，新会话清空；文档只说"保留与当前任务相关的关键内容"，**不承诺规则或结论被保留** [T3]。因此任何"必须留住的结论"只能落到文件，不能只活在对话里。
5. **对比三家：Cursor 有 Team Rules（dashboard 强制下发）与账号同步的 User Rules，Claude Code 有企业策略文件与 4 层 `CLAUDE.md`，Copilot 有个人/仓库/组织三级指令**。Copilot Memory 是唯一公开"自动跨仓库复用"的机制，但跨仓库的只有**用户偏好**，仓库事实严格限定在原仓库，且 28 天不用即删 [CU1][CL1][GH2][GH3]。
6. **MCP 记忆服务是"自建知识库"的现成零件，不是治理方案**：官方参考实现把实体-关系-观察存成本地 JSONL 图，路径可配 [MC1]；要跨项目复用必须手动让所有项目指向同一文件或同一服务，它本身不提供评审、版本、过期发现（C 类推断）。
7. **跨项目共享的五种做法里，只有"独立 Git 仓库 + 索引"同时满足可审查、可追溯、低维护**；monorepo 与 submodule 成本高于收益，wiki 会与项目文档双写漂移，向量库是检索组件而非事实源 [CA5][CA6][CA7]。
8. **本场景的最小可行方案是三层**：项目内 `AGENTS.md`（导航）+ Trae 全局规则（只放行为约束）+ 仓库外 `knowledge/` Git 仓库（结论卡 + 索引）；等索引超过约 150 条或每周 5 次以上"找不到"再上全文检索，等出现跨文档多跳问答且有 20–30 条评测题再上向量检索。

## 1. 方法与证据分级

- **A 类**：厂商官方文档、官方 changelog、官方开源仓库 README。
- **B 类**：厂商工程博客与自述数据、媒体报道、社区工具说明；只在缺一手材料时使用。
- **C 类**：基于公开事实的工程推断，未获材料直接证实。
- 查询日期统一记为 **2026-12-18**。中文站（`docs.trae.cn`）与英文站（`docs.trae.ai`）内容基本一致，个别路径写法不同（下文标注）。

## 2. Trae 的知识与规则机制

### 2.1 机制清单（官方文档口径）

| 机制 | 位置 | 作用域 | 加载时机 | 跨项目 | 账号/设备同步 |
|---|---|---|---|---|---|
| 全局规则 | `~/.trae/user_rules`（Windows `%userprofile%/.trae/user_rules`） | 本机所有项目 | 自动 | 是 | 文档未说明同步；Agent 窗口另分"本地/云端"规则，云端规则只对云端任务生效 [T1] |
| 项目规则 | 项目内 `.trae/rules/`，或子目录 `.trae/rules/` | 单项目/单模块 | 按"生效方式"：始终=每次对话；指定文件=提及匹配 globs 的文件；智能=AI 依 description 判断；手动=`@Rule` | 否 | 随仓库走 |
| `AGENTS.md` / `CLAUDE.md` / `CLAUDE.local.md` | 项目根目录 | 单项目 | **需打开导入开关后**才进入上下文；子目录 `AGENTS.md` 仅在该目录文件被读取/提及时生效 [T1] | 否 | 随仓库走 |
| 全局技能 | `~/.trae-cn/skills/`（中国版写法） | 本机所有项目 | 先扫描 `description`，判断相关才加载正文 | 是 | 文档未说明同步 [T4] |
| 项目技能 | `<workspace>/.trae/skills/` | 单项目 | 同上；仅可信目录加载 | 否 | 随仓库走 |
| 全局记忆 | `~/.trae/memory/user_profile.md` | 本机所有项目 | 记忆开关打开后由 AI 自动写入/更新，可手动编辑 | 是 | **明确不同步**：本地存储，无法跨电脑共享 [T2] |
| 项目记忆 | `~/.trae/memory/projects/{project_path}/project_memory.md` | 单项目 | 同上；Agent 窗口仅本地任务与工作树任务生成记忆 | 否 | 同上 |
| 上下文压缩 | 对话内 | 单次对话 | 超窗自动；可手动"压缩"；新会话清空 | 否 | 不适用 [T3] |
| 文档集（个人） | 设置 > 索引与文档 | 本机 | 需 `@Doc`/`#Doc` 手动引用 | 是（同机） | **已于 2026-10-22 客户端下线**，`@Doc` 不可用，改上传附件 [T5] |
| 文档集（企业） | 企业版控制台 | 企业内按可见范围 | `#Doc` 引用；飞书文档会定期重索引 | 是 | 控制台下发 [T6] |
| Hook | 全局/项目 `hooks.json` | 全局或单项目 | 6 个事件：SessionStart、UserPromptSubmit、PreToolUse、PostToolUse、Stop、Notification | 全局 Hook 可跨项目 | 随文件走；可导入 Claude Code Hook [T7] |

### 2.2 三个容易误判的点

1. **"全局"不等于"账号"**。Trae 的全局规则、全局记忆、全局技能都是**本机文件**；换机、重装、清理数据目录就没了。官方对记忆的限制写得最直白："无法跨电脑共享" [T2]。
2. **`AGENTS.md` 不是自动发现**。Trae 支持它，但要在导入设置里显式打开；不开就只是仓库里一个普通 Markdown。（A 类，[T1]）
3. **项目规则支持到模块级**。`.trae/rules/` 最多 3 层嵌套；子目录 `.trae/rules/` 与子目录 `AGENTS.md` 只在相关文件被读取/提及时生效，适合多模块项目，但也意味着**不要指望它跨项目** [T1]。

### 2.3 官方文档没有说明的部分

- **团队规则下发**：个人版与企业版功能清单里没有"团队规则/组织规则"条目，企业侧只有企业智能体、企业技能、企业文档集、企业 Hook [T8]。**结论：目前不存在团队级规则库**（A 类：以功能清单缺失为据；"将来会有"属 C 类）。
- **记忆注入时机与预算**：文档说明如何写入、如何管理，未说明一次会话注入多少、是否截断 [T2]。**属未公开**，不能假设它与 Claude Code 的"200 行/25KB"同类。
- **压缩是否会保留规则**：文档只有"保留与当前任务相关的关键内容" [T3]，**不能据此认为规则与结论不会丢**。
- **跨项目知识的检索**：原 `@Doc` 文档集下线后，Trae 没有公开的"本地知识库检索"能力；企业文档集是唯一仍在文档中的知识库形态 [T5][T6]。

## 3. 其他工具的同类机制

### 3.1 Cursor：四类规则 + 账号级 User Rules + Team Rules 强制下发

- **Project Rules**：`.cursor/rules/*.mdc|*.md`，随仓库版本化，按 globs/description 作用，或 `@rule` 手动引用 [CU1]。
- **User Rules**：全局偏好，**随 Cursor 账号跨设备同步** [CU1][CU4]。
- **Team Rules**：Team/Enterprise 计划在 dashboard 配置，可"Enforce this rule"使成员无法关闭，作用于该团队**所有仓库**；优先级 **Team → Project → User** [CU1]。
- **AGENTS.md**：项目根与子目录均支持，作为 `.cursor/rules` 的简化替代 [CU1]。
- **Remote Rules（GitHub）**：可从任意有权限的 GitHub 仓库导入规则并**保持与源仓库同步**，这是官方提供的"跨项目共享规则仓库"通道 [CU1]。
- **Memories**：从对话中记住事实，**按项目、按用户**存储，Settings 管理；1.0 beta、1.2 GA [CU2]；Automations 另有跨运行持久化的 `MEMORIES.md` [CU3]。
- **旧机制**：根目录 `.cursorrules` 仍支持但将废弃 [CU1]。

### 3.2 Claude Code：四层 `CLAUDE.md` + 路径规则 + 自动记忆 + 插件分发

- **四层记忆**：企业策略（Windows `C:\Program Files\ClaudeCode\CLAUDE.md`）、用户 `~/.claude/CLAUDE.md`、项目 `./CLAUDE.md` 或 `./.claude/CLAUDE.md`、本地 `./CLAUDE.local.md`（建议 gitignore）[CL1]。
- **加载规则**：启动时加载工作目录及其父目录的文件，子目录文件在读写该目录文件时按需加载；内容**拼接而非覆盖**，由粗到细排列；超 200 行会降低遵循度 [CL1]。
- **导入**：`@path` 语法，最多 4 跳；导入**不降低**上下文成本 [CL1]。
- **路径规则**：`.claude/rules/` 支持按路径作用；用户级 `~/.claude/rules/` 对所有项目生效，且**支持符号链接**把共享规则目录挂进多个项目 [CL1]。
- **自动记忆**：`~/.claude/projects/<project>/memory/`，`MEMORY.md` 为索引，**每次会话加载前 200 行或 25KB**；按 git 仓库归属，worktree 共享；可用 `autoMemoryDirectory` 改位置；机器本地 [CL1]。
- **跨项目分发**：插件与 marketplace（含团队 marketplace）可把 skills/rules 装到所有成员 [CL3][CL4]。
- **过期治理**：`/doctor prompt-audit` 会检查指令文件里指向不存在的文件/命令、互相矛盾的条目 [CL1]——这是公开材料里少见的"内置过期检查"。
- **互操作**：仓库有 `AGENTS.md` 时可代替 `CLAUDE.md` 加载 [CL1]。

### 3.3 GitHub Copilot：三级指令 + Memory（含跨仓库用户偏好）

- **仓库级**：`.github/copilot-instructions.md`；**路径级**：`.github/instructions/**/NAME.instructions.md`（带 `applyTo`）；**Agent 指令**：`AGENTS.md`（取目录树最近者）、或根目录 `CLAUDE.md`/`GEMINI.md`，但并非所有 Copilot 功能都支持 [GH1]。
- **个人级**：仅 GitHub.com 上的 Copilot Chat 支持 [GH2]；**组织级**：Copilot Business/Enterprise 由组织所有者设置 [GH2]。
- **优先级**：个人 > 路径级 > 仓库级 > Agent 指令 > 组织；**所有相关指令都会被提供给模型**，只是冲突时按上述顺序取 [GH2]。
- **Copilot Memory**：仓库事实**带引用**，使用时先按当前分支核验引用是否仍成立，只用通过核验的事实；用户偏好只属于本人、**跨仓库生效**；未使用条目 28 天后自动删除；按用户开启 [GH3]。这是目前最接近"自动跨项目知识复用"的公开机制，但复用的只有偏好，不含项目结论。

### 3.4 基于 MCP 的外部记忆服务

- **官方参考 Memory Server**：实体-关系-观察（ERO）知识图，存本地 JSONL 文件，可用 `MEMORY_FILE_PATH` 指定路径，文件目录必须已存在 [MC1]。**它是工具，不是治理**：没有版本、没有评审、没有过期机制；跨项目复用 = 让多个客户端指向同一文件（C 类做法）。
- **Basic Memory**：以 Markdown 为唯一事实源、本地 SQLite 做索引、通过 MCP 双向读写，可直接指向已有 Obsidian 库 [MC2]。形态与本仓库"Markdown + 索引"最接近。
- **Mem0（论文）**：抽取-合并-检索的记忆架构；作者自报在 LOCOMO 上 LLM-as-Judge 相对基线提升 26%，p95 延迟降低 91%、token 成本节省 90% 以上（对比全上下文）[MC3]。**B 类：厂商自评，评测集与场景有限。**
- **社区包**：出现"仓库内 `.mcp/memory.json` 防跨项目污染"与"团队共享图"两类相反取向（B/C 类，证据弱，仅作方向参考）。

### 3.5 横向对比

| 维度 | Trae | Cursor | Claude Code | Copilot |
|---|---|---|---|---|
| 项目级规则 | `.trae/rules/`，四档生效方式，3 层嵌套 | `.cursor/rules`，四档生效方式 | `CLAUDE.md` + `.claude/rules/` | `copilot-instructions.md` + `*.instructions.md` |
| 用户级 | 全局规则（本机） | User Rules（**账号同步**） | `~/.claude/CLAUDE.md`、`~/.claude/rules/`（本机） | 个人指令（仅 GitHub.com） |
| 团队/组织级 | 无团队规则；企业技能/企业文档集 | **Team Rules，可强制** | 企业策略文件、插件 marketplace | 组织指令（Business/Enterprise） |
| 自动记忆 | 全局/项目记忆，本地 | Memories，按项目按用户 | Auto memory，按仓库，200 行/25KB | Memory，仓库事实 + 跨仓库偏好，28 天过期 |
| 跨项目复用通道 | 全局规则/记忆/技能（本机） | Remote Rules（GitHub 同步）、Team Rules | symlink 规则目录、插件 marketplace | 用户偏好自动跨仓库；组织指令 |
| 可机器审计的过期检查 | 无公开机制 | 无公开机制 | `/doctor prompt-audit` | 事实带引用并逐次核验 |
| 上下文压缩 | 自动/手动，有损 | 有 | `/compact`，有损 | 有 |

## 4. 跨项目共享知识的五种工程做法与取舍

### 4.1 定义

1. **独立 Git 仓库 + 索引**：知识单独一仓，入口 `INDEX.md` 一行一条，条目为结论卡；各项目只放链接。
2. **monorepo**：把多个项目并进一个仓库，知识放根目录，用嵌套规则文件分域。
3. **git submodule**：每个项目把知识仓挂成子目录，父仓只记一个 commit SHA。
4. **内部 wiki**：飞书/Confluence 等在线文档，靠目录与权限组织。
5. **知识服务/向量库**：MCP 记忆服务、企业文档集、RAG 服务，按语义召回。

### 4.2 四维度评估

| 做法 | 能否审查与追溯 | 过期如何发现 | 检索成本 | 维护成本 | 适配本场景 |
|---|---|---|---|---|---|
| 独立 Git 仓库 + 索引 | **强**：commit/diff/评审都在一处，结论卡有日期与来源 | 中：靠"复核日期 + 失效条件 + 引用校验脚本"；Claude Code 的 `prompt-audit` 证明可自动查失效引用 [CL1] | 低–中：条目 <200 时读索引即可，`rg` 秒级 | **低**：一处维护，多处链接 | **推荐** |
| monorepo | 强 | 中 | 低 | 高：迁移与工具链改造；单人无协同收益 | 不需要 |
| git submodule | 中：父仓只记 SHA，审查要跨两仓 | **弱**：版本被钉住，忘记 `submodule update` 就是静默过期 [CA5] | 中 | 中–高：一次改动两级提交 | 不推荐用于知识库 |
| 内部 wiki | 弱–中：有版本但难 diff、难评审 | 弱：字节官方材料把"过期文档未清理、命名与版本混乱"列为知识库四大问题 [CA7] | 中：站内搜索不含代码上下文 | 低门槛但易双写漂移 | 不必（单人无协同方） |
| 知识服务/向量库 | 弱：不判断真假，索引是派生物 | 弱：索引过期不自知，只能靠绑定 commit/日期 | **低**（语义召回） | 高：分块、embedding、重建、评测 | 越阈值再上 |

### 4.3 真实团队案例

- **腾讯 TeamAI（开源，MIT，Git 化团队配置）**：把 skills、rules、MCP、learnings、codebase graph、teamwiki 放进 Git 仓库，成员 `teamai init` 一次后自动同步；改动走分支与合并请求评审；README 适配表列出对 Trae 支持 skills/rules/agents/hooks/workflows/env，MCP 与部分能力不支持 [CA1]。这是"独立 Git 仓库 + 同步"最接近本场景的现成实现。
- **mabl（25 名工程师、100+ 仓库）**：在全部下游仓库之上建 "cross repo base" 仓库放通用规则与技能，每个仓库保留自己的 `CLAUDE.md`（仓库定位、依赖、约定、分步流程），另维护 850+ 行、覆盖 79 个仓库的依赖与发布顺序图；作者自述上下文漂移导致的失败从约 40% 降到 5% 以下 [CA2]（**B 类：自述数据**）。要点是"共享层 + 项目层"两级，而不是一份大文件。
- **GitLab Duo**：官方把定制拆成 `AGENTS.md`、`skills/<name>/SKILL.md`、`.gitlab/duo/chat-rules.md`、`mr-review-instructions.yaml`，并建议用 CODEOWNERS 保护这些文件 [CA3]。
- **Cursor / Claude Code / Copilot 的官方通道**：Cursor Remote Rules 从 GitHub 仓库同步、Team Rules 强制下发 [CU1]；Claude Code 用 symlink 把共享规则目录挂进多项目、用插件 marketplace 分发 [CL1][CL3]；Copilot 用组织指令与 Memory 用户偏好 [GH2][GH3]。
- **AGENTS.md 生态**：官方站称 6 万个以上开源项目使用；OpenAI 主仓在写时已有 88 个 `AGENTS.md`（monorepo 嵌套模式）[AG1]。
- **Backstage TechDocs**：5000+ 文档站点、日均约 1 万次访问的 docs-like-code 实践；其 roadmap 仍把"如何提升文档质量"放在 Someday/Maybe [CA4]——规模化的 docs-as-code 也没有自动解决过期问题。
- **Meta**：用 AI 生成 59 个上下文文件并每几周校验路径与覆盖缺口、自动修复过期引用 [CA8]（**B 类：自述**）。说明"上下文文件本身会腐烂"已被工程化对待。

### 4.4 取舍结论

1. **共享层与项目层必须分开**：mabl 的两级结构、Cursor 的 Team/Project 优先级、Claude Code 的用户/项目规则，都在指向同一件事——共享层只放"跨项目不变的行为约束"，项目层放"这个项目是什么"。
2. **能被追溯的共享才有价值**：Git 仓库天然带 commit、diff、评审；wiki 与自动记忆都缺"为什么变成这样"。
3. **过期发现靠字段与检查，不靠记忆**：结论卡必须有复核日期、失效条件、来源；能机械检查的（链接、路径、编号）交给脚本或 Hook。
4. **检索是最后一步**：先有索引，再谈全文检索，最后才是向量。

## 5. 对本场景的建议（单人 + AI 会话 + 多本地项目 + Markdown）

### 5.1 约束回顾

单人维护、无多人协作、多个本地项目、文档以 Markdown 为主、已有[文档管理制度](../文档管理制度.md)（分层、单一事实源、结论卡、提交前 6 条检查）。Trae 侧的现实是：**规则、记忆、技能都是本机文件，压缩会丢对话，`@Doc` 已下线** [T1][T2][T3][T5]。因此"留在 Trae 里的东西"不能当作知识资产，"留在 Git 里的"才是。

### 5.2 最小可行方案（M0，现在就能做）

**三层结构**

| 层 | 位置 | 只放什么 | 不放什么 |
|---|---|---|---|
| 行为层 | Trae 全局规则（`~/.trae/user_rules`），≤8 条 | 中文沟通、证据分级、先读导航再动手、结论不复制只链接、提交前 6 条、禁止事项 | 任何项目事实、目录树、技术栈 |
| 导航层 | 每个项目根 `AGENTS.md`，≤40 行 | `docs/README.md`、状态页、本次相关规范的入口；构建/测试命令；安全边界链接；跨项目库路径 | 架构说明、需求、决策理由 |
| 知识层 | 仓库外 `knowledge/`（独立 Git 仓库） | `INDEX.md`（主题/一句话结论/适用项目/来源/复核日期/状态）+ `items/NNNN-slug.md` 结论卡 | 项目内才成立的事实（那些留在项目 `docs/`） |

**结论卡固定 6 字段**：结论一句话｜适用范围与前提｜证据（代码/测试/来源链接）｜失效条件｜复核日期｜关联条目。与现有"单一事实源 + 结论卡"制度同构，不新增概念。

**读写协议（写进全局规则，3 条）**

1. 会话开始：读 `AGENTS.md` → `docs/README.md` → `status.md`；问题跨项目时再读 `knowledge/INDEX.md`。
2. 写之前先 grep 三个关键词；能在项目内落地就写项目文档；**只有跨项目可复用才进 `knowledge/`**，项目文档只留一行链接。
3. 结论卡过期不删，改 `状态：历史` 并写"被谁取代"。

**必要的两个开关**

- Trae "设置 > 规则与记忆 > 导入设置"打开 **AGENTS.md 包含在上下文中**，否则导航层等于不存在 [T1]。
- 全局规则只写行为约束。写进项目事实会与"每个事实只有一个家"直接冲突，且对所有项目生效，污染面最大。

**校验**

- 现在：沿用[文档管理制度](../文档管理制度.md) §8.2 的 6 条人工检查，加一条"跨项目结论是否只在 `knowledge/` 出现一次"。
- 脚本化后：`scripts/doc-check.ps1` 查相对链接、结论卡必填字段、编号唯一；用 git `pre-commit` 调用；需要"会话级"拦截时用 Trae 的 `Stop` Hook（可阻断结束让 Agent 继续修）[T7]。

### 5.3 升级路径与触发条件

| 阶段 | 触发条件（满足任一） | 做法 | 成本 |
|---|---|---|---|
| M1 全文检索 | 条目 >150；或 `INDEX.md` >60 行；或每周 ≥5 次"找不到"且每次 >2 分钟 | 先 `rg` 全库关键词 + 索引人工维护；再上 SQLite FTS5（内置、零服务），索引不入库，记录构建时的 commit | 低 |
| M2 混合检索 | 出现跨文档多跳问答；且用 20–30 条真实问题测得关键词命中率 <70% | FTS5 + `sqlite-vec` 混合；BM25 保底、向量补语义；索引绑定 commit/日期，不一致就提示"结果可能过期" | 中–高 |
| M3 多机/多人 | 换机、多人协作、需要团队共用 | 私有远程 + TeamAI（README 已适配 Trae）或 Claude Code 式插件分发；企业形态用 Trae 企业文档集 [CA1][T6] | 中 |

**什么时候不该升**：条目 <150 且能 grep 到，就不做向量库；不要把同一个知识库以 submodule 挂进所有项目（版本钉住 + 两级提交）；不要用 wiki 与项目文档双写；不要把向量召回结果当作"结论正确"的证据。

### 5.4 可直接执行的动作（按顺序）

1. 建 `knowledge/` 仓库：`README.md`（规则）、`INDEX.md`（一表）、`items/`（结论卡模板），先搬 3 条已确定且跨项目的结论。
2. 在 AgentTeam 根建 `AGENTS.md`（≤40 行），并在 Trae 打开导入开关，验证"新会话能复述入口路径"。
3. 整理 Trae 全局规则到 ≤8 条，删掉任何项目事实。
4. 结论卡模板与[文档管理制度](../文档管理制度.md) §5.2 顶部摘要对齐，避免两套元信息。
5. 每次会话结束前：新结论进结论卡或进项目状态页/ADR，二选一，不两处都写。
6. 每 10 次会话巡检：失效引用、结论卡复核日期、索引与 `items/` 是否一致（沿用 §8.4 腐化巡检）。

## 6. 一页结论

**五条判断**

1. **没有现成的跨项目知识库可用**：Trae 无团队规则、记忆不跨设备；Cursor/Claude Code 的团队能力是"规则分发"，Copilot Memory 跨仓库的只有偏好 [T1][T2][CU1][CL1][GH3]。
2. **规则是"指令"，不是"知识"**：四家都把规则注入上下文，但都不判断内容真假；规则写错会稳定地错下去 [CU1][CL1][GH2]。
3. **可审查的共享只能落在 Git**：TeamAI、mabl 的两级结构、Cursor Remote Rules 都指向"仓库 + 评审"；wiki 与自动记忆缺追溯 [CA1][CA2][CU1]。
4. **过期必须被设计，不会被自动解决**：唯一公开的内置检查是 Claude Code 的 `prompt-audit`；其余靠字段、引用校验与巡检 [CL1]。
5. **压缩是损耗点**：对话里没落盘的关键结论，压缩后不保证还在；这正好解释了本仓库"同轮收尾、结论卡"的必要性 [T3]。

**行动（本场景）**

| 顺序 | 动作 | 完成标志 |
|---|---|---|
| 1 | 建 `knowledge/` 仓库 + `INDEX.md` + 结论卡模板 | 3 条跨项目结论已入库且在项目内只有链接 |
| 2 | 项目 `AGENTS.md` + Trae 导入开关打开 | 新会话能准确说出入口文档与状态页位置 |
| 3 | 全局规则收敛到 ≤8 条纯行为约束 | 全局规则里搜不到任何项目名与路径 |
| 4 | `doc-check` 覆盖链接、必填字段、编号唯一 | 故意造死链会被 pre-commit 拦住 |
| 5 | 记录首次"找不到"事件 | 出现 5 次后再评估 M1 |

**三个不要做**

- 不要为了"跨项目"把知识库做成 submodule 挂进所有项目。
- 不要用向量库替代唯一出处规则；检索只解决"找得到"，不解决"对不对"。
- 不要把 `AGENTS.md` 写成第二份架构文档，它只做导航与硬约束。

## 7. 参考资料

**Trae 官方**

- [T1] 规则（Rule）：全局/项目规则、四档生效方式、3 层嵌套、子目录规则、AGENTS.md/CLAUDE.md 导入、`scene: git_message` — [docs.trae.ai/ide/rules](https://docs.trae.ai/ide/rules)
- [T2] 记忆：全局/项目记忆的位置、本地存储不可跨设备、自动创建与手动管理 — [docs.trae.ai/ide/memories](https://docs.trae.ai/ide/memories)
- [T3] 上下文压缩：超窗自动触发、手动压缩、新会话清空 — [docs.trae.cn/ide_context-compaction](https://docs.trae.cn/ide_context-compaction)
- [T4] 技能（Skill）：全局/项目技能目录、按需加载、frontmatter 字段 — [docs.trae.cn/ide_skills](https://docs.trae.cn/ide_skills)
- [T5] 通过 @ 引用上下文：`@Doc`、`@Rule`，以及"索引与文档"能力 2026-10-22 下线通知 — [docs.trae.cn/ide_number-sign](https://docs.trae.cn/ide_number-sign)
- [T6] 企业文档集：控制台上传 md/txt/pdf、可见范围、飞书文档定期重索引、`#Doc` 引用 — [docs.trae.cn/enterprise_enterprise-doc-set](https://docs.trae.cn/enterprise_enterprise-doc-set)
- [T7] 通过 Hook 实现自动化：六类事件、全局/项目 Hook、导入 Claude Code Hook — [docs.trae.cn/ide_automate-actions-with-hooks](https://docs.trae.cn/ide_automate-actions-with-hooks)
- [T8] TRAE 企业版功能清单（无团队规则条目；企业技能/企业文档集/企业 Hook） — [docs.trae.cn/enterprise_feature-list](https://docs.trae.cn/enterprise_feature-list)

**Cursor 官方**

- [CU1] Rules：四类规则、生效方式、Team Rules 与优先级、Remote Rules（GitHub 同步）、AGENTS.md、`.cursorrules` 废弃 — [cursor.com/docs/context/rules](https://cursor.com/docs/context/rules)
- [CU2] Changelog：Memories 按项目按用户存储（1.0 beta），1.2 GA — [cursor.com/en-US/changelog/1-0](https://cursor.com/en-US/changelog/1-0)、[1-2](https://cursor.com/en-US/changelog/1-2)
- [CU3] Cloud Agent Automations：跨运行持久化的 `MEMORIES.md` — [cursor.com/docs/cloud-agent/automations](https://cursor.com/docs/cloud-agent/automations)
- [CU4] Rules 帮助页：User Rules 为全局偏好并随账号跨设备同步 — [cursor.com/help/customization/rules](https://cursor.com/help/customization/rules)

**Claude Code / Anthropic 官方**

- [CL1] How Claude remembers your project：四层 CLAUDE.md、加载顺序、imports、`.claude/rules/`、用户级规则与 symlink 共享、auto memory（200 行/25KB）、`/doctor prompt-audit`、AGENTS.md — [code.claude.com/docs/en/memory](https://code.claude.com/docs/en/memory)
- [CL2] Effective context engineering for AI agents：compaction 的定义与取舍 — [anthropic.com/research/effective-context-engineering-for-ai-agents](https://www.anthropic.com/research/effective-context-engineering-for-ai-agents)
- [CL3] Create plugins：插件与 marketplace 分发 — [code.claude.com/docs/en/plugins](https://code.claude.com/docs/en/plugins)
- [CL4] Discover plugins：团队 marketplace（`extraKnownMarketplaces`） — [code.claude.com/docs/en/discover-plugins](https://code.claude.com/docs/en/discover-plugins)

**GitHub Copilot 官方**

- [GH1] Adding repository custom instructions：`copilot-instructions.md`、`*.instructions.md`、`AGENTS.md`/`CLAUDE.md`/`GEMINI.md` — [docs.github.com/en/copilot/how-tos/configure-custom-instructions/add-repository-instructions](https://docs.github.com/en/copilot/how-tos/configure-custom-instructions/add-repository-instructions)
- [GH2] About customizing Copilot responses：个人/仓库/组织三级与优先级 — [docs.github.com/en/copilot/concepts/prompting/response-customization](https://docs.github.com/en/copilot/concepts/prompting/response-customization)
- [GH3] About GitHub Copilot Memory：仓库事实带引用并核验、用户偏好跨仓库、28 天过期 — [docs.github.com/en/copilot/concepts/agents/copilot-memory](https://docs.github.com/en/copilot/concepts/agents/copilot-memory)

**标准与 MCP 记忆**

- [AG1] AGENTS.md：开放格式、6 万+ 项目使用、嵌套约定、OpenAI 主仓 88 个文件 — [agents.md](https://agents.md/)
- [MC1] MCP 参考 Memory Server：实体-关系-观察、本地 JSONL、`MEMORY_FILE_PATH` — [github.com/modelcontextprotocol/servers/tree/main/src/memory](https://github.com/modelcontextprotocol/servers/tree/main/src/memory)
- [MC2] Basic Memory：Markdown 为事实源 + SQLite 索引 + MCP 双向读写 — [basicmemory.com/compare/obsidian](https://www.basicmemory.com/compare/obsidian)
- [MC3] Mem0 论文（arXiv:2504.19413）：抽取/合并/检索，作者自报准确率与成本数据 — [arxiv.org/abs/2504.19413](https://arxiv.org/abs/2504.19413)

**工程案例与取舍**

- [CA1] 腾讯 TeamAI（teamai-cli，MIT）：把 skills/rules/MCP/learnings/teamwiki 放进 Git，init 一次后自动同步，适配表含 Trae — [github.com/Tencent/teamai-cli](https://github.com/Tencent/teamai-cli)
- [CA2] mabl：cross repo base + 每仓 CLAUDE.md + 79 仓依赖图，自述上下文漂移失败率 40%→<5%（B 类） — [mabl.com/blog/how-we-built-a-system-for-ai-agents-to-ship-real-code-across-75-repos](https://www.mabl.com/blog/how-we-built-a-system-for-ai-agents-to-ship-real-code-across-75-repos)
- [CA3] GitLab Duo 定制：AGENTS.md、skills、`.gitlab/duo/`、CODEOWNERS 保护 — [docs.gitlab.com/user/duo_agent_platform/customize/](https://docs.gitlab.com/user/duo_agent_platform/customize/)
- [CA4] Backstage TechDocs：docs-like-code，5000+ 站点，质量提升仍在 Someday/Maybe — [backstage.io/docs/features/techdocs/techdocs-overview](https://backstage.io/docs/features/techdocs/techdocs-overview)
- [CA5] Git 官方文档：Submodules 的定位（第三方库依赖、独立提交）与使用成本 — [git-scm.com/book/en/v2/Git-Tools-Submodules](https://git-scm.com/book/en/v2/Git-Tools-Submodules)
- [CA6] Software Engineering at Google：版本控制与 monorepo 的组织方式 — [abseil.io/resources/swe-book/html/ch16.html](https://abseil.io/resources/swe-book/html/ch16.html)
- [CA7] 字节实践：知识库结构编排与"过期文档未清理、命名与版本混乱"四大问题 — [docs.feishu.cn/v/wiki/L3pkwvwaliQ5qqk64HPcTtFgnye/a1](https://docs.feishu.cn/v/wiki/L3pkwvwaliQ5qqk64HPcTtFgnye/a1)
- [CA8] Meta：AI 生成并定期校验上下文文件（B 类，自述） — [engineering.fb.com/2026/04/06/developer-tools/how-meta-used-ai-to-map-tribal-knowledge-in-large-scale-data-pipelines/](https://engineering.fb.com/2026/04/06/developer-tools/how-meta-used-ai-to-map-tribal-knowledge-in-large-scale-data-pipelines/)
