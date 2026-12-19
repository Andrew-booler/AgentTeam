# 2026-12-19 现状核对与重做计划

> 用途：记录重做前对仓库 `Andrew-booler/AgentTeam`（单根提交 `fc58753`）的只读核对结果（仓库事实、构建与测试原始结果、文档与代码不一致清单），并给出重做顺序与每项的验收标准。
>
> 性质：审查产物。**未修改任何 tracked 文件、未提交、未推送**；本文是仓库内唯一新增文件。
>
> 确定性标注：**已验证**＝本次命令输出或仓库文件可直接复核；**推断**＝基于代码路径分析但未在该平台运行；**待确认**＝需要 Windows 环境或真实 provider 才能判定。

## 0. 结论摘要

| 项 | 结论 |
|---|---|
| 仓库事实 | 单根提交 `fc58753`、97 个 tracked 文件；默认分支 `master`；本地工作分支 `trae/agent-54f2983239321e8d`；无标签（已验证） |
| 构建 | `dotnet build AgentTeam.slnx -c Debug` 成功，**0 警告 0 错误**（已验证） |
| 测试 | 全量 **135 项：133 通过、2 失败、0 跳过**；失败均为符号链接逃逸用例（已验证，可复现） |
| 最高优先级问题 | 符号链接逃逸防护实际失效，**读取与写入都可越出工作区**；而文档与测试台账声称“已覆盖”（已验证 + 推断根因） |
| 次高优先级问题 | `FatalError` 不保留失败原因，仓库**完全没有日志**，失败后无法定位（已验证） |
| 文档状态 | 核对 15 项，**14 项与代码事实不符**（另 1 项一致但属待修缺陷），其中 5 项会直接误导后续开工（提交号、UI 状态、工具清单、测试数字、远程仓库事实） |
| 重做顺序 | S1 安全 → S2 可诊断 → P1-12 → P1-13 → 有限局部重构 → 文档纠偏 → 功能迭代 |

---

## 1. 仓库事实（已验证）

| 项 | 实际值 | 核对命令 |
|---|---|---|
| 远程 | `https://github.com/Andrew-booler/AgentTeam.git`（origin，fetch/push） | `git remote -v` |
| 默认分支 | `master`（`ref: refs/heads/master`，`origin/HEAD -> origin/master`） | `git ls-remote --symref origin HEAD` |
| 当前分支 | `trae/agent-54f2983239321e8d`（无上游） | `git rev-parse --abbrev-ref HEAD` |
| HEAD | `fc587532b927c46152ab6675f9d97fa29e8014a1`，`chore: initial clean import`，提交时间 2026-12-19 00:00:00 +0800 | `git log -1 --oneline` |
| tracked 文件数 | **97** | `git ls-files \| wc -l` |
| 标签 | 0 | `git tag \| wc -l` |
| 工作树 | 干净（核对开始前 `git status --porcelain` 为空） | `git status --porcelain` |
| 文件构成 | docs 35、src 40、tests 16；C# 文件 42 个，共 14 728 行（含测试） | `git ls-files` 分类统计 |
| 解决方案 | `AgentTeam.slnx`，8 个源码项目 + 3 个测试项目 | `AgentTeam.slnx` |

项目与测试项目：

- 源码：`AgentTeam.App`、`AgentTeam.Cli`、`AgentTeam.Core`、`AgentTeam.Model`、`AgentTeam.Presentation`、`AgentTeam.Runtime`、`AgentTeam.Storage`、`AgentTeam.Tools`
- 测试：`AgentTeam.Core.Tests`、`AgentTeam.Integration.Tests`、`AgentTeam.Runtime.Tests`（**空项目，0 用例**）

---

## 2. 构建与测试（已验证）

### 2.1 环境

