using AgentTeam.Core;
using Xunit;

namespace AgentTeam.Core.Tests;

public sealed class ContractTests
{
    [Fact]
    public void Session_RoundTripsAndKeepsEventCursor()
    {
        var session = new Session(
            "s-1",
            "排查 TODO",
            @"D:\demo",
            DateTimeOffset.Parse("2026-12-17T10:00:00+08:00"),
            DateTimeOffset.Parse("2026-12-17T10:05:00+08:00"),
            Archived: false,
            LastEventSeq: 42);

        var restored = AgentTeamJson.Deserialize<Session>(AgentTeamJson.Serialize(session));

        Assert.Equal(session, restored);
        Assert.Equal(42, restored!.LastEventSeq);
    }

    [Fact]
    public void AgentEvent_RoundTripsWithSessionScopedSequence()
    {
        var original = new AgentEvent(
            "s-1",
            3,
            "r-1",
            "main",
            EventType.ToolFinished,
            "{\"tool\":\"read_file\",\"outcome\":\"succeeded\"}",
            DateTimeOffset.Parse("2026-12-17T10:00:03+08:00"));

        var json = AgentTeamJson.Serialize(original);
        var restored = AgentTeamJson.Deserialize<AgentEvent>(json);

        Assert.Contains("\"toolFinished\"", json);
        Assert.Equal(original, restored);
        Assert.Equal("s-1", restored!.SessionId);
        Assert.Equal(3, restored.Seq);
        Assert.Equal(1, restored.PayloadVersion);
    }

    [Fact]
    public void Run_WithParentRunId_RoundTrips()
    {
        var run = new Run(
            "r-2",
            "s-1",
            RunStatus.Planning,
            DateTimeOffset.Parse("2026-12-17T11:00:00+08:00"),
            null,
            StopReason.None,
            0,
            0,
            0,
            0m,
            AgentId: "main",
            ParentRunId: "r-1");

        var restored = AgentTeamJson.Deserialize<Run>(AgentTeamJson.Serialize(run));

        Assert.Equal(run, restored);
        Assert.Equal("r-1", restored!.ParentRunId);
        Assert.Null(restored.EndedAt);
    }

    [Fact]
    public void Approval_RoundTripsWithStructuredScope()
    {
        var approval = new Approval(
            "a-1",
            "r-1",
            "write_file",
            ToolRisk.Write,
            new ApprovalScope("write_file", @"D:\demo\report.md", "overwrite"),
            "{\"path\":\"D:\\\\demo\\\\report.md\"}",
            "sha256:abc",
            ApprovalDecision.Denied,
            DateTimeOffset.Parse("2026-12-17T10:01:00+08:00"),
            DateTimeOffset.Parse("2026-12-17T10:01:30+08:00"));

        var restored = AgentTeamJson.Deserialize<Approval>(AgentTeamJson.Serialize(approval));

        Assert.Equal(approval, restored);
        Assert.Equal("overwrite", restored!.Scope.Operation);
        Assert.Equal(ApprovalDecision.Denied, restored.Decision);
    }

    [Fact]
    public void Approval_TimedOutIsDistinctFromDenied()
    {
        var request = new Approval(
            "a-2",
            "r-1",
            "write_file",
            ToolRisk.Write,
            new ApprovalScope("write_file", @"D:\demo\a.txt", "create"),
            "{}",
            "sha256:def",
            ApprovalDecision.TimedOut,
            DateTimeOffset.Parse("2026-12-17T10:02:00+08:00"),
            null);

        var restored = AgentTeamJson.Deserialize<Approval>(AgentTeamJson.Serialize(request));

        Assert.Equal(ApprovalDecision.TimedOut, restored!.Decision);
        Assert.Null(restored.DecidedAt);
    }

    [Fact]
    public void Approval_CanceledIsDistinctFromOtherDecisions()
    {
        var canceled = new Approval(
            "a-3",
            "r-1",
            "write_file",
            ToolRisk.Write,
            new ApprovalScope("write_file", @"D:\demo\b.txt", "create"),
            "{}",
            "sha256:ghi",
            ApprovalDecision.Canceled,
            DateTimeOffset.Parse("2026-12-17T10:03:00+08:00"),
            DateTimeOffset.Parse("2026-12-17T10:03:20+08:00"));

        var restored = AgentTeamJson.Deserialize<Approval>(AgentTeamJson.Serialize(canceled));

        Assert.Equal(ApprovalDecision.Canceled, restored!.Decision);
        Assert.NotNull(restored.DecidedAt);

        var distinct = new[]
        {
            ApprovalDecision.Approved,
            ApprovalDecision.Denied,
            ApprovalDecision.TimedOut,
            ApprovalDecision.Canceled
        }.Distinct().Count();

        Assert.Equal(4, distinct);
    }

