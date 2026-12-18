using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;

namespace AgentTeam.Runtime;

public sealed record CompactionOutcome(
    Run Run,
    int Seq,
    long ContextTokens,
    bool Compacted);

/// <summary>
/// 上下文压缩（L2 历史摘要 / L3 状态卡）：
/// 只在两次模型调用之间触发；较早条目折叠为一条 Summary 条目并标记 Compacted，原文保留。
/// 摘要失败时保留原文、记 CompactionFailed 事件，并在本次运行内不再重试，避免反复计费。
/// </summary>
public sealed class ContextCompactor
{
    private const int PerItemCharLimit = 2000;
    private const int TranscriptCharLimit = 24_000;

    private const string HistorySummaryPrompt =
        """
        你是上下文压缩器。请把下面“较早的对话记录”压缩成中文事实摘要，供后续继续执行任务。
        必须保留：
        1. 用户的原始目标与明确约束；
        2. 已经做出的关键决策及其原因；
        3. 涉及的文件路径（逐字保留）与已完成的修改；
        4. 工具失败、审批拒绝、超时等关键结论与教训；
        5. 仍未完成的事项。
        禁止：编造事实、使用“读取了一些文件”“做了一些修改”这类空话、省略文件路径、输出与摘要无关的说明。
        输出格式固定为：
        【目标】
        【关键决策】
        【涉及文件】
        【失败与教训】
        【待办】
        只输出摘要正文，不要解释你在做什么。
        """;

    private const string StateCardPrompt =
        """
        你是上下文压缩器。请把下面“较早的对话记录”重写成一张紧凑的任务状态卡，供后续继续执行任务。
        必须保留：
        1. 目标与验收标准；
        2. 当前进度（已完成/进行中/未开始）；
        3. 涉及的文件路径（逐字保留）与已完成的修改；
        4. 关键失败、审批拒绝与对应教训；
        5. 下一步计划。
        禁止：编造事实、空泛概括、省略文件路径。
        输出格式固定为：
        【目标】
        【当前进度】
        【涉及文件】
        【失败与教训】
        【下一步】
        只输出状态卡正文，不要解释你在做什么。
        """;

    private readonly IModelClient _model;
    private readonly IAgentStore _store;
    private readonly LoopOptions _options;
    private readonly CostService _costs;
    private readonly TimeProvider _timeProvider;
    private bool _failedInRun;

