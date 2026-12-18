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

public sealed class CompactionTests
{
    [Fact]
    public async Task BelowThreshold_DoesNotCompact()
    {
        using var harness = await Harness.CreateAsync();
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.RunAsync("短任务");

        Assert.Equal(RunStatus.Completed, run.Status);
        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.DoesNotContain(items, item => item.Kind == ItemKind.Summary);
        Assert.All(items, item => Assert.Equal(ItemContextStatus.Active, item.ContextStatus));

        var events = await harness.Store.ListEventsAsync("s-1");
        Assert.DoesNotContain(events, item => item.Type == EventType.ContextCompacted);
    }

    [Fact]
    public async Task Compaction_FoldsEarlierItems_KeepsRecentRound_AndCountsUsage()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(
            MaxSteps: 5,
            ContextWindowTokens: 120,
            CompactionThresholdPercent: 70,
            KeepRecentRounds: 1,
            MaxCompactionPasses: 1));
        await File.WriteAllTextAsync(Path.Combine(harness.Workspace, "a.txt"), "hello");

        harness.Model
            .Then(ToolCallTurn("call_1", "read_file", """{"path":"a.txt"}"""))
            .Then(SummaryTurn("【目标】读取 a.txt 并回复。\n【涉及文件】a.txt\n【待办】无"))
            .Then(TextTurn("完成"));

        var prompt = "task " + new string('x', 400);
        var run = await harness.RunAsync(prompt);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(22, run.TokensIn);
        Assert.Equal(10, run.TokensOut);

        var items = await harness.Store.ListItemsAsync(run.Id);
        var summary = Assert.Single(items, item => item.Kind == ItemKind.Summary);
        Assert.Equal(ItemContextStatus.Active, summary.ContextStatus);
        Assert.Contains("a.txt", summary.PayloadJson);

        var folded = Assert.Single(items, item => item.Kind == ItemKind.UserMessage);
        Assert.Equal(ItemContextStatus.Compacted, folded.ContextStatus);
        Assert.Equal(summary.Id, folded.CompactedByItemId);
        Assert.Contains(new string('x', 400), folded.PayloadJson);

        var assistant = Assert.Single(items, item => item.Kind == ItemKind.AssistantMessage && item.Seq == 2);
        var toolResult = Assert.Single(items, item => item.Kind == ItemKind.ToolResult);
        Assert.Equal(ItemContextStatus.Active, assistant.ContextStatus);
        Assert.Equal(ItemContextStatus.Active, toolResult.ContextStatus);

        var events = await harness.Store.ListEventsAsync("s-1");
        var compactedEvent = Assert.Single(events, item => item.Type == EventType.ContextCompacted);
        using var payload = JsonDocument.Parse(compactedEvent.PayloadJson);
        Assert.Equal("compacted", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(summary.Id, payload.RootElement.GetProperty("summaryItemId").GetString());
        Assert.Equal("history-summary-v1", payload.RootElement.GetProperty("promptVersion").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("pass").GetInt32());
        Assert.Equal(1, payload.RootElement.GetProperty("foldedCount").GetInt32());
        Assert.Contains("a.txt", payload.RootElement.GetProperty("summary").GetString());
        Assert.Equal(7, payload.RootElement.GetProperty("summaryTokensIn").GetInt64());

        var summaryRequest = Assert.Single(
            harness.Model.Requests,
            request => request.SystemPrompt is not null && request.SystemPrompt.Contains("上下文压缩器"));
        Assert.Null(summaryRequest.Tools);

        var lastRequest = harness.Model.Requests[^1];
        Assert.Contains(lastRequest.Messages, message => message.Content.Contains("【目标】"));
        Assert.DoesNotContain(lastRequest.Messages, message => message.Content.Contains(new string('x', 400)));
        Assert.Equal(3, lastRequest.Messages.Count);
    }

    [Fact]
    public async Task SummaryFailure_KeepsOriginalItems_AndRecordsFailureEvent()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(
            MaxSteps: 5,
            ContextWindowTokens: 120,
            CompactionThresholdPercent: 70,
            KeepRecentRounds: 1,
            MaxCompactionPasses: 1));
        await File.WriteAllTextAsync(Path.Combine(harness.Workspace, "a.txt"), "hello");

        harness.Model
            .Then(ToolCallTurn("call_1", "read_file", """{"path":"a.txt"}"""))
            .Then(_ => FailingStream())
            .Then(TextTurn("继续完成"));

        var run = await harness.RunAsync("task " + new string('y', 400));

        Assert.Equal(RunStatus.Completed, run.Status);
        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.DoesNotContain(items, item => item.Kind == ItemKind.Summary);
        Assert.All(items, item => Assert.Equal(ItemContextStatus.Active, item.ContextStatus));

        var events = await harness.Store.ListEventsAsync("s-1");
        var failure = Assert.Single(events, item => item.Type == EventType.CompactionFailed);
        using var payload = JsonDocument.Parse(failure.PayloadJson);
        Assert.Equal("failed", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal("Network", payload.RootElement.GetProperty("reason").GetString());

        // 失败后不再重试压缩：工具轮 + 失败的摘要调用 + 最终回答，共 3 次模型请求。
        Assert.Equal(3, harness.Model.Requests.Count);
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

    private static ModelEvent[] SummaryTurn(string summary)
    {
        return
        [
            new ModelTextDelta(summary),
            new ModelUsage(7, 3),
            new ModelCompleted(ModelFinishReason.Stop)
        ];
    }

    private static IEnumerable<ModelEvent> FailingStream()
    {
        yield return new ModelTextDelta("半");
        throw new ModelException(ModelErrorKind.Network, "摘要失败", retryable: true);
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
        private Harness(string root, string workspace, SqliteAgentStore store, ScriptedModelClient model, AgentLoop loop)
        {
            Root = root;
            Workspace = workspace;
            Store = store;
            Model = model;
            Loop = loop;
        }

        public string Root { get; }

        public string Workspace { get; }

        public SqliteAgentStore Store { get; }

        public ScriptedModelClient Model { get; }

        public AgentLoop Loop { get; }

        public static async Task<Harness> CreateAsync(LoopOptions? options = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-compaction", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session("s-1", "压缩测试", workspace, now, now));

            var model = new ScriptedModelClient();
            var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromSeconds(30)));
            var loop = new AgentLoop(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: null,
                options: options ?? new LoopOptions());

            return new Harness(root, workspace, store, model, loop);
        }

        public Task<Run> RunAsync(string prompt)
        {
            return Loop.RunAsync(new LoopRequest("s-1", "fake", prompt, SystemPrompt: "sys"));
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
