using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace AgentTeam.Model;

/// <summary>
/// OpenAI 兼容（Chat Completions + SSE）适配器。
/// 只做协议转换与错误映射；不做业务判断，重试仅覆盖“建立连接/拿到响应头”阶段，
/// 一旦开始向调用方输出内容就不再自动重试，避免重复增量。
/// </summary>
public sealed class OpenAiModelClient : IModelClient
{
    private readonly HttpClient _http;
    private readonly IProviderRegistry _registry;
    private readonly ICredentialResolver _credentials;
    private readonly TimeProvider _timeProvider;

    public OpenAiModelClient(
        HttpClient http,
        IProviderRegistry registry,
        ICredentialResolver credentials,
        TimeProvider? timeProvider = null)
    {
        _http = http;
        _registry = registry;
        _credentials = credentials;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async IAsyncEnumerable<ModelEvent> StreamAsync(
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var profile = _registry.Get(request.ProviderId)
            ?? throw new ModelException(
                ModelErrorKind.InvalidRequest,
                $"provider 档位不存在：{request.ProviderId}",
                retryable: false);

        if (request.Tools is { Count: > 0 } && !profile.Capabilities.ToolCalling)
        {
            throw new ModelException(
                ModelErrorKind.Capability,
                $"provider「{profile.Id}」未声明工具调用能力，已拒绝执行",
                retryable: false);
        }

        var secret = _credentials.Resolve(profile.CredentialRef);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ModelException(
                ModelErrorKind.CredentialMissing,
                $"未找到凭据引用：{profile.CredentialRef}",
                retryable: false);
        }

        var (response, attempts) = await SendWithRetryAsync(profile, request, secret, cancellationToken)
            .ConfigureAwait(false);

        using var responseScope = response;
        yield return new ModelAttempt(attempts, profile.Model);

        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        streamCancellation.CancelAfter(profile.Settings.EffectiveTimeout);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        var pendingCalls = new Dictionary<int, PendingToolCall>();
        var finishReason = ModelFinishReason.Other;

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(streamCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelException(
                    ModelErrorKind.Timeout,
                    "读取模型响应流超时",
                    retryable: false);
            }

            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || line[0] == ':')
            {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line.Substring(5).Trim();
            if (payload.Length == 0)
            {
                continue;
            }

            if (payload == "[DONE]")
            {
                break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(payload);
            }
            catch (JsonException exception)
            {
                throw new ModelException(
                    ModelErrorKind.Protocol,
                    "无法解析模型返回的流式数据",
                    retryable: false,
                    innerException: exception);
            }

            using (document)
            {
                var root = document.RootElement;

                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    yield return ReadUsage(usage);
                }

                if (!root.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    continue;
                }

                var choice = choices[0];

                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    if (delta.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String)
                    {
                        var text = content.GetString();
                        if (!string.IsNullOrEmpty(text))
                        {
                            yield return new ModelTextDelta(text);
                        }
                    }

                    if (delta.TryGetProperty("tool_calls", out var toolCalls)
                        && toolCalls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var call in toolCalls.EnumerateArray())
                        {
                            var index = call.TryGetProperty("index", out var indexElement)
                                && indexElement.ValueKind == JsonValueKind.Number
                                ? indexElement.GetInt32()
                                : 0;

                            var id = ReadString(call, "id");
                            string? name = null;
                            var arguments = string.Empty;

                            if (call.TryGetProperty("function", out var function)
                                && function.ValueKind == JsonValueKind.Object)
                            {
                                name = ReadString(function, "name");
                                arguments = ReadString(function, "arguments") ?? string.Empty;
                            }

                            var pending = GetOrAdd(pendingCalls, index);
                            if (!string.IsNullOrEmpty(id))
                            {
                                pending.Id = id;
                            }

                            if (!string.IsNullOrEmpty(name))
                            {
                                pending.Name = name;
                            }

                            pending.Arguments.Append(arguments);
                            yield return new ModelToolCallDelta(index, id, name, arguments);
                        }
                    }
                }

                if (choice.TryGetProperty("finish_reason", out var finish)
                    && finish.ValueKind == JsonValueKind.String)
                {
                    finishReason = MapFinishReason(finish.GetString());
                }
            }
        }

        foreach (var pending in pendingCalls.OrderBy(pair => pair.Key))
        {
            var call = pending.Value;
            if (string.IsNullOrEmpty(call.Id) || string.IsNullOrEmpty(call.Name))
            {
                throw new ModelException(
                    ModelErrorKind.Protocol,
                    "模型返回的工具调用缺少 id 或名称",
                    retryable: false);
            }

            yield return new ModelToolCallCompleted(call.Id, call.Name, call.Arguments.ToString());
        }

        if (finishReason == ModelFinishReason.Other && pendingCalls.Count > 0)
        {
            finishReason = ModelFinishReason.ToolCalls;
        }

        yield return new ModelCompleted(finishReason);
    }

    private async Task<(HttpResponseMessage Response, int Attempts)> SendWithRetryAsync(
        ProviderProfile profile,
        ModelRequest request,
        string secret,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{profile.BaseUrl.TrimEnd('/')}/chat/completions");
        var payload = BuildPayload(request, profile);

        for (var attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(profile.Settings.EffectiveTimeout);

            try
            {
                var response = await _http
                    .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return (response, attempt + 1);
                }

                var error = MapStatus(response.StatusCode);
                var retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();

                if (error.Retryable && attempt < profile.Settings.MaxRetries)
                {
                    await DelayAsync(profile, attempt, retryAfter, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw error;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < profile.Settings.MaxRetries)
                {
                    await DelayAsync(profile, attempt, null, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new ModelException(ModelErrorKind.Timeout, "连接模型服务超时", retryable: true);
            }
            catch (HttpRequestException exception)
            {
                if (attempt < profile.Settings.MaxRetries)
                {
                    await DelayAsync(profile, attempt, null, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new ModelException(
                    ModelErrorKind.Network,
                    "无法连接模型服务",
                    retryable: true,
                    innerException: exception);
            }
        }
    }

    private async Task DelayAsync(
        ProviderProfile profile,
        int attempt,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken)
    {
        var delay = retryAfter
            ?? TimeSpan.FromMilliseconds(profile.Settings.RetryBaseDelayMs * Math.Pow(2, attempt));

        if (delay > TimeSpan.FromSeconds(10))
        {
            delay = TimeSpan.FromSeconds(10);
        }

        await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildPayload(ModelRequest request, ProviderProfile profile)
    {
        var messages = new List<object>();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new { role = "system", content = request.SystemPrompt });
        }

        foreach (var message in request.Messages)
        {
            if (message.ToolCalls is { Count: > 0 })
            {
                messages.Add(new
                {
                    role = message.Role,
                    content = message.Content,
                    tool_calls = message.ToolCalls.Select(call => new
                    {
                        id = call.Id,
                        type = "function",
                        function = new { name = call.Name, arguments = call.ArgumentsJson }
                    }).ToArray()
                });
                continue;
            }

            if (!string.IsNullOrEmpty(message.ToolCallId))
            {
                messages.Add(new
                {
                    role = message.Role,
                    tool_call_id = message.ToolCallId,
                    content = message.Content
                });
                continue;
            }

            messages.Add(new { role = message.Role, content = message.Content });
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = profile.Model,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true },
            ["temperature"] = request.Temperature ?? profile.Settings.Temperature,
            ["max_tokens"] = request.MaxOutputTokens ?? profile.Settings.MaxOutputTokens,
            ["messages"] = messages
        };

        if (request.Tools is not { Count: > 0 })
        {
            return JsonSerializer.Serialize(payload);
        }

        var documents = new List<JsonDocument>();
        try
        {
            payload["tools"] = request.Tools.Select(tool =>
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(tool.ParametersJson);
                }
                catch (JsonException exception)
                {
                    throw new ModelException(
                        ModelErrorKind.InvalidRequest,
                        $"工具「{tool.Name}」的参数 schema 不是合法 JSON",
                        retryable: false,
                        innerException: exception);
                }

                documents.Add(document);
                return (object)new
                {
                    type = "function",
                    function = new
                    {
                        name = tool.Name,
                        description = tool.Description,
                        parameters = document.RootElement
                    }
                };
            }).ToArray();

            return JsonSerializer.Serialize(payload);
        }
        finally
        {
            foreach (var document in documents)
            {
                document.Dispose();
            }
        }
    }

    private static ModelException MapStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => new ModelException(
                ModelErrorKind.Authentication, "模型服务认证失败，请检查凭据引用", retryable: false, code),
            HttpStatusCode.Forbidden => new ModelException(
                ModelErrorKind.PermissionDenied, "模型服务拒绝访问", retryable: false, code),
            HttpStatusCode.RequestTimeout => new ModelException(
                ModelErrorKind.Timeout, "模型服务超时", retryable: true, code),
            HttpStatusCode.TooManyRequests => new ModelException(
                ModelErrorKind.RateLimited, "模型服务限流", retryable: true, code),
            _ when code >= 500 => new ModelException(
                ModelErrorKind.Server, $"模型服务错误（{code}）", retryable: true, code),
            _ => new ModelException(
                ModelErrorKind.InvalidRequest, $"模型请求被拒绝（{code}）", retryable: false, code)
        };
    }

    private static ModelUsage ReadUsage(JsonElement usage)
    {
        long? cachedRead = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails)
            && promptDetails.ValueKind == JsonValueKind.Object
            && promptDetails.TryGetProperty("cached_tokens", out var cached)
            && cached.ValueKind == JsonValueKind.Number)
        {
            cachedRead = cached.GetInt64();
        }
        else if (usage.TryGetProperty("prompt_cache_hit_tokens", out var hit)
                 && hit.ValueKind == JsonValueKind.Number)
        {
            cachedRead = hit.GetInt64();
        }

        long? cacheWrite = usage.TryGetProperty("cache_creation_input_tokens", out var creation)
                           && creation.ValueKind == JsonValueKind.Number
            ? creation.GetInt64()
            : null;

        long? reasoning = null;
        if (usage.TryGetProperty("completion_tokens_details", out var completionDetails)
            && completionDetails.ValueKind == JsonValueKind.Object
            && completionDetails.TryGetProperty("reasoning_tokens", out var reasoningElement)
            && reasoningElement.ValueKind == JsonValueKind.Number)
        {
            reasoning = reasoningElement.GetInt64();
        }

        return new ModelUsage(
            ReadLong(usage, "prompt_tokens"),
            ReadLong(usage, "completion_tokens"),
            cachedRead,
            cacheWrite,
            reasoning);
    }

    private static ModelFinishReason MapFinishReason(string? reason)
    {
        return reason switch
        {
            "stop" => ModelFinishReason.Stop,
            "length" => ModelFinishReason.Length,
            "tool_calls" or "function_call" => ModelFinishReason.ToolCalls,
            "content_filter" => ModelFinishReason.ContentFilter,
            _ => ModelFinishReason.Other
        };
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long ReadLong(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : 0;
    }

    private static PendingToolCall GetOrAdd(Dictionary<int, PendingToolCall> calls, int index)
    {
        if (!calls.TryGetValue(index, out var pending))
        {
            pending = new PendingToolCall();
            calls[index] = pending;
        }

        return pending;
    }

    private sealed class PendingToolCall
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();
    }
}
