using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentTeam.Core;

/// <summary>一次运行（Run）的状态。Interrupted 是终态：续跑会新建 Run 并通过 ParentRunId 关联。</summary>
public enum RunStatus
{
    Idle,
    Planning,
    Approving,
    Acting,
    Completed,
    Aborted,
    Failed,
    Interrupted
}

/// <summary>上下文条目的种类；条目是“模型会看到的内容”，可被压缩移出上下文。</summary>
public enum ItemKind
{
    UserMessage,
    AssistantMessage,
    ToolCall,
    ToolResult,
    Summary,
    Approval,
    SystemNote
}

/// <summary>条目当前是否在上下文中；压缩只改变状态，不删除原文。</summary>
public enum ItemContextStatus
{
    Active,
    Compacted
}

/// <summary>工具风险等级；首版只产生 ReadOnly 与 Write。</summary>
public enum ToolRisk
{
    ReadOnly,
    Write,
    Execute,
    Network
}

/// <summary>
/// 审批结果。四类决策互不合并：批准、拒绝、超时（流程上按拒绝处理）、用户取消（中止运行时关闭待决单）。
/// 用户取消不计入熔断计数。
/// </summary>
public enum ApprovalDecision
{
    Pending,
    AutoApproved,
    Approved,
    Denied,
    TimedOut,
    Exempted,
    Canceled
}

/// <summary>工具执行结果；Unknown 表示进程或应用在结果落库前中断，不能假定成功或失败。</summary>
public enum ToolOutcome
{
    Succeeded,
    Failed,
    Unknown
}

/// <summary>运行结束原因，写入轨迹便于事后判断是否被上限截断。</summary>
public enum StopReason
{
    None,
    Completed,
    Aborted,
    MaxSteps,
    BudgetExceeded,
    Timeout,
    Breaker,
    FatalError,
    Interrupted
}

/// <summary>追加式事件类型；UI 与存储共同消费。</summary>
public enum EventType
{
    RunStarted,
    ModelRequested,
    ModelDelta,
    AssistantMessage,
    PlanUpdated,
    ApprovalRequested,
    ApprovalBatchRequested,
    ApprovalDecided,
    ToolStarted,
    ToolProgress,
    ToolFinished,
    ContextCompacted,
    CompactionFailed,
    RunFinished,
    ReadPolicyChanged,
    AllowlistEntryAdded,
    AllowlistEntryRemoved,
    OutsideRead,
    ChangeSetCreated,
    SnapshotRecorded,
    WriteApplied,
    ReviewRecorded,
    WithdrawRequested,
    WithdrawResult
}

/// <summary>先写后审：一次运行的全部写入聚合为一个变更集，可整体复核与撤回。</summary>
public enum ChangeSetStatus
{
    PendingReview,
    Reviewed,
    Withdrawn,
    PartiallyWithdrawn
}

/// <summary>写入操作类型；create 表示原先不存在，撤回时删除文件。</summary>
public enum WriteOperation
{
    Create,
    Overwrite,
    Append,
    Edit
}

public sealed record ChangeSet(
    string Id,
    string RunId,
    string SessionId,
    ChangeSetStatus Status,
    int FileCount,
    int AddedLines,
    int DeletedLines,
    long Bytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReviewedAt = null,
    string? ReviewNote = null);

/// <summary>变更集中的单个文件；SnapshotRef 指向写入前原文 artifact。</summary>
public sealed record ChangeSetFile(
    string Id,
    string ChangeSetId,
    string Path,
    WriteOperation Operation,
    bool ExistedBefore,
    string? SnapshotRef,
    string? BeforeHash,
    string AfterHash,
    int AddedLines,
    int DeletedLines,
    long Bytes);

/// <summary>读取档位：只影响读取；写入在任何档位下都不得越出工作区。默认 DenyOutside。</summary>
public enum ReadAccessMode
{
    DenyOutside,
    Allowlist,
    AllowAll
}

/// <summary>模型调用目的：主循环对话、上下文压缩、评测判定、标题生成。</summary>
public enum ModelCallPurpose
{
    Main,
    Compaction,
    Judge,
    Title
}

