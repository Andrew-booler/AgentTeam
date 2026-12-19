using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>一次运行的回放视图：运行元数据来自 runs 行，时间线内容只来自条目（items）。</summary>
public sealed record RunReplay(Run Run, IReadOnlyList<Item> Items)
{
    public string RunId => Run.Id;

    /// <summary>续跑链接：新运行的 ParentRunId 指向被中断的旧运行。</summary>
    public string? ParentRunId => Run.ParentRunId;

    public bool IsContinuation => Run.ParentRunId is not null;
}

/// <summary>
/// 回放入口：CLI 与桌面都从这里取“会话内运行 + 条目”，不再一边读事件、一边读条目。
/// 运行按 StartedAt（同刻按 Id）排序，条目按 Seq 排序；事件只用于诊断，不参与时间线重建。
/// </summary>
public sealed class RunReplayService
{
    private readonly IAgentStore _store;

    public RunReplayService(IAgentStore store)
    {
        _store = store;
    }

    /// <summary>会话级回放：跨运行连续（续跑运行排在父运行之后）。</summary>
    public async Task<IReadOnlyList<RunReplay>> LoadSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var runs = OrderRuns(await _store.ListRunsAsync(sessionId, cancellationToken).ConfigureAwait(false));

        var replays = new List<RunReplay>();
        foreach (var run in runs)
        {
            replays.Add(new RunReplay(run, await LoadItemsAsync(run.Id, cancellationToken).ConfigureAwait(false)));
        }

        return replays;
    }

    /// <summary>会话内最近一次运行；与 <see cref="LoadSessionAsync"/> 同一排序，供界面兜底定位当前运行。</summary>
    public async Task<Run?> FindLatestRunAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var runs = OrderRuns(await _store.ListRunsAsync(sessionId, cancellationToken).ConfigureAwait(false));
        return runs.LastOrDefault();
    }

    /// <summary>单运行回放：CLI 摘要与测试按运行取同一条目序列。</summary>
    public async Task<RunReplay?> LoadRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        var run = await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        return new RunReplay(run, await LoadItemsAsync(run.Id, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<Item>> LoadItemsAsync(string runId, CancellationToken cancellationToken)
    {
        var items = await _store.ListItemsAsync(runId, cancellationToken).ConfigureAwait(false);
        return items
            .OrderBy(item => item.Seq)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>运行顺序的唯一来源：先开始时间，同刻按 Id 稳定排序。</summary>
    private static IEnumerable<Run> OrderRuns(IEnumerable<Run> runs)
        => runs
            .OrderBy(run => run.StartedAt)
            .ThenBy(run => run.Id, StringComparer.Ordinal);
}
