using System.Net;
using System.Text;
using AgentTeam.Model;
using Xunit;

namespace AgentTeam.Integration.Tests;

public sealed class ModelClientTests
{
    private const string TextStream =
        """
        data: {"choices":[{"delta":{"content":"你"},"finish_reason":null}]}

        data: {"choices":[{"delta":{"content":"好"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2}}

        data: [DONE]

        """;

    [Fact]
    public async Task StreamsTextDeltasUsageAndCompletion()
    {
        var handler = new StubHandler().Enqueue(Sse(TextStream));
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a"));

        var events = await ReadAllAsync(client, Request("main"));

        Assert.Equal(new[] { "你", "好" }, events.OfType<ModelTextDelta>().Select(e => e.Text).ToArray());
        var usage = Assert.Single(events.OfType<ModelUsage>());
        Assert.Equal(3L, usage.InputTokens);
        Assert.Equal(2L, usage.OutputTokens);
        Assert.Equal(ModelFinishReason.Stop, Assert.Single(events.OfType<ModelCompleted>()).Reason);
        Assert.Equal("https://a.test/v1/chat/completions", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task AggregatesToolCallFragmentsIntoCompleteCall()
    {
        var stream =
            """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"write_file","arguments":"{\"pa"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"th\":\"a.md\"}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """;

        var handler = new StubHandler().Enqueue(Sse(stream));
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a"));

        var events = await ReadAllAsync(client, Request("main"));

        Assert.Equal(2, events.OfType<ModelToolCallDelta>().Count());
        var call = Assert.Single(events.OfType<ModelToolCallCompleted>());
        Assert.Equal("call_1", call.Id);
        Assert.Equal("write_file", call.Name);
        Assert.Equal("""{"path":"a.md"}""", call.ArgumentsJson);
        Assert.Equal(ModelFinishReason.ToolCalls, Assert.Single(events.OfType<ModelCompleted>()).Reason);
    }

    [Fact]
    public async Task AuthenticationFailureIsNotRetried_AndMessageHasNoSecret()
    {
        var handler = new StubHandler().Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a", maxRetries: 2));

        var exception = await Assert.ThrowsAsync<ModelException>(
            () => ReadAllAsync(client, Request("main")));

        Assert.Equal(ModelErrorKind.Authentication, exception.Kind);
        Assert.False(exception.Retryable);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain("test-key-", exception.Message);
    }

    [Fact]
    public async Task ServerErrorIsRetriedThenSucceeds()
    {
        var handler = new StubHandler()
            .Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError))
            .Enqueue(Sse(TextStream));
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a", maxRetries: 1));

        var events = await ReadAllAsync(client, Request("main"));

        Assert.Equal(2, handler.Calls);
        Assert.Equal(ModelFinishReason.Stop, Assert.Single(events.OfType<ModelCompleted>()).Reason);
    }

