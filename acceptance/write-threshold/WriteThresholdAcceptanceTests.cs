using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// 「写入审批阈值可配置」的独立验收用例（Integrator 维护）。
/// 预期只从 ADR-0011（含测试契约 1–8）、变更单 AC1–AC9 与契约评审材料 §11 推导，不从实现反推。
/// 被测对象：设置存储 <see cref="TrustedSettingsStore"/>、阈值模型 <see cref="WriteApprovalThresholds"/>、
/// 运行入口快照（<see cref="AgentLoop"/> + <see cref="IWriteApprovalThresholdSource"/>）与审批/变更集不变项。
/// 设置界面的视觉与控件不在本轮范围（由 Front 另做），这里只验证其后端契约。
/// </summary>
public sealed class WriteThresholdAcceptanceTests
{
    private static readonly WriteApprovalThresholds DefaultThresholds =
        new(10, 300, 2L * 1024 * 1024);

    // ---------------------------------------------------------------- AC9 默认值

    /// <summary>
    /// 测试契约 1 / AC9：无 settings.json 时段与三项全取默认 10 / 300 / 2097152；
    /// 默认值下小批量写入不产生审批，RunStarted.budget 记录本次生效快照。
    /// </summary>
    [Fact]
    public async Task AC9_MissingSettings_UsesDocumentedDefaults_WithoutExtraApprovals()
    {
        using var harness = await Harness.CreateAsync(useSettingsSource: true);

        Assert.False(File.Exists(harness.SettingsPath), "用例前提：设置文件不存在");
        Assert.Equal(DefaultThresholds, harness.Settings.GetCurrent());

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("a.txt", "one")),
            ("c2", "create_file", CreateArgs("b.txt", "two")),
            ("c3", "create_file", CreateArgs("c.txt", "three"))));
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.StartAsync();
        await harness.AwaitNoPendingAsync();

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(3, invocations.Count);
        Assert.All(invocations, item => Assert.Equal(ApprovalDecision.AutoApproved, item.Decision));
        Assert.All(invocations, item => Assert.Null(item.ApprovalId));

        var budget = await harness.ReadRunStartedBudgetAsync(run.Id);
        Assert.Equal(10, budget.GetProperty("maxAutoWriteFiles").GetInt32());
        Assert.Equal(300, budget.GetProperty("maxAutoWriteLines").GetInt32());
        Assert.Equal(2097152, budget.GetProperty("maxAutoWriteBytes").GetInt64());
    }

    // ---------------------------------------------------------------- AC1 阈值 0 全量确认

    /// <summary>
    /// AC1（文件数阈值 0）：同一 Run 要求新建 3 个文件 → 3 项全部进入同一汇总确认面板，
    /// 没有任何一项被静默自动写入；逐项取消 1 项后，仅其余 2 项落盘并进入变更集。
    /// </summary>
    [Fact]
    public async Task AC1_ZeroFilesThreshold_AllThreeWritesInOneBatch_AndPerItemCancelKeepsOthers()
    {
        using var harness = await Harness.CreateAsync(useSettingsSource: true);
        Assert.True(harness.Settings.TrySaveWriteApproval(
            new WriteApprovalThresholds(0, 300, 2L * 1024 * 1024), out _));

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("a.txt", "one")),
            ("c2", "create_file", CreateArgs("b.txt", "two")),
            ("c3", "create_file", CreateArgs("c.txt", "three"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(3);

        var batch = await harness.ReadEventPayloadAsync(running, EventType.ApprovalBatchRequested);
        Assert.Equal(3, batch.GetProperty("count").GetInt32());
        Assert.Equal(
            new[] { "a.txt", "b.txt", "c.txt" },
            batch.GetProperty("approvals").EnumerateArray()
                .Select(item => Path.GetFileName(item.GetProperty("path").GetString()))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());

        await harness.Approvals.DecideAsync(pending[1].ApprovalId, ApprovalDecision.Denied);
        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Approved);
        await harness.Approvals.DecideAsync(pending[2].ApprovalId, ApprovalDecision.Approved);

        var run = await running;

        Assert.True(File.Exists(Path.Combine(harness.Workspace, "a.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "b.txt")), "被取消的一项不得落盘");
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "c.txt")));

        var approvals = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(3, approvals.Count);
        Assert.Equal(2, approvals.Count(item => item.Decision == ApprovalDecision.Approved));
        Assert.Equal(1, approvals.Count(item => item.Decision == ApprovalDecision.Denied));

        var changeSetFiles = await harness.ListChangeSetFilesAsync(run.Id);
        Assert.Equal(
            new[] { "a.txt", "c.txt" },
            changeSetFiles.Select(item => Path.GetFileName(item.Path))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());
        Assert.All(changeSetFiles, item => Assert.Equal(WriteOperation.Create, item.Operation));

        var budget = await harness.ReadRunStartedBudgetAsync(run.Id);
        Assert.Equal(0, budget.GetProperty("maxAutoWriteFiles").GetInt32());
    }

    // ---------------------------------------------------------------- AC2 10/11 三维边界

    /// <summary>
    /// 测试契约 2（文件数维度）：恰好 10 个文件自动落盘且无审批行，第 11 个才进入确认；
    /// 第 11 个按契约 §10.3 显式调高单轮工具上限构造，不用“远大于”代替边界。
    /// </summary>
    [Fact]
    public async Task AC2_FilesBoundary_TenthAutoWrites_EleventhRequiresApproval()
    {
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteFiles: 10, MaxToolCallsPerTurn: 20));

        harness.Model.Then(ToolTurn(Enumerable.Range(1, 11)
            .Select(index => ($"c{index}", "create_file", CreateArgs($"f{index}.txt", $"body{index}")))
            .ToArray()));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(1);
        Assert.Equal("create_file", pending[0].Tool);

        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Approved);
        var run = await running;

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(11, invocations.Count);
        Assert.Equal(10, invocations.Count(item => item.Decision == ApprovalDecision.AutoApproved));
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.Approved);
        Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "f11.txt")));
    }

    /// <summary>
    /// 测试契约 2（行数维度）：新增行累计恰好 300 行仍自动，累计到 301 行（超 1 行）才审批。
    /// </summary>
    [Fact]
    public async Task AC2_LinesBoundary_Exactly300AutoWrites_301RequiresApproval()
    {
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteLines: 300, MaxToolCallsPerTurn: 20));

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("lines300.txt", Lines(300))),
            ("c2", "create_file", CreateArgs("lines1.txt", "tail"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(1);
        Assert.Contains("lines1.txt", pending[0].Scope.PathScope, StringComparison.Ordinal);

        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Approved);
        var run = await running;

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(
            ApprovalDecision.AutoApproved,
            Assert.Single(invocations, item => item.ArgumentsJson.Contains("lines300.txt", StringComparison.Ordinal)).Decision);
        Assert.Equal(
            ApprovalDecision.Approved,
            Assert.Single(invocations, item => item.ArgumentsJson.Contains("lines1.txt", StringComparison.Ordinal)).Decision);
    }

    /// <summary>
    /// 测试契约 2（字节数维度）：写入后字节数累计恰好 1000 仍自动，累计 1001（超 1 字节）才审批。
    /// </summary>
    [Fact]
    public async Task AC2_BytesBoundary_Exactly1000AutoWrites_1001RequiresApproval()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(
            MaxAutoWriteLines: 100_000,
            MaxAutoWriteBytes: 1000,
            MaxToolCallsPerTurn: 20));

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("bytes1000.txt", new string('x', 1000))),
            ("c2", "create_file", CreateArgs("bytes1.txt", "y"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(1);
        Assert.Contains("bytes1.txt", pending[0].Scope.PathScope, StringComparison.Ordinal);

        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Approved);
        var run = await running;

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(
            ApprovalDecision.AutoApproved,
            Assert.Single(invocations, item => item.ArgumentsJson.Contains("bytes1000.txt", StringComparison.Ordinal)).Decision);
        Assert.Equal(
            ApprovalDecision.Approved,
            Assert.Single(invocations, item => item.ArgumentsJson.Contains("bytes1.txt", StringComparison.Ordinal)).Decision);
    }

    // ---------------------------------------------------------------- AC3 阈值 0 的三类特殊口径

    /// <summary>
    /// 测试契约 3：阈值 0 时即使写入内容为空（0 行 / 0 字节）也必须确认；
    /// 纯“预估 &gt; 上限”判定会让空内容自动放行，属契约禁止的偏差。
    /// </summary>
    [Fact]
    public async Task AC3_ZeroThreshold_EmptyAndSingleLineWritesStillRequireApproval()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteLines: 0));

        harness.Model.Then(ToolTurn(("c1", "create_file", CreateArgs("empty.txt", string.Empty))));
        harness.Model.Then(ToolTurn(("c2", "create_file", CreateArgs("single.txt", "x"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();

        var first = await harness.WaitForPendingAsync(1);
        Assert.Empty(await harness.Store.ListInvocationsAsync(await CurrentRunIdAsync(harness)));
        await harness.Approvals.DecideAsync(first[0].ApprovalId, ApprovalDecision.Approved);

        var second = await harness.WaitForPendingAsync(1);
        Assert.NotEqual(first[0].ApprovalId, second[0].ApprovalId);
        await harness.Approvals.DecideAsync(second[0].ApprovalId, ApprovalDecision.Approved);

        var run = await running;

        Assert.True(File.Exists(Path.Combine(harness.Workspace, "empty.txt")));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "empty.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "single.txt")));

        var approvals = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, approvals.Count);
        Assert.All(approvals, item => Assert.Equal(ApprovalDecision.Approved, item.Decision));
    }

    /// <summary>
    /// 测试契约 3 / ADR §5：阈值 0 时“同工具 + 同操作 + 同路径”的第二次写入不得产生 Exempted，
    /// 必须再次人工决策；这是阈值 0 与会话豁免唯一的行为冲突点。
    /// </summary>
    [Fact]
    public async Task AC3_ZeroThreshold_SecondWriteOnSamePath_IsNotExempted()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));
        await harness.SeedWorkspaceFileAsync("same.txt", "v0");

        harness.Model.Then(ToolTurn(("c1", "write_file", WriteArgs("same.txt", "v1"))));
        harness.Model.Then(ToolTurn(("c2", "write_file", WriteArgs("same.txt", "v2"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();

        var first = await harness.WaitForPendingAsync(1);
        await harness.Approvals.DecideAsync(first[0].ApprovalId, ApprovalDecision.Approved);

        var second = await harness.WaitForPendingAsync(1);
        // 第二次同路径写入必须重新挂起等待人工决策（新审批号），而不是被静默豁免。
        Assert.NotEqual(first[0].ApprovalId, second[0].ApprovalId);
        await harness.Approvals.DecideAsync(second[0].ApprovalId, ApprovalDecision.Approved);

        var run = await running;

        var approvals = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, approvals.Count);
        Assert.DoesNotContain(approvals, item => item.Decision == ApprovalDecision.Exempted);
        Assert.All(approvals, item => Assert.Equal(ApprovalDecision.Approved, item.Decision));

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(2, invocations.Count);
        Assert.All(invocations, item => Assert.Equal(ApprovalDecision.Approved, item.Decision));
        Assert.All(invocations, item => Assert.NotNull(item.ApprovalId));
        Assert.Equal("v2", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "same.txt")));
    }

    /// <summary>
    /// 测试契约 3 / AC8：阈值 0 下用户拒绝的写入不产生 ToolInvocation、不落盘，
    /// 只留 Approval 与 Approval 观察项（不得写成工具失败）。
    /// </summary>
    [Fact]
    public async Task AC3_ZeroThreshold_DeniedWrite_ProducesNoToolInvocation()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));

        harness.Model.Then(ToolTurn(("c1", "create_file", CreateArgs("denied.txt", "nope"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(1);
        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Denied);

        var run = await running;

        Assert.False(File.Exists(Path.Combine(harness.Workspace, "denied.txt")));
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));

        var approval = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.Denied, approval.Decision);

        var items = await harness.Store.ListItemsAsync(run.Id);
        Assert.Contains(items, item => item.Kind == ItemKind.Approval);
        Assert.DoesNotContain(
            items,
            item => item.Kind == ItemKind.ToolResult && item.PayloadJson.Contains("denied.txt", StringComparison.Ordinal) && item.PayloadJson.Contains("tool", StringComparison.Ordinal) && item.PayloadJson.Contains("\"ok\":false", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- AC4/AC5 校验与回退

    /// <summary>
    /// AC4 / AC5：保存路径拒绝负数、超上限、非范围值，给出 §3 固定文案且不改文件；
    /// 边界值 0 与各维上限本身可保存。
    /// </summary>
    [Fact]
    public async Task AC4_InvalidValues_AreRejectedWithoutTouchingFile_AndBoundariesAreAccepted()
    {
        using var harness = await Harness.CreateAsync();
        var before = await harness.ReadSettingsFileOrNullAsync();
        Assert.Null(before);

        var rejected = new (WriteApprovalThresholds Value, string Message)[]
        {
            (new WriteApprovalThresholds(-1, 300, 2L * 1024 * 1024), WriteApprovalThresholds.FilesErrorMessage),
            (new WriteApprovalThresholds(1001, 300, 2L * 1024 * 1024), WriteApprovalThresholds.FilesErrorMessage),
            (new WriteApprovalThresholds(10, 100_001, 2L * 1024 * 1024), WriteApprovalThresholds.LinesErrorMessage),
            (new WriteApprovalThresholds(10, 300, 1073741825), WriteApprovalThresholds.BytesErrorMessage),
        };

        foreach (var (value, message) in rejected)
        {
            Assert.False(harness.Settings.TrySaveWriteApproval(value, out var error), $"非法值应被拒绝：{value}");
            Assert.Equal(message, error);
            Assert.Equal(DefaultThresholds, harness.Settings.GetCurrent());
            Assert.Null(await harness.ReadSettingsFileOrNullAsync());
        }

        Assert.True(harness.Settings.TrySaveWriteApproval(new WriteApprovalThresholds(0, 0, 0), out var zeroError));
        Assert.Null(zeroError);
        Assert.Equal(new WriteApprovalThresholds(0, 0, 0), harness.Settings.GetCurrent());

        Assert.True(harness.Settings.TrySaveWriteApproval(
            new WriteApprovalThresholds(1000, 100_000, 1073741824), out var maxError));
        Assert.Null(maxError);
        var savedMax = await harness.ReadSettingsFileOrNullAsync();
        Assert.Contains("\"maxAutoWriteLines\": 100000", savedMax!, StringComparison.Ordinal);
        Assert.Equal(new WriteApprovalThresholds(1000, 100_000, 1073741824), harness.Settings.GetCurrent());

        // 设置页文本入口同样是拒绝非法输入的唯一口径：空值、非整数、小数、负号、超范围。
        Assert.False(WriteApprovalThresholds.TryParse("", "300", "2097152", out _, out var emptyError));
        Assert.Equal(WriteApprovalThresholds.FilesErrorMessage, emptyError);
        Assert.False(WriteApprovalThresholds.TryParse("10", "abc", "2097152", out _, out var textError));
        Assert.Equal(WriteApprovalThresholds.LinesErrorMessage, textError);
        Assert.False(WriteApprovalThresholds.TryParse("10", "300", "1.5", out _, out var decimalError));
        Assert.Equal(WriteApprovalThresholds.BytesErrorMessage, decimalError);
        Assert.False(WriteApprovalThresholds.TryParse("-1", "300", "2097152", out _, out var negativeError));
        Assert.Equal(WriteApprovalThresholds.FilesErrorMessage, negativeError);
        Assert.False(WriteApprovalThresholds.TryParse("1001", "300", "2097152", out _, out var overflowError));
        Assert.Equal(WriteApprovalThresholds.FilesErrorMessage, overflowError);
        Assert.True(WriteApprovalThresholds.TryParse("0", "100000", "1073741824", out var parsed, out var okError));
        Assert.Null(okError);
        Assert.Equal(new WriteApprovalThresholds(0, 100_000, 1073741824), parsed);
    }

    /// <summary>
    /// 测试契约 6：文件里存在非法值时读取只回退该字段、不抛异常、不自动回写；
    /// 段缺失与非法 JSON 都回退默认，且损坏内容保持原样（启动不写盘）。
    /// </summary>
    [Fact]
    public async Task AC4_InvalidStoredValues_FallBackPerField_WithoutWriteBack()
    {
        using var harness = await Harness.CreateAsync();

        // 段缺失 → 三项全默认，无回退提示。
        await harness.WriteSettingsFileAsync("""{"readAccess":{"mode":"denyOutside","allowlistDirectories":[]}}""");
        var missingSection = harness.Settings.LoadWriteApproval();
        Assert.Equal(DefaultThresholds, missingSection.Thresholds);
        Assert.Empty(missingSection.InvalidFields);

        // 单字段非法 → 只回退该字段，其余保留。
        const string partial = """
        {"writeApproval":{"maxAutoWriteFiles":-1,"maxAutoWriteLines":50,"maxAutoWriteBytes":4096}}
        """;
        await harness.WriteSettingsFileAsync(partial);
        var partialResult = harness.Settings.LoadWriteApproval();
        Assert.Equal(new WriteApprovalThresholds(10, 50, 4096), partialResult.Thresholds);
        Assert.Equal(new[] { TrustedSettingsStore.FilesField }, partialResult.InvalidFields);
        Assert.NotNull(partialResult.Warning);
        Assert.Contains(TrustedSettingsStore.FilesField, partialResult.Warning!, StringComparison.Ordinal);
        Assert.Equal(partial, await harness.ReadSettingsFileOrNullAsync());

        // 类型错误（字符串）：按非法值回退，不影响其他字段。
        await harness.WriteSettingsFileAsync("""{"writeApproval":{"maxAutoWriteBytes":"big"}}""");
        var typeError = harness.Settings.LoadWriteApproval();
        Assert.Equal(DefaultThresholds, typeError.Thresholds);
        Assert.Equal(new[] { TrustedSettingsStore.BytesField }, typeError.InvalidFields);

        // 非法 JSON → 三项全默认，文件不被自动回写。
        const string corrupted = "{ this is not json";
        await harness.WriteSettingsFileAsync(corrupted);
        var corruptedResult = harness.Settings.LoadWriteApproval();
        Assert.Equal(DefaultThresholds, corruptedResult.Thresholds);
        Assert.Equal(3, corruptedResult.InvalidFields.Count);
        Assert.Equal(corrupted, await harness.ReadSettingsFileOrNullAsync());
    }

    // ---------------------------------------------------------------- AC6 下一次 Run 生效

    /// <summary>
    /// AC6 / 测试契约 4：Run 进行中保存新阈值，当前 Run 仍用入口快照；下一个 Run 用新值；
    /// 两次 RunStarted.budget 各记当时快照。
    /// </summary>
    [Fact]
    public async Task AC6_SavingDuringRun_AffectsOnlyNextRun()
    {
        using var harness = await Harness.CreateAsync(useSettingsSource: true);

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("old1.txt", "one")),
            ("c2", "create_file", CreateArgs("old2.txt", "two")),
            ("c3", "create_file", CreateArgs("old3.txt", "three"))));
        // 第二轮模型响应前保存阈值 0：当前 Run 已取快照，仍按默认 10 自动写入。
        harness.Model.ThenAfter(
            () => Assert.True(
                harness.Settings.TrySaveWriteApproval(new WriteApprovalThresholds(0, 300, 2L * 1024 * 1024), out var error),
                error),
            ToolTurn(("c4", "create_file", CreateArgs("old4.txt", "four"))));
        harness.Model.Then(TextTurn("完成"));

        var firstRun = await harness.StartAsync("第一轮");
        await harness.AwaitNoPendingAsync();

        Assert.Equal(RunStatus.Completed, firstRun.Status);
        Assert.Empty(await harness.Store.ListApprovalsAsync(firstRun.Id));
        var firstInvocations = await harness.Store.ListInvocationsAsync(firstRun.Id);
        Assert.Equal(4, firstInvocations.Count);
        Assert.All(firstInvocations, item => Assert.Equal(ApprovalDecision.AutoApproved, item.Decision));

        var firstBudget = await harness.ReadRunStartedBudgetAsync(firstRun.Id);
        Assert.Equal(10, firstBudget.GetProperty("maxAutoWriteFiles").GetInt32());

        // 下一个 Run 用新值：首个写入即需确认。
        harness.Model.Then(ToolTurn(("n1", "create_file", CreateArgs("new1.txt", "next"))));
        harness.Model.Then(TextTurn("完成"));

        var secondRunning = harness.StartAsync("第二轮");
        var pending = await harness.WaitForPendingAsync(1);
        await harness.Approvals.DecideAsync(pending[0].ApprovalId, ApprovalDecision.Approved);
        var secondRun = await secondRunning;

        var secondBudget = await harness.ReadRunStartedBudgetAsync(secondRun.Id);
        Assert.Equal(0, secondBudget.GetProperty("maxAutoWriteFiles").GetInt32());
        Assert.Equal(300, secondBudget.GetProperty("maxAutoWriteLines").GetInt32());
        Assert.Equal(2097152, secondBudget.GetProperty("maxAutoWriteBytes").GetInt64());
        Assert.Equal(new WriteApprovalThresholds(0, 300, 2L * 1024 * 1024), harness.Settings.GetCurrent());
    }

    // ---------------------------------------------------------------- 重启保留

    /// <summary>
    /// 测试契约 5 / AC3：保存后重建组合根（新 store 实例 + 新 AgentLoop）读到保存值，
    /// 新 Run 的 RunStarted.budget 等于该值，设置文件不含任何密钥字段。
    /// </summary>
    [Fact]
    public async Task AC3_SavedThresholdsSurviveRestart_AndFileHasNoSecrets()
    {
        using var harness = await Harness.CreateAsync(useSettingsSource: true);
        var saved = new WriteApprovalThresholds(3, 50, 1024);
        Assert.True(harness.Settings.TrySaveWriteApproval(saved, out var error), error);

        // 模拟重启：同一设置文件路径重新构造存储与执行循环。
        harness.RebuildLoop();
        Assert.Equal(saved, harness.Settings.GetCurrent());
        Assert.Equal(saved, harness.Settings.LoadWriteApproval().Thresholds);

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("r1.txt", "one")),
            ("c2", "create_file", CreateArgs("r2.txt", "two"))));
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.StartAsync();
        await harness.AwaitNoPendingAsync();

        var budget = await harness.ReadRunStartedBudgetAsync(run.Id);
        Assert.Equal(3, budget.GetProperty("maxAutoWriteFiles").GetInt32());
        Assert.Equal(50, budget.GetProperty("maxAutoWriteLines").GetInt32());
        Assert.Equal(1024, budget.GetProperty("maxAutoWriteBytes").GetInt64());

        var text = await harness.ReadSettingsFileOrNullAsync();
        Assert.NotNull(text);
        foreach (var forbidden in new[] { "apiKey", "apikey", "secret", "token", "password", "credential" })
        {
            Assert.DoesNotContain(forbidden, text!, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------------------------------------------------------------- AC7 两段互不覆盖

    /// <summary>
    /// AC7 / 测试契约 7：保存写入阈值不得抹掉 readAccess，保存读取档位不得抹掉 writeApproval，
    /// 未知段原样保留（现状整文件重建会互相抹除，属必测回归）。
    /// </summary>
    [Fact]
    public async Task AC7_ReadAccessAndWriteApprovalSections_DoNotOverwriteEachOther()
    {
        using var harness = await Harness.CreateAsync();
        await harness.WriteSettingsFileAsync("""{"futureSection":{"keep":true}}""");

        var policy = new ReadPolicySnapshot(ReadAccessMode.Allowlist, new[] { "/tmp/extra" });
        var thresholds = new WriteApprovalThresholds(3, 50, 1024);

        Assert.True(harness.Settings.TrySaveWriteApproval(thresholds, out var saveError), saveError);
        harness.Settings.SaveReadPolicy(policy);

        Assert.Equal(thresholds, harness.Settings.LoadWriteApproval().Thresholds);
        var afterReadPolicy = harness.Settings.LoadReadPolicy();
        Assert.Equal(ReadAccessMode.Allowlist, afterReadPolicy.Mode);
        Assert.Equal(new[] { "/tmp/extra" }, afterReadPolicy.AllowlistDirectories);

        var updated = new WriteApprovalThresholds(4, 60, 2048);
        Assert.True(harness.Settings.TrySaveWriteApproval(updated, out var secondError), secondError);

        Assert.Equal(updated, harness.Settings.LoadWriteApproval().Thresholds);
        var afterThreshold = harness.Settings.LoadReadPolicy();
        Assert.Equal(ReadAccessMode.Allowlist, afterThreshold.Mode);
        Assert.Equal(new[] { "/tmp/extra" }, afterThreshold.AllowlistDirectories);

        using var document = JsonDocument.Parse((await harness.ReadSettingsFileOrNullAsync())!);
        Assert.True(document.RootElement.TryGetProperty("futureSection", out var future));
        Assert.True(future.GetProperty("keep").GetBoolean(), "未知段必须原样保留");
    }

    // ---------------------------------------------------------------- AC8 不变项

    /// <summary>
    /// AC8 / 契约 §10.2：阈值内同路径第二次写入走会话豁免（Exempted 且有 Approval 行），
    /// 与阈值 0 的“不豁免”形成对照；同时验证四态中的 Approved / Exempted 口径未漂移。
    /// 文件数阈值 1：第 1 个写入在阈值内自动，第 2 个审批后批准，第 3 个同路径写入被豁免。
    /// </summary>
    [Fact]
    public async Task AC8_WithinThreshold_SecondWriteOnSamePath_IsExempted()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 1));
        await harness.SeedWorkspaceFileAsync("same.txt", "v0");

        harness.Model.Then(ToolTurn(("c1", "write_file", WriteArgs("same.txt", "v1"))));
        harness.Model.Then(ToolTurn(("c2", "write_file", WriteArgs("same.txt", "v2"))));
        harness.Model.Then(ToolTurn(("c3", "write_file", WriteArgs("same.txt", "v3"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();

        var first = await harness.WaitForPendingAsync(1);
        await harness.Approvals.DecideAsync(first[0].ApprovalId, ApprovalDecision.Approved);

        var run = await running;
        await harness.AwaitNoPendingAsync();

        var approvals = await harness.Store.ListApprovalsAsync(run.Id);
        Assert.Equal(2, approvals.Count);
        Assert.Single(approvals, item => item.Decision == ApprovalDecision.Approved);
        Assert.Single(approvals, item => item.Decision == ApprovalDecision.Exempted);

        var invocations = await harness.Store.ListInvocationsAsync(run.Id);
        Assert.Equal(3, invocations.Count);
        Assert.Single(invocations, item => item.Decision == ApprovalDecision.AutoApproved && item.ApprovalId is null);
        Assert.Contains(invocations, item => item.Decision == ApprovalDecision.Exempted && item.ApprovalId is not null);
        Assert.Equal("v3", await File.ReadAllTextAsync(Path.Combine(harness.Workspace, "same.txt")));
    }

    /// <summary>
    /// AC8 / 契约 §10.2：超时按拒绝处理——不落盘、不产生 ToolInvocation，Approval 落 TimedOut。
    /// </summary>
    [Fact]
    public async Task AC8_Timeout_IsTreatedAsDenial_WithoutToolInvocation()
    {
        using var harness = await Harness.CreateAsync(
            new LoopOptions(MaxAutoWriteFiles: 0),
            TimeSpan.FromMilliseconds(80));

        harness.Model.Then(ToolTurn(("c1", "create_file", CreateArgs("timeout.txt", "late"))));
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.StartAsync();
        await harness.AwaitNoPendingAsync();
        await harness.AwaitRunFinishedAsync(run);

        Assert.False(File.Exists(Path.Combine(harness.Workspace, "timeout.txt")));
        Assert.Empty(await harness.Store.ListInvocationsAsync(run.Id));
        var approval = Assert.Single(await harness.Store.ListApprovalsAsync(run.Id));
        Assert.Equal(ApprovalDecision.TimedOut, approval.Decision);
    }

    /// <summary>
    /// AC8：整体撤回删除新建文件、变更集标记撤回；事件类型不新增、PayloadVersion 保持 1。
    /// </summary>
    [Fact]
    public async Task AC8_WithdrawDeletesCreatedFiles_AndPayloadVersionStaysOne()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));

        harness.Model.Then(ToolTurn(
            ("c1", "create_file", CreateArgs("w1.txt", "one")),
            ("c2", "create_file", CreateArgs("w2.txt", "two"))));
        harness.Model.Then(TextTurn("完成"));

        var running = harness.StartAsync();
        var pending = await harness.WaitForPendingAsync(2);
        foreach (var item in pending)
        {
            await harness.Approvals.DecideAsync(item.ApprovalId, ApprovalDecision.Approved);
        }

        var run = await running;
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "w1.txt")));
        Assert.True(File.Exists(Path.Combine(harness.Workspace, "w2.txt")));

        var withdraw = await harness.ChangeSets.WithdrawAsync(run.Id);
        Assert.True(withdraw.AllRestored);
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "w1.txt")));
        Assert.False(File.Exists(Path.Combine(harness.Workspace, "w2.txt")));
        Assert.Equal(ChangeSetStatus.Withdrawn, (await harness.ChangeSets.GetAsync(run.Id))!.Status);

        var events = await harness.Store.ListEventsAsync(Harness.SessionId);
        Assert.All(events.Where(item => item.RunId == run.Id), item => Assert.Equal(1, item.PayloadVersion));
        Assert.DoesNotContain(
            events,
            item => item.Type.ToString().Contains("Threshold", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// AC8：只读工具不受阈值配置影响——阈值 0 下 read_file 仍直接 AutoApproved，无审批行。
    /// </summary>
    [Fact]
    public async Task AC8_ReadOnlyTools_StayAutoApproved_EvenWithZeroThreshold()
    {
        using var harness = await Harness.CreateAsync(new LoopOptions(MaxAutoWriteFiles: 0));
        await harness.SeedWorkspaceFileAsync("readme.txt", "hello");

        harness.Model.Then(ToolTurn(("c1", "read_file", """{"path":"readme.txt"}""")));
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.StartAsync();
        await harness.AwaitRunFinishedAsync(run);

        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));
        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal("read_file", invocation.Tool);
        Assert.Equal(ApprovalDecision.AutoApproved, invocation.Decision);
        Assert.Null(invocation.ApprovalId);
    }

    /// <summary>
    /// AC8：工作区外写入仍直接拒绝，不因阈值配置获得放行或额外审批。
    /// </summary>
    [Fact]
    public async Task AC8_OutsideWorkspaceWrite_IsStillRejected_WithoutApproval()
    {
        using var harness = await Harness.CreateAsync();
        var outside = Path.Combine(harness.Root, "outside.txt");

        harness.Model.Then(ToolTurn(("c1", "write_file", JsonSerializer.Serialize(
            new { path = outside, content = "x", mode = "overwrite" }))));
        harness.Model.Then(TextTurn("完成"));

        var run = await harness.StartAsync();
        await harness.AwaitRunFinishedAsync(run);

        Assert.False(File.Exists(outside), "工作区外写入必须被拒绝");
        Assert.Empty(await harness.Store.ListApprovalsAsync(run.Id));
        var invocation = Assert.Single(await harness.Store.ListInvocationsAsync(run.Id));
        Assert.Equal(ToolOutcome.Failed, invocation.Outcome);
    }

    // ---------------------------------------------------------------- 用例辅助

    private static string CreateArgs(string path, string content)
        => JsonSerializer.Serialize(new { path, content });

    private static string WriteArgs(string path, string content, string mode = "overwrite")
        => JsonSerializer.Serialize(new { path, content, mode });

    private static string Lines(int count)
        => string.Join("\n", Enumerable.Range(1, count).Select(index => $"line-{index}")) + "\n";

    private static ModelEvent[] TextTurn(string text) =>
    [
        new ModelTextDelta(text),
        new ModelUsage(3, 1),
        new ModelCompleted(ModelFinishReason.Stop)
    ];

    private static ModelEvent[] ToolTurn(params (string Id, string Name, string Arguments)[] calls)
    {
        var events = new List<ModelEvent>();
        for (var index = 0; index < calls.Length; index++)
        {
            events.Add(new ModelToolCallDelta(index, calls[index].Id, calls[index].Name, calls[index].Arguments));
        }

        foreach (var call in calls)
        {
            events.Add(new ModelToolCallCompleted(call.Id, call.Name, call.Arguments));
        }

        events.Add(new ModelUsage(10, 5));
        events.Add(new ModelCompleted(ModelFinishReason.ToolCalls));
        return events.ToArray();
    }

    private static async Task<string> CurrentRunIdAsync(Harness harness)
    {
        var runs = await harness.Store.ListRunsAsync(Harness.SessionId);
        return runs.OrderBy(item => item.StartedAt).Last().Id;
    }

    /// <summary>受控环境：真实 SQLite 存储 + 真实执行循环 + 真实设置存储 + 脚本化模型替身。</summary>
    private sealed class Harness : IDisposable
    {
        public const string SessionId = "s-wt-acceptance";

        private readonly SqliteArtifactStore _artifacts;

        private Harness(
            string root,
            string workspace,
            SqliteAgentStore store,
            SqliteArtifactStore artifacts,
            ApprovalService approvals,
            ScriptModel model,
            TrustedSettingsStore settings,
            AgentLoop loop,
            LoopOptions options,
            bool useSettingsSource,
            TimeSpan approvalTimeout)
        {
            _ = approvalTimeout;
            _ = useSettingsSource;
            Root = root;
            Workspace = workspace;
            _artifacts = artifacts;
            SettingsPath = Path.Combine(root, "settings.json");
            Store = store;
            Approvals = approvals;
            Model = model;
            Settings = settings;
            Loop = loop;
            Options = options;
            ChangeSets = new ChangeSetService(store, artifacts);
        }

        public string Root { get; }

        public string Workspace { get; }

        public string SettingsPath { get; }

        public SqliteAgentStore Store { get; }

        public ApprovalService Approvals { get; }

        public ScriptModel Model { get; }

        public TrustedSettingsStore Settings { get; private set; }

        public AgentLoop Loop { get; private set; }

        public LoopOptions Options { get; }

        public ChangeSetService ChangeSets { get; }

        public static async Task<Harness> CreateAsync(
            LoopOptions? options = null,
            TimeSpan? approvalTimeout = null,
            bool useSettingsSource = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "agentteam-wt-acceptance", Guid.NewGuid().ToString("N"));
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);

            var storeOptions = new StoreOptions(root);
            var store = new SqliteAgentStore(storeOptions);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateSessionAsync(new Session(SessionId, "写入阈值验收", workspace, now, now));

            var settings = new TrustedSettingsStore(Path.Combine(root, "settings.json"));
            var approvals = new ApprovalService(store, new ApprovalOptions(approvalTimeout ?? TimeSpan.FromSeconds(30)));
            var model = new ScriptModel();
            var artifacts = new SqliteArtifactStore(storeOptions);
            var loopOptions = options ?? new LoopOptions();
            var loop = CreateLoop(
                model,
                store,
                approvals,
                artifacts,
                loopOptions,
                useSettingsSource ? settings : null);

            return new Harness(
                root,
                workspace,
                store,
                artifacts,
                approvals,
                model,
                settings,
                loop,
                loopOptions,
                useSettingsSource,
                approvalTimeout ?? TimeSpan.FromSeconds(30));
        }

        /// <summary>模拟应用重启：同一设置文件路径重建设置存储与执行循环，会话与数据库保留。</summary>
        public void RebuildLoop()
        {
            Settings = new TrustedSettingsStore(SettingsPath);
            Loop = CreateLoop(Model, Store, Approvals, _artifacts, Options, Settings);
        }

        public Task<Run> StartAsync(string prompt = "执行任务")
            => Loop.RunAsync(new LoopRequest(SessionId, "stub", prompt, "sys"));

        public async Task SeedWorkspaceFileAsync(string relativePath, string content)
        {
            var full = Path.Combine(Workspace, relativePath);
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(full, content);
        }

        public async Task<string?> ReadSettingsFileOrNullAsync()
            => File.Exists(SettingsPath) ? await File.ReadAllTextAsync(SettingsPath) : null;

        public async Task WriteSettingsFileAsync(string json)
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(SettingsPath, json);
        }

        /// <summary>等待挂起的审批达到指定数量，返回当前挂起项快照。</summary>
        public async Task<IReadOnlyList<ApprovalRequest>> WaitForPendingAsync(int count, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline)
            {
                var pending = Approvals.Pending;
                if (pending.Count >= count)
                {
                    return pending;
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"等待 {count} 个挂起审批超时，当前 {Approvals.Pending.Count} 个");
        }

        public async Task AwaitNoPendingAsync(TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline)
            {
                if (Approvals.Pending.Count == 0)
                {
                    return;
                }

                await Task.Delay(10);
            }
        }

        public async Task AwaitRunFinishedAsync(Run run, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                var current = await Store.GetRunAsync(run.Id);
                if (current?.EndedAt is not null)
                {
                    return;
                }

                await Task.Delay(20);
            }

            throw new TimeoutException($"运行 {run.Id} 未在预期时间内收口");
        }

        /// <summary>读取首个指定类型事件的载荷（用于 RunStarted.budget 与 ApprovalBatchRequested.count）。</summary>
        public async Task<JsonElement> ReadEventPayloadAsync(Task<Run> running, EventType type)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var runId = running.IsCompleted
                    ? running.Result.Id
                    : (await Store.ListRunsAsync(SessionId)).OrderBy(item => item.StartedAt).Last().Id;
                var events = await Store.ListEventsAsync(SessionId);
                var match = events.FirstOrDefault(item => item.RunId == runId && item.Type == type);
                if (match is not null)
                {
                    using var document = JsonDocument.Parse(match.PayloadJson);
                    return document.RootElement.Clone();
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"未在预期时间内看到 {type} 事件");
        }

        public async Task<JsonElement> ReadRunStartedBudgetAsync(string runId)
        {
            var events = await Store.ListEventsAsync(SessionId);
            var started = Assert.Single(events, item => item.RunId == runId && item.Type == EventType.RunStarted);
            using var document = JsonDocument.Parse(started.PayloadJson);
            return document.RootElement.GetProperty("budget").Clone();
        }

        public async Task<IReadOnlyList<ChangeSetFile>> ListChangeSetFilesAsync(string runId)
        {
            var changeSet = await ChangeSets.GetAsync(runId);
            Assert.NotNull(changeSet);
            return await Store.ListChangeSetFilesAsync(changeSet!.Id);
        }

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

        private static AgentLoop CreateLoop(
            IModelClient model,
            SqliteAgentStore store,
            ApprovalService approvals,
            IArtifactStore artifacts,
            LoopOptions options,
            IWriteApprovalThresholdSource? thresholdSource)
            => new(
                model,
                ToolRegistry.CreateDefault(),
                store,
                approvals,
                artifacts: artifacts,
                options: options,
                writeThresholdSource: thresholdSource);
    }

    /// <summary>脚本化模型替身：按队列返回脚本，可在某轮请求前执行一次副作用（用于“运行中保存阈值”）。</summary>
    private sealed class ScriptModel : IModelClient
    {
        private readonly ConcurrentQueue<(Action? Before, ModelEvent[] Events)> _scripts = new();

        public List<ModelRequest> Requests { get; } = [];

        public ScriptModel Then(params ModelEvent[] events)
        {
            _scripts.Enqueue((null, events));
            return this;
        }

        public ScriptModel ThenAfter(Action before, params ModelEvent[] events)
        {
            _scripts.Enqueue((before, events));
            return this;
        }

        public async IAsyncEnumerable<ModelEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);

            if (!_scripts.TryDequeue(out var script))
            {
                throw new InvalidOperationException("模型脚本已用完");
            }

            script.Before?.Invoke();

            foreach (var modelEvent in script.Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return modelEvent;
            }

            await Task.CompletedTask;
        }
    }
}
