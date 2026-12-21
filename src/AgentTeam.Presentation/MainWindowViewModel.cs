using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Tools;

namespace AgentTeam.Presentation;

/// <summary>由组合根实现：以当前 provider 档位发起一次运行。</summary>
public interface ISessionRunner
{
    Task<Run> RunAsync(string sessionId, string userPrompt, CancellationToken cancellationToken = default);
}

/// <summary>
/// 由组合根实现：续跑入口。新运行记录 ParentRunId 指向被中断的旧运行，旧运行保持 Interrupted。
/// 与 <see cref="ISessionRunner"/> 分开，未实现续跑的调用方按原入口发起新运行。
/// </summary>
public interface IContinuationRunner
{
    Task<Run> RunContinuationAsync(
        string sessionId,
        string parentRunId,
        string userPrompt,
        CancellationToken cancellationToken = default);
}

/// <summary>由组合根实现：在工作区根目录下创建会话。</summary>
public interface ISessionCreator
{
    Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default);
}

/// <summary>审批网关：读取挂起审批、逐项决策、按运行收口；由组合根适配 ApprovalService。</summary>
public interface IApprovalGateway
{
    IReadOnlyList<ApprovalRequest> Pending { get; }

    Task<bool> DecideAsync(
        string approvalId,
        ApprovalDecision decision,
        CancellationToken cancellationToken = default);

    Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default);
}

/// <summary>变更集网关：读取某次运行的变更集与文件、执行整体撤回；由组合根适配 ChangeSetService。</summary>
public interface IChangeSetGateway
{
    Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(
        string changeSetId,
        CancellationToken cancellationToken = default);

    Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default);
}

/// <summary>
/// UI 线程调度：表现层不引用 UI 框架，由组合根注入具体实现（桌面端为 Dispatcher.UIThread）。
/// 后台线程产生的界面通知必须经此回到 UI 线程，否则 Avalonia 会因跨线程访问控件抛异常。
/// </summary>
public interface IUiDispatcher
{
    /// <summary>当前是否在 UI 线程上；为真时调用方可直接同步执行。</summary>
    bool IsOnUiThread { get; }

    /// <summary>把界面更新排到 UI 线程；已处于 UI 线程时应直接执行。</summary>
    void Post(Action action);
}

/// <summary>不切线程的调度实现：已处于 UI 线程（或测试/无界面宿主）时使用，行为与直接调用一致。</summary>
public sealed class InlineUiDispatcher : IUiDispatcher
{
    public static InlineUiDispatcher Instance { get; } = new();

    public bool IsOnUiThread => true;

    public void Post(Action action) => action();
}

public sealed record SessionRow(Session Session)
{
    public string Title => Session.Title;

    public string Subtitle => $"{Session.UpdatedAt.ToLocalTime():MM-dd HH:mm}";
}

public sealed record MessageRow(string Header, string Text, bool IsTool);

/// <summary>审批列表项：工具、操作、路径与参数摘要。</summary>
public sealed record ApprovalRow(ApprovalRequest Request)
{
    public string Id => Request.ApprovalId;

    public string Title => $"{Request.Tool} · {Request.Scope.Operation}";

    public string Path => Request.Scope.PathScope;

    public string RiskText => Request.Risk.ToString();

    public string Summary => Request.ArgumentsSummary;
}

/// <summary>变更集文件行：头部展示文件与增删行数，展开看详细摘要。</summary>
public sealed record ChangeSetFileRow(ChangeSetFile File)
{
    public string FileName => System.IO.Path.GetFileName(File.Path);

    public string StatsText => $"+{File.AddedLines} / -{File.DeletedLines} · {DisplayFormat.Bytes(File.Bytes)}";

    public string OperationText => File.Operation switch
    {
        WriteOperation.Create => "新建",
        WriteOperation.Overwrite => "覆盖",
        WriteOperation.Append => "追加",
        WriteOperation.Edit => "编辑",
        _ => File.Operation.ToString()
    };

    public string DetailText =>
        $"{(File.ExistedBefore ? "写入前已存在" : "运行前不存在")} · 操作 {OperationText} · "
        + $"{File.AddedLines} 行新增 / {File.DeletedLines} 行删除 · {File.Bytes} 字节 · "
        + (File.SnapshotRef is null
            ? "无写入前快照"
            : $"快照 {DisplayFormat.Shorten(File.SnapshotRef)}")
        + $" · 写入后哈希 {DisplayFormat.Shorten(File.AfterHash)}";
}

/// <summary>撤回结果行：已还原 / 已删除 / 因外部修改跳过。</summary>
public sealed record WithdrawFileRow(WithdrawFileResult Result)
{
    public string Path => Result.Path;

    public string OutcomeText => Result.Outcome switch
    {
        "restored" => "已还原",
        "deleted" => "已删除",
        "conflict" => "跳过（外部修改）",
        _ => Result.Outcome
    };

    public string ReasonText => Result.Reason ?? string.Empty;
}

/// <summary>
/// 主窗口视图模型：会话列表、消息流、运行状态、变更集复核与撤回、审批决策与中止。
/// 只依赖 Core 与 Runtime 抽象，不引用 UI 框架。
/// </summary>
public sealed class MainWindowViewModel : ObservableObject
{
    /// <summary>网络类失败的固定错误码；只有它进入“可重试”状态，其他失败不提供重试入口。</summary>
    private const string NetworkErrorCode = "model.network";

    private readonly IAgentStore _store;
    private readonly ISessionRunner _runner;
    private readonly ISessionCreator _sessions;
    private readonly IApprovalGateway _approvals;
    private readonly IChangeSetGateway _changeSets;
    private readonly RunReplayService _replays;
    private readonly string _readPolicyText;
    private readonly IUiDispatcher _ui;
    private readonly IProviderSettingsGateway? _providers;
    private readonly IWriteThresholdGateway? _writeThresholds;

    private SessionRow? _selectedSession;
    private ProviderRow? _selectedProvider;
    private ProviderRow? _selectedSettingProvider;
    private bool _syncingProviders;
    private bool _isSettingsOpen;
    private bool _isNewProvider;
    private string _editProviderId = string.Empty;
    private string _editEndpoint = string.Empty;
    private string _editModel = string.Empty;
    private string _editCredentialRef = string.Empty;
    private bool _editToolCalling = true;
    private string _settingsStatusText = string.Empty;
    private string _settingsErrorText = string.Empty;
    private string _thresholdFilesText = FormatThreshold(WriteApprovalThresholds.Default.MaxAutoWriteFiles);
    private string _thresholdLinesText = FormatThreshold(WriteApprovalThresholds.Default.MaxAutoWriteLines);
    private string _thresholdBytesText = FormatThreshold(WriteApprovalThresholds.Default.MaxAutoWriteBytes);
    private string _thresholdStatusText = string.Empty;
    private string _thresholdErrorText = string.Empty;
    private string _thresholdWarningText = string.Empty;
    private string _inputText = string.Empty;
    private string _statusText = "就绪";
    private string _stepsText = "步数 0 · tokens 0/0";
    private string _errorText = string.Empty;
    private string _changeSetSummaryText = "变更集：无";
    private string _costSummaryText = "成本：未记录";
    private string _withdrawSummary = string.Empty;
    private string _conflictFilesText = string.Empty;
    private bool _hasChangeSet;
    private bool _canWithdraw;
    private bool _isWithdrawing;
    private bool _isBusy;
    private string? _currentRunId;
    private CancellationTokenSource? _runCancellation;
    private string _lastPromptText = string.Empty;
    private bool _canRetry;
    private string _retryHintText = string.Empty;