| 项 | 值 |
|---|---|
| SDK | 10.0.405（`/home/trae/.dotnet/sdk`）。沙箱初始无 `dotnet`，`dotnet-install.sh --version 10.0.405` 返回 “already installed”，即已存在可直接使用 |
| 运行时 | `Microsoft.NETCore.App 10.0.16`、`Microsoft.AspNetCore.App 10.0.16` |
| OS | Linux（`global.json` 固定 10.0.405 + `rollForward: latestFeature` 生效） |
| 命令 | `dotnet build AgentTeam.slnx -c Debug`、`dotnet test AgentTeam.slnx -c Debug --nologo --no-build --verbosity minimal` |

### 2.2 构建原始输出（关键行）

```text
已还原 ... (11 个项目全部成功)
AgentTeam.App -> /workspace/AgentTeam-dpzox7qn/src/AgentTeam.App/bin/Debug/net10.0/AgentTeam.App.dll
AgentTeam.Integration.Tests -> .../AgentTeam.Integration.Tests.dll
AgentTeam.Runtime.Tests -> .../AgentTeam.Runtime.Tests.dll

已成功生成。
    0 个警告
    0 个错误

已用时间 00:00:26.86
=== BUILD EXIT: 0 ===
```

结论：构建门禁（`TreatWarningsAsErrors=true`）真实生效，0 警告 0 错误。Avalonia 12.2.1 项目在 Linux 上可编译。

### 2.3 测试原始输出（关键行）

```text
已通过! - 失败: 0，通过: 30，已跳过: 0，总计: 30  -  AgentTeam.Core.Tests.dll (net10.0)
失败!   - 失败: 2，通过: 103，已跳过: 0，总计: 105 - AgentTeam.Integration.Tests.dll (net10.0)
（AgentTeam.Runtime.Tests.dll 中没有可用测试）
=== TEST EXIT: 1 ===
```

| 测试项目 | 通过 | 失败 | 总计 |
|---|---|---|---|
| AgentTeam.Core.Tests | 30 | 0 | 30 |
| AgentTeam.Integration.Tests | 103 | 2 | 105 |
| AgentTeam.Runtime.Tests | — | — | 0（无可用测试） |
| 合计 | **133** | **2** | **135** |

失败用例（两次运行结果一致，可复现）：

```text
AgentTeam.Integration.Tests.FileToolTests.SymlinkPointingOutsideWorkspace_IsRejected [FAIL]
  错误消息: Assert.Equal() Failure: Values differ
Expected: PathEscape
Actual:   null
  at .../FileToolTests.cs:line 191

AgentTeam.Integration.Tests.ReadBoundaryTests.Symlink_inside_allowlist_pointing_outside_is_denied [FAIL]
  错误消息: Assert.False() Failure
Expected: False
Actual:   True
  at .../ReadBoundaryTests.cs:line 198
```

### 2.4 失败根因（已验证现象 + 推断代码路径）

两处失败共享同一个 helper：

- `src/AgentTeam.Tools/WorkspacePathResolver.cs:64` `TryResolveExistingAncestor`：从目标向上找**第一个已存在节点**，只对该节点调用 `ResolveLinkTarget(returnFinalTarget: true)`（第 83 行）。
- 当路径为 `link/secret.txt` 且 `link` 是指向工作区外的目录链接时：`File.Exists` 直接命中**真实文件**（经链接可见），因此探测点停在叶子文件；叶子本身不是链接，`ResolveLinkTarget` 返回 `null`，`resolved` 保持原路径 → 判定“在工作区内” → 放行。
- `ReadPolicy.cs:249/302/361` 的 `ReadBoundary` 复用同一 helper，所以读、写两条链路同时失效。

影响（推断）：`read_file`/`list_directory` 可经链接读取工作区外内容；`create_file`/`write_file`/`edit_file` 同样经 `TryResolve` 放行后可写到工作区外。这直接违反《安全与权限边界》第 1、2、11 条与需求 R16（“写入在任何档位下都不得越出工作区”）。

### 2.5 为什么台账显示“符号链接逃逸已覆盖”（推断，待 Windows 复核）

