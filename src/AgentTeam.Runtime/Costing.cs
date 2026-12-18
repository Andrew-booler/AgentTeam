using AgentTeam.Core;
using AgentTeam.Model;

namespace AgentTeam.Runtime;

/// <summary>价格解析结果：命中的价格表版本与价格行；任一为空表示不可定价。</summary>
public sealed record PriceResolution(PriceBook? Book, ModelPrice? Row);

/// <summary>
/// 价格查询与四段价计算：输入、缓存读、缓存写、输出分别计价，缓存读默认按输入价、
/// 缓存写默认按输入价；长上下文系数在输入超过阈值时整体生效。批量系数只落库，
/// 当前不发送批量请求，因此不计入。
/// </summary>
public sealed class PricingService
{
    private readonly IAgentStore _store;

    public PricingService(IAgentStore store)
    {
        _store = store;
    }

    /// <summary>取生效时间不晚于当前时刻的最新价格表。</summary>
    public async Task<PriceBook?> GetActivePriceBookAsync(
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        var books = await _store.ListPriceBooksAsync(cancellationToken).ConfigureAwait(false);
        return books
            .Where(book => book.EffectiveFrom <= at)
            .OrderByDescending(book => book.EffectiveFrom)
            .ThenByDescending(book => book.VerifiedAt)
            .FirstOrDefault();
    }

    public async Task<PriceResolution> ResolveAsync(
        string providerId,
        string model,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        var book = await GetActivePriceBookAsync(at, cancellationToken).ConfigureAwait(false);
        if (book is null)
        {
            return new PriceResolution(null, null);
        }

        var prices = await _store.ListModelPricesAsync(book.Id, cancellationToken).ConfigureAwait(false);
        return new PriceResolution(book, Match(prices, providerId, model));
    }

    /// <summary>provider 精确匹配 + 模型最长匹配（支持 `*` 结尾通配与全通配）。</summary>
    public static ModelPrice? Match(IReadOnlyList<ModelPrice> prices, string providerId, string model)
    {
        ModelPrice? best = null;

        foreach (var price in prices)
        {
            if (!string.Equals(price.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var pattern = price.ModelPattern;
            var matches = pattern switch
            {
                "*" => true,
                _ when pattern.EndsWith('*') => model.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase),
                _ => string.Equals(pattern, model, StringComparison.OrdinalIgnoreCase)
            };

            if (!matches)
            {
                continue;
            }

            if (best is null || Score(pattern) > Score(best.ModelPattern))
            {
                best = price;
            }
        }

        return best;
    }

    /// <summary>精确匹配优先，其次比通配前缀长度，最后是全通配。</summary>
    private static int Score(string pattern)
        => pattern == "*" ? 0 : pattern.EndsWith('*') ? pattern.Length : 10_000 + pattern.Length;

    /// <summary>
    /// 四段价计算。InputTokens 已含缓存读 token，因此非缓存输入 = 输入 − 缓存读；
    /// 推理 token 通常包含在 OutputTokens 中，不重复计价。
    /// </summary>
    public static decimal Calculate(ModelPrice price, ModelUsage usage)
    {
        var cachedRead = usage.CachedReadTokens ?? 0;
        var cacheWrite = usage.CacheWriteTokens ?? 0;
        var billableInput = Math.Max(0, usage.InputTokens - cachedRead);

        var cost = billableInput / 1_000_000m * price.InputPerMTok
            + cachedRead / 1_000_000m * (price.CacheReadPerMTok ?? price.InputPerMTok)
            + cacheWrite / 1_000_000m
                * (price.CacheWrite5mPerMTok ?? price.CacheWrite1hPerMTok ?? price.InputPerMTok)
            + usage.OutputTokens / 1_000_000m * price.OutputPerMTok;

        if (price.LongContextThreshold is { } threshold && usage.InputTokens > threshold)
        {
            cost *= price.LongContextMultiplier ?? 1m;
        }

        return cost;
    }
}

/// <summary>
/// 计费服务：记录每次模型调用（含估算成本），运行结束时结算并生成可复算的运行汇总。
/// 未定价调用照常落库，但成本留空并计入 UnpricedCalls，绝不按 0 元处理。
/// </summary>
public sealed class CostService
{
    private readonly IAgentStore _store;
    private readonly PricingService _pricing;
    private readonly TimeProvider _timeProvider;

