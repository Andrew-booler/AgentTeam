using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// ADR-0011 测试契约 5、6、7 的设置层用例：默认值、非法值回退与固定文案、两段互不覆盖、
/// 重启保留。预期只来自 ADR-0011 §2–§4 与 docs/契约评审材料.md §11，不读实现推导。
/// </summary>
public sealed class WriteThresholdSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-write-threshold-settings",
        Guid.NewGuid().ToString("N"));

    public WriteThresholdSettingsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void MissingSettingsFile_UsesDefaults_AndDoesNotCreateFile()
    {
        var path = Path.Combine(_root, "settings.json");
        var store = new TrustedSettingsStore(path);

        var loaded = store.LoadWriteApproval();

        Assert.Equal(WriteApprovalThresholds.Default, loaded.Thresholds);
        Assert.Equal(new WriteApprovalThresholds(10, 300, 2097152), loaded.Thresholds);
        Assert.False(loaded.HasInvalidFields);
        Assert.False(File.Exists(path), "读取缺失的配置文件不应写盘");
    }

    [Fact]
    public void MissingFieldsOfExistingSection_FallBackToDefaults()
    {
        var path = WriteSettings("""{"writeApproval":{"maxAutoWriteFiles":5}}""");

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(new WriteApprovalThresholds(5, 300, 2097152), loaded.Thresholds);
        Assert.False(loaded.HasInvalidFields);
    }

    [Fact]
    public void InvalidField_FallsBackOnlyThatField_AndReportsIt()
    {
        var path = WriteSettings(
            """{"writeApproval":{"maxAutoWriteFiles":-1,"maxAutoWriteLines":50,"maxAutoWriteBytes":2.5}}""");

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(new WriteApprovalThresholds(10, 50, 2097152), loaded.Thresholds);
        Assert.Equal(
            ["maxAutoWriteFiles", "maxAutoWriteBytes"],
            loaded.InvalidFields.ToArray());
        Assert.StartsWith("写入阈值配置无效，已回退默认值：", loaded.Warning);
        Assert.Contains("maxAutoWriteFiles", loaded.Warning);
        Assert.Contains("maxAutoWriteBytes", loaded.Warning);
    }

    [Theory]
    [InlineData("""{"writeApproval":{"maxAutoWriteFiles":1001}}""")]
    [InlineData("""{"writeApproval":{"maxAutoWriteLines":100001}}""")]
    [InlineData("""{"writeApproval":{"maxAutoWriteBytes":1073741825}}""")]
    [InlineData("""{"writeApproval":{"maxAutoWriteFiles":"10"}}""")]
    public void OutOfRangeOrWrongTypeField_FallsBackToDefault(string content)
    {
        var path = WriteSettings(content);

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(WriteApprovalThresholds.Default, loaded.Thresholds);
        Assert.True(loaded.HasInvalidFields);
    }

    [Fact]
    public void CorruptedJson_FallsBackToAllDefaults_AndIsNotRewritten()
    {
        var path = WriteSettings("{ \"writeApproval\": ");

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(WriteApprovalThresholds.Default, loaded.Thresholds);
        Assert.Equal(
            ["maxAutoWriteFiles", "maxAutoWriteLines", "maxAutoWriteBytes"],
            loaded.InvalidFields.ToArray());
        Assert.Equal("{ \"writeApproval\": ", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("-1", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("10.5", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("abc", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("1001", "300", "2097152", WriteApprovalThresholds.FilesErrorMessage)]
    [InlineData("10", "-1", "2097152", WriteApprovalThresholds.LinesErrorMessage)]
    [InlineData("10", "100001", "2097152", WriteApprovalThresholds.LinesErrorMessage)]
    [InlineData("10", "300", "-1", WriteApprovalThresholds.BytesErrorMessage)]
    [InlineData("10", "300", "2.5", WriteApprovalThresholds.BytesErrorMessage)]
    [InlineData("10", "300", "1073741825", WriteApprovalThresholds.BytesErrorMessage)]
    public void TryParse_RejectsIllegalText_WithFixedMessage(
        string files,
        string lines,
        string bytes,
        string expectedMessage)
    {
        Assert.False(WriteApprovalThresholds.TryParse(files, lines, bytes, out _, out var error));
        Assert.Equal(expectedMessage, error);
    }

    [Theory]
    [InlineData("0", "0", "0")]
    [InlineData("1000", "100000", "1073741824")]
    public void TryParse_AcceptsBoundaryValues(string files, string lines, string bytes)
    {
        Assert.True(WriteApprovalThresholds.TryParse(files, lines, bytes, out var thresholds, out var error));
        Assert.Null(error);
        Assert.Equal(
            new WriteApprovalThresholds(
                int.Parse(files, System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(lines, System.Globalization.CultureInfo.InvariantCulture),
                long.Parse(bytes, System.Globalization.CultureInfo.InvariantCulture)),
            thresholds);
    }

    [Fact]
    public void Save_RejectsOutOfRange_AndKeepsFileUnchanged()
    {
        var path = WriteSettings(
            """{"readAccess":{"mode":"allowlist","allowlistDirectories":["/tmp/keep"]}}""");
        var before = File.ReadAllText(path);
        var store = new TrustedSettingsStore(path);

        var saved = store.TrySaveWriteApproval(
            new WriteApprovalThresholds(-1, 300, 2097152),
            out var error);

        Assert.False(saved);
        Assert.Equal(WriteApprovalThresholds.FilesErrorMessage, error);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(WriteApprovalThresholds.Default, store.LoadWriteApproval().Thresholds);
    }

    [Fact]
    public void SavingThresholdsKeepsReadAccess_AndSavingReadPolicyKeepsThresholds()
    {
        var path = Path.Combine(_root, "settings.json");
        var store = new TrustedSettingsStore(path);
        var policy = new ReadPolicySnapshot(ReadAccessMode.Allowlist, ["/tmp/allow"]);

        store.SaveReadPolicy(policy);
        Assert.True(
            store.TrySaveWriteApproval(new WriteApprovalThresholds(3, 50, 1024), out var error));
        Assert.Null(error);

        var reloaded = new TrustedSettingsStore(path);
        Assert.Equal(new WriteApprovalThresholds(3, 50, 1024), reloaded.LoadWriteApproval().Thresholds);
        var reloadedPolicy = reloaded.LoadReadPolicy();
        Assert.Equal(ReadAccessMode.Allowlist, reloadedPolicy.Mode);
        Assert.Equal(["/tmp/allow"], reloadedPolicy.AllowlistDirectories.ToArray());

        reloaded.SaveReadPolicy(ReadPolicySnapshot.Default);

        var again = new TrustedSettingsStore(path);
        Assert.Equal(new WriteApprovalThresholds(3, 50, 1024), again.LoadWriteApproval().Thresholds);
        Assert.Equal(ReadAccessMode.DenyOutside, again.LoadReadPolicy().Mode);
    }

    [Fact]
    public void SaveThenLoad_UpperBoundsOfEachField_RoundTripWithoutInvalidFields()
    {
        var path = Path.Combine(_root, "settings.json");
        var thresholds = new WriteApprovalThresholds(
            10,
            WriteApprovalThresholds.MaxAllowedAutoWriteLines,
            WriteApprovalThresholds.MaxAllowedAutoWriteBytes);

        Assert.True(new TrustedSettingsStore(path).TrySaveWriteApproval(thresholds, out var error));
        Assert.Null(error);

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(thresholds, loaded.Thresholds);
        Assert.False(loaded.HasInvalidFields, "各维上限值保存后必须原样读回，不得回退默认");
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(5000)]
    [InlineData(100000)]
    public void LineThresholdBetweenFileLimitAndLineLimit_LoadsBackWithoutFallback(int lines)
    {
        var path = WriteSettings(
            JsonSerializer.Serialize(new
            {
                writeApproval = new
                {
                    maxAutoWriteFiles = 10,
                    maxAutoWriteLines = lines,
                    maxAutoWriteBytes = 2097152
                }
            }));

        var loaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(new WriteApprovalThresholds(10, lines, 2097152), loaded.Thresholds);
        Assert.False(loaded.HasInvalidFields, $"行数 {lines} 在 0–100000 内，不得被判为非法");
    }

    [Fact]
    public void Save_RejectsLineThresholdAboveUpperBound()
    {
        var path = WriteSettings(
            """{"readAccess":{"mode":"denyOutside","allowlistDirectories":[]}}""");
        var before = File.ReadAllText(path);

        var saved = new TrustedSettingsStore(path).TrySaveWriteApproval(
            new WriteApprovalThresholds(10, 100001, 2097152),
            out var error);

        Assert.False(saved);
        Assert.Equal(WriteApprovalThresholds.LinesErrorMessage, error);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void SavedThresholdsSurviveRestart_AndFileHasNoSecretFields()
    {
        var path = Path.Combine(_root, "settings.json");
        Assert.True(
            new TrustedSettingsStore(path).TrySaveWriteApproval(
                new WriteApprovalThresholds(3, 50, 1024),
                out var error));
        Assert.Null(error);

        var reloaded = new TrustedSettingsStore(path).LoadWriteApproval();

        Assert.Equal(new WriteApprovalThresholds(3, 50, 1024), reloaded.Thresholds);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("apikey", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string WriteSettings(string content)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, content);
        return path;
    }
}
