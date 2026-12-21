using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;

namespace AgentTeam.Runtime;

public sealed record ApprovalOptions(TimeSpan? Timeout = null, int MaxDenialsPerScope = 2)
{
    public TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromMinutes(5);
}

public enum ApprovalOutcome
{
    Approved,
    Exempted,
    Denied,
    TimedOut,
    Canceled,
    Breaker
}

public sealed record ApprovalRequest(
    string ApprovalId,
    string RunId,
    string Tool,
    ToolRisk Risk,
    ApprovalScope Scope,
    string ArgumentsJson,
    string ArgumentsHash,
    string ArgumentsSummary,
    DateTimeOffset RequestedAt);

public sealed record ApprovalTicket(ApprovalRequest? Request, Task<ApprovalOutcome> Decision);

/// <summary>批量审批的一项：工具 + 参数，审批范围由工具自行给出。</summary>
public sealed record BatchApprovalInput(IAgentTool Tool, JsonElement Arguments, string ArgumentsJson);

/// <summary>批量审批结果；Items 与输入顺序一一对应。</summary>
public sealed record BatchApprovalResult(string BatchId, IReadOnlyList<ApprovalTicket> Items);

/// <summary>
/// 审批协调：负责落库、事件、超时与熔断计数，并驱动运行在 Approving 与后续状态之间转移。
/// 同一路径（工具 + 操作 + 路径）在会话内被批准过一次后自动豁免，并留下 Exempted 审批记录。
/// 批量审批只产生一次状态转移，逐项决策由调用方聚合处理。
/// </summary>
public sealed class ApprovalService
{
    private readonly IAgentStore _store;
    private readonly ApprovalOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);

    public ApprovalService(
        IAgentStore store,
        ApprovalOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options ?? new ApprovalOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public TimeSpan Timeout => _options.EffectiveTimeout;

    public IReadOnlyList<ApprovalRequest> Pending
    {
        get
        {
            lock (_gate)
            {
                return _pending.Values.Select(item => item.Request).ToArray();
            }
        }
    }

    /// <summary>
    /// 请求审批：写 Pending 记录与 ApprovalRequested 事件，运行转 Approving，随后挂起等待决策或超时。
    /// 只读工具或无需审批的写入直接放行；命会话豁免时写 Exempted 记录并立即放行。
    /// <paramref name="allowSessionExemption"/> 为 false（阈值任一维为 0）时不做会话豁免，必须人工决策。
    /// </summary>
    public async Task<ApprovalTicket> RequestAsync(
        ToolContext context,
        IAgentTool tool,
        JsonElement arguments,
        string argumentsJson,
        CancellationToken cancellationToken = default,
        bool allowSessionExemption = true)
    {
        var intent = tool.DescribeIntent(context, arguments);
        if (tool.Risk == ToolRisk.ReadOnly || intent is null || !tool.RequiresApproval)
        {
            return new ApprovalTicket(null, Task.FromResult(ApprovalOutcome.Approved));
        }

        var run = await _store.GetRunAsync(context.RunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"运行不存在：{context.RunId}");

        var now = _timeProvider.GetUtcNow();
        var scope = new ApprovalScope(tool.Name, intent.PathScope, intent.Operation);
        var hash = Hash(argumentsJson);
        var summary = Summarize(argumentsJson);

        if (allowSessionExemption && await HasApprovedInSessionAsync(run, scope, cancellationToken).ConfigureAwait(false))
        {
            return await CreateExemptedTicketAsync(
                run,
                tool,
                scope,
                argumentsJson,
                hash,
                summary,
                now,
                cancellationToken).ConfigureAwait(false);
        }

        var request = new ApprovalRequest(
            Guid.NewGuid().ToString("N"),
            context.RunId,
            tool.Name,
            tool.Risk,
            scope,
            argumentsJson,
            hash,
            summary,
            now);

        await AppendPendingAsync(request, cancellationToken).ConfigureAwait(false);
        await AppendEventAsync(run, EventType.ApprovalRequested, request, decision: null, now, cancellationToken)
            .ConfigureAwait(false);
        await ApplyStatusAsync(run, RunStatus.Approving, StopReason.None, cancellationToken).ConfigureAwait(false);

        var completion = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingApproval(request, completion);
        lock (_gate)
        {
            _pending[request.ApprovalId] = pending;
        }

        _ = GuardTimeoutAsync(pending);

        return new ApprovalTicket(request, completion.Task);
    }

    /// <summary>
    /// 批量审批：一轮内多个写入合并为一次确认，逐项可批准/拒绝；只做一次 Approving 状态转移。
    /// 已命中豁免的项直接返回 Exempted 票据；<paramref name="allowSessionExemption"/> 为 false 时不做豁免。
    /// Items 顺序与 inputs 一致。
    /// </summary>
    public async Task<BatchApprovalResult> RequestBatchAsync(
        ToolContext context,
        IReadOnlyList<BatchApprovalInput> inputs,
        CancellationToken cancellationToken = default,
        bool allowSessionExemption = true)
    {
        var run = await _store.GetRunAsync(context.RunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"运行不存在：{context.RunId}");

        var batchId = Guid.NewGuid().ToString("N");
        var tickets = new List<ApprovalTicket>(inputs.Count);
        var pendingItems = new List<PendingApproval>();
        var now = _timeProvider.GetUtcNow();

        foreach (var input in inputs)
        {
            var intent = input.Tool.DescribeIntent(context, input.Arguments)
                ?? new ApprovalIntent("write", ".");
            var scope = new ApprovalScope(input.Tool.Name, intent.PathScope, intent.Operation);
            var hash = Hash(input.ArgumentsJson);
            var summary = Summarize(input.ArgumentsJson);

            if (allowSessionExemption
                && await HasApprovedInSessionAsync(run, scope, cancellationToken).ConfigureAwait(false))
            {
                tickets.Add(await CreateExemptedTicketAsync(
                    run,
                    input.Tool,
                    scope,
                    input.ArgumentsJson,
                    hash,
                    summary,
                    now,
                    cancellationToken).ConfigureAwait(false));
                continue;
            }

            var request = new ApprovalRequest(
                Guid.NewGuid().ToString("N"),
                context.RunId,
                input.Tool.Name,
                input.Tool.Risk,
                scope,
                input.ArgumentsJson,
                hash,
                summary,
                now);

            await AppendPendingAsync(request, cancellationToken).ConfigureAwait(false);
            await AppendEventAsync(run, EventType.ApprovalRequested, request, decision: null, now, cancellationToken)
                .ConfigureAwait(false);

            var completion = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new PendingApproval(request, completion, batchId);
            lock (_gate)
            {
                _pending[request.ApprovalId] = pending;
            }

            pendingItems.Add(pending);
            tickets.Add(new ApprovalTicket(request, completion.Task));
        }

        if (pendingItems.Count > 0)
        {
            await ApplyStatusAsync(run, RunStatus.Approving, StopReason.None, cancellationToken).ConfigureAwait(false);

            await AppendRawEventAsync(
                run,
                EventType.ApprovalBatchRequested,
                new
                {
                    batchId,
                    count = pendingItems.Count,
                    approvals = pendingItems.Select(item => new
                    {
                        approvalId = item.Request.ApprovalId,
                        tool = item.Request.Tool,
                        path = item.Request.Scope.PathScope,
                        operation = item.Request.Scope.Operation,
                        argumentsSummary = item.Request.ArgumentsSummary
                    }).ToArray()
                },
                now,
                cancellationToken).ConfigureAwait(false);

            foreach (var item in pendingItems)
            {
                _ = GuardTimeoutAsync(item);
            }
        }

        return new BatchApprovalResult(batchId, tickets);
    }

    /// <summary>由界面调用：批准/拒绝；未知或已处理返回 false。</summary>
    public async Task<bool> DecideAsync(
        string approvalId,
        ApprovalDecision decision,
        CancellationToken cancellationToken = default)
    {
        if (decision is not (ApprovalDecision.Approved or ApprovalDecision.Denied))
        {
            throw new ArgumentOutOfRangeException(nameof(decision), "只能批准或拒绝");
        }

        PendingApproval? pending;
        lock (_gate)
        {
            if (!_pending.Remove(approvalId, out pending))
            {
                return false;
            }
        }

        pending.CancelTimeout();

        if (pending.IsBatch)
        {
            await CompleteBatchItemAsync(pending, decision, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await CompleteAsync(pending, decision, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// 用户中止运行时调用：把该 Run 下所有挂起审批一次性关闭为 Canceled，写入决策时间与 ApprovalDecided 事件，
    /// 不再保持待决。不计入熔断；运行状态由调用方按中止处理。
    /// </summary>
    public async Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
    {
        List<PendingApproval> pending;
        lock (_gate)
        {
            pending = _pending.Values
                .Where(item => string.Equals(item.Request.RunId, runId, StringComparison.Ordinal))
                .ToList();

            foreach (var item in pending)
            {
                _pending.Remove(item.Request.ApprovalId);
            }
        }

        foreach (var item in pending)
        {
            item.CancelTimeout();
            await CompleteCanceledAsync(item, cancellationToken).ConfigureAwait(false);
            item.Completion.TrySetResult(ApprovalOutcome.Canceled);
        }

        return pending.Count;
    }

    private async Task<ApprovalTicket> CreateExemptedTicketAsync(
        Run run,
        IAgentTool tool,
        ApprovalScope scope,
        string argumentsJson,
        string hash,
        string summary,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var request = new ApprovalRequest(
            Guid.NewGuid().ToString("N"),
            run.Id,
            tool.Name,
            tool.Risk,
            scope,
            argumentsJson,
            hash,
            summary,
            now);

        await _store.AppendApprovalAsync(
            new Approval(
                request.ApprovalId,
                run.Id,
                tool.Name,
                tool.Risk,
                scope,
                argumentsJson,
                hash,
                ApprovalDecision.Exempted,
                now,
                now),
            cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(run, EventType.ApprovalRequested, request, decision: null, now, cancellationToken)
            .ConfigureAwait(false);
        await AppendEventAsync(run, EventType.ApprovalDecided, request, ApprovalDecision.Exempted, now, cancellationToken)
            .ConfigureAwait(false);

        return new ApprovalTicket(request, Task.FromResult(ApprovalOutcome.Exempted));
    }

    private async Task AppendPendingAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        await _store.AppendApprovalAsync(
            new Approval(
                request.ApprovalId,
                request.RunId,
                request.Tool,
                request.Risk,
                request.Scope,
                request.ArgumentsJson,
                request.ArgumentsHash,
                ApprovalDecision.Pending,
                request.RequestedAt,
                null),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HasApprovedInSessionAsync(
        Run run,
        ApprovalScope scope,
        CancellationToken cancellationToken)
    {
        foreach (var sessionRun in await _store.ListRunsAsync(run.SessionId, cancellationToken).ConfigureAwait(false))
        {
            foreach (var approval in await _store.ListApprovalsAsync(sessionRun.Id, cancellationToken)
                .ConfigureAwait(false))
            {
                if (approval.Decision == ApprovalDecision.Approved
                    && string.Equals(approval.Tool, scope.ToolName, StringComparison.Ordinal)
                    && string.Equals(approval.Scope.Operation, scope.Operation, StringComparison.Ordinal)
                    && string.Equals(approval.Scope.PathScope, scope.PathScope, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task CompleteCanceledAsync(PendingApproval pending, CancellationToken cancellationToken)
    {
        var request = pending.Request;
        var decidedAt = _timeProvider.GetUtcNow();

        await _store.UpdateApprovalAsync(
            new Approval(
                request.ApprovalId,
                request.RunId,
                request.Tool,
                request.Risk,
                request.Scope,
                request.ArgumentsJson,
                request.ArgumentsHash,
                ApprovalDecision.Canceled,
                request.RequestedAt,
                decidedAt),
            cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(
            await RequireRunAsync(request.RunId, cancellationToken).ConfigureAwait(false),
            EventType.ApprovalDecided,
            request,
            ApprovalDecision.Canceled,
            decidedAt,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task GuardTimeoutAsync(PendingApproval pending)
    {
        try
        {
            await Task.Delay(_options.EffectiveTimeout, _timeProvider, pending.TimeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (!_pending.Remove(pending.Request.ApprovalId, out _))
            {
                return;
            }
        }

        if (pending.IsBatch)
        {
            await CompleteBatchItemAsync(pending, ApprovalDecision.TimedOut, CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            await CompleteAsync(pending, ApprovalDecision.TimedOut, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task CompleteBatchItemAsync(
        PendingApproval pending,
        ApprovalDecision decision,
        CancellationToken cancellationToken)
    {
        var request = pending.Request;
        var decidedAt = _timeProvider.GetUtcNow();

        await _store.UpdateApprovalAsync(
            new Approval(
                request.ApprovalId,
                request.RunId,
                request.Tool,
                request.Risk,
                request.Scope,
                request.ArgumentsJson,
                request.ArgumentsHash,
                decision,
                request.RequestedAt,
                decidedAt),
            cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(
            await RequireRunAsync(request.RunId, cancellationToken).ConfigureAwait(false),
            EventType.ApprovalDecided,
            request,
            decision,
            decidedAt,
            cancellationToken).ConfigureAwait(false);

        pending.Completion.TrySetResult(decision switch
        {
            ApprovalDecision.Approved => ApprovalOutcome.Approved,
            ApprovalDecision.TimedOut => ApprovalOutcome.TimedOut,
            _ => ApprovalOutcome.Denied
        });
    }

    private async Task CompleteAsync(
        PendingApproval pending,
        ApprovalDecision decision,
        CancellationToken cancellationToken)
    {
        var request = pending.Request;
        var decidedAt = _timeProvider.GetUtcNow();

        await _store.UpdateApprovalAsync(
            new Approval(
                request.ApprovalId,
                request.RunId,
                request.Tool,
                request.Risk,
                request.Scope,
                request.ArgumentsJson,
                request.ArgumentsHash,
                decision,
                request.RequestedAt,
                decidedAt),
            cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(
            await RequireRunAsync(request.RunId, cancellationToken).ConfigureAwait(false),
            EventType.ApprovalDecided,
            request,
            decision,
            decidedAt,
            cancellationToken).ConfigureAwait(false);

        var run = await RequireRunAsync(request.RunId, cancellationToken).ConfigureAwait(false);
        var outcome = decision == ApprovalDecision.Approved
            ? ApprovalOutcome.Approved
            : decision == ApprovalDecision.TimedOut
                ? ApprovalOutcome.TimedOut
                : ApprovalOutcome.Denied;

        if (decision == ApprovalDecision.Approved)
        {
            await ApplyStatusAsync(run, RunStatus.Acting, StopReason.None, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var denials = await CountDenialsAsync(request, cancellationToken).ConfigureAwait(false);
            if (denials >= _options.MaxDenialsPerScope)
            {
                await ApplyStatusAsync(run, RunStatus.Failed, StopReason.Breaker, cancellationToken)
                    .ConfigureAwait(false);
                outcome = ApprovalOutcome.Breaker;
            }
            else
            {
                await ApplyStatusAsync(run, RunStatus.Planning, StopReason.None, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        pending.Completion.TrySetResult(outcome);
    }

    private async Task<int> CountDenialsAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        var approvals = await _store.ListApprovalsAsync(request.RunId, cancellationToken).ConfigureAwait(false);

        // 熔断只统计模型反复撞同一堵墙：拒绝与超时计入，用户取消（中止运行）不计入。
        return approvals.Count(approval =>
            string.Equals(approval.Tool, request.Tool, StringComparison.Ordinal)
            && string.Equals(approval.Scope.PathScope, request.Scope.PathScope, StringComparison.OrdinalIgnoreCase)
            && string.Equals(approval.Scope.Operation, request.Scope.Operation, StringComparison.Ordinal)
            && approval.Decision is ApprovalDecision.Denied or ApprovalDecision.TimedOut);
    }

    private async Task ApplyStatusAsync(
        Run run,
        RunStatus target,
        StopReason stopReason,
        CancellationToken cancellationToken)
    {
        if (run.Status == target || RunStateMachine.IsTerminal(run.Status))
        {
            return;
        }

        var status = RunStateMachine.Transition(run.Status, target);
        var updated = run with { Status = status };

        if (RunStateMachine.IsTerminal(status))
        {
            updated = updated with
            {
                EndedAt = _timeProvider.GetUtcNow(),
                StopReason = stopReason
            };
        }

        await _store.UpdateRunAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    private async Task AppendEventAsync(
        Run run,
        EventType type,
        ApprovalRequest request,
        ApprovalDecision? decision,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        await AppendRawEventAsync(
            run,
            type,
            new
            {
                approvalId = request.ApprovalId,
                tool = request.Tool,
                risk = request.Risk.ToString(),
                path = request.Scope.PathScope,
                operation = request.Scope.Operation,
                argumentsHash = request.ArgumentsHash,
                argumentsSummary = request.ArgumentsSummary,
                decision = decision?.ToString()
            },
            timestamp,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task AppendRawEventAsync(
        Run run,
        EventType type,
        object payload,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        await _store.AppendEventAsync(
            new AgentEvent(run.SessionId, 0, run.Id, run.AgentId, type, JsonSerializer.Serialize(payload), timestamp),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Run> RequireRunAsync(string runId, CancellationToken cancellationToken)
    {
        return await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"运行不存在：{runId}");
    }

    private static string Hash(string argumentsJson)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(argumentsJson))).ToLowerInvariant();
    }

    private static string Summarize(string argumentsJson)
    {
        const int limit = 500;
        return argumentsJson.Length <= limit ? argumentsJson : argumentsJson[..limit];
    }

    private sealed class PendingApproval
    {
        public PendingApproval(
            ApprovalRequest request,
            TaskCompletionSource<ApprovalOutcome> completion,
            string? batchId = null)
        {
            Request = request;
            Completion = completion;
            BatchId = batchId;
            TimeoutCancellation = new CancellationTokenSource();
        }

        public ApprovalRequest Request { get; }

        public TaskCompletionSource<ApprovalOutcome> Completion { get; }

        public string? BatchId { get; }

        public bool IsBatch => BatchId is not null;

        public CancellationTokenSource TimeoutCancellation { get; }

        public CancellationToken TimeoutToken => TimeoutCancellation.Token;

        public void CancelTimeout()
        {
            TimeoutCancellation.Cancel();
            TimeoutCancellation.Dispose();
        }
    }
}
