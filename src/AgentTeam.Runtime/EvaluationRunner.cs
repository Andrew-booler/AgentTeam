using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;

namespace AgentTeam.Runtime;

/// <summary>
/// 评测运行器：同一任务集版本下按 provider 档位重复执行任务，判定、落库并生成对比报告。
/// 每次尝试使用独立临时工作区与独立会话，Run/成本/步数/时长全部关联到评测记录。
/// </summary>
public sealed class EvalRunner
{
    private const string AgentSystemPrompt =
        "你是被评测的执行代理。严格按用户指令在工作区内操作；不要编造未读取到的内容；任务完成后直接给出结论。";

    private readonly IAgentStore _store;
    private readonly IEvalModelSource _models;
    private readonly IArtifactStore? _artifacts;
    private readonly CostService _costs;
    private readonly EvalJudge _judge;
    private readonly TimeProvider _timeProvider;

    public EvalRunner(
        IAgentStore store,
        IEvalModelSource models,
        IArtifactStore? artifacts = null,
        TimeProvider? timeProvider = null,
        Func<string, string, CancellationToken, Task<(int ExitCode, string Output)>>? scriptRunner = null)
    {
        _store = store;
        _models = models;
        _artifacts = artifacts;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _costs = new CostService(store, _timeProvider);
        _judge = new EvalJudge(_costs, artifacts, scriptRunner);
    }

    public async Task<EvalRun> RunAsync(
        EvalSuite suite,
        IReadOnlyList<EvalTask> tasks,
        string providerId,
        EvalRunOptions options,
        CancellationToken cancellationToken = default)
    {
        var startedAt = _timeProvider.GetUtcNow();
        var priceBook = await _costs.GetActivePriceBookAsync(startedAt, cancellationToken).ConfigureAwait(false);
        var model = _models.Model(providerId);
        var toolsetHash = ComputeToolsetHash();
        var repeats = Math.Max(1, options.Repeats ?? tasks.Max(task => task.Repeats));
        var digest = Sha256(JsonSerializer.Serialize(new
        {
            suite = suite.Id,
            providerId,
            model,
            toolsetHash,
            priceBookId = priceBook?.Id,
            repeats
        }));

        var evalRun = new EvalRun(
            Guid.NewGuid().ToString("N"),
            suite.Id,
            suite.Version,
            providerId,
            model,
            toolsetHash,
            priceBook?.Id ?? options.PriceBookId,
            digest,
            repeats,
            tasks.Count,
            startedAt);

        await _store.CreateEvalRunAsync(evalRun, cancellationToken).ConfigureAwait(false);

        foreach (var task in tasks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var taskRepeats = Math.Max(1, options.Repeats ?? task.Repeats);
            var attempts = new List<EvalAttempt>();

            for (var attempt = 1; attempt <= taskRepeats; attempt++)
            {
                attempts.Add(await RunAttemptAsync(evalRun, task, providerId, options, attempt, cancellationToken)
                    .ConfigureAwait(false));
            }

            await _store.UpsertEvalTaskResultAsync(Aggregate(evalRun, task, attempts), cancellationToken)
                .ConfigureAwait(false);
        }

        var finished = evalRun with { EndedAt = _timeProvider.GetUtcNow() };
        await _store.UpdateEvalRunAsync(finished, cancellationToken).ConfigureAwait(false);
        return finished;
    }