    [Fact]
    public void ToolInvocation_LinksApprovalAndCarriesOutcome()
    {
        var invocation = new ToolInvocation(
            "ti-1",
            "r-1",
            "item-7",
            "a-1",
            "write_file",
            "{\"path\":\"D:\\\\demo\\\\report.md\"}",
            ToolRisk.Write,
            ApprovalDecision.Approved,
            ToolOutcome.Succeeded,
            null,
            12,
            null,
            "artifact-1",
            Attempt: 1);

        var restored = AgentTeamJson.Deserialize<ToolInvocation>(AgentTeamJson.Serialize(invocation));

        Assert.Equal(invocation, restored);
        Assert.Equal("a-1", restored!.ApprovalId);
        Assert.Equal(ToolOutcome.Succeeded, restored.Outcome);
    }

    [Fact]
    public void ToolInvocation_UnknownOutcomeIsRepresentable()
    {
        var invocation = new ToolInvocation(
            "ti-2",
            "r-1",
            "item-9",
            null,
            "write_file",
            "{}",
            ToolRisk.Write,
            ApprovalDecision.AutoApproved,
            ToolOutcome.Unknown,
            "Interrupted",
            0,
            null,
            null);

        Assert.Equal(ToolOutcome.Unknown, AgentTeamJson.Deserialize<ToolInvocation>(AgentTeamJson.Serialize(invocation))!.Outcome);
    }

    [Fact]
    public void Item_RoundTripsWithOriginAndCompactionState()
    {
        var item = new Item(
            "item-7",
            "r-1",
            7,
            ItemKind.ToolResult,
            "tool",
            "{\"summary\":\"wrote 3 lines\"}",
            128,
            "main",
            DateTimeOffset.Parse("2026-12-17T10:00:07+08:00"),
            PayloadVersion: 1,
            OriginInvocationId: "ti-1",
            ContextStatus: ItemContextStatus.Compacted,
            CompactedByItemId: "item-20");

        var restored = AgentTeamJson.Deserialize<Item>(AgentTeamJson.Serialize(item));

        Assert.Equal(item, restored);
        Assert.Equal("ti-1", restored!.OriginInvocationId);
        Assert.Equal(ItemContextStatus.Compacted, restored.ContextStatus);
        Assert.Equal("item-20", restored.CompactedByItemId);
    }

    [Theory]
    [InlineData(RunStatus.Idle, RunStatus.Planning)]
    [InlineData(RunStatus.Planning, RunStatus.Approving)]
    [InlineData(RunStatus.Planning, RunStatus.Acting)]
    [InlineData(RunStatus.Planning, RunStatus.Completed)]
    [InlineData(RunStatus.Approving, RunStatus.Acting)]
    [InlineData(RunStatus.Approving, RunStatus.Planning)]
    [InlineData(RunStatus.Approving, RunStatus.Failed)]
    [InlineData(RunStatus.Acting, RunStatus.Planning)]
    [InlineData(RunStatus.Acting, RunStatus.Approving)]
    public void AllowedTransitions_AreAccepted(RunStatus from, RunStatus to)
    {
        Assert.True(RunStateMachine.CanTransition(from, to));
        Assert.Equal(to, RunStateMachine.Transition(from, to));
    }

    [Theory]
    [InlineData(RunStatus.Idle, RunStatus.Completed)]
    [InlineData(RunStatus.Completed, RunStatus.Planning)]
    [InlineData(RunStatus.Aborted, RunStatus.Acting)]
    [InlineData(RunStatus.Failed, RunStatus.Planning)]
    [InlineData(RunStatus.Interrupted, RunStatus.Planning)]
    [InlineData(RunStatus.Approving, RunStatus.Completed)]
    [InlineData(RunStatus.Acting, RunStatus.Completed)]
    public void ForbiddenTransitions_Throw(RunStatus from, RunStatus to)
    {
        Assert.False(RunStateMachine.CanTransition(from, to));
        Assert.Throws<InvalidOperationException>(() => RunStateMachine.Transition(from, to));
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Aborted)]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Interrupted)]
    public void TerminalStates_RejectAllOutgoingTransitions(RunStatus terminal)
    {
        Assert.True(RunStateMachine.IsTerminal(terminal));

        foreach (var target in Enum.GetValues<RunStatus>())
        {
            Assert.False(RunStateMachine.CanTransition(terminal, target));
        }
    }

    [Fact]
    public void Continuation_IsExpressedByNewRunWithParent_NotByReopeningInterruptedRun()
    {
        Assert.False(RunStateMachine.CanTransition(RunStatus.Interrupted, RunStatus.Planning));

        var continuation = new Run(
            "r-2",
            "s-1",
            RunStatus.Planning,
            DateTimeOffset.Parse("2026-12-17T12:00:00+08:00"),
            null,
            StopReason.None,
            0,
            0,
            0,
            0m,
            ParentRunId: "r-1");

        Assert.Equal("r-1", continuation.ParentRunId);
    }
}
