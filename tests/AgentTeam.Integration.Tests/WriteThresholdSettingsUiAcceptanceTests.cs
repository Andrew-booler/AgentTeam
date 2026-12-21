using AgentTeam.Core;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// 「写入阈值设置页」的独立验收用例（Integrator 维护，VM/文件层，不含 Windows 实机）。
/// 预期只从变更单 §3.3 界面要求、AC4/AC5/AC7/AC9、ADR-0011 §3–§4 与契约评审材料 §11 推导：
/// 默认回显 10 / 300 / 2097152；0 含义常显；保存非法值不写盘并给固定文案；
/// 保存成功提示“下一次运行生效，当前运行不受影响”；保存阈值保留 readAccess；可恢复默认；
/// 文件字段非法时回显回退提示。
/// </summary>
public sealed class WriteThresholdSettingsUiAcceptanceTests
{
    /// <summary>UI1 / AC9 + §3.3：无设置文件时设置页回显 10 / 300 / 2097152，并常显 0 的含义。</summary>
    [Fact]
    public async Task UI1_DefaultPage_ShowsDocumentedDefaults_AndZeroHint()
    {
        using var harness = await UiHarness.CreateAsync();

        Assert.Equal("10", harness.Vm.ThresholdFilesText);
        Assert.Equal("300", harness.Vm.ThresholdLinesText);
        Assert.Equal("2097152", harness.Vm.ThresholdBytesText);

        Assert.Contains("0", harness.Vm.ThresholdZeroHint, StringComparison.Ordinal);
        Assert.Contains("所有写入都需确认", harness.Vm.ThresholdZeroHint, StringComparison.Ordinal);
        Assert.False(harness.Vm.HasThresholdError);
        Assert.False(harness.Vm.HasThresholdWarning);
        Assert.NotNull(harness.Vm.SaveWriteThresholdsCommand);
        Assert.NotNull(harness.Vm.RestoreWriteThresholdDefaultsCommand);
        Assert.False(File.Exists(harness.SettingsPath), "只读回显不得写盘");
    }

    /// <summary>UI2 / AC1 + §3.3：保存文件数 0 后落盘，重建组合根（重启）后设置页回显 0。</summary>
    [Fact]
    public async Task UI2_SaveZero_PersistsAndShowsZeroAfterRestart()
    {
        using var harness = await UiHarness.CreateAsync();

        harness.Vm.ThresholdFilesText = "0";
        harness.Vm.SaveWriteThresholdsCommand.Execute(null);

        Assert.True(harness.Vm.HasThresholdStatus);
        Assert.Equal(new WriteApprovalThresholds(0, 300, 2L * 1024 * 1024), harness.Settings.GetCurrent());

        var text = await harness.ReadSettingsAsync();
        Assert.NotNull(text);
        Assert.Contains("\"maxAutoWriteFiles\": 0", text!, StringComparison.Ordinal);

        // 重启：同一设置文件路径重建存储与视图模型。
        var restarted = await harness.RestartAsync();
        Assert.Equal("0", restarted.ThresholdFilesText);
        Assert.Equal("300", restarted.ThresholdLinesText);
        Assert.Equal("2097152", restarted.ThresholdBytesText);
        Assert.False(restarted.HasThresholdWarning);
    }

    /// <summary>UI3 / AC4 + §3.3：负数、非整数、空值保存被拒绝，给出指出字段的固定文案，文件不变。</summary>
    [Fact]
    public async Task UI3_InvalidInput_IsRejectedWithFieldMessage_AndFileUntouched()
    {
        using var harness = await UiHarness.CreateAsync();
        Assert.True(harness.Settings.TrySaveWriteApproval(new WriteApprovalThresholds(4, 40, 4096), out var seedError), seedError);
        var before = await harness.ReadSettingsAsync();

        var cases = new (string Files, string Lines, string Bytes, string Expected)[]
        {
            ("-1", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage),
            ("abc", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage),
            ("10", "1.5", "2097152", WriteApprovalThresholds.LinesErrorMessage),
            ("10", "300", "", WriteApprovalThresholds.BytesErrorMessage),
            ("1001", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage),
            ("10", "100001", "2097152", WriteApprovalThresholds.LinesErrorMessage),
            ("10", "300", "1073741825", WriteApprovalThresholds.BytesErrorMessage),
        };

        foreach (var (files, lines, bytes, expected) in cases)
        {
            harness.Vm.ThresholdFilesText = files;
            harness.Vm.ThresholdLinesText = lines;
            harness.Vm.ThresholdBytesText = bytes;

            Assert.False(harness.Vm.SaveWriteThresholds(), $"非法输入应保存失败：{files}/{lines}/{bytes}");
            Assert.True(harness.Vm.HasThresholdError);
            Assert.Equal(expected, harness.Vm.ThresholdErrorText);
            Assert.False(harness.Vm.HasThresholdStatus, "失败时不得显示成功提示");
            Assert.Equal(before, await harness.ReadSettingsAsync());
            Assert.Equal(new WriteApprovalThresholds(4, 40, 4096), harness.Settings.GetCurrent());
        }
    }

