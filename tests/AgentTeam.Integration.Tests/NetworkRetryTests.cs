using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// D3 断网可重试：只有 <c>model.network</c> 失败进入可重试状态；点击重试发起一次全新 Run，
/// 失败的原 Run 轨迹保留；其他失败不显示重试入口；重试只由用户显式触发，不自动重试。
/// </summary>
public sealed class NetworkRetryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-network-retry-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;

    public NetworkRetryTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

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
    public async Task Network_failure_offers_retry_entry()
    {
        var session = await CreateSessionAsync("断网");
        await StoreFinishedRunAsync(session, RunStatus.Failed, StopReason.FatalError, "model.network", "无法连接模型服务");

        var viewModel = CreateViewModel(new ScriptedRunner(_store, NetworkFailure()));
        await viewModel.InitializeAsync();

        Assert.True(viewModel.CanRetry);
        Assert.True(viewModel.RetryCommand.CanExecute(null));
        Assert.Contains("网络", viewModel.RetryHintText, StringComparison.Ordinal);
        Assert.Contains("model.network", viewModel.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Non_network_failure_has_no_retry_entry()
    {
        var session = await CreateSessionAsync("凭据缺失");
        await StoreFinishedRunAsync(
            session,
            RunStatus.Failed,
            StopReason.FatalError,
            "model.credentialMissing",
            "未找到凭据引用：AgentTeam.OpenAI.Main");

        var viewModel = CreateViewModel(new ScriptedRunner(_store, NetworkFailure()));
        await viewModel.InitializeAsync();

        Assert.False(viewModel.CanRetry);
        Assert.False(viewModel.RetryCommand.CanExecute(null));
        Assert.Equal(string.Empty, viewModel.RetryHintText);
        Assert.Contains("model.credentialMissing", viewModel.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_creates_new_run_and_keeps_failed_original()
    {
        var session = await CreateSessionAsync("断网重试");
        var runner = new ScriptedRunner(
            _store,
            new ScriptedOutcome(RunStatus.Failed, StopReason.FatalError, "model.network", "无法连接模型服务"),
            new ScriptedOutcome(RunStatus.Completed, StopReason.Completed));

        var viewModel = CreateViewModel(runner);
        await viewModel.InitializeAsync();
        viewModel.InputText = "修复登录页";
        await viewModel.SendAsync();

        var failedRunId = Assert.Single(await _store.ListRunsAsync(session.Id)).Id;
        Assert.True(viewModel.CanRetry);
        Assert.Single(runner.Calls);

        await viewModel.RetryAsync();

        var runs = (await _store.ListRunsAsync(session.Id))
            .OrderBy(run => run.StartedAt)
            .ToList();
        Assert.Equal(2, runs.Count);

        var original = Assert.Single(runs, run => run.Id == failedRunId);
        var retried = Assert.Single(runs, run => run.Id != failedRunId);

        // 原 Run 保持失败终态，不被重试改写；重试产生的是另一个 Run。
        Assert.Equal(RunStatus.Failed, original.Status);
        Assert.Equal(StopReason.FatalError, original.StopReason);
        Assert.Equal(RunStatus.Completed, retried.Status);

        // 原 Run 的条目与诊断事件仍在，轨迹可查。
        Assert.Single(await _store.ListItemsAsync(original.Id));
        var events = await _store.ListEventsAsync(session.Id);
        Assert.Contains(
            events,
            item => item.RunId == original.Id
                && item.Type == EventType.RunFinished
                && item.PayloadJson.Contains("model.network", StringComparison.Ordinal));

        // 重试使用当前会话与最近一次用户输入。
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(session.Id, runner.Calls[1].SessionId);
        Assert.Equal("修复登录页", runner.Calls[1].Prompt);

        // 重试成功后回到正常状态，会话可继续发送。
        Assert.False(viewModel.CanRetry);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task Retry_is_only_triggered_by_explicit_command()
    {
        var session = await CreateSessionAsync("断网不自动重试");
        var runner = new ScriptedRunner(_store, NetworkFailure());

        var viewModel = CreateViewModel(runner);
        await viewModel.InitializeAsync();
        viewModel.InputText = "统计目录";
        await viewModel.SendAsync();

        Assert.Single(runner.Calls);
        Assert.True(viewModel.CanRetry);

        // 失败后等待一段时间，确认没有后台自动重试。
        await Task.Delay(400);
        Assert.Single(runner.Calls);
        Assert.Single(await _store.ListRunsAsync(session.Id));

        // 只有显式执行重试命令才产生新的 Run。
        await viewModel.RetryAsync();
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(2, (await _store.ListRunsAsync(session.Id)).Count);

        // 再次失败仍可重试，但不会自动继续。
        Assert.True(viewModel.CanRetry);
        await viewModel.RetryAsync();
        Assert.Equal(3, runner.Calls.Count);
    }

    private MainWindowViewModel CreateViewModel(ISessionRunner runner)
        => new(
            _store,
            runner,
            new StoreSessionCreator(_store, _root),
            "读取档位：DenyOutside",
            new NoApprovals(),
            new NoChangeSets());

    private async Task<Session> CreateSessionAsync(string title)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new Session(Guid.NewGuid().ToString("N"), title, _root, now, now);
        await _store.CreateSessionAsync(session);
        return session;
    }

    private async Task<Run> StoreFinishedRunAsync(
        Session session,
        RunStatus status,
        StopReason stopReason,
        string? errorCode,
        string? message)
    {
        var now = DateTimeOffset.UtcNow;
        var run = new Run(
            Guid.NewGuid().ToString("N"),
            session.Id,
            status,
            now,
            now,
            stopReason,
            1,
            0,
            0,
            0m);

        await _store.CreateRunAsync(run);
        await _store.AppendItemAsync(new Item(
            Guid.NewGuid().ToString("N"),
            run.Id,
            1,
            ItemKind.UserMessage,
            "user",
            JsonSerializer.Serialize(new { text = "上一次任务" }),
            8,
            "main",
            now));
        await _store.AppendEventAsync(new AgentEvent(
            session.Id,
            0,
            run.Id,
            "main",
            EventType.RunFinished,
            Payload(new ScriptedOutcome(status, stopReason, errorCode, message)),
            now));

        return run;
    }

    private static ScriptedOutcome NetworkFailure()
        => new(RunStatus.Failed, StopReason.FatalError, "model.network", "无法连接模型服务");

    private static string Payload(ScriptedOutcome outcome)
        => outcome.ErrorCode is null
            ? JsonSerializer.Serialize(new
            {
                status = outcome.Status.ToString(),
                stopReason = outcome.StopReason.ToString(),
                steps = 1
            })
            : JsonSerializer.Serialize(new
            {
                status = outcome.Status.ToString(),
                stopReason = outcome.StopReason.ToString(),
                steps = 1,
                errorCode = outcome.ErrorCode,
                message = outcome.Message
            });

    private sealed record ScriptedOutcome(
        RunStatus Status,
        StopReason StopReason,
        string? ErrorCode = null,
        string? Message = null);

    /// <summary>按脚本依次落库运行与 RunFinished 事件，并记录每次调用的会话与提示词。</summary>
    private sealed class ScriptedRunner : ISessionRunner
    {
        private readonly IAgentStore _store;
        private readonly IReadOnlyList<ScriptedOutcome> _outcomes;
        private int _calls;

        public ScriptedRunner(IAgentStore store, params ScriptedOutcome[] outcomes)
        {
            _store = store;
            _outcomes = outcomes;
        }

        public List<(string SessionId, string Prompt, string RunId)> Calls { get; } = [];

        public async Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            var outcome = _outcomes[Math.Min(_calls, _outcomes.Count - 1)];
            _calls++;

            var now = DateTimeOffset.UtcNow.AddSeconds(_calls);
            var run = new Run(
                Guid.NewGuid().ToString("N"),
                sessionId,
                outcome.Status,
                now,
                now,
                outcome.StopReason,
                1,
                10,
                5,
                0m);

            await _store.CreateRunAsync(run, cancellationToken);
            await _store.AppendItemAsync(
                new Item(
                    Guid.NewGuid().ToString("N"),
                    run.Id,
                    1,
                    ItemKind.UserMessage,
                    "user",
                    JsonSerializer.Serialize(new { text = userPrompt }),
                    8,
                    "main",
                    now),
                cancellationToken);
            await _store.AppendEventAsync(
                new AgentEvent(
                    sessionId,
                    0,
                    run.Id,
                    "main",
                    EventType.RunFinished,
                    Payload(outcome),
                    now),
                cancellationToken);

            Calls.Add((sessionId, userPrompt, run.Id));
            return run;
        }
    }

    private sealed class StoreSessionCreator : ISessionCreator
    {
        private readonly IAgentStore _store;
        private readonly string _root;

        public StoreSessionCreator(IAgentStore store, string root)
        {
            _store = store;
            _root = root;
        }

        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, _root, now, now);
            await _store.CreateSessionAsync(session, cancellationToken);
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