    [Fact]
    public async Task MissingToolCallingCapability_IsRejectedBeforeHttp()
    {
        var handler = new StubHandler();
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a", toolCalling: false));

        var request = Request("main") with
        {
            Tools = [new ToolDefinition("read_file", "读取文件", "{\"type\":\"object\"}")]
        };

        var exception = await Assert.ThrowsAsync<ModelException>(() => ReadAllAsync(client, request));

        Assert.Equal(ModelErrorKind.Capability, exception.Kind);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task MissingCredential_IsRejectedBeforeHttp()
    {
        var handler = new StubHandler();
        using var http = new HttpClient(handler);
        var client = CreateClient(http, Profile("main", "https://a.test/v1", "model-a", credentialRef: "missing"));

        var exception = await Assert.ThrowsAsync<ModelException>(() => ReadAllAsync(client, Request("main")));

        Assert.Equal(ModelErrorKind.CredentialMissing, exception.Kind);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SwitchingProvider_AffectsOnlyTheNextCall()
    {
        var handler = new StubHandler().Enqueue(Sse(TextStream)).Enqueue(Sse(TextStream));
        using var http = new HttpClient(handler);
        var registry = new InMemoryProviderRegistry();
        registry.Upsert(Profile("a", "https://a.test/v1", "model-a", credentialRef: "cred-a"));
        registry.Upsert(Profile("b", "https://b.test/v1", "model-b", credentialRef: "cred-b"));
        var client = new OpenAiModelClient(http, registry, new StubCredentials());

        await ReadAllAsync(client, Request("a"));
        await ReadAllAsync(client, Request("b"));

        Assert.Equal("https://a.test/v1/chat/completions", handler.Requests[0]);
        Assert.Equal("https://b.test/v1/chat/completions", handler.Requests[1]);
        Assert.Contains("\"model\":\"model-a\"", handler.Bodies[0]);
        Assert.Contains("\"model\":\"model-b\"", handler.Bodies[1]);
        Assert.Equal("test-key-cred-a", handler.Authorizations[0]);
        Assert.Equal("test-key-cred-b", handler.Authorizations[1]);
    }

    [Fact]
    public void Registry_SupportsAddReplaceAndRemove()
    {
        var registry = new InMemoryProviderRegistry();
        registry.Upsert(Profile("a", "https://a.test/v1", "model-a"));
        registry.Upsert(Profile("b", "https://b.test/v1", "model-b"));
        registry.Upsert(Profile("a", "https://a.test/v1", "model-a2"));

        Assert.Equal(2, registry.List().Count);
        Assert.Equal("model-a2", registry.Get("a")!.Model);
        Assert.True(registry.Remove("b"));
        Assert.Single(registry.List());
        Assert.Null(registry.Get("b"));
    }

    private static IModelClient CreateClient(HttpClient http, params ProviderProfile[] profiles)
    {
        var registry = new InMemoryProviderRegistry();
        foreach (var profile in profiles)
        {
            registry.Upsert(profile);
        }

        return new OpenAiModelClient(http, registry, new StubCredentials());
    }

    private static ProviderProfile Profile(
        string id,
        string baseUrl,
        string model,
        bool toolCalling = true,
        int maxRetries = 0,
        string? credentialRef = null)
    {
        return new ProviderProfile(
            Id: id,
            Protocol: ProviderProtocol.OpenAiChat,
            BaseUrl: baseUrl,
            Model: model,
            CredentialRef: credentialRef ?? $"cred-{id}",
            Capabilities: new ProviderCapabilities(toolCalling),
            Settings: new ProviderSettings(MaxRetries: maxRetries, RetryBaseDelayMs: 1, Timeout: TimeSpan.FromSeconds(5)));
    }

    private static ModelRequest Request(string providerId)
    {
        return new ModelRequest(providerId, [new ModelMessage("user", "hi")]);
    }

    private static async Task<List<ModelEvent>> ReadAllAsync(IModelClient client, ModelRequest request)
    {
        var events = new List<ModelEvent>();
        await foreach (var modelEvent in client.StreamAsync(request))
        {
            events.Add(modelEvent);
        }

        return events;
    }

    private static Func<HttpResponseMessage> Sse(string body)
    {
        return () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubCredentials : ICredentialResolver
    {
        public string? Resolve(string credentialRef)
        {
            return credentialRef == "missing" ? null : $"test-key-{credentialRef}";
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public int Calls { get; private set; }

        public List<string> Requests { get; } = [];

        public List<string?> Authorizations { get; } = [];

        public List<string> Bodies { get; } = [];

        public StubHandler Enqueue(Func<HttpResponseMessage> response)
        {
            _responses.Enqueue(response);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            Requests.Add(request.RequestUri!.ToString());
            Authorizations.Add(request.Headers.Authorization?.Parameter);
            Bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("测试未配置响应");
            }

            return _responses.Dequeue()();
        }
    }
}
