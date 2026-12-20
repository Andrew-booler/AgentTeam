using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using AgentTeam.Core;
using AgentTeam.Runtime;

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
    private readonly IAgentStore _store;
    private readonly ISessionRunner _runner;
    private readonly ISessionCreator _sessions;
    private readonly IApprovalGateway _approvals;
    private readonly IChangeSetGateway _changeSets;
    private readonly RunReplayService _replays;
    private readonly string _readPolicyText;
    private readonly IUiDispatcher _ui;

    private SessionRow? _selectedSession;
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

    public MainWindowViewModel(
        IAgentStore store,
        ISessionRunner runner,
        ISessionCreator sessions,
        string readPolicyText,
        IApprovalGateway approvals,
        IChangeSetGateway changeSets,
        IUiDispatcher? ui = null)
    {
        _store = store;
        _runner = runner;
        _sessions = sessions;
        _readPolicyText = readPolicyText;
        _approvals = approvals;
        _changeSets = changeSets;
        _ui = ui ?? InlineUiDispatcher.Instance;
        _replays = new RunReplayService(store);

        SendCommand = new AsyncCommand(SendAsync, () => !IsBusy && SelectedSession is not null);
        NewSessionCommand = new AsyncCommand(NewSessionAsync, () => !IsBusy);
        AbortCommand = new AsyncCommand(AbortAsync, () => IsBusy);
        WithdrawCommand = new AsyncCommand(WithdrawAsync, () => CanWithdraw && !IsWithdrawing);
        ApproveCommand = new AsyncCommand<string>(ApproveAsync);
        DenyCommand = new AsyncCommand<string>(DenyAsync);
        CancelApprovalsCommand = new AsyncCommand(CancelApprovalsAsync, () => HasPendingApprovals);
    }

    public ObservableCollection<SessionRow> Sessions { get; } = [];

    public ObservableCollection<MessageRow> Messages { get; } = [];

    public ObservableCollection<ApprovalRow> PendingApprovals { get; } = [];

    public ObservableCollection<ChangeSetFileRow> ChangeSetFiles { get; } = [];

    public ObservableCollection<WithdrawFileRow> WithdrawFiles { get; } = [];

    public AsyncCommand SendCommand { get; }

    public AsyncCommand NewSessionCommand { get; }

    public AsyncCommand AbortCommand { get; }

    public AsyncCommand WithdrawCommand { get; }

    public AsyncCommand<string> ApproveCommand { get; }

    public AsyncCommand<string> DenyCommand { get; }

    public AsyncCommand CancelApprovalsCommand { get; }

    public string ReadPolicyText => _readPolicyText;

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

        InputText = string.Empty;
        ErrorText = string.Empty;
        WithdrawSummary = string.Empty;
        ConflictFilesText = string.Empty;

        IsBusy = true;
        StatusText = "运行中…";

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
                        SelectedSession.Session.Id,
                        parentRunId,
                        prompt,
                        runCancellation.Token)
                    .ConfigureAwait(false)
                : await _runner
                    .RunAsync(SelectedSession.Session.Id, prompt, runCancellation.Token)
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
    /// </summary>
    private async Task ApplyRunDiagnosticAsync(Run run, CancellationToken cancellationToken)
    {
        if (run.StopReason != StopReason.FatalError)
        {
            return;
        }

        var events = await _store.ListEventsAsync(run.SessionId, 0, cancellationToken).ConfigureAwait(false);
        var payload = events
            .LastOrDefault(item => item.Type == EventType.RunFinished && item.RunId == run.Id)
            ?.PayloadJson;

        if (payload is null || !RunFinishedPayload.TryReadDiagnostic(payload, out var errorCode, out var message))
        {
            return;
        }

        ErrorText = string.IsNullOrWhiteSpace(errorCode)
            ? message ?? string.Empty
            : $"{errorCode}：{message}";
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
