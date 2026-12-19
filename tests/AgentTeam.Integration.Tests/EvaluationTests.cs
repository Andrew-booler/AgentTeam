using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// 评测骨架：判定器优先级与降级、重复执行的全过率、CPST、未定价呈现、版本隔离与报告字段。
/// 全部使用替身模型，不依赖真实网络。
/// </summary>
public sealed class EvaluationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-eval-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;
    private readonly string _workspaceRoot;

    public EvaluationTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();
        _workspaceRoot = Path.Combine(_root, "workspaces");
        Directory.CreateDirectory(_workspaceRoot);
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
    public async Task Sample_suite_has_20_tasks_with_judges()
    {
        var path = Path.Combine(RepoRoot(), "evals", "samples", "basic-1.0.0.json");
        var document = await EvalSuiteLoader.LoadDocumentAsync(path);
        var (suite, tasks) = EvalSuiteLoader.ToRecords(document, path);

        Assert.Equal(20, tasks.Count);
        Assert.Equal("basic-samples@1.0.0", suite.Id);
        Assert.All(tasks, task => Assert.False(string.IsNullOrWhiteSpace(task.Prompt)));
        Assert.All(tasks, task => Assert.False(string.IsNullOrWhiteSpace(task.ExpectJson)));
        Assert.Contains(tasks, task => task.JudgeKind == EvalJudgeKind.TestScript);
        Assert.Contains(tasks, task => task.JudgeKind == EvalJudgeKind.Judge);
        Assert.Contains(tasks, task => task.JudgeKind == EvalJudgeKind.Rubric);
        Assert.Contains(tasks, task => task.Id == "binary-file");
        Assert.Contains(tasks, task => task.Id == "budget-exceeded");
        Assert.Contains(tasks, task => task.Id == "outside-read-blocked");
    }

    [Fact]
    public async Task Runner_records_repeats_pass_all_and_cpst()
    {
        await SeedPriceAsync();
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(suite, "file-ok", CorrectTurns("answer.txt", "ok"));
        var runner = CreateRunner(_ => CorrectTurns("answer.txt", "ok"));

        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot, Repeats: 3));

        var results = await _store.ListEvalTaskResultsAsync(evalRun.Id);
        var result = Assert.Single(results);

        var attempts = await _store.ListEvalAttemptsAsync(evalRun.Id, "file-ok");
        Assert.All(attempts, attempt => Assert.True(attempt.Passed, attempt.Summary + " | " + attempt.Error));

        Assert.Equal(3, result.Attempts);
        Assert.Equal(3, result.PassedAttempts);
        Assert.True(result.PassAll);
        Assert.True(result.Success);
        Assert.Equal(1m, result.AvgCostUsd);
        Assert.True(result.IsGate);

        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.True(attempt.Passed);
            Assert.Equal(EvalJudgeKind.FileHash, attempt.JudgeKind);
            Assert.Equal(1m, attempt.CostUsd);
            Assert.False(string.IsNullOrEmpty(attempt.RunId));
            Assert.False(string.IsNullOrEmpty(attempt.OutputRef));
        });

        var stats = EvalRunStatistics.Summarize(results);
        Assert.Equal(1, stats.SuccessTasks);
        Assert.Equal(1d, stats.SuccessRate);
        Assert.Equal(1d, stats.PassAllRate);
        Assert.Equal(1m, stats.AvgCostUsd);
        Assert.Equal(3m, stats.CpstUsd);
        Assert.Equal(0, stats.UnpricedCalls);
        Assert.NotNull(evalRun.EndedAt);
        Assert.Equal("test-model", evalRun.Model);
        Assert.Equal(64, evalRun.ToolsetHash.Length);
    }

    [Fact]
    public async Task Runner_records_failed_attempts_without_cpst()
    {
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(suite, "file-bad", CorrectTurns("answer.txt", "nope"));
        var runner = CreateRunner(_ => CorrectTurns("answer.txt", "wrong"));

        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot, Repeats: 3));

        var result = Assert.Single(await _store.ListEvalTaskResultsAsync(evalRun.Id));
        Assert.Equal(3, result.Attempts);
        Assert.Equal(0, result.PassedAttempts);
        Assert.False(result.PassAll);
        Assert.False(result.Success);

        var stats = EvalRunStatistics.Summarize([result]);
        Assert.Equal(0d, stats.SuccessRate);
        Assert.Null(stats.CpstUsd);
    }

    [Fact]
    public async Task Judge_unavailable_degrades_to_reference()
    {
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(
            suite,
            "rubric-degraded",
            CorrectTurns("advice.txt", "improve"),
            kind: EvalJudgeKind.Judge,
            expect: [new EvalExpectationDocument { Path = "advice.txt" }],
            rubric: "建议是否具体",
            reference: "参考答案",
            repeats: 1);

        var runner = CreateRunner(_ => CorrectTurns("advice.txt", "improve"), judge: null);
        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot));

        var attempt = Assert.Single(await _store.ListEvalAttemptsAsync(evalRun.Id));
        Assert.Equal(EvalJudgeKind.Rubric, attempt.JudgeKind);
        Assert.False(attempt.IsGate);
        Assert.False(attempt.Passed);
        Assert.Contains("降级", attempt.Summary);

        var result = Assert.Single(await _store.ListEvalTaskResultsAsync(evalRun.Id));
        Assert.False(result.IsGate);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Judge_with_reference_uses_model_and_records_raw_output()
    {
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(
            suite,
            "judge-ok",
            CorrectTurns("summary.txt", "摘要"),
            kind: EvalJudgeKind.Judge,
            expect: [new EvalExpectationDocument { Path = "summary.txt" }],
            rubric: "摘要需覆盖三个要点",
            reference: "参考答案",
            repeats: 1);

        var judge = new ScriptedModelClient();
        judge.Then(
            new ModelAttempt(1, "judge-model"),
            new ModelUsage(1000, 20),
            new ModelTextDelta("{\"pass\":true,\"reason\":\"覆盖要点\"}"),
            new ModelCompleted(ModelFinishReason.Stop));

        var runner = CreateRunner(_ => CorrectTurns("summary.txt", "摘要"), judge);
        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot));

        var attempt = Assert.Single(await _store.ListEvalAttemptsAsync(evalRun.Id));
        Assert.True(attempt.Passed);
        Assert.Equal(EvalJudgeKind.Judge, attempt.JudgeKind);
        Assert.True(attempt.IsGate);
        Assert.Contains("judge 通过", attempt.Summary);
        Assert.False(string.IsNullOrEmpty(attempt.OutputRef));
    }

    [Fact]
    public async Task Script_judge_maps_exit_code()
    {
        var suite = await CreateSuiteAsync("1.0.0");

        var passTask = MakeTask(
            suite,
            "script-pass",
            CorrectTurns("ok.txt", "ok"),
            kind: EvalJudgeKind.TestScript,
            script: "pass-check",
            repeats: 1);

        var failTask = MakeTask(
            suite,
            "script-fail",
            CorrectTurns("ok.txt", "ok"),
            kind: EvalJudgeKind.TestScript,
            script: "fail-check",
            repeats: 1);

        var runner = CreateRunner(
            _ => CorrectTurns("ok.txt", "ok"),
            judge: null,
            scripts: ExitCodeScripts());

        var evalRun = await runner.RunAsync(suite, [passTask, failTask], "prov", new EvalRunOptions(_workspaceRoot));
        var results = await _store.ListEvalTaskResultsAsync(evalRun.Id);

        Assert.True(results.Single(result => result.TaskId == "script-pass").Success);
        var failed = results.Single(result => result.TaskId == "script-fail");
        Assert.False(failed.Success);
        Assert.Equal(0, failed.PassedAttempts);
    }

    [Fact]
    public async Task Judge_priority_prefers_file_hash_over_script()
    {
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(
            suite,
            "priority",
            CorrectTurns("answer.txt", "ok"),
            kind: EvalJudgeKind.FileHash,
            script: "exit 1",
            repeats: 1);

        var runner = CreateRunner(_ => CorrectTurns("answer.txt", "ok"));
        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot));

        var attempt = Assert.Single(await _store.ListEvalAttemptsAsync(evalRun.Id));
        Assert.Equal(EvalJudgeKind.FileHash, attempt.JudgeKind);
        Assert.True(attempt.Passed);
    }

    [Fact]
    public async Task Suite_versions_do_not_pollute_history()
    {
        var suiteV1 = await CreateSuiteAsync("1.0.0");
        var suiteV2 = await CreateSuiteAsync("1.0.1");
        Assert.NotEqual(suiteV1.Id, suiteV2.Id);

        var taskV1 = MakeTask(
            suiteV1,
            "same-id",
            CorrectTurns("a.txt", "v1"),
            expect: [new EvalExpectationDocument { Path = "a.txt", Content = "v1" }]);
        var taskV2 = MakeTask(
            suiteV2,
            "same-id",
            CorrectTurns("a.txt", "v2"),
            expect: [new EvalExpectationDocument { Path = "a.txt", Content = "v2" }]);

        var runner = CreateRunner(task => CorrectTurns(
            "a.txt",
            task.SuiteId.EndsWith("1.0.1") ? "v2" : "v1"));

        var runV1 = await runner.RunAsync(suiteV1, [taskV1], "prov", new EvalRunOptions(_workspaceRoot));
        var runV2 = await runner.RunAsync(suiteV2, [taskV2], "prov", new EvalRunOptions(_workspaceRoot));

        await _store.AppendEvalTaskAsync(taskV1);
        await _store.AppendEvalTaskAsync(taskV2);

        var v1Runs = await _store.ListEvalRunsAsync(suiteV1.Id);
        Assert.Single(v1Runs);
        Assert.Equal(runV1.Id, v1Runs[0].Id);
        Assert.Equal("1.0.0", v1Runs[0].SuiteVersion);

        var v2Runs = await _store.ListEvalRunsAsync(suiteV2.Id);
        Assert.Single(v2Runs);
        Assert.Equal("1.0.1", v2Runs[0].SuiteVersion);

        Assert.True((await _store.ListEvalTaskResultsAsync(runV1.Id))[0].Success);
        Assert.Single(await _store.ListEvalTasksAsync(suiteV1.Id));
        Assert.Single(await _store.ListEvalTasksAsync(suiteV2.Id));
    }

    [Fact]
    public async Task Report_contains_required_fields_and_unpriced_flags()
    {
        var suite = await CreateSuiteAsync("1.0.0");
        var task = MakeTask(suite, "report-task", CorrectTurns("answer.txt", "ok"));
        var runner = CreateRunner(_ => CorrectTurns("answer.txt", "ok"));

        var evalRun = await runner.RunAsync(suite, [task], "prov", new EvalRunOptions(_workspaceRoot));
        var results = await _store.ListEvalTaskResultsAsync(evalRun.Id);
        var stats = EvalRunStatistics.Summarize(results);
        var markdown = EvalReport.RenderMarkdown(suite, [(evalRun, results, stats)]);

        Assert.Contains(suite.Id, markdown);
        Assert.Contains(suite.Version, markdown);
        Assert.Contains("test-model", markdown);
        Assert.Contains(evalRun.ToolsetHash[..12], markdown);
        Assert.Contains("CPST", markdown);
        Assert.Contains("未定价调用", markdown);
        Assert.Contains("未定价", markdown);
        Assert.Contains("不可计算", markdown);
        Assert.Contains("任务明细", markdown);
        Assert.Null(stats.CpstUsd);
        Assert.True(stats.UnpricedCalls > 0);
    }

    private EvalRunner CreateRunner(
        Func<EvalTask, ModelEvent[][]> agent,
        IModelClient? judge = null,
        EvalScriptRegistry? scripts = null)
    {
        var models = new TestEvalModels(agent, judge);
        var artifacts = new SqliteArtifactStore(new StoreOptions(_root));
        return new EvalRunner(_store, models, artifacts, scripts: scripts);
    }

    /// <summary>固定参数脚本：pass-check 退出 0，fail-check 退出 1；不经过 shell。</summary>
    private static EvalScriptRegistry ExitCodeScripts()
    {
        var registry = new EvalScriptRegistry();

        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            registry.Register(new EvalScriptDefinition("pass-check", cmd, ["/c", "exit", "0"]));
            registry.Register(new EvalScriptDefinition("fail-check", cmd, ["/c", "exit", "1"]));
        }
        else
        {
            registry.Register(new EvalScriptDefinition("pass-check", "/bin/true"));
            registry.Register(new EvalScriptDefinition("fail-check", "/bin/false"));
        }

        return registry;
    }

    private async Task<EvalSuite> CreateSuiteAsync(string version)
    {
        var suite = new EvalSuite(
            $"suite-{version}",
            "合成评测",
            version,
            DateTimeOffset.UtcNow,
            "memory://suite");

        await _store.CreateEvalSuiteAsync(suite);
        return suite;
    }

    private async Task SeedPriceAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await _store.CreatePriceBookAsync(new PriceBook("pb-eval", now.AddHours(-1), "USD", "https://example.invalid", now));
        await _store.AppendModelPriceAsync(new ModelPrice(
            "mp-eval",
            "pb-eval",
            "prov",
            "test-model",
            InputPerMTok: 10_000m,
            OutputPerMTok: 0m));
    }

    private static EvalTask MakeTask(
        EvalSuite suite,
        string id,
        ModelEvent[][] agentTurns,
        EvalJudgeKind kind = EvalJudgeKind.FileHash,
        IReadOnlyList<EvalExpectationDocument>? expect = null,
        string? script = null,
        string? rubric = null,
        string? reference = null,
        int repeats = 1,
        string? expectContent = null)
    {
        _ = agentTurns;
        var expectations = expect ?? [new EvalExpectationDocument { Path = "answer.txt", Content = expectContent ?? "ok" }];

        return new EvalTask(
            id,
            suite.Id,
            id,
            "执行任务",
            kind,
            JsonSerializer.Serialize(new { text = new Dictionary<string, string>(), base64 = new Dictionary<string, string>() }),
            JsonSerializer.Serialize(expectations),
            JsonSerializer.Serialize(new[] { "create_file", "read_file", "list_files" }),
            1m,
            120,
            repeats,
            script,
            rubric,
            reference);
    }

    private static ModelEvent[][] CorrectTurns(string path, string content)
    {
        var args = JsonSerializer.Serialize(new { path, content });
        return
        [
            [
                new ModelAttempt(1, "test-model"),
                new ModelUsage(100, 0),
                new ModelToolCallCompleted("c1", "create_file", args),
                new ModelCompleted(ModelFinishReason.ToolCalls)
            ],
            [
                new ModelAttempt(1, "test-model"),
                new ModelUsage(0, 0),
                new ModelTextDelta("done"),
                new ModelCompleted(ModelFinishReason.Stop)
            ]
        ];
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AgentTeam.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("找不到仓库根目录");
    }

    private sealed class TestEvalModels(
        Func<EvalTask, ModelEvent[][]> agent,
        IModelClient? judge) : IEvalModelSource
    {
        public string Model(string providerId) => "test-model";

        public IModelClient CreateAgent(string providerId, EvalTask task)
        {
            var client = new ScriptedModelClient();
            foreach (var turn in agent(task))
            {
                client.Then(turn);
            }

            return client;
        }

        public IModelClient? CreateJudge(string providerId) => judge;
    }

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
            if (_scripts.Count == 0)
            {
                throw new InvalidOperationException("模型脚本已用完");
            }

            foreach (var modelEvent in _scripts.Dequeue())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return modelEvent;
            }

            await Task.CompletedTask;
        }
    }
}