两个用例在无法创建链接时都**静默 `return`**（`FileToolTests.cs:180-187`、`ReadBoundaryTests.cs:185-189`），于是用例“通过”但什么也没断言。Windows 上 `Directory.CreateSymbolicLink` 非管理员/未开开发者模式会抛 `UnauthorizedAccessException`，因此历史台账的“符号链接逃逸通过”很可能是在**空跑**状态下统计的。Linux 上链接可创建，用例才真正执行并暴露缺陷。

> 这条同时说明：台账的“通过数”不能作为安全能力的证据，必须补充“用例是否真的执行”的判定。

---

## 3. 文档与代码不一致清单

级别：**阻断**＝会导致错误实现或错误结论；**高**＝误导读者判断进度/能力；**中**＝事实过时；**低**＝表述/编号瑕疵。

| 编号 | 位置 | 文档说法 | 代码/仓库事实 | 证据 | 级别 |
|---|---|---|---|---|---|
| D1 | `docs/status.md:14-28`、`docs/status.md:28` | 逐项引用提交号 `2d16a92`、`ba34db9`、`2d29b05`、`4851c43`、`5bd214c`、`4daa1ce`、`1423c22`、`ac943bf`、`096ac4a`、`abe58bc`、`45df901`、`7c7f8fe`、`e330859`、`d856d37` 作为完成证据 | 新仓库只有单根提交 `fc58753`；文档中 14 个短哈希**全部** `git cat-file` 失败（Not a valid object name） | `git cat-file -t <hash>` ×14 全失败 | 阻断 |
| D2 | `docs/status.md:3` vs `docs/status.md:40` | 同页先写“P1-11 界面两批完成（设置页未做）”，后写“UI 壳与轨迹（P1-11）未开始，`AgentTeam.Presentation` 无界面实现” | `MainWindow.axaml`（9.6KB）、`MainWindowViewModel.cs`（832 行）、`App.axaml.cs`（150 行，含组合根并启动视图模型）均已实现；界面含会话列表、消息流、变更复核面板、审批浮层、中止与成本摘要 | 文件存在 + 构建产物 | 阻断 |
| D3 | `docs/开发指南.md:53` | “当前 `AgentTeam.Presentation` 只有项目骨架，Avalonia UI 尚未实现（P1-11）；不要执行不存在的 UI 启动命令” | 同上；`AgentTeam.App` 可成功编译并已完成组合根接线，启动入口存在（实际显示需 Windows 图形会话，本次未验证） | 同 D2 | 高 |
| D4 | `docs/开发指南.md:100`、`docs/status.md:3`、`docs/testing/测试执行记录.md:53` | 测试基线“83 项通过”/“135 项通过（Core 30 + Integration 105）” | 实际 135 项中 133 通过、**2 失败** | §2.3 | 高 |
| D5 | `docs/总架构设计.md:272` | 首版注册表 6 个工具：`list_dir`、`read_file`、`search_text`、`write_file`、`read_artifact`、`update_plan` | 实际注册表（`ToolRegistry.CreateDefault`）：`create_file`、`edit_file`、`list_directory`、`read_file`、`search_text`、`write_file`；`read_artifact`、`update_plan` **未实现** | `ReadBoundaryTests.Registry_exposes_no_settings_tool` 断言的实际集合 | 阻断 |
| D6 | `docs/需求说明.md:118-124`、`docs/需求说明.md:122-123` | 工具表含 `list_dir`、`read_artifact`、`update_plan`；R7 计划可见、R13 大输出“可按需回读” | 三个均未实现：无 `list_dir`（是 `list_directory`）、无 `read_artifact`（只返回 `artifactRef`，模型无法回读）、无 `update_plan`（无计划面板，`MainWindowViewModel` 无计划状态） | 注册表 + 视图模型成员清单 | 高 |
| D7 | `docs/安全与权限边界.md:43` | “复核与撤回的后端接口已就绪，界面操作在下一批实现” | 界面已实现：`MainWindow.axaml:67` 变更复核面板、`:168` 审批浮层；视图模型有 `WithdrawCommand`、`ApproveCommand`、`DenyCommand`、`ConflictFilesText` | 文件行号 | 中 |
| D8 | `docs/总架构设计.md:306` | “原子性：先写同目录临时文件再替换，避免半写导致文件损坏；替换失败保留原文件” | 三个写入点都是直接 `File.WriteAllTextAsync`，无临时文件、无替换：`FileTools.cs:507`（create）、`582`（write）、`667`（edit） | 代码行 | 高 |
| D9 | `docs/开发指南.md:11`、`docs/adr/0002` 语境 | 环境要求“操作系统 Windows 10/11 x64” | 本次在 Linux + SDK 10.0.405 上构建 0 错误、105 项集成测试可执行（仅 UI 显示与 Windows 凭据管理器受限） | §2.2/§2.3 | 中 |
| D10 | `docs/开发规范.md:31` | “主分支为 `master`；当前仓库仅本地使用，未配置远程仓库，不执行推送” | 已配置 origin 指向 GitHub；远端默认分支 `master`；本地在 `trae/agent-54f2983239321e8d` | `git remote -v`、`git ls-remote` | 高 |
| D11 | `README.md:43` vs `docs/README.md:20` | 根 README “8 条已定决策”；文档索引 “9 条已定决策” | `docs/adr/` 实有 0001–0009 共 9 条 | `ls docs/adr` | 低 |
| D12 | `docs/adr/0007-packaging.md`、`docs/总架构设计.md:535` | 打包形态已定：自包含单文件发布（win-x64），`dotnet publish -r win-x64 --self-contained` | 仓库无任何发布配置：所有 csproj 无 `RuntimeIdentifier`/`SelfContained`/`PublishSingleFile`，无 `Properties/PublishProfiles`，无发布脚本 | 全量 csproj 内容 | 高 |
| D13 | `docs/总架构设计.md:3` | “本文是目标设计，仓库当前没有应用代码” | 仓库有 8 个源码项目、14 728 行 C# | `git ls-files` | 中 |
| D14 | `docs/status.md:41` | “回放与续跑（P1-12）未开始；仅存储层覆盖未完成运行标记” | 已实现两项：① `RunRecoveryService.cs`（69 行，标记 `Interrupted` + 写 `RunFinished{recovered:true}`），被 `AgentLoopTests.cs:204` 覆盖；② 界面**条目级回放**：`SelectedSession` 变更即调用 `LoadMessagesAsync`（`MainWindowViewModel.cs:309-322`、`363-390`），按 run 顺序重放 `items`，不发模型请求。缺三项：App 启动未调用 recovery、无续跑入口（`ISessionRunner.RunAsync` 无 `ParentRunId` 参数）、回放基于 `items` 而非 `events`（与文档 §5.5“回放与实时共用同一 Presenter”不符） | 文件 + 引用检索 | 高 |
| D15 | `docs/开发指南.md:88` | “当前没有日志级别与日志文件” | 事实一致（全仓库 0 处 `ILogger`/日志包引用），但这是待修缺陷而非可接受状态，见 S2 | 全仓库 grep | 低 |

