using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 启动恢复：把上次进程遗留的非终态运行标记为 Interrupted 终态，写 RunFinished 事件，
/// 并在条目级回放里补一条系统注记，保证“事件诊断”和“条目回放”呈现同一次中断。
/// 续跑由调用方新建 Run（ParentRunId 指向被中断的 Run），本类不复活旧 Run。
/// </summary>
public sealed class RunRecoveryService
{
    private readonly IAgentStore _store;
    private readonly TimeProvider _timeProvider;

    public RunRecoveryService(IAgentStore store, TimeProvider? timeProvider = null)
    {
        _store = store;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<Run>> MarkUnfinishedAsync(CancellationToken cancellationToken = default)
    {
        var unfinished = await _store.ListUnfinishedRunsAsync(cancellationToken).ConfigureAwait(false);
        var recovered = new List<Run>();

        foreach (var run in unfinished)
        {
            var current = run;
            if (current.Status == RunStatus.Idle)
            {
                current = current with
                {
                    Status = RunStateMachine.Transition(current.Status, RunStatus.Planning)
                };
            }

            var now = _timeProvider.GetUtcNow();
            var interrupted = current with
            {
                Status = RunStateMachine.Transition(current.Status, RunStatus.Interrupted),
                EndedAt = now,
                StopReason = StopReason.Interrupted
            };

            await _store.UpdateRunAsync(interrupted, cancellationToken).ConfigureAwait(false);

            await _store.AppendEventAsync(
                new AgentEvent(
                    interrupted.SessionId,
                    0,
                    interrupted.Id,
                    interrupted.AgentId,
                    EventType.RunFinished,
                    JsonSerializer.Serialize(new
                    {
                        recovered = true,
                        status = interrupted.Status.ToString(),
                        stopReason = interrupted.StopReason.ToString(),
                        steps = interrupted.Steps
                    }),
                    now),
                cancellationToken).ConfigureAwait(false);

            await _store.AppendItemAsync(
                await BuildRecoveryNoteAsync(interrupted, now, cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            recovered.Add(interrupted);
        }

        return recovered;
    }

    /// <summary>回放也要能看到中断：补一条系统注记，序号接在该运行现有条目之后。</summary>
    private async Task<Item> BuildRecoveryNoteAsync(
        Run run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var items = await _store.ListItemsAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var seq = items.Count == 0 ? 1 : items.Max(item => item.Seq) + 1;
        var payload = JsonSerializer.Serialize(new
        {
            text = $"上次进程退出时该运行未完成，已标记为中断（已完成 {run.Steps} 步）。续跑会新建运行并关联本次中断。",
            recovered = true,
            status = run.Status.ToString()
        });

        return new Item(
            Guid.NewGuid().ToString("N"),
            run.Id,
            seq,
            ItemKind.SystemNote,
            "system",
            payload,
            Math.Max(1, payload.Length / 4),
            run.AgentId,
            now);
    }
}
