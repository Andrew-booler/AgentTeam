using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

public sealed class ApprovalTests
{
    [Fact]
    public async Task Approve_PersistsDecision_AndDrivesRunToActing()
    {
        using var harness = await Harness.CreateAsync();
        var ticket = await harness.RequestWriteAsync();

        Assert.Single(harness.Service.Pending);
        Assert.Equal(RunStatus.Approving, (await harness.Store.GetRunAsync("r-1"))!.Status);
        var pendingRow = Assert.Single(await harness.Store.ListApprovalsAsync("r-1"));
        Assert.Equal(ApprovalDecision.Pending, pendingRow.Decision);
        Assert.Equal(64, ticket.Request!.ArgumentsHash.Length);
        Assert.NotNull(ticket.Request.ArgumentsSummary);

        Assert.True(await harness.Service.DecideAsync(ticket.Request.ApprovalId, ApprovalDecision.Approved));
        Assert.Equal(ApprovalOutcome.Approved, await ticket.Decision);

        Assert.Equal(RunStatus.Acting, (await harness.Store.GetRunAsync("r-1"))!.Status);
        Assert.Equal(ApprovalDecision.Approved, Assert.Single(await harness.Store.ListApprovalsAsync("r-1")).Decision);

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.Equal(2, events.Count);
        Assert.Contains(events, item => item.Type == EventType.ApprovalRequested);
        Assert.Contains(events, item => item.Type == EventType.ApprovalDecided);
    }

    [Fact]
    public async Task DenyOnce_ReturnsToPlanning_AndAllowsRetry()
    {
        using var harness = await Harness.CreateAsync();
        var ticket = await harness.RequestWriteAsync();

        await harness.Service.DecideAsync(ticket.Request!.ApprovalId, ApprovalDecision.Denied);

        Assert.Equal(ApprovalOutcome.Denied, await ticket.Decision);
        var run = await harness.Store.GetRunAsync("r-1");
        Assert.Equal(RunStatus.Planning, run!.Status);
        Assert.Equal(ApprovalDecision.Denied, Assert.Single(await harness.Store.ListApprovalsAsync("r-1")).Decision);
        Assert.Empty(harness.Service.Pending);
    }

    [Fact]
    public async Task SecondDenial_OnSameToolAndPath_TripsBreaker()
    {
        using var harness = await Harness.CreateAsync();
        await harness.DenyAsync("a.txt");
        await harness.DenyAsync("a.txt");

        var run = await harness.Store.GetRunAsync("r-1");
        Assert.Equal(RunStatus.Failed, run!.Status);
        Assert.Equal(StopReason.Breaker, run.StopReason);
        Assert.NotNull(run.EndedAt);

        var approvals = await harness.Store.ListApprovalsAsync("r-1");
        Assert.Equal(2, approvals.Count);
        Assert.All(approvals, approval => Assert.Equal(ApprovalDecision.Denied, approval.Decision));
    }

    [Fact]
    public async Task Denial_OnDifferentPaths_DoesNotTripBreaker()
    {
        using var harness = await Harness.CreateAsync();

        await harness.DenyAsync("a.txt");
        await harness.DenyAsync("b.txt");

        var run = await harness.Store.GetRunAsync("r-1");
        Assert.Equal(RunStatus.Planning, run!.Status);
    }

    [Fact]
    public async Task Timeout_IsTreatedAsDenial()
    {
        using var harness = await Harness.CreateAsync(TimeSpan.FromMilliseconds(50));
        var ticket = await harness.RequestWriteAsync();

        var outcome = await ticket.Decision;

        Assert.Equal(ApprovalOutcome.TimedOut, outcome);
        var approval = Assert.Single(await harness.Store.ListApprovalsAsync("r-1"));
        Assert.Equal(ApprovalDecision.TimedOut, approval.Decision);
        Assert.NotNull(approval.DecidedAt);
        Assert.Equal(RunStatus.Planning, (await harness.Store.GetRunAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task SecondTimeout_TripsBreaker()
    {
        using var harness = await Harness.CreateAsync(TimeSpan.FromMilliseconds(50));

        await harness.TimeoutAsync();
        await harness.TimeoutAsync();

        var run = await harness.Store.GetRunAsync("r-1");
        Assert.Equal(RunStatus.Failed, run!.Status);
        Assert.Equal(StopReason.Breaker, run.StopReason);
    }

    [Fact]
    public async Task ReadOnlyTool_NeedsNoApproval()
    {
        using var harness = await Harness.CreateAsync();
        var tool = ToolRegistry.CreateDefault().Find("read_file")!;
        using var document = JsonDocument.Parse("""{"path":"a.txt"}""");

        var ticket = await harness.Service.RequestAsync(
            harness.Context,
            tool,
            document.RootElement,
            document.RootElement.GetRawText());

        Assert.Null(ticket.Request);
        Assert.Equal(ApprovalOutcome.Approved, await ticket.Decision);
        Assert.Empty(await harness.Store.ListApprovalsAsync("r-1"));
        Assert.Equal(RunStatus.Planning, (await harness.Store.GetRunAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task Decide_UnknownId_ReturnsFalse()
    {
        using var harness = await Harness.CreateAsync();

        Assert.False(await harness.Service.DecideAsync("missing", ApprovalDecision.Approved));
    }

    [Fact]
    public async Task Timeout_IsConfigurable()
    {
        using var harness = await Harness.CreateAsync(TimeSpan.FromMilliseconds(30));

        Assert.Equal(TimeSpan.FromMilliseconds(30), harness.Service.Timeout);
    }

    private sealed class Harness : IDisposable
    {
        private Harness(string root, SqliteAgentStore store, ApprovalService service, ToolContext context)
        {
            Root = root;
            Store = store;
            Service = service;
            Context = context;
        }

        public string Root { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Service { get; }

        public ToolContext Context { get; }

        public static async Task<Harness> CreateAsync(TimeSpan? timeout = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-approval", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "审批测试", root, now, now));
            await store.CreateRunAsync(new Run(
                "r-1",
                "s-1",
                RunStatus.Planning,
                now,
                null,
                StopReason.None,
                0,
                0,
                0,
                0m));

            var service = new ApprovalService(
                store,
                new ApprovalOptions(timeout ?? TimeSpan.FromMinutes(1)));

            return new Harness(root, store, service, new ToolContext(root, "r-1"));
        }

        public async Task<ApprovalTicket> RequestWriteAsync(string path = "a.txt")
        {
            var tool = ToolRegistry.CreateDefault().Find("write_file")!;
            var json = JsonSerializer.Serialize(new { path, content = "x", mode = "overwrite" });

            using var document = JsonDocument.Parse(json);
            return await Service.RequestAsync(Context, tool, document.RootElement, json);
        }

        public async Task DenyAsync(string path)
        {
            var ticket = await RequestWriteAsync(path);
            await Service.DecideAsync(ticket.Request!.ApprovalId, ApprovalDecision.Denied);
            await ticket.Decision;
        }

        public async Task TimeoutAsync()
        {
            var ticket = await RequestWriteAsync();
            await ticket.Decision;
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
