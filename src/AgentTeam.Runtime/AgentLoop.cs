using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentTeam.Runtime;

public sealed record LoopOptions(
    int MaxSteps = 40,
    long MaxTokens = 200_000,
    decimal MaxCost = 5m,
    TimeSpan? MaxDuration = null,
    int MaxConsecutiveFailures = 3,
    int MaxToolCallsPerTurn = 8,
    int ContextWindowTokens = 128_000,
    int CompactionThresholdPercent = 70,
    int KeepRecentRounds = 2,
    int MaxCompactionPasses = 2,
    long MaxFileWriteBytes = 2 * 1024 * 1024,
    int MaxWritesPerTurn = 20,
    int MaxAutoWriteFiles = 10,
    int MaxAutoWriteLines = 300,
    long MaxAutoWriteBytes = 2 * 1024 * 1024)
{
    public TimeSpan EffectiveMaxDuration => MaxDuration ?? TimeSpan.FromMinutes(30);
}

public sealed record LoopRequest(
    string SessionId,
    string ProviderId,
    string UserPrompt,
    string? SystemPrompt = null,
    string? ParentRunId = null,
    string AgentId = "main");

/// <summary>
/// 单 Agent 执行循环：装配上下文 → 流式请求模型 → 解析工具意图 → 只读直接执行 / 写操作走审批
/// → 结果回填为条目 → 回到规划，由模型判定是否结束。
/// 状态推进只经状态机，事实只经事件与条目落库。
/// </summary>
public sealed class AgentLoop
{
    private const int DeltaFlushThreshold = 2048;

    private readonly IModelClient _model;
    private readonly ToolRegistry _tools;
    private readonly IAgentStore _store;
    private readonly ApprovalService _approvals;
    private readonly IArtifactStore? _artifacts;
    private readonly LoopOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ContextCompactor _compactor;
    private readonly ReadBoundary? _readBoundary;
    private readonly ChangeSetService _changeSets;
    private readonly CostService _costs;
    private readonly ILogger<AgentLoop> _logger;
    private readonly IProviderRegistry? _providers;
    private readonly IWriteApprovalThresholdSource? _writeThresholds;

    public AgentLoop(
        IModelClient model,
        ToolRegistry tools,
        IAgentStore store,
        ApprovalService approvals,
        IArtifactStore? artifacts = null,
        LoopOptions? options = null,
        TimeProvider? timeProvider = null,
        ReadBoundary? readBoundary = null,
        ILogger<AgentLoop>? logger = null,
        IProviderRegistry? providers = null,
        IWriteApprovalThresholdSource? writeThresholdSource = null)
    {
        _model = model;
        _tools = tools;
        _store = store;
        _approvals = approvals;
        _artifacts = artifacts;
        _options = options ?? new LoopOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AgentLoop>.Instance;
        _providers = providers;
        _writeThresholds = writeThresholdSource;
        _costs = new CostService(_store, _timeProvider);
        _compactor = new ContextCompactor(_model, _store, _options, _costs, _timeProvider);
        _readBoundary = readBoundary;
        _changeSets = new ChangeSetService(_store, _artifacts, _timeProvider);
    }

    public async Task<Run> RunAsync(LoopRequest request, CancellationToken cancellationToken = default)
    {
        // 阈值只在 Run 入口取一次快照：运行中保存设置不改变本次判定，下一次 Run 才生效。
        // 未注入来源的入口（测试 / Eval / CLI）用显式 LoopOptions，不读 settings.json。
        var writeThresholds = _writeThresholds?.GetCurrent()
            ?? new WriteApprovalThresholds(
                _options.MaxAutoWriteFiles,
                _options.MaxAutoWriteLines,
                _options.MaxAutoWriteBytes);
        var allowSessionExemption = !writeThresholds.RequiresApprovalForEveryWrite;

        var session = await _store.GetSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"会话不存在：{request.SessionId}");

        var startedAt = _timeProvider.GetUtcNow();
        var run = new Run(
            Guid.NewGuid().ToString("N"),
            session.Id,
            RunStatus.Idle,
            startedAt,
            null,
            StopReason.None,
            0,
            0,
            0,
            0m,
            request.AgentId,
            request.ParentRunId);

        await _store.CreateRunAsync(run, cancellationToken).ConfigureAwait(false);

