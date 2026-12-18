# Agent 评测框架与成本/计费体系调研

> 用途：为桌面单 Agent 应用新增“评测（多模型跑同一任务集打分）”与“计费/预算（压低每次成功任务成本）”两件事，提供外部事实、量化证据与可落地的数据模型建议。
> 状态：有效（信息时点 2026-12-18）｜更新：2026-12-18
> 唯一负责：外部事实、来源与工程取舍的依据｜不负责：本项目拍板结论（进 `adr/` 与[需求说明](../需求说明.md)）、实现细节（进专题设计）
> 一句话结论：评测的难点不是跑分而是“把变不了的量固定下来”（任务包、工具集哈希、模型快照、判定器版本、价格表版本）；成本的难点不是省 token 而是“把口径定对”（缓存/重试/失败/判定器都算进分母）——本仓库当前用单一 `CostPer1KTokens` 平摊成本，两件事都做不了。

## 0. 结论卡（10 行）

> 说明：[文档管理制度](../文档管理制度.md) v1 未定义“结论卡”实体，只要求调研顶部有“10 行结论 + 日期 + 来源”。本卡即按该要求产出，可直接摘成一条 ADR，不必再写第二份。

1. **评测框架已收敛出三种范式**：容器内“跑真测试”（SWE-bench / Harbor）、状态比对（τ-bench）、声明式 solver+scorer（inspect_ai / promptfoo）。前两者靠真实环境抗作弊，第三者靠灵活与低成本。
2. **判定器优先级固定**：退出码/文件状态/哈希 > 专用测试脚本 > 带参考答案的 LLM judge > 纯 rubric 打分。MT-Bench 实测：GPT-4 交换位置后一致率仅 65%，Claude-v1 只有 23.8%，纯 rubric judge 不可作主判据 [S19]。
3. **可复现能固定的只有五样**：镜像/环境、代码 baseline、模型快照、工具集与提示词哈希、判定器+价格表版本。`temperature=0` 不保证可复现——非确定性来自服务端 batch 形状，不是采样 [S18]。
4. **评测集本身会腐烂**：OpenAI 已公开停止在 SWE-bench Verified 上报分，理由含污染与饱和 [S33]；任务包必须带版本号并允许退役，不能原地改题。
5. **主流计费是四段价**：输入 / 缓存读（OpenAI、Anthropic 约 0.1x，Gemini 约 0.25x）/ 缓存写（Anthropic 5 分钟 1.25x、1 小时 2x，OpenAI 无独立写入价）/ 输出（含推理 token）。Gemini 的显式缓存还按 token·小时收存储费 [S13][S14][S15]。
6. **流式调用拿不到“事前成本”**：usage 只在流结束（或末尾 chunk）给出；中途取消仍可能按已生成量计费，各厂商政策不同 [S35]。所以必须区分“估算成本”与“结算成本”两个字段。
7. **重复计费的主要来源是重试与取消后的重复执行**；失败请求是否计费取决于状态码与厂商，不能假设为 0。请求级幂等键只在部分厂商可用，不能当通用防线。
8. **对“每次成功成本”影响最大的不是模型选择，而是 harness**：同一批任务只换编排层，实测成本/任务 −41%、token/任务 −38%、质量持平（厂商预印本，需独立复核）[S26]；SWE-agent 自身数据显示，成功运行中位成本 $1.21，失败运行均值 $2.52——失败比成功更贵 [S32]。
9. **路由/级联的收益是真的，但只在分布内**：RouteLLM 报 85% 成本下降（MT-Bench）、FrugalGPT 报 98%（分类/QA）；跨任务分布时正确性预测器准确率只有 0.59，路由器性能普遍掉点 [S21][S22][S30]。桌面单机 app 先做缓存形态与工具裁剪，路由放到最后。
10. **知识沉淀的有效形态是“决策单元 + 状态机”，不是 wiki 页面**：ADR/PEP/RFC/KEP 的共同点是“一条一个文件、状态可迁移、取代关系显式、索引单独维护”；ADR 的 MSR 研究显示约一半仓库只写了 1–5 条就停了，说明门槛在“持续写”而不在模板 [S34]。

## 1. 方法与证据分级

- **A 类**：一手材料。官方文档、官方仓库代码/规范、论文原文、官方工程博客（含其自述数据，标注“厂商自述”）。
- **B 类**：二手材料。第三方总结、媒体转述、产品文档对他人行为的描述；只在没有一手材料时使用。
- **C 类**：推测或工程推断，未获材料直接证实。
- **时效与反软文**：价格为 **2026-12-18 时点** 的页面读数，落地前必须复核并写入价格表 `verified_at`；凡“厂商自述数字”一律标注来源性质，只有单一供应商提供且无第三方复现的结论不进结论卡。

## 2. 开源 Agent 评测框架怎么做的

### 2.1 定位对比

