using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 进程启动恢复入口：同一实例只真正执行一次，重复调用直接返回空列表，避免重复标记与重复写事件。
/// 策略：未完成运行一律标记 Interrupted（不自动续跑）；续跑由用户显式发起，新建 Run 并写 ParentRunId。
/// CLI 与桌面组合根在打开存储后、装载界面前调用本类。
/// </summary>
public sealed class RunStartupRecovery
{
    private readonly object _sync = new();
    private readonly RunRecoveryService _service;
    private Task<IReadOnlyList<Run>>? _recovery;
    private bool _completed;

    public RunStartupRecovery(IAgentStore store, TimeProvider? timeProvider = null)
    {
        _service = new RunRecoveryService(store, timeProvider);
    }

    /// <summary>是否已执行过扫描；用于诊断与测试确认启动接线生效。</summary>
    public bool HasRun => _completed;

    /// <summary>最近一次扫描恢复的运行；未执行时为空。</summary>
    public IReadOnlyList<Run> Recovered { get; private set; } = [];

    public async Task<IReadOnlyList<Run>> RunAsync(CancellationToken cancellationToken = default)
    {
        Task<IReadOnlyList<Run>> recovery;
        lock (_sync)
        {
            if (_completed)
            {
                return [];
            }

            recovery = _recovery ??= _service.MarkUnfinishedAsync(cancellationToken);
        }

        var recovered = await recovery.ConfigureAwait(false);
        Recovered = recovered;
        _completed = true;
        return recovered;
    }
}
