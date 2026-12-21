using AgentTeam.Model;

namespace AgentTeam.Presentation;

/// <summary>
/// provider 档位设置网关：由组合根适配 <c>ProviderCatalog</c>。
/// 表现层只发起增删改与导出，不直接读写配置文件，也不接触密钥。
/// </summary>
public interface IProviderSettingsGateway
{
    /// <summary>当前全部档位，按 Id 排序。</summary>
    IReadOnlyList<ProviderProfile> Profiles { get; }

    /// <summary>当前生效的档位；目录为空时为 null。</summary>
    ProviderProfile? ActiveProvider { get; }

    string? ActiveProviderId { get; }

    /// <summary>设为当前档位；不存在时返回 false。</summary>
    bool SetActive(string providerId);

    /// <summary>新增或覆盖档位。</summary>
    void Save(ProviderProfile profile);

    /// <summary>删除档位；至少保留一个，删除当前档位时自动切换。</summary>
    bool Remove(string providerId);

    /// <summary>导出非敏感配置，返回写入的绝对路径；内容不含密钥。</summary>
    string ExportConfig();
}

/// <summary>
/// 档位列表行：界面展示名称、模型、端点与工具调用能力。
/// 行是快照，切换当前档位后由视图模型整体重建。
/// </summary>
public sealed record ProviderRow(ProviderProfile Profile, bool IsActive)
{
    public string Id => Profile.Id;

    public string Model => Profile.Model;

    public string Endpoint => Profile.BaseUrl;

    public string CredentialRef => Profile.CredentialRef;

    public bool IsToolCalling => Profile.Capabilities.ToolCalling;

    public string CapabilityText => IsToolCalling ? "支持工具调用" : "仅聊天（不支持工具调用）";
}