| 项目 | 形态 | 任务定义 | 判定器 | 结果存储 | 主要取舍 |
|---|---|---|---|---|---|
| SWE-bench harness | Python 库 + 每实例 Docker | JSONL：`repo`、`base_commit`、`problem_statement`、`patch`、`test_patch`、`FAIL_TO_PASS`/`PASS_TO_PASS` [S1][S4] | 在容器内应用补丁并跑仓库测试，按测试状态判 PASS/FAIL [S2][S4] | 每实例 report JSON，按 `run_id`+`instance_id` 缓存 [S1] | 抗作弊最强，成本最高（每实例一个镜像）；缓存策略会“吃”掉改动（换补丁必须换 `run_id`）[S1] |
| τ-bench / τ²-bench | 论文 + 参考实现 | 领域策略 + 工具 + 用户指令；用 LLM 模拟用户 [S5][S6] | **终态比对**：任务结束后数据库状态与期望状态一致即成功；另有 `pass^k` 可靠性指标 [S5] | 会话轨迹 + 终态 + 每任务多次试验 | 判据客观、可容纳不同对话路径；但用户模拟器本身随机，必须多次试验 |
| AgentBench | 基准套件 | 8 类交互环境（OS/DB/知识图谱/卡牌等），各自独立环境与指标 [S7，B 类摘要] | 各环境自定义：成功率 / F1 / 对局奖励 | 每环境独立结果 | 覆盖广但不统一；跨环境分数不可直接相加 |
| inspect_ai（UK AISI） | Python 框架 | `@task` = dataset + solver + scorer；dataset 支持 JSON/CSV/HF [S8] | scorer 可组合：精确匹配、模型打分、自定义；支持多 epoch [S8][S9] | 结构化日志（JSON/`.eval`）：含 samples、scores、模型参数、原始 API 调用、token 用量 [S9] | 工程最完整、日志最可审计；生态是 Python，接入 .NET 需跨进程 |
| promptfoo | Node CLI + 库（MIT） | YAML：`prompts`、`providers`、`tests`（含 `vars`、`assert`）[S10] | 断言族：`contains`/`regex`/`javascript`/`similar`（阈值）/`llm-rubric`（可设阈值）[S10] | CSV/JSON/HTML 报告；本地缓存 | 上手最快、适合提示词回归；判定以“断言”为单位，不适合复杂环境态 |
| Harbor / Terminal-Bench 格式 | 任务包规范 | 一个目录 = 一个任务：`task.toml`、`instruction.md`、`environment/Dockerfile`、`tests/test.sh`、`solution/solve.sh` [S12] | 容器内 `test.sh` 退出码 | 每任务独立结果 + 参考解自检 | “任务即目录”最利于版本化与跨框架迁移，适合被借鉴而非整体引入 |
| LangSmith | 商业平台（非开源） | dataset + experiment + evaluator（SDK 开源）[S11] | 代码 evaluator + LLM judge | 平台侧存储与对比视图 | 平台形态，无自托管开源版；不能作为离线/内网依赖 |
| Braintrust | 商业平台 + 开源评分库 | dataset + eval 文件 | `autoevals`（MIT）：factuality/semantic/Levenshtein/LLM judge [S11b] | 平台侧；SDK 可本地跑 | 评分库可单独复用；平台本身闭源 |

**要点**：真正“开源可自托管”的是 SWE-bench harness、inspect_ai、promptfoo、autoevals 与 Harbor 格式；LangSmith、Braintrust 的开源部分只是 SDK/评分库，平台不是。对本项目（离线桌面、.NET）而言，合理做法是**借格式不借运行时**。

### 2.2 任务定义格式：三种，按“判定依据”选

1. **环境+补丁型**（SWE-bench）：任务 = 仓库快照 + 问题描述 + 隐藏测试。判定依赖“跑起来”。
2. **状态型**（τ-bench）：任务 = 初始状态 + 指令 + 期望终态。判定只比终态，不比过程。
3. **包目录型**（Harbor）：任务 = 一份声明式目录（指令/环境/测试/参考解），与运行框架解耦。

桌面 app 的任务本质是“工作区初始文件 + 用户指令 + 验收脚本/文件断言”，属第 3 类；按 Harbor 思路落成目录包即可，不必引入 Docker。

### 2.3 判定器的实现方式与代价

| 判定器 | 实现方式 | 成本/次 | 风险 | 适用 |
|---|---|---|---|---|
| 退出码/测试脚本 | 子进程执行，看 exit code 与输出解析 [S2] | ≈0 | 测试本身写错；环境差异 | 有可执行验收的任务（首选） |
| 文件状态断言 | 路径存在、内容哈希、结构化字段比对 [S5] | ≈0 | 需要稳定的期望值 | 产出物明确的任务 |
| LLM judge（参考答案引导） | 把参考答案与产出一起给 judge，要求先自答再判 [S19] | 一次模型调用 | judge 与被测模型同源偏见、位置偏见 | 开放式文本 |
| LLM judge（纯 rubric） | 仅给评分规则 | 一次模型调用 | 方差大、易被冗长攻击（GPT-4 失败率 8.7%，Claude/GPT-3.5 91.3%）[S19] | 只做趋势参考，不做门禁 |
| 成对比较 | 交换顺序跑两次，只在不一致判 tie [S19] | 两次调用 | 成本翻倍 | 模型 A/B |

补充量化：judge 成本并不必然贵——一项系统评测显示中端模型加去偏策略（71.0% 与人工一致，κ=0.549）比最强前沿 judge（69.5%）更准，单次约 $0.001 vs $0.015 [S20，预印本]。含义：**judge 选型应按“与人工一致率/单价”选，而非按模型档次**；并且 judge 成本必须计入评测总成本。

### 2.4 结果存储与对比

可复用的最小事实（取自 inspect_ai 日志与 SWE-bench report 的交集 [S1][S9]）：**运行级**记任务集版本、模型与参数、harness 版本、总 token、总成本；**样本级**记任务 id、epoch、输入输出、判定器 id+版本、分数、错误、耗时、token、成本、轨迹引用；**对比**只允许“同任务集版本 + 同 harness 版本 + 同判定器版本”之间进行，跨版本必须显式标注。

SWE-bench 的一个真实教训：结果按 `run_id`+`instance_id` 缓存，改了预测补丁但沿用旧 `run_id` 会导致“看起来没重跑” [S1]。**评测结果必须以配置摘要为主键的一部分**，不能只按任务 id 存。

