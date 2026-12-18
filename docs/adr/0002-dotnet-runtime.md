# ADR-0002 实现语言与运行时基线

> 状态：已采纳（2026-12-17）｜取代：无｜被取代：无
> 用途：固定语言、运行时与 SDK 版本｜不负责：具体编码规范（见开发规范）

## 背景

项目需要长期维护的本机运行时；本机同时存在 .NET 7、8 与其他项目。.NET 10 于 2025-11-11 发布，为 LTS；.NET 11 为 STS。

## 决定

采用 **C# + .NET 10 LTS**，SDK 固定 **10.0.405**，`global.json` 使用 `rollForward: latestFeature`；所有项目目标框架为 `net10.0`。不引入第三方 Agent 框架，循环自研。

## 理由

- LTS 支持至 2028-11-14，适合作为新项目基线；.NET 11 为 STS，变更更活跃，不作为基线。
- 单 SDK 可构建全部项目，避免多目标框架带来的依赖分裂。
- 自研循环便于控制事件模型、审批与恢复语义。

## 影响面

- 所有 `.csproj` 目标 `net10.0`；构建要求 `dotnet --version` 返回 10.x。
- `Directory.Build.props` 开启 `Nullable`、`TreatWarningsAsErrors`，警告即失败。
- 发布按 ADR-0007 自包含，不要求用户预装运行时。

## 依据

- [技术选型 §4.1](../技术选型.md)
- [.NET 支持政策](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)
