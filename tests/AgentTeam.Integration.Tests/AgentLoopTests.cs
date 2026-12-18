using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

public sealed class AgentLoopTests
{
    [Fact]
    public async Task SingleTurn_WithoutTools_Completes()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(StopReason.Completed, run.StopReason);
        Assert.Equal(1, run.Steps);
        Assert.Equal(5L, run.TokensIn);
        Assert.Equal(2L, run.TokensOut);

        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.Kind == ItemKind.AssistantMessage);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Contains(events, item => item.Type == EventType.RunStarted);
        Assert.Contains(events, item => item.Type == EventType.ModelRequested);
        Assert.Contains(events, item => item.Type == EventType.RunFinished);
    }

    [Fact]
    public async Task ToolCall_IsExecuted_AndResultIsFedBackToModel()
    {
        using var harness = await Harness.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(harness.Workspace, "a.txt"), "hello");
        harness.Model
            .Then(ToolCallTurn("c1", "read_file", """{"path":"a.txt"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal(ToolOutcome.Succeeded, invocation.Outcome);
        Assert.Null(invocation.ApprovalId);

        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Contains(items, item => item.Kind == ItemKind.ToolResult && item.PayloadJson.Contains("hello"));
        Assert.Contains(
            harness.Model.Requests[1].Messages,
            message => message.Role == "tool" && message.Content == "hello");
    }

    [Fact]
    public async Task WriteTool_AfterApproval_ExecutesAndCompletes()
    {
        // 阈值压到 0 行：本次写入预计超阈值，走事前审批。
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));
        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"b.txt","content":"hi","mode":"overwrite"}"""))
            .Then(TextTurn("ok"));

        var pending = harness.Loop.RunAsync(Request());
        var approvalId = await WaitForApprovalAsync(harness.Approvals);
        await harness.Approvals.DecideAsync(approvalId, ApprovalDecision.Approved);
        var run = await pending;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal("hi", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "b.txt")));
        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal(approvalId, invocation.ApprovalId);
        Assert.Equal(ApprovalDecision.Approved, Assert.Single(await harness.Store.ListApprovalsAsync(run.Id)).Decision);
    }

    [Fact]
    public async Task WriteTool_Denied_BecomesObservation_AndLoopContinues()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));
        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"c.txt","content":"x","mode":"overwrite"}"""))
            .Then(TextTurn("换个方案"));

        var pending = harness.Loop.RunAsync(Request());
        var approvalId = await WaitForApprovalAsync(harness.Approvals);
        await harness.Approvals.DecideAsync(approvalId, ApprovalDecision.Denied);
        var run = await pending;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "c.txt")));
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));

        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Contains(items, item => item.Kind == ItemKind.Approval);
        Assert.Contains(
            harness.Model.Requests[1].Messages,
            message => message.Role == "tool" && message.Content.Contains("审批未通过"));
    }

    [Fact]
    public async Task RepeatedToolFailure_TripsBreaker()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(ToolCallTurn("c1", "read_file", """{"path":"missing.txt"}"""))
            .Then(ToolCallTurn("c2", "read_file", """{"path":"missing.txt"}"""))
            .Then(ToolCallTurn("c3", "read_file", """{"path":"missing.txt"}"""));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.Breaker, run.StopReason);
        Assert.Equal(3, harness.Model.Requests.Count);
    }

    [Fact]
    public async Task MaxSteps_StopsRunWithMaxStepsReason()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxSteps: 1));
        await File.WriteAllTextAsync(Path.Combine(harness.Workspace, "a.txt"), "x");
        harness.Model.Then(ToolCallTurn("c1", "read_file", """{"path":"a.txt"}"""));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.MaxSteps, run.StopReason);
        Assert.Single(harness.Model.Requests);
    }

    [Fact]
    public async Task TokenBudget_Exhausted_StopsRun()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxTokens: 10));
        harness.Model.Then(
            new ModelTextDelta("hi"),
            new ModelUsage(20, 0),
            new ModelCompleted(ModelFinishReason.Stop));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.BudgetExceeded, run.StopReason);
    }

    [Fact]
    public async Task UserAbort_MarksRunAborted()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));
        harness.Model.Then(ToolCallTurn("c1", "write_file", """{"path":"d.txt","content":"x","mode":"overwrite"}"""));
        using var cancellation = new CancellationTokenSource();

        var pending = harness.Loop.RunAsync(Request(), cancellation.Token);
        await WaitForApprovalAsync(harness.Approvals);
        cancellation.Cancel();

        var run = await pending;
        Assert.Equal(RunStatus.Aborted, run.Status);
        Assert.Equal(StopReason.Aborted, run.StopReason);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "d.txt")));

        var approval = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Canceled, approval.Decision);
        Assert.NotNull(approval.DecidedAt);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Contains(
            events,
            item => item.Type == EventType.ApprovalDecided && item.PayloadJson.Contains("Canceled"));
    }

    [Fact]
    public async Task StreamFailure_Midway_FailsRun_AndKeepsPartialContent()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.Then(_ => FailingStream());

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StopReason.FatalError, run.StopReason);
        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Contains(
            items,
            item => item.Kind == ItemKind.AssistantMessage && item.PayloadJson.Contains("partial"));
    }

    [Fact]
    public async Task Recovery_MarksUnfinishedInterrupted_AndContinuationUsesParentRunId()
    {
        using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.Store.CreateRunAsync(new Run(
            "r-1", "s-1", RunStatus.Planning, now, null, StopReason.None, 2, 10, 5, 0m));
        await harness.Store.CreateRunAsync(new Run(
            "r-2", "s-1", RunStatus.Approving, now, null, StopReason.None, 1, 3, 2, 0m));

        var recovery = new RunRecoveryService(harness.Store);
        var recovered = await recovery.MarkUnfinishedAsync();

        Assert.Equal(2, recovered.Count);
        Assert.All(recovered, run =>
        {
            Assert.Equal(RunStatus.Interrupted, run.Status);
            Assert.Equal(StopReason.Interrupted, run.StopReason);
            Assert.NotNull(run.EndedAt);
        });

        harness.Model.Then(TextTurn("续跑完成"));
        var continuation = await harness.Loop.RunAsync(Request(parentRunId: "r-1"));

        Assert.Equal("r-1", continuation.ParentRunId);
        Assert.Equal(RunStatus.Completed, continuation.Status);
        Assert.Equal(RunStatus.Interrupted, (await harness.Store.GetRunAsync("r-1"))!.Status);
    }

    private static async Task<string> WaitForApprovalAsync(ApprovalService approvals)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            var pending = approvals.Pending;
            if (pending.Count > 0)
            {
                return pending[0].ApprovalId;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("审批未在预期时间内挂起");
    }

    private static LoopRequest Request(string? parentRunId = null)
    {
        return new LoopRequest(
            SessionId: "s-1",
            ProviderId: "stub",
            UserPrompt: "请处理工作区",
            SystemPrompt: "sys",
            ParentRunId: parentRunId);
    }

    private static ModelEvent[] TextTurn(string text)
    {
        return
        [
            new ModelTextDelta(text),
            new ModelUsage(5, 2),
            new ModelCompleted(ModelFinishReason.Stop)
        ];
    }

    private static ModelEvent[] ToolCallTurn(string id, string name, string arguments)
    {
        return
        [
            new ModelToolCallDelta(0, id, name, arguments),
            new ModelToolCallCompleted(id, name, arguments),
            new ModelUsage(10, 5),
            new ModelCompleted(ModelFinishReason.ToolCalls)
        ];
    }

    private static IEnumerable<ModelEvent> FailingStream()
    {
        yield return new ModelTextDelta("半");
        throw new ModelException(ModelErrorKind.Network, "断流", retryable: true);
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<Func<ModelRequest, IEnumerable<ModelEvent>>> _scripts = new();

        public List<ModelRequest> Requests { get; } = [];

        public ScriptedModelClient Then(params ModelEvent[] events)
        {
            _scripts.Enqueue(_ => events);
            return this;
        }

        public ScriptedModelClient Then(Func<ModelRequest, IEnumerable<ModelEvent>> script)
        {
            _scripts.Enqueue(script);
            return this;
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);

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

    private sealed class Harness : IDisposable
    {
        private Harness(
            string root,
            string workspace,
            SqliteAgentStore store,
            ApprovalService approvals,
            ScriptedModelClient model,
            AgentLoop loop)
        {
            Root = root;
            Workspace = workspace;
            Store = store;
            Approvals = approvals;
            Model = model;
            Loop = loop;
        }

        public string Root { get; }

        public string Workspace { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Approvals { get; }

        public ScriptedModelClient Model { get; }

        public AgentLoop Loop { get; }

        public static async Task<Harness> CreateAsync(LoopOptions? options = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-loop", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "循环测试", workspace, now, now));

            var model = new ScriptedModelClient();
            var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromSeconds(30)));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: null,
                options: options ?? new LoopOptions());

            return new Harness(root, workspace, store, approvals, model, loop);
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
}
