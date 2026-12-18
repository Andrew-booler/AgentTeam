using System.Runtime.CompilerServices;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>先写后审：阈值边界、变更集、撤回与快照清理。</summary>
public sealed class ChangeSetTests
{
    [Fact]
    public async Task AutoWriteThreshold_ExactlyAtLimit_AutoWritesWithoutApproval()
    {
        // 两次追加各 1 行、各 1 字节：文件 2、行 2、字节 2，恰好等于阈值。
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteFiles: 2, MaxAutoWriteLines: 2, MaxAutoWriteBytes: 2));
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "write_file", """{"path":"a.txt","content":"1","mode":"append"}"""),
                ("c2", "write_file", """{"path":"b.txt","content":"2","mode":"append"}""")))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "a.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "b.txt")));
        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Empty(harness.Approvals.Pending);

        var changeSet = Assert.IsType<ChangeSet>(await harness.Store.GetChangeSetAsync(run.Id));
        Assert.Equal(2, changeSet.FileCount);
    }

    [Theory]
    [InlineData(1, 10, 1024L)]
    [InlineData(10, 1, 1024L)]
    [InlineData(10, 10, 1L)]
    public async Task AutoWriteThreshold_ExceedingAnyDimension_RequestsApproval(
        int maxFiles,
        int maxLines,
        long maxBytes)
    {
        // 第二次写入使某一维超过阈值，退回事前审批；第一次仍在阈值内直接落盘。
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteFiles: maxFiles, MaxAutoWriteLines: maxLines, MaxAutoWriteBytes: maxBytes));
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "write_file", """{"path":"a.txt","content":"1","mode":"append"}"""),
                ("c2", "write_file", """{"path":"b.txt","content":"2","mode":"append"}""")))
            .Then(TextTurn("done"));

        var pending = harness.Loop.RunAsync(Request());
        var approvals = await WaitForPendingAsync(harness.Approvals, 1);
        await harness.Approvals.DecideAsync(approvals[0].ApprovalId, ApprovalDecision.Approved);
        var run = await pending;

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "a.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "b.txt")));

        var record = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Approved, record.Decision);
    }

    [Fact]
    public async Task SmallBatch_AutoWrites_CreatesChangeSetWithFilesAndEvents()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(MultiToolCallTurn(
                ("c1", "create_file", """{"path":"one.txt","content":"hello"}"""),
                ("c2", "create_file", """{"path":"two.txt","content":"world"}""")))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());

        Assert.Equal(RunStatus.Completed, run.Status);
        var changeSet = Assert.IsType<ChangeSet>(await harness.Store.GetChangeSetAsync(run.Id));
        Assert.Equal(ChangeSetStatus.PendingReview, changeSet.Status);
        Assert.Equal(2, changeSet.FileCount);

        var files = await harness.Store.ListChangeSetFilesAsync(changeSet.Id);
        Assert.Equal(2, files.Count);
        Assert.All(files, file => Assert.False(file.ExistedBefore));
        Assert.All(files, file => Assert.Equal(WriteOperation.Create, file.Operation));

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Single(events, item => item.Type == EventType.ChangeSetCreated);
        Assert.Equal(2, events.Count(item => item.Type == EventType.SnapshotRecorded));
        Assert.Equal(2, events.Count(item => item.Type == EventType.WriteApplied));
    }

    [Fact]
    public async Task Withdraw_CreatedFile_DeletesIt()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model
            .Then(ToolCallTurn("c1", "create_file", """{"path":"new.txt","content":"hi"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());
        var target = Path.Combine(harness.Workspace, "new.txt");
        Assert.True(File.Exists(target));

        var result = await harness.ChangeSets.WithdrawAsync(run.Id);

        Assert.True(result.AllRestored);
        var file = Assert.Single(result.Files);
        Assert.Equal("deleted", file.Outcome);
        Assert.False(File.Exists(target));
        Assert.Equal(ChangeSetStatus.Withdrawn, (await harness.Store.GetChangeSetAsync(run.Id))!.Status);
    }

    [Fact]
    public async Task Withdraw_ModifiedFile_RestoresOriginalContent()
    {
        using var harness = await Harness.CreateAsync();
        var target = Path.Combine(harness.Workspace, "notes.txt");
        await File.WriteAllTextAsync(target, "original\n");

        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"notes.txt","content":"changed\n","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());
        Assert.Equal("changed\n", await File.ReadAllTextAsync(target));

        var result = await harness.ChangeSets.WithdrawAsync(run.Id);

        Assert.True(result.AllRestored);
        Assert.Equal("restored", Assert.Single(result.Files).Outcome);
        Assert.Equal("original\n", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Withdraw_ExternalModification_ReportsConflict_AndKeepsExternalContent()
    {
        using var harness = await Harness.CreateAsync();
        var target = Path.Combine(harness.Workspace, "shared.txt");
        await File.WriteAllTextAsync(target, "before\n");

        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"shared.txt","content":"agent\n","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());
        await File.WriteAllTextAsync(target, "human\n");

        var result = await harness.ChangeSets.WithdrawAsync(run.Id);

        Assert.False(result.AllRestored);
        var file = Assert.Single(result.Files);
        Assert.Equal("conflict", file.Outcome);
        Assert.Contains("外部修改", file.Reason ?? string.Empty);
        Assert.Equal("human\n", await File.ReadAllTextAsync(target));
        Assert.Equal(
            ChangeSetStatus.PartiallyWithdrawn,
            (await harness.Store.GetChangeSetAsync(run.Id))!.Status);
    }

    [Fact]
    public async Task DeleteSession_RemovesSnapshotFilesAndChangeSetRows()
    {
        using var harness = await Harness.CreateAsync();
        var target = Path.Combine(harness.Workspace, "kept.txt");
        await File.WriteAllTextAsync(target, "before\n");

        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"kept.txt","content":"after\n","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());
        var changeSet = Assert.IsType<ChangeSet>(await harness.Store.GetChangeSetAsync(run.Id));
        var file = Assert.Single(await harness.Store.ListChangeSetFilesAsync(changeSet.Id));
        Assert.NotNull(file.SnapshotRef);

        var snapshotPath = Path.Combine(harness.Root, "artifacts", $"{file.SnapshotRef}.bin");
        Assert.True(File.Exists(snapshotPath));

        await harness.Store.DeleteSessionAsync("s-1");

        Assert.False(File.Exists(snapshotPath));
        Assert.Null(await harness.Store.GetChangeSetAsync(run.Id));
        Assert.Empty(await harness.Store.ListChangeSetFilesAsync(changeSet.Id));
    }

    [Fact]
    public async Task ChangeSetEvents_CoverWriteReviewAndWithdraw()
    {
        using var harness = await Harness.CreateAsync();
        var target = Path.Combine(harness.Workspace, "audit.txt");
        await File.WriteAllTextAsync(target, "v1\n");

        harness.Model
            .Then(ToolCallTurn("c1", "write_file", """{"path":"audit.txt","content":"v2\n","mode":"overwrite"}"""))
            .Then(TextTurn("done"));

        var run = await harness.Loop.RunAsync(Request());
        await harness.ChangeSets.ReviewAsync(run.Id, "看起来没问题");
        await harness.ChangeSets.WithdrawAsync(run.Id);

        var events = await harness.Store.ListEventsAsync("s-1");
        var types = events.Select(item => item.Type).ToHashSet();

        Assert.Contains(EventType.ChangeSetCreated, types);
        Assert.Contains(EventType.SnapshotRecorded, types);
        Assert.Contains(EventType.WriteApplied, types);
        Assert.Contains(EventType.ReviewRecorded, types);
        Assert.Contains(EventType.WithdrawRequested, types);
        Assert.Contains(EventType.WithdrawResult, types);

        var seqs = events.Select(item => item.Seq).ToArray();
        Assert.Equal(seqs.OrderBy(seq => seq), seqs);
        Assert.Equal("v1\n", await File.ReadAllTextAsync(target));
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
        => new("s-1", "fake", "执行写入", SystemPrompt: "sys");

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
            AgentLoop loop)
        {
            Root = root;
            Workspace = workspace;
            Store = store;
            Approvals = approvals;
            Model = model;
            Loop = loop;
            ChangeSets = new ChangeSetService(
                store,
                new SqliteArtifactStore(new StoreOptions(root)));
        }

        public string Root { get; }

        public string Workspace { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Approvals { get; }

        public ScriptedModelClient Model { get; }

        public AgentLoop Loop { get; }

        public ChangeSetService ChangeSets { get; }

        public static async Task<Harness> CreateAsync(LoopOptions? options = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-changeset", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var storeOptions = new StoreOptions(root);
            var store = new SqliteAgentStore(storeOptions);
            await store.InitializeAsync();
            var artifacts = new SqliteArtifactStore(storeOptions);

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "变更集测试", workspace, now, now));

            var model = new ScriptedModelClient();
            var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromSeconds(30)));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: artifacts,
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
