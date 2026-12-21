using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// 视图模型状态映射：会话装载、条目排序与文本提取、运行状态映射、新建会话、
/// 变更集面板与撤回结果、审批列表与决策、中止路径。
/// </summary>
public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-vm-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;

    public MainWindowViewModelTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Initialize_loads_sessions_and_first_session_messages()
    {
        var older = await CreateSessionAsync("旧会话", DateTimeOffset.UtcNow.AddMinutes(-10));
        await CreateSessionAsync("新会话", DateTimeOffset.UtcNow);

        var run = await CreateRunAsync(older, RunStatus.Completed, steps: 1);
        await AppendItemAsync(run, 1, ItemKind.UserMessage, "user", """{"text":"你好"}""");
        await AppendItemAsync(run, 2, ItemKind.AssistantMessage, "assistant", """{"text":"收到"}""");

        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.Sessions.Count);
        Assert.Equal("新会话", viewModel.Sessions[0].Title);
        Assert.Equal("新会话", viewModel.SelectedSession?.Title);
        Assert.Equal("变更集：无", viewModel.ChangeSetSummaryText);
        Assert.False(viewModel.HasChangeSet);
    }

    [Fact]
    public async Task Loading_session_projects_items_in_seq_order_with_text_and_compacted_flag()
    {
        var session = await CreateSessionAsync("投影", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Completed, steps: 2);

        await AppendItemAsync(run, 2, ItemKind.AssistantMessage, "assistant", """{"text":"第二步"}""");
        await AppendItemAsync(
            run,
            1,
            ItemKind.ToolResult,
            "tool",
            """{"text":"工具输出","ok":true}""",
            ItemContextStatus.Compacted,
            compactedBy: "summary-1");

        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.Messages.Count);
        Assert.Equal("工具输出", viewModel.Messages[0].Text);
        Assert.True(viewModel.Messages[0].IsTool);
        Assert.Contains("已压缩", viewModel.Messages[0].Header);
        Assert.Equal("第二步", viewModel.Messages[1].Text);
    }

    [Fact]
    public async Task Send_maps_completed_run_to_status_bar_and_clears_input()
    {
        var session = await CreateSessionAsync("发送", DateTimeOffset.UtcNow);
        var viewModel = CreateViewModel(
            new FakeRunner(RunFor(session, RunStatus.Completed, StopReason.Completed, steps: 3, tokensIn: 11, tokensOut: 22)));
        await viewModel.InitializeAsync();

        viewModel.InputText = "列一下目录";
        await viewModel.SendAsync();

        Assert.Equal(string.Empty, viewModel.InputText);
        Assert.Contains("Completed", viewModel.StatusText);
        Assert.Contains("步数 3", viewModel.StepsText);
        Assert.Contains("11/22", viewModel.StepsText);
        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task Send_maps_failed_run_and_exposes_stop_reason()
    {
        var session = await CreateSessionAsync("失败", DateTimeOffset.UtcNow);
        var viewModel = CreateViewModel(
            new FakeRunner(RunFor(session, RunStatus.Failed, StopReason.MaxSteps, steps: 20)));
        await viewModel.InitializeAsync();

        viewModel.InputText = "一直做";
        await viewModel.SendAsync();

        Assert.Contains("Failed", viewModel.StatusText);
        Assert.Contains("MaxSteps", viewModel.StatusText);
    }

    [Fact]
    public async Task New_session_creates_selects_and_persists()
    {
        await CreateSessionAsync("已有", DateTimeOffset.UtcNow);
        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        await viewModel.NewSessionAsync();

        Assert.Equal(2, viewModel.Sessions.Count);
        Assert.StartsWith("新会话", viewModel.SelectedSession?.Title);
        Assert.Contains(
            await _store.ListSessionsAsync(),
            session => session.Id == viewModel.SelectedSession!.Session.Id);
    }

    [Fact]
    public async Task ChangeSet_panel_maps_files_totals_and_status()
    {
        var session = await CreateSessionAsync("变更", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Completed, steps: 2);

        var changeSet = new ChangeSet(
            Guid.NewGuid().ToString("N"),
            run.Id,
            session.Id,
            ChangeSetStatus.PendingReview,
            FileCount: 2,
            AddedLines: 5,
            DeletedLines: 3,
            Bytes: 1536,
            CreatedAt: DateTimeOffset.UtcNow);

        await _store.CreateChangeSetAsync(changeSet);
        await _store.AppendChangeSetFileAsync(new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            Path.Combine(_root, "a.txt"),
            WriteOperation.Overwrite,
            ExistedBefore: true,
            SnapshotRef: "snapshot-a",
            BeforeHash: "before-a",
            AfterHash: "after-a",
            AddedLines: 3,
            DeletedLines: 1,
            Bytes: 512));
        await _store.AppendChangeSetFileAsync(new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            Path.Combine(_root, "b.txt"),
            WriteOperation.Create,
            ExistedBefore: false,
            SnapshotRef: null,
            BeforeHash: null,
            AfterHash: "after-b",
            AddedLines: 2,
            DeletedLines: 2,
            Bytes: 1024));

        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasChangeSet);
        Assert.True(viewModel.CanWithdraw);
        Assert.Equal(2, viewModel.ChangeSetFiles.Count);
        Assert.Contains("2 个文件", viewModel.ChangeSetSummaryText);
        Assert.Contains("+5 / -3", viewModel.ChangeSetSummaryText);
        Assert.Contains("1.5 KB", viewModel.ChangeSetSummaryText);
        Assert.Contains("待复核", viewModel.ChangeSetSummaryText);

        var created = viewModel.ChangeSetFiles.Single(row => row.FileName == "b.txt");
        Assert.Contains("+2 / -2", created.StatsText);
        Assert.Contains("运行前不存在", created.DetailText);
        Assert.Contains("新建", created.DetailText);
        Assert.Contains("无写入前快照", created.DetailText);

        var overwritten = viewModel.ChangeSetFiles.Single(row => row.FileName == "a.txt");
        Assert.Contains("写入前已存在", overwritten.DetailText);
        Assert.Contains("快照", overwritten.DetailText);
    }

    [Fact]
    public async Task Withdraw_maps_restored_deleted_and_conflict_results()
    {
        var session = await CreateSessionAsync("撤回", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Completed, steps: 1);

        var workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(workspace);
        var restoredPath = Path.Combine(workspace, "restored.txt");
        var deletedPath = Path.Combine(workspace, "deleted.txt");
        var conflictPath = Path.Combine(workspace, "conflict.txt");

        await File.WriteAllTextAsync(restoredPath, "agent\n");
        await File.WriteAllTextAsync(deletedPath, "new\n");
        await File.WriteAllTextAsync(conflictPath, "human\n");

        var artifacts = new SqliteArtifactStore(new StoreOptions(_root));
        var snapshot = await artifacts.SaveAsync(run.Id, Encoding.UTF8.GetBytes("original\n"));

        var changeSet = new ChangeSet(
            Guid.NewGuid().ToString("N"),
            run.Id,
            session.Id,
            ChangeSetStatus.PendingReview,
            FileCount: 3,
            AddedLines: 3,
            DeletedLines: 1,
            Bytes: 32,
            CreatedAt: DateTimeOffset.UtcNow);

        await _store.CreateChangeSetAsync(changeSet);
        await _store.AppendChangeSetFileAsync(new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            restoredPath,
            WriteOperation.Overwrite,
            ExistedBefore: true,
            SnapshotRef: snapshot.Id,
            BeforeHash: Sha256("original\n"),
            AfterHash: Sha256("agent\n"),
            AddedLines: 1,
            DeletedLines: 1,
            Bytes: 6));
        await _store.AppendChangeSetFileAsync(new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            deletedPath,
            WriteOperation.Create,
            ExistedBefore: false,
            SnapshotRef: null,
            BeforeHash: null,
            AfterHash: Sha256("new\n"),
            AddedLines: 1,
            DeletedLines: 0,
            Bytes: 4));
        await _store.AppendChangeSetFileAsync(new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            conflictPath,
            WriteOperation.Create,
            ExistedBefore: false,
            SnapshotRef: null,
            BeforeHash: null,
            AfterHash: Sha256("agent\n"),
            AddedLines: 1,
            DeletedLines: 0,
            Bytes: 6));

        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        await viewModel.WithdrawAsync();

        Assert.Equal(3, viewModel.WithdrawFiles.Count);
        Assert.Contains(viewModel.WithdrawFiles, row => row.OutcomeText == "已还原");
        Assert.Contains(viewModel.WithdrawFiles, row => row.OutcomeText == "已删除");
        Assert.Contains(viewModel.WithdrawFiles, row => row.OutcomeText == "跳过（外部修改）");
        Assert.Contains("部分撤回", viewModel.WithdrawSummary);
        Assert.True(viewModel.HasConflicts);
        Assert.Contains("conflict.txt", viewModel.ConflictFilesText);
        Assert.DoesNotContain("restored.txt", viewModel.ConflictFilesText);

        Assert.Equal("original\n", await File.ReadAllTextAsync(restoredPath));
        Assert.False(File.Exists(deletedPath));
        Assert.Equal("human\n", await File.ReadAllTextAsync(conflictPath));

        Assert.Contains("部分撤回", viewModel.ChangeSetSummaryText);
        Assert.False(viewModel.CanWithdraw);
    }

    [Fact]
    public async Task Pending_approvals_project_to_rows_and_cancel_all_denies_each()
    {
        var session = await CreateSessionAsync("审批", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Acting, steps: 1);

        var approvals = new FakeApprovalGateway();
        approvals.Add(ApprovalFor(run, "a1", Path.Combine(_root, "x.txt")));
        approvals.Add(ApprovalFor(run, "a2", Path.Combine(_root, "y.txt")));

        var viewModel = CreateViewModel(approvals: approvals);
        await viewModel.InitializeAsync();
        await viewModel.RefreshPendingApprovalsAsync();

        Assert.True(viewModel.HasPendingApprovals);
        Assert.Equal(2, viewModel.PendingApprovals.Count);
        Assert.Contains("write_file", viewModel.PendingApprovals[0].Title);
        Assert.Contains("append", viewModel.PendingApprovals[0].Title);
        Assert.True(viewModel.CancelApprovalsCommand.CanExecute(null));

        await viewModel.CancelApprovalsAsync();

        Assert.Equal(2, approvals.Decisions.Count);
        Assert.All(approvals.Decisions, item => Assert.Equal(ApprovalDecision.Denied, item.Decision));
        Assert.False(viewModel.HasPendingApprovals);
        Assert.Contains("已取消 2 项", viewModel.StatusText);
    }

    [Fact]
    public async Task Approve_and_deny_record_decisions_and_refresh_pending()
    {
        var session = await CreateSessionAsync("决策", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Acting, steps: 1);

        var approvals = new FakeApprovalGateway();
        approvals.Add(ApprovalFor(run, "a1", Path.Combine(_root, "p.txt")));
        approvals.Add(ApprovalFor(run, "a2", Path.Combine(_root, "q.txt")));

        var viewModel = CreateViewModel(approvals: approvals);
        await viewModel.InitializeAsync();
        await viewModel.RefreshPendingApprovalsAsync();

        await viewModel.ApproveAsync("a1");
        await viewModel.DenyAsync("a2");

        Assert.Contains(approvals.Decisions, item => item.Id == "a1" && item.Decision == ApprovalDecision.Approved);
        Assert.Contains(approvals.Decisions, item => item.Id == "a2" && item.Decision == ApprovalDecision.Denied);
        Assert.Empty(viewModel.PendingApprovals);
        Assert.False(viewModel.HasPendingApprovals);
    }

    [Fact]
    public async Task Cost_summary_flags_unpriced_calls()
    {
        var session = await CreateSessionAsync("成本", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Completed, steps: 1);

        var costs = new CostService(_store);
        await costs.RecordAsync(
            run,
            1,
            ModelCallPurpose.Main,
            "prov",
            "unpriced-model",
            "digest",
            new ModelUsage(100, 10),
            latencyMs: 5,
            attempts: 1);
        await costs.SettleAsync(run, "Completed");

        var viewModel = CreateViewModel();
        await viewModel.InitializeAsync();

        Assert.Contains("未定价", viewModel.CostSummaryText);
    }

    [Fact]
    public async Task Abort_cancels_running_operation_and_pending_approvals()
    {
        var session = await CreateSessionAsync("中止", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Acting, steps: 1);

        var approvals = new FakeApprovalGateway();
        approvals.Add(ApprovalFor(run, "a1", Path.Combine(_root, "z.txt")));

        var runner = new CancellableRunner(_store, run);
        var viewModel = CreateViewModel(runner, approvals);
        await viewModel.InitializeAsync();
        await viewModel.RefreshPendingApprovalsAsync();
        Assert.True(viewModel.HasPendingApprovals);

        viewModel.InputText = "执行写入";
        var sending = viewModel.SendAsync();
        await runner.Started.Task;

        Assert.True(viewModel.IsBusy);
        Assert.True(viewModel.AbortCommand.CanExecute(null));

        await viewModel.AbortAsync();
        await sending;

        Assert.Contains("Aborted", viewModel.StatusText);
        Assert.Contains(run.Id, approvals.CanceledRuns);
        Assert.False(viewModel.HasPendingApprovals);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Send_after_interrupted_run_uses_continuation_with_parent_run_id()
    {
        var session = await CreateSessionAsync("续跑", DateTimeOffset.UtcNow);
        var interrupted = RunFor(session, RunStatus.Interrupted, StopReason.Interrupted, steps: 2);
        await _store.CreateRunAsync(interrupted);

        var runner = new RecordingRunner(RunFor(session, RunStatus.Completed, StopReason.Completed, steps: 3));
        var viewModel = CreateViewModel(runner);
        await viewModel.InitializeAsync();

        viewModel.InputText = "继续上次的任务";
        await viewModel.SendAsync();

        Assert.False(runner.DirectRunCalled);
        Assert.Equal(interrupted.Id, runner.ParentRunId);
        Assert.Equal(session.Id, runner.SessionId);
    }

    [Fact]
    public async Task Send_after_completed_run_starts_plain_run_without_parent()
    {
        var session = await CreateSessionAsync("追问", DateTimeOffset.UtcNow);
        var completed = RunFor(session, RunStatus.Completed, StopReason.Completed, steps: 1);
        await _store.CreateRunAsync(completed);

        var runner = new RecordingRunner(RunFor(session, RunStatus.Completed, StopReason.Completed, steps: 2));
        var viewModel = CreateViewModel(runner);
        await viewModel.InitializeAsync();

        viewModel.InputText = "另一个任务";
        await viewModel.SendAsync();

        Assert.True(runner.DirectRunCalled);
        Assert.Null(runner.ParentRunId);
    }

    [Fact]
    public async Task Abort_during_first_run_falls_back_to_latest_run_from_replay()
    {
        var session = await CreateSessionAsync("兜底", DateTimeOffset.UtcNow);

        var approvals = new FakeApprovalGateway();
        var runner = new InFlightRunner(_store, session);
        var viewModel = CreateViewModel(runner, approvals);
        await viewModel.InitializeAsync();

        // 会话此前没有运行：_currentRunId 为空，中止必须走与回放同序的兜底查询。
        viewModel.InputText = "开始";
        var sending = viewModel.SendAsync();
        await runner.Started.Task;

        await viewModel.AbortAsync();
        await sending;

        Assert.Contains(runner.RunId, approvals.CanceledRuns);
        Assert.False(viewModel.IsBusy);
    }

    /// <summary>
    /// 提交任务后，界面状态（IsBusy、状态栏、消息集合）必须回到 UI 线程再发通知。
    /// 修复前 SendAsync 的延续落在线程池上，IsBusy 通知直接触发 CanExecuteChanged，
    /// Avalonia 读取 Button.Command 时校验线程失败，进程退出码 134。
    /// </summary>
    [Fact]
    public async Task Send_dispatches_ui_state_updates_back_to_the_ui_thread()
    {
        var session = await CreateSessionAsync("跨线程", DateTimeOffset.UtcNow);
        var run = await CreateRunAsync(session, RunStatus.Completed, steps: 1);
        await AppendItemAsync(run, 1, ItemKind.AssistantMessage, "assistant", """{"text":"完成"}""");

        using var ui = new ThreadedUiDispatcher();
        var viewModel = CreateViewModel(new DelayedRunner(run), ui: ui);
        await viewModel.InitializeAsync();
        await ui.WaitForIdleAsync();
        ui.Reset();

        var isBusyNotifyThread = 0;
        var offUiThreadNotifications = new List<string>();
        viewModel.PropertyChanged += (_, args) =>
        {
            ui.RecordCallbackThread();
            if (!ui.IsOnUiThread)
            {
                offUiThreadNotifications.Add(args.PropertyName ?? string.Empty);
            }

            if (args.PropertyName == nameof(MainWindowViewModel.IsBusy))
            {
                isBusyNotifyThread = Environment.CurrentManagedThreadId;
            }
        };
        viewModel.Messages.CollectionChanged += (_, _) => ui.RecordCallbackThread();

        viewModel.InputText = "列一下目录";
        await viewModel.SendAsync();
        await ui.WaitForIdleAsync();

        Assert.Empty(offUiThreadNotifications);
        Assert.Equal(0, ui.ForeignCallbackCount);
        Assert.Equal(ui.UiThreadId, isBusyNotifyThread);
        Assert.True(ui.ForeignPostCount > 0);
        Assert.False(viewModel.IsBusy);
        Assert.Contains("Completed", viewModel.StatusText);
        Assert.Single(viewModel.Messages);
        Assert.Equal(string.Empty, viewModel.InputText);
    }

    /// <summary>
    /// 写入阈值区块的视图模型用例：默认值回显、非法值就地拒绝且不写盘、保存后读取一致、
    /// 恢复默认、0 的提示与保存、后台线程通知经 IUiDispatcher 回到 UI 线程。
    /// 校验规则与文案来自后端 <c>WriteApprovalThresholds</c>，用例只断言界面不回写一套规则。
    /// </summary>
    [Fact]
    public void Thresholds_show_defaults_when_settings_file_has_no_write_approval_section()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        var viewModel = CreateViewModel(
            writeThresholds: new StoreWriteThresholdGateway(new TrustedSettingsStore(settingsPath)));

        Assert.Equal("10", viewModel.ThresholdFilesText);
        Assert.Equal("300", viewModel.ThresholdLinesText);
        Assert.Equal("2097152", viewModel.ThresholdBytesText);
        Assert.Equal("0 = 所有写入都需确认（关闭会话豁免）", viewModel.ThresholdZeroHint);
        Assert.False(viewModel.HasThresholdWarning);
        Assert.False(viewModel.HasThresholdError);
        Assert.False(File.Exists(settingsPath));
    }

    [Theory]
    [InlineData("1001", null, null, WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("-1", null, null, WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("2.5", null, null, WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("", null, null, WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData(null, "100001", null, WriteApprovalThresholds.LinesErrorMessage)]
    [InlineData(null, null, "1073741825", WriteApprovalThresholds.BytesErrorMessage)]
    public void Invalid_thresholds_are_rejected_with_backend_message_and_not_written(
        string? files,
        string? lines,
        string? bytes,
        string expectedMessage)
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(settingsPath, """{"readAccess":{"mode":"DenyOutside","allowlistDirectories":[]}}""");
        var before = File.ReadAllText(settingsPath);
        var viewModel = CreateViewModel(
            writeThresholds: new StoreWriteThresholdGateway(new TrustedSettingsStore(settingsPath)));

        if (files is not null)
        {
            viewModel.ThresholdFilesText = files;
        }

        if (lines is not null)
        {
            viewModel.ThresholdLinesText = lines;
        }

        if (bytes is not null)
        {
            viewModel.ThresholdBytesText = bytes;
        }

        Assert.False(viewModel.SaveWriteThresholds());
        Assert.Equal(expectedMessage, viewModel.ThresholdErrorText);
        Assert.True(viewModel.HasThresholdError);
        Assert.False(viewModel.HasThresholdStatus);
        Assert.Equal(before, File.ReadAllText(settingsPath));
        Assert.Equal(
            WriteApprovalThresholds.Default,
            new TrustedSettingsStore(settingsPath).LoadWriteApproval().Thresholds);
    }

    [Fact]
    public void Saving_thresholds_persists_values_and_keeps_read_access_section()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(settingsPath, """{"readAccess":{"mode":"DenyOutside","allowlistDirectories":[]}}""");
        var store = new TrustedSettingsStore(settingsPath);
        var viewModel = CreateViewModel(writeThresholds: new StoreWriteThresholdGateway(store));

        viewModel.ThresholdFilesText = "3";
        viewModel.ThresholdLinesText = "50";
        viewModel.ThresholdBytesText = "1024";

        Assert.True(viewModel.SaveWriteThresholds());
        Assert.False(viewModel.HasThresholdError);
        Assert.Contains("下一次运行生效", viewModel.ThresholdStatusText);

        var reloaded = new TrustedSettingsStore(settingsPath).LoadWriteApproval();
        Assert.Equal(new WriteApprovalThresholds(3, 50, 1024), reloaded.Thresholds);
        Assert.Equal(ReadAccessMode.DenyOutside, store.LoadReadPolicy().Mode);

        var second = CreateViewModel(
            writeThresholds: new StoreWriteThresholdGateway(new TrustedSettingsStore(settingsPath)));
        Assert.Equal("3", second.ThresholdFilesText);
        Assert.Equal("50", second.ThresholdLinesText);
        Assert.Equal("1024", second.ThresholdBytesText);
    }

    [Fact]
    public void Restore_defaults_writes_default_thresholds()
    {
        var gateway = new FakeWriteThresholdGateway(new WriteApprovalThresholds(0, 0, 0));
        var viewModel = CreateViewModel(writeThresholds: gateway);

        Assert.Equal("0", viewModel.ThresholdFilesText);

        Assert.True(viewModel.RestoreWriteThresholdDefaults());

        Assert.Equal(WriteApprovalThresholds.Default, gateway.Current);
        Assert.Equal("10", viewModel.ThresholdFilesText);
        Assert.Equal("300", viewModel.ThresholdLinesText);
        Assert.Equal("2097152", viewModel.ThresholdBytesText);
        Assert.Contains("下一次运行生效", viewModel.ThresholdStatusText);
    }

    [Fact]
    public void Zero_threshold_is_saved_and_explains_every_write_needs_approval()
    {
        var gateway = new FakeWriteThresholdGateway(WriteApprovalThresholds.Default);
        var viewModel = CreateViewModel(writeThresholds: gateway);

        viewModel.ThresholdFilesText = "0";

        Assert.True(viewModel.SaveWriteThresholds());
        Assert.Equal(new WriteApprovalThresholds(0, 300, 2097152), gateway.Current);
        Assert.Contains("所有写入都需人工确认", viewModel.ThresholdStatusText);
        Assert.Contains("下一次运行生效", viewModel.ThresholdStatusText);
        Assert.Equal("0 = 所有写入都需确认（关闭会话豁免）", viewModel.ThresholdZeroHint);
    }

    /// <summary>
    /// 阈值回显可能在后台线程触发（设置面板刷新/文件读取），
    /// 属性通知必须经 IUiDispatcher 回到 UI 线程，不能在调用线程就地发。
    /// </summary>
    [Fact]
    public async Task Thresholds_loaded_on_background_thread_notify_via_ui_dispatcher()
    {
        var gateway = new FakeWriteThresholdGateway(WriteApprovalThresholds.Default);
        using var ui = new ThreadedUiDispatcher();
        var viewModel = CreateViewModel(writeThresholds: gateway, ui: ui);
        await ui.WaitForIdleAsync();
        ui.Reset();

        gateway.Current = new WriteApprovalThresholds(7, 70, 700);
        var offUiThreadNotifications = new List<string>();
        viewModel.PropertyChanged += (_, args) =>
        {
            ui.RecordCallbackThread();
            if (!ui.IsOnUiThread)
            {
                offUiThreadNotifications.Add(args.PropertyName ?? string.Empty);
            }
        };

        await Task.Run(viewModel.LoadWriteThresholds);
        await ui.WaitForIdleAsync();

        Assert.Empty(offUiThreadNotifications);
        Assert.Equal(0, ui.ForeignCallbackCount);
        Assert.True(ui.ForeignPostCount > 0);
        Assert.Equal("7", viewModel.ThresholdFilesText);
        Assert.Equal("70", viewModel.ThresholdLinesText);
        Assert.Equal("700", viewModel.ThresholdBytesText);
    }

    private MainWindowViewModel CreateViewModel(
        ISessionRunner? runner = null,
        FakeApprovalGateway? approvals = null,
        IUiDispatcher? ui = null,
        IWriteThresholdGateway? writeThresholds = null)
    {
        var service = new ChangeSetService(_store, new SqliteArtifactStore(new StoreOptions(_root)));

        return new MainWindowViewModel(
            _store,
            runner ?? new FakeRunner(null),
            new StoreSessionCreator(_store, _root),
            "读取档位：DenyOutside",
            approvals ?? new FakeApprovalGateway(),
            new StoreChangeSetGateway(_store, service),
            ui,
            writeThresholds: writeThresholds);
    }

    private async Task<Session> CreateSessionAsync(string title, DateTimeOffset updatedAt)
    {
        var session = new Session(
            Guid.NewGuid().ToString("N"),
            title,
            _root,
            updatedAt.AddMinutes(-1),
            updatedAt);

        await _store.CreateSessionAsync(session);
        return session;
    }

    private async Task<Run> CreateRunAsync(Session session, RunStatus status, int steps)
    {
        var run = RunFor(session, status, StopReason.Completed, steps, 0, 0);
        await _store.CreateRunAsync(run);
        return run;
    }

    private static Run RunFor(
        Session session,
        RunStatus status,
        StopReason stopReason,
        int steps,
        long tokensIn = 0,
        long tokensOut = 0)
    {
        var now = DateTimeOffset.UtcNow;
        return new Run(
            Guid.NewGuid().ToString("N"),
            session.Id,
            status,
            now,
            status is RunStatus.Completed or RunStatus.Failed ? now : null,
            stopReason,
            steps,
            tokensIn,
            tokensOut,
            0m);
    }

    private Task AppendItemAsync(
        Run run,
        long seq,
        ItemKind kind,
        string role,
        string payloadJson,
        ItemContextStatus contextStatus = ItemContextStatus.Active,
        string? compactedBy = null)
        => _store.AppendItemAsync(new Item(
            Guid.NewGuid().ToString("N"),
            run.Id,
            seq,
            kind,
            role,
            payloadJson,
            TokenEstimate: 8,
            AgentId: "main",
            CreatedAt: DateTimeOffset.UtcNow,
            OriginInvocationId: null,
            ContextStatus: contextStatus,
            CompactedByItemId: compactedBy));

    private static ApprovalRequest ApprovalFor(Run run, string id, string path)
        => new(
            id,
            run.Id,
            "write_file",
            ToolRisk.Write,
            new ApprovalScope("write_file", path, "append"),
            """{"path":"x.txt","content":"1","mode":"append"}""",
            "hash-" + id,
            """{"path":"x.txt","content":"1","mode":"append"}""",
            DateTimeOffset.UtcNow);

    private static string Sha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>在线程池上完成，让 SendAsync 的延续真正脱离调用线程，复现跨线程更新路径。</summary>
    private sealed class DelayedRunner(Run result) : ISessionRunner
    {
        public async Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>
    /// 单线程 UI 调度替身：所有排队的界面更新都在同一个工作线程上执行，
    /// 用来验证视图模型把后台线程产生的通知交回 UI 线程，而不是就地触发。
    /// </summary>
    private sealed class ThreadedUiDispatcher : IUiDispatcher, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _worker;
        private int _foreignPostCount;

        public ThreadedUiDispatcher()
        {
            using var ready = new ManualResetEventSlim();
            _worker = new Thread(() =>
            {
                UiThreadId = Environment.CurrentManagedThreadId;
                ready.Set();
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    action();
                }
            })
            {
                IsBackground = true,
                Name = "fake-ui-thread"
            };

            _worker.Start();
            ready.Wait();
        }

        public int UiThreadId { get; private set; }

        public int ForeignPostCount => Volatile.Read(ref _foreignPostCount);

        private List<int> ForeignCallbackThreads { get; } = [];

        public int ForeignCallbackCount
        {
            get
            {
                lock (ForeignCallbackThreads)
                {
                    return ForeignCallbackThreads.Count;
                }
            }
        }

        public bool IsOnUiThread => Environment.CurrentManagedThreadId == UiThreadId;

        public void Post(Action action)
        {
            if (IsOnUiThread)
            {
                action();
                return;
            }

            Interlocked.Increment(ref _foreignPostCount);
            _queue.Add(action);
        }

        public void RecordCallbackThread()
        {
            var threadId = Environment.CurrentManagedThreadId;
            if (threadId == UiThreadId)
            {
                return;
            }

            lock (ForeignCallbackThreads)
            {
                ForeignCallbackThreads.Add(threadId);
            }
        }

        public Task WaitForIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() => idle.SetResult());
            return idle.Task;
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _foreignPostCount, 0);
            lock (ForeignCallbackThreads)
            {
                ForeignCallbackThreads.Clear();
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _worker.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }
    }

    /// <summary>阈值网关替身：记录读取次数与成功保存的值，可注入保存失败。</summary>
    private sealed class FakeWriteThresholdGateway(WriteApprovalThresholds current) : IWriteThresholdGateway
    {
        public WriteApprovalThresholds Current { get; set; } = current;

        public IReadOnlyList<string> InvalidFields { get; set; } = [];

        public List<WriteApprovalThresholds> Saved { get; } = [];

        public bool FailSave { get; set; }

        public WriteApprovalLoadResult Load()
            => new(Current, InvalidFields);

        public bool TrySave(WriteApprovalThresholds thresholds, out string? errorMessage)
        {
            if (FailSave)
            {
                errorMessage = WriteApprovalThresholds.SaveFailedMessage;
                return false;
            }

            if (!WriteApprovalThresholds.TryValidate(thresholds, out errorMessage))
            {
                return false;
            }

            Current = thresholds;
            Saved.Add(thresholds);
            return true;
        }
    }

    /// <summary>把真实 <see cref="TrustedSettingsStore"/> 的阈值段适配为视图模型网关，验证读写一致与不覆盖其他段。</summary>
    private sealed class StoreWriteThresholdGateway(TrustedSettingsStore store) : IWriteThresholdGateway
    {
        public WriteApprovalLoadResult Load() => store.LoadWriteApproval();

        public bool TrySave(WriteApprovalThresholds thresholds, out string? errorMessage)
            => store.TrySaveWriteApproval(thresholds, out errorMessage);
    }

    private sealed class FakeRunner(Run? result) : ISessionRunner
    {
        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(result!);
    }

    /// <summary>记录走了普通运行还是续跑入口，用于验证中断运行后的 ParentRunId 路由。</summary>
    private sealed class RecordingRunner(Run result) : ISessionRunner, IContinuationRunner
    {
        public bool DirectRunCalled { get; private set; }

        public string? ParentRunId { get; private set; }

        public string? SessionId { get; private set; }

        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            DirectRunCalled = true;
            SessionId = sessionId;
            return Task.FromResult(result);
        }

        public Task<Run> RunContinuationAsync(
            string sessionId,
            string parentRunId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            SessionId = sessionId;
            ParentRunId = parentRunId;
            return Task.FromResult(result);
        }
    }

    /// <summary>等待取消令牌后把运行落库为 Aborted，模拟真实循环的中止路径。</summary>
    private sealed class CancellableRunner(SqliteAgentStore store, Run run) : ISessionRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            var aborted = run with
            {
                Status = RunStatus.Aborted,
                StopReason = StopReason.Aborted,
                EndedAt = DateTimeOffset.UtcNow
            };

            await store.UpdateRunAsync(aborted);
            return aborted;
        }
    }

    /// <summary>先落库再等待取消，模拟“运行中但界面尚未拿到 run.Id”的中止场景。</summary>
    private sealed class InFlightRunner(SqliteAgentStore store, Session session) : ISessionRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string RunId { get; } = Guid.NewGuid().ToString("N");

        public async Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            var run = new Run(
                RunId,
                session.Id,
                RunStatus.Acting,
                DateTimeOffset.UtcNow,
                null,
                StopReason.None,
                1,
                0,
                0,
                0m);
            await store.CreateRunAsync(run);
            Started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            var aborted = run with
            {
                Status = RunStatus.Aborted,
                StopReason = StopReason.Aborted,
                EndedAt = DateTimeOffset.UtcNow
            };
            await store.UpdateRunAsync(aborted);
            return aborted;
        }
    }

    private sealed class FakeApprovalGateway : IApprovalGateway
    {
        private readonly List<ApprovalRequest> _pending = [];

        public List<(string Id, ApprovalDecision Decision)> Decisions { get; } = [];

        public List<string> CanceledRuns { get; } = [];

        public IReadOnlyList<ApprovalRequest> Pending => _pending;

        public void Add(ApprovalRequest request) => _pending.Add(request);

        public Task<bool> DecideAsync(
            string approvalId,
            ApprovalDecision decision,
            CancellationToken cancellationToken = default)
        {
            var removed = _pending.RemoveAll(item => item.ApprovalId == approvalId) > 0;
            if (removed)
            {
                Decisions.Add((approvalId, decision));
            }

            return Task.FromResult(removed);
        }

        public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
        {
            CanceledRuns.Add(runId);
            return Task.FromResult(_pending.RemoveAll(item => item.RunId == runId));
        }
    }

    /// <summary>把真实的 ChangeSetService 与存储适配为视图模型网关。</summary>
    private sealed class StoreChangeSetGateway(SqliteAgentStore store, ChangeSetService service) : IChangeSetGateway
    {
        public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => service.GetAsync(runId, cancellationToken);

        public Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(
            string changeSetId,
            CancellationToken cancellationToken = default)
            => store.ListChangeSetFilesAsync(changeSetId, cancellationToken);

        public Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
            => service.WithdrawAsync(runId, cancellationToken);
    }

    private sealed class StoreSessionCreator(SqliteAgentStore store, string root) : ISessionCreator
    {
        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, root, now, now);
            await store.CreateSessionAsync(session, cancellationToken);
            return session;
        }
    }
}