补充事实（已验证，供文档纠偏时使用）：

- `docs/` 内部相对链接 0 处失效（脚本全量校验）。
- Schema 版本 v4（`StorageSchema.cs:14-17` 迁移 1–4），与《总架构设计》§5.4 的“评测数据 Schema v4”一致。
- 评测样例 `evals/samples/basic-1.0.0.json` 含 20 条任务，与文档“20 条样例”一致。
- `evals/` 未出现在根 README 的目录结构中（低）。

---

## 4. 重做顺序与验收标准

排序依据：**先修“会让数据越界”的安全缺陷 → 再修“失败后查不出原因”的可诊断性 → 再做出口里程碑（P1-12/P1-13）→ 绿基础上做有限重构 → 文档纠偏与功能迭代**。S1/S2 未完成前不建议叠加重构或新功能，否则无法区分回归来源。

### S1 安全：符号链接逃逸与写入原子性（P0）

| 项 | 内容 |
|---|---|
| 目标 | 读/写路径解析在“叶子文件经链接父目录可见”的情形下必须判定逃逸；写入不得产生半写文件 |
| 涉及文件 | `src/AgentTeam.Tools/WorkspacePathResolver.cs`（`TryResolveExistingAncestor`，64–99 行，调用点 47/61）、`src/AgentTeam.Tools/ReadPolicy.cs`（249/302/361 复用同一 helper）、`src/AgentTeam.Tools/FileTools.cs`（507/582/667 三处写入）、`tests/AgentTeam.Integration.Tests/FileToolTests.cs`、`tests/AgentTeam.Integration.Tests/ReadBoundaryTests.cs` |
| 做法要点 | ① 解析不再只取“第一个已存在节点”，而是从工作区根向下**逐段**解析每一级链接目标并重新拼接，最后对完整路径再校验一次包含关系（含大小写与实际分隔符）；② 写入改同目录临时文件 + `File.Replace`（已存在）或 `File.Move(overwrite:true)`（新建），失败保留原文件；③ 两个用例的 `catch { return; }` 必须去掉：xunit 2.9.3 没有 `Assert.Skip`，可选做法是引入 `Xunit.SkippableFact`（测试依赖需评审）实现动态跳过，或在无法创建链接时让用例**明确失败并提示环境**，同时在台账记“未执行”，禁止把无断言当成通过 |
| 风险 | 路径解析改动面小但影响所有工具；Windows 上 `File.Replace` 对 ACL/只读属性行为需实测；逐段解析可能带来额外 IO（可缓存已解析前缀） |
| 验收标准 | ① 全量 `dotnet test` 135 项 0 失败；② 两个现有符号链接用例在 Linux 真实执行并通过；Windows 若无法创建链接必须显示“跳过”而非“通过”；③ 新增用例：`CreateFile_ThroughSymlinkedDir_IsRejected`、`WriteFile_ThroughSymlinkedDir_IsRejected`、`EditFile_ThroughSymlinkedDir_IsRejected`，均断言 `PathEscape` 且目标文件未被修改；④ 新增半写用例：模拟替换失败（注入只读目录/占用）后原文件字节不变；⑤ 文档《安全与权限边界》§3 更新“原子写已实现/逐段链接解析”的实现说明 |
| 建议角色 | Coder 实现，Integrator 独立补写逃逸用例（不读实现推导预期） |

