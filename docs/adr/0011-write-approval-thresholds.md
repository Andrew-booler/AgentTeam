# ADR-0011 写入审批阈值可配置

> 状态：已采纳（2026-12-21，用户同意口径后由 Architect 冻结契约；实现未落地）｜取代：无｜被取代：无｜关系：在 [ADR-0010](0010-create-file-threshold.md) 的 A1 口径上补充“阈值从哪来”，不改其累计语义与审批结论
> 用途：固定阈值配置模型与字段名、默认值/范围/0 语义、校验文案、读取与注入边界、与审批/变更集/预估的关系、事件取舍、兼容回滚、测试契约｜不负责：界面视觉、需求基线（Rain）、实现排期
> 一句话结论：把 `LoopOptions.MaxAutoWriteFiles/Lines/Bytes` 的默认值上移到 `%LOCALAPPDATA%\AgentTeam\settings.json` 的 `writeApproval` 段，下一次 Run 生效，其余审批语义、事件与存储不动。
> 确定性：标“已验证”的来自代码核对（`ReadPolicy.cs`、`AgentLoop.cs`、`ApprovalService.cs`、`App.axaml.cs`）；其余为待实现契约。

## 背景

Phase 1 出口的 Windows 自测发现验收场景 2/3 不可执行：阈值是 `LoopOptions` 构造默认值，桌面组合根用 `new LoopOptions()`（已验证 `App.axaml.cs:106`），界面与配置无入口，真实模型无法稳定造出越阈值写入。用户已同意做成用户可配置项并补设置页，本 ADR 冻结可配置后的契约。

## 决定

### 1. 配置模型与字段名

同一份 `settings.json` 增加 `writeApproval` 段，字段名沿用 `LoopOptions` 与 `RunStarted.budget` 已有键（已验证 `AgentLoop.cs:139-148`）：

```json
{ "readAccess": { "mode": "denyOutside", "allowlistDirectories": [] },
  "writeApproval": { "maxAutoWriteFiles": 10, "maxAutoWriteLines": 300, "maxAutoWriteBytes": 2097152 } }
```

契约类型 `WriteApprovalThresholds(int MaxAutoWriteFiles, int MaxAutoWriteLines, long MaxAutoWriteBytes)` 放在 `AgentTeam.Tools`（与设置存储同族，`Runtime`/`Presentation` 已可传递引用）。文件只存用户设置，不含密钥。

### 2. 默认值、范围与 0 语义

| 维度 | 字段 | 默认 | 范围 | 0 的含义 |
|---|---|---|---|---|
| 文件数 | `maxAutoWriteFiles` | 10 | 0–1000 | 该维恒超阈值，每次写入都要确认 |
| 行数（新增 + 删除） | `maxAutoWriteLines` | 300 | 0–100000 | 同上 |
| 字节数（写入后） | `maxAutoWriteBytes` | 2097152 | 0–1073741824 | 同上 |

- **0 是“每次都确认”的开关，不是“上限 0”**：判定必须显式写成“任一维为 0 → 本次写入需要确认”，不能只靠 `预计值 > 上限`；空内容写入（0 行 / 0 字节）在纯 `>` 下会被自动放行，与口径冲突（已验证 `AgentLoop.cs:787` 为纯 `>`）。
- **阈值是上限不是配额**：累计**达到**上限仍自动写入，**超过**才审批；默认值下第 10 个文件自动、第 11 个审批，300 行 / 2MB 同理（与 `AutoWriteThreshold_ExactlyAtLimit_AutoWritesWithoutApproval` 一致）。

### 3. 校验与错误提示

- **保存时拒绝**（不改文件、保留原值）：空值、非十进制整数、小数、负号、超范围一律拒绝，并给出固定文案：`写入阈值：文件数需为 0–1000 的整数。`、`写入阈值：行数需为 0–100000 的整数。`、`写入阈值：字节数需为 0–1073741824 的整数。`、保存失败 `写入阈值保存失败，请检查设置文件是否可写。`
- 设置页必须常显 `0 = 所有写入都需确认`；0 不得解释为“关闭确认”或“不受限”。
- **读取时容错**：段缺失 → 三项全取默认；单字段缺失或非法 → 只回退该字段，其余保留；不抛异常、不阻塞启动、**不自动回写**，界面提示 `写入阈值配置无效，已回退默认值：<字段列表>`。

### 4. 读取位置与注入方式

- **唯一读点**是组合根：启动读一次、保存写一次。`settings.json` 读写收敛到单一 store（`TrustedReadPolicyStore` 按段扩展，建议改名 `TrustedSettingsStore`），必须读-改-写保留另一段；现状 `Save` 整文件重建（已验证 `ReadPolicy.cs:70`），直接加第二段会互相抹除，属必改项。
- **表现层**只新增 `IWriteThresholdGateway`（仿 `IProviderSettingsGateway`）：读当前值、校验并保存；界面不接触文件，也不接触 `LoopOptions`。
- **`AgentLoop` 边界**：不读不写文件；组合根注入阈值来源，`RunAsync` 入口取一次快照，整个 Run（批量预判、实际判定、`RunStarted.budget`）只用该快照，运行中不重读 —— 即“下一次 Run 生效，运行中的 Run 不变”。
- **优先级**：显式 `LoopOptions`（测试 / Eval / CLI，未注入来源）> `settings.json`（桌面注入来源）> 内置默认；CLI 与 Eval 不读 `settings.json`。

