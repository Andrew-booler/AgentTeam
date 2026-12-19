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
/// P1-12 回放与恢复：启动恢复入口只执行一次、未完成运行标记为中断、已完成运行不重复处理、
/// 续跑写 ParentRunId、条目级回放作为唯一时间线来源。
/// </summary>
public sealed class RecoveryReplayTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-recovery-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;

    public RecoveryReplayTests()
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
    public async Task StartupRecovery_MarksUnfinishedRuns_AndRunsOnlyOnce()
    {
        var session = await CreateSessionAsync();

        var idle = await CreateRunAsync(session, "r-idle", RunStatus.Idle, steps: 0);
        var planning = await CreateRunAsync(session, "r-planning", RunStatus.Planning, steps: 2);
        var approving = await CreateRunAsync(session, "r-approving", RunStatus.Approving, steps: 1);
        var acting = await CreateRunAsync(session, "r-acting", RunStatus.Acting, steps: 3);
        var completed = await CreateRunAsync(session, "r-completed", RunStatus.Completed, steps: 4, endedAt: DateTimeOffset.UtcNow);
        var failed = await CreateRunAsync(session, "r-failed", RunStatus.Failed, steps: 1, endedAt: DateTimeOffset.UtcNow);

        var startup = new RunStartupRecovery(_store);
        var recovered = await startup.RunAsync();

        // 启动恢复确实被调用，并覆盖全部非终态。
        Assert.True(startup.HasRun);
        Assert.Equal(4, recovered.Count);
        Assert.Equal(
            new[] { idle.Id, planning.Id, approving.Id, acting.Id }.OrderBy(id => id, StringComparer.Ordinal),
            recovered.Select(run => run.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(4, startup.Recovered.Count);

        foreach (var run in recovered)
        {
            var stored = await _store.GetRunAsync(run.Id);
            Assert.NotNull(stored);
            Assert.Equal(RunStatus.Interrupted, stored!.Status);
            Assert.Equal(StopReason.Interrupted, stored.StopReason);
            Assert.NotNull(stored.EndedAt);
        }

        // 事件侧：每个中断运行恰好一条 recovered=true 的 RunFinished。
        var events = await _store.ListEventsAsync(session.Id);
        var recoveredEvents = events
            .Where(item => item.Type == EventType.RunFinished && item.PayloadJson.Contains("\"recovered\":true", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(4, recoveredEvents.Length);
        Assert.Equal(4, recoveredEvents.Select(item => item.RunId).Distinct().Count());

        // 条目侧：中断注记进入回放，事件与条目描述同一次中断。
        foreach (var run in recovered)
        {
            var items = await _store.ListItemsAsync(run.Id);
            var note = Assert.Single(items);
            Assert.Equal(ItemKind.SystemNote, note.Kind);

            using var noteDocument = JsonDocument.Parse(note.PayloadJson);
            Assert.Contains("中断", noteDocument.RootElement.GetProperty("text").GetString());
            Assert.True(noteDocument.RootElement.GetProperty("recovered").GetBoolean());
        }

        // 已完成 / 失败运行不被改写，也不产生恢复事件。
        Assert.Equal(RunStatus.Completed, (await _store.GetRunAsync(completed.Id))!.Status);
        Assert.Equal(RunStatus.Failed, (await _store.GetRunAsync(failed.Id))!.Status);
        Assert.DoesNotContain(events, item => item.RunId == completed.Id || item.RunId == failed.Id);

        // 避免重复执行：同一实例再次调用不扫描、不写事件。
        var second = await startup.RunAsync();
        Assert.Empty(second);
        Assert.Equal(events.Count, (await _store.ListEventsAsync(session.Id)).Count);
    }

    [Fact]
    public async Task StartupRecovery_OnRestart_DoesNotRecoverCompletedRunsAgain()
    {
        var session = await CreateSessionAsync();
        var endedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var completed = await CreateRunAsync(session, "r-done", RunStatus.Completed, steps: 2, endedAt: endedAt);

        var restarted = new RunStartupRecovery(_store);
        var recovered = await restarted.RunAsync();

        Assert.Empty(recovered);
        Assert.True(restarted.HasRun);

        var stored = await _store.GetRunAsync(completed.Id);
        Assert.Equal(RunStatus.Completed, stored!.Status);
        Assert.Equal(StopReason.Completed, stored.StopReason);
        Assert.Equal(endedAt, stored.EndedAt);
        Assert.Empty(await _store.ListItemsAsync(completed.Id));
        Assert.Empty(await _store.ListEventsAsync(session.Id));
    }

    [Fact]
    public async Task Continuation_RecordsParentRunId_InRunStartedEvent_AndReplay()
    {
        var session = await CreateSessionAsync();
        var parent = await CreateRunAsync(session, "r-parent", RunStatus.Planning, steps: 2);

        var recovered = await new RunStartupRecovery(_store).RunAsync();
        Assert.Equal(parent.Id, Assert.Single(recovered).Id);

        var loop = CreateLoop();
        var continuation = await loop.RunAsync(new LoopRequest(
            session.Id,
            "stub",
            "继续上次的任务",
            SystemPrompt: "sys",
            ParentRunId: parent.Id));

        // 新运行记录父运行，旧运行保持 Interrupted 不被复活。
        Assert.Equal(RunStatus.Completed, continuation.Status);
        Assert.Equal(parent.Id, continuation.ParentRunId);
        Assert.Equal(parent.Id, (await _store.GetRunAsync(continuation.Id))!.ParentRunId);
        Assert.Equal(RunStatus.Interrupted, (await _store.GetRunAsync(parent.Id))!.Status);

        // 续跑事件来源一致：RunStarted 载荷里的 parentRunId 与运行行相同。
        var started = Assert.Single(
            await _store.ListEventsAsync(session.Id),
            item => item.Type == EventType.RunStarted && item.RunId == continuation.Id);
        using var payload = JsonDocument.Parse(started.PayloadJson);
        Assert.Equal(parent.Id, payload.RootElement.GetProperty("parentRunId").GetString());

        // 回放来源统一：运行行 + 条目，续跑排在父运行之后且带父链接。
        var replays = await new RunReplayService(_store).LoadSessionAsync(session.Id);
        Assert.Equal(2, replays.Count);
        Assert.Equal(parent.Id, replays[0].RunId);
        Assert.False(replays[0].IsContinuation);
        Assert.Equal(RunStatus.Interrupted, replays[0].Run.Status);

        var continued = replays[1];
        Assert.Equal(continuation.Id, continued.RunId);
        Assert.True(continued.IsContinuation);
        Assert.Equal(parent.Id, continued.ParentRunId);
        Assert.Equal(
            (await _store.ListItemsAsync(continuation.Id)).OrderBy(item => item.Seq).Select(item => item.Id),
            continued.Items.Select(item => item.Id));

        // 中断注记通过条目回放可见，不依赖事件载荷。
        Assert.Contains(replays[0].Items, item => item.Kind == ItemKind.SystemNote);
    }

    [Fact]
    public async Task Replay_UsesItemsOnly_WhenRunHasNoEvents()
    {
        var session = await CreateSessionAsync();
        var run = await CreateRunAsync(session, "r-items", RunStatus.Completed, steps: 1, endedAt: DateTimeOffset.UtcNow);

        await _store.AppendItemAsync(NewItem(run, 2, ItemKind.AssistantMessage, "assistant", """{"text":"第二步"}"""));
        await _store.AppendItemAsync(NewItem(run, 1, ItemKind.UserMessage, "user", """{"text":"第一步"}"""));

        Assert.Empty(await _store.ListEventsAsync(session.Id));

        var replay = await new RunReplayService(_store).LoadRunAsync(run.Id);

        Assert.NotNull(replay);
        Assert.Equal(new long[] { 1, 2 }, replay!.Items.Select(item => item.Seq));
        Assert.Equal("第一步", ExtractText(replay.Items[0].PayloadJson));
        Assert.Equal("第二步", ExtractText(replay.Items[1].PayloadJson));
    }

    [Fact]
    public async Task ConcurrentRecovery_TwoStores_RecoversEachRunOnce()
    {
        var session = await CreateSessionAsync();
        var runs = new List<Run>();
        for (var index = 0; index < 6; index++)
        {
            runs.Add(await CreateRunAsync(session, $"r-race-{index}", RunStatus.Planning, steps: index));
        }

        // 两个独立连接模拟两个进程同时启动。
        var otherStore = new SqliteAgentStore(new StoreOptions(_root));
        await otherStore.InitializeAsync();

        var results = await Task.WhenAll(
            new RunStartupRecovery(_store).RunAsync(),
            new RunStartupRecovery(otherStore).RunAsync());

        // 只恢复一次：合计等于候选数，且恰有一侧 recovered=0；没有 UNIQUE 冲突异常。
        Assert.Equal(runs.Count, results.Sum(result => result.Count));
        Assert.Equal(1, results.Count(result => result.Count == 0));

        var events = await _store.ListEventsAsync(session.Id);
        foreach (var run in runs)
        {
            Assert.Equal(RunStatus.Interrupted, (await _store.GetRunAsync(run.Id))!.Status);
            Assert.Single(events, item => item.Type == EventType.RunFinished && item.RunId == run.Id);
            Assert.Equal(ItemKind.SystemNote, Assert.Single(await _store.ListItemsAsync(run.Id)).Kind);
        }
    }

    [Fact]
    public async Task StartupRecovery_ConcurrentCalls_ScanOnce()
    {
        var session = await CreateSessionAsync();
        var run = await CreateRunAsync(session, "r-once", RunStatus.Planning, steps: 1);

        var startup = new RunStartupRecovery(_store);
        Assert.False(startup.HasRun);

        var first = startup.RunAsync();

        // 进入即置位：第二个并发调用不会再次扫描存储。
        Assert.True(startup.HasRun);
        Assert.Empty(await startup.RunAsync());

        var recovered = await first;
        Assert.Equal(run.Id, Assert.Single(recovered).Id);
        Assert.Single(await _store.ListItemsAsync(run.Id));
        Assert.Empty(await startup.RunAsync());
    }

    [Fact]
    public async Task LatestRun_FollowsReplayOrder_WhenStartTimesTie()
    {
        var session = await CreateSessionAsync();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await CreateRunAsync(session, "run-a", RunStatus.Completed, steps: 1, endedAt: startedAt, startedAt: startedAt);
        await CreateRunAsync(session, "run-b", RunStatus.Interrupted, steps: 2, endedAt: startedAt, startedAt: startedAt);

        var service = new RunReplayService(_store);
        var latest = await service.FindLatestRunAsync(session.Id);
        var replays = await service.LoadSessionAsync(session.Id);

        // 界面兜底的“最近一次运行”与回放同序：同刻按 Id 排序。
        Assert.Equal("run-b", latest!.Id);
        Assert.Equal(latest.Id, replays[^1].RunId);
    }

    private static string ExtractText(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.GetProperty("text").GetString() ?? string.Empty;
    }

    private async Task<Session> CreateSessionAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new Session(
            Guid.NewGuid().ToString("N"),
            "恢复测试",
            Path.Combine(_root, "workspace"),
            now,
            now);
        Directory.CreateDirectory(session.WorkspaceRoot);
        await _store.CreateSessionAsync(session);
        return session;
    }

    private async Task<Run> CreateRunAsync(
        Session session,
        string runId,
        RunStatus status,
        int steps,
        DateTimeOffset? endedAt = null,
        DateTimeOffset? startedAt = null)
    {
        var run = new Run(
            runId,
            session.Id,
            status,
            startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-1),
            endedAt,
            status == RunStatus.Completed ? StopReason.Completed : StopReason.None,
            steps,
            10,
            5,
            0m);
        await _store.CreateRunAsync(run);
        return run;
    }

    private static Item NewItem(Run run, long seq, ItemKind kind, string role, string payloadJson)
        => new(
            Guid.NewGuid().ToString("N"),
            run.Id,
            seq,
            kind,
            role,
            payloadJson,
            TokenEstimate: 4,
            AgentId: run.AgentId,
            CreatedAt: DateTimeOffset.UtcNow);

    private AgentLoop CreateLoop()
    {
        return new AgentLoop(
            new OneShotModel(),
            new ToolRegistry([]),
            _store,
            new ApprovalService(_store, new ApprovalOptions(TimeSpan.FromSeconds(5))));
    }

    /// <summary>一次只回一句文本的替身模型：续跑用例只验证父链接与回放，不涉及工具。</summary>
    private sealed class OneShotModel : IModelClient
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ModelTextDelta("续跑完成");
            yield return new ModelUsage(5, 2);
            yield return new ModelCompleted(ModelFinishReason.Stop);
            await Task.CompletedTask;
        }
    }
}
