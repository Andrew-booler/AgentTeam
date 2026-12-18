using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 启动恢复：把上次进程遗留的非终态运行标记为 Interrupted 终态，并写 RunFinished 事件。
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

            recovered.Add(interrupted);
        }

        return recovered;
    }
}