### 2.5 可复现：能固定什么，不能固定什么

| 项 | 能否固定 | 说明与证据 |
|---|---|---|
| 容器/环境镜像摘要 | 能 | SWE-bench 用 Docker 保证跨平台一致 [S1]；本机等价物是“临时工作区快照 + 依赖版本” |
| 代码 baseline | 能 | `base_commit` 或任务包 git commit [S1] |
| 模型快照 | 能 | provider 的模型 ID 版本（不是别名）；能拿到 `system_fingerprint` 时一并记录 |
| 工具集哈希 | 能 | 工具名 + schema + 描述 + 系统提示的规范化 JSON 的 SHA-256；改一个描述就是新配置 |
| 判定器与价格表版本 | 能 | judge 模型+提示词版本；`price_book` 版本 [S19] |
| `temperature=0` 的输出 | 不能 | 服务端 batch 形状变化导致浮点归约不同，API 与自建 vLLM/SGLang 都不保证逐位一致 [S18] |
| 用户模拟器行为 | 不能 | τ-bench 用 LLM 当用户，必须多次试验并用 `pass^k` 表达稳定性 [S5] |
| 供应商侧缓存命中 | 不能 | 依赖前缀与 TTL，属运行时状态；只能记录不能固定 [S24] |

工程结论：**不追求“跑一次可复现”，而是“配置可复现 + 分布可比”**——固定上述五项，跑 k 次（k=3~5），报均值与 `pass^k`。

### 2.6 评测集自身的腐烂

- OpenAI 公开说明不再评估 SWE-bench Verified，原因包括污染与饱和 [S33]。
- 含义：任务集要有 `suite@1.0.0` 语义化版本、`retired` 状态与“退役原因”字段；题面泄漏到训练集后只能退役，不能靠改分数掩盖。

## 3. token 计费与成本口径

### 3.1 定价结构（2026-12-18 读数，必须复核）

| 维度 | OpenAI 旗舰 | Claude Opus 档 | Gemini |
|---|---|---|---|
| 输入 | $5 / MTok | $5 / MTok | 见官方页；输出价含 thinking token |
| 缓存读 | $0.50 / MTok（约 0.1x） | $0.50 / MTok（0.1x） | 隐性缓存约 0.25x（第三方转述） |
| 缓存写 | 无独立写入价（自动前缀缓存） | 5 分钟 1.25x、1 小时 2x | 显式缓存另收存储费：约 $0.50 / MTok·小时（2027-01-01 起 $1.00） |
| 输出 | $30 / MTok | $25 / MTok | — |
| 批量折扣 | 有（另计） | 全部按 50% 计费 | — |
| 缓存最小长度 | 约 1024–2048 token（按模型） | 1024–4096 token（按模型） | 1028/2048 token（第三方转述） |

来源：[S13][S14][S15][S17]。**这是“四段价 + 两系数（批量、长上下文）”结构，不是“输入/输出两段价”。** 任何成本模型若只有 `input`/`output` 两列，缓存与长上下文都会算错。

工程侧参考实现：LiteLLM 的 `model_prices_and_context_window.json` 把每模型的价格、上下文长度、能力放一张 JSON 表，按 token 单价记录 [S17]。两个坑值得抄进设计：①其文档明确写“随包发布的规则不含价格，未映射模型必须自己补”，即**价格表必须可人工覆盖**；②默认从 GitHub 拉最新表，离线环境要落地成本地文件——桌面 app 天然离线，必须内置并版本化。

### 3.2 缓存命中如何计费

- 计费发生在两侧：**写入**（首次存储，Anthropic 有溢价）× **读取**（后续命中，打折）[S13]。
- 命中条件是“**前缀完全一致**”且超过最小长度；任何前缀变化（系统提示、工具 schema 顺序、历史改写）都会导致 miss [S24]。
- 缓存有 TTL：5 分钟档对“人机交替、思考几分钟”的桌面场景经常失效；1 小时档写入价翻倍到 2x，只有复用次数够多才划算。
- 实证：在 DeepResearch 类多轮任务上，缓存把 API 成本降 41–80%、TTFT 降 13–31%；但“朴素全上下文缓存”反而可能增加延迟，有效做法是**把动态内容放在系统提示末尾、排除动态工具结果** [S24，预印本，三厂商 500+ 会话]。
- 与本项目的冲突点：**上下文压缩会改写历史前缀 → 必然 miss**。压缩节省的输入 token 与缓存失效的代价必须在同一张账单上比较，不能只看“压缩后 token 变少”。

### 3.3 流式调用的成本估算

- usage 在流结束才给出（Anthropic 在 `message_start`/`message_delta` 分两段给，OpenAI 需显式开启流式 usage 回传——**具体字段名与开关须按当前官方文档核对**，见 §7）。
- 可落地的三段式：
  1. **事前估算**：输入 token ≈ 提示词 + 历史（用与模型匹配的 tokenizer 或本项目现有 `TokenEstimate`，误差 ±10–20%）；输出按 `MaxOutputTokens` 上限估最坏值，用于预算闸门。
  2. **流中估算**：每收到一个 delta 累加字符数 / 4（或 tokenizer 增量），乘以单价，得到“已花”；用于 UI 实时显示与早停判断。
  3. **结算**：流结束时用 provider 返回的 usage 覆盖估算值，并记录“估算 vs 结算”的偏差，用于校准估算系数。
- 取消/断流的计费：不同厂商不同——有网关文档记录“OpenAI 取消仍按完整 completion 计费、Azure/Vertex 不计费、Anthropic 等按已生成部分估算” [S35，B 类网关文档]；腾讯云明确“已生成但未输出的 token 也计费”、Novita 写明断连仍按实际用量计费 [S35，A 类厂商文档]。**结论：取消必须按“可能计费”记账**，并允许事后用账单校正。

