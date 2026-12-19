using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;

namespace AgentTeam.Runtime;

/// <summary>
/// 诊断错误码的固定形态：领域前缀 + 枚举名的 camelCase 形式（如 <c>model.credentialMissing</c>、
/// <c>run.maxSteps</c>）。CLI 退出码与日志检索都依赖这一层，不要在调用点临时拼字符串。
/// </summary>
public static class DiagnosticCodes
{
    /// <summary>运行期未被捕获的异常：错误码固定，便于与模型错误区分。</summary>
    public const string UnhandledException = "run.unhandledException";

    public static string ModelError(ModelErrorKind kind) => Compose("model", kind.ToString());

    public static string RunStop(StopReason reason) => Compose("run", reason.ToString());

    /// <summary>把模型异常转成可落事件的诊断：错误码按 Kind 映射，原因与异常类型均已脱敏。</summary>
    public static RunFailure FromModelException(ModelException exception)
        => RunFailure.FromException(ModelError(exception.Kind), exception);

    private static string Compose(string domain, string name)
        => $"{domain}.{JsonNamingPolicy.CamelCase.ConvertName(name)}";
}

/// <summary>
/// <c>RunFinished</c> 载荷中诊断字段的单一解析点：CLI 与桌面共用，字段名改动只改这里。
/// 旧载荷没有这两个字段时返回 false，调用方按“无诊断”降级，事件契约保持向后兼容。
/// </summary>
public static class RunFinishedPayload
{
    public const string ErrorCodeProperty = "errorCode";

    public const string MessageProperty = "message";

    public static bool TryReadDiagnostic(string payloadJson, out string? errorCode, out string? message)
    {
        errorCode = null;
        message = null;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty(ErrorCodeProperty, out var code) && code.ValueKind == JsonValueKind.String)
            {
                errorCode = code.GetString();
            }

            if (root.TryGetProperty(MessageProperty, out var text) && text.ValueKind == JsonValueKind.String)
            {
                message = text.GetString();
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(errorCode) || !string.IsNullOrWhiteSpace(message);
    }
}
