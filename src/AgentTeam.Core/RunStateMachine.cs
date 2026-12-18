namespace AgentTeam.Core;

/// <summary>
/// 运行状态机：唯一允许的状态转移来源。
/// 终态为 Completed / Aborted / Failed / Interrupted；续跑通过新建 Run + ParentRunId 表达，不复活旧 Run。
/// Acting → Approving 用于同一轮多个工具调用时，前一个执行完仍需要对下一个写操作请求审批。
/// </summary>
public static class RunStateMachine
{
    private static readonly IReadOnlyDictionary<RunStatus, RunStatus[]> Transitions =
        new Dictionary<RunStatus, RunStatus[]>
        {
            [RunStatus.Idle] = [RunStatus.Planning],
            [RunStatus.Planning] =
            [
                RunStatus.Approving,
                RunStatus.Acting,
                RunStatus.Completed,
                RunStatus.Failed,
                RunStatus.Aborted,
                RunStatus.Interrupted
            ],
            [RunStatus.Approving] =
            [
                RunStatus.Acting,
                RunStatus.Planning,
                RunStatus.Failed,
                RunStatus.Aborted,
                RunStatus.Interrupted
            ],
            [RunStatus.Acting] =
            [
                RunStatus.Planning,
                RunStatus.Approving,
                RunStatus.Failed,
                RunStatus.Aborted,
                RunStatus.Interrupted
            ],
            [RunStatus.Completed] = [],
            [RunStatus.Aborted] = [],
            [RunStatus.Failed] = [],
            [RunStatus.Interrupted] = []
        };

    public static bool IsTerminal(RunStatus status) =>
        status is RunStatus.Completed or RunStatus.Aborted or RunStatus.Failed or RunStatus.Interrupted;

    public static bool CanTransition(RunStatus from, RunStatus to) =>
        Transitions.TryGetValue(from, out var targets) && Array.IndexOf(targets, to) >= 0;

    /// <summary>校验并返回目标状态；非法转移直接抛出，避免状态被静默改坏。</summary>
    public static RunStatus Transition(RunStatus from, RunStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"不允许的状态转移：{from} → {to}");
        }

        return to;
    }
}
