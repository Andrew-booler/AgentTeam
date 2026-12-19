using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// S2 可诊断：FatalError 落到 RunFinished 载荷、结构化日志字段与脱敏、CLI 退出码 3 的原因输出。
/// 断言只依赖事件契约与命令行输出，不读实现内部状态。
/// </summary>
public sealed class DiagnosticsTests
{
    private const string Secret = "sk-live-1234567890abcdef";
    private const string Prompt = "TOP-SECRET-PROMPT 请读取机密文件";

    [Fact]
    public void Sanitizer_MasksSecrets_CollapsesWhitespace_AndTruncates()
    {
        var sanitized = DiagnosticSanitizer.Sanitize(
            $"断流 Bearer {Secret}\n第二行 api_key=abc123 password=hunter2");

        Assert.Contains("Bearer ***", sanitized);
        Assert.Contains("api_key=***", sanitized);
        Assert.Contains("password=***", sanitized);
        Assert.DoesNotContain(Secret, sanitized);
        Assert.DoesNotContain("abc123", sanitized);
        Assert.DoesNotContain("hunter2", sanitized);
        Assert.DoesNotContain("\n", sanitized);

        var longMessage = DiagnosticSanitizer.Sanitize(new string('x', 1000));
        Assert.Equal(DiagnosticSanitizer.MaxMessageLength + 1, longMessage.Length);
        Assert.EndsWith("…", longMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, DiagnosticSanitizer.Sanitize(null));
    }

    [Fact]
    public void Sanitizer_MasksQuotedAndSpacedSecretAssignments()
    {
        var json = """{"api_key": "abc123", "access_token": 'tok-987', "password" : "p@ss word"}""";
        var sanitized = DiagnosticSanitizer.Sanitize(json);

        Assert.Contains("api_key=***", sanitized);
        Assert.Contains("access_token=***", sanitized);
        Assert.Contains("password=***", sanitized);
        Assert.DoesNotContain("abc123", sanitized);
        Assert.DoesNotContain("tok-987", sanitized);
    }

    [Fact]
    public void DiagnosticCodes_UseDomainPrefixAndCamelCase()
    {
        Assert.Equal("model.credentialMissing", DiagnosticCodes.ModelError(ModelErrorKind.CredentialMissing));
        Assert.Equal("model.rateLimited", DiagnosticCodes.ModelError(ModelErrorKind.RateLimited));
        Assert.Equal("run.maxSteps", DiagnosticCodes.RunStop(StopReason.MaxSteps));
    }

    [Fact]
    public void RunFinishedPayload_OldPayloadWithoutDiagnosticFields_IsBackwardCompatible()
    {
        Assert.False(RunFinishedPayload.TryReadDiagnostic(
            """{"status":"Failed","stopReason":"MaxSteps","steps":3}""",
            out var errorCode,
            out var message));
        Assert.Null(errorCode);
        Assert.Null(message);

        Assert.True(RunFinishedPayload.TryReadDiagnostic(
            """{"status":"Failed","stopReason":"FatalError","errorCode":"model.network","message":"无法连接模型服务"}""",
            out var code,
            out var text));
        Assert.Equal("model.network", code);
        Assert.Equal("无法连接模型服务", text);

        Assert.False(RunFinishedPayload.TryReadDiagnostic("不是 JSON", out _, out _));
    }

    [Fact]
    public async Task FatalError_WritesErrorCodeAndSanitizedMessage_ToRunFinished()
    {
        using var harness = await LoopHarness.CreateAsync(new RecordingLogger());
        harness.Model.Then(_ => FailingStream());

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.FatalError, run.StopReason);

