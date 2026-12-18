namespace AgentTeam.Model;

/// <summary>统一的消息形态，屏蔽各厂商协议差异；工具结果通过 ToolCallId 关联。</summary>
public sealed record ModelMessage(
    string Role,
    string Content,
    IReadOnlyList<ModelToolCall>? ToolCalls = null,
    string? ToolCallId = null);

/// <summary>模型返回/回填的工具调用（已由适配器聚合为完整参数）。</summary>
public sealed record ModelToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

/// <summary>可暴露给模型的工具定义；ParametersJson 必须是 JSON Schema 对象。</summary>
public sealed record ToolDefinition(
    string Name,
    string Description,
    string ParametersJson);

public sealed record ModelRequest(
    string ProviderId,
    IReadOnlyList<ModelMessage> Messages,
    IReadOnlyList<ToolDefinition>? Tools = null,
    string? SystemPrompt = null,
    double? Temperature = null,
    int? MaxOutputTokens = null);

/// <summary>模型结束原因；与运行状态无关，只描述这次生成为何停止。</summary>
public enum ModelFinishReason
{
    Stop,
    Length,
    ToolCalls,
    ContentFilter,
    Other
}

/// <summary>统一的流式事件；UI 消费文本增量，Runtime 消费工具调用完成与用量。</summary>
public abstract record ModelEvent;

public sealed record ModelTextDelta(string Text) : ModelEvent;

public sealed record ModelToolCallDelta(int Index, string? Id, string? Name, string ArgumentsFragment) : ModelEvent;

public sealed record ModelToolCallCompleted(string Id, string Name, string ArgumentsJson) : ModelEvent;

/// <summary>
/// 一次生成的用量。缓存读/写与推理 token 为可选：字段缺失时保持 null（不猜 0），
/// 由调用方标记 usage 不完整；推理 token 通常已含在 OutputTokens 内，不重复计价。
/// </summary>
public sealed record ModelUsage(
    long InputTokens,
    long OutputTokens,
    long? CachedReadTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null) : ModelEvent;

/// <summary>本次调用实际经历的尝试次数（含重试）与解析后的模型 ID，流开始前发出。</summary>
public sealed record ModelAttempt(int Attempts, string Model = "") : ModelEvent;

public sealed record ModelCompleted(ModelFinishReason Reason) : ModelEvent;

public enum ProviderProtocol
{
    OpenAiChat
}

/// <summary>能力声明：提交前据此校验，不满足时直接拒绝而不是静默降级。</summary>
public sealed record ProviderCapabilities(
    bool ToolCalling,
    bool Streaming = true,
    bool ParallelToolCalls = false,
    int MaxContextTokens = 128_000);

/// <summary>单次调用的默认参数与重试策略。</summary>
public sealed record ProviderSettings(
    double Temperature = 0.2,
    int MaxOutputTokens = 4096,
    int MaxRetries = 3,
    int RetryBaseDelayMs = 200,
    TimeSpan? Timeout = null)
{
    public TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromSeconds(120);
}

/// <summary>provider 档位：端点、模型、凭据引用与能力声明；密钥不在其中。</summary>
public sealed record ProviderProfile(
    string Id,
    ProviderProtocol Protocol,
    string BaseUrl,
    string Model,
    string CredentialRef,
    ProviderCapabilities Capabilities,
    ProviderSettings Settings);

public enum ModelErrorKind
{
    CredentialMissing,
    Capability,
    Authentication,
    PermissionDenied,
    RateLimited,
    InvalidRequest,
    Server,
    Timeout,
    Network,
    Protocol,
    Canceled
}

/// <summary>统一的模型异常；消息中不得包含密钥或完整请求体。</summary>
public sealed class ModelException : Exception
{
    public ModelException(
        ModelErrorKind kind,
        string message,
        bool retryable,
        int? statusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Retryable = retryable;
        StatusCode = statusCode;
    }

    public ModelErrorKind Kind { get; }

    public bool Retryable { get; }

    public int? StatusCode { get; }
}

/// <summary>凭据解析：只按引用名取密钥，返回值不得写入配置或日志。</summary>
public interface ICredentialResolver
{
    string? Resolve(string credentialRef);
}

public interface IProviderRegistry
{
    void Upsert(ProviderProfile profile);

    bool Remove(string providerId);

    ProviderProfile? Get(string providerId);

    IReadOnlyList<ProviderProfile> List();
}

/// <summary>档位注册表的内存实现；持久化与设置界面属于 P1-06。</summary>
public sealed class InMemoryProviderRegistry : IProviderRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProviderProfile> _profiles = new(StringComparer.Ordinal);

    public void Upsert(ProviderProfile profile)
    {
        lock (_gate)
        {
            _profiles[profile.Id] = profile;
        }
    }

    public bool Remove(string providerId)
    {
        lock (_gate)
        {
            return _profiles.Remove(providerId);
        }
    }

    public ProviderProfile? Get(string providerId)
    {
        lock (_gate)
        {
            return _profiles.GetValueOrDefault(providerId);
        }
    }

    public IReadOnlyList<ProviderProfile> List()
    {
        lock (_gate)
        {
            return _profiles.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();
        }
    }
}

/// <summary>模型调用统一入口；切换档位只需在下一次请求里换 ProviderId。</summary>
public interface IModelClient
{
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken = default);
}
