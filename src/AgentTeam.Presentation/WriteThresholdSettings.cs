using AgentTeam.Tools;

namespace AgentTeam.Presentation;

/// <summary>
/// 写入阈值设置网关：由组合根适配 <c>TrustedSettingsStore</c> 的阈值段。
/// 表现层只读取当前值与提交校验后的阈值，不直接读写设置文件，也不接触 <c>LoopOptions</c>；
/// 校验规则与提示文案统一来自 <see cref="WriteApprovalThresholds"/>，界面不另写一套边界。
/// </summary>
public interface IWriteThresholdGateway
{
    /// <summary>读取当前阈值；文件缺失或字段非法时按默认值回退，并给出回退字段（不写盘）。</summary>
    WriteApprovalLoadResult Load();

    /// <summary>校验并保存阈值；非法值不写盘，返回 false 并给出该字段的固定文案。</summary>
    bool TrySave(WriteApprovalThresholds thresholds, out string? errorMessage);
}
