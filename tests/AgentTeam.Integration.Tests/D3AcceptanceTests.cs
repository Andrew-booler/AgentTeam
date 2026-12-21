using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
/// 缺陷-D3 / 需求 R28（网络中断可恢复）的独立验收用例。
/// 预期只取自需求 R28 与验收判据：仅 <c>model.network</c> 失败进入可重试状态并给出入口；
/// 重试新建 Run、沿用当前会话与最近一次用户输入；失败的原 Run 与其事件/条目保留；
/// 重试只由用户点击触发、再次失败仍可重试且不自动循环；重试成功后会话可继续；
/// 界面更新经 <see cref="IUiDispatcher"/>；审批与写入阈值语义不变。
/// </summary>
public sealed class D3AcceptanceTests
{
    [Fact]
    public async Task C1_NetworkFailure_ShowsRetryHintAndClickableEntry()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.AlwaysFail(NetworkError());

        harness.Vm.InputText = "帮我整理一下工作区";
        await harness.Vm.SendAsync();

        var run = Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.FatalError, run.StopReason);
        Assert.Equal("model.network", await ReadErrorCodeAsync(harness.Store, run.Id));

        Assert.True(harness.Vm.HasError, "网络失败仍要在错误栏给出原因");
        Assert.True(harness.Vm.CanRetry, "errorCode = model.network 时必须进入可重试状态");
        Assert.False(
            string.IsNullOrWhiteSpace(harness.Vm.RetryHintText),
            "可重试状态必须给出提示文案（界面据此显示提示与重试入口）");
        Assert.True(harness.Vm.RetryCommand.CanExecute(null), "可重试状态必须提供可点击的重试入口");
    }

    [Theory]
    [InlineData(ModelErrorKind.CredentialMissing, "model.credentialMissing")]
    [InlineData(ModelErrorKind.RateLimited, "model.rateLimited")]
    [InlineData(ModelErrorKind.Protocol, "model.protocol")]
    [InlineData(ModelErrorKind.Authentication, "model.authentication")]
    public async Task C1_NonNetworkFailures_DoNotOfferRetry(ModelErrorKind kind, string expectedCode)
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.AlwaysFail(new ModelException(kind, "非网络失败", retryable: false));

        harness.Vm.InputText = "普通任务";
        await harness.Vm.SendAsync();

        var run = Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(expectedCode, await ReadErrorCodeAsync(harness.Store, run.Id));

        Assert.True(harness.Vm.HasError, "非网络失败仍要显示错误原因");
        Assert.False(harness.Vm.CanRetry, $"{expectedCode} 不得进入可重试状态");
        Assert.True(string.IsNullOrEmpty(harness.Vm.RetryHintText), $"{expectedCode} 不得显示重试提示");
        Assert.False(harness.Vm.RetryCommand.CanExecute(null), $"{expectedCode} 不得提供重试入口");
    }

    [Fact]
    public async Task C1_CompletedRun_HasNoRetryEntry()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.Then(TextTurn("完成"));

        harness.Vm.InputText = "正常任务";
        await harness.Vm.SendAsync();

        var run = Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.False(harness.Vm.CanRetry);
        Assert.False(harness.Vm.RetryCommand.CanExecute(null));
    }

    [Fact]
    public async Task C2_Retry_CreatesNewRunWithLatestPrompt_AndKeepsFailedRunAndItsEvents()
    {
        using var harness = await Harness.CreateAsync();
        const string prompt = "把 README 的待办补全";

        harness.Model.AlwaysFail(NetworkError());
        harness.Vm.InputText = prompt;
        await harness.Vm.SendAsync();

        var failedRun = Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));
        var failedEvents = await EventSnapshotAsync(harness.Store, failedRun.Id);
        var failedItems = await ItemSnapshotAsync(harness.Store, failedRun.Id);
        Assert.NotEmpty(failedEvents);
        Assert.NotEmpty(failedItems);

        harness.Model.Reset().Then(TextTurn("重试成功"));
        await harness.Vm.RetryAsync();

        var runs = await harness.Store.ListRunsAsync(Harness.SessionId);
        Assert.Equal(2, runs.Count);
        var retried = Assert.Single(runs, run => run.Id != failedRun.Id);
        Assert.Equal(Harness.SessionId, retried.SessionId);
        Assert.Equal(RunStatus.Completed, retried.Status);
        Assert.Null(retried.ParentRunId);

        Assert.Equal(2, harness.Runner.Calls.Count);
        Assert.Equal(Harness.SessionId, harness.Runner.Calls[1].SessionId);
        Assert.Equal(prompt, harness.Runner.Calls[1].Prompt);

        var retriedItems = await harness.Store.ListItemsAsync(retried.Id);
        var retriedPrompt = retriedItems
            .Where(item => item.Kind == ItemKind.UserMessage)
            .Select(item => ReadText(item.PayloadJson))
            .FirstOrDefault();
        Assert.Equal(prompt, retriedPrompt);

        var preservedRun = await harness.Store.GetRunAsync(failedRun.Id);
        Assert.NotNull(preservedRun);
        Assert.Equal(RunStatus.Failed, preservedRun!.Status);
        Assert.Equal("model.network", await ReadErrorCodeAsync(harness.Store, failedRun.Id));
        Assert.Equal(failedEvents, await EventSnapshotAsync(harness.Store, failedRun.Id));
        Assert.Equal(failedItems, await ItemSnapshotAsync(harness.Store, failedRun.Id));
    }

    [Fact]
    public async Task C3_FailureDoesNotAutoRetry_AndRepeatFailureStaysRetryable()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.AlwaysFail(NetworkError());

        harness.Vm.InputText = "断网任务";
        await harness.Vm.SendAsync();

        Assert.Single(harness.Runner.Calls);
        Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));

        await Task.Delay(400);
        Assert.Single(harness.Runner.Calls);
        Assert.Single(await harness.Store.ListRunsAsync(Harness.SessionId));

        harness.Model.Reset().AlwaysFail(NetworkError());
        await harness.Vm.RetryAsync();

        Assert.Equal(2, harness.Runner.Calls.Count);
        Assert.Equal(2, (await harness.Store.ListRunsAsync(Harness.SessionId)).Count);
        Assert.True(harness.Vm.CanRetry, "再次失败后仍必须可重试");

        await Task.Delay(400);
        Assert.Equal(2, harness.Runner.Calls.Count);
        Assert.Equal(2, (await harness.Store.ListRunsAsync(Harness.SessionId)).Count);

        harness.Model.Reset().Then(TextTurn("恢复"));
        await harness.Vm.RetryAsync();

        Assert.Equal(3, harness.Runner.Calls.Count);
        Assert.False(harness.Vm.CanRetry, "成功后不应再显示重试入口");
    }

    [Fact]
    public async Task C4_RetrySuccess_ThenSessionKeepsWorking()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.AlwaysFail(NetworkError());

        harness.Vm.InputText = "断网任务";
        await harness.Vm.SendAsync();
        Assert.True(harness.Vm.CanRetry);

        harness.Model.Reset().Then(TextTurn("已恢复"));
        await harness.Vm.RetryAsync();

        Assert.False(harness.Vm.CanRetry);
        Assert.False(harness.Vm.HasError);

        harness.Vm.InputText = "继续处理下一步";
        harness.Model.Reset().Then(TextTurn("下一步完成"));
        await harness.Vm.SendAsync();

        var runs = await harness.Store.ListRunsAsync(Harness.SessionId);
        Assert.Equal(3, runs.Count);
        var last = runs.OrderBy(run => run.StartedAt).Last();
        Assert.Equal(RunStatus.Completed, last.Status);
        Assert.Contains(harness.Vm.Messages, row => row.Text.Contains("继续处理下一步", StringComparison.Ordinal));
        Assert.Contains(harness.Vm.Messages, row => row.Text.Contains("已恢复", StringComparison.Ordinal));
        Assert.False(harness.Vm.IsBusy);
    }

    [Fact]
    public async Task C5_RetryUiUpdates_GoThroughDispatcher()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        using var harness = await Harness.CreateAsync(dispatcher: dispatcher);

        harness.Model.AlwaysFail(NetworkError());
        harness.Vm.InputText = "断网任务";
        await harness.Vm.SendAsync();
        Assert.True(harness.Vm.CanRetry);

        var notifiedOn = new ConcurrentBag<int>();
        PropertyChangedEventHandler handler = (_, _) => notifiedOn.Add(Environment.CurrentManagedThreadId);
        harness.Vm.PropertyChanged += handler;
        dispatcher.Reset();

        try
        {
            harness.Model.Reset().Then(TextTurn("已恢复"));
            await Task.Run(() => harness.Vm.RetryAsync());
            await dispatcher.WaitForIdleAsync();
            await Task.Delay(50);
            await dispatcher.WaitForIdleAsync();
        }
        finally
        {
            harness.Vm.PropertyChanged -= handler;
        }

        Assert.True(dispatcher.ForeignPostCount > 0, "后台线程产生的界面更新必须经调度器投递");
        var foreign = notifiedOn.Where(id => id != dispatcher.UiThreadId).ToArray();
        Assert.Empty(foreign);
    }

    [Fact]
    public async Task C5_RetryPath_StillHonorsWriteApprovalThreshold()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));
        harness.Model.AlwaysFail(NetworkError());

        harness.Vm.InputText = "写一个文件";
        await harness.Vm.SendAsync();
        Assert.True(harness.Vm.CanRetry);
        var failedRunId = (await harness.Store.ListRunsAsync(Harness.SessionId)).Single().Id;

        harness.Model.Reset()
            .Then(ToolCallTurn("c1", "write_file", """{"path":"d3.txt","content":"x","mode":"overwrite"}"""))
            .Then(TextTurn("已写入"));

        var retry = harness.Vm.RetryAsync();
        var approvalId = await harness.WaitForApprovalAsync();
        Assert.False(string.IsNullOrWhiteSpace(approvalId), "阈值 0 下写入必须仍走审批");

        await harness.Approvals.DecideAsync(approvalId, ApprovalDecision.Approved);
        await retry;

        var failedRun = await harness.Store.GetRunAsync(failedRunId);
        Assert.Equal(RunStatus.Failed, failedRun!.Status);
        var retriedRun = Assert.Single(
            await harness.Store.ListRunsAsync(Harness.SessionId),
            run => run.Id != failedRunId);
        Assert.Equal(RunStatus.Completed, retriedRun.Status);

        var approval = Assert.Single(await harness.Store.ListApprovalsAsync(retriedRun.Id));
        Assert.Equal(ApprovalDecision.Approved, approval.Decision);
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "d3.txt")));
    }

    private static ModelException NetworkError()
        => new(ModelErrorKind.Network, "无法连接模型服务", retryable: true);

    private static ModelEvent[] TextTurn(string text) =>
    [
        new ModelTextDelta(text),
        new ModelUsage(5, 2),
        new ModelCompleted(ModelFinishReason.Stop)
    ];

    private static ModelEvent[] ToolCallTurn(string id, string name, string arguments) =>
    [
        new ModelToolCallDelta(0, id, name, arguments),
        new ModelToolCallCompleted(id, name, arguments),
        new ModelUsage(10, 5),
        new ModelCompleted(ModelFinishReason.ToolCalls)
    ];

    private static async Task<string?> ReadErrorCodeAsync(SqliteAgentStore store, string runId)
    {
        var events = await store.ListEventsAsync(Harness.SessionId);
        var finished = events.LastOrDefault(item => item.RunId == runId && item.Type == EventType.RunFinished);
        Assert.NotNull(finished);

        using var document = JsonDocument.Parse(finished!.PayloadJson);
        return document.RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }

    private static string? ReadText(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.TryGetProperty("text", out var text) ? text.GetString() : null;
    }

    private static async Task<string[]> EventSnapshotAsync(SqliteAgentStore store, string runId)
    {
        var events = await store.ListEventsAsync(Harness.SessionId);
        return events
            .Where(item => item.RunId == runId)
            .Select(item => $"{item.Seq}|{item.Type}|{item.PayloadJson}")
            .ToArray();
    }

    private static async Task<string[]> ItemSnapshotAsync(SqliteAgentStore store, string runId)
    {
        var items = await store.ListItemsAsync(runId);
        return items
            .Select(item => $"{item.Seq}|{item.Kind}|{item.Role}|{item.PayloadJson}")
            .ToArray();
    }

    /// <summary>本用例集自带的受控环境：真实 SQLite 存储 + 真实执行循环 + 脚本化模型替身。</summary>
    private sealed class Harness : IDisposable
    {
        public const string SessionId = "s-d3";

        private Harness(
            string root,
            string workspace,
            SqliteAgentStore store,
            ApprovalService approvals,
            QueueModelClient model,
            RecordingSessionRunner runner,
            MainWindowViewModel vm)
        {
            Root = root;
            Workspace = workspace;
            Store = store;
            Approvals = approvals;
            Model = model;
            Runner = runner;
            Vm = vm;
        }

        public string Root { get; }

        public string Workspace { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Approvals { get; }

        public QueueModelClient Model { get; }

        public RecordingSessionRunner Runner { get; }

        public MainWindowViewModel Vm { get; }

        public static async Task<Harness> CreateAsync(LoopOptions? options = null, IUiDispatcher? dispatcher = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-d3", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session(SessionId, "D3 验收", workspace, now, now));

            var model = new QueueModelClient();
            var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromSeconds(20)));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: null,
                options: options ?? new LoopOptions());

            var runner = new RecordingSessionRunner(loop);
            var changeSets = new ChangeSetService(store, new SqliteArtifactStore(new StoreOptions(root)));
            var vm = new MainWindowViewModel(
                store,
                runner,
                new StoreSessionCreator(store, workspace),
                "读取档位：DenyOutside",
                new ServiceApprovalGateway(approvals),
                new ServiceChangeSetGateway(store, changeSets),
                dispatcher);

            await vm.InitializeAsync();

            return new Harness(root, workspace, store, approvals, model, runner, vm);
        }

        public async Task<string> WaitForApprovalAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var pending = Approvals.Pending;
                if (pending.Count > 0)
                {
                    return pending[0].ApprovalId;
                }

                await Task.Delay(10);
            }

            throw new TimeoutException("重试路径下审批未在预期时间内挂起");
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

    /// <summary>脚本化模型替身：按队列返回脚本，或对每次调用都抛同一模型异常。</summary>
    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<Func<ModelRequest, IEnumerable<ModelEvent>>> _scripts = new();
        private ModelException? _alwaysFail;

        public List<ModelRequest> Requests { get; } = [];

        public QueueModelClient Then(params ModelEvent[] events)
        {
            _scripts.Enqueue(_ => events);
            return this;
        }

        public QueueModelClient AlwaysFail(ModelException error)
        {
            _alwaysFail = error;
            return this;
        }

        public QueueModelClient Reset()
        {
            _scripts.Clear();
            _alwaysFail = null;
            return this;
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);

            if (_alwaysFail is { } failure)
            {
                throw failure;
            }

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

    /// <summary>组合根替身：以当前会话与用户输入发起一次真实运行，并记录调用参数。</summary>
    private sealed class RecordingSessionRunner(AgentLoop loop) : ISessionRunner
    {
        public List<(string SessionId, string Prompt)> Calls { get; } = [];

        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((sessionId, userPrompt));
            return loop.RunAsync(
                new LoopRequest(sessionId, "stub", userPrompt, "sys"),
                cancellationToken);
        }
    }

    private sealed class ServiceApprovalGateway(ApprovalService approvals) : IApprovalGateway
    {
        public IReadOnlyList<ApprovalRequest> Pending => approvals.Pending;

        public Task<bool> DecideAsync(
            string approvalId,
            ApprovalDecision decision,
            CancellationToken cancellationToken = default)
            => approvals.DecideAsync(approvalId, decision, cancellationToken);

        public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(approvals.Pending.Count(item => item.RunId == runId));
    }

    private sealed class ServiceChangeSetGateway(SqliteAgentStore store, ChangeSetService service) : IChangeSetGateway
    {
        public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => service.GetAsync(runId, cancellationToken);

        public Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(
            string changeSetId,
            CancellationToken cancellationToken = default)
            => store.ListChangeSetFilesAsync(changeSetId, cancellationToken);

        public Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
            => service.WithdrawAsync(runId, cancellationToken);
    }

    private sealed class StoreSessionCreator(SqliteAgentStore store, string root) : ISessionCreator
    {
        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, root, now, now);
            await store.CreateSessionAsync(session, cancellationToken);
            return session;
        }
    }

    /// <summary>单线程 UI 调度替身：排队的界面更新都在同一工作线程执行，用于验证 D1 的调度路径未回退。</summary>
    private sealed class ThreadedUiDispatcher : IUiDispatcher, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _worker;
        private int _foreignPostCount;

        public ThreadedUiDispatcher()
        {
            using var ready = new ManualResetEventSlim();
            _worker = new Thread(() =>
            {
                UiThreadId = Environment.CurrentManagedThreadId;
                ready.Set();
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    action();
                }
            })
            {
                IsBackground = true,
                Name = "d3-fake-ui-thread"
            };

            _worker.Start();
            ready.Wait();
        }

        public int UiThreadId { get; private set; }

        public int ForeignPostCount => Volatile.Read(ref _foreignPostCount);

        public bool IsOnUiThread => Environment.CurrentManagedThreadId == UiThreadId;

        public void Post(Action action)
        {
            if (IsOnUiThread)
            {
                action();
                return;
            }

            Interlocked.Increment(ref _foreignPostCount);
            _queue.Add(action);
        }

        public Task WaitForIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() => idle.SetResult());
            return idle.Task;
        }

        public void Reset() => Interlocked.Exchange(ref _foreignPostCount, 0);

        public void Dispose()
        {
            _queue.CompleteAdding();
            _worker.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }
    }
}