### S2 可诊断：FatalError 原因与日志（P0）

| 项 | 内容 |
|---|---|
| 目标 | 任何终止都必须能回答“为什么失败、在哪一步、错误码是什么”，并能离线排查 |
| 现状（已验证） | `AgentLoop.cs:301` 只调用 `FinishAsync(run, Failed, StopReason.FatalError)`；`FinishAsync`（985 行起）写入的 `RunFinished` 载荷只有 `status/stopReason/steps/tokens/cost`，不含错误码与消息；`ModelException` 详情仅在第 297 行以 `error = Kind` 塞进“已有部分文本”的 assistant 条目（无文本时连 Kind 都丢）。全仓库无日志框架 |
| 涉及文件 | `src/AgentTeam.Runtime/AgentLoop.cs`（259–302、985–1015）、`src/AgentTeam.Core/Domain.cs`（`StopReason`/`Run` 字段）、`src/AgentTeam.Storage/StorageSchema.cs`（如新增迁移 v5）、`src/AgentTeam.App/App.axaml.cs`、`src/AgentTeam.Cli/Program.cs`、新增日志组件 |
| 做法要点 | ① `Run`/`RunFinished` 增加结构化失败信息：`errorCode`（复用 `ModelErrorKind`/`ToolErrorCode` 词表）、脱敏 `errorMessage`、`statusCode`、`attempts`；② 失败时无论有无部分文本都写一条诊断条目；③ 日志：最小依赖方案是 `Microsoft.Extensions.Logging.Abstractions` + 自写文件 sink（写到 `%LOCALAPPDATA%\AgentTeam\logs\`，按天滚动），**不引入 Serilog 等新第三方**；如需新依赖走 ADR；④ 脱敏：屏蔽 `Authorization`/`Bearer`/`sk-`、`~` 替换家目录 |
| 风险 | 契约字段新增需同步 Coder/Integrator 与事件回放；日志可能泄漏路径与 prompt（需明确“默认仅本地、可关闭”）；`ModelException` 消息可能含端点 URL |
| 验收标准 | ① 三类故障用例：401、5xx 重试耗尽、流中断 → run 记录与 `RunFinished` 事件均含非空 `errorCode` 与脱敏消息；② 日志文件生成且用正则扫描 `Bearer`/`Authorization`/`sk-`/密钥命中 0 次；③ CLI 失败输出包含 `errorCode` 与日志路径；④ 新增 ≥3 个测试用例，全量测试 0 失败；⑤ 文档《开发指南》§6 更新“日志位置与等级” |
| 建议角色 | Architect 定字段契约 → Coder 实现 → Integrator 验证 |

### P1-12 回放与恢复（P1）

| 项 | 内容 |
|---|---|
| 目标 | 强杀后重启能标记中断、看到历史轨迹、并能续跑，且回放不触发模型请求 |
| 现状（已验证） | 条目级回放**已实现**：`SelectedSession` setter 触发 `LoadMessagesAsync`（`MainWindowViewModel.cs:309-322`），按 run 重放 `items`（`363-390`），不发模型请求。缺口四项：① `App.axaml.cs` 启动未调用 `RunRecoveryService`，非终态 run 不会被标 `Interrupted`；② 无续跑入口——`ISessionRunner.RunAsync`（`MainWindowViewModel.cs:10-14`）不接受 `ParentRunId`，`AppComposition.RunAsync` 也未透传；③ 回放读 `items` 而非 `events`，与文档 §5.5“回放与实时共用同一 Presenter”不一致；④ 界面不展示中断状态与断点位置 |
| 涉及文件 | `src/AgentTeam.App/App.axaml.cs`（启动时调用 recovery）、`src/AgentTeam.Presentation/MainWindowViewModel.cs`（`ISessionRunner` 增加 `ParentRunId`、续跑命令、中断态展示、回放来源切换）、`src/AgentTeam.App/MainWindow.axaml`（断点与继续入口）、`src/AgentTeam.Runtime/RunRecoveryService.cs` |
| 风险 | 回放与实时渲染若走两套映射会产生不一致（文档 §5.5 已要求共用 Presenter）；续跑需明确“不重复已完成写入”；改 `ISessionRunner` 签名会同时影响 App 组合根与视图模型测试 |
| 验收标准 | ① 启动扫描把非终态 run 置 `Interrupted` 并写 `RunFinished{recovered:true}`（现有用例 + App 级手工验证）；② 选择历史会话可看到条目与最终状态，并用计数 model client 断言 0 次请求（当前功能已有，缺自动化断言）；③ 续跑新建 run 且 `ParentRunId` 指向被中断 run，不重复写入（可断言 `change_set_files` 无重复路径）；④ 回放态与实时态的条目映射来自同一处实现（可断言同一函数产出，避免两套逻辑）；⑤ 全量测试 0 失败 |
| 建议角色 | Coder 实现，Integrator 用“重启后回放”场景验收，Front 只调整展示 |

### P1-13 端到端验收与文档（P1，Phase 1 出口）

| 项 | 内容 |
|---|---|
| 目标 | 逐条执行《需求说明》§8 的 7 条，登记真实命令与结果 |
| 依赖 | S1、S2、P1-12 完成；第 4 条（双 provider 切换）依赖功能迭代 F2；第 6 条依赖 P1-12；第 7 条需可控断网 |
| 涉及文件 | `docs/testing/测试执行记录.md`、`docs/status.md`、`docs/开发指南.md`、必要的验收脚本（放 `evals/` 或 `scripts/`，需先定位置） |
| 风险 | 真实 provider 需要凭据与计费；Windows 图形会话是硬条件（当前沙箱无图形，只能由用户在 Windows 上执行） |
| 验收标准 | 7 条逐条有“命令/操作 → 原始输出关键行 → 结论”，缺项写“未执行+原因”；台账不再出现无法复核的提交号；`dotnet test` 全绿 |
| 建议角色 | Integrator 主责，Front 协助界面项，Architect 复核“结论与契约一致” |

### R 有限局部重构（P1，必须在 S1/S2/P1-12 绿之后串行做）

| 子项 | 目标 | 涉及文件 | 风险 | 验收标准 |
|---|---|---|---|---|
| R1 AgentLoop 拆分 | 1101 行单类拆为“回合执行 / 工具编排 / 审批批处理 / 成本记账”四块，行为不变 | `src/AgentTeam.Runtime/AgentLoop.cs`、必要时新增同项目内小类 | 循环是核心路径，回归风险最高；拆错会破坏事件顺序与事务边界 | 重构前后既有用例的通过集合完全一致（不含期间新增用例），事件序列快照对比无差异；单文件 ≤400 行 |
| R2 组合根去重 | App 与 CLI 共用一套装配，provider 档位从 `settings.json` 读取而非硬编码 | `src/AgentTeam.App/App.axaml.cs`（41–100，硬编码端点 `https://ws-...aliyuncs.com/...` 与 `qwen3.8-27b`）、`src/AgentTeam.Cli/Program.cs`（41–75） | 组合根同时是安全边界（工作区、受信任设置、凭据解析）的唯一正确实现点，改动要保证 Windows 凭据路径不变 | App 与 CLI 使用同一装配入口；硬编码端点/模型名消失；无凭据时仍报 `CredentialMissing`；测试 0 失败 |
| R3 日志与规范落地 | 引入 S2 的日志接缝；补 `.editorconfig`（4 空格、UTF-8、换行） | 新增 `.editorconfig`、各组合根、`Directory.Build.props` | 编码风格变更会产生大面积格式 diff，需单独提交 | `dotnet format --verify-no-changes`（或等价检查）通过；构建仍 0 警告 |
| R4 空测试项目处置 | `AgentTeam.Runtime.Tests` 目前 0 用例 | `tests/AgentTeam.Runtime.Tests/` | 删除会减少“看起来有三个测试项目”的假象；保留需补用例 | 二选一并写入测试策略：要么移入 ≥5 个循环级用例，要么删除并在 `slnx`/文档同步 |