    private async Task<EvalAttempt> RunAttemptAsync(
        EvalRun evalRun,
        EvalTask task,
        string providerId,
        EvalRunOptions options,
        int attempt,
        CancellationToken cancellationToken)
    {
        var workspace = Path.Combine(
            options.WorkspaceRoot,
            evalRun.Id,
            task.Id,
            $"attempt-{attempt}");

        Directory.CreateDirectory(workspace);
        await MaterializeFixtureAsync(task.FixtureJson, workspace, cancellationToken).ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        var session = new Session(
            Guid.NewGuid().ToString("N"),
            $"eval:{task.Id}#{attempt}",
            workspace,
            now,
            now);

        await _store.CreateSessionAsync(session, cancellationToken).ConfigureAwait(false);

        var loop = new AgentLoop(
            _models.CreateAgent(providerId, task),
            CreateTools(task),
            _store,
            new ApprovalService(_store, new ApprovalOptions(TimeSpan.FromSeconds(30))),
            artifacts: _artifacts,
            options: new LoopOptions(
                MaxSteps: 40,
                MaxCost: task.MaxCostUsd,
                MaxDuration: TimeSpan.FromSeconds(task.MaxDurationSeconds)),
            timeProvider: _timeProvider);

        Run? run = null;
        string? error = null;

        try
        {
            run = await loop
                .RunAsync(new LoopRequest(
                    session.Id,
                    providerId,
                    task.Prompt,
                    SystemPrompt: AgentSystemPrompt,
                    AgentId: "eval"))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
        }

        EvalVerdict verdict;
        if (run is not null && run.Status == RunStatus.Completed)
        {
            verdict = await _judge
                .EvaluateAsync(
                    task,
                    workspace,
                    run,
                    providerId,
                    _models.CreateJudge(providerId),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            verdict = new EvalVerdict(
                false,
                task.JudgeKind,
                IsGate: task.JudgeKind != EvalJudgeKind.Rubric,
                $"运行未完成：{run?.Status.ToString() ?? "异常"}");
        }

        var summary = run is null ? null : await _store.GetRunCostSummaryAsync(run.Id, cancellationToken)
            .ConfigureAwait(false);

        var attemptRecord = new EvalAttempt(
            Guid.NewGuid().ToString("N"),
            evalRun.Id,
            task.Id,
            attempt,
            run?.Id ?? string.Empty,
            verdict.Passed,
            verdict.Kind,
            verdict.IsGate,
            verdict.Summary,
            verdict.OutputRef,
            summary?.CostSettledUsd,
            run?.Steps ?? 0,
            run is null ? 0 : (long)((run.EndedAt ?? _timeProvider.GetUtcNow()) - run.StartedAt).TotalMilliseconds,
            error,
            summary?.UnpricedCalls ?? 0);

        await _store.AppendEvalAttemptAsync(attemptRecord, cancellationToken).ConfigureAwait(false);
        return attemptRecord;
    }

    private async Task MaterializeFixtureAsync(
        string fixtureJson,
        string workspace,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(fixtureJson);
        var root = document.RootElement;

        if (root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in text.EnumerateObject())
            {
                var path = Path.Combine(workspace, property.Name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, property.Value.GetString() ?? string.Empty, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (root.TryGetProperty("base64", out var binary) && binary.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in binary.EnumerateObject())
            {
                var path = Path.Combine(workspace, property.Name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(
                    path,
                    Convert.FromBase64String(property.Value.GetString() ?? string.Empty),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>按任务声明过滤工具集；声明为空表示允许全部默认工具。</summary>
    private static ToolRegistry CreateTools(EvalTask task)
    {
        var all = ToolRegistry.CreateDefault().All;
        var allowed = JsonSerializer.Deserialize<List<string>>(task.AllowedToolsJson) ?? [];

        if (allowed.Count == 0)
        {
            return new ToolRegistry(all);
        }

        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        return new ToolRegistry(all.Where(tool => set.Contains(tool.Name)));
    }

    private static EvalTaskResult Aggregate(EvalRun evalRun, EvalTask task, IReadOnlyList<EvalAttempt> attempts)
    {
        var passed = attempts.Count(attempt => attempt.Passed);
        var isGate = attempts.Count == 0 || attempts.All(attempt => attempt.IsGate);
        var passAll = attempts.Count > 0 && passed == attempts.Count && isGate;

        var costs = attempts.Where(attempt => attempt.CostUsd is not null)
            .Select(attempt => attempt.CostUsd!.Value)
            .ToArray();

        return new EvalTaskResult(
            Guid.NewGuid().ToString("N"),
            evalRun.Id,
            task.Id,
            attempts.Count,
            passed,
            passAll,
            Success: passAll,
            AvgCostUsd: costs.Length == 0 ? null : costs.Average(),
            AvgSteps: attempts.Count == 0 ? 0 : attempts.Average(attempt => (double)attempt.Steps),
            UnpricedCalls: attempts.Sum(attempt => attempt.UnpricedCalls),
            JudgeKind: attempts.Count == 0 ? task.JudgeKind : attempts[0].JudgeKind,
            IsGate: isGate);
    }

    private static string ComputeToolsetHash()
    {
        var canonical = ToolRegistry.CreateDefault().All
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)
            .Select(tool => new { tool.Name, tool.Description, tool.ParametersSchema });

        return Sha256(JsonSerializer.Serialize(canonical));
    }

    private static string Sha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>运行级统计：成功率、全过率、平均步数、平均成本、CPST 与未定价调用数。</summary>
public sealed record EvalRunStatistics(
    int Tasks,
    int SuccessTasks,
    int PassAllTasks,
    int Attempts,
    int PassedAttempts,
    double SuccessRate,
    double PassAllRate,
    double AvgSteps,
    decimal? AvgCostUsd,
    decimal? CpstUsd,
    int UnpricedCalls)
{
    /// <summary>
    /// CPST = 全部尝试成本 / 成功任务数（分母为 0 时不可计算，返回 null，不写成 0）。
    /// </summary>
    public static EvalRunStatistics Summarize(IReadOnlyList<EvalTaskResult> results)
    {
        var tasks = results.Count;
        var success = results.Count(result => result.Success);
        var passAll = results.Count(result => result.PassAll);
        var attempts = results.Sum(result => result.Attempts);
        var passed = results.Sum(result => result.PassedAttempts);

        var totalCost = results
            .Where(result => result.AvgCostUsd is not null)
            .Sum(result => result.AvgCostUsd!.Value * result.Attempts);
        var pricedAttempts = results
            .Where(result => result.AvgCostUsd is not null)
            .Sum(result => result.Attempts);

        return new EvalRunStatistics(
            tasks,
            success,
            passAll,
            attempts,
            passed,
            tasks == 0 ? 0 : (double)success / tasks,
            tasks == 0 ? 0 : (double)passAll / tasks,
            attempts == 0 ? 0 : results.Sum(result => result.AvgSteps * result.Attempts) / attempts,
            pricedAttempts == 0 ? null : totalCost / pricedAttempts,
            success == 0 || pricedAttempts == 0 ? null : totalCost / success,
            results.Sum(result => result.UnpricedCalls));
    }
}

/// <summary>Markdown 对比报告：带任务集版本、模型快照、工具集哈希与价格表版本。</summary>
public static class EvalReport
{
    public static string RenderMarkdown(
        EvalSuite suite,
        IReadOnlyList<(EvalRun Run, IReadOnlyList<EvalTaskResult> Results, EvalRunStatistics Statistics)> runs)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# 评测报告：{suite.Name} {suite.Version}");
        builder.AppendLine();
        builder.AppendLine($"- 任务集：`{suite.Id}`（版本 {suite.Version}）");
        builder.AppendLine($"- 任务数：{(runs.Count == 0 ? 0 : runs[0].Run.TaskCount)}");
        builder.AppendLine($"- 生成时间：{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        builder.AppendLine();
        builder.AppendLine("| provider | 模型（快照） | 工具集哈希 | 价格表 | 成功率 | 全过率 | 平均步数 | 平均成本 | CPST | 未定价调用 |");
        builder.AppendLine("|---|---|---|---|---|---|---|---|---|---|");

        foreach (var (run, _, stats) in runs)
        {
            builder.AppendLine(
                $"| {run.ProviderId} | {run.Model} | `{Short(run.ToolsetHash)}` | {run.PriceBookId ?? "未定价"} | "
                + $"{Percent(stats.SuccessRate)}（{stats.SuccessTasks}/{stats.Tasks}） | "
                + $"{Percent(stats.PassAllRate)}（{stats.PassAllTasks}/{stats.Tasks}） | "
                + $"{stats.AvgSteps:0.##} | {Money(stats.AvgCostUsd)} | {Money(stats.CpstUsd)} | "
                + $"{stats.UnpricedCalls} |");
        }

        foreach (var (run, results, _) in runs)
        {
            builder.AppendLine();
            builder.AppendLine($"## 任务明细：{run.ProviderId} / {run.Model}");
            builder.AppendLine();
            builder.AppendLine("| 任务 | 尝试 | 通过 | 全过 | 成功 | 判定器 | 门禁 | 平均成本 |");
            builder.AppendLine("|---|---|---|---|---|---|---|---|");

            foreach (var result in results.OrderBy(item => item.TaskId, StringComparer.Ordinal))
            {
                builder.AppendLine(
                    $"| {result.TaskId} | {result.Attempts} | {result.PassedAttempts} | "
                    + $"{(result.PassAll ? "是" : "否")} | {(result.Success ? "是" : "否")} | "
                    + $"{result.JudgeKind} | {(result.IsGate ? "是" : "否（参考）")} | {Money(result.AvgCostUsd)} |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("> CPST = 全部尝试成本 / 成功任务数；成功 = 运行完成且门禁判定通过；纯 rubric 仅作参考，不计成功。");
        return builder.ToString();
    }

    public static async Task WriteAsync(
        string path,
        string markdown,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(path, markdown, cancellationToken).ConfigureAwait(false);
    }

    private static string Percent(double value) => $"{value * 100:0.#}%";

    private static string Money(decimal? value)
        => value is null ? "不可计算" : "$" + value.Value.ToString("0.######");

    private static string Short(string value) => value.Length <= 12 ? value : value[..12] + "…";
}
