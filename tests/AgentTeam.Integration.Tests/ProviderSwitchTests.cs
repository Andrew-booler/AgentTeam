using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Text;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// provider 档位界面链路：会话内切档后下一次调用走新档位且上下文保留、
/// 无工具能力档位提交即拒绝且不发请求、增删改与设为当前可持久化、导出与配置不含密钥。
/// </summary>
public sealed class ProviderSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-provider-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;
    private readonly SqliteArtifactStore _artifacts;

    public ProviderSwitchTests()
    {
        _store = new SqliteAgentStore(new StoreOptions(_root));
        _store.InitializeAsync().GetAwaiter().GetResult();
        _artifacts = new SqliteArtifactStore(new StoreOptions(_root));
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
    public async Task Switching_provider_mid_session_routes_next_call_to_new_profile_and_keeps_context()
    {
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));

        var http = new StubHandler()
            .Then("first answer")
            .Then("second answer");
        using var httpClient = new HttpClient(http);
        var loop = CreateLoop(catalog, httpClient);
        var runner = new ActiveProviderRunner(catalog, loop);
        var viewModel = CreateViewModel(runner, catalog);
        await viewModel.InitializeAsync();

        viewModel.InputText = "first question";
        await viewModel.SendAsync();

        Assert.Equal("https://main.test/v1/chat/completions", http.Requests[0]);
        Assert.Contains("\"model\":\"model-main\"", http.Bodies[0]);

        // 界面切换：顶部下拉改选档位，等价于“设为当前”。
        var alt = viewModel.Providers.Single(row => row.Id == "alt");
        viewModel.SelectedProvider = alt;

        Assert.Equal("alt", catalog.ActiveProviderId);
        Assert.Equal("alt", viewModel.SelectedProvider?.Id);
        Assert.Contains("alt", viewModel.ProviderSummaryText);

        viewModel.InputText = "second question";
        await viewModel.SendAsync();

        Assert.Equal(2, http.Calls);
        Assert.Equal("https://alt.test/v1/chat/completions", http.Requests[1]);
        Assert.Contains("\"model\":\"model-alt\"", http.Bodies[1]);

        // 第二次请求带着上一轮的用户消息与助手回复：切档不改已存上下文的结构。
        Assert.Contains("first question", http.Bodies[1]);
        Assert.Contains("first answer", http.Bodies[1]);
        Assert.Contains("second question", http.Bodies[1]);
        Assert.Contains("Completed", viewModel.StatusText);

        var runs = await _store.ListRunsAsync(session.Id);
        Assert.Equal(2, runs.Count);
        var itemCount = 0;
        foreach (var run in runs)
        {
            itemCount += (await _store.ListItemsAsync(run.Id)).Count;
        }

        Assert.Equal(4, itemCount);
    }

    [Fact]
    public async Task Submitting_with_non_tool_profile_is_rejected_with_reason_and_no_request()
    {
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("chat-only", "https://chat.test/v1", "model-chat", "cred-chat", toolCalling: false));

        var http = new StubHandler();
        using var httpClient = new HttpClient(http);
        var loop = CreateLoop(catalog, httpClient);
        var runner = new ActiveProviderRunner(catalog, loop);
        var viewModel = CreateViewModel(runner, catalog);
        await viewModel.InitializeAsync();

        viewModel.InputText = "read the workspace";
        await viewModel.SendAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, http.Calls);
        Assert.Empty(await _store.ListRunsAsync(session.Id));
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.HasError);
        Assert.Contains("chat-only", viewModel.ErrorText);
        Assert.Contains("未声明工具调用能力", viewModel.ErrorText);
        Assert.Contains("提交被拒绝", viewModel.StatusText);

        // 输入保留，用户切到达标档位后可以直接重发。
        Assert.Equal("read the workspace", viewModel.InputText);
    }

    [Fact]
    public void Provider_settings_add_edit_delete_and_set_current_persist()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));
        var viewModel = CreateViewModel(new UnusedRunner(), catalog);

        viewModel.OpenSettings();
        Assert.True(viewModel.IsSettingsOpen);

        viewModel.BeginNewProvider();
        Assert.True(viewModel.IsNewProvider);
        viewModel.EditProviderId = "local";
        viewModel.EditEndpoint = "http://127.0.0.1:8080/v1";
        viewModel.EditModel = "local-model";
        viewModel.EditCredentialRef = "AgentTeam.Local";
        viewModel.EditToolCalling = false;

        Assert.True(viewModel.SaveProvider());
        Assert.False(viewModel.HasSettingsError);
        Assert.Equal(3, viewModel.Providers.Count);
        Assert.Contains("已保存档位", viewModel.SettingsStatusText);
        Assert.Equal("main", catalog.ActiveProviderId);

        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "local");
        viewModel.EditModel = "local-model-2";
        Assert.True(viewModel.SaveProvider());
        Assert.Equal("local-model-2", catalog.Get("local")!.Model);
        Assert.False(catalog.Get("local")!.Capabilities.ToolCalling);

        Assert.True(viewModel.SetActiveProvider("local"));
        Assert.Equal("local", catalog.ActiveProviderId);
        Assert.Equal("local", viewModel.SelectedProvider?.Id);
        Assert.Contains("下一次模型调用生效", viewModel.SettingsStatusText);

        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "alt");
        Assert.True(viewModel.DeleteProvider());
        Assert.Equal(2, viewModel.Providers.Count);
        Assert.Null(catalog.Get("alt"));

        // 重新装载同一文件：增删改与当前档位都持久化。
        var reloaded = new ProviderCatalog(catalog.FilePath);
        Assert.Equal(2, reloaded.List().Count);
        Assert.Equal("local", reloaded.ActiveProviderId);
        Assert.Equal("local-model-2", reloaded.Get("local")!.Model);
        Assert.False(reloaded.Get("local")!.Capabilities.ToolCalling);

        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "local");
        Assert.True(viewModel.DeleteProvider());
        Assert.False(viewModel.DeleteProvider());
        Assert.Contains("至少保留一个档位", viewModel.SettingsErrorText);
        Assert.Single(viewModel.Providers);
    }

    [Fact]
    public async Task Export_and_persisted_config_do_not_contain_credential_secret()
    {
        const string secret = "sk-live-very-secret-value";
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(Profile("main", "https://main.test/v1", "model-main", "AgentTeam.OpenAI.Main"));

        var http = new StubHandler().Then("ok");
        using var httpClient = new HttpClient(http);
        var loop = CreateLoop(catalog, httpClient, new FixedCredentials(secret));
        var run = await loop.RunAsync(new LoopRequest(session.Id, "main", "hello", "sys"));

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(1, http.Calls);
        Assert.Equal(secret, http.Authorizations[0]);

        var exportPath = catalog.ExportToFile(Path.Combine(_root, "providers-export.json"));
        var export = await File.ReadAllTextAsync(exportPath);
        var persisted = await File.ReadAllTextAsync(catalog.FilePath);

        foreach (var text in new[] { export, persisted })
        {
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("apiKey", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("api_key", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("authorization", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bearer", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("\"baseUrl\"", export);
        Assert.Contains("\"credentialRef\"", export);

        // 界面导出走同一路径：只给路径与数量，不回显内容。
        var viewModel = CreateViewModel(new UnusedRunner(), catalog);
        var exported = viewModel.ExportProviders();
        Assert.NotNull(exported);
        Assert.True(File.Exists(exported));
        Assert.Contains("不含密钥", viewModel.SettingsStatusText);
    }

    [Fact]
    public void Switching_provider_from_background_thread_posts_notifications_to_ui_dispatcher()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));
        var dispatcher = new QueueUiDispatcher { IsOnUiThread = false };
        var viewModel = CreateViewModel(new UnusedRunner(), catalog, dispatcher);
        dispatcher.Drain();

        var notifications = new List<string>();
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? string.Empty);

        Assert.True(viewModel.SetActiveProvider("alt"));

        // 尚未回到 UI 线程：通知只能排队，不能就地触发绑定更新。
        Assert.Empty(notifications);
        Assert.True(dispatcher.Pending > 0);

        dispatcher.IsOnUiThread = true;
        dispatcher.Drain();

        Assert.Contains(nameof(MainWindowViewModel.SelectedProvider), notifications);
        Assert.Contains(nameof(MainWindowViewModel.ProviderSummaryText), notifications);
        Assert.Equal("alt", viewModel.SelectedProvider?.Id);
    }

    /// <summary>
    /// D7 回归：顶部下拉直接切换档位后，档位行不能被整体重建，
    /// 选中项必须仍指向新档位且非空（否则 ComboBox 显示空白）。
    /// </summary>
    [Fact]
    public void Selecting_provider_in_dropdown_keeps_same_row_instance_and_selection()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("chat-only", "https://chat.test/v1", "model-chat", "cred-chat", toolCalling: false));
        var viewModel = CreateViewModel(new UnusedRunner(), catalog);

        var chatOnly = viewModel.Providers.Single(row => row.Id == "chat-only");
        var changes = new List<NotifyCollectionChangedAction>();
        viewModel.Providers.CollectionChanged += (_, args) => changes.Add(args.Action);

        viewModel.SelectedProvider = chatOnly;

        Assert.NotNull(viewModel.SelectedProvider);
        Assert.Same(chatOnly, viewModel.SelectedProvider);
        Assert.Same(chatOnly, viewModel.Providers.Single(row => row.Id == "chat-only"));
        Assert.Empty(changes);
        Assert.True(chatOnly.IsActive);
        Assert.False(viewModel.Providers.Single(row => row.Id == "main").IsActive);
        Assert.Equal("chat-only", catalog.ActiveProviderId);
        Assert.True(viewModel.ShowProviderCapabilityWarning);
        Assert.Contains("chat-only", viewModel.ProviderSummaryText);
    }

    /// <summary>保存编辑内容时行实例原位更新，当前选中项不丢失、不指向旧快照。</summary>
    [Fact]
    public void Saving_provider_keeps_current_selection_after_in_place_update()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));
        var viewModel = CreateViewModel(new UnusedRunner(), catalog);

        var main = viewModel.SelectedProvider;
        Assert.NotNull(main);

        var changes = new List<NotifyCollectionChangedAction>();
        viewModel.Providers.CollectionChanged += (_, args) => changes.Add(args.Action);

        viewModel.OpenSettings();
        viewModel.SelectedSettingProvider = main;
        viewModel.EditModel = "model-main-2";

        Assert.True(viewModel.SaveProvider());
        Assert.Same(main, viewModel.SelectedProvider);
        Assert.Equal("model-main-2", viewModel.SelectedProvider!.Model);
        Assert.Empty(changes);
    }

    private async Task<Session> CreateSessionAsync()
    {
        Directory.CreateDirectory(_root);
        var now = DateTimeOffset.UtcNow;
        var session = new Session(Guid.NewGuid().ToString("N"), "provider", _root, now, now);
        await _store.CreateSessionAsync(session);
        return session;
    }

    private ProviderCatalog CreateCatalog(params ProviderProfile[] profiles)
        => new(Path.Combine(_root, "providers.json"), profiles);

    private static ProviderProfile Profile(
        string id,
        string baseUrl,
        string model,
        string credentialRef,
        bool toolCalling = true)
        => new(
            id,
            ProviderProtocol.OpenAiChat,
            baseUrl,
            model,
            credentialRef,
            new ProviderCapabilities(toolCalling),
            new ProviderSettings(
                Temperature: 0,
                MaxOutputTokens: 256,
                MaxRetries: 0,
                RetryBaseDelayMs: 1,
                Timeout: TimeSpan.FromSeconds(5)));

    private AgentLoop CreateLoop(
        ProviderCatalog catalog,
        HttpClient httpClient,
        ICredentialResolver? credentials = null)
        => new(
            new OpenAiModelClient(httpClient, catalog, credentials ?? new FixedCredentials()),
            ToolRegistry.CreateDefault(),
            _store,
            new ApprovalService(_store, new ApprovalOptions(TimeSpan.FromSeconds(5))),
            artifacts: _artifacts,
            options: new LoopOptions(MaxSteps: 3),
            readBoundary: new ReadBoundary(_root, ReadPolicySnapshot.Default),
            providers: catalog);

    private MainWindowViewModel CreateViewModel(
        ISessionRunner runner,
        ProviderCatalog catalog,
        IUiDispatcher? ui = null)
    {
        var changeSets = new ChangeSetService(_store, _artifacts);

        return new MainWindowViewModel(
            _store,
            runner,
            new StoreSessionCreator(_store, _root),
            "读取档位：DenyOutside",
            new EmptyApprovals(),
            new StoreChangeSets(_store, changeSets),
            ui,
            new CatalogGateway(catalog));
    }

    /// <summary>
    /// 组合根运行入口的档位解析镜像（每次运行读目录当前档位）。
    /// 生产实现见 AgentTeam.App 的 AppComposition.RunAsync。
    /// </summary>
    private sealed class ActiveProviderRunner(ProviderCatalog catalog, AgentLoop loop) : ISessionRunner, IContinuationRunner
    {
        public int Calls { get; private set; }

        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            var providerId = catalog.ActiveProviderId
                ?? throw new InvalidOperationException("目录中没有可用档位");
            return loop.RunAsync(
                new LoopRequest(sessionId, providerId, userPrompt, "sys", AgentId: "main"),
                cancellationToken);
        }

        public Task<Run> RunContinuationAsync(
            string sessionId,
            string parentRunId,
            string userPrompt,
            CancellationToken cancellationToken = default)
            => RunAsync(sessionId, userPrompt, cancellationToken);
    }

    private sealed class UnusedRunner : ISessionRunner
    {
        public Task<Run> RunAsync(
            string sessionId,
            string userPrompt,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("本用例不应发起运行");
    }

    private sealed class CatalogGateway(ProviderCatalog catalog) : IProviderSettingsGateway
    {
        public IReadOnlyList<ProviderProfile> Profiles => catalog.List();

        public ProviderProfile? ActiveProvider => catalog.Active;

        public string? ActiveProviderId => catalog.ActiveProviderId;

        public bool SetActive(string providerId) => catalog.SetActive(providerId);

        public void Save(ProviderProfile profile) => catalog.Upsert(profile);

        public bool Remove(string providerId) => catalog.Remove(providerId);

        public string ExportConfig() => catalog.ExportToFile();
    }

    private sealed class FixedCredentials(string? secret = null) : ICredentialResolver
    {
        public string? Resolve(string credentialRef) => secret ?? $"test-key-{credentialRef}";
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<string> _texts = new();

        public int Calls { get; private set; }

        public List<string> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public List<string?> Authorizations { get; } = [];

        public StubHandler Then(string text)
        {
            _texts.Enqueue(text);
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

            if (_texts.Count == 0)
            {
                throw new InvalidOperationException("测试未配置模型响应");
            }

            var text = _texts.Dequeue();
            var payload =
                $"{{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}},\"finish_reason\":\"stop\"}}],"
                + "\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}";
            var body = $"data: {payload}\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class EmptyApprovals : IApprovalGateway
    {
        public IReadOnlyList<ApprovalRequest> Pending => [];

        public Task<bool> DecideAsync(
            string approvalId,
            ApprovalDecision decision,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }

    private sealed class StoreChangeSets(SqliteAgentStore store, ChangeSetService service) : IChangeSetGateway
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

    /// <summary>可控 UI 调度替身：Post 只排队，Drain 时按 UI 线程语义执行。</summary>
    private sealed class QueueUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool IsOnUiThread { get; set; } = true;

        public int Pending => _queue.Count;

        public void Post(Action action) => _queue.Enqueue(action);

        public void Drain()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }
}