约束：R1 与 R2 不可并行（同文件冲突），每项单独分支、单独评审。

### D 文档纠偏（P0/P1，可与 S1 并行）

| 项 | 动作 | 目标文件 |
|---|---|---|
| D1 | 删除全部不可解析的提交号，改为“以本仓库提交时间线为准”；为避免再次失效，引用提交时用完整 40 位哈希并附 `git cat-file` 可解析校验 | `docs/status.md`、`docs/实施记录/2026-W51.md` |
| D2/D3 | 统一 P1-11 状态为“界面已实现（会话/消息/审批/变更/中止/成本/条目级回放），未做：设置页、计划面板、启动恢复接线、续跑入口、人工显示验证” | `docs/status.md`、`docs/开发指南.md` |
| D4 | 测试数字改为本次实测 133/2，并写明失败用例与原因；台账新增“是否真实执行”列 | `docs/开发指南.md`、`docs/testing/测试执行记录.md` |
| D5/D6 | 工具清单以代码为准（6 个：`create_file`/`edit_file`/`list_directory`/`read_file`/`search_text`/`write_file`）；`read_artifact`/`update_plan` 标注“未实现，需求 R7/R13 未满足” | `docs/需求说明.md`、`docs/总架构设计.md`、`docs/安全与权限边界.md` |
| D7/D14 | 更新现状：复核/撤回界面已实现；P1-12 的条目级回放已实现，缺口为启动恢复接线、续跑入口、回放来源统一 | `docs/安全与权限边界.md`、`docs/status.md` |
| D8 | 原子写改为“未实现，S1 待做”或实现后回填 | `docs/总架构设计.md` |
| D9/D10/D11/D12/D13/D15 | 环境要求与远程仓库事实、ADR 计数、打包配置状态、“仓库无应用代码”表述、日志状态，逐条改为仓库事实 | `docs/开发指南.md`、`docs/开发规范.md`、`README.md`、`docs/README.md`、`docs/adr/0007-packaging.md`、`docs/总架构设计.md` |