    /// <summary>UI4 / AC7 + §3.3：保存阈值不得清除 readAccess（保存读取档位同理已由后端用例覆盖）。</summary>
    [Fact]
    public async Task UI4_SavingThresholds_KeepsReadAccessSection()
    {
        using var harness = await UiHarness.CreateAsync();
        var policy = new ReadPolicySnapshot(ReadAccessMode.Allowlist, new[] { "/tmp/agentteam-extra" });
        harness.Settings.SaveReadPolicy(policy);

        harness.Vm.ThresholdLinesText = "5000";
        Assert.True(harness.Vm.SaveWriteThresholds());

        var text = await harness.ReadSettingsAsync();
        Assert.NotNull(text);
        Assert.Contains("readAccess", text!, StringComparison.Ordinal);
        Assert.Contains("maxAutoWriteLines\": 5000", text!, StringComparison.Ordinal);

        var reloaded = harness.Settings.LoadReadPolicy();
        Assert.Equal(ReadAccessMode.Allowlist, reloaded.Mode);
        Assert.Equal(new[] { "/tmp/agentteam-extra" }, reloaded.AllowlistDirectories);
        Assert.Equal(5000, harness.Settings.GetCurrent().MaxAutoWriteLines);
    }

    /// <summary>UI5 / §3.3 + ADR §2：保存非默认值后可一键恢复默认 10 / 300 / 2097152 并写盘。</summary>
    [Fact]
    public async Task UI5_RestoreDefaults_WritesDocumentedDefaults()
    {
        using var harness = await UiHarness.CreateAsync();
        harness.Vm.ThresholdFilesText = "3";
        harness.Vm.ThresholdLinesText = "50";
        harness.Vm.ThresholdBytesText = "1024";
        Assert.True(harness.Vm.SaveWriteThresholds());

        harness.Vm.RestoreWriteThresholdDefaultsCommand.Execute(null);

        Assert.Equal("10", harness.Vm.ThresholdFilesText);
        Assert.Equal("300", harness.Vm.ThresholdLinesText);
        Assert.Equal("2097152", harness.Vm.ThresholdBytesText);
        Assert.Equal(new WriteApprovalThresholds(10, 300, 2L * 1024 * 1024), harness.Settings.GetCurrent());
        Assert.Equal(new WriteApprovalThresholds(10, 300, 2L * 1024 * 1024), harness.Settings.LoadWriteApproval().Thresholds);
    }

    /// <summary>UI6 / AC6 + §3.3：保存成功提示必须写明“下一次运行生效、当前运行不受影响”；0 另提示全量确认。</summary>
    [Fact]
    public async Task UI6_SaveSuccessMessage_StatesNextRunOnly()
    {
        using var harness = await UiHarness.CreateAsync();

        harness.Vm.ThresholdFilesText = "2";
        Assert.True(harness.Vm.SaveWriteThresholds());
        Assert.Contains("下一次运行生效", harness.Vm.ThresholdStatusText, StringComparison.Ordinal);
        Assert.Contains("当前运行不受影响", harness.Vm.ThresholdStatusText, StringComparison.Ordinal);
        Assert.False(harness.Vm.HasThresholdError);

        harness.Vm.ThresholdFilesText = "0";
        Assert.True(harness.Vm.SaveWriteThresholds());
        Assert.Contains("所有写入都需人工确认", harness.Vm.ThresholdStatusText, StringComparison.Ordinal);
        Assert.Contains("下一次运行生效", harness.Vm.ThresholdStatusText, StringComparison.Ordinal);
    }