        var outsideReads = new OutsideReadCollector();
        var context = new ToolContext(
            session.WorkspaceRoot,
            run.Id,
            _artifacts,
            MaxFileBytes: _options.MaxFileWriteBytes,
            ReadBoundary: _readBoundary
                ?? new ReadBoundary(session.WorkspaceRoot, ReadPolicySnapshot.Default),
            OutsideReadSink: outsideReads);
        var systemPrompt = request.SystemPrompt ?? DefaultSystemPrompt(session.WorkspaceRoot);
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        var changeSetTotals = ChangeSetTotals.Empty;
        var seq = 0;

        var priceBook = await _costs.GetActivePriceBookAsync(startedAt, cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(
            run,
            EventType.RunStarted,
            new
            {
                providerId = request.ProviderId,
                parentRunId = request.ParentRunId,
                priceBookId = priceBook?.Id,
                budget = new
                {
                    maxSteps = _options.MaxSteps,
                    maxTokens = _options.MaxTokens,
                    maxCostUsd = _options.MaxCost,
                    maxDurationMinutes = _options.EffectiveMaxDuration.TotalMinutes,
                    maxWritesPerTurn = _options.MaxWritesPerTurn,
                    maxFileWriteBytes = _options.MaxFileWriteBytes,
                    maxAutoWriteFiles = writeThresholds.MaxAutoWriteFiles,
                    maxAutoWriteLines = writeThresholds.MaxAutoWriteLines,
                    maxAutoWriteBytes = writeThresholds.MaxAutoWriteBytes
                }
            },
            startedAt,
            cancellationToken).ConfigureAwait(false);

        run = await ApplyAsync(run, RunStatus.Planning, StopReason.None, cancellationToken).ConfigureAwait(false);
        seq = await AppendItemAsync(
            run,
            seq,
            ItemKind.UserMessage,
            "user",
            new { text = request.UserPrompt },
            cancellationToken).ConfigureAwait(false);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (run.Steps >= _options.MaxSteps)
                {
                    return await FinishAsync(run, RunStatus.Failed, StopReason.MaxSteps, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (_timeProvider.GetUtcNow() - run.StartedAt > _options.EffectiveMaxDuration)
                {
                    return await FinishAsync(run, RunStatus.Failed, StopReason.Timeout, cancellationToken)
                        .ConfigureAwait(false);
                }

                var tools = _tools.All
                    .Select(tool => new ToolDefinition(tool.Name, tool.Description, tool.ParametersSchema))
                    .ToArray();

                var compaction = await _compactor
                    .CompactIfNeededAsync(
                        session,
                        run,
                        request.ProviderId,
                        systemPrompt,
                        seq,
                        tools,
                        cancellationToken)
                    .ConfigureAwait(false);
                run = compaction.Run;
                seq = compaction.Seq;

                var messages = await BuildMessagesAsync(session, cancellationToken).ConfigureAwait(false);

                await AppendEventAsync(
                    run,
                    EventType.ModelRequested,
                    new
                    {
                        providerId = request.ProviderId,
                        messages = messages.Count,
                        tools = tools.Length,
                        contextTokens = compaction.ContextTokens,
                        compacted = compaction.Compacted,
                        step = run.Steps + 1
                    },
                    _timeProvider.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);

                var text = new StringBuilder();
                var chunk = new StringBuilder();
                var calls = new List<ModelToolCall>();
                ModelUsage? usage = null;
                var attempts = 1;
                var modelName = string.Empty;
                var callStopwatch = Stopwatch.StartNew();
                var finish = ModelFinishReason.Other;
                ModelException? streamError = null;

                try
                {
                    await foreach (var modelEvent in _model
                        .StreamAsync(new ModelRequest(request.ProviderId, messages, tools, systemPrompt), cancellationToken)
                        .ConfigureAwait(false))
                    {
                        switch (modelEvent)
                        {
                            case ModelTextDelta delta:
                                text.Append(delta.Text);
                                chunk.Append(delta.Text);
                                if (chunk.Length >= DeltaFlushThreshold)
                                {
                                    await AppendEventAsync(
                                        run,
                                        EventType.ModelDelta,
                                        new { text = chunk.ToString() },
                                        _timeProvider.GetUtcNow(),
                                        cancellationToken).ConfigureAwait(false);
                                    chunk.Clear();
                                }

                                break;

                            case ModelToolCallCompleted call:
                                calls.Add(new ModelToolCall(call.Id, call.Name, call.ArgumentsJson));
                                break;

                            case ModelAttempt attempt:
                                attempts = Math.Max(1, attempt.Attempts);
                                modelName = attempt.Model;
                                break;

                            case ModelUsage value:
                                usage = value;
                                break;

                            case ModelCompleted completed:
                                finish = completed.Reason;
                                break;
                        }
                    }
                }
                catch (ModelException exception)
                {
                    streamError = exception;
                }

                callStopwatch.Stop();

                var callRecord = await RecordModelCallAsync(
                    run,
                    request.ProviderId,
                    modelName,
                    messages,
                    tools,
                    systemPrompt,
                    usage,
                    callStopwatch.ElapsedMilliseconds,
                    attempts,
                    cancellationToken).ConfigureAwait(false);

                if (chunk.Length > 0)
                {
                    await AppendEventAsync(
                        run,
                        EventType.ModelDelta,
                        new { text = chunk.ToString() },
                        _timeProvider.GetUtcNow(),
                        cancellationToken).ConfigureAwait(false);
                }

                if (streamError is not null)
                {
                    if (text.Length > 0)
                    {
                        seq = await AppendItemAsync(
                            run,
                            seq,
                            ItemKind.AssistantMessage,
                            "assistant",
                            new { text = text.ToString(), partial = true, error = streamError.Kind.ToString() },
                            cancellationToken).ConfigureAwait(false);
                    }

                    // 致命错误必须落原因：事件载荷带 errorCode/message，日志只带结构化字段与脱敏消息。
                    var failure = DiagnosticCodes.FromModelException(streamError);
                    _logger.LogError(
                        "run.fatalError runId={RunId} provider={ProviderId} model={Model} errorCode={ErrorCode} "
                        + "exceptionType={ExceptionType} retryable={Retryable} attempts={Attempts} message={Message}",
                        run.Id,
                        request.ProviderId,
                        ResolveModelName(request.ProviderId, modelName),
                        failure.ErrorCode,
                        failure.ExceptionType,
                        streamError.Retryable,
                        attempts,
                        failure.Message);

                    return await FinishAsync(
                            run,
                            RunStatus.Failed,
                            StopReason.FatalError,
                            cancellationToken,
                            failure)
                        .ConfigureAwait(false);
                }

                var assistantPayload = new
                {
                    text = text.ToString(),
                    finishReason = finish.ToString(),
                    toolCalls = calls.Select(call => new
                    {
                        id = call.Id,
                        name = call.Name,
                        arguments = call.ArgumentsJson
                    }).ToArray()
                };

                seq = await AppendItemAsync(
                    run,
                    seq,
                    ItemKind.AssistantMessage,
                    "assistant",
                    assistantPayload,
                    cancellationToken).ConfigureAwait(false);

                await AppendEventAsync(
                    run,
                    EventType.AssistantMessage,
                    assistantPayload,
                    _timeProvider.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);

                var cost = callRecord.CostEstimatedUsd ?? 0m;
                run = run with
                {
                    Steps = run.Steps + 1,
                    TokensIn = run.TokensIn + (usage?.InputTokens ?? 0),
                    TokensOut = run.TokensOut + (usage?.OutputTokens ?? 0),
                    CostEstimate = run.CostEstimate + cost
                };
                await _store.UpdateRunAsync(run, cancellationToken).ConfigureAwait(false);

                if (run.TokensIn + run.TokensOut > _options.MaxTokens || run.CostEstimate > _options.MaxCost)
                {
                    return await FinishAsync(run, RunStatus.Failed, StopReason.BudgetExceeded, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (calls.Count == 0)
                {
                    return await FinishAsync(run, RunStatus.Completed, StopReason.Completed, cancellationToken)
                        .ConfigureAwait(false);
                }

                var denied = false;
                var writesThisTurn = 0;
                var batchTickets = await PrepareBatchApprovalsAsync(
                        context,
                        calls,
                        changeSetTotals,
                        writeThresholds,
                        cancellationToken)
                    .ConfigureAwait(false);

                foreach (var call in calls.Take(_options.MaxToolCallsPerTurn))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var tool = _tools.Find(call.Name);
                    if (tool is null)
                    {
                        var (nextSeq, final) = await RecordFailureAsync(
                            run,
                            seq,
                            $"未知工具：{call.Name}",
                            call.Name,
                            call.ArgumentsJson,
                            failures,
                            cancellationToken,
                            call.Id).ConfigureAwait(false);
                        seq = nextSeq;
                        if (final is not null)
                        {
                            return final;
                        }

                        continue;
                    }

                    JsonDocument argumentDocument;
                    try
                    {
                        argumentDocument = JsonDocument.Parse(call.ArgumentsJson);
                    }
                    catch (JsonException)
                    {
                        var (nextSeq, final) = await RecordFailureAsync(
                            run,
                            seq,
                            $"工具参数不是合法 JSON：{call.Name}",
                            call.Name,
                            call.ArgumentsJson,
                            failures,
                            cancellationToken,
                            call.Id).ConfigureAwait(false);
                        seq = nextSeq;
                        if (final is not null)
                        {
                            return final;
                        }

                        continue;
                    }

                    using (argumentDocument)
                    {
                        var arguments = argumentDocument.RootElement;

                        if (!ToolSchemaValidator.TryValidate(tool.ParametersSchema, arguments, out var errors))
                        {
                            var (nextSeq, final) = await RecordFailureAsync(
                                run,
                                seq,
                                $"{call.Name} 参数不合法：{string.Join("；", errors)}",
                                call.Name,
                                call.ArgumentsJson,
                                failures,
                                cancellationToken).ConfigureAwait(false);
                            seq = nextSeq;
                            if (final is not null)
                            {
                                return final;
                            }

                            continue;
                        }

                        var intent = tool.DescribeIntent(context, arguments);
                        var decision = ApprovalDecision.AutoApproved;
                        string? approvalId = null;
                        WriteEstimate? estimate = null;
                        WriteSnapshot? snapshot = null;
                        var writesFile = tool.Risk == ToolRisk.Write && intent is not null;
                        var requiresApproval = false;
                        batchTickets.TryGetValue(call.Id, out var batchTicket);

                        if (writesFile)
                        {
                            estimate = ChangeSetService.Estimate(tool.Name, arguments, intent!.PathScope);
                            requiresApproval = tool.RequiresApproval
                                && (batchTicket is not null
                                    || ExceedsAutoWriteThreshold(writeThresholds, changeSetTotals, estimate));
                        }

                        if (tool.Risk == ToolRisk.Write && writesThisTurn >= _options.MaxWritesPerTurn)
                        {
                            var (limitSeq, limitFinal) = await RecordFailureAsync(
                                run,
                                seq,
                                $"本轮写入次数已达上限 {_options.MaxWritesPerTurn}，本次写入未执行",
                                call.Name,
                                call.ArgumentsJson,
                                failures,
                                cancellationToken,
                                call.Id,
                                ToolErrorCode.LimitExceeded.ToString()).ConfigureAwait(false);
                            seq = limitSeq;
                            if (limitFinal is not null)
                            {
                                return limitFinal;
                            }

                            continue;
                        }

                        if (requiresApproval)
                        {
                            var ticket = batchTicket ?? await _approvals
                                .RequestAsync(
                                    context,
                                    tool,
                                    arguments,
                                    call.ArgumentsJson,
                                    cancellationToken,
                                    allowSessionExemption)
                                .ConfigureAwait(false);
                            approvalId = ticket.Request?.ApprovalId;

                            if (ticket.Request is not null)
                            {
                                ApprovalOutcome outcome;
                                try
                                {
                                    outcome = await ticket.Decision.WaitAsync(cancellationToken).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    await _approvals
                                        .CancelPendingAsync(run.Id, CancellationToken.None)
                                        .ConfigureAwait(false);
                                    throw;
                                }

                                run = await _store.GetRunAsync(run.Id, cancellationToken).ConfigureAwait(false) ?? run;

                                if (outcome is ApprovalOutcome.Denied or ApprovalOutcome.TimedOut)
                                {
                                    var reason = outcome == ApprovalOutcome.TimedOut ? "超时（按拒绝处理）" : "拒绝";
                                    seq = await AppendItemAsync(
                                        run,
                                        seq,
                                        ItemKind.Approval,
                                        "system",
                                        new
                                        {
                                            text = $"用户{reason}了对 {call.Name} 的 {intent?.Operation} 操作（{intent?.PathScope}）。这是审批未通过，不是工具失败。",
                                            toolCallId = call.Id,
                                            approvalId,
                                            decision = outcome.ToString()
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    if (batchTicket is not null)
                                    {
                                        // 批量确认：逐项取消，其余项继续执行。
                                        continue;
                                    }

                                    denied = true;
                                    break;
                                }

                                if (outcome == ApprovalOutcome.Breaker)
                                {
                                    await AppendEventAsync(
                                        run,
                                        EventType.RunFinished,
                                        new
                                        {
                                            status = run.Status.ToString(),
                                            stopReason = run.StopReason.ToString(),
                                            steps = run.Steps,
                                            tokensIn = run.TokensIn,
                                            tokensOut = run.TokensOut,
                                            errorCode = (string?)null,
                                            message = (string?)null
                                        },
                                        _timeProvider.GetUtcNow(),
                                        cancellationToken).ConfigureAwait(false);
                                    return run;
                                }

                                decision = outcome == ApprovalOutcome.Exempted
                                    ? ApprovalDecision.Exempted
                                    : ApprovalDecision.Approved;
                            }
                        }
                        else if (run.Status == RunStatus.Planning)
                        {
                            run = await ApplyAsync(run, RunStatus.Acting, StopReason.None, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (tool.Risk == ToolRisk.Write)
                        {
                            writesThisTurn++;
                        }

                        if (run.Status is RunStatus.Planning or RunStatus.Approving)
                        {
                            run = await ApplyAsync(run, RunStatus.Acting, StopReason.None, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (writesFile && estimate is not null)
                        {
                            snapshot = await _changeSets
                                .CaptureAsync(run, intent!.PathScope, estimate.Operation, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        await AppendEventAsync(
                            run,
                            EventType.ToolStarted,
                            new { tool = call.Name, callId = call.Id, approvalId },
                            _timeProvider.GetUtcNow(),
                            cancellationToken).ConfigureAwait(false);

                        var invocationId = Guid.NewGuid().ToString("N");
                        var itemId = Guid.NewGuid().ToString("N");
                        var stopwatch = Stopwatch.StartNew();
                        var result = await tool.ExecuteAsync(context, arguments, cancellationToken).ConfigureAwait(false);
                        stopwatch.Stop();

                        foreach (var outside in outsideReads.Drain())
                        {
                            await AppendEventAsync(
                                run,
                                EventType.OutsideRead,
                                new
                                {
                                    targetPath = outside.TargetPath,
                                    mode = outside.Mode,
                                    matchedDirectory = outside.MatchedDirectory,
                                    tool = call.Name
                                },
                                _timeProvider.GetUtcNow(),
                                cancellationToken).ConfigureAwait(false);
                        }

                        if (writesFile && result.Ok && estimate is not null && snapshot is not null)
                        {
                            await _changeSets
                                .RecordAppliedAsync(
                                    run,
                                    snapshot,
                                    intent!.PathScope,
                                    estimate,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            changeSetTotals = changeSetTotals.Add(estimate);
                        }

                        var modelText = result.Ok
                            ? result.Content ?? "(无输出)"
                            : $"工具失败[{result.ErrorCode}]: {result.ErrorMessage}";

                        seq = await AppendItemAsync(
                            run,
                            seq,
                            ItemKind.ToolResult,
                            "tool",
                            new
                            {
                                text = modelText,
                                ok = result.Ok,
                                toolCallId = call.Id,
                                errorCode = result.ErrorCode?.ToString(),
                                artifactRef = result.ArtifactRef
                            },
                            cancellationToken,
                            itemId).ConfigureAwait(false);

                        await _store.AppendToolInvocationAsync(
                            new ToolInvocation(
                                invocationId,
                                run.Id,
                                itemId,
                                approvalId,
                                call.Name,
                                call.ArgumentsJson,
                                tool.Risk,
                                decision,
                                result.Ok ? ToolOutcome.Succeeded : ToolOutcome.Failed,
                                result.ErrorCode?.ToString(),
                                stopwatch.ElapsedMilliseconds,
                                null,
                                result.ArtifactRef,
                                Step: run.Steps),
                            cancellationToken).ConfigureAwait(false);

                        await AppendEventAsync(
                            run,
                            EventType.ToolFinished,
                            new
                            {
                                tool = call.Name,
                                callId = call.Id,
                                ok = result.Ok,
                                errorCode = result.ErrorCode?.ToString(),
                                durationMs = stopwatch.ElapsedMilliseconds,
                                artifactRef = result.ArtifactRef
                            },
                            _timeProvider.GetUtcNow(),
                            cancellationToken).ConfigureAwait(false);

                        if (result.Ok)
                        {
                            failures.Remove(call.Name + "\u0000" + call.ArgumentsJson);
                            continue;
                        }

                        var (failureSeq, failureFinal) = await RecordFailureAsync(
                            run,
                            seq,
                            $"工具失败[{result.ErrorCode}]: {result.ErrorMessage}",
                            call.Name,
                            call.ArgumentsJson,
                            failures,
                            cancellationToken,
                            call.Id,
                            alreadyAppended: true).ConfigureAwait(false);
                        seq = failureSeq;
                        if (failureFinal is not null)
                        {
                            return failureFinal;
                        }
                    }
                }

                if (run.Status == RunStatus.Approving)
                {
                    run = await ApplyAsync(run, RunStatus.Planning, StopReason.None, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!denied && run.Status == RunStatus.Acting)
                {
                    run = await ApplyAsync(run, RunStatus.Planning, StopReason.None, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (calls.Count > _options.MaxToolCallsPerTurn)
                {
                    seq = await AppendItemAsync(
                        run,
                        seq,
                        ItemKind.SystemNote,
                        "system",
                        new { text = $"本轮工具调用超过上限 {_options.MaxToolCallsPerTurn}，其余 {calls.Count - _options.MaxToolCallsPerTurn} 个未执行。" },
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _approvals.CancelPendingAsync(run.Id, CancellationToken.None).ConfigureAwait(false);

            if (RunStateMachine.IsTerminal(run.Status))
            {
                return run;
            }

            return await FinishAsync(run, RunStatus.Aborted, StopReason.Aborted, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 不在循环内吞异常：只记结构化诊断后再抛，由组合根决定如何终止进程。
            _logger.LogError(
                "run.unhandledException runId={RunId} provider={ProviderId} model={Model} errorCode={ErrorCode} "
                + "exceptionType={ExceptionType} message={Message}",
                run.Id,
                request.ProviderId,
                ResolveModelName(request.ProviderId, null),
                DiagnosticCodes.UnhandledException,
                exception.GetType().Name,
                DiagnosticSanitizer.Sanitize(exception.Message));
            throw;
        }
    }

    /// <summary>
    /// 日志里的模型名：优先用流开始后观测到的实际模型，其次用 provider 档案里配置的模型；
    /// 两者都没有才记 <c>-</c>，不猜也不留空字段。
    /// </summary>
    private string ResolveModelName(string providerId, string? observed)
    {
        if (!string.IsNullOrEmpty(observed))
        {
            return observed;
        }

        var configured = _providers?.Get(providerId)?.Model;
        return string.IsNullOrEmpty(configured) ? "-" : configured;
    }

    /// <summary>
    /// 阈值判定：把本次写入叠加到当前运行累计上，任一维超过即退回事前审批。
    /// 任一维为 0 时显式短路，本次 Run 内所有写入都要确认（含 0 行 / 0 字节的空内容写入）。
    /// </summary>
    private static bool ExceedsAutoWriteThreshold(
        WriteApprovalThresholds thresholds,
        ChangeSetTotals totals,
        WriteEstimate estimate)
    {
        if (thresholds.RequiresApprovalForEveryWrite)
        {
            return true;
        }

        return totals.Files + 1 > thresholds.MaxAutoWriteFiles
            || totals.Lines + estimate.AddedLines + estimate.DeletedLines > thresholds.MaxAutoWriteLines
            || totals.Bytes + estimate.AfterBytes > thresholds.MaxAutoWriteBytes;
    }

    /// <summary>
    /// 先写后审：本轮预计超过阈值的写入合并为一次批量确认（≥2 项时），其余小批量写入直接执行。
    /// 返回按 callId 索引的票据；未进入批量的写入由主循环按实际累计再判断一次。
    /// </summary>
    private async Task<Dictionary<string, ApprovalTicket>> PrepareBatchApprovalsAsync(
        ToolContext context,
        IReadOnlyList<ModelToolCall> calls,
        ChangeSetTotals totals,
        WriteApprovalThresholds thresholds,
        CancellationToken cancellationToken)
    {
        var tickets = new Dictionary<string, ApprovalTicket>(StringComparer.Ordinal);
        var candidates = new List<(ModelToolCall Call, IAgentTool Tool, JsonDocument Document)>();
        var projected = totals;

        foreach (var call in calls.Take(_options.MaxToolCallsPerTurn))
        {
            var tool = _tools.Find(call.Name);
            if (tool is not { RequiresApproval: true } || tool.Risk != ToolRisk.Write)
            {
                continue;
            }

            JsonDocument? document = null;
            try
            {
                document = JsonDocument.Parse(call.ArgumentsJson);
                if (!ToolSchemaValidator.TryValidate(tool.ParametersSchema, document.RootElement, out _))
                {
                    document.Dispose();
                    continue;
                }

                var intent = tool.DescribeIntent(context, document.RootElement);
                if (intent is null)
                {
                    document.Dispose();
                    continue;
                }

                var estimate = ChangeSetService.Estimate(tool.Name, document.RootElement, intent.PathScope);
                var exceeds = ExceedsAutoWriteThreshold(thresholds, projected, estimate);
                projected = projected.Add(estimate);

                if (exceeds)
                {
                    candidates.Add((call, tool, document));
                }
                else
                {
                    document.Dispose();
                }
            }
            catch (JsonException)
            {
                document?.Dispose();
                // 非法 JSON 交由主循环记录为失败观察。
            }
        }

        try
        {
            if (candidates.Count < 2)
            {
                return tickets;
            }

            var batch = await _approvals.RequestBatchAsync(
                context,
                candidates
                    .Select(item => new BatchApprovalInput(item.Tool, item.Document.RootElement, item.Call.ArgumentsJson))
                    .ToArray(),
                cancellationToken,
                allowSessionExemption: !thresholds.RequiresApprovalForEveryWrite).ConfigureAwait(false);

            for (var index = 0; index < candidates.Count; index++)
            {
                tickets[candidates[index].Call.Id] = batch.Items[index];
            }
        }
        finally
        {
            foreach (var candidate in candidates)
            {
                candidate.Document.Dispose();
            }
        }

        return tickets;
    }

    /// <summary>单次运行内已自动写入的累计规模。</summary>
    private readonly record struct ChangeSetTotals(int Files, int Lines, long Bytes)
    {
        public static ChangeSetTotals Empty => new(0, 0, 0);

        public ChangeSetTotals Add(WriteEstimate estimate)
            => new(Files + 1, Lines + estimate.AddedLines + estimate.DeletedLines, Bytes + estimate.AfterBytes);
    }

    private async Task<(int Seq, Run? Final)> RecordFailureAsync(
        Run run,
        int seq,
        string message,
        string toolName,
        string argumentsJson,
        IDictionary<string, int> failures,
        CancellationToken cancellationToken,
        string? callId = null,
        string? errorCode = null,
        bool alreadyAppended = false)
    {
        if (!alreadyAppended)
        {
            seq = await AppendItemAsync(
                run,
                seq,
                ItemKind.ToolResult,
                "tool",
                new
                {
                    text = message,
                    ok = false,
                    toolCallId = callId,
                    errorCode = errorCode ?? ToolErrorCode.InvalidArguments.ToString()
                },
                cancellationToken).ConfigureAwait(false);
        }

        var key = toolName + "\u0000" + argumentsJson;
        var count = failures.TryGetValue(key, out var current) ? current + 1 : 1;
        failures[key] = count;

        if (count < _options.MaxConsecutiveFailures)
        {
            return (seq, null);
        }

        var failed = await FinishAsync(run, RunStatus.Failed, StopReason.Breaker, cancellationToken)
            .ConfigureAwait(false);
        return (seq, failed);
    }

    private async Task<List<ModelMessage>> BuildMessagesAsync(Session session, CancellationToken cancellationToken)
    {
        var messages = new List<ModelMessage>();

        foreach (var run in await _store.ListRunsAsync(session.Id, cancellationToken).ConfigureAwait(false))
        {
            foreach (var item in await _store.ListActiveItemsAsync(run.Id, cancellationToken).ConfigureAwait(false))
            {
                var message = MapItem(item);
                if (message is not null)
                {
                    messages.Add(message);
                }
            }
        }

        return messages;
    }

    private static ModelMessage? MapItem(Item item)
    {
        using var document = JsonDocument.Parse(item.PayloadJson);
        var root = document.RootElement;
        var text = root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString() ?? string.Empty
            : string.Empty;

        switch (item.Kind)
        {
            case ItemKind.UserMessage:
                return new ModelMessage("user", text);

            case ItemKind.AssistantMessage:
                var calls = new List<ModelToolCall>();
                if (root.TryGetProperty("toolCalls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        calls.Add(new ModelToolCall(
                            call.GetProperty("id").GetString() ?? string.Empty,
                            call.GetProperty("name").GetString() ?? string.Empty,
                            call.GetProperty("arguments").GetString() ?? "{}"));
                    }
                }

                if (text.Length == 0 && calls.Count == 0)
                {
                    return null;
                }

                return new ModelMessage("assistant", text, calls.Count > 0 ? calls : null);

            case ItemKind.ToolResult:
                var toolCallId = root.TryGetProperty("toolCallId", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()
                        : null;
                return new ModelMessage("tool", text, null, toolCallId);

            case ItemKind.Approval:
                var approvalCallId = root.TryGetProperty("toolCallId", out var approvalIdElement)
                    && approvalIdElement.ValueKind == JsonValueKind.String
                        ? approvalIdElement.GetString()
                        : null;

                if (approvalCallId is not null)
                {
                    return new ModelMessage("tool", text, null, approvalCallId);
                }

                return text.Length == 0 ? null : new ModelMessage("system", text);

            case ItemKind.Summary:
            case ItemKind.SystemNote:
                return text.Length == 0 ? null : new ModelMessage("system", text);

            default:
                return null;
        }
    }

    private async Task<Run> ApplyAsync(
        Run run,
        RunStatus target,
        StopReason stopReason,
        CancellationToken cancellationToken)
    {
        if (run.Status == target)
        {
            return run;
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
        return updated;
    }

    private async Task<Run> FinishAsync(
        Run run,
        RunStatus target,
        StopReason stopReason,
        CancellationToken cancellationToken,
        RunFailure? failure = null)
    {
        if (RunStateMachine.IsTerminal(run.Status))
        {
            return run;
        }

        var terminal = await ApplyAsync(run, target, stopReason, cancellationToken).ConfigureAwait(false);
        var costSummary = await _costs.SettleAsync(terminal, terminal.Status.ToString(), cancellationToken)
            .ConfigureAwait(false);

        await AppendEventAsync(
            terminal,
            EventType.RunFinished,
            new
            {
                status = terminal.Status.ToString(),
                stopReason = terminal.StopReason.ToString(),
                steps = terminal.Steps,
                tokensIn = terminal.TokensIn,
                tokensOut = terminal.TokensOut,
                costEstimatedUsd = costSummary.CostEstimatedUsd,
                costSettledUsd = costSummary.CostSettledUsd,
                costCompactionUsd = costSummary.CostCompactionUsd,
                unpricedCalls = costSummary.UnpricedCalls,
                priceStatus = costSummary.PriceStatus,
                errorCode = failure?.ErrorCode,
                message = failure?.Message
            },
            _timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);

        return terminal;
    }

    /// <summary>记录一次主循环模型调用的账目；请求摘要用于复现与缓存分析。</summary>
    private async Task<ModelCallRecord> RecordModelCallAsync(
        Run run,
        string providerId,
        string model,
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        string systemPrompt,
        ModelUsage? usage,
        long latencyMs,
        int attempts,
        CancellationToken cancellationToken)
    {
        var digestSource = JsonSerializer.Serialize(new { providerId, model, systemPrompt, messages, tools });
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestSource))).ToLowerInvariant();

        return await _costs.RecordAsync(
            run,
            Math.Max(1, run.Steps + 1),
            ModelCallPurpose.Main,
            providerId,
            model,
            digest,
            usage,
            latencyMs,
            attempts,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> AppendItemAsync(
        Run run,
        int seq,
        ItemKind kind,
        string role,
        object payload,
        CancellationToken cancellationToken,
        string? id = null)
    {
        var json = JsonSerializer.Serialize(payload);
        await _store.AppendItemAsync(
            new Item(
                id ?? Guid.NewGuid().ToString("N"),
                run.Id,
                seq + 1,
                kind,
                role,
                json,
                Math.Max(1, json.Length / 4),
                run.AgentId,
                _timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);

        return seq + 1;
    }

    private async Task AppendEventAsync(
        Run run,
        EventType type,
        object payload,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        await _store.AppendEventAsync(
            new AgentEvent(
                run.SessionId,
                0,
                run.Id,
                run.AgentId,
                type,
                JsonSerializer.Serialize(payload),
                timestamp),
            cancellationToken).ConfigureAwait(false);
    }

    private static string DefaultSystemPrompt(string workspaceRoot)
    {
        return $"你是运行在 Windows 上的编码代理。工作区：{workspaceRoot}。"
            + "只使用提供的工具；写操作会请求用户确认；遇到失败先读结果再调整；完成后直接给出结论。";
    }
}
