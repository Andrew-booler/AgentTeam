using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// S1b 评测脚本安全：任务清单只能按注册 ID 触发固定可执行文件 + 固定参数；
/// 未注册不启动进程、参数走私被拒绝、无审计落点拒绝执行、公开 API 不存在注入通道。
/// </summary>
public sealed class EvalScriptSecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-evalscript-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;
    private readonly string _workspace;
    private readonly FakeArtifactStore _artifacts = new();

    public EvalScriptSecurityTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();
        _workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspace);
    }

    [Fact]
    public async Task Unregistered_script_is_rejected_without_starting_a_process()
    {
        var marker = Path.Combine(_workspace, "should-not-exist.txt");

        // 任务清单里的 script 只是 ID；即使写成命令文本也不会被执行。
        var task = MakeTask("unregistered", $"sh -c \"touch {marker}\"");
        var verdict = await CreateJudge(new EvalScriptRegistry(), _artifacts)
            .EvaluateAsync(task, _workspace, MakeRun(), "prov", judgeModel: null);

        Assert.False(verdict.Passed);
        Assert.False(verdict.IsGate);
        Assert.Contains("未注册", verdict.Summary);
        Assert.False(File.Exists(marker));
        Assert.DoesNotContain(_artifacts.Saved, saved => saved.Preview?.StartsWith("eval-script:", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Registered_script_uses_fixed_arguments_and_records_audit()
    {
        var registry = new EvalScriptRegistry();
        registry.Register(EchoScript("echo-fixed", "fixed-argument"));

        var verdict = await CreateJudge(registry, _artifacts)
            .EvaluateAsync(MakeTask("registered", "echo-fixed"), _workspace, MakeRun(), "prov", judgeModel: null);

        Assert.True(verdict.Passed);
        Assert.True(verdict.IsGate);
        Assert.Contains("fixed-argument", verdict.Summary);
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:echo-fixed:started");
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:echo-fixed:completed");
    }

    [Fact]
    public async Task Failing_script_records_failed_audit()
    {
        var registry = new EvalScriptRegistry();
        registry.Register(FailScript("fail-check"));

        var verdict = await CreateJudge(registry, _artifacts)
            .EvaluateAsync(MakeTask("failing", "fail-check"), _workspace, MakeRun(), "prov", judgeModel: null);

        Assert.False(verdict.Passed);
        Assert.True(verdict.IsGate);
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:fail-check:failed");
    }

    [Fact]
    public async Task Script_execution_is_blocked_without_an_audit_landing_point()
    {
        var registry = new EvalScriptRegistry();
        registry.Register(PassScript("noop"));

        var judge = new EvalJudge(new CostService(_store), artifacts: null, scripts: registry);
        var verdict = await judge.EvaluateAsync(
            MakeTask("audit-missing", "noop"),
            _workspace,
            MakeRun(),
            "prov",
            judgeModel: null);

        Assert.False(verdict.Passed);
        Assert.False(verdict.IsGate);
        Assert.Contains("审计", verdict.Summary);
    }

    [Fact]
    public void Script_definition_rejects_switch_arguments_and_policy_values()
    {
        var executable = AbsoluteExecutable();

        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad", executable, ["-Command", "whoami"]));
        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad", executable, ["-ExecutionPolicy", "Bypass"]));
        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad", executable, ["ExecutionPolicy"]));
        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad", executable, ["Bypass"]));
        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad id", executable));
        Assert.Throws<ArgumentException>(() => new EvalScriptDefinition("bad", "relative-executable"));

        var accepted = new EvalScriptDefinition("ok", executable, ["fixed-argument"]);
        Assert.Equal(["fixed-argument"], accepted.Arguments);
    }

    [Fact]
    public void Script_registry_rejects_duplicate_ids()
    {
        var registry = new EvalScriptRegistry();
        var executable = AbsoluteExecutable();
        registry.Register(new EvalScriptDefinition("dup", executable));

        Assert.Throws<InvalidOperationException>(
            () => registry.Register(new EvalScriptDefinition("dup", executable)));
        Assert.True(registry.TryGet("dup", out _));
        Assert.False(registry.TryGet("missing", out _));
    }

    [Fact]
    public void Public_api_exposes_no_script_injection_channel()
    {
        Type[] types =
        [
            typeof(EvalRunner),
            typeof(EvalJudge),
            typeof(EvalScriptRegistry),
            typeof(EvalScriptDefinition)
        ];

        foreach (var type in types)
        {
            foreach (var constructor in type.GetConstructors())
            {
                Assert.DoesNotContain(
                    constructor.GetParameters(),
                    parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType));
                Assert.DoesNotContain(
                    constructor.GetParameters(),
                    parameter => parameter.Name == "scriptRunner");
            }
        }

        // 旧的篡改通道（powershell -ExecutionPolicy Bypass -Command "<拼接>"）不应再出现在程序集里。
        var assemblyText = File.ReadAllText(typeof(EvalJudge).Assembly.Location);
        Assert.False(assemblyText.Contains("powershell", StringComparison.OrdinalIgnoreCase));
        Assert.False(assemblyText.Contains("-ExecutionPolicy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Sample_suite_script_uses_registered_id_and_really_executes()
    {
        // 与 CLI 组合根相同的内置注册表，加载仓库样例任务包。
        var samplePath = Path.Combine(RepoRoot(), "evals", "samples", "basic-1.0.0.json");
        var document = await EvalSuiteLoader.LoadDocumentAsync(samplePath);
        var (_, tasks) = EvalSuiteLoader.ToRecords(document, samplePath);
        var task = tasks.Single(item => item.JudgeKind == EvalJudgeKind.TestScript);

        Assert.Equal(EvalSampleScripts.FileExistsId, task.Script);

        var judge = CreateJudge(EvalSampleScripts.Create(), _artifacts);
        await File.WriteAllTextAsync(Path.Combine(_workspace, "ok.txt"), "ok");

        var passed = await judge.EvaluateAsync(task, _workspace, MakeRun(), "prov", judgeModel: null);

        var missingWorkspace = Path.Combine(_root, "workspace-missing");
        Directory.CreateDirectory(missingWorkspace);
        var failed = await judge.EvaluateAsync(task, missingWorkspace, MakeRun(), "prov", judgeModel: null);

        Assert.True(passed.Passed, passed.Summary);
        Assert.True(passed.IsGate);
        Assert.False(failed.Passed);
        Assert.True(failed.IsGate);
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:sample-file-exists:started");
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:sample-file-exists:completed");
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:sample-file-exists:failed");
    }

    [Fact]
    public async Task Canceled_script_writes_canceled_audit()
    {
        var registry = new EvalScriptRegistry();
        registry.Register(SlowScript("slow-script"));
        var judge = CreateJudge(registry, _artifacts);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => judge.EvaluateAsync(
            MakeTask("canceled", "slow-script"),
            _workspace,
            MakeRun(),
            "prov",
            judgeModel: null,
            cancellation.Token));

        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:slow-script:started");
        Assert.Contains(_artifacts.Saved, saved => saved.Preview == "eval-script:slow-script:canceled");
    }

    [Fact]
    public async Task Runner_with_cli_sample_scripts_executes_registered_script()
    {
        // 复刻 CLI 组合根：同一存储、artifact 与 EvalSampleScripts 注册表。
        var artifacts = new SqliteArtifactStore(new StoreOptions(_root));
        var runner = new EvalRunner(_store, new CreateFileModelSource(), artifacts, scripts: EvalSampleScripts.Create());
        var suite = new EvalSuite(
            "suite-cli-sample",
            "CLI 样例",
            "1.0.0",
            DateTimeOffset.UtcNow,
            "memory://cli-sample");
        await _store.CreateEvalSuiteAsync(suite);

        var task = new EvalTask(
            "script-judge",
            suite.Id,
            "脚本判定",
            "新建 ok.txt",
            EvalJudgeKind.TestScript,
            JsonSerializer.Serialize(new { text = new Dictionary<string, string>(), base64 = new Dictionary<string, string>() }),
            "[]",
            JsonSerializer.Serialize(new[] { "create_file" }),
            1m,
            60,
            1,
            EvalSampleScripts.FileExistsId);

        var evalRun = await runner.RunAsync(
            suite,
            [task],
            "prov",
            new EvalRunOptions(Path.Combine(_root, "eval-workspaces")));

        var attempt = Assert.Single(await _store.ListEvalAttemptsAsync(evalRun.Id));
        Assert.True(attempt.Passed, attempt.Summary + " | " + attempt.Error);
        Assert.Equal(EvalJudgeKind.TestScript, attempt.JudgeKind);
        Assert.True(attempt.IsGate);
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
            // 临时目录清理失败不影响断言结果。
        }
    }

    private EvalJudge CreateJudge(EvalScriptRegistry registry, IArtifactStore? artifacts)
        => new(new CostService(_store), artifacts, registry);

    private static EvalTask MakeTask(string id, string? script)
        => new(
            id,
            "suite-s1b",
            id,
            "执行任务",
            EvalJudgeKind.TestScript,
            JsonSerializer.Serialize(new
            {
                text = new Dictionary<string, string>(),
                base64 = new Dictionary<string, string>()
            }),
            "[]",
            JsonSerializer.Serialize(new[] { "create_file" }),
            1m,
            60,
            1,
            script);

    private static Run MakeRun()
        => new(
            "run-s1b",
            "session-s1b",
            RunStatus.Completed,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            StopReason.Completed,
            Steps: 1,
            TokensIn: 0,
            TokensOut: 0,
            CostEstimate: 0m);

    private static string AbsoluteExecutable()
        => OperatingSystem.IsWindows() ? CmdPath() : "/bin/true";

    private static EvalScriptDefinition PassScript(string id)
        => OperatingSystem.IsWindows()
            ? new EvalScriptDefinition(id, CmdPath(), ["/c", "exit", "0"])
            : new EvalScriptDefinition(id, "/bin/true");

    private static EvalScriptDefinition FailScript(string id)
        => OperatingSystem.IsWindows()
            ? new EvalScriptDefinition(id, CmdPath(), ["/c", "exit", "1"])
            : new EvalScriptDefinition(id, "/bin/false");

    private static EvalScriptDefinition EchoScript(string id, string text)
        => OperatingSystem.IsWindows()
            ? new EvalScriptDefinition(id, CmdPath(), ["/c", "echo", text])
            : new EvalScriptDefinition(id, "/bin/echo", [text]);

    private static EvalScriptDefinition SlowScript(string id)
        => OperatingSystem.IsWindows()
            ? new EvalScriptDefinition(id, CmdPath(), ["/c", "timeout", "/t", "5", "/nobreak"])
            : new EvalScriptDefinition(id, "/bin/sleep", ["5"]);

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

    private static string CmdPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    private sealed class CreateFileModelSource : IEvalModelSource
    {
        public string Model(string providerId) => "test-model";

        public IModelClient CreateAgent(string providerId, EvalTask task) => new ScriptedModelClient();

        public IModelClient? CreateJudge(string providerId) => null;
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<ModelEvent[]> _turns = new();

        public ScriptedModelClient()
        {
            var arguments = JsonSerializer.Serialize(new { path = "ok.txt", content = "ok" });
            _turns.Enqueue(
            [
                new ModelAttempt(1, "test-model"),
                new ModelUsage(100, 0),
                new ModelToolCallCompleted("c1", "create_file", arguments),
                new ModelCompleted(ModelFinishReason.ToolCalls)
            ]);
            _turns.Enqueue(
            [
                new ModelAttempt(1, "test-model"),
                new ModelUsage(0, 0),
                new ModelTextDelta("done"),
                new ModelCompleted(ModelFinishReason.Stop)
            ]);
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_turns.Count == 0)
            {
                throw new InvalidOperationException("模型脚本已用完");
            }

            foreach (var modelEvent in _turns.Dequeue())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return modelEvent;
            }

            await Task.CompletedTask;
        }
    }

    private sealed class FakeArtifactStore : IArtifactStore
    {
        public List<(string RunId, string Content, string? Preview)> Saved { get; } = [];

        public Task<Artifact> SaveAsync(
            string runId,
            ReadOnlyMemory<byte> content,
            string? preview = null,
            CancellationToken cancellationToken = default)
        {
            Saved.Add((runId, Encoding.UTF8.GetString(content.Span), preview));
            return Task.FromResult(new Artifact(
                $"artifact-{Saved.Count}",
                runId,
                $"artifacts/artifact-{Saved.Count}.bin",
                content.Length,
                "sha",
                preview,
                DateTimeOffset.UtcNow));
        }

        public Task<Artifact?> GetAsync(string artifactId, CancellationToken cancellationToken = default)
            => Task.FromResult<Artifact?>(null);

        public Task<byte[]> ReadAsync(string artifactId, CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<byte>());
    }
}