### 3.4 常见坑

| 坑 | 表现 | 处理 |
|---|---|---|
| 重试重复计费 | 超时重试，两次都被服务端执行 | 每次尝试单独记 `attempt` 与成本；只对可重试错误重试；有幂等键的厂商才用幂等键 |
| 失败请求是否计费 | 4xx 一般不计费，5xx/超时/断流常已产生算力 | 不假设“失败=0 成本”，单列 `cost_failed_calls` |
| 推理 token | 推理模型的思考 token 按输出计价 | usage 里单列 `reasoning_tokens`（OTel 语义约定已有该字段）[S16] |
| 缓存写溢价 | 一次性长提示写入缓存，反而不如不写 | 按“预计复用次数 × 折扣”决策；桌面短会话默认不写 1h 档 |
| 压缩导致缓存失效 | token 省了、账单没降 | 压缩决策纳入成本模型，量化后再开 |
| 价格表漂移 | 单价一变，历史成本不可复算 | 每次调用存 `price_book_id` + 单价快照；[契约评审材料](../契约评审材料.md) §9 已指出该风险 |
| 别名/快照混用 | `model` 写别名，半年后同名字指向新模型 | 记录解析后的实际模型 ID 与 `system_fingerprint` |
| 货币与精度 | 用 double 累加美元 | `decimal`，内部以“微美元”整数存；汇总再做四舍五入 |

### 3.5 数据模型建议（价格表 + 用量记录 + 运行汇总）

```sql
-- V3 迁移草案（SQLite，与现有 StorageSchema 风格一致）
CREATE TABLE price_books (
  id TEXT PRIMARY KEY,            -- 如 pb-2026-12-18
  effective_from TEXT NOT NULL,
  currency TEXT NOT NULL,         -- USD
  source_url TEXT NOT NULL,
  verified_at TEXT NOT NULL,      -- 人工核对时间，缺失即视为不可信
  notes TEXT NULL
);

CREATE TABLE model_prices (
  id TEXT PRIMARY KEY,
  price_book_id TEXT NOT NULL REFERENCES price_books(id),
  provider_id TEXT NOT NULL,      -- 对应 ProviderProfile.Id
  model_pattern TEXT NOT NULL,    -- 支持前缀/通配，解析时最长匹配
  input_per_mtok TEXT NOT NULL,       -- decimal 以字符串存，避免浮点
  output_per_mtok TEXT NOT NULL,
  cache_read_per_mtok TEXT NULL,
  cache_write_5m_per_mtok TEXT NULL,
  cache_write_1h_per_mtok TEXT NULL,
  batch_multiplier TEXT NULL,         -- 0.5
  long_context_threshold INTEGER NULL,
  long_context_multiplier TEXT NULL,
  min_cacheable_tokens INTEGER NULL,
  UNIQUE(price_book_id, provider_id, model_pattern)
);

CREATE TABLE model_calls (
  id TEXT PRIMARY KEY,
  run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
  step INTEGER NOT NULL,
  purpose TEXT NOT NULL,          -- main / compaction / judge / title
  provider_id TEXT NOT NULL,
  model TEXT NOT NULL,            -- 解析后的实际模型 ID
  request_digest TEXT NOT NULL,   -- 规范化请求哈希（复现与缓存分析用）
  input_tokens INTEGER NOT NULL,
  cached_read_tokens INTEGER NOT NULL DEFAULT 0,
  cache_write_tokens INTEGER NOT NULL DEFAULT 0,
  output_tokens INTEGER NOT NULL,
  reasoning_tokens INTEGER NOT NULL DEFAULT 0,
  price_book_id TEXT NOT NULL,
  price_row_id TEXT NOT NULL,
  cost_usd TEXT NOT NULL,         -- 结算成本
  cost_estimated_usd TEXT NULL,   -- 流中估算值，用于校准
  latency_ms INTEGER NOT NULL,
  ttft_ms INTEGER NULL,
  finish_reason TEXT NOT NULL,
  http_status INTEGER NULL,
  attempt INTEGER NOT NULL DEFAULT 1,
  retry_of TEXT NULL,
  billable INTEGER NOT NULL DEFAULT 1
);
CREATE INDEX ix_model_calls_run ON model_calls(run_id);

CREATE TABLE run_cost_summary (
  run_id TEXT PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
  calls INTEGER NOT NULL,
  input_tokens INTEGER NOT NULL,
  cached_read_tokens INTEGER NOT NULL,
  output_tokens INTEGER NOT NULL,
  cost_total TEXT NOT NULL,
  cost_failed_calls TEXT NOT NULL,
  cost_retries TEXT NOT NULL,
  cost_compaction TEXT NOT NULL,
  cache_hit_ratio TEXT NOT NULL,
  outcome TEXT NOT NULL             -- completed / failed / aborted
);
```

对应的领域记录（与 `Domain.cs` 现有风格一致）：

```csharp
public sealed record ModelCallRecord(...);   // 字段同上表，decimal 字段用 decimal
public sealed record PriceBook(string Id, DateTimeOffset EffectiveFrom, string Currency,
    string SourceUrl, DateTimeOffset VerifiedAt, string? Notes);
public sealed record ModelPrice(...);        // 一段价一个记录，不做 if-else 硬编码
public sealed record RunCostSummary(...);
```

三个设计约束：