验收标准：文档内每个“已完成/已验证”都能在本仓库用命令或文件复核；链接与引用零失效；同一事实只在一处定义（状态页）。

### F 功能迭代（P1/P2，出口后再排）

| 子项 | 目标 | 涉及文件 | 风险 | 验收标准 |
|---|---|---|---|---|
| F1 补齐工具缺口 | 实现 `read_artifact`（R13 回读）与 `update_plan`（R7 计划可见）+ 计划面板 | `src/AgentTeam.Tools/`（新增工具 + 注册）、`src/AgentTeam.Presentation/MainWindowViewModel.cs`、`MainWindow.axaml` | `read_artifact` 必须复用只读策略与 8KB 上限，否则成为绕过审批的读取通道 | 只读工具免审批、越界仍拒绝；计划变更写事件并在界面同步；新增 ≥4 用例 |
| F2 provider 切换与设置页（R29/R31） | 档位增删改存 `settings.json`，会话级覆盖，切换只影响下一次调用 | `App.axaml.cs`（去硬编码）、`ReadPolicy.cs` 同类受信任设置存储、`MainWindowViewModel.cs`/`MainWindow.axaml`、`AgentTeam.Model` | 档位里放错密钥会落盘；能力校验缺失会静默降级 | 两个档位真实切换并保留轨迹；不支持 toolCalling 的档位提交即拒绝；导出配置不含密钥 |
| F3 打包（T7） | 落地 `win-x64` 自包含单文件发布 | 各 csproj 或新增 publish profile、发布脚本、`docs/开发指南.md` | 体积与首启解压成本；签名缺失导致 SmartScreen 提示 | `dotnet publish -r win-x64 --self-contained -p:PublishSingleFile=true` 产物可启动；文档写入产物路径与体积 |

