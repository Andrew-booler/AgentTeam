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

/// <summary>
/// ADR-0011 测试契约 1–4、8 的运行期用例：默认值 10/300/2097152、三维 10/11 边界、
/// 阈值 0（含空内容与不豁免）、运行中保存只影响下一次 Run、RunStarted.budget 快照与不变项。
/// 预期只来自 ADR-0011 与 docs/契约评审材料.md §11，不读实现推导。
/// </summary>
public sealed class WriteThresholdRuntimeTests
{
    [Fact]
    public async Task DefaultThresholds_TenFilesAutoWritten_EleventhRequiresApproval()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxToolCallsPerTurn: 20));
        var calls = Enumerable.Range(1, 11)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"d{index:00}.txt", 1)))
            .ToArray();
        harness.Model
            .Then(MultiToolCallTurn(calls))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("d11.txt", Path.GetFileName(request.Scope.PathScope));
        for (var index = 1; index <= 10; index++)
        {
            Assert.True(File.Exists(Path.Combine(harness.Workspace, $"d{index:00}.txt")));
        }

        Assert.False(File.Exists(Path.Combine(harness.Workspace, "d11.txt")));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "d11.txt")));

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(11, invocations.Count);
        Assert.Equal(10, invocations.Count(item => item.Decision == ApprovalDecision.AutoApproved));
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.Approved);

        // 契约 1 / 8：RunStarted.budget 记当次快照，字段集合与 PayloadVersion 不变。
        var started = await SingleRunStartedAsync(harness, run.Id);
        Assert.Equal(1, started.PayloadVersion);
        using var payload = JsonDocument.Parse(started.PayloadJson);
        var budget = payload.RootElement.GetProperty("budget");
        Assert.Equal(10, budget.GetProperty("maxAutoWriteFiles").GetInt32());
        Assert.Equal(300, budget.GetProperty("maxAutoWriteLines").GetInt32());
        Assert.Equal(2097152, budget.GetProperty("maxAutoWriteBytes").GetInt64());
        Assert.Equal(
            [
                "maxAutoWriteBytes",
                "maxAutoWriteFiles",
                "maxAutoWriteLines",
                "maxCostUsd",
                "maxDurationMinutes",
                "maxFileWriteBytes",
                "maxSteps",
                "maxTokens",
                "maxWritesPerTurn"
            ],
            budget.EnumerateObject().Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task LineThreshold_ExactlyThreeHundredAutoWritten_ThreeHundredAndOneRequiresApproval()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", CreateArgs("exact.txt", 300)))
            .Then(ToolCallTurn("c2", "create_file", CreateArgs("over.txt", 1)))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("over.txt", Path.GetFileName(request.Scope.PathScope));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "exact.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "over.txt")));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.AutoApproved);
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.Approved);
    }

    [Fact]
    public async Task ByteThreshold_ExactBytesAutoWritten_OneMoreByteRequiresApproval()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteBytes: 3));
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", """{"path":"abc.txt","content":"abc"}"""))
            .Then(ToolCallTurn("c2", "create_file", """{"path":"d.txt","content":"d"}"""))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("d.txt", Path.GetFileName(request.Scope.PathScope));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "abc.txt")));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "d.txt")));
    }

    [Fact]
    public async Task ZeroThreshold_EmptyContentWriteRequiresApproval_AndSamePathSecondWriteIsNotExempted()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));
        var target = Path.Combine(harness.Workspace, "empty.txt");
        await File.WriteAllTextAsync(target, string.Empty);

        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"empty.txt","content":"","mode":"overwrite"}"""))
            .Then(ToolCallTurn("c2", "write_file", """{"path":"empty.txt","content":"","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());

        var first = Assert.Single(await WaitForPendingAsync(harness.Approvals, pendingRun, 1));
        await harness.Approvals.DecideAsync(first.ApprovalId, ApprovalDecision.Approved);

        // 阈值 0：同工具 + 同操作 + 同路径的第二次写入也不得自动豁免，必须再挂起一次。
        var second = Assert.Single(await WaitForPendingAsync(harness.Approvals, pendingRun, 1));
        Assert.NotEqual(first.ApprovalId, second.ApprovalId);
        await harness.Approvals.DecideAsync(second.ApprovalId, ApprovalDecision.Approved);

        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(target));

        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal(ApprovalDecision.Approved, record.Decision));
        Assert.DoesNotContain(records, record => record.Decision == ApprovalDecision.Exempted);

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(2, invocations.Count);
        Assert.All(invocations, invocation => Assert.Equal(ApprovalDecision.Approved, invocation.Decision));
    }

    [Fact]
    public async Task ZeroThreshold_BatchPromptsEveryWrite_AndNoneIsExempted()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "create_file", """{"path":"x.txt","content":"x"}"""),
                ("c2", "create_file", """{"path":"y.txt","content":"y"}""")))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 2);

        Assert.Equal(
            new[] { "x.txt", "y.txt" },
            approvals
                .Select(item => Path.GetFileName(item.Scope.PathScope))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());

        var events = await harness.Store.ListEventsAsync("s-1");
        var batchEvent = Assert.Single(events, item => item.Type == EventType.ApprovalBatchRequested);
        using (var payload = JsonDocument.Parse(batchEvent.PayloadJson))
        {
            Assert.Equal(2, payload.RootElement.GetProperty("count").GetInt32());
        }

        foreach (var item in approvals)
        {
            await harness.Approvals.DecideAsync(item.ApprovalId, ApprovalDecision.Approved);
        }

        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "x.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "y.txt")));
        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal(ApprovalDecision.Approved, record.Decision));
    }

    [Fact]
    public async Task ZeroThreshold_DeniedWrite_DoesNotWriteAndProducesNoToolInvocation()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));
        var target = Path.Combine(harness.Workspace, "denied.txt");
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", """{"path":"denied.txt","content":"x"}"""))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);
        await harness.Approvals.DecideAsync(Assert.Single(approvals).ApprovalId, ApprovalDecision.Denied);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.False(File.Exists(target));
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));
        var record = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Denied, record.Decision);
    }

    [Fact]
    public async Task MidRunSave_OnlyAffectsNextRun_AndBothBudgetsRecordTheirSnapshot()
    {
        var source = new MutableThresholdSource();
        using var harness = await Harness.CreateAsync(source: source);

        var firstTurn = Enumerable.Range(1, 5)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"f{index}.txt", 1)))
            .ToArray();

        harness.Model
            .Then(MultiToolCallTurn(firstTurn))
            .Then(_ =>
            {
                // 运行中“保存”新阈值：当前 Run 必须继续用入口快照。
                source.Current = new WriteApprovalThresholds(0, 300, 2097152);
                return MultiToolCallTurn(("c6", "create_file", CreateArgs("f6.txt", 1)));
            })
            .Then(TextTurn("done"))
            .Then(ToolCallTurn("c7", "create_file", CreateArgs("g.txt", 1)))
            .Then(TextTurn("done again"));

        var first = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, first.Status);
        for (var index = 1; index <= 6; index++)
        {
            Assert.True(File.Exists(Path.Combine(harness.Workspace, $"f{index}.txt")), $"f{index}.txt 应自动落盘");
        }

        Assert.Empty(await harness.Store.ListApprovalsAsync(first.Id));

        var secondPending = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, secondPending, 1);
        await harness.Approvals.DecideAsync(Assert.Single(approvals).ApprovalId, ApprovalDecision.Approved);
        var second = await secondPending;

        Assert.Equal(RunStatus.Completed, second.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "g.txt")));

        var firstStarted = await SingleRunStartedAsync(harness, first.Id);
        using (var payload = JsonDocument.Parse(firstStarted.PayloadJson))
        {
            Assert.Equal(10, payload.RootElement.GetProperty("budget").GetProperty("maxAutoWriteFiles").GetInt32());
        }

        var secondStarted = await SingleRunStartedAsync(harness, second.Id);
        using (var payload = JsonDocument.Parse(secondStarted.PayloadJson))
        {
            Assert.Equal(0, payload.RootElement.GetProperty("budget").GetProperty("maxAutoWriteFiles").GetInt32());
        }

        // 契约 8：拒绝不产生 ToolInvocation 的既有语义不变（本次用例只写一条批准记录）。
        var record = Assert.Single(await harness.Store.ListApprovalsAsync(second.Id));
        Assert.Equal(ApprovalDecision.Approved, record.Decision);
    }

    private static async Task<AgentEvent> SingleRunStartedAsync(Harness harness, string runId)
    {
        var events = await harness.Store.ListEventsAsync("s-1");
        return Assert.Single(events, item => item.Type == EventType.RunStarted && item.RunId == runId);
    }

    private static string CreateArgs(string path, int lines)
        => JsonSerializer.Serialize(new { path, content = ContentLines(lines) });

    private static string ContentLines(int count)
        => string.Join("\n", Enumerable.Range(1, count).Select(index => $"line-{index}"));

    private static async Task<List<ApprovalRequest>> WaitForPendingAsync(
        ApprovalService approvals,
        Task<Run> runTask,
        int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            if (approvals.Pending.Count >= count)
            {
                return approvals.Pending.ToList();
            }

            if (runTask.IsCompleted)
            {
                break;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException(
            $"审批未在预期时间内挂起 {count} 项（运行已结束：{runTask.IsCompleted}，当前挂起 {approvals.Pending.Count} 项）");
    }

    private static LoopRequest Request()
        => new("s-1", "fake", "生成文件", SystemPrompt: "sys");

    private static ModelEvent[] TextTurn(string text)
        =>
        [
            new ModelTextDelta(text),
            new ModelUsage(5, 2),
            new ModelCompleted(ModelFinishReason.Stop)
        ];

    private static ModelEvent[] ToolCallTurn(string id, string name, string arguments)
        => MultiToolCallTurn((id, name, arguments));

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

    private sealed class MutableThresholdSource : IWriteApprovalThresholdSource
    {
        public WriteApprovalThresholds Current { get; set; } = WriteApprovalThresholds.Default;

        public WriteApprovalThresholds GetCurrent() => Current;
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<Func<ModelRequest, ModelEvent[]>> _scripts = new();

        public ScriptedModelClient Then(params ModelEvent[] events)
        {
            _scripts.Enqueue(_ => events);
            return this;
        }

        public ScriptedModelClient Then(Func<ModelRequest, ModelEvent[]> script)
        {
            _scripts.Enqueue(script);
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

        public static async Task<Harness> CreateAsync(
            LoopOptions? options = null,
            IWriteApprovalThresholdSource? source = null,
            TimeSpan? approvalTimeout = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-write-threshold", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var storeOptions = new StoreOptions(root);
            var store = new SqliteAgentStore(storeOptions);
            await store.InitializeAsync();
            var artifacts = new SqliteArtifactStore(storeOptions);

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "写入阈值测试", workspace, now, now));

            var model = new ScriptedModelClient();
            var approvals = new ApprovalService(
                store,
                new ApprovalOptions(approvalTimeout ?? TimeSpan.FromSeconds(30)));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: artifacts,
                options: options ?? new LoopOptions(),
                writeThresholdSource: source);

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