/// <summary>价格表版本：价格是数据不是代码，旧版本保留以便复算历史成本。</summary>
public sealed record PriceBook(
    string Id,
    DateTimeOffset EffectiveFrom,
    string Currency,
    string SourceUrl,
    DateTimeOffset VerifiedAt,
    string? Notes = null);

/// <summary>单个模型的价格行：四段价 + 可选的批量与长上下文系数；金额统一用 decimal。</summary>
public sealed record ModelPrice(
    string Id,
    string PriceBookId,
    string ProviderId,
    string ModelPattern,
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal? CacheReadPerMTok = null,
    decimal? CacheWrite5mPerMTok = null,
    decimal? CacheWrite1hPerMTok = null,
    decimal? BatchMultiplier = null,
    int? LongContextThreshold = null,
    decimal? LongContextMultiplier = null,
    int? MinCacheableTokens = null);

/// <summary>
/// 一次模型调用的账目。CostEstimatedUsd 在流结束时按 usage 估算，CostSettledUsd 在运行结束时结算；
/// PriceRowId 为空表示“未定价”，不得按 0 元计入成本。
/// </summary>
public sealed record ModelCallRecord(
    string Id,
    string RunId,
    int Step,
    ModelCallPurpose Purpose,
    string ProviderId,
    string Model,
    string RequestDigest,
    long InputTokens,
    long CachedReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    string? PriceBookId,
    string? PriceRowId,
    decimal? CostEstimatedUsd,
    decimal? CostSettledUsd,
    bool UsageIncomplete,
    long LatencyMs,
    int Attempts,
    DateTimeOffset CreatedAt)
{
    public bool Priced => PriceRowId is not null;
}

/// <summary>按步骤的成本分摊；Step 为产出该次模型调用的循环步号。</summary>
public sealed record StepCost(int Step, int Calls, decimal CostUsd);

/// <summary>按工具的成本分摊：该步骤模型调用成本按实际执行的工具调用数均摊。</summary>
public sealed record ToolCost(string Tool, int Calls, decimal CostUsd);

/// <summary>运行级成本汇总。CostEstimatedUsd / CostSettledUsd 为 null 表示全部或部分未定价，
/// 同时用 PricedCalls / UnpricedCalls 与 PriceStatus 显式暴露，避免静默按 0 计算。
/// </summary>
public sealed record RunCostSummary(
    string RunId,
    int Calls,
    int PricedCalls,
    int UnpricedCalls,
    long InputTokens,
    long CachedReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    long ReasoningTokens,
    decimal? CostEstimatedUsd,
    decimal? CostSettledUsd,
    decimal CostCompactionUsd,
    string PriceStatus,
    string Outcome,
    IReadOnlyList<StepCost> Steps,
    IReadOnlyList<ToolCost> Tools,
    DateTimeOffset CreatedAt);

/// <summary>判定器类型，按优先级从高到低：文件哈希/终态 > 测试脚本 > 带参考答案的 judge > 纯 rubric。</summary>
public enum EvalJudgeKind
{
    FileHash,
    TestScript,
    Judge,
    Rubric
}

/// <summary>任务集：带版本号，改题必须升版本，历史结果按版本隔离。</summary>
public sealed record EvalSuite(
    string Id,
    string Name,
    string Version,
    DateTimeOffset CreatedAt,
    string SourcePath,
    string? PriceBookId = null,
    string? Notes = null);

/// <summary>
/// 单个评测任务。夹具、期望产物、允许工具均以 JSON 文本存放，便于任务清单整体版本化；
/// Script / Rubric / ReferenceAnswer 对应不同判定方式。
/// </summary>
public sealed record EvalTask(
    string Id,
    string SuiteId,
    string Title,
    string Prompt,
    EvalJudgeKind JudgeKind,
    string FixtureJson,
    string ExpectJson,
    string AllowedToolsJson,
    decimal MaxCostUsd,
    int MaxDurationSeconds,
    int Repeats,
    string? Script = null,
    string? Rubric = null,
    string? ReferenceAnswer = null);

/// <summary>一次评测运行：同一任务集版本 + 同一 provider 档位 + 固定配置摘要。</summary>
public sealed record EvalRun(
    string Id,
    string SuiteId,
    string SuiteVersion,
    string ProviderId,
    string Model,
    string ToolsetHash,
    string? PriceBookId,
    string ConfigDigest,
    int Repeats,
    int TaskCount,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt = null);