### 5. 与 `ApprovalService`、`ChangeSetService`、预估的关系

- `ApprovalService` 不感知阈值：四态、超时、批量、熔断、scope 查询都不变。**唯一交互**是“0 优先于会话豁免”：任一维为 0 时，同工具 + 同操作 + 同路径的再次写入也不得产生 `Exempted`，必须人工决策（豁免判定在 `HasApprovedInSessionAsync`，已验证 `ApprovalService.cs:365`）；实现为 `RequestAsync` / `RequestBatchAsync` 增加可选“允许豁免”参数，由 `AgentLoop` 传入。替代方案（0 时仍走豁免）会让“0 = 所有写入都需确认”名不副实，不采用。
- `ChangeSetService` 不变：`Estimate` 仍是唯一预估来源（字节、增删行），阈值只消费预估；`RecordAppliedAsync` 仍只在写入成功后累加；预估以写入前为准，偏差不改判定口径。
- 单文件 2MB（`MaxFileWriteBytes`）与单轮 20 次写入（`MaxWritesPerTurn`）是硬上限，**不随本配置缩放**；`maxAutoWriteBytes = 0` 不等于放开单文件上限。

### 6. 事件、审计、兼容与回滚

- **不新增** `EventType`、不改 `PayloadVersion`、不加数据库列、不写设置审计事件；`RunStarted.budget` 记录快照值，即“本次用了什么阈值”的审计证据。
- 兼容：缺文件 / 缺段 / 缺字段 → 默认值，无需迁移，启动不写盘。旧构建忽略 `writeApproval`，行为回到 10 / 300 / 2MB；旧 `Save` 整文件重建会抹掉该段，属回滚已知代价，接受。
- 回滚：删除 `writeApproval` 段即回默认，不必回退代码或数据；已落库的 Run、事件、审批记录不受影响。
- 残留风险：手工把文件改得更宽松时，除下一次 `RunStarted` 外没有变更时点记录；若需“谁在何时改过阈值”，复用 `settings-audit` 会话并另立 ADR，不在本次范围。

## 影响面

- 代码（后续实现任务）：`AgentTeam.Tools` 的 `WriteApprovalThresholds` 与设置 store、`MainWindowViewModel` 设置页、`AppComposition` 注入、`AgentLoop` 入口快照与 0 判定、`ApprovalService` 可选参数；`AgentTeam.Storage` 无改动。
- 文档：本文 + [ADR 索引](README.md)、[契约评审材料 §11](../契约评审材料.md#11-写入阈值可配置2026-12-21-冻结)、[安全与权限边界](../安全与权限边界.md)、[开工前决策清单 D11](../开工前决策清单.md)、[总架构设计 §3.4/§4.3](../总架构设计.md) 同步。
- 验收：场景 2/3 不再依赖真实模型输出规模，可在设置页把阈值调小（如 2 文件 / 20 行）稳定复现。

## 测试契约（实现与验收必须遵守）

1. **默认值**：无 `settings.json` 时生效 10 / 300 / 2097152；第 10 个文件自动、第 11 个审批（文件数维度需 `MaxToolCallsPerTurn` ≥ 11 或跨模型轮次累计）。
2. **边界 10/11**：恰好等于上限自动、超出 1 个单位审批；文件数、行数、字节数各测一组，不用“远大于”代替边界。
3. **阈值 0**：任一维为 0 时每次写入都进审批（含空内容与单行写入）；同路径第二次写入不产生 `Exempted`；拒绝不产生 `ToolInvocation`。
4. **下一次 Run 生效**：Run 进行中保存新阈值，当前 Run 仍用旧快照；下一个 Run 用新值，两次 `RunStarted.budget` 各记当时快照。
5. **重启保留**：保存后重建组合根（新进程或新实例）读到保存值；设置文件不含任何密钥字段。
6. **非法值**：保存路径拒绝负数、超范围、小数、空值并给出 §3 固定文案；文件中存在非法值或非法 JSON 时读取回退默认、启动不失败、不自动回写。
7. **两段互不覆盖**：保存写入阈值不得抹掉 `readAccess`，保存读取档位不得抹掉 `writeApproval`（现状会抹，属必测回归）。
8. **不变项**：审批四态、逐项取消、整体撤回、`IAgentTool.RequiresApproval` 语义、事件类型与 `PayloadVersion` 均不变，不得断言阈值相关新事件。

## 依据

- [ADR-0010](0010-create-file-threshold.md)、[契约评审材料 §10](../契约评审材料.md#10-v11-写入审批口径2026-12-21-冻结)、[安全与权限边界 §2.2](../安全与权限边界.md#22-先写后审当前实现)、[总架构设计 §4.3](../总架构设计.md#43-权限模型)
- 代码事实：`LoopOptions`（`AgentLoop.cs:13-31`）、阈值判定（`AgentLoop.cs:787`）、`RunStarted.budget`（`AgentLoop.cs:139-148`）、`Estimate`（`ChangeSetService.cs:307`）、豁免查询（`ApprovalService.cs:365`）、重建式保存（`ReadPolicy.cs:70`）