1. **价格是数据不是代码**。现在 `LoopOptions.CostPer1KTokens` 是单值平摊，既不分输入/输出，也不认缓存；改成“按 `provider_id`+`model` 查价格行”，并允许用户在设置里覆盖。
2. **Run 上的 `CostEstimate` 保留但改语义**：它只是估算/展示值，结算值以 `run_cost_summary` 为准；`Run` 增加 `PriceBookId`（或只在 call 级记录，汇总时反查）。
3. **`ModelUsage` 需要扩展**：现状只有 `InputTokens/OutputTokens`（[ModelContracts.cs](../../src/AgentTeam.Model/ModelContracts.cs) L49），拿不到缓存读/写与推理 token；建议增加可选字段（默认 null），解析不到就记 0 并在 `model_calls` 标 `usage_incomplete`，不猜。

### 3.6 指标定义（“每次成功成本”必须写清分母）

| 指标 | 公式 | 口径要点 |
|---|---|---|
| 每次成功任务成本 CPST | Σ 全部尝试成本（含失败、重试、压缩、judge）/ 成功任务数 | 分母是**任务**不是调用；一次任务可能 40 次调用 |
| 单次尝试成本 | 该 Run 的 `cost_total` | 失败 Run 也要计入 CPST 分子 |
| 重试溢价率 | `cost_retries / cost_total` | 反映超时/限流治理水平 |
| 缓存命中率 | `cached_read_tokens / input_tokens` | 分母含缓存读，否则会 >100% |
| 预算中止率 | `BudgetExceeded / 全部 Run` | 过高说明上限太紧或任务太难 |
| 判定成本占比 | judge 成本 / 评测总成本 | 防止“评测比被测还贵” |
| pass^1 / pass^k | 单次成功比例 / 连续 k 次全成功比例 | τ-bench 定义；84% pass^1 可掩盖 70% pass^4 [S5] |
| 每解决任务 token | tokens / resolved tasks | 跨模型比较时比“总 token”更有意义 [S28]；Anthropic 官方即用“$0.12/解决任务”这类口径 [S40，自述] |

## 4. 成本感知的 Agent 设计

### 4.1 有量化证据的做法

| 手段 | 证据 | 量级 | 边界/代价 |
|---|---|---|---|
| 编排层（上下文装配、工具面、轮次顺序） | 同一 22 任务、6 个模型，只换 harness [S26，厂商预印本] | 成本/任务 −41%，token −38%，墙钟 −44%，质量持平；每个模型都便宜 33–61% | 单一厂商参与、样本小（22 任务），质量差异是“方向性”；需自己复跑 |
| 缓存形态纪律（稳定前缀、动态后置、排除动态工具结果） | 3 厂商 500+ 会话 [S24，预印本] | 成本 −41~80%，TTFT −13~31% | 需≥最小缓存长度；朴素全量缓存可能变慢 |
| 工具输出裁剪/工具过滤 | 多轮编码 agent 成本归因 [S27，预印本] | 工具过滤固定省 ~21K token/轮；内容压缩累计收益呈二次增长 | 压缩会改变成功率，收益不能只看 token |
| 上下文压缩 | 100 个 SWE-bench Verified 任务、556 会话 [S28，预印本] | 长会话解决率 41%→53%（+12.3pp），总 token 持平、每解决任务 token −13% | 短会话无收益；另一系统性研究（≈35,000 次运行）发现“token 更少 ≠ 更便宜/更快”，某些策略耗时 +20~80% [S25] |
| 模型路由 | RouteLLM [S21] | MT-Bench 成本 −85%（保 95% GPT-4 质量）；MMLU −45%、GSM8K −35% | 需偏好数据训练；跨分布掉点（见 §4.2） |
| 级联（cascade） | FrugalGPT [S22] | 匹配最佳单模型性能下成本最多 −98%（分类/QA） | 依赖廉价“判官”且判官本身有错；多步工具任务难判 |
| 按难度分档（effort/档位） | Uber 自有 PR 评测 [S31，厂商博客] | 最高档成本 2.1x，分数 +0.013（在 ±0.035 噪声内）；某模型 medium 与最高档同分 | 结论绑定其任务集；说明“默认拉满”通常不划算 |
| 单 agent 优于多 agent（成本维度） | Anthropic 自述 [S23，厂商博客] | 多 agent 系统 token 约为单 agent 的 3–10x（其研究系统约为 chat 的 15x） | 质量确有提升（其内部评测 +90.2%），但成本不可摊薄 |
| 早停 | StopLoss / 探针级联 / AgentStop [S29，预印本] | AgentStop 省 15–20% 能耗，效用 <5% 下降 | 误杀“会成功的慢任务”；需要校准与召回控制 |

### 4.2 只是理论好听 / 证据不足

- **“路由一定省钱”**：跨任务分布时正确性预测器平均准确率仅 0.59；kNN 路由器掉点最小（−2.63），复杂学习型可达 −6.67，LLM 当路由器在代码/数学子集更弱 [S30]。桌面 app 任务高度多样，路由要先有评测集才能谈。
- **“压缩一定更便宜”**：token 降 1/3 的策略在同模型上可慢 20–80%，且“成功率相近但解的是不同题” [S25]。
- **“缓存一定省钱”**：写入溢价 + TTL + 前缀变化三者叠加时可能倒挂；朴素全上下文缓存在部分厂商上增加延迟 [S24]。
- **“用 LLM judge 判一切”**：纯 rubric judge 有位置/冗长/自我偏好三类偏差，GPT-4 位置一致率 65%，其余更低 [S19]。
- **“多 agent 摊薄单任务成本”**：方向相反，协调消息与上下文复制放大 token [S23]。
- **“effort 拉满更稳”**：自有任务上最高档常落在噪声内 [S31]。

### 4.3 对本项目的优先级