    public MainWindowViewModel(
        IAgentStore store,
        ISessionRunner runner,
        ISessionCreator sessions,
        string readPolicyText,
        IApprovalGateway approvals,
        IChangeSetGateway changeSets,
        IUiDispatcher? ui = null,
        IProviderSettingsGateway? providers = null,
        IWriteThresholdGateway? writeThresholds = null)
    {
        _store = store;
        _runner = runner;
        _sessions = sessions;
        _readPolicyText = readPolicyText;
        _approvals = approvals;
        _changeSets = changeSets;
        _ui = ui ?? InlineUiDispatcher.Instance;
        _providers = providers;
        _writeThresholds = writeThresholds;
        _replays = new RunReplayService(store);

        SendCommand = new AsyncCommand(SendAsync, () => !IsBusy && SelectedSession is not null);
        NewSessionCommand = new AsyncCommand(NewSessionAsync, () => !IsBusy);
        AbortCommand = new AsyncCommand(AbortAsync, () => IsBusy);
        RetryCommand = new AsyncCommand(RetryAsync, () => CanRetry && !IsBusy);
        WithdrawCommand = new AsyncCommand(WithdrawAsync, () => CanWithdraw && !IsWithdrawing);
        ApproveCommand = new AsyncCommand<string>(ApproveAsync);
        DenyCommand = new AsyncCommand<string>(DenyAsync);
        CancelApprovalsCommand = new AsyncCommand(CancelApprovalsAsync, () => HasPendingApprovals);
        OpenSettingsCommand = new AsyncCommand(() =>
        {
            OpenSettings();
            return Task.CompletedTask;
        });
        CloseSettingsCommand = new AsyncCommand(() =>
        {
            CloseSettings();
            return Task.CompletedTask;
        });
        AddProviderCommand = new AsyncCommand(() =>
        {
            BeginNewProvider();
            return Task.CompletedTask;
        });
        SaveProviderCommand = new AsyncCommand(() =>
        {
            SaveProvider();
            return Task.CompletedTask;
        });
        DeleteProviderCommand = new AsyncCommand(() =>
        {
            DeleteProvider();
            return Task.CompletedTask;
        });
        SetActiveProviderCommand = new AsyncCommand<string>(providerId =>
        {
            SetActiveProvider(providerId);
            return Task.CompletedTask;
        });
        ExportProvidersCommand = new AsyncCommand(() =>
        {
            ExportProviders();
            return Task.CompletedTask;
        });
        SaveWriteThresholdsCommand = new AsyncCommand(() =>
        {
            SaveWriteThresholds();
            return Task.CompletedTask;
        });
        RestoreWriteThresholdDefaultsCommand = new AsyncCommand(() =>
        {
            RestoreWriteThresholdDefaults();
            return Task.CompletedTask;
        });

        SyncProviders();
        LoadWriteThresholds();
    }

    public ObservableCollection<SessionRow> Sessions { get; } = [];

    public ObservableCollection<MessageRow> Messages { get; } = [];

    public ObservableCollection<ApprovalRow> PendingApprovals { get; } = [];

    public ObservableCollection<ChangeSetFileRow> ChangeSetFiles { get; } = [];

    public ObservableCollection<WithdrawFileRow> WithdrawFiles { get; } = [];

    /// <summary>已配置的 provider 档位，按 Id 排序；行是快照，切换后整体重建。</summary>
    public ObservableCollection<ProviderRow> Providers { get; } = [];

    public AsyncCommand SendCommand { get; }

    public AsyncCommand NewSessionCommand { get; }

    public AsyncCommand AbortCommand { get; }

    public AsyncCommand RetryCommand { get; }

    public AsyncCommand WithdrawCommand { get; }

    public AsyncCommand<string> ApproveCommand { get; }

    public AsyncCommand<string> DenyCommand { get; }

    public AsyncCommand CancelApprovalsCommand { get; }

    public AsyncCommand OpenSettingsCommand { get; }

    public AsyncCommand CloseSettingsCommand { get; }

    public AsyncCommand AddProviderCommand { get; }

    public AsyncCommand SaveProviderCommand { get; }

    public AsyncCommand DeleteProviderCommand { get; }

    public AsyncCommand<string> SetActiveProviderCommand { get; }

    public AsyncCommand ExportProvidersCommand { get; }

    public AsyncCommand SaveWriteThresholdsCommand { get; }

    public AsyncCommand RestoreWriteThresholdDefaultsCommand { get; }

    public string ReadPolicyText => _readPolicyText;

    /// <summary>顶部下拉的当前档位；切换即设为当前，仅影响下一次模型调用。</summary>
    public ProviderRow? SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            // 集合同步期间控件会把清空后的 null 回写；此时不采纳，否则选中项会被抹掉（D7）。
            if (_syncingProviders)
            {
                return;
            }

            if (!SetField(ref _selectedProvider, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(ProviderSummaryText));
            RaisePropertyChanged(nameof(ShowProviderCapabilityWarning));

            if (value is null || _providers is null)
            {
                return;
            }

            if (string.Equals(_providers.ActiveProviderId, value.Id, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                if (_providers.SetActive(value.Id))
                {
                    ApplyActiveProvider(value.Id);
                }
            }
            catch (Exception)
            {
                ErrorText = "切换档位失败，请检查设置文件是否可写。";
                SyncProviders();
            }
        }
    }

