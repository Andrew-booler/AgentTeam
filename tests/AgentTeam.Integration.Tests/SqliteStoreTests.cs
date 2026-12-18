using AgentTeam.Core;
using AgentTeam.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

public sealed class SqliteStoreTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-17T10:00:00+08:00");

    [Fact]
    public async Task Initialize_IsIdempotent_AndReportsSchemaVersion()
    {
        using var context = await TestContext.CreateAsync();

        await context.Store.InitializeAsync();

        Assert.Equal(4, await context.Store.GetSchemaVersionAsync());
    }

    [Fact]
    public async Task Session_RoundTrips()
    {
        using var context = await TestContext.CreateAsync();
        var session = NewSession("s-1");

        await context.Store.CreateSessionAsync(session);

        Assert.Equal(session, await context.Store.GetSessionAsync("s-1"));
        Assert.Null(await context.Store.GetSessionAsync("missing"));
        Assert.Single(await context.Store.ListSessionsAsync());
    }

    [Fact]
    public async Task EventSequence_IsSessionScoped_AndContinuousAcrossRuns()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateSessionAsync(NewSession("s-2"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1"));
        await context.Store.CreateRunAsync(NewRun("r-2", "s-1"));
        await context.Store.CreateRunAsync(NewRun("r-3", "s-2"));

        var first = await context.Store.AppendEventAsync(NewEvent("s-1", "r-1", EventType.RunStarted));
        var second = await context.Store.AppendEventAsync(NewEvent("s-1", "r-2", EventType.RunStarted));
        var third = await context.Store.AppendEventAsync(NewEvent("s-1", "r-2", EventType.ModelRequested));
        var other = await context.Store.AppendEventAsync(NewEvent("s-2", "r-3", EventType.RunStarted));

        Assert.Equal(1L, first.Seq);
        Assert.Equal(2L, second.Seq);
        Assert.Equal(3L, third.Seq);
        Assert.Equal(1L, other.Seq);

        var session = await context.Store.GetSessionAsync("s-1");
        Assert.Equal(3L, session!.LastEventSeq);

        var all = await context.Store.ListEventsAsync("s-1");
        Assert.Equal(new long[] { 1, 2, 3 }, all.Select(e => e.Seq).ToArray());
        Assert.Equal(new[] { "r-1", "r-2", "r-2" }, all.Select(e => e.RunId).ToArray());

        var after = await context.Store.ListEventsAsync("s-1", afterSeq: 2);
        Assert.Single(after);
        Assert.Equal(3L, after[0].Seq);
    }

    [Fact]
    public async Task AppendEvent_WithoutSession_Throws()
    {
        using var context = await TestContext.CreateAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Store.AppendEventAsync(NewEvent("missing", "r-1", EventType.RunStarted)));
    }

    [Fact]
    public async Task Items_AreOrderedBySeq_AndActiveFilterExcludesCompacted()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1"));

        await context.Store.AppendItemAsync(NewItem("i-2", "r-1", seq: 2));
        await context.Store.AppendItemAsync(NewItem("i-1", "r-1", seq: 1));
        await context.Store.AppendItemAsync(
            NewItem("i-3", "r-1", seq: 3, status: ItemContextStatus.Compacted, compactedBy: "i-9"));

        var all = await context.Store.ListItemsAsync("r-1");
        var active = await context.Store.ListActiveItemsAsync("r-1");

        Assert.Equal(new[] { "i-1", "i-2", "i-3" }, all.Select(i => i.Id).ToArray());
        Assert.Equal(new[] { "i-1", "i-2" }, active.Select(i => i.Id).ToArray());
        Assert.Equal("i-9", all[2].CompactedByItemId);
    }

    [Fact]
    public async Task Approval_UpdatePersistsDecision()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1"));

        var pending = NewApproval("a-1", "r-1", ApprovalDecision.Pending);
        await context.Store.AppendApprovalAsync(pending);

        var decided = pending with { Decision = ApprovalDecision.Denied, DecidedAt = T0.AddMinutes(1) };
        await context.Store.UpdateApprovalAsync(decided);

        var stored = Assert.Single(await context.Store.ListApprovalsAsync("r-1"));
        Assert.Equal(ApprovalDecision.Denied, stored.Decision);
        Assert.Equal(decided.DecidedAt, stored.DecidedAt);
        Assert.Equal(pending.Scope, stored.Scope);
        Assert.Equal(pending.ArgumentsHash, stored.ArgumentsHash);
    }

    [Fact]
    public async Task Invocation_KeepsApprovalLinkAndOutcome()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1"));

        var invocation = new ToolInvocation(
            Id: "t-1",
            RunId: "r-1",
            ItemId: "i-1",
            ApprovalId: "a-1",
            Tool: "write_file",
            ArgumentsJson: "{\"path\":\"a.md\"}",
            Risk: ToolRisk.Write,
            Decision: ApprovalDecision.Approved,
            Outcome: ToolOutcome.Unknown,
            ErrorCode: null,
            DurationMs: 12,
            ExitCode: null,
            OutputRef: "artifact-1",
            Attempt: 2);

        await context.Store.AppendToolInvocationAsync(invocation);

        Assert.Equal(invocation, Assert.Single(await context.Store.ListInvocationsAsync("r-1")));
    }

    [Fact]
    public async Task UnfinishedRuns_OnlyReturnNonTerminalStates()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1", RunStatus.Planning));
        await context.Store.CreateRunAsync(NewRun("r-2", "s-1", RunStatus.Completed));
        await context.Store.CreateRunAsync(NewRun("r-3", "s-1", RunStatus.Interrupted));

        var unfinished = await context.Store.ListUnfinishedRunsAsync();

        Assert.Equal(new[] { "r-1" }, unfinished.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task UpdateRun_PersistsTerminalState()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        var run = NewRun("r-1", "s-1", RunStatus.Planning);
        await context.Store.CreateRunAsync(run);

        var failed = run with
        {
            Status = RunStatus.Failed,
            StopReason = StopReason.FatalError,
            EndedAt = T0.AddMinutes(2),
            Steps = 4
        };
        await context.Store.UpdateRunAsync(failed);

        Assert.Equal(failed, await context.Store.GetRunAsync("r-1"));
    }

    [Fact]
    public async Task Artifact_IsWrittenToDisk_AndReadBack()
    {
        using var context = await TestContext.CreateAsync();
        await context.Store.CreateSessionAsync(NewSession("s-1"));
        await context.Store.CreateRunAsync(NewRun("r-1", "s-1"));

        var content = System.Text.Encoding.UTF8.GetBytes("hello artifact");
        var artifact = await context.Artifacts.SaveAsync("r-1", content, preview: "hello");

        var fullPath = Path.Combine(
            context.Root,
            artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(fullPath));
        Assert.Equal(content.Length, (int)artifact.Bytes);
        Assert.Equal(64, artifact.Sha256.Length);
        Assert.Equal(content, await context.Artifacts.ReadAsync(artifact.Id));
        Assert.Equal("hello", (await context.Artifacts.GetAsync(artifact.Id))!.Preview);
        Assert.Null(await context.Artifacts.GetAsync("missing"));
    }

    [Fact]
    public async Task Artifact_UnknownId_Throws()
    {
        using var context = await TestContext.CreateAsync();

        await Assert.ThrowsAsync<FileNotFoundException>(() => context.Artifacts.ReadAsync("missing"));
    }

    private static Session NewSession(string id)
    {
        return new Session(id, $"会话 {id}", @"D:\demo", T0, T0);
    }

    private static Run NewRun(string id, string sessionId, RunStatus status = RunStatus.Planning)
    {
        return new Run(
            Id: id,
            SessionId: sessionId,
            Status: status,
            StartedAt: T0,
            EndedAt: null,
            StopReason: StopReason.None,
            Steps: 0,
            TokensIn: 0,
            TokensOut: 0,
            CostEstimate: 0m);
    }

    private static AgentEvent NewEvent(string sessionId, string runId, EventType type)
    {
        return new AgentEvent(sessionId, 0, runId, "main", type, "{}", T0);
    }

    private static Item NewItem(
        string id,
        string runId,
        long seq,
        ItemContextStatus status = ItemContextStatus.Active,
        string? compactedBy = null)
    {
        return new Item(
            Id: id,
            RunId: runId,
            Seq: seq,
            Kind: ItemKind.AssistantMessage,
            Role: "assistant",
            PayloadJson: "{\"text\":\"hi\"}",
            TokenEstimate: 2,
            AgentId: "main",
            CreatedAt: T0,
            ContextStatus: status,
            CompactedByItemId: compactedBy);
    }

    private static Approval NewApproval(string id, string runId, ApprovalDecision decision)
    {
        return new Approval(
            Id: id,
            RunId: runId,
            Tool: "write_file",
            Risk: ToolRisk.Write,
            Scope: new ApprovalScope("write_file", @"D:\demo\a.md", "overwrite"),
            ArgumentsJson: "{\"path\":\"a.md\"}",
            ArgumentsHash: "abc123",
            Decision: decision,
            RequestedAt: T0,
            DecidedAt: null);
    }

    private sealed class TestContext : IDisposable
    {
        private TestContext(string root, SqliteAgentStore store, SqliteArtifactStore artifacts)
        {
            Root = root;
            Store = store;
            Artifacts = artifacts;
        }

        public string Root { get; }

        public SqliteAgentStore Store { get; }

        public SqliteArtifactStore Artifacts { get; }

        public static async Task<TestContext> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var options = new StoreOptions(root);
            var store = new SqliteAgentStore(options);
            await store.InitializeAsync();

            return new TestContext(root, store, new SqliteArtifactStore(options));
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