    public CostService(IAgentStore store, TimeProvider? timeProvider = null)
    {
        _store = store;
        _pricing = new PricingService(store);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<PriceBook?> GetActivePriceBookAsync(
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
        => _pricing.GetActivePriceBookAsync(at, cancellationToken);

    /// <summary>记录一次模型调用；估算成本按流结束时的 usage 计算，结算成本留待运行结束。</summary>
    public async Task<ModelCallRecord> RecordAsync(
        Run run,
        int step,
        ModelCallPurpose purpose,
        string providerId,
        string model,
        string requestDigest,
        ModelUsage? usage,
        long latencyMs,
        int attempts,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var effective = usage ?? new ModelUsage(0, 0);
        var resolution = await _pricing.ResolveAsync(providerId, model, now, cancellationToken).ConfigureAwait(false);
        var estimated = resolution.Row is null ? (decimal?)null : PricingService.Calculate(resolution.Row, effective);
        var incomplete = usage is null
            || (usage.CachedReadTokens is null && usage.CacheWriteTokens is null);

        var record = new ModelCallRecord(
            Guid.NewGuid().ToString("N"),
            run.Id,
            step,
            purpose,
            providerId,
            model,
            requestDigest,
            effective.InputTokens,
            effective.CachedReadTokens ?? 0,
            effective.CacheWriteTokens ?? 0,
            effective.OutputTokens,
            effective.ReasoningTokens ?? 0,
            resolution.Book?.Id,
            resolution.Row?.Id,
            estimated,
            null,
            incomplete,
            latencyMs,
            attempts,
            now);

        await _store.AppendModelCallAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>运行结束：把估算成本结算为结算成本，生成并落库运行汇总。</summary>
    public async Task<RunCostSummary> SettleAsync(
        Run run,
        string outcome,
        CancellationToken cancellationToken = default)
    {
        await _store.SettleModelCallsAsync(run.Id, cancellationToken).ConfigureAwait(false);

        var calls = await _store.ListModelCallsAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var invocations = await _store.ListInvocationsAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var summary = Build(run.Id, calls, invocations, outcome, _timeProvider.GetUtcNow());

        await _store.UpsertRunCostSummaryAsync(summary, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    /// <summary>
    /// 纯函数汇总：同一批 model_calls 与 tool_invocations 必得同一结果，便于事后复算。
    /// 步骤与工具分摊只针对主循环调用；压缩调用单列计入总额与 CostCompactionUsd。
    /// </summary>
    public static RunCostSummary Build(
        string runId,
        IReadOnlyList<ModelCallRecord> calls,
        IReadOnlyList<ToolInvocation> invocations,
        string outcome,
        DateTimeOffset createdAt)
    {
        var priced = calls.Where(call => call.Priced).ToArray();
        var unpricedCount = calls.Count - priced.Length;

        var estimated = priced.Length == 0
            ? (decimal?)null
            : priced.Sum(call => call.CostEstimatedUsd ?? 0m);
        var settled = priced.Length == 0
            ? (decimal?)null
            : priced.Sum(call => call.CostSettledUsd ?? call.CostEstimatedUsd ?? 0m);

        var compaction = priced
            .Where(call => call.Purpose == ModelCallPurpose.Compaction)
            .Sum(call => call.CostSettledUsd ?? call.CostEstimatedUsd ?? 0m);

        var mainCosts = priced
            .Where(call => call.Purpose == ModelCallPurpose.Main)
            .GroupBy(call => call.Step)
            .ToDictionary(
                group => group.Key,
                group => (Calls: group.Count(), Cost: group.Sum(call => call.CostSettledUsd ?? call.CostEstimatedUsd ?? 0m)));

        var steps = calls
            .GroupBy(call => call.Step)
            .Where(group => group.Key > 0)
            .OrderBy(group => group.Key)
            .Select(group => new StepCost(
                group.Key,
                group.Count(),
                group.Where(call => call.Priced)
                    .Sum(call => call.CostSettledUsd ?? call.CostEstimatedUsd ?? 0m)))
            .ToArray();

        // 工具分摊：该步骤主调用的成本按本步骤实际执行的工具调用数均摊。
        var invocationsByStep = invocations
            .Where(invocation => invocation.Step > 0)
            .GroupBy(invocation => invocation.Step)
            .ToDictionary(group => group.Key, group => group.ToArray());

        var toolCosts = new Dictionary<string, (int Calls, decimal Cost)>(StringComparer.Ordinal);

        foreach (var (step, stepCalls) in mainCosts)
        {
            if (!invocationsByStep.TryGetValue(step, out var stepInvocations) || stepInvocations.Length == 0)
            {
                continue;
            }

            var share = stepCalls.Cost / stepInvocations.Length;
            foreach (var invocation in stepInvocations)
            {
                var current = toolCosts.GetValueOrDefault(invocation.Tool);
                toolCosts[invocation.Tool] = (current.Calls + 1, current.Cost + share);
            }
        }

        var tools = toolCosts
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ToolCost(pair.Key, pair.Value.Calls, pair.Value.Cost))
            .ToArray();

        var status = calls.Count == 0
            ? "none"
            : unpricedCount == 0
                ? "priced"
                : priced.Length == 0
                    ? "unpriced"
                    : "partial";

        return new RunCostSummary(
            runId,
            calls.Count,
            priced.Length,
            unpricedCount,
            calls.Sum(call => call.InputTokens),
            calls.Sum(call => call.CachedReadTokens),
            calls.Sum(call => call.CacheWriteTokens),
            calls.Sum(call => call.OutputTokens),
            calls.Sum(call => call.ReasoningTokens),
            estimated,
            settled,
            compaction,
            status,
            outcome,
            steps,
            tools,
            createdAt);
    }
}