    public ContextCompactor(
        IModelClient model,
        IAgentStore store,
        LoopOptions options,
        CostService costs,
        TimeProvider? timeProvider = null)
    {
        _model = model;
        _store = store;
        _options = options;
        _costs = costs;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CompactionOutcome> CompactIfNeededAsync(
        Session session,
        Run run,
        string providerId,
        string systemPrompt,
        int currentSeq,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken)
    {
        var overhead = EstimateTokens(systemPrompt)
            + tools.Sum(tool => EstimateTokens(tool.Name + tool.Description + tool.ParametersJson));

        var active = await LoadActiveItemsAsync(session.Id, cancellationToken).ConfigureAwait(false);
        var beforeTokens = overhead + active.Sum(item => (long)item.TokenEstimate);
        var softThreshold = (long)(_options.ContextWindowTokens * (_options.CompactionThresholdPercent / 100.0));

        if (beforeTokens <= softThreshold)
        {
            return new CompactionOutcome(run, currentSeq, beforeTokens, Compacted: false);
        }

        if (_failedInRun)
        {
            return new CompactionOutcome(run, currentSeq, beforeTokens, Compacted: false);
        }

        var keepRounds = Math.Max(1, _options.KeepRecentRounds);
        var compacted = false;
        var afterTokens = beforeTokens;

        for (var pass = 0; pass < Math.Max(1, _options.MaxCompactionPasses); pass++)
        {
            var keepStart = FindKeepStart(active, keepRounds);
            var foldable = active.Take(keepStart).ToList();
            if (foldable.Count == 0)
            {
                break;
            }

            var prompt = pass == 0 ? HistorySummaryPrompt : StateCardPrompt;
            var promptVersion = pass == 0 ? "history-summary-v1" : "state-card-v1";
            var summary = await SummarizeAsync(
                providerId,
                prompt,
                BuildTranscript(foldable),
                run,
                run.Steps,
                cancellationToken).ConfigureAwait(false);

            if (!summary.Ok)
            {
                _failedInRun = true;
                await AppendEventAsync(
                    run,
                    EventType.CompactionFailed,
                    new
                    {
                        status = "failed",
                        reason = summary.Reason,
                        pass = pass + 1,
                        promptVersion,
                        agentId = run.AgentId,
                        candidates = foldable.Select(item => item.Id).ToArray(),
                        beforeTokens
                    },
                    cancellationToken).ConfigureAwait(false);

                return new CompactionOutcome(run, currentSeq, beforeTokens, compacted);
            }

            var summaryItemId = Guid.NewGuid().ToString("N");
            var payload = JsonSerializer.Serialize(new
            {
                text = summary.Text,
                summaryOf = foldable.Select(item => item.Id).ToArray(),
                promptVersion,
                pass = pass + 1
            });

            currentSeq++;
            await _store.AppendItemAsync(
                new Item(
                    summaryItemId,
                    run.Id,
                    currentSeq,
                    ItemKind.Summary,
                    "system",
                    payload,
                    Math.Max(1, summary.Text.Length / 4),
                    run.AgentId,
                    _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);

            await _store.MarkItemsCompactedAsync(
                foldable.Select(item => item.Id).ToArray(),
                summaryItemId,
                cancellationToken).ConfigureAwait(false);

            run = run with
            {
                TokensIn = run.TokensIn + summary.TokensIn,
                TokensOut = run.TokensOut + summary.TokensOut,
                CostEstimate = run.CostEstimate + (summary.CostEstimatedUsd ?? 0m)
            };
            await _store.UpdateRunAsync(run, cancellationToken).ConfigureAwait(false);

            active = await LoadActiveItemsAsync(session.Id, cancellationToken).ConfigureAwait(false);
            afterTokens = overhead + active.Sum(item => (long)item.TokenEstimate);

            await AppendEventAsync(
                run,
                EventType.ContextCompacted,
                new
                {
                    status = "compacted",
                    summaryItemId,
                    agentId = run.AgentId,
                    pass = pass + 1,
                    promptVersion,
                    foldedItemIds = foldable.Select(item => item.Id).ToArray(),
                    foldedCount = foldable.Count,
                    beforeTokens,
                    afterTokens,
                    summary = summary.Text,
                    summaryTokensIn = summary.TokensIn,
                    summaryTokensOut = summary.TokensOut
                },
                cancellationToken).ConfigureAwait(false);

            compacted = true;
            if (afterTokens <= softThreshold)
            {
                break;
            }

            // L3：仍超阈值时只保留最近 1 轮，并用状态卡模板再压一次。
            keepRounds = 1;
        }

        return new CompactionOutcome(run, currentSeq, afterTokens, compacted);
    }

    private async Task<IReadOnlyList<Item>> LoadActiveItemsAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var items = new List<Item>();

        foreach (var run in await _store.ListRunsAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            items.AddRange(await _store.ListActiveItemsAsync(run.Id, cancellationToken).ConfigureAwait(false));
        }

        return items;
    }

    /// <summary>保留最近 N 轮：从倒数第 N 条助手消息开始保持原文，之前的条目才可折叠。</summary>
    private static int FindKeepStart(IReadOnlyList<Item> items, int keepRounds)
    {
        var boundaries = new List<int>();
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].Kind == ItemKind.AssistantMessage)
            {
                boundaries.Add(index);
            }
        }

        if (boundaries.Count == 0)
        {
            return 0;
        }

        return boundaries[Math.Max(0, boundaries.Count - keepRounds)];
    }

    private static string BuildTranscript(IReadOnlyList<Item> items)
    {
        var builder = new StringBuilder();

        foreach (var item in items)
        {
            var entry = Describe(item);
            if (entry.Length == 0)
            {
                continue;
            }

            if (entry.Length > PerItemCharLimit)
            {
                entry = entry[..PerItemCharLimit] + "…";
            }

            if (builder.Length + entry.Length > TranscriptCharLimit)
            {
                builder.AppendLine("…（更早内容已省略）");
                break;
            }

            builder.AppendLine(entry);
        }

        return builder.ToString();
    }

    private static string Describe(Item item)
    {
        try
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            var root = document.RootElement;
            var text = root.TryGetProperty("text", out var textElement)
                && textElement.ValueKind == JsonValueKind.String
                    ? textElement.GetString() ?? string.Empty
                    : string.Empty;

            if (item.Kind == ItemKind.AssistantMessage
                && root.TryGetProperty("toolCalls", out var calls)
                && calls.ValueKind == JsonValueKind.Array)
            {
                var descriptions = new List<string>();
                foreach (var call in calls.EnumerateArray())
                {
                    var name = call.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : "?";
                    var arguments = call.TryGetProperty("arguments", out var argsElement)
                        ? argsElement.GetString() ?? string.Empty
                        : string.Empty;
                    if (arguments.Length > 300)
                    {
                        arguments = arguments[..300] + "…";
                    }

                    descriptions.Add($"{name}({arguments})");
                }

                text += " 工具调用：" + string.Join("; ", descriptions);
            }

            return $"[{item.Kind}] {text}".TrimEnd();
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private async Task<SummaryResult> SummarizeAsync(
        string providerId,
        string prompt,
        string transcript,
        Run run,
        int step,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        ModelUsage? usage = null;
        var attempts = 1;
        var modelName = string.Empty;
        var error = (string?)null;

        try
        {
            var request = new ModelRequest(
                providerId,
                [new ModelMessage("user", transcript)],
                Tools: null,
                SystemPrompt: prompt,
                Temperature: 0,
                MaxOutputTokens: 512);

            await foreach (var modelEvent in _model.StreamAsync(request, cancellationToken).ConfigureAwait(false))
            {
                switch (modelEvent)
                {
                    case ModelTextDelta delta:
                        text.Append(delta.Text);
                        break;
                    case ModelAttempt attempt:
                        attempts = Math.Max(1, attempt.Attempts);
                        modelName = attempt.Model;
                        break;
                    case ModelUsage value:
                        usage = value;
                        break;
                }
            }
        }
        catch (ModelException exception)
        {
            error = exception.Kind.ToString();
        }

        stopwatch.Stop();

        var digestSource = providerId + "\n" + modelName + "\n" + prompt + "\n" + transcript;
        var digest = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(digestSource))).ToLowerInvariant();

        var record = await _costs.RecordAsync(
            run,
            Math.Max(1, step),
            ModelCallPurpose.Compaction,
            providerId,
            modelName,
            digest,
            usage,
            stopwatch.ElapsedMilliseconds,
            attempts,
            cancellationToken).ConfigureAwait(false);

        var tokensIn = usage?.InputTokens ?? 0;
        var tokensOut = usage?.OutputTokens ?? 0;

        if (error is not null)
        {
            return SummaryResult.Failure(error, tokensIn, tokensOut, record.CostEstimatedUsd);
        }

        var summary = text.ToString().Trim();
        if (summary.Length < 10)
        {
            return SummaryResult.Failure("摘要为空或过短", tokensIn, tokensOut, record.CostEstimatedUsd);
        }

        return SummaryResult.Success(summary, tokensIn, tokensOut, record.CostEstimatedUsd);
    }

    private async Task AppendEventAsync(
        Run run,
        EventType type,
        object payload,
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
                _timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
    }

    private static long EstimateTokens(string text)
    {
        return Math.Max(1, text.Length / 4);
    }

    private sealed record SummaryResult(
        string Text,
        long TokensIn,
        long TokensOut,
        decimal? CostEstimatedUsd,
        string? Reason)
    {
        public bool Ok => Reason is null;

        public static SummaryResult Success(string text, long tokensIn, long tokensOut, decimal? cost)
        {
            return new SummaryResult(text, tokensIn, tokensOut, cost, null);
        }

        public static SummaryResult Failure(string reason, long tokensIn, long tokensOut, decimal? cost)
        {
            return new SummaryResult(string.Empty, tokensIn, tokensOut, cost, reason);
        }
    }
}
