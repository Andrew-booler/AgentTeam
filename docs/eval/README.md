# 评测骨架（多模型对比与排行榜）

> 状态：骨架已实现（2026-12-18）；真实模型跑分**待人工验证**
> 相关：[ADR-0009 完成与成功](../adr/0009-completion-vs-success.md)、[计费口径](../总架构设计.md#54-数据模型)、[调研 §6](../research/Agent评测与成本计费调研.md)

## 任务清单格式

任务清单是可版本化的 JSON：改了题必须升 `version`，套件 ID 为 `suiteId@version`，历史结果按版本隔离。

```json
{
  "suiteId": "basic-samples",
  "name": "基础能力与边界样本",
  "version": "1.0.0",
  "notes": "可选说明",
  "tasks": [
    {
      "id": "read-qa",
      "title": "读文件问答",
      "prompt": "读取 work/README.md，把其中记录的构建命令原样写入 answer.txt。",
      "fixture": { "work/README.md": "# Demo\n" },
      "fixtureBase64": { "data.bin": "QklOAAECAwQ=" },
      "judge": "fileHash",
      "expect": [{ "path": "answer.txt", "content": "dotnet build" }],
      "allowedTools": ["read_file", "create_file"],
      "maxCostUsd": 0.5,
      "maxDurationSeconds": 300,
      "repeats": 3
    }
  ]
}
```

- `judge`：`fileHash` / `testScript` / `judge` / `rubric`。
- `script`：仅 `testScript` 使用，值必须是**已注册脚本 ID**，不是命令行或脚本文本。CLI 组合根注册样例脚本 `sample-file-exists`（绝对可执行文件 + 固定参数，经 argv 直传）；未注册的 ID 不启动进程，直接降级为参考失败。注册时拒绝 `-` 开头的开关参数与含 `ExecutionPolicy`/`Bypass` 的值。
- `expect`：路径可以是 `$run.status`、`$run.stopReason`（终态比对），也可用 `sha256`、`content`、`exists:false`。
- 夹具：`fixture` 为文本文件，`fixtureBase64` 为二进制文件；每次尝试写入独立临时工作区。
- `repeats` 默认 3；命令行可用 `--repeats` 覆盖。

样例清单：[evals/samples/basic-1.0.0.json](../../evals/samples/basic-1.0.0.json)，共 20 条，覆盖读文件问答、跨文件改写、越界读取拦截、路径穿越拦截、超预算、先写后审撤回场景、空目录、大文件、二进制文件、追加/编辑、嵌套路径、中文、JSON 输出、列目录，以及 testScript / judge / 纯 rubric 三种判定。

## 判定器优先级

`fileHash` > `testScript` > `judge`（需 rubric + 参考答案）> `rubric`。

- 从任务声明的判定方式开始向后找第一个可用项；不可用会降级并在判定摘要里写明原因。
- `fileHash` 是门禁；`testScript` 仅在脚本已注册并真实执行时是门禁（退出码 0 通过）；未注册、缺少审计落点或执行失败都降级为参考失败（`IsGate=false`，不计成功）；`judge` 有参考答案时是门禁；**纯 rubric 与降级结果只作参考，不计入成功**。
- 测试脚本执行前写 `started` 审计，结束写 `completed` / `failed`，取消或中止写 `canceled`；没有审计落点（未注入 artifact 存储）拒绝执行。
- 判定依据的原始输出写入 artifact，`eval_attempts.output_ref` 可回查；摘要写入 `summary`。

## 运行方式

```powershell
dotnet run --project src/AgentTeam.Cli -- eval `
  --suite evals/samples/basic-1.0.0.json `
  --providers providers.json `
  --repeats 3 `
  --storage %TEMP%\agentteam-eval `
  --report docs/eval/basic-samples-1.0.0.md
```

`providers.json` 为多个档位：

```json
[
  { "id": "dashscope", "baseUrl": "https://.../compatible-mode/v1", "model": "qwen3.8-27b", "credentialRef": "agentteam-dashscope" },
  { "id": "openai", "baseUrl": "https://api.openai.com/v1", "model": "gpt-5", "credentialRef": "agentteam-openai" }
]
```

密钥仍只从 Windows 凭据管理器按引用名读取。评测运行会为每次尝试新建会话与 Run，成本、步数、时长通过 `eval_attempts.run_id` 关联。

## 结果存储（Schema v4）

| 表 | 作用 |
|---|---|
| `eval_suites` | 任务集名称、版本、来源路径 |
| `eval_tasks` | 任务定义（夹具、期望、允许工具、预算、超时） |
| `eval_runs` | 一次评测运行：套件版本、provider、模型快照、工具集哈希、价格表版本、配置摘要 |
| `eval_attempts` | 每次尝试：Run、通过与否、判定器、是否门禁、摘要、原始输出引用、成本、步数、时长、未定价调用数 |
| `eval_task_results` | 任务级聚合：通过次数、全过（pass^k）、成功、平均成本/步数、未定价调用 |

查询：`ListEvalRunsAsync(suiteId, providerId, from, to)` 按任务集版本、provider、时间过滤。

## 报告字段

Markdown 报告默认写到 `docs/eval/<suiteId>-<version>.md`，包含：任务集版本、任务数、生成时间、每个档位的模型快照、工具集哈希（前 12 位）、价格表版本、成功率、全过率、平均步数、平均成本、**CPST**、未定价调用数，以及每个档位的任务明细。

- CPST = 全部尝试成本 / 成功任务数；成功 = 运行完成且门禁判定通过（见 ADR-0009）。
- 成功任务数为 0 或全部调用未定价时，CPST 显示“不可计算”，不写 0。

## 已验证 / 待人工验证

- 已验证（替身模型，`dotnet test`）：判定器优先级与降级、脚本退出码、重复执行全过率、CPST、未定价呈现、任务集版本隔离、报告字段完整、样例清单 20 条可加载。
- **待人工验证**：用真实 provider 跑样例清单（需要凭据与网络），核对真实判定结果与报告数字；该项尚未执行。
