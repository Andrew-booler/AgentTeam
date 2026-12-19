namespace AgentTeam.Core;

/// <summary>大输出落盘的索引记录；文件本体在 artifacts 目录，数据库只存元数据。</summary>
public sealed record Artifact(
    string Id,
    string RunId,
    string RelativePath,
    long Bytes,
    string Sha256,
    string? Preview,
    DateTimeOffset CreatedAt);

/// <summary>存储根目录；数据库与 artifacts 都放在其下，便于整体导出与测试隔离。</summary>
public sealed record StoreOptions(string RootPath)
{
    public string DatabasePath => Path.Combine(RootPath, "agentteam.db");

    public string ArtifactsDirectory => Path.Combine(RootPath, "artifacts");
}

/// <summary>
/// 会话/运行/条目/工具调用/审批/事件的持久化接口。
/// 实现只负责读写与事务，不判断业务规则：状态是否合法、是否需要确认由 Runtime 决定。
/// </summary>
public interface IAgentStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task CreateSessionAsync(Session session, CancellationToken cancellationToken = default);

    Task<Session?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Session>> ListSessionsAsync(CancellationToken cancellationToken = default);

    Task CreateRunAsync(Run run, CancellationToken cancellationToken = default);

    Task UpdateRunAsync(Run run, CancellationToken cancellationToken = default);

    Task<Run?> GetRunAsync(string runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Run>> ListRunsAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>未正常结束的运行（idle/planning/approving/acting），供崩溃恢复扫描。</summary>
    Task<IReadOnlyList<Run>> ListUnfinishedRunsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 崩溃恢复抢占：在单个事务内把候选运行中仍处于非终态的行标记为给定终态，返回受影响行数大于 0 的运行。
    /// 并发恢复（多进程/多连接）时同一运行只会被一个调用者抢到，没抢到的直接跳过。
    /// </summary>
    Task<IReadOnlyList<Run>> TryMarkRunsInterruptedAsync(
        IReadOnlyList<Run> candidates,
        CancellationToken cancellationToken = default);

    /// <summary>分配会话内下一个事件序号并追加事件，同时推进 sessions.last_event_seq。</summary>
    Task<AgentEvent> AppendEventAsync(AgentEvent agentEvent, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentEvent>> ListEventsAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken cancellationToken = default);

    Task AppendItemAsync(Item item, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在事务内取该运行的下一个条目序号（COALESCE(MAX(seq),0)+1）并追加条目，忽略传入的 Seq；
    /// 唯一冲突时重算重试。恢复注记与其它并发写者共用该入口，避免同一运行序号重复。
    /// </summary>
    Task<Item> AppendItemNextSeqAsync(Item item, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Item>> ListItemsAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>只返回仍参与上下文装配的条目（ContextStatus = Active）。</summary>
    Task<IReadOnlyList<Item>> ListActiveItemsAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>把原文条目标记为 Compacted 并指向摘要条目；原文保留，不删除、不改写。</summary>
    Task MarkItemsCompactedAsync(
        IReadOnlyCollection<string> itemIds,
        string summaryItemId,
        CancellationToken cancellationToken = default);

    Task AppendToolInvocationAsync(ToolInvocation invocation, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ToolInvocation>> ListInvocationsAsync(string runId, CancellationToken cancellationToken = default);

    Task AppendApprovalAsync(Approval approval, CancellationToken cancellationToken = default);

    Task UpdateApprovalAsync(Approval approval, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Approval>> ListApprovalsAsync(string runId, CancellationToken cancellationToken = default);

    Task CreateChangeSetAsync(ChangeSet changeSet, CancellationToken cancellationToken = default);

    Task UpdateChangeSetAsync(ChangeSet changeSet, CancellationToken cancellationToken = default);

    Task<ChangeSet?> GetChangeSetAsync(string runId, CancellationToken cancellationToken = default);

    Task AppendChangeSetFileAsync(ChangeSetFile file, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChangeSetFile>> ListChangeSetFilesAsync(
        string changeSetId,
        CancellationToken cancellationToken = default);

    /// <summary>删除会话及其级联数据，并清理该会话的 artifact 文件（含写入快照）。</summary>
    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task CreatePriceBookAsync(PriceBook priceBook, CancellationToken cancellationToken = default);

    Task AppendModelPriceAsync(ModelPrice price, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PriceBook>> ListPriceBooksAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModelPrice>> ListModelPricesAsync(
        string priceBookId,
        CancellationToken cancellationToken = default);

    Task AppendModelCallAsync(ModelCallRecord call, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModelCallRecord>> ListModelCallsAsync(
        string runId,
        CancellationToken cancellationToken = default);

    /// <summary>运行结束把估算成本结算为结算成本；返回受影响行数。</summary>
    Task<int> SettleModelCallsAsync(string runId, CancellationToken cancellationToken = default);

    Task UpsertRunCostSummaryAsync(RunCostSummary summary, CancellationToken cancellationToken = default);

    Task<RunCostSummary?> GetRunCostSummaryAsync(
        string runId,
        CancellationToken cancellationToken = default);

    Task CreateEvalSuiteAsync(EvalSuite suite, CancellationToken cancellationToken = default);

    Task<EvalSuite?> GetEvalSuiteAsync(string suiteId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EvalSuite>> ListEvalSuitesAsync(CancellationToken cancellationToken = default);

    Task AppendEvalTaskAsync(EvalTask task, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EvalTask>> ListEvalTasksAsync(
        string suiteId,
        CancellationToken cancellationToken = default);

    Task CreateEvalRunAsync(EvalRun evalRun, CancellationToken cancellationToken = default);

    Task UpdateEvalRunAsync(EvalRun evalRun, CancellationToken cancellationToken = default);

    Task<EvalRun?> GetEvalRunAsync(string evalRunId, CancellationToken cancellationToken = default);

    /// <summary>按任务集版本、provider、时间范围查询评测运行。</summary>
    Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(
        string? suiteId = null,
        string? providerId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default);

    Task AppendEvalAttemptAsync(EvalAttempt attempt, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EvalAttempt>> ListEvalAttemptsAsync(
        string evalRunId,
        string? taskId = null,
        CancellationToken cancellationToken = default);

    Task UpsertEvalTaskResultAsync(EvalTaskResult result, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EvalTaskResult>> ListEvalTaskResultsAsync(
        string evalRunId,
        CancellationToken cancellationToken = default);
}

/// <summary>artifact 的落盘与回读；数据库行由实现写入，调用方只持有引用。</summary>
public interface IArtifactStore
{
    Task<Artifact> SaveAsync(
        string runId,
        ReadOnlyMemory<byte> content,
        string? preview = null,
        CancellationToken cancellationToken = default);

    Task<Artifact?> GetAsync(string artifactId, CancellationToken cancellationToken = default);

    Task<byte[]> ReadAsync(string artifactId, CancellationToken cancellationToken = default);
}
