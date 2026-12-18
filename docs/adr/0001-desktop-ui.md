# ADR-0001 桌面外壳与 UI 技术

> 状态：已采纳（2026-12-17）｜取代：无｜被取代：无
> 用途：记录桌面 UI 技术栈的选择与代价｜不负责：控件与页面设计（见 UI 任务）

## 背景

产品是 Windows 单机桌面应用，需要原生窗口、流式文本、工具卡片与审批面板。候选包括 WinUI 3、WPF、Web 前端外壳与 Avalonia；工作区已有 `VoiceTranslator` 使用 net10.0 + Avalonia 12.2.2。

## 决定

采用 **.NET 10 + Avalonia 12**，不采用 WinUI 3 与 Web 栈。

## 理由

- 单运行时、单语言，避免为 UI 再引入一套技术栈与构建链。
- 与工作区已有 Avalonia 项目同栈，样式与项目结构可复用。
- 内置 Fluent 主题，满足首版界面需要，不需要额外 UI 框架。
- XAML + MVVM 的视图层可以与 Runtime 解耦，便于 headless 验证循环。

## 影响面

- `AgentTeam.Presentation` 使用 Avalonia；UI 任务 P1-11 才真正落地。
- 打包按 ADR-0007 的自包含单文件方式发布。
- UI 自动化测试成本高于 headless 测试，首版以手工走查需求 §8 为主。

## 依据

- [技术选型 §1、§3](../技术选型.md)
- [总架构设计 §7](../总架构设计.md#7-windows-桌面端技术选型对比)