/// <summary>单次尝试的判定明细；判定依据的原始输出存 artifact，摘要留在 Summary。</summary>
public sealed record EvalAttempt(
    string Id,
    string EvalRunId,
    string TaskId,
    int Attempt,
    string RunId,
    bool Passed,
    EvalJudgeKind JudgeKind,
    bool IsGate,
    string Summary,
    string? OutputRef,
    decimal? CostUsd,
    int Steps,
    long DurationMs,
    string? Error = null,
    int UnpricedCalls = 0);

/// <summary>任务级聚合：通过次数、是否全过（pass^k）、成功标记与平均成本/步数。</summary>
public sealed record EvalTaskResult(
    string Id,
    string EvalRunId,
    string TaskId,
    int Attempts,
    int PassedAttempts,
    bool PassAll,
    bool Success,
    decimal? AvgCostUsd,
    double AvgSteps,
    int UnpricedCalls,
    EvalJudgeKind JudgeKind,
    bool IsGate);

/// <summary>会话持有事件序号游标（LastEventSeq），事件序号在会话内全局单调，跨 Run 连续。</summary>
public sealed record Session(
    string Id,
    string Title,
    string WorkspaceRoot,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Archived = false,
    long LastEventSeq = 0);

/// <summary>一次尝试。续跑不复活旧 Run：新建 Run 并写 ParentRunId，旧 Run 保持 Interrupted。</summary>
public sealed record Run(
    string Id,
    string SessionId,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    StopReason StopReason,
    int Steps,
    long TokensIn,
    long TokensOut,
    decimal CostEstimate,
    string AgentId = "main",
    string? ParentRunId = null);

/// <summary>上下文条目。压缩把 ContextStatus 置为 Compacted 并记 CompactedByItemId，原文保留。</summary>
public sealed record Item(
    string Id,
    string RunId,
    long Seq,
    ItemKind Kind,
    string Role,
    string PayloadJson,
    int TokenEstimate,
    string AgentId,
    DateTimeOffset CreatedAt,
    int PayloadVersion = 1,
    string? OriginInvocationId = null,
    ItemContextStatus ContextStatus = ItemContextStatus.Active,
    string? CompactedByItemId = null);

/// <summary>模型输出中的工具调用意图，只在内存流转，不单独落库。</summary>
public sealed record ToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

/// <summary>审批范围的结构化表达：豁免匹配使用“工具 + 操作 + 路径范围”，而不是字符串前缀。</summary>
public sealed record ApprovalScope(
    string ToolName,
    string PathScope,
    string Operation);

/// <summary>一次审批从发起到决策的完整记录；拒绝与超时不得写成工具失败。</summary>
public sealed record Approval(
    string Id,
    string RunId,
    string Tool,
    ToolRisk Risk,
    ApprovalScope Scope,
    string ArgumentsJson,
    string ArgumentsHash,
    ApprovalDecision Decision,
    DateTimeOffset RequestedAt,
    DateTimeOffset? DecidedAt);

/// <summary>一次真实执行的记录。被拒绝的调用不产生本记录，只留 Approval 与上下文条目。</summary>
public sealed record ToolInvocation(
    string Id,
    string RunId,
    string ItemId,
    string? ApprovalId,
    string Tool,
    string ArgumentsJson,
    ToolRisk Risk,
    ApprovalDecision Decision,
    ToolOutcome Outcome,
    string? ErrorCode,
    long DurationMs,
    int? ExitCode,
    string? OutputRef,
    int Attempt = 1,
    int Step = 0);

/// <summary>事件信封：UI 与存储的唯一事实流，payload 以 JSON 存放并按 PayloadVersion 演进。</summary>
public sealed record AgentEvent(
    string SessionId,
    long Seq,
    string RunId,
    string AgentId,
    EventType Type,
    string PayloadJson,
    DateTimeOffset Timestamp,
    int PayloadVersion = 1);

/// <summary>统一的序列化设置：camelCase 字段、枚举以字符串输出，避免数值枚举导致契约漂移。</summary>
public static class AgentTeamJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