---

## 5. 未验证与风险登记

| 项 | 状态 | 说明 |
|---|---|---|
| Windows 图形会话下的窗口显示与点击 | 未验证 | 当前无图形会话；`MainWindow.axaml` 只经编译期校验 |
| 真实 provider 下的写入审批与撤回 | 未验证 | 历史仅跑过只读工具；需要凭据与真实端点 |
| 真实 usage 缓存字段与账单对账 | 未验证 | 适配器已解析，未与真实账单核对 |
| 符号链接用例在 Windows 的真实行为 | 待确认 | 本次失败发生在 Linux；Windows 上是否因权限静默跳过需复核（见 §2.5） |
| 评测 20 条样例在真实模型上的稳定性 | 未验证 | 仅有替身模型覆盖 |
| 打包与分发 | 未实现 | 无任何发布配置（D12） |

---

## 6. 附录：本次核对使用的命令

```bash
git log -1 --oneline
git ls-files | wc -l
git rev-parse --abbrev-ref HEAD
git ls-remote --symref origin HEAD
git cat-file -t <14 个文档引用哈希>
dotnet build AgentTeam.slnx -c Debug
dotnet test AgentTeam.slnx -c Debug --nologo --no-build --verbosity minimal
dotnet test tests/AgentTeam.Integration.Tests -c Debug --no-build --filter "FullyQualifiedName~Symlink"
```

环境准备：`dotnet-install.sh --version 10.0.405 --install-dir "$HOME/.dotnet"`（返回 already installed，SDK 10.0.405 可直接使用）。

只读声明：本文只新增 `docs/reviews/2026-12-19-rebuild-plan.md`；仓库 tracked 文件未改动，未执行 `git add/commit/push`。
