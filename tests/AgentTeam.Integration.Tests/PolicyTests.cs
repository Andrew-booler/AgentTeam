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

public sealed class PolicyTests
{
    [Fact]
    public async Task CreateFile_AutoExecutes_WithoutApprovalRecord()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", """{"path":"new.txt","content":"hi"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal("hi", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "new.txt")));
        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));

        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal(ApprovalDecision.AutoApproved, invocation.Decision);
        Assert.Null(invocation.ApprovalId);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Contains(events, item => item.Type == EventType.ToolStarted);
        Assert.Contains(events, item => item.Type == EventType.ToolFinished);
    }

    [Fact]
    public async Task WriteExceedingFileLimit_ReturnsTooLarge_AndDoesNotWrite()
    {
        using var harness = await Harness.CreateAsync();
        var tool = ToolRegistry.CreateDefault().Find("write_file")!;
        var context = new ToolContext(harness.Workspace, "r-1", MaxFileBytes: 16);
        using var document = JsonDocument.Parse("""{"path":"big.txt","content":"0123456789abcdefghij"}""");

        var result = await tool.ExecuteAsync(context, document.RootElement);

        Assert.False(result.Ok);
        Assert.Equal(ToolErrorCode.TooLarge, result.ErrorCode);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "big.txt")));
    }

    [Fact]
    public async Task WritesPerTurnLimit_IsEnforced_WithDistinctError()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxWritesPerTurn: 1));
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "create_file", """{"path":"one.txt","content":"1"}"""),
                ("c2", "create_file", """{"path":"two.txt","content":"2"}""")))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "one.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "two.txt")));

        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Contains(items, item => item.PayloadJson.Contains("LimitExceeded"));
    }

    [Fact]
    public async Task BatchApproval_WhenWritesExceedThreshold_AllowsPerItemCancel()
    {
        // 阈值压到 0 行：三次写入全部预计超阈值，退回事前审批并合并为一次批量确认。
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "write_file", """{"path":"x1.txt","content":"1","mode":"append"}"""),
                ("c2", "write_file", """{"path":"x2.txt","content":"2","mode":"append"}"""),
                ("c3", "write_file", """{"path":"x3.txt","content":"3","mode":"append"}""")))
            .Then(TextTurn("done"));

        var pending = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, 3);
        var canceled = approvals.Single(item => item.Scope.PathScope.EndsWith("x1.txt", StringComparison.Ordinal));
        await harness.Approvals.DecideAsync(canceled.ApprovalId, ApprovalDecision.Denied);
        foreach (var item in approvals.Where(item => item.ApprovalId != canceled.ApprovalId))
        {
            await harness.Approvals.DecideAsync(item.ApprovalId, ApprovalDecision.Approved);
        }

        var run = await pending;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "x1.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "x2.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "x3.txt")));

        var events = await harness.Store.ListEventsAsync("s-1");
        var batchEvent = Assert.Single(events, item => item.Type == EventType.ApprovalBatchRequested);
        using var payload = JsonDocument.Parse(batchEvent.PayloadJson);
        Assert.Equal(3, payload.RootElement.GetProperty("count").GetInt32());

        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(3, records.Count);
        Assert.Single(records, record => record.Decision == ApprovalDecision.Denied);
        Assert.Equal(2, records.Count(record => record.Decision == ApprovalDecision.Approved));
    }

    [Fact]
    public async Task SamePathSecondWrite_IsExempted_AndRecorded()
    {
        // 阈值压到 1 行、每次写入 2 行：两次都越阈值，第一次批准后同路径第二次写入走会话豁免。
        // 不能用 0 构造：阈值 0 表示“所有写入都需确认”，豁免必须关闭（ADR-0011）。
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 1));
        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"y.txt","content":"a\n1","mode":"append"}"""))
            .Then(ToolCallTurn("c2", "write_file", """{"path":"y.txt","content":"a\n1","mode":"append"}"""))
            .Then(TextTurn("second"));

        var pending = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, 1);
        await harness.Approvals.DecideAsync(approvals[0].ApprovalId, ApprovalDecision.Approved);
        var run = await pending;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal("a\n1a\n1", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "y.txt")));
        Assert.Empty(harness.Approvals.Pending);

        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, records.Count);
        var exempted = Assert.Single(records, record => record.Decision == ApprovalDecision.Exempted);
        Assert.Single(records, record => record.Decision == ApprovalDecision.Approved);

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        var second = invocations.Single(item => item.ApprovalId == exempted.Id);
        Assert.Equal(ApprovalDecision.Exempted, second.Decision);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Contains(
            events,
            item => item.Type == EventType.ApprovalDecided && item.PayloadJson.Contains("Exempted"));
    }

    private static async Task<List<ApprovalRequest>> WaitForPendingAsync(ApprovalService approvals, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            if (approvals.Pending.Count >= count)
            {
                return approvals.Pending.ToList();
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"审批未在预期时间内挂起 {count} 项");
    }

    private static LoopRequest Request()
    {
        return new LoopRequest("s-1", "fake", "执行写入", SystemPrompt: "sys");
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
        return MultiToolCallTurn((id, name, arguments));
    }

    private static ModelEvent[] MultiToolCallTurn(params (string Id, string Name, string Arguments)[] calls)
    {
        var events = new List<ModelEvent>();
        var index = 0;

        foreach (var call in calls)
        {
            events.Add(new ModelToolCallDelta(index++, call.Id, call.Name, call.Arguments));
            events.Add(new ModelToolCallCompleted(call.Id, call.Name, call.Arguments));
        }

        events.Add(new ModelUsage(10, 5));
        events.Add(new ModelCompleted(ModelFinishReason.ToolCalls));
        return events.ToArray();
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<Func<ModelRequest, IEnumerable<ModelEvent>>> _scripts = new();

        public ScriptedModelClient Then(params ModelEvent[] events)
        {
            _scripts.Enqueue(_ => events);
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
            var root = Path.Combine(Path.GetTempPath(), "agentteam-policy", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "策略测试", workspace, now, now));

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
