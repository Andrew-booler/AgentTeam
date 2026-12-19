using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 启动恢复：把上次进程遗留的非终态运行标记为 Interrupted 终态，写 RunFinished 事件，
/// 并在条目级回放里补一条系统注记，保证“事件诊断”和“条目回放”呈现同一次中断。
/// 并发恢复（多进程共用同一 SQLite）靠“条件更新 + 受影响行数抢占”：没抢到的进程直接跳过，
/// 不会重复写事件或注记。续跑由调用方新建 Run（ParentRunId 指向被中断的 Run），本类不复活旧 Run。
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
        if (unfinished.Count == 0)
        {
            return [];
        }

        var now = _timeProvider.GetUtcNow();
        var candidates = new List<Run>(unfinished.Count);
        foreach (var run in unfinished)
        {
            var current = run;
            if (current.Status == RunStatus.Idle)
            {
                // 先经状态机校验 Idle → Planning → Interrupted，再写终态。
                current = current with
                {
                    Status = RunStateMachine.Transition(current.Status, RunStatus.Planning)
                };
            }

            candidates.Add(current with
            {
                Status = RunStateMachine.Transition(current.Status, RunStatus.Interrupted),
                EndedAt = now,
                StopReason = StopReason.Interrupted
            });
        }

        var claimed = await _store.TryMarkRunsInterruptedAsync(candidates, cancellationToken).ConfigureAwait(false);
        if (claimed.Count == 0)
        {
            return [];
        }

        foreach (var run in claimed)
        {
            await _store.AppendEventAsync(
                new AgentEvent(
                    run.SessionId,
                    0,
                    run.Id,
                    run.AgentId,
                    EventType.RunFinished,
                    JsonSerializer.Serialize(new
                    {
                        recovered = true,
                        status = run.Status.ToString(),
                        stopReason = run.StopReason.ToString(),
                        steps = run.Steps
                    }),
                    now),
                cancellationToken).ConfigureAwait(false);

            await _store.AppendItemNextSeqAsync(
                BuildRecoveryNote(run, now),
                cancellationToken).ConfigureAwait(false);
        }

        return claimed;
    }

    /// <summary>回放也要能看到中断：补一条系统注记，条目序号由存储在事务内分配。</summary>
    private static Item BuildRecoveryNote(Run run, DateTimeOffset now)
    {
        var payload = JsonSerializer.Serialize(new
        {
            text = $"上次进程退出时该运行未完成，已标记为中断（已完成 {run.Steps} 步）。续跑会新建运行并关联本次中断。",
            recovered = true,
            status = run.Status.ToString()
        });

        return new Item(
            Guid.NewGuid().ToString("N"),
            run.Id,
            0,
            ItemKind.SystemNote,
            "system",
            payload,
            Math.Max(1, payload.Length / 4),
            run.AgentId,
            now);
    }
}