先做**不改变任务成功率**的三件事（缓存形态、工具输出裁剪、编排顺序），再做需要评测集支撑的事（压缩策略、路由），最后才是早停与级联——后两者一旦误判会直接降低成功率，而“每次成功成本”的分母会同步恶化。

## 5. 研究型工作的知识沉淀（补充小节）

### 5.1 开源社区的实际形态

| 形态 | 代表 | 机制要点 | 对本项目的可迁移点 |
|---|---|---|---|
| ADR | Nygard 提议、`adr.github.io` 工具链；MSR 研究 [S34] | 一条决策一个文件；`Status: Proposed/Accepted/Superseded`；只增不改 | 本仓库 `docs/adr/` 已如此，保持 |
| PEP | Python | 状态机 Draft→Accepted→Final/Superseded；PEP 0 单独维护索引与状态 | “索引只写状态与链接，不复制结论” |
| RFC | IETF | 头部 `Obsoletes/Updates`，形成取代链 | 我们的“被取代：<新文档>”等价物 |
| KEP | Kubernetes | 每条增强提案带阶段门（alpha/beta/stable）、跟踪 issue、毕业条件 | 适合“评测集版本”与“价格表版本”这类有生命周期的资产 |
| Tech Radar | Thoughtworks | 分 ring（Adopt/Trial/Assess/Hold），每条附“移动时间” | 给“结论卡”加一个“半衰期”字段，到期必须复核 |

共性：**决策单元独立成文件 + 状态可迁移 + 取代关系显式 + 索引单独维护 + 有时间语义**。注意 MSR 研究的冷水：ADR 采用率仍低，约一半使用 ADR 的仓库只写了 1–5 条——模板不是瓶颈，持续写才是 [S34]。

### 5.2 为什么多数团队的 wiki 会腐烂

可证实的机制（综合 [S34] 与[技术文档管理制度调研](技术文档管理制度调研.md)）：

1. **写作与工件解耦**：决策写在 wiki，代码在仓库，二者没有同一提交约束；本仓库《技术文档管理制度》§7 的“同轮收尾”就是针对这一点。
2. **无 owner、无触发事件**：只有“想起来了才更新”，没有“改契约必须改这页”的机制；ADR 行动研究报告的失败项正是“分布式组件的文档仍无人管”[S34]。
3. **多处事实源**：复制粘贴后必然分叉；同一份知识文档两份副本 MD5 相同即已注定漂移（见[文档管理制度](../文档管理制度.md) §4.2 反例）。
4. **无过期语义**：没有“截至某日有效”“被谁取代”，读者无法判断可信度；本仓库用`状态：有效/历史/废弃`解决。
5. **激励错位与门禁缺失**：写文档被奖励、维护不被奖励，AI 生成进一步放大产量而不同步所有权；而能自动查的只有链接、锚点与生成物同步，文风与正确性查不了，于是腐烂无人发现。

需要打折的数据：网上流传“18 个月后 47.2% 的内网 wiki 页面陈旧”“平均搜索首条结果 2.1 年”等数字，均来自厂商内容营销页，无方法与样本说明，属 **C 类**，只能当“存在该问题”的旁证，不能引用为量化结论 [S38]。可引用的量化事实见本仓库已有调研（仓库级过期引用比例、AI 生成 PR 的文档更新率）[S39]。

### 5.3 可执行的过期检查（本仓库可直接用）

| 检查 | 判定方式 | 频率 |
|---|---|---|
| 链接/锚点可解析 | 解析相对路径 + `Test-Path`；锚点比对标题 slug | 每次提交（脚本） |
| 索引与目录一致 | `docs/README.md` 列出的文件必须存在；新增文件必须登记 | 每次提交 |
| 状态与事实一致 | `状态：有效` 的文档不得引用不存在的文件/符号 | 每 10 次会话抽 3 篇 |
| 价格表新鲜度 | `price_books.verified_at` 超过 N 天（建议 90）标黄 | 每次评测运行前 |
| 任务集版本 | `suite@版本` 与 git commit 绑定；改题必须升版本 | 每次改题 |
| 结论卡半衰期 | 卡片带“复核期限”，到期必须重判（沿用/修订/废止） | 到期触发 |

## 6. 对本项目的落地建议

### 6.1 评测功能（最小可用）

- **任务包格式**（借 Harbor 思路，去掉 Docker）：

```text
evals/<suite>/<task-id>/  # task.json(id/prompt/maxSteps/maxCostUsd/tags/suiteVersion) + setup/(初始工作区)
                          # + assert.json(文件存在/哈希/内容包含/命令退出码) + judge.md(可选 rubric) + solution/(自检)
```

- **运行器**：对每条任务跑 N 次，固定 provider 档位、温度、`MaxOutputTokens`、工具集哈希、`suiteVersion`；每次产出 `eval_samples`（分数、轨迹引用、成本、耗时）与 `eval_runs`（配置摘要）。
- **配置摘要**：`SHA256(规范化 JSON)`，输入包含 provider/model/baseUrl/temperature/toolSchemaHash/systemPromptHash/suiteVersion/priceBookId/appVersion。`eval_runs` 以它为主键之一，避免 SWE-bench 那个“改补丁不重跑”的坑。
- **判定顺序**：先跑 `assert.json`（确定性），全过再按需跑 `judge.md`；judge 分数单独存，不覆盖断言结果。
- **判定成本**：judge 调用走同一 `model_calls` 表，`purpose='judge'`，成本计入评测总账但不计入被测任务的 CPST。

### 6.2 实施顺序（每步都能独立验证）

