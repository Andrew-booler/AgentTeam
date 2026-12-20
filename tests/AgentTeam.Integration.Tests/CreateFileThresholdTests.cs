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
/// O7 口径 A 的验收测试：新建文件（create_file）计入单次运行（Run）的 10 文件 / 300 行 / 2MB 累计阈值。
/// 预期只来自 docs/需求说明.md（R17、§8 第 3 条、§9 O7）与
/// docs/reviews/2026-12-21-create-file-approval.md（AC1–AC10），不读实现推导。
/// 不覆盖被否方案 A2（该轮全部写入同面板）与 B（新建不计入累计）。
/// </summary>
public sealed class CreateFileThresholdTests
{
    // AC1 / A-3：阈值内的新建自动落盘，不产生审批行，调用决策为 AutoApproved 且无 ApprovalId，
    // 变更集记录 Create。
    [Fact]
    public async Task CreateFile_WithinThreshold_AutoWrites_WithCreateChangeSetAndNoApproval()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "create_file", """{"path":"a.txt","content":"alpha"}"""),
                ("c2", "create_file", """{"path":"b.txt","content":"beta"}"""),
                ("c3", "create_file", """{"path":"c.txt","content":"gamma"}""")))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
        {
            Assert.True(File.Exists(Path.Combine(harness.Workspace, name)), $"{name} 应在阈值内自动落盘");
        }

        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Empty(harness.Approvals.Pending);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.DoesNotContain(
            events,
            item => item.Type is EventType.ApprovalRequested or EventType.ApprovalBatchRequested);
        Assert.Equal(3, events.Count(item => item.Type == EventType.ToolStarted));
        Assert.Equal(3, events.Count(item => item.Type == EventType.ToolFinished));

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(3, invocations.Count);
        Assert.All(invocations, invocation =>
        {
            Assert.Equal(ApprovalDecision.AutoApproved, invocation.Decision);
            Assert.Null(invocation.ApprovalId);
        });

        var changeSet = Assert.IsType<ChangeSet>(await harness.Store.GetChangeSetAsync(run.Id));
        Assert.Equal(3, changeSet.FileCount);

        var files = await harness.Store.ListChangeSetFilesAsync(changeSet.Id);
        Assert.Equal(3, files.Count);
        Assert.All(files, file =>
        {
            Assert.Equal(WriteOperation.Create, file.Operation);
            Assert.False(file.ExistedBefore);
        });
    }

    // AC9 / AC6（批准侧）：单个新建自身越过 300 行阈值时只产生 1 项候选，走单项确认而不是批量；
    // 批准后落盘，调用决策为 Approved 并关联 ApprovalId。
    [Fact]
    public async Task CreateFile_SingleItemOverLineThreshold_Approved_WritesOnce()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", CreateArgs("big.txt", 400)))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("big.txt", Path.GetFileName(request.Scope.PathScope));
        Assert.Equal("create", request.Scope.Operation);

        var batchCounts = await BatchCountsAsync(harness);
        Assert.All(batchCounts, count => Assert.Equal(1, count));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(harness.Approvals.Pending);

        var content = await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "big.txt"));
        Assert.Equal(400, content.Split('\n').Length);

        var record = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Approved, record.Decision);

        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Approved, invocation.Decision);
        Assert.Equal(record.Id, invocation.ApprovalId);
    }

    // AC6（拒绝侧）/ R-2：拒绝越阈值的单个新建 → 不落盘，且不产生 ToolInvocation。
    [Fact]
    public async Task CreateFile_SingleItemOverLineThreshold_Denied_NoWriteAndNoInvocation()
    {
        using var harness = await Harness.CreateAsync();
        var target = Path.Combine(harness.Workspace, "rejected.txt");
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", CreateArgs("rejected.txt", 400)))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);
        await harness.Approvals.DecideAsync(Assert.Single(approvals).ApprovalId, ApprovalDecision.Denied);
        var run = await pendingRun;

        Assert.False(File.Exists(target));
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));

        var record = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Denied, record.Decision);

        var changeSet = await harness.Store.GetChangeSetAsync(run.Id);
        Assert.True(changeSet is null || changeSet.FileCount == 0);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.DoesNotContain(events, item => item.Type == EventType.ToolStarted);
    }

    // AC6（超时侧）/ R21：审批超时按拒绝处理 → 不落盘，且不产生 ToolInvocation。
    [Fact]
    public async Task CreateFile_SingleItemOverLineThreshold_TimedOut_NoWriteAndNoInvocation()
    {
        using var harness = await Harness.CreateAsync(approvalTimeout: TimeSpan.FromMilliseconds(100));
        var target = Path.Combine(harness.Workspace, "timeout.txt");
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", CreateArgs("timeout.txt", 400)))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.False(File.Exists(target));
        Assert.Empty(harness.Approvals.Pending);
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));

        var record = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.TimedOut, record.Decision);
    }

    // AC2 + AC5 + AC6 + AC7：默认单轮工具调用上限 8 时，同一 Run 两轮各新建 6 个（共 12 个）：
    // 前 10 个自动落盘，第 11、12 个进入同一汇总确认面板且 count=2；逐项取消一项只写另一项；
    // 整体撤回后该 Run 内新建的文件全部被删除。
    [Fact]
    public async Task CreateFiles_CrossTurn_OverFileThreshold_OneBatchPerItemCancelThenWithdraw()
    {
        using var harness = await Harness.CreateAsync();
        var firstTurn = Enumerable.Range(1, 6)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"f{index:00}.txt", 1)))
            .ToArray();
        var secondTurn = Enumerable.Range(7, 6)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"f{index:00}.txt", 1)))
            .ToArray();

        harness.Model
            .Then(MultiToolCallTurn(firstTurn))
            .Then(MultiToolCallTurn(secondTurn))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 2);

        // 面板只列越阈值项：第 11、12 个；阈值内自动写入的 10 个不在面板里（AC5）。
        Assert.Equal(
            new[] { "f11.txt", "f12.txt" },
            approvals
                .Select(item => Path.GetFileName(item.Scope.PathScope))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());

        // 批量请求先于同轮阈值内写入落库与执行，这里按期限等待状态稳定；断言口径不变。
        var batchEvent = await WaitForEventAsync(harness, EventType.ApprovalBatchRequested);
        using (var payload = JsonDocument.Parse(batchEvent.PayloadJson))
        {
            Assert.Equal(2, payload.RootElement.GetProperty("count").GetInt32());
        }

        await WaitUntilAsync(
            () => Enumerable.Range(1, 10).All(index =>
                File.Exists(Path.Combine(harness.Workspace, $"f{index:00}.txt"))),
            "同轮阈值内的 f01–f10 未在期限内自动落盘");

        Assert.False(File.Exists(Path.Combine(harness.Workspace, "f11.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "f12.txt")));

        var canceled = approvals.Single(item => Path.GetFileName(item.Scope.PathScope) == "f11.txt");
        await harness.Approvals.DecideAsync(canceled.ApprovalId, ApprovalDecision.Denied);
        foreach (var item in approvals.Where(item => item.ApprovalId != canceled.ApprovalId))
        {
            await harness.Approvals.DecideAsync(item.ApprovalId, ApprovalDecision.Approved);
        }

        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(harness.Approvals.Pending);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "f11.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "f12.txt")));

        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, records.Count);
        Assert.Single(records, record => record.Decision == ApprovalDecision.Denied);
        Assert.Single(records, record => record.Decision == ApprovalDecision.Approved);

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(11, invocations.Count);
        Assert.Equal(
            10,
            invocations.Count(item => item.Decision == ApprovalDecision.AutoApproved && item.ApprovalId is null));
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.Approved);

        // AC7：整体撤回，阈值内自动创建与已批准创建的文件全部删除。
        var withdrawal = await harness.ChangeSets.WithdrawAsync(run.Id);

        Assert.True(withdrawal.AllRestored);
        Assert.Equal(11, withdrawal.Files.Count);
        Assert.All(withdrawal.Files, file => Assert.Equal("deleted", file.Outcome));
        for (var index = 1; index <= 12; index++)
        {
            var name = $"f{index:00}.txt";
            Assert.False(File.Exists(Path.Combine(harness.Workspace, name)), $"{name} 撤回后不应存在");
        }
    }

    // AC6（整批取消）：单轮 12 个新建（调高单轮工具调用上限以覆盖文件数维度），
    // 越过阈值的 2 项整批被取消 → 均不落盘，运行不因熔断失败。
    [Fact]
    public async Task CreateFiles_OverFileThreshold_WholeBatchCanceled_NoneWrittenAndNoBreaker()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxToolCallsPerTurn: 20));
        var calls = Enumerable.Range(1, 12)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"g{index:00}.txt", 1)))
            .ToArray();
        harness.Model
            .Then(MultiToolCallTurn(calls))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 2);

        Assert.Equal(
            new[] { "g11.txt", "g12.txt" },
            approvals
                .Select(item => Path.GetFileName(item.Scope.PathScope))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());

        foreach (var item in approvals)
        {
            await harness.Approvals.DecideAsync(item.ApprovalId, ApprovalDecision.Denied);
        }

        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(harness.Approvals.Pending);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "g11.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "g12.txt")));
        for (var index = 1; index <= 10; index++)
        {
            Assert.True(File.Exists(Path.Combine(harness.Workspace, $"g{index:00}.txt")));
        }

        Assert.Equal(10, (await harness.Store.ListInvocationsAsync(run.Id)).Count);
        var records = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal(ApprovalDecision.Denied, record.Decision));
    }

    // AC3：阈值内的新建计入后续覆盖/编辑的累计量。
    // 文件维度压到 3：2 个新建 + 1 次覆盖 = 3（等于阈值，自动）；再 1 次覆盖（第 4 个文件）越线，面板只含它。
    [Fact]
    public async Task CreateFile_WithinThreshold_CountsTowardLaterOverwriteAccumulation()
    {
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteFiles: 3, MaxAutoWriteLines: 1000));
        var target = Path.Combine(harness.Workspace, "notes.txt");
        await File.WriteAllTextAsync(target, "v1\n");

        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "create_file", CreateArgs("a.txt", 1)),
                ("c2", "create_file", CreateArgs("b.txt", 1)),
                ("c3", "write_file", """{"path":"notes.txt","content":"v2\n","mode":"overwrite"}""")))
            .Then(ToolCallTurn("c4", "write_file", """{"path":"notes.txt","content":"v3\n","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("notes.txt", Path.GetFileName(request.Scope.PathScope));
        Assert.Equal("v2\n", await File.ReadAllTextAsync(target));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal("v3\n", await File.ReadAllTextAsync(target));

        var records = await harness.Store.ListApprovalsAsync(run.Id);
        var approved = Assert.Single(records);
        Assert.Equal(ApprovalDecision.Approved, approved.Decision);

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(4, invocations.Count);
        Assert.Equal(3, invocations.Count(item => item.Decision == ApprovalDecision.AutoApproved));

        var changeSet = Assert.IsType<ChangeSet>(await harness.Store.GetChangeSetAsync(run.Id));
        var changeSetFiles = await harness.Store.ListChangeSetFilesAsync(changeSet.Id);
        Assert.Contains(
            changeSetFiles,
            file => Path.GetFileName(file.Path) == "notes.txt" && file.Operation == WriteOperation.Overwrite);
        Assert.Equal(2, changeSetFiles.Count(file => file.Operation == WriteOperation.Create));
    }

    // AC4 + AC5：行维度累计——单轮 8 个新建各 40 行，累计到第 8 项越过 300 行，面板只含第 8 项。
    [Fact]
    public async Task CreateFiles_EighthItemCrossesLineThreshold_OnlyEighthInPanel()
    {
        using var harness = await Harness.CreateAsync();
        var calls = Enumerable.Range(1, 8)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"p{index}.txt", 40)))
            .ToArray();
        harness.Model
            .Then(MultiToolCallTurn(calls))
            .Then(TextTurn("done"));

        var pendingRun = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, pendingRun, 1);

        var request = Assert.Single(approvals);
        Assert.Equal("p8.txt", Path.GetFileName(request.Scope.PathScope));
        for (var index = 1; index <= 7; index++)
        {
            Assert.True(File.Exists(Path.Combine(harness.Workspace, $"p{index}.txt")));
        }

        Assert.False(File.Exists(Path.Combine(harness.Workspace, "p8.txt")));

        await harness.Approvals.DecideAsync(request.ApprovalId, ApprovalDecision.Approved);
        var run = await pendingRun;

        Assert.Equal(RunStatus.Completed, run.Status);
        var content = await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "p8.txt"));
        Assert.Equal(40, content.Split('\n').Length);
        Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
    }

    private static string CreateArgs(string path, int lines)
        => JsonSerializer.Serialize(new { path, content = ContentLines(lines) });

    private static string ContentLines(int count)
        => string.Join("\n", Enumerable.Range(1, count).Select(index => $"line-{index}"));

    private static async Task<int[]> BatchCountsAsync(Harness harness)
    {
        var events = await harness.Store.ListEventsAsync("s-1");
        return events
            .Where(item => item.Type == EventType.ApprovalBatchRequested)
            .Select(item =>
            {
                using var payload = JsonDocument.Parse(item.PayloadJson);
                return payload.RootElement.GetProperty("count").GetInt32();
            })
            .ToArray();
    }

    private static async Task<AgentEvent> WaitForEventAsync(Harness harness, EventType type)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            var matches = (await harness.Store.ListEventsAsync("s-1"))
                .Where(item => item.Type == type)
                .ToArray();
            if (matches.Length > 0)
            {
                return Assert.Single(matches);
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"事件 {type} 未在预期时间内落库");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException(message);
    }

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
            AgentLoop loop,
            ChangeSetService changeSets)
        {
            Root = root;
            Workspace = workspace;
            Store = store;
            Approvals = approvals;
            Model = model;
            Loop = loop;
            ChangeSets = changeSets;
        }

        public string Root { get; }

        public string Workspace { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Approvals { get; }

        public ScriptedModelClient Model { get; }

        public AgentLoop Loop { get; }

        public ChangeSetService ChangeSets { get; }

        public static async Task<Harness> CreateAsync(
            LoopOptions? options = null,
            TimeSpan? approvalTimeout = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-create-threshold", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var storeOptions = new StoreOptions(root);
            var store = new SqliteAgentStore(storeOptions);
            await store.InitializeAsync();
            var artifacts = new SqliteArtifactStore(storeOptions);

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "新建文件阈值测试", workspace, now, now));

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
                options: options ?? new LoopOptions());

            return new Harness(
                root,
                workspace,
                store,
                approvals,
                model,
                loop,
                new ChangeSetService(store, artifacts));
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
