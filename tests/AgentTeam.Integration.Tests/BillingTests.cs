using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;

namespace AgentTeam.Integration.Tests;

/// <summary>计费与预算：四段价、估算/结算分离、缓存 token、预算触发、RunStarted 预算载荷、未定价标记与汇总复算。</summary>
public sealed class BillingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-billing-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;
    private readonly Session _session;

    public BillingTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();

        var now = DateTimeOffset.UtcNow;
        _session = new Session(Guid.NewGuid().ToString("N"), "计费", _root, now, now);
        _store.CreateSessionAsync(_session).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Pricing_FourSegments_WithCacheDiscount()
    {
        var price = new ModelPrice(
            "p1",
            "pb",
            "prov",
            "model-x",
            InputPerMTok: 5m,
            OutputPerMTok: 30m,
            CacheReadPerMTok: 0.5m,
            CacheWrite5mPerMTok: 6.25m);

        var usage = new ModelUsage(
            1_000_000,
            100_000,
            CachedReadTokens: 200_000,
            CacheWriteTokens: 100_000,
            ReasoningTokens: 50_000);

        // 非缓存输入 0.8M × $5 + 缓存读 0.2M × $0.5 + 缓存写 0.1M × $6.25 + 输出 0.1M × $30。
        Assert.Equal(7.725m, PricingService.Calculate(price, usage));
    }

    [Fact]
    public void Pricing_LongContextMultiplier_AppliesWhenInputExceedsThreshold()
    {
        var price = new ModelPrice(
            "p1",
            "pb",
            "prov",
            "model-x",
            InputPerMTok: 1m,
            OutputPerMTok: 1m,
            LongContextThreshold: 500_000,
            LongContextMultiplier: 2m);

        var usage = new ModelUsage(600_000, 0);

        Assert.Equal(1.2m, PricingService.Calculate(price, usage));
    }

    [Fact]
    public void Pricing_Match_PrefersLongestPatternAndWildcard()
    {
        var prices = new[]
        {
            new ModelPrice("any", "pb", "prov", "*", 1m, 1m),
            new ModelPrice("family", "pb", "prov", "gpt-4*", 2m, 2m),
            new ModelPrice("exact", "pb", "prov", "gpt-4o", 3m, 3m)
        };

        Assert.Equal("exact", PricingService.Match(prices, "prov", "gpt-4o")?.Id);
        Assert.Equal("family", PricingService.Match(prices, "prov", "gpt-4o-mini")?.Id);
        Assert.Equal("any", PricingService.Match(prices, "prov", "other")?.Id);
        Assert.Null(PricingService.Match(prices, "other-provider", "gpt-4o"));
    }

    [Fact]
    public async Task Recording_PersistsCacheTokens_EstimatesThenSettles()
    {
        await SeedPriceAsync(input: 5m, output: 30m, cacheRead: 0.5m, cacheWrite: 6.25m);
        var run = await CreateRunAsync();
        var costs = new CostService(_store);

        var usage = new ModelUsage(1_000_000, 100_000, CachedReadTokens: 200_000, CacheWriteTokens: 100_000);
        var record = await costs.RecordAsync(
            run,
            1,
            ModelCallPurpose.Main,
            "prov",
            "model-x",
            "digest-1",
            usage,
            latencyMs: 120,
            attempts: 2);

        Assert.True(record.Priced);
        Assert.Equal(7.725m, record.CostEstimatedUsd);
        Assert.Null(record.CostSettledUsd);
        Assert.False(record.UsageIncomplete);
        Assert.Equal(2, record.Attempts);

        var persisted = Assert.Single(await _store.ListModelCallsAsync(run.Id));
        Assert.Equal(200_000, persisted.CachedReadTokens);
        Assert.Equal(100_000, persisted.CacheWriteTokens);
        Assert.Equal(0, persisted.ReasoningTokens);
        Assert.Null(await _store.GetRunCostSummaryAsync(run.Id));

        var summary = await costs.SettleAsync(run, "Completed");

        Assert.Equal(1, summary.Calls);
        Assert.Equal(1, summary.PricedCalls);
        Assert.Equal(0, summary.UnpricedCalls);
        Assert.Equal("priced", summary.PriceStatus);
        Assert.Equal(7.725m, summary.CostEstimatedUsd);
        Assert.Equal(7.725m, summary.CostSettledUsd);

        var settled = Assert.Single(await _store.ListModelCallsAsync(run.Id));
        Assert.Equal(7.725m, settled.CostSettledUsd);
        Assert.Equal(summary.CostSettledUsd, (await _store.GetRunCostSummaryAsync(run.Id))!.CostSettledUsd);
    }

    [Fact]
    public async Task Unpriced_Model_IsFlagged_NotZero()
    {
        var run = await CreateRunAsync();
        var costs = new CostService(_store);

        var record = await costs.RecordAsync(
            run,
            1,
            ModelCallPurpose.Main,
            "prov",
            "unknown-model",
            "digest",
            new ModelUsage(1000, 100),
            latencyMs: 10,
            attempts: 1);

        Assert.False(record.Priced);
        Assert.Null(record.CostEstimatedUsd);
        Assert.Null(record.PriceRowId);

        var summary = await costs.SettleAsync(run, "Completed");

        Assert.Equal("unpriced", summary.PriceStatus);
        Assert.Equal(1, summary.UnpricedCalls);
        Assert.Null(summary.CostEstimatedUsd);
        Assert.Null(summary.CostSettledUsd);
    }

    [Fact]
    public async Task RunStarted_ContainsBudgetAndPriceBook()
    {
        await SeedPriceAsync(input: 1m, output: 1m);
        var model = new ScriptedModelClient().Then(
            new ModelAttempt(1, "model-x"),
            new ModelUsage(10, 5),
            new ModelCompleted(ModelFinishReason.Stop));
        var loop = CreateLoop(model, new LoopOptions(MaxSteps: 7, MaxCost: 1.5m));

        var run = await loop.RunAsync(new LoopRequest(_session.Id, "prov", "只回复", SystemPrompt: "sys"));

        var events = await _store.ListEventsAsync(_session.Id);
        var started = events.Single(item => item.Type == EventType.RunStarted);
        using var payload = JsonDocument.Parse(started.PayloadJson);
        var budget = payload.RootElement.GetProperty("budget");

        Assert.Equal(7, budget.GetProperty("maxSteps").GetInt32());
        Assert.Equal(1.5m, budget.GetProperty("maxCostUsd").GetDecimal());
        Assert.Equal(30d, budget.GetProperty("maxDurationMinutes").GetDouble());
        Assert.Equal("pb-test", payload.RootElement.GetProperty("priceBookId").GetString());
        Assert.Equal(RunStatus.Completed, run.Status);
    }

    [Fact]
    public async Task Budget_UsesEstimatedCost_StopsRun()
    {
        // 输入价设为 $1,000,000/MTok：1000 输入 token 即 $1000，远超 MaxCost=1。
        await SeedPriceAsync(input: 1_000_000m, output: 1m);
        var model = new ScriptedModelClient().Then(
            new ModelAttempt(1, "model-x"),
            new ModelUsage(1000, 10),
            new ModelTextDelta("hi"),
            new ModelCompleted(ModelFinishReason.Stop));
        var loop = CreateLoop(model, new LoopOptions(MaxCost: 1m));

        var run = await loop.RunAsync(new LoopRequest(_session.Id, "prov", "只回复", SystemPrompt: "sys"));

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.BudgetExceeded, run.StopReason);

        var summary = await _store.GetRunCostSummaryAsync(run.Id);
        Assert.NotNull(summary);
        Assert.Equal("priced", summary!.PriceStatus);
        Assert.True(summary.CostSettledUsd > 1m);
    }

    [Fact]
    public async Task RunCostSummary_IsRecomputable_WithStepAndToolAllocation()
    {
        await SeedPriceAsync(input: 1m, output: 1m);
        var run = await CreateRunAsync();
        var costs = new CostService(_store);

        await costs.RecordAsync(run, 1, ModelCallPurpose.Main, "prov", "model-x", "d1",
            new ModelUsage(1_000_000, 0), 10, 1);
        await costs.RecordAsync(run, 2, ModelCallPurpose.Main, "prov", "model-x", "d2",
            new ModelUsage(500_000, 0), 10, 1);
        await costs.RecordAsync(run, 1, ModelCallPurpose.Compaction, "prov", "model-x", "d3",
            new ModelUsage(100_000, 0), 10, 1);

        await _store.AppendToolInvocationAsync(Invocation(run.Id, "read_file", step: 1));
        await _store.AppendToolInvocationAsync(Invocation(run.Id, "write_file", step: 1));
        await _store.AppendToolInvocationAsync(Invocation(run.Id, "read_file", step: 2));

        var settled = await costs.SettleAsync(run, "Completed");
        Assert.Equal(1.6m, settled.CostSettledUsd);
        Assert.Equal(0.1m, settled.CostCompactionUsd);
        Assert.Equal(2, settled.Steps.Count);
        Assert.Equal(1.1m, settled.Steps.Single(step => step.Step == 1).CostUsd);
        Assert.Equal(0.5m, settled.Steps.Single(step => step.Step == 2).CostUsd);
        Assert.Equal(3, settled.Tools.Sum(tool => tool.Calls));
        Assert.Equal(1.5m, settled.Tools.Sum(tool => tool.CostUsd));

        var calls = await _store.ListModelCallsAsync(run.Id);
        var invocations = await _store.ListInvocationsAsync(run.Id);
        var recomputed = CostService.Build(run.Id, calls, invocations, "Completed", settled.CreatedAt);

        Assert.Equal(settled.Calls, recomputed.Calls);
        Assert.Equal(settled.CostSettledUsd, recomputed.CostSettledUsd);
        Assert.Equal(settled.CostCompactionUsd, recomputed.CostCompactionUsd);
        Assert.Equal(settled.PriceStatus, recomputed.PriceStatus);
        Assert.Equal(
            AgentTeamJson.Serialize(settled.Steps),
            AgentTeamJson.Serialize(recomputed.Steps));
        Assert.Equal(
            AgentTeamJson.Serialize(settled.Tools),
            AgentTeamJson.Serialize(recomputed.Tools));
    }

    private async Task SeedPriceAsync(decimal input, decimal output, decimal? cacheRead = null, decimal? cacheWrite = null)
    {
        var now = DateTimeOffset.UtcNow;
        await _store.CreatePriceBookAsync(new PriceBook(
            "pb-test",
            now.AddHours(-1),
            "USD",
            "https://example.invalid/pricing",
            now,
            "测试价格"));

        await _store.AppendModelPriceAsync(new ModelPrice(
            "mp-test",
            "pb-test",
            "prov",
            "model-x",
            input,
            output,
            cacheRead,
            cacheWrite));
    }

    private async Task<Run> CreateRunAsync()
    {
        var run = new Run(
            Guid.NewGuid().ToString("N"),
            _session.Id,
            RunStatus.Failed,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            StopReason.FatalError,
            0,
            0,
            0,
            0m);

        await _store.CreateRunAsync(run);
        return run;
    }

    private static ToolInvocation Invocation(string runId, string tool, int step)
        => new(
            Guid.NewGuid().ToString("N"),
            runId,
            Guid.NewGuid().ToString("N"),
            null,
            tool,
            "{}",
            ToolRisk.ReadOnly,
            ApprovalDecision.AutoApproved,
            ToolOutcome.Succeeded,
            null,
            5,
            null,
            null,
            Step: step);

    private AgentLoop CreateLoop(IModelClient model, LoopOptions options)
        => new(
            model,
            new ToolRegistry([]),
            _store,
            new ApprovalService(_store, new ApprovalOptions(TimeSpan.FromSeconds(5))),
            options: options);

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<ModelEvent[]> _scripts = new();

        public ScriptedModelClient Then(params ModelEvent[] events)
        {
            _scripts.Enqueue(events);
            return this;
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var events = _scripts.Count > 0 ? _scripts.Dequeue() : [];
            foreach (var modelEvent in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return modelEvent;
            }

            await Task.CompletedTask;
        }
    }
}
