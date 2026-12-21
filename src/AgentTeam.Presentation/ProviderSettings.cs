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
/// 行实例在集合同步时原地更新，不整体重建：ComboBox 的 SelectedItem 是对象引用，
/// 重建会让选中项在集合清空瞬间被写成 null，出现“下拉空白”（D7）。
/// </summary>
public sealed class ProviderRow : ObservableObject
{
    private readonly IUiDispatcher _ui;
    private ProviderProfile _profile;
    private bool _isActive;

    public ProviderRow(ProviderProfile profile, bool isActive, IUiDispatcher? ui = null)
    {
        _profile = profile;
        _isActive = isActive;
        _ui = ui ?? InlineUiDispatcher.Instance;
    }

    public ProviderProfile Profile => _profile;

    public string Id => _profile.Id;

    public string Model => _profile.Model;

    public string Endpoint => _profile.BaseUrl;

    public string CredentialRef => _profile.CredentialRef;

    public bool IsToolCalling => _profile.Capabilities.ToolCalling;

    public string CapabilityText => IsToolCalling ? "支持工具调用" : "仅聊天（不支持工具调用）";

    /// <summary>是否为当前档位；切换档位时只更新这个标记，不替换行实例。</summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    /// <summary>保存编辑后的档位内容；保持同一实例，避免选中项引用失效。</summary>
    internal void Update(ProviderProfile profile)
    {
        if (Equals(_profile, profile))
        {
            return;
        }

        _profile = profile;
        RaisePropertyChanged(nameof(Profile));
        RaisePropertyChanged(nameof(Id));
        RaisePropertyChanged(nameof(Model));
        RaisePropertyChanged(nameof(Endpoint));
        RaisePropertyChanged(nameof(CredentialRef));
        RaisePropertyChanged(nameof(IsToolCalling));
        RaisePropertyChanged(nameof(CapabilityText));
    }

    /// <summary>行内属性通知同样回 UI 线程，避免后台同步时跨线程改绑定。</summary>
    protected override void RaisePropertyChanged(string? propertyName = null)
    {
        if (_ui.IsOnUiThread)
        {
            base.RaisePropertyChanged(propertyName);
            return;
        }

        _ui.Post(() => base.RaisePropertyChanged(propertyName));
    }
}