    /// <summary>UI7 / ADR §3 读取容错：文件里字段非法时回显默认值并展示后端回退提示，不自动回写。</summary>
    [Fact]
    public async Task UI7_InvalidStoredField_ShowsFallbackWarning_WithoutWriteBack()
    {
        using var harness = await UiHarness.CreateAsync();
        const string corruptedValue = """
        {"writeApproval":{"maxAutoWriteFiles":10,"maxAutoWriteLines":-5,"maxAutoWriteBytes":2097152}}
        """;
        await File.WriteAllTextAsync(harness.SettingsPath, corruptedValue);

        var restarted = await harness.RestartAsync();

        Assert.Equal("10", restarted.ThresholdFilesText);
        Assert.Equal("300", restarted.ThresholdLinesText);
        Assert.Equal("2097152", restarted.ThresholdBytesText);
        Assert.True(restarted.HasThresholdWarning);
        Assert.Contains("maxAutoWriteLines", restarted.ThresholdWarningText, StringComparison.Ordinal);
        Assert.Equal(corruptedValue, await File.ReadAllTextAsync(harness.SettingsPath));
    }

    // ---------------------------------------------------------------- 用例辅助

    /// <summary>受控环境：真实 SQLite + 真实设置存储 + 视图模型（设置页网关按组合根方式适配设置存储）。</summary>
    private sealed class UiHarness : IDisposable
    {
        private const string SessionId = "s-wt-ui";

        private UiHarness(string root, string settingsPath, SqliteAgentStore store, TrustedSettingsStore settings, MainWindowViewModel vm)
        {
            Root = root;
            SettingsPath = settingsPath;
            Store = store;
            Settings = settings;
            Vm = vm;
        }

        public string Root { get; }

        public string SettingsPath { get; }

        public SqliteAgentStore Store { get; }

        public TrustedSettingsStore Settings { get; private set; }

        public MainWindowViewModel Vm { get; private set; }

        public static async Task<UiHarness> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-wt-ui", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var store = new SqliteAgentStore(new StoreOptions(root));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session(SessionId, "阈值设置页验收", workspace, now, now));

            var settingsPath = Path.Combine(root, "settings.json");
            var settings = new TrustedSettingsStore(settingsPath);
            var vm = CreateViewModel(store, settings);
            await vm.InitializeAsync();

            return new UiHarness(root, settingsPath, store, settings, vm);
        }

        /// <summary>模拟重启：同一设置文件路径重建设置存储与视图模型。</summary>
        public async Task<MainWindowViewModel> RestartAsync()
        {
            Settings = new TrustedSettingsStore(SettingsPath);
            Vm = CreateViewModel(Store, Settings);
            await Vm.InitializeAsync();
            return Vm;
        }

        public async Task<string?> ReadSettingsAsync()
            => File.Exists(SettingsPath) ? await File.ReadAllTextAsync(SettingsPath) : null;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响断言结果。
            }
        }

        private static MainWindowViewModel CreateViewModel(SqliteAgentStore store, TrustedSettingsStore settings)
            => new(
                store,
                new NoopRunner(),
                new StubSessionCreator(store),
                "读取档位：DenyOutside",
                new StubApprovalGateway(),
                new StubChangeSetGateway(),
                writeThresholds: new StoreThresholdGateway(settings));

        /// <summary>与组合根同构的阈值网关：表现层只经接口读写阈值段，不接触文件与 LoopOptions。</summary>
        private sealed class StoreThresholdGateway(TrustedSettingsStore store) : IWriteThresholdGateway
        {
            public WriteApprovalLoadResult Load() => store.LoadWriteApproval();

            public bool TrySave(WriteApprovalThresholds thresholds, out string? errorMessage)
                => store.TrySaveWriteApproval(thresholds, out errorMessage);
        }
    }

    private sealed class NoopRunner : ISessionRunner
    {
        public Task<Run> RunAsync(string sessionId, string userPrompt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("设置页验收不发起运行");
    }

    private sealed class StubSessionCreator(SqliteAgentStore store) : ISessionCreator
    {
        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, Path.GetTempPath(), now, now);
            await store.CreateSessionAsync(session, cancellationToken);
            return session;
        }
    }

    private sealed class StubApprovalGateway : IApprovalGateway
    {
        public IReadOnlyList<ApprovalRequest> Pending => [];

        public Task<bool> DecideAsync(string approvalId, ApprovalDecision decision, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }

    private sealed class StubChangeSetGateway : IChangeSetGateway
    {
        public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<ChangeSet?>(null);

        public Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(string changeSetId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ChangeSetFile>>([]);

        public Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(new WithdrawResult(string.Empty, []));
    }
}
