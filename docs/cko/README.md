# CKO 知识索引

> 用途：登记知识管理与复盘类文档（一文件一行，只写职责），并记录本项目的落地事实；引用模式正文，不复制规则。
> 状态：有效｜更新：2026-12-26

| 文档 | 一句话职责 | 状态 |
|---|---|---|
| [文档事实源与一致性](patterns/documentation-fact-source.md) | 跨项目模式：事实分层、唯一权威文件、引用而非复制、历史快照不回改与一致性检查的适用范围 | 有效 |

## 本项目落地记录：文档一致性检查

- 状态：已实现并合入 master（`a422286`）；未接入 CI，仍由提交前手动执行。
- 命令：`python3 scripts/docs_check.py`；可选参数 `--verbose`、`--json`、`--root`、`--baseline`（语义见 `scripts/README.md`）。
- 最近结果：743 项检查、0 违规、123 处历史基线豁免（19 条）；脚本自测 `python3 -m unittest discover -s scripts/tests -v` 13/13 通过；构建 0 警告 0 错误。
- 限制：提交号检查要求完整历史，浅克隆会误报，接入 CI 必须完整克隆；历史基线只允许减少，新增同类违规应失败。
- 依据：`scripts/README.md`、`scripts/docs_check_baseline.json`。
- 证据来源：合并提交 `a422286` 的检查输出。
