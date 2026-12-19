# 2026-12-19 文档纠偏记录

> 用途：记录本轮“按实际代码与测试纠正文档”的范围、已修事实、需要用户拍板的项与未处理项，供复核与后续变更追溯。
> 状态：已完成（文档改动已提交；待确认项未落为既成事实）｜更新：2026-12-19

## 1. 基线与验证

| 项 | 值 |
|---|---|
| 仓库 | `https://github.com/Andrew-booler/AgentTeam`，`master` = `fc58753` |
| S1 patch | SHA-256 `68ab06032cd8e089240c58398adb71daf727edaccb859f407df0ee3e84d866b5`，应用后提交 `42d9f94` |
| S2 patch | SHA-256 `8bbca6f54d633d09fd1dcca51ac637ae3777ea81418e3479183e1cc57ddd1815`，应用后提交 `96d9b71` |
| P1-12 patch | 55022 字节，SHA-256 `60a950d3b3662152fc58996e065880a972bc51c9fa82327841e182ddc64901b6`，应用后提交 `e71dbf6`（本纠偏的文档基线） |
| 分支 | `docs/rebuild-2026-12-19`（仅本地；未推送、未改 `master`） |
| 测试 | `dotnet test AgentTeam.slnx -v minimal`：Core 30 + Integration 149 = **179 通过**，失败 0、跳过 0；`AgentTeam.Runtime.Tests` 无用例 |

三个 patch 均以 `git apply --check` 预检后顺序应用，无冲突、无失败。

## 2. 已修事实

| 文档 | 纠正内容 |
|---|---|
| [README](../README.md) | ADR 数量 8→9；目录树补 `eval/`、`knowledge/`、`reviews/`；索引补评测说明与本次纠偏；补桌面端启动命令 |
| [docs/README](../README.md) | 阅读顺序补第 26 条；目录结构补 `eval/` 与 `reviews/` |
| [状态页](../status.md) | 按 S1/S2/P1-12 基线重写：P1-01～P1-12 完成、179 项测试、UI 已实现（设置页未做）、启动恢复已接线、诊断/日志已落地、Windows 实机与 E2E 待补；早期不可解析的提交号改为指向测试执行记录 |
| [开发指南](../开发指南.md) | 删除“UI 尚未实现”；补桌面运行、数据目录与单实例；CLI 增 `--storage`/`--resume` 与 `RECOVERY`/`RESUME` 输出、退出码 2 的续跑分支；artifact 路径改为 `<storage>/artifacts/<id>.bin`；补启动恢复/回放说明；测试基线 169→179；补符号链接权限与续跑失败排查 |
| [总架构设计](../总架构设计.md) | 明确“目标设计 + 已有实现”；模块表补 Cli、删除独立 Providers、说明 ToolHost 未建；目录树改为实际 8+3 项目；事件表补 `ApprovalBatchRequested`/`CompactionFailed`/读取档位事件，标注 `PlanUpdated`/`ToolProgress` 无生产点；工具清单改为实际 6 个并标注缺口；错误码改为实际 9 个；artifact 路径与 4KB 预览；回放改为按条目、续跑不依赖 checkpoint；`checkpoints` 无写入；T2 SDK 已安装 |
| [安全与权限边界](../安全与权限边界.md) | 补 S1/S2 状态表、D3 backlog（Allowlist 去重仍 `OrdinalIgnoreCase`）、原子写、评测脚本注册与审计、Windows 残余风险；界面入口由“下一批实现”改为已实现；错误码与验证依据按实际用例更新 |
| [roadmap](../roadmap.md) | 明确 P1-01～P1-12 与 S1/S2 已完成、P1-13 为下一步；“文档→重构→功能”的顺序标注**待用户确认**，不改变 P1-13 出口地位 |
| [需求说明](../需求说明.md) | 工具表补“实现状态”列；新增 §10 实现对照（UI/设置页/R7/R13/R10/R25/§8 等），缺 `read_artifact`/`update_plan` 显式标注 |
| [测试执行记录](../testing/测试执行记录.md) | 补 2026-12-19 P1-12 行：179 = Core 30 + Integration 149；更新“未覆盖与待补”中的 Runtime.Tests 说明 |
| [测试策略](../testing/测试策略.md) | C9 由“部分覆盖”改为已覆盖启动恢复、续跑与回放用例 |
| [契约评审材料](../契约评审材料.md) | `update_plan`/`PlanUpdated` 标注未落地；审批超时时长与拒绝文案标注已实现 |
| [开工前决策清单](../开工前决策清单.md) | D3/D4/D5/D6/D8/D9/D10/D11 状态改为按实现核对；D7 标注已落地但 O5 未单独拍板；D4/D10 保留差异与未完成部分 |
| [技术选型](../技术选型.md) | SDK 由“安装中”改为 10.0.405 已安装；删除“缺 SDK 无法构建” |
| [开发规范](../开发规范.md) | 远程仓库已配置（不主动推送）；测试目录与静态检查现状；删除“待选型后补充” |

## 3. 待用户确认

以下项涉及需求语义或优先级，本轮只记录，不落为既成事实：

1. **工具清单差异**：需求草案的工具是 `list_dir`/`write_file`/`read_artifact`/`update_plan`，实现为 `list_directory`/`create_file`/`write_file`/`edit_file`。是否补齐 `read_artifact`、`update_plan`，或把 `create_file`/`edit_file` 写回需求。
2. **R7 计划可见**：没有计划工具与计划面板；是否纳入 Phase 1 出口。
3. **R13 输出回读**：当前只回 4KB 预览 + artifact 标识；是否以 `read_artifact` 补齐“头尾摘要 + 分段回读”的验收口径。
4. **设置页优先级**：读取档位/Allowlist/provider 档位无界面入口；与 P1-13 的先后顺序。
5. **roadmap 后续顺序**：“文档纠偏 → 重构 → 功能”仅为建议，需拍板。
6. **R10 运行中纠偏、R25 诊断导出**：需求标 P1/P2，但当前未实现；是否保留在 Phase 1。
7. **O5 数据目录**：实现已固定桌面 `%LOCALAPPDATA%\AgentTeam\`，CLI 可 `--storage` 覆盖；是否正式关闭 O5。
8. **Windows 实机验收**：P1-13 与符号链接/凭据/窗口验证需要 Windows 环境，需确认由谁在什么环境执行。

## 4. 未处理

- 未改任何代码与测试；本轮只提交文档。
- [实施记录 2026-W51](../实施记录/2026-W51.md) 存在重复章节号（两个 §19、两个 §24），属历史过程记录，未改。
- 未逐字核对 `research/`、`knowledge/`、`凭据管理说明`、`文档管理制度`、`业界调研`、`eval/README` 的全部事实；仅修正与本次基线直接冲突的入口与状态描述。
- [契约评审材料 §2–§7](../契约评审材料.md) 保留评审时的“缺口/风险”分析，作为历史记录；结论以 §9 为准。
- 需求 §9 的 O3/O4/O5/O6 仍为开放项，未擅自关闭。