    /// <summary>设置面板列表的选中项；选中即载入右侧编辑表单。</summary>
    public ProviderRow? SelectedSettingProvider
    {
        get => _selectedSettingProvider;
        set
        {
            if (!SetField(ref _selectedSettingProvider, value))
            {
                return;
            }

            if (value is not null)
            {
                LoadEditor(value);
            }
        }
    }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        private set => SetField(ref _isSettingsOpen, value);
    }

    public bool IsNewProvider
    {
        get => _isNewProvider;
        private set
        {
            if (SetField(ref _isNewProvider, value))
            {
                RaisePropertyChanged(nameof(ProviderEditorTitle));
            }
        }
    }

    public string ProviderEditorTitle => IsNewProvider ? "新增档位" : "编辑档位";

    /// <summary>状态栏摘要：当前档位 Id、模型与工具调用能力。</summary>
    public string ProviderSummaryText
    {
        get
        {
            var active = _selectedProvider;
            return active is null
                ? "档位：未配置"
                : $"档位：{active.Id} · {active.Model} · {active.CapabilityText}";
        }
    }

    /// <summary>当前档位不支持工具调用时，在输入区提前提示，避免用户提交后才被拒绝。</summary>
    public bool ShowProviderCapabilityWarning => _selectedProvider is { IsToolCalling: false };

    public string EditProviderId
    {
        get => _editProviderId;
        set => SetField(ref _editProviderId, value);
    }

    public string EditEndpoint
    {
        get => _editEndpoint;
        set => SetField(ref _editEndpoint, value);
    }

    public string EditModel
    {
        get => _editModel;
        set => SetField(ref _editModel, value);
    }

    public string EditCredentialRef
    {
        get => _editCredentialRef;
        set => SetField(ref _editCredentialRef, value);
    }

    public bool EditToolCalling
    {
        get => _editToolCalling;
        set => SetField(ref _editToolCalling, value);
    }

    public string SettingsStatusText
    {
        get => _settingsStatusText;
        private set
        {
            if (SetField(ref _settingsStatusText, value))
            {
                RaisePropertyChanged(nameof(HasSettingsStatus));
            }
        }
    }

    public bool HasSettingsStatus => SettingsStatusText.Length > 0;

    public string SettingsErrorText
    {
        get => _settingsErrorText;
        private set
        {
            if (SetField(ref _settingsErrorText, value))
            {
                RaisePropertyChanged(nameof(HasSettingsError));
            }
        }
    }

    public bool HasSettingsError => SettingsErrorText.Length > 0;

    /// <summary>常显说明：0 是“每次写入都需确认”的开关，不是“关闭确认”或“不受限”。</summary>
    public string ThresholdZeroHint => "0 = 所有写入都需确认（关闭会话豁免）";

    /// <summary>最大自动写入文件数（文本形态，按十进制整数解析）。</summary>
    public string ThresholdFilesText
    {
        get => _thresholdFilesText;
        set => SetField(ref _thresholdFilesText, value);
    }

    /// <summary>最大自动写入行数（新增 + 删除，文本形态）。</summary>
    public string ThresholdLinesText
    {
        get => _thresholdLinesText;
        set => SetField(ref _thresholdLinesText, value);
    }

    /// <summary>最大自动写入字节数（文本形态）。</summary>
    public string ThresholdBytesText
    {
        get => _thresholdBytesText;
        set => SetField(ref _thresholdBytesText, value);
    }

    public string ThresholdStatusText
    {
        get => _thresholdStatusText;
        private set
        {
            if (SetField(ref _thresholdStatusText, value))
            {
                RaisePropertyChanged(nameof(HasThresholdStatus));
            }
        }
    }

    public bool HasThresholdStatus => ThresholdStatusText.Length > 0;

    public string ThresholdErrorText
    {
        get => _thresholdErrorText;
        private set
        {
            if (SetField(ref _thresholdErrorText, value))
            {
                RaisePropertyChanged(nameof(HasThresholdError));
            }
        }
    }

    public bool HasThresholdError => ThresholdErrorText.Length > 0;

    /// <summary>配置文件里阈值字段缺失或非法时的回退提示（文案来自后端，界面不重复实现）。</summary>
    public string ThresholdWarningText
    {
        get => _thresholdWarningText;
        private set
        {
            if (SetField(ref _thresholdWarningText, value))
            {
                RaisePropertyChanged(nameof(HasThresholdWarning));
            }
        }
    }

    public bool HasThresholdWarning => ThresholdWarningText.Length > 0;

    public string InputText
    {
        get => _inputText;
        set => SetField(ref _inputText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public string StepsText
    {
        get => _stepsText;
        private set => SetField(ref _stepsText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetField(ref _errorText, value))
            {
                RaisePropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => ErrorText.Length > 0;

    /// <summary>
    /// 最近一次运行因网络类错误（<c>model.network</c>）失败时为真：界面据此显示“可重试”提示与重试入口。
    /// 其他失败（凭据缺失、限流、协议错误等）保持为假，不提供重试入口。
    /// </summary>
    public bool CanRetry
    {
        get => _canRetry;
        private set
        {
            if (SetField(ref _canRetry, value))
            {
                OnUi(RetryCommand.RaiseCanExecuteChanged);
            }
        }
    }

    /// <summary>可重试状态下的说明：告诉用户失败原因类别、原记录仍保留、重试会发起新的一次运行。</summary>
    public string RetryHintText
    {
        get => _retryHintText;
        private set => SetField(ref _retryHintText, value);
    }

    /// <summary>状态栏的变更集摘要；没有变更集时为“变更集：无”。</summary>
    public string ChangeSetSummaryText
    {
        get => _changeSetSummaryText;
        private set => SetField(ref _changeSetSummaryText, value);
    }

    /// <summary>状态栏的成本摘要：结算成本；未定价调用显式标注“未定价”，不显示为 0。</summary>
    public string CostSummaryText
    {
        get => _costSummaryText;
        private set => SetField(ref _costSummaryText, value);
    }

    public string WithdrawSummary
    {
        get => _withdrawSummary;
        private set
        {
            if (SetField(ref _withdrawSummary, value))
            {
                RaisePropertyChanged(nameof(HasWithdrawSummary));
            }
        }
    }

    public bool HasWithdrawSummary => WithdrawSummary.Length > 0;

    public string ConflictFilesText
    {
        get => _conflictFilesText;
        private set
        {
            if (SetField(ref _conflictFilesText, value))
            {
                RaisePropertyChanged(nameof(HasConflicts));
            }
        }
    }

    public bool HasConflicts => ConflictFilesText.Length > 0;

    public bool HasChangeSet
    {
        get => _hasChangeSet;
        private set => SetField(ref _hasChangeSet, value);
    }

    public bool CanWithdraw
    {
        get => _canWithdraw;
        private set
        {
            if (SetField(ref _canWithdraw, value))
            {
                OnUi(WithdrawCommand.RaiseCanExecuteChanged);
            }
        }
    }

    public bool IsWithdrawing
    {
        get => _isWithdrawing;
        private set
        {
            if (SetField(ref _isWithdrawing, value))
            {
                OnUi(WithdrawCommand.RaiseCanExecuteChanged);
            }
        }
    }

    public bool HasPendingApprovals => PendingApprovals.Count > 0;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                OnUi(() =>
                {
                    SendCommand.RaiseCanExecuteChanged();
                    NewSessionCommand.RaiseCanExecuteChanged();
                    AbortCommand.RaiseCanExecuteChanged();
                    RetryCommand.RaiseCanExecuteChanged();
                });
            }
        }
    }

    public SessionRow? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (!SetField(ref _selectedSession, value))
            {
                return;
            }

            OnUi(SendCommand.RaiseCanExecuteChanged);
            _ = LoadMessagesSafelyAsync();
        }
    }

    /// <summary>
    /// 界面通知统一走 UI 调度：运行期间的 await 用了 ConfigureAwait(false)，
    /// 延续可能落在线程池上，直接触发 PropertyChanged 会让绑定在非 UI 线程改控件而崩溃。
    /// </summary>
    protected override void RaisePropertyChanged(string? propertyName = null)
    {
        if (_ui.IsOnUiThread)
        {
            base.RaisePropertyChanged(propertyName);
            return;
        }

        _ui.Post(() => base.RaisePropertyChanged(propertyName));
    }

    /// <summary>在 UI 线程上执行界面更新；已在 UI 线程时同步执行，不改变调用方的时序语义。</summary>
    private void OnUi(Action action)
    {
        if (_ui.IsOnUiThread)
        {
            action();
            return;
        }

        _ui.Post(action);
    }

    /// <summary>整体替换集合内容：先在当前线程取好快照，再一次性落到 UI 线程，避免逐项跨线程通知。</summary>
    private void ApplyItems<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var rows = items as IReadOnlyList<T> ?? items.ToList();
        OnUi(() =>
        {
            target.Clear();
            foreach (var row in rows)
            {
                target.Add(row);
            }
        });
    }

    /// <summary>
    /// 把目录内容同步到档位行：按 Id 增删差异、已有行原地更新。
    /// 不整体 Clear 重建，避免 ComboBox 双向 SelectedItem 在集合清空时被写成 null（D7）。
    /// <paramref name="activeId"/> 为空时以目录的当前档位为准。
    /// </summary>
    private void SyncProviders(string? activeId = null)
    {
        if (_providers is null)
        {
            return;
        }

        var active = activeId ?? _providers.ActiveProviderId;
        var profiles = _providers.Profiles
            .OrderBy(profile => profile.Id, StringComparer.Ordinal)
            .ToList();

        OnUi(() =>
        {
            _syncingProviders = true;
            try
            {
                for (var index = Providers.Count - 1; index >= 0; index--)
                {
                    var row = Providers[index];
                    if (!profiles.Any(profile => string.Equals(profile.Id, row.Id, StringComparison.Ordinal)))
                    {
                        Providers.RemoveAt(index);
                    }
                }

                for (var index = 0; index < profiles.Count; index++)
                {
                    var profile = profiles[index];
                    var existing = Providers.FirstOrDefault(
                        row => string.Equals(row.Id, profile.Id, StringComparison.Ordinal));

                    if (existing is null)
                    {
                        Providers.Insert(Math.Min(index, Providers.Count), new ProviderRow(profile, false, _ui));
                    }
                    else
                    {
                        existing.Update(profile);
                    }
                }

                foreach (var row in Providers)
                {
                    row.IsActive = string.Equals(row.Id, active, StringComparison.Ordinal);
                }

                _selectedProvider = Providers.FirstOrDefault(
                    row => string.Equals(row.Id, active, StringComparison.Ordinal));
                _selectedSettingProvider = Providers.FirstOrDefault(
                    row => string.Equals(row.Id, _selectedSettingProvider?.Id, StringComparison.Ordinal));
            }
            finally
            {
                _syncingProviders = false;
            }

            RaisePropertyChanged(nameof(SelectedProvider));
            RaisePropertyChanged(nameof(SelectedSettingProvider));
            RaisePropertyChanged(nameof(ProviderSummaryText));
            RaisePropertyChanged(nameof(ShowProviderCapabilityWarning));
        });
    }

    /// <summary>
    /// 只切换当前档位：更新各行的“当前”标记与选中项，不重建集合。
    /// 这样 ComboBox 的 SelectedItem 始终指向集合里的同一个对象，不会出现空白显示。
    /// </summary>
    private void ApplyActiveProvider(string providerId)
    {
        OnUi(() =>
        {
            _syncingProviders = true;
            try
            {
                foreach (var row in Providers)
                {
                    row.IsActive = string.Equals(row.Id, providerId, StringComparison.Ordinal);
                }

                _selectedProvider = Providers.FirstOrDefault(
                    row => string.Equals(row.Id, providerId, StringComparison.Ordinal));
            }
            finally
            {
                _syncingProviders = false;
            }

            RaisePropertyChanged(nameof(SelectedProvider));
            RaisePropertyChanged(nameof(ProviderSummaryText));
            RaisePropertyChanged(nameof(ShowProviderCapabilityWarning));
        });
    }

    public void OpenSettings()
    {
        IsSettingsOpen = true;
        SettingsStatusText = string.Empty;
        SettingsErrorText = string.Empty;
        ThresholdStatusText = string.Empty;
        ThresholdErrorText = string.Empty;
        LoadWriteThresholds();

        if (_selectedSettingProvider is null && Providers.Count > 0)
        {
            SelectedSettingProvider = SelectedProvider ?? Providers[0];
        }
    }

    public void CloseSettings() => IsSettingsOpen = false;

    /// <summary>清空编辑表单，准备新增档位；默认开启工具调用，避免新档位误落为仅聊天。</summary>
    public void BeginNewProvider()
    {
        _selectedSettingProvider = null;
        RaisePropertyChanged(nameof(SelectedSettingProvider));
        IsNewProvider = true;
        EditProviderId = string.Empty;
        EditEndpoint = string.Empty;
        EditModel = string.Empty;
        EditCredentialRef = string.Empty;
        EditToolCalling = true;
        SettingsStatusText = string.Empty;
        SettingsErrorText = string.Empty;
    }

    private void LoadEditor(ProviderRow row)
    {
        IsNewProvider = false;
        EditProviderId = row.Id;
        EditEndpoint = row.Endpoint;
        EditModel = row.Model;
        EditCredentialRef = row.CredentialRef;
        EditToolCalling = row.IsToolCalling;
        SettingsStatusText = string.Empty;
        SettingsErrorText = string.Empty;
    }

    /// <summary>
    /// 校验并保存编辑中的档位。名称、端点、模型、凭据引用缺一不可；
    /// 只保存凭据引用名，密钥本身不进入配置。
    /// </summary>
    public bool SaveProvider()
    {
        if (_providers is null)
        {
            SettingsErrorText = "当前环境未启用档位设置。";
            return false;
        }

        var id = EditProviderId.Trim();
        var endpoint = EditEndpoint.Trim();
        var model = EditModel.Trim();
        var credentialRef = EditCredentialRef.Trim();

        if (id.Length == 0)
        {
            SettingsErrorText = "请填写档位名称（用于区分档位，例如 main）。";
            return false;
        }

        if (id.Any(char.IsWhiteSpace))
        {
            SettingsErrorText = "档位名称不能包含空格。";
            return false;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            SettingsErrorText = "端点必须是 http:// 或 https:// 开头的完整地址。";
            return false;
        }

        if (model.Length == 0)
        {
            SettingsErrorText = "请填写模型名称。";
            return false;
        }

        if (credentialRef.Length == 0)
        {
            SettingsErrorText = "请填写凭据引用名；密钥本身保存在系统凭据管理器，不要填在这里。";
            return false;
        }

        var existing = _providers.Profiles.FirstOrDefault(profile => profile.Id == id);
        if (IsNewProvider && existing is not null)
        {
            SettingsErrorText = $"档位「{id}」已存在，请换一个名称，或先在列表中选择它编辑。";
            return false;
        }

        if (!IsNewProvider && existing is null)
        {
            SettingsErrorText = "档位名称保存后不可修改；如需新名称，请先新增一个档位。";
            return false;
        }

        var capabilities = existing?.Capabilities ?? new ProviderCapabilities(ToolCalling: true);
        var profile = new ProviderProfile(
            id,
            existing?.Protocol ?? ProviderProtocol.OpenAiChat,
            endpoint,
            model,
            credentialRef,
            capabilities with { ToolCalling = EditToolCalling },
            existing?.Settings ?? new ProviderSettings());

        try
        {
            _providers.Save(profile);
        }
        catch (Exception)
        {
            SettingsErrorText = "保存失败，请检查设置文件是否可写。";
            return false;
        }

        // 保存只更新目录，不改变当前档位；当前档位只由顶部下拉或“设为当前”决定。
        SyncProviders();
        var saved = Providers.FirstOrDefault(row => row.Id == id);
        if (saved is not null)
        {
            SelectedSettingProvider = saved;
        }

        IsNewProvider = false;
        SettingsErrorText = string.Empty;
        SettingsStatusText = $"已保存档位「{id}」：只保存凭据引用，未保存密钥。";
        return true;
    }

    /// <summary>删除编辑中的档位；至少保留一个，删除当前档位时自动切到第一个剩余档位。</summary>
    public bool DeleteProvider()
    {
        if (_providers is null)
        {
            SettingsErrorText = "当前环境未启用档位设置。";
            return false;
        }

        var target = _selectedSettingProvider;
        if (target is null)
        {
            SettingsErrorText = "请先在列表中选择要删除的档位。";
            return false;
        }

        if (_providers.Profiles.Count <= 1)
        {
            SettingsErrorText = "至少保留一个档位，无法删除最后一个。";
            return false;
        }

        bool removed;
        try
        {
            removed = _providers.Remove(target.Id);
        }
        catch (Exception)
        {
            SettingsErrorText = "删除失败，请检查设置文件是否可写。";
            return false;
        }

        if (!removed)
        {
            SettingsErrorText = "删除失败：档位不存在，或至少需要保留一个档位。";
            return false;
        }

        var activeId = _providers.ActiveProviderId;
        _selectedSettingProvider = null;
        SyncProviders();

        var next = Providers.FirstOrDefault(row => row.Id == activeId) ?? Providers.FirstOrDefault();
        if (next is not null)
        {
            SelectedSettingProvider = next;
        }
        else
        {
            BeginNewProvider();
        }

        SettingsErrorText = string.Empty;
        SettingsStatusText = activeId is null
            ? $"已删除档位「{target.Id}」。"
            : $"已删除档位「{target.Id}」，当前档位：{activeId}。";
        return true;
    }

    /// <summary>把档位设为当前；只影响下一次模型调用，已存上下文不动。</summary>
    public bool SetActiveProvider(string providerId)
    {
        if (_providers is null)
        {
            SettingsErrorText = "当前环境未启用档位设置。";
            return false;
        }

        try
        {
            if (!_providers.SetActive(providerId))
            {
                SettingsErrorText = $"档位「{providerId}」不存在，无法设为当前。";
                return false;
            }
        }
        catch (Exception)
        {
            SettingsErrorText = "切换失败，请检查设置文件是否可写。";
            return false;
        }

        ApplyActiveProvider(providerId);
        var row = Providers.FirstOrDefault(item => item.Id == providerId);
        if (row is not null && !ReferenceEquals(_selectedSettingProvider, row))
        {
            SelectedSettingProvider = row;
        }

        SettingsErrorText = string.Empty;
        SettingsStatusText = $"当前档位已切换为「{providerId}」，下一次模型调用生效；已有会话上下文不受影响。";
        return true;
    }

    /// <summary>导出非敏感配置并返回写入路径；失败时返回 null 并在设置面板给出原因。</summary>
    public string? ExportProviders()
    {
        if (_providers is null)
        {
            SettingsErrorText = "当前环境未启用档位设置。";
            return null;
        }

        try
        {
            var path = _providers.ExportConfig();
            SettingsErrorText = string.Empty;
            SettingsStatusText = $"已导出 {_providers.Profiles.Count} 个档位（不含密钥）：{path}";
            return path;
        }
        catch (Exception)
        {
            SettingsErrorText = "导出失败，请检查导出目录是否可写。";
            return null;
        }
    }

    /// <summary>
    /// 读取当前写入阈值并回显到设置页。字段缺失或非法时按后端结果回退默认值，
    /// 只展示后端给出的回退说明，不写盘、不改当前运行已生效的阈值。
    /// </summary>
    public void LoadWriteThresholds()
    {
        if (_writeThresholds is null)
        {
            return;
        }

        WriteApprovalLoadResult result;
        try
        {
            result = _writeThresholds.Load();
        }
        catch (Exception)
        {
            ApplyThresholdFields(WriteApprovalThresholds.Default);
            ThresholdWarningText = string.Empty;
            ThresholdErrorText = "读取写入阈值失败，已显示默认值。";
            return;
        }

        ApplyThresholdFields(result.Thresholds);
        ThresholdWarningText = result.Warning ?? string.Empty;
    }

    /// <summary>
    /// 校验并保存写入阈值：解析与边界校验交给后端 <see cref="WriteApprovalThresholds"/>，
    /// 非法值就地提示且不调用保存，合法值经网关写入后提示“下一次运行生效”。
    /// </summary>
    public bool SaveWriteThresholds()
    {
        if (_writeThresholds is null)
        {
            ThresholdErrorText = "当前环境未启用写入阈值设置。";
            return false;
        }

        if (!WriteApprovalThresholds.TryParse(
                ThresholdFilesText,
                ThresholdLinesText,
                ThresholdBytesText,
                out var thresholds,
                out var parseError))
        {
            ThresholdStatusText = string.Empty;
            ThresholdErrorText = parseError ?? WriteApprovalThresholds.FilesErrorMessage;
            return false;
        }

        if (!_writeThresholds.TrySave(thresholds, out var saveError))
        {
            ThresholdStatusText = string.Empty;
            ThresholdErrorText = saveError ?? WriteApprovalThresholds.SaveFailedMessage;
            return false;
        }

        ApplyThresholdFields(thresholds);
        ThresholdWarningText = string.Empty;
        ThresholdErrorText = string.Empty;
        ThresholdStatusText = thresholds.RequiresApprovalForEveryWrite
            ? $"已保存写入阈值：{FormatThresholds(thresholds)}；任一维为 0，所有写入都需人工确认，"
                + "下一次运行生效（当前运行不受影响）。"
            : $"已保存写入阈值：{FormatThresholds(thresholds)}；下一次运行生效，当前运行不受影响。";
        return true;
    }

    /// <summary>恢复默认阈值并立即保存（默认 10 个文件 / 300 行 / 2097152 字节）。</summary>
    public bool RestoreWriteThresholdDefaults()
    {
        ApplyThresholdFields(WriteApprovalThresholds.Default);
        return SaveWriteThresholds();
    }

    private void ApplyThresholdFields(WriteApprovalThresholds thresholds)
    {
        ThresholdFilesText = FormatThreshold(thresholds.MaxAutoWriteFiles);
        ThresholdLinesText = FormatThreshold(thresholds.MaxAutoWriteLines);
        ThresholdBytesText = FormatThreshold(thresholds.MaxAutoWriteBytes);
    }

    private static string FormatThresholds(WriteApprovalThresholds thresholds)
        => $"{FormatThreshold(thresholds.MaxAutoWriteFiles)} 个文件 / "
            + $"{FormatThreshold(thresholds.MaxAutoWriteLines)} 行 / "
            + $"{FormatThreshold(thresholds.MaxAutoWriteBytes)} 字节";

    private static string FormatThreshold(int value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatThreshold(long value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 提交前的能力校验：档位未声明工具调用能力时直接拒绝，不发起运行、不发 HTTP 请求。
    /// 返回 null 表示可以提交。
    /// </summary>
    private string? ValidateProviderForSubmit()
    {
        if (_providers is null)
        {
            return null;
        }

        var active = _providers.ActiveProvider;
        if (active is null)
        {
            return "当前没有可用的 provider 档位，请先在“设置”中添加一个档位。";
        }

        if (active.Capabilities.ToolCalling)
        {
            return null;
        }

        return $"当前档位「{active.Id}」未声明工具调用能力，任务已拒绝提交，未发出任何模型请求。"
            + "请在顶部切换到支持工具调用的档位，或在“设置”中为该档位启用工具调用。";
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var rows = await RefreshSessionsCoreAsync(cancellationToken).ConfigureAwait(false);

        var first = _selectedSession ?? rows.FirstOrDefault();
        if (first is null)
        {
            return;
        }

        _selectedSession = first;
        RaisePropertyChanged(nameof(SelectedSession));
        OnUi(SendCommand.RaiseCanExecuteChanged);
        await LoadMessagesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task RefreshSessionsAsync(CancellationToken cancellationToken = default)
        => RefreshSessionsCoreAsync(cancellationToken);

    /// <summary>
    /// 读取会话列表并整体刷新集合；选中项按行快照判定，不依赖集合在 UI 线程上已应用，
    /// 因为后台线程刷新时集合更新是排到 UI 线程执行的。
    /// </summary>
    private async Task<IReadOnlyList<SessionRow>> RefreshSessionsCoreAsync(CancellationToken cancellationToken)
    {
        var selectedId = SelectedSession?.Session.Id;
        var sessions = await _store.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var rows = sessions
            .OrderByDescending(item => item.UpdatedAt)
            .Select(item => new SessionRow(item))
            .ToList();

        ApplyItems(Sessions, rows);

        if (selectedId is not null)
        {
            var match = rows.FirstOrDefault(row => row.Session.Id == selectedId);
            if (match is not null)
            {
                _selectedSession = match;
                RaisePropertyChanged(nameof(SelectedSession));
                OnUi(SendCommand.RaiseCanExecuteChanged);
            }
        }

        return rows;
    }

    public async Task LoadMessagesAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedSession is null)
        {
            OnUi(Messages.Clear);
            _currentRunId = null;
            ClearRetryState();
            await RefreshChangeSetAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var sessionId = SelectedSession.Session.Id;
        var replays = await _replays.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var latest = replays.LastOrDefault()?.Run;
        if (latest is not null)
        {
            _currentRunId = latest.Id;
            ApplyRun(latest);
            await ApplyRunDiagnosticAsync(latest, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ClearRetryState();
        }

        // 重试要用“当前会话最近一次用户输入”：从轨迹里取最后一条用户消息，重启后也能重试。
        var lastUserMessage = replays
            .SelectMany(replay => replay.Items)
            .LastOrDefault(item => item.Kind == ItemKind.UserMessage);
        if (lastUserMessage is not null)
        {
            var text = ExtractText(lastUserMessage);
            if (!string.IsNullOrWhiteSpace(text))
            {
                _lastPromptText = text;
            }
        }

        var rows = new List<MessageRow>();
        foreach (var replay in replays)
        {
            foreach (var item in replay.Items)
            {
                rows.Add(new MessageRow(FormatHeader(item), ExtractText(item), item.Kind == ItemKind.ToolResult));
            }
        }

        ApplyItems(Messages, rows);

        await RefreshChangeSetAsync(cancellationToken).ConfigureAwait(false);
        await RefreshCostAsync(cancellationToken).ConfigureAwait(false);
        await RefreshPendingApprovalsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>装载当前运行的成本汇总；未定价调用显式显示次数。</summary>
    public async Task RefreshCostAsync(CancellationToken cancellationToken = default)
    {
        if (_currentRunId is null)
        {
            CostSummaryText = "成本：未记录";
            return;
        }

        var summary = await _store.GetRunCostSummaryAsync(_currentRunId, cancellationToken).ConfigureAwait(false);
        CostSummaryText = FormatCost(summary);
    }

    private static string FormatCost(RunCostSummary? summary)
    {
        if (summary is null)
        {
            return "成本：未记录";
        }

        if (summary.PriceStatus == "none")
        {
            return "成本：无模型调用";
        }

        if (summary.CostSettledUsd is not { } value)
        {
            return $"成本 未定价（{summary.Calls} 次调用）";
        }

        var text = $"成本 ${value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)}";
        if (summary.UnpricedCalls > 0)
        {
            text += $" · 未定价 {summary.UnpricedCalls}/{summary.Calls} 次";
        }

        return text;
    }

    /// <summary>按当前运行装载变更集；无变更集时清空面板并显示“变更集：无”。</summary>
    public async Task RefreshChangeSetAsync(CancellationToken cancellationToken = default)
    {
        OnUi(ChangeSetFiles.Clear);

        ChangeSet? changeSet = null;
        if (_currentRunId is not null)
        {
            changeSet = await _changeSets.GetAsync(_currentRunId, cancellationToken).ConfigureAwait(false);
        }

        if (changeSet is null)
        {
            HasChangeSet = false;
            CanWithdraw = false;
            ChangeSetSummaryText = "变更集：无";
            WithdrawSummary = string.Empty;
            ConflictFilesText = string.Empty;
            OnUi(WithdrawFiles.Clear);
            return;
        }

        var files = await _changeSets.ListFilesAsync(changeSet.Id, cancellationToken).ConfigureAwait(false);
        ApplyItems(
            ChangeSetFiles,
            files
                .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .Select(item => new ChangeSetFileRow(item)));

        HasChangeSet = true;
        CanWithdraw = changeSet.Status is ChangeSetStatus.PendingReview or ChangeSetStatus.Reviewed;
        ChangeSetSummaryText =
            $"变更集：{changeSet.FileCount} 个文件 · +{changeSet.AddedLines} / -{changeSet.DeletedLines} · "
            + $"{DisplayFormat.Bytes(changeSet.Bytes)} · {DisplayFormat.ChangeSetStatusLabel(changeSet.Status)}";
    }

    /// <summary>把审批服务的挂起列表投影为界面行；弹窗可见性由 HasPendingApprovals 决定。</summary>
    public Task RefreshPendingApprovalsAsync(CancellationToken cancellationToken = default)
    {
        ApplyItems(
            PendingApprovals,
            _approvals.Pending.OrderBy(item => item.RequestedAt).Select(item => new ApprovalRow(item)));

        RaisePropertyChanged(nameof(HasPendingApprovals));
        OnUi(CancelApprovalsCommand.RaiseCanExecuteChanged);
        return Task.CompletedTask;
    }

    public async Task SendAsync()
    {
        if (IsBusy || SelectedSession is null)
        {
            return;
        }

        var prompt = InputText.Trim();
        if (prompt.Length == 0)
        {
            return;
        }

        // 能力校验先于运行入口：不满足时保留输入、给出原因，且不产生任何模型请求。
        var rejection = ValidateProviderForSubmit();
        if (rejection is not null)
        {
            StatusText = "提交被拒绝";
            ErrorText = rejection;
            return;
        }

        InputText = string.Empty;
        ErrorText = string.Empty;
        WithdrawSummary = string.Empty;
        ConflictFilesText = string.Empty;
        ClearRetryState();
        _lastPromptText = prompt;

        await ExecuteRunAsync(prompt, "运行中…").ConfigureAwait(false);
    }

    /// <summary>
    /// 重试上一次网络失败：以当前会话 + 最近一次用户输入发起一次全新的 Run。
    /// 只响应用户点击，不自动触发；失败的原 Run 原样保留，重试成功或再次失败都不会改写它。
    /// </summary>
    public async Task RetryAsync()
    {
        if (IsBusy || !CanRetry || SelectedSession is null)
        {
            return;
        }

        var prompt = _lastPromptText.Length > 0 ? _lastPromptText : ResolveLastPromptFromMessages();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            ErrorText = "找不到上一次的输入内容，无法重试；请重新输入任务后发送。";
            ClearRetryState();
            return;
        }

        _lastPromptText = prompt;
        ErrorText = string.Empty;
        ClearRetryState();
        await ExecuteRunAsync(prompt, "重试中…").ConfigureAwait(false);
    }

    /// <summary>重试兜底：从已展示的消息流里取最后一条用户输入。</summary>
    private string ResolveLastPromptFromMessages()
        => Messages.LastOrDefault(row => !row.IsTool && row.Header.StartsWith("UserMessage", StringComparison.Ordinal))?.Text
            ?? string.Empty;

    /// <summary>发起一次运行并刷新界面：发送与重试共用，只有入口状态文案不同。</summary>
    private async Task ExecuteRunAsync(string prompt, string runningStatus)
    {
        IsBusy = true;
        StatusText = runningStatus;

        using var runCancellation = new CancellationTokenSource();
        _runCancellation = runCancellation;
        using var pollCancellation = new CancellationTokenSource();
        var polling = PollWhileRunningAsync(pollCancellation.Token);

        try
        {
            var parentRunId = await ResolveContinuationParentAsync().ConfigureAwait(false);
            if (parentRunId is not null)
            {
                StatusText = "续跑中…";
            }

            var run = parentRunId is not null && _runner is IContinuationRunner continuation
                ? await continuation
                    .RunContinuationAsync(
                        SelectedSession!.Session.Id,
                        parentRunId,
                        prompt,
                        runCancellation.Token)
                    .ConfigureAwait(false)
                : await _runner
                    .RunAsync(SelectedSession!.Session.Id, prompt, runCancellation.Token)
                    .ConfigureAwait(false);
            _currentRunId = run.Id;
            ApplyRun(run);
            await ApplyRunDiagnosticAsync(run, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            StatusText = "运行 Aborted（用户中止）";
        }
        catch (Exception exception)
        {
            StatusText = $"运行失败：{exception.GetType().Name}";
            ErrorText = exception.Message;
        }
        finally
        {
            _runCancellation = null;
            pollCancellation.Cancel();
            try
            {
                await polling.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await LoadMessagesAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ErrorText = exception.Message;
            }

            IsBusy = false;
        }
    }

    public async Task NewSessionAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var session = await _sessions.CreateAsync($"新会话 {DateTime.Now:MM-dd HH:mm}").ConfigureAwait(false);
        var rows = await RefreshSessionsCoreAsync(CancellationToken.None).ConfigureAwait(false);

        var row = rows.FirstOrDefault(item => item.Session.Id == session.Id);
        if (row is not null)
        {
            _selectedSession = row;
            RaisePropertyChanged(nameof(SelectedSession));
            OnUi(SendCommand.RaiseCanExecuteChanged);
            await LoadMessagesAsync().ConfigureAwait(false);
        }
    }

    /// <summary>中止当前运行：取消运行令牌，并把该运行的挂起审批收口为“用户取消”。</summary>
    public async Task AbortAsync()
    {
        if (!IsBusy)
        {
            return;
        }

        StatusText = "正在中止…";
        _runCancellation?.Cancel();

        try
        {
            var runId = await ResolveCurrentRunIdAsync().ConfigureAwait(false);
            if (runId is not null)
            {
                await _approvals.CancelPendingAsync(runId).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }

        await RefreshPendingApprovalsAsync().ConfigureAwait(false);
    }

    public Task ApproveAsync(string approvalId) => DecideAsync(approvalId, ApprovalDecision.Approved);

    public Task DenyAsync(string approvalId) => DecideAsync(approvalId, ApprovalDecision.Denied);

    /// <summary>取消整批：逐项按拒绝处理（不中止运行，模型收到“审批未通过”的观察）。</summary>
    public async Task CancelApprovalsAsync()
    {
        var ids = PendingApprovals.Select(row => row.Id).ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        foreach (var id in ids)
        {
            await _approvals.DecideAsync(id, ApprovalDecision.Denied).ConfigureAwait(false);
        }

        await RefreshPendingApprovalsAsync().ConfigureAwait(false);
        StatusText = $"已取消 {ids.Length} 项写入确认（按拒绝处理）";
    }

    /// <summary>整体撤回当前运行的写入，并按文件展示还原 / 删除 / 冲突跳过。</summary>
    public async Task WithdrawAsync()
    {
        if (_currentRunId is null || IsWithdrawing)
        {
            return;
        }

        IsWithdrawing = true;
        WithdrawSummary = "正在撤回…";
        ConflictFilesText = string.Empty;
        OnUi(WithdrawFiles.Clear);

        try
        {
            var result = await _changeSets.WithdrawAsync(_currentRunId).ConfigureAwait(false);

            ApplyItems(WithdrawFiles, result.Files.Select(file => new WithdrawFileRow(file)));

            var restored = result.Files.Count(file => file.Outcome == "restored");
            var deleted = result.Files.Count(file => file.Outcome == "deleted");
            var conflicts = result.Files.Where(file => file.Outcome == "conflict").ToArray();

            WithdrawSummary = conflicts.Length == 0
                ? $"撤回完成：还原 {restored}，删除 {deleted}"
                : $"部分撤回：还原 {restored}，删除 {deleted}，跳过 {conflicts.Length}（外部修改）";
            ConflictFilesText = string.Join("；", conflicts.Select(file => file.Path));
        }
        catch (Exception exception)
        {
            WithdrawSummary = $"撤回失败：{exception.Message}";
            ErrorText = exception.Message;
        }
        finally
        {
            IsWithdrawing = false;
            await RefreshChangeSetAsync().ConfigureAwait(false);
        }
    }

    private async Task DecideAsync(string approvalId, ApprovalDecision decision)
    {
        var decided = await _approvals.DecideAsync(approvalId, decision).ConfigureAwait(false);
        if (!decided)
        {
            ErrorText = "该审批已失效（可能已被处理、超时或取消）";
        }

        await RefreshPendingApprovalsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 续跑判定：当前运行被启动恢复标记为 Interrupted 时，下一次发送作为续跑，ParentRunId 指向它；
    /// 已完成/失败/中止的运行不建父子关系，避免把普通追问误记成续跑。
    /// </summary>
    private async Task<string?> ResolveContinuationParentAsync()
    {
        if (_currentRunId is null)
        {
            return null;
        }

        var run = await _store.GetRunAsync(_currentRunId).ConfigureAwait(false);
        return run?.Status == RunStatus.Interrupted ? run.Id : null;
    }

    /// <summary>
    /// 运行中兜底定位当前 run：与回放入口同一排序（RunReplayService），不另行查询 ListRuns 再排序，
    /// 避免界面与回放对“最近一次运行”给出不同答案。
    /// </summary>
    private async Task<string?> ResolveCurrentRunIdAsync()
    {
        if (_currentRunId is not null)
        {
            return _currentRunId;
        }

        if (SelectedSession is null)
        {
            return null;
        }

        var latest = await _replays.FindLatestRunAsync(SelectedSession.Session.Id).ConfigureAwait(false);
        return latest?.Id;
    }

    private async Task LoadMessagesSafelyAsync()
    {
        try
        {
            await LoadMessagesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    /// <summary>运行期间整条刷新消息流、变更集与挂起审批，不做逐字增量。</summary>
    private async Task PollWhileRunningAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                await LoadMessagesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                ErrorText = exception.Message;
                return;
            }
        }
    }

    private void ApplyRun(Run run)
    {
        var terminal = run.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Interrupted
            or RunStatus.Aborted;
        var reason = terminal ? $"（{run.StopReason}）" : string.Empty;

        StatusText = $"运行 {run.Status}{reason}";
        StepsText = $"步数 {run.Steps} · tokens {run.TokensIn}/{run.TokensOut}";
    }

    /// <summary>
    /// 终态失败时把 RunFinished 载荷里的脱敏原因显示到错误栏；旧载荷没有诊断字段时保持原状。
    /// 桌面与 CLI 读的是同一份事件字段，不各自解析 stopReason。
    /// 只有错误码为 <c>model.network</c> 时进入可重试状态，其余失败不显示重试入口。
    /// </summary>
    private async Task ApplyRunDiagnosticAsync(Run run, CancellationToken cancellationToken)
    {
        if (run.StopReason != StopReason.FatalError)
        {
            ClearRetryState();
            return;
        }

        var events = await _store.ListEventsAsync(run.SessionId, 0, cancellationToken).ConfigureAwait(false);
        var payload = events
            .LastOrDefault(item => item.Type == EventType.RunFinished && item.RunId == run.Id)
            ?.PayloadJson;

        if (payload is null || !RunFinishedPayload.TryReadDiagnostic(payload, out var errorCode, out var message))
        {
            ClearRetryState();
            return;
        }

        ErrorText = string.IsNullOrWhiteSpace(errorCode)
            ? message ?? string.Empty
            : $"{errorCode}：{message}";

        if (string.Equals(errorCode, NetworkErrorCode, StringComparison.Ordinal))
        {
            EnterRetryState();
        }
        else
        {
            ClearRetryState();
        }
    }

    /// <summary>进入可重试状态：显示提示，重试命令恢复可用（仍需用户点击，不自动触发）。</summary>
    private void EnterRetryState()
    {
        RetryHintText = "网络连接中断，本次任务没有完成；已生成的步骤仍保留在记录中，检查网络后可重试。";
        CanRetry = true;
    }

    /// <summary>退出可重试状态：隐藏提示与重试入口。</summary>
    private void ClearRetryState()
    {
        RetryHintText = string.Empty;
        CanRetry = false;
    }

    private static string FormatHeader(Item item)
    {
        var compacted = item.ContextStatus == ItemContextStatus.Compacted ? " · 已压缩" : string.Empty;
        return $"{item.Kind} · {item.Role} · {item.CreatedAt.ToLocalTime():HH:mm:ss}{compacted}";
    }

    private static string ExtractText(Item item)
    {
        try
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "text", "summary", "message", "content" })
                {
                    if (document.RootElement.TryGetProperty(key, out var value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                    {
                        return value.GetString()!;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return item.PayloadJson.Length <= 4000 ? item.PayloadJson : item.PayloadJson[..4000] + "…";
    }
}

internal static class DisplayFormat
{
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes / (1024d * 1024d):0.##} MB"
    };

    public static string Shorten(string value) => value.Length <= 12 ? value : value[..12] + "…";

    public static string ChangeSetStatusLabel(ChangeSetStatus status) => status switch
    {
        ChangeSetStatus.PendingReview => "待复核",
        ChangeSetStatus.Reviewed => "已复核",
        ChangeSetStatus.Withdrawn => "已撤回",
        ChangeSetStatus.PartiallyWithdrawn => "部分撤回",
        _ => status.ToString()
    };
}

/// <summary>最小异步命令；UI 线程由 Avalonia 同步上下文保证。</summary>
public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;

    public AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public async void Execute(object? parameter) => await _execute().ConfigureAwait(true);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>带参数的最小异步命令，用于逐项批准 / 拒绝。</summary>
public sealed class AsyncCommand<T> : ICommand
{
    private readonly Func<T, Task> _execute;
    private readonly Func<T, bool>? _canExecute;

    public AsyncCommand(Func<T, Task> execute, Func<T, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter)
        => parameter is T value && (_canExecute?.Invoke(value) ?? true);

    public async void Execute(object? parameter)
    {
        if (parameter is T value)
        {
            await _execute(value).ConfigureAwait(true);
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