| 步 | 交付 | 验证方式 | 风险 |
|---|---|---|---|
| 1 | 价格表 + `model_calls` + `run_cost_summary`（V3 迁移），只观测不改循环行为 | 用手工构造的 usage 断言四段计价与 decimal 精度；对比一次真实调用的账单量级 | 价格读数过期；usage 字段缺失 |
| 2 | `ModelUsage` 扩展（缓存读/写、推理 token）与 OpenAI 兼容适配器解析；缺失时标 `usage_incomplete` | 预置 SSE 流测试：带/不带缓存字段两种 | 不同兼容端点字段不一致 |
| 3 | 预算前置：调用前估算 + 硬上限 + `StopReason.BudgetExceeded` 精确到调用级 | 现有 `MaxTokens/MaxCost` 用例扩展；估算偏差记录 | 估算偏低导致超支（需留 10% 余量） |
| 4 | 评测骨架：任务包加载、断言执行、结果落库、对比报告（Markdown） | 10–20 条本仓库真实任务，跑 3 次看方差 | 任务写成“只有作者能过” |
| 5 | 缓存形态优化：稳定前缀、动态内容后置、工具 schema 顺序固定 | 前后各跑一轮评测，比较命中率与 CPST | 压缩/摘要改写前缀会让收益反转 |
| 6 | 压缩策略与成功率的联合评估（不只比 token） | 按 [S25] 的方式同时看成功率、耗时、成本 | 结论依赖具体模型 |
| 7 | 路由/级联（可选，最后做） | 需先有第 4 步的任务集与 pass^k 基线 | 分布外失效、误杀 |

### 6.3 与现有代码/文档的冲突点（需拍板）

