using System.Globalization;

namespace AgentTeam.Tools;

/// <summary>
/// 写入审批阈值：单次 Run 内自动写入的文件数 / 行数（新增 + 删除）/ 字节数上限。
/// 0 表示该维恒超阈值（所有写入都需确认），不是“关闭确认”或“不受限”；
/// 判定必须显式短路，不能只靠“预估 &gt; 上限”，否则空内容写入会被自动放行。
/// </summary>
public sealed record WriteApprovalThresholds(
    int MaxAutoWriteFiles,
    int MaxAutoWriteLines,
    long MaxAutoWriteBytes)
{
    public const int DefaultMaxAutoWriteFiles = 10;
    public const int DefaultMaxAutoWriteLines = 300;
    public const long DefaultMaxAutoWriteBytes = 2L * 1024 * 1024;

    public const int MaxAllowedAutoWriteFiles = 1000;
    public const int MaxAllowedAutoWriteLines = 100_000;
    public const long MaxAllowedAutoWriteBytes = 1024L * 1024 * 1024;

    public const string FilesErrorMessage = "写入阈值：文件数需为 0–1000 的整数。";
    public const string LinesErrorMessage = "写入阈值：行数需为 0–100000 的整数。";
    public const string BytesErrorMessage = "写入阈值：字节数需为 0–1073741824 的整数。";
    public const string SaveFailedMessage = "写入阈值保存失败，请检查设置文件是否可写。";

    public static WriteApprovalThresholds Default { get; } = new(
        DefaultMaxAutoWriteFiles,
        DefaultMaxAutoWriteLines,
        DefaultMaxAutoWriteBytes);

    /// <summary>任一维为 0：本次 Run 内所有写入都需确认，且会话豁免不生效。</summary>
    public bool RequiresApprovalForEveryWrite
        => MaxAutoWriteFiles == 0 || MaxAutoWriteLines == 0 || MaxAutoWriteBytes == 0;

    /// <summary>保存前校验：三项都必须是范围内的整数，任一不合法返回 false 并给出该字段的固定文案。</summary>
    public static bool TryValidate(WriteApprovalThresholds thresholds, out string? errorMessage)
    {
        if (thresholds.MaxAutoWriteFiles is < 0 or > MaxAllowedAutoWriteFiles)
        {
            errorMessage = FilesErrorMessage;
            return false;
        }

        if (thresholds.MaxAutoWriteLines is < 0 or > MaxAllowedAutoWriteLines)
        {
            errorMessage = LinesErrorMessage;
            return false;
        }

        if (thresholds.MaxAutoWriteBytes is < 0 or > MaxAllowedAutoWriteBytes)
        {
            errorMessage = BytesErrorMessage;
            return false;
        }

        errorMessage = null;
        return true;
    }

    /// <summary>
    /// 设置页文本输入的解析与校验：空值、非十进制整数、小数、负号、超范围一律拒绝，
    /// 并按字段给出固定文案；只有三项都合法才输出阈值。
    /// </summary>
    public static bool TryParse(
        string? maxAutoWriteFiles,
        string? maxAutoWriteLines,
        string? maxAutoWriteBytes,
        out WriteApprovalThresholds thresholds,
        out string? errorMessage)
    {
        thresholds = Default;

        if (!TryParseInt(maxAutoWriteFiles, MaxAllowedAutoWriteFiles, out var files))
        {
            errorMessage = FilesErrorMessage;
            return false;
        }

        if (!TryParseInt(maxAutoWriteLines, MaxAllowedAutoWriteLines, out var lines))
        {
            errorMessage = LinesErrorMessage;
            return false;
        }

        if (!TryParseLong(maxAutoWriteBytes, MaxAllowedAutoWriteBytes, out var bytes))
        {
            errorMessage = BytesErrorMessage;
            return false;
        }

        thresholds = new WriteApprovalThresholds(files, lines, bytes);
        errorMessage = null;
        return true;
    }

    private static bool TryParseInt(string? text, int max, out int value)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value <= max;

    private static bool TryParseLong(string? text, long max, out long value)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value <= max;
}
