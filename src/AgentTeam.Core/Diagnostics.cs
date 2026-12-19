using System.Text.RegularExpressions;

namespace AgentTeam.Core;

/// <summary>
/// 失败诊断：稳定错误码 + 脱敏后的可读原因。写进 <c>RunFinished</c> 载荷供 CLI 与桌面显示，
/// 不含密钥、用户文件内容与完整 prompt。
/// </summary>
public sealed record RunFailure(string ErrorCode, string Message, string? ExceptionType = null)
{
    /// <summary>由异常构造诊断：错误码由调用方给出，原因与异常类型都经脱敏，避免把密钥写进事件。</summary>
    public static RunFailure FromException(string errorCode, Exception exception)
        => new(errorCode, DiagnosticSanitizer.Sanitize(exception.Message), exception.GetType().Name);
}

/// <summary>
/// 诊断文本脱敏：折叠空白、掩码密钥类片段、限长。日志与事件载荷共用同一实现，
/// 避免两处规则漂移；宁可丢信息，也不把凭据写出去。
/// </summary>
public static partial class DiagnosticSanitizer
{
    public const int MaxMessageLength = 300;

    public static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = Whitespace().Replace(value, " ").Trim();
        text = BearerToken().Replace(text, "Bearer ***");
        text = SecretKey().Replace(text, "sk-***");
        text = SecretAssignment().Replace(text, "$1=***");

        return text.Length <= MaxMessageLength ? text : text[..MaxMessageLength] + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]{6,}={0,2}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"(?i)\bsk-[A-Za-z0-9_\-]{6,}")]
    private static partial Regex SecretKey();

    /// <summary>
    /// 键值形态的密钥：键本身可能带引号（JSON 的 <c>"api_key": "…"</c>），值可能用双引号或单引号包裹，
    /// 冒号与等号、键值之间允许空白。
    /// </summary>
    [GeneratedRegex(
        @"(?i)\b(api[-_]?key|access[-_]?token|token|secret|password|authorization)\b[""']?\s*[:=]\s*[""']?[^\s,;""']+[""']?")]
    private static partial Regex SecretAssignment();
}
