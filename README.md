# AgentTeam

面向 Windows 的桌面应用，模仿 Trae Agent Team 的协作方式：用户提出任务，Agent 自主规划、调用工具、观察结果并继续执行，直到给出结论。

当前进度、未验证项与下一步见 [状态页](docs/status.md)；阶段划分与完成标准见 [roadmap](docs/roadmap.md)。

## 目录结构

```
├── docs/                     # 项目文档库（入口：docs/README.md）
│   ├── README.md             #   文档索引与维护规则
│   ├── status.md             #   唯一状态页
│   ├── 项目说明.md            #   项目定位、边界与术语
│   ├── 需求说明.md            #   功能需求与验收口径
│   ├── 业界调研.md            #   业界实现对比与取舍依据
│   ├── 技术选型.md            #   技术栈决策状态与结论
│   ├── 开工前决策清单.md       #   开工闸门与可延后事项
│   ├── Phase1任务拆解.md       #   任务、依赖与验证方式
│   ├── 总架构设计.md          #   分层、执行循环、模块边界
│   ├── 契约评审材料.md         #   v1 契约评审与拍板结果
│   ├── 安全与权限边界.md       #   自动/确认/拒绝清单
│   ├── 开发规范.md            #   代码、提交与文档规范
│   ├── 文档管理制度.md         #   文档分层、时机、预算与归档
│   ├── 开发指南.md            #   环境、构建、测试与 CLI 运行
│   ├── roadmap.md            #   阶段计划与完成标准
│   ├── adr/                  #   架构决策记录
│   ├── testing/              #   测试策略与执行记录
│   ├── eval/                 #   评测任务清单、判定器与报告说明
│   ├── research/             #   专题调研与评估报告
│   ├── knowledge/            #   知识管理方案与讨论纪要
│   ├── reviews/              #   文档/设计纠偏与评审记录
│   └── 实施记录/             #   按周记录实际改动与遗留问题
├── README.md
└── .gitignore
```

## 文档索引

| 文档 | 用途 |
|---|---|
| [docs/README.md](docs/README.md) | 文档库入口：阅读顺序、结构说明与维护规则 |
| [状态页](docs/status.md) | 当前阶段、已完成、未验证、阻塞、下一步 |
| [项目说明](docs/项目说明.md) | 这个项目要做什么、不做什么 |
| [需求说明](docs/需求说明.md) | 单 Agent 闭环的范围、功能需求与可验收标准 |
| [技术选型](docs/技术选型.md) | 语言、UI 框架、模型接入与打包方式的决策结论 |
| [ADR 索引](docs/adr/README.md) | 9 条已定决策的背景、理由、影响面与取代关系 |
| [开工前决策清单](docs/开工前决策清单.md) | 写代码前必须敲定的事项与可延后事项的触发条件 |
| [总架构设计](docs/总架构设计.md) | 分层结构、执行循环流程、多 Agent 扩展边界 |
| [契约评审材料](docs/契约评审材料.md) | v1 领域契约的评审结论与落地方式 |
| [安全与权限边界](docs/安全与权限边界.md) | 自动执行、必须确认、永不执行的操作清单 |
| [文档管理制度](docs/文档管理制度.md) | 必备文档、唯一出处、长度预算与归档规则 |
| [开发规范](docs/开发规范.md) | 命名、Git 提交与安全约定 |
| [开发指南](docs/开发指南.md) | 环境要求、构建、测试与 CLI 运行方式 |
| [roadmap](docs/roadmap.md) | 阶段目标、顺序与完成标准 |
| [测试策略](docs/testing/测试策略.md) | 测试层次、模拟边界与覆盖映射 |
| [测试执行记录](docs/testing/测试执行记录.md) | 真实执行过的命令与结果台账 |
| [评测说明](docs/eval/README.md) | 评测任务格式、判定器优先级、重复执行与报告 |
| [实施记录 2026-W51](docs/实施记录/2026-W51.md) | 初始化阶段的改动与遗留问题 |
| [2026-12-19 文档纠偏](docs/reviews/2026-12-19-docs-correction.md) | 本轮按实际代码纠正的文档事实、待确认项与未处理项 |
| [凭据管理说明](docs/凭据管理说明.md) | Windows 凭据管理器的写入、校验与删除 |

## 快速开始

环境要求见 [开发指南](docs/开发指南.md)。最短路径：

```powershell
dotnet build AgentTeam.slnx -c Debug --nologo
dotnet test AgentTeam.slnx -c Debug --nologo --no-build --verbosity minimal
```

桌面端（需 Windows 图形会话）：`dotnet run --project src/AgentTeam.App -c Debug --no-build`。CLI 运行需要先写入凭据，参数见 [开发指南 §5](docs/开发指南.md#5-cli-运行)。

## 约定

- 沟通、文档与提交说明默认使用中文；代码标识符遵循所选技术栈的通行风格。
- 进度只放 `docs/status.md`，过程明细放 `docs/实施记录/`，决策理由放 `docs/adr/`。
- 不提交任何密钥、令牌或本地环境配置；按 [.gitignore](.gitignore) 排除构建产物与本机文件。

## 许可

尚未确定。
