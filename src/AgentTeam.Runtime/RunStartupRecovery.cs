using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 进程启动恢复入口：同一实例只真正执行一次，重复或并发调用直接返回空列表，避免重复标记与重复写事件。
/// 状态在进入方法时用 <see cref="Interlocked"/> 提前置位，第二个并发调用者不会再次扫描存储。
/// 策略：未完成运行一律标记 Interrupted（不自动续跑）；续跑由用户显式发起，新建 Run 并写 ParentRunId。
/// CLI 与桌面组合根在打开存储后、装载界面前调用本类。
/// </summary>
public sealed class RunStartupRecovery
{
    private const int Idle = 0;
    private const int Running = 1;
    private const int Completed = 2;

    private readonly RunRecoveryService _service;
    private int _state = Idle;

    public RunStartupRecovery(IAgentStore store, TimeProvider? timeProvider = null)
    {
        _service = new RunRecoveryService(store, timeProvider);
    }

    /// <summary>是否已开始过扫描（含进行中）；用于诊断与测试确认启动接线生效。</summary>
    public bool HasRun => Volatile.Read(ref _state) != Idle;

    /// <summary>最近一次扫描恢复的运行；未执行时为空。</summary>
    public IReadOnlyList<Run> Recovered { get; private set; } = [];

    public async Task<IReadOnlyList<Run>> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _state, Running, Idle) != Idle)
        {
            return [];
        }

        try
        {
            var recovered = await _service.MarkUnfinishedAsync(cancellationToken).ConfigureAwait(false);
            Recovered = recovered;
            Volatile.Write(ref _state, Completed);
            return recovered;
        }
        catch
        {
            // 失败后允许下一次启动重试。
            Volatile.Write(ref _state, Idle);
            throw;
        }
    }
}