1. `LoopOptions.CostPer1KTokens` 与 `Run.CostEstimate` 的语义要改（[AgentLoop.cs](../../src/AgentTeam.Runtime/AgentLoop.cs#L301)、[ContextCompactor.cs](../../src/AgentTeam.Runtime/ContextCompactor.cs#L178)）：预算判断依赖单值成本，接入价格表后需改为“结算成本 + 估算成本”双字段；同时 `ModelUsage` 只有两个字段（[ModelContracts.cs](../../src/AgentTeam.Model/ModelContracts.cs#L49)），缓存与推理 token 无处落地。
2. 需求/验收口径需要新增“成功”的定义（RunStatus 与变更集状态的组合），否则 CPST 的分母无法复算；这属于需求变更，须走[需求说明](../需求说明.md)与 ADR，不在本文拍板。

## 7. 未验证与待核对

| 项 | 状态 | 复核方式 |
|---|---|---|
| OpenAI / Anthropic 流式 usage 的字段与开关 | 未核对（本轮未读到官方 API 原文） | 查当前 API 文档的 streaming/usage 章节 |
| “4xx 失败请求不计费” | 未核对；仅确认“取消/断流可能计费”有厂商文档 [S35] | 用自己的账单做一次对照实验 |
| AgentBench 具体指标与许可证 | 仅读到二手摘要 [S7] | 读论文原文与仓库 LICENSE |
| SWE-bench / τ-bench 仓库许可证 | 未核对 | 读仓库 LICENSE |
| Gemini 隐性缓存 0.25x 与最小长度 | 第三方转述 [S15][S17] | 查 Gemini 官方定价页 |
| 厂商预印本（S24/S26/S28）的独立复现 | 无 | 在本项目任务集上复跑再引用 |
| 网上“wiki 陈旧比例”类数字 | C 类，方法不明 [S38] | 不引用为结论 |

## 8. 来源

编号在本文内稳定；合并同类条目后会留下空号（S3、S13b、S30b、S36、S37），不是漏引。

**评测框架**
- [S1] SWE-bench Harness / FAQ（缓存按 `run_id`+`instance_id`）：<https://www.swebench.com/SWE-bench/reference/harness/>、<https://www.swebench.com/SWE-bench/faq/>（A）
- [S2] SWE-bench 论文，附录 A.4 评测流程：<https://arxiv.org/html/2310.06770>（A）
- [S4] `swebench/harness/grading.py`（PASS_TO_PASS 计算）：<https://raw.githubusercontent.com/SWE-bench/SWE-bench/main/swebench/harness/grading.py>（A）
- [S5] τ-bench 论文（pass^k 定义与状态判定）：<https://arxiv.org/pdf/2406.12045v1.pdf>（A）
- [S6] Sierra：τ-Bench 状态化评测说明（厂商博客）：<https://sierra.ai/es/blog/benchmarking-ai-agents>（A，自述）
- [S7] AgentBench 二手摘要（8 环境与指标）：<https://www.cognee.ai/agentbench>（B）
- [S8] Inspect（UK AISI）框架与 scorer：<https://inspect.aisi.org.uk/>、<https://inspect.aisi.org.uk/agent-custom.html>（A）
- [S9] Inspect 日志格式（samples/scores/usage）：<https://inspect.ai-safety-institute.org.uk/eval-logs.html>（A）
- [S10] promptfoo 断言与 llm-rubric：<https://www.promptfoo.dev/docs/configuration/expected-outputs/javascript/>、<https://www.promptfoo.dev/docs/configuration/expected-outputs/model-graded/llm-rubric/>（A）
- [S11] LangSmith 非开源（第三方对比文）：<https://www.langchain.com/articles/llm-observability-tools>（B）
- [S11b] Braintrust `autoevals`（MIT，npm）：<https://www.npmjs.com/package/autoevals>（A）
- [S12] Harbor 任务目录结构与 `task.toml`：<https://harborframework.com/docs/tasks/task-difference>、<https://quesmaorg.github.io/harbor-workshop/>（B）
- [S18] Thinking Machines：推理非确定性来源（batch 形状）：<https://thinkingmachines.ai/blog/defeating-nondeterminism-in-llm-inference/>（A）
- [S19] MT-Bench / LLM-as-judge 偏差（一致率、冗长攻击）：<https://arxiv.org/pdf/2306.05685v2>（A）
- [S20] “Judging the Judges”：中端 judge + 去偏（预印本）：<https://arxiv.org/pdf/2604.23178>（A，预印本）
- [S33] OpenAI：为何不再评估 SWE-bench Verified（污染/饱和）：<https://openai.com/zh-Hans-CN/index/why-we-no-longer-evaluate-swe-bench-verified/>（A，自述）

**计费与成本口径**
- [S13] Claude 定价、缓存倍数（1.25x/2x/0.1x）、缓存最小长度与 Batch 50%：<https://platform.claude.com/docs/en/about-claude/pricing>、<https://platform.claude.com/docs/en/build-with-claude/prompt-caching>、<https://platform.claude.com/docs/en/build-with-claude/batch-processing>（A）
- [S14] OpenAI API 定价（旗舰 $5 / 缓存输入 $0.50 / 输出 $30）：<https://openai.com/zh-Hant/api/pricing/>；时点读数对照：<https://models.litellm.ai/models/chat>（A）
- [S15] Gemini 定价（缓存存储按 token·小时、输出含 thinking）：<https://ai.google.dev/gemini-api/docs/pricing>（A）
- [S16] OpenTelemetry GenAI 语义约定（`gen_ai.usage.*` 含 cache read/write）：<https://opentelemetry.io/docs/specs/semconv/registry/attributes/gen-ai/>（A）
- [S17] LiteLLM 成本表（价格 JSON、离线需自备）：<https://docs.litellm.ai/docs/proxy/model_cost_map>、<https://docs.litellm.ai/docs/proxy/custom_model_cost_map>（A）
- [S35] 取消/断流是否计费：网关对各厂商差异的记录（B）<https://www.truefoundry.com/docs/ai-gateway/cost-tracking>；腾讯云按已生成计费（A）<https://www.tencentcloud.com/document/product/1300/78936>；Novita 断连仍计费（A）<https://docs.novita.ai/changelog/27-03-26>
- [S40] Anthropic“成本与智能”文档中的“每解决任务成本”口径：<https://platform.claude.com/docs/fr/about-claude/models/optimizing-for-cost-and-intelligence>（A，自述）

**成本感知设计**
- [S21] RouteLLM（−85% MT-Bench / −45% MMLU / −35% GSM8K，3.66x）：<https://www.lmsys.org/blog/2024-07-01-routellm/>、<https://arxiv.org/html/2406.18665v4>（A）
- [S22] FrugalGPT（最多 −98%）：<https://arxiv.org/abs/2305.05176>（A）
- [S23] Anthropic 多 agent 研究系统（token 放大、+90.2%）：<https://www.anthropic.com/research/multi-agent-research-system>、<https://claude.com/resources/articles/building-multi-agent-systems-when-and-how-to-use-them>（A，自述）
- [S24] “Don't Break the Cache”（缓存 −41~80%，TTFT −13~31%）：<https://arxiv.org/abs/2601.06007>（A，预印本）
- [S25] “Beyond Token Savings”（≈35,000 次运行；token 少≠更快更省）：<https://arxiv.org/abs/2609.32961>（A，预印本）
- [S26] “The Harness Effect”（成本/任务 −41%，厂商参与）：<https://arxiv.org/abs/2607.06906>（A，预印本/厂商关联）
- [S27] 上下文压缩网关的成本归因（工具过滤线性、内容压缩二次）：<https://arxiv.org/pdf/2609.22114>（A，预印本）
- [S28] 压缩对长会话解决率的影响（+12.3pp、每解决任务 token −13%）：<https://arxiv.org/pdf/2610.25516>（A，预印本）
- [S29] 早停研究（StopLoss / 探针级联 / AgentStop）：<https://arxiv.org/abs/2610.25525>、<https://arxiv.org/abs/2607.06503>、<https://arxiv.org/html/2605.15206>（A，预印本）
- [S30] 路由的分布外脆弱性（kNN −2.63 vs 学习型 −6.67；正确性预测器 0.59）与 LLM 路由器在代码/数学更弱：<https://arxiv.org/pdf/2505.12601v2>、<https://openreview.net/pdf?id=k9EfAJhFZc>、<https://arxiv.org/pdf/2504.07113v1.pdf>（A，预印本/评审稿）
- [S31] Uber SWE Benchmark（分档成本/分数曲线）：<https://www.uber.com/us/en/blog/uber-swe-benchmark/>（A，自述）
- [S32] SWE-agent 论文（成功中位 $1.21 / 失败均值 $2.52；搜索接口消融）：<https://arxiv.org/html/2405.15793v2>（A）

**知识沉淀**
- [S34] ADR 的 MSR 研究（采用率低、约半数仓库仅 1–5 条）：<https://ieeexplore.ieee.org/document/10155430/>；ADR 行动研究（文化/知识转移/优先级受益，分布式组件未解决）：<https://rebekkaa.github.io/files/2024_ECSA.pdf>（A）
- [S38] 厂商内容营销中的“wiki 陈旧比例”（方法不明）：<https://voxbooster.com/blog/enterprise-wiki-statistics-2026/>、<https://slite.com/nl/learn/knowledge-drift>（C，仅作旁证）
- [S39] 本仓库既有证据（仓库级过期引用比例、AI 生成 PR 文档更新率）：[技术文档管理制度调研](技术文档管理制度调研.md)（A/B，见其第 8 节）