        var payload = await ReadRunFinishedPayloadAsync(harness.Store, run);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        Assert.Equal("model.network", root.GetProperty("errorCode").GetString());
        Assert.Equal("断流 Bearer ***", root.GetProperty("message").GetString());
        Assert.Equal("FatalError", root.GetProperty("stopReason").GetString());
        Assert.DoesNotContain(Secret, payload);
    }

    [Fact]
    public async Task FatalError_LogsStructuredFields_WithoutSecretOrPrompt()
    {
        var logger = new RecordingLogger();
        using var harness = await LoopHarness.CreateAsync(logger);
        harness.Model.Then(_ => FailingStream());

        var run = await harness.Loop.RunAsync(Request());

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("run.fatalError", entry.Message, StringComparison.Ordinal);
        Assert.Equal(run.Id, entry.Fields["RunId"]);
        Assert.Equal("stub", entry.Fields["ProviderId"]);
        Assert.Equal("stub-model", entry.Fields["Model"]);
        Assert.Equal("model.network", entry.Fields["ErrorCode"]);
        Assert.Equal("ModelException", entry.Fields["ExceptionType"]);

        Assert.DoesNotContain(Secret, entry.Message);
        Assert.DoesNotContain(Prompt, entry.Message);
    }

    [Fact]
    public async Task FatalError_BeforeFirstPacket_UsesConfiguredModelName()
    {
        var logger = new RecordingLogger();
        using var harness = await LoopHarness.CreateAsync(logger);
        harness.Model.ThenThrow(new ModelException(
            ModelErrorKind.CredentialMissing,
            "未找到凭据引用：missing-ref",
            retryable: false));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(StopReason.FatalError, run.StopReason);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal("stub-model", entry.Fields["Model"]);
        Assert.Equal("model.credentialMissing", entry.Fields["ErrorCode"]);
        Assert.Equal(run.Id, entry.Fields["RunId"]);
    }

    [Fact]
    public async Task UnhandledException_LogsRunProviderModelErrorCodeAndType()
    {
        var logger = new RecordingLogger();
        using var harness = await LoopHarness.CreateAsync(logger);
        harness.Model.ThenThrow(new InvalidOperationException($"脚本崩溃 Bearer {Secret}"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Loop.RunAsync(Request()));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("run.unhandledException", entry.Message, StringComparison.Ordinal);
        Assert.Equal("run.unhandledException", entry.Fields["ErrorCode"]);
        Assert.Equal("stub", entry.Fields["ProviderId"]);
        Assert.Equal("stub-model", entry.Fields["Model"]);
        Assert.Equal("InvalidOperationException", entry.Fields["ExceptionType"]);
        Assert.NotNull(entry.Fields["RunId"]);
        Assert.DoesNotContain(Secret, entry.Message);
        Assert.DoesNotContain(Prompt, entry.Message);
    }

    [Fact]
    public async Task Cli_ExitCode3_PrintsDiagnosableReasonToStderr()
    {
        var executable = Path.Combine(
            AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "AgentTeam.Cli.exe" : "AgentTeam.Cli");
        Assert.True(File.Exists(executable), $"未找到 CLI 可执行文件：{executable}");

        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     "--base-url", "http://127.0.0.1:1/v1",
                     "--model", "stub-model",
                     "--credential-ref", "missing-ref",
                     "--prompt", "请回一句话",
                     "--tools", "none",
                     "--max-steps", "1"
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("CLI 进程启动失败");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.Equal(3, process.ExitCode);
        Assert.Contains("RUN_FAILED code=model.credentialMissing", stderr, StringComparison.Ordinal);
        Assert.Contains("runId=", stderr, StringComparison.Ordinal);
        Assert.Contains("RUN status=Failed stop=FatalError", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("RUN_FAILED", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Desktop_SurfacesFatalReasonFromRunFinishedPayload()
    {
        using var root = new TempRoot();
        var store = new SqliteAgentStore(new StoreOptions(root.Path));
        await store.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var session = new Session("s-desktop", "诊断", root.Path, now, now);
        await store.CreateSessionAsync(session);
        var run = new Run("r-desktop", session.Id, RunStatus.Failed, now, now, StopReason.FatalError, 1, 10, 5, 0m);
        await store.CreateRunAsync(run);
        await store.AppendEventAsync(new AgentEvent(
            session.Id,
            0,
            run.Id,
            "main",
            EventType.RunFinished,
            """{"status":"Failed","stopReason":"FatalError","errorCode":"model.network","message":"无法连接模型服务"}""",
            now));

        var viewModel = new MainWindowViewModel(
            store,
            new StaticRunner(run),
            new StaticCreator(store, root.Path),
            "读取档位：DenyOutside",
            new NoApprovals(),
            new NoChangeSets());

        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasError);
        Assert.Contains("model.network", viewModel.ErrorText, StringComparison.Ordinal);
        Assert.Contains("无法连接模型服务", viewModel.ErrorText, StringComparison.Ordinal);
    }

    private static LoopRequest Request()
        => new("s-diag", "stub", Prompt, SystemPrompt: "sys");

    private static IEnumerable<ModelEvent> FailingStream()
    {
        yield return new ModelAttempt(1, "stub-model");
        yield return new ModelTextDelta("半句");
        throw new ModelException(ModelErrorKind.Network, $"断流 Bearer {Secret}", retryable: true);
    }

    private static async Task<string> ReadRunFinishedPayloadAsync(IAgentStore store, Run run)
    {
        var events = await store.ListEventsAsync(run.SessionId);
        return Assert.Single(
            events,
            item => item.Type == EventType.RunFinished && item.RunId == run.Id).PayloadJson;
    }

    private sealed class RecordingLogger : ILogger<AgentLoop>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull
            => NoopDisposable.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();

            Entries.Add(new LogEntry(logLevel, formatter(state, exception), fields));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Fields);

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<Func<ModelRequest, IEnumerable<ModelEvent>>> _scripts = new();

        public ScriptedModelClient Then(Func<ModelRequest, IEnumerable<ModelEvent>> script)
        {
            _scripts.Enqueue(script);
            return this;
        }

        /// <summary>流开始前就抛异常（等价于首包前失败，不会发出 ModelAttempt）。</summary>
        public ScriptedModelClient ThenThrow(Exception exception)
        {
            _scripts.Enqueue(_ => throw exception);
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

            foreach (var modelEvent in _scripts.Dequeue()(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return modelEvent;
            }

            await Task.CompletedTask;
        }
    }

    private sealed class LoopHarness : IDisposable
    {
        private LoopHarness(
            string root,
            SqliteAgentStore store,
            ScriptedModelClient model,
            AgentLoop loop)
        {
            Root = root;
            Store = store;
            Model = model;
            Loop = loop;
        }

        public string Root { get; }

        public SqliteAgentStore Store { get; }

        public ScriptedModelClient Model { get; }

        public AgentLoop Loop { get; }

        public static async Task<LoopHarness> CreateAsync(ILogger<AgentLoop> logger)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-diagnostics", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-diag", "诊断测试", workspace, now, now));

            var model = new ScriptedModelClient();
            var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromSeconds(30)));
            var registry = new InMemoryProviderRegistry();
            registry.Upsert(new ProviderProfile(
                "stub",
                ProviderProtocol.OpenAiChat,
                "http://127.0.0.1:1/v1",
                "stub-model",
                "stub-credential",
                new ProviderCapabilities(ToolCalling: true),
                new ProviderSettings()));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: null,
                options: new LoopOptions(),
                logger: logger,
                providers: registry);

            return new LoopHarness(root, store, model, loop);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响断言结果。
            }
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentteam-desktop-diagnostics",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class StaticRunner(Run run) : ISessionRunner
    {
        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(run);
    }

    private sealed class StaticCreator(IAgentStore store, string root) : ISessionCreator
    {
        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, root, now, now);
            await store.CreateSessionAsync(session, cancellationToken);
            return session;
        }
    }

    private sealed class NoApprovals : IApprovalGateway
    {
        public IReadOnlyList<ApprovalRequest> Pending => [];

        public Task<bool> DecideAsync(
            string approvalId,
            ApprovalDecision decision,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }

    private sealed class NoChangeSets : IChangeSetGateway
    {
        public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<ChangeSet?>(null);

        public Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(
            string changeSetId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ChangeSetFile>>([]);

        public Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(new WithdrawResult(string.Empty, []));
    }
}
