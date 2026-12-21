using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Xunit;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// P1-13 缺陷-D4 / 需求 R29–R31、需求说明 §8 第 4 条的独立验收用例。
/// 预期只从需求与契约推导（需求说明 §4.7、总架构设计 §6.2–6.3、契约评审材料 §10），
/// 不复用 front 新增的 ProviderSwitchTests，也不按实现代码反推断言。
/// 追溯：CriterionN_* 对应任务验收判据第 N 条。
/// </summary>
public sealed class ProviderSwitchAcceptanceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agentteam-d4-acceptance-" + Guid.NewGuid().ToString("N"));

    private readonly SqliteAgentStore _store;
    private readonly SqliteArtifactStore _artifacts;

    public ProviderSwitchAcceptanceTests()
    {
        Directory.CreateDirectory(_root);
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

    // ---------------------------------------------------------------- 判据 1

    /// <summary>
    /// 判据 1（R29）：档位目录可维护 ≥2 个档位，新增/编辑/删除/设为当前在重启后仍成立。
    /// </summary>
    [Fact]
    public void Criterion1_Catalog_AddsEditsDeletesAndActivatesProfiles_WithPersistence()
    {
        var path = Path.Combine(_root, "providers.json");
        var catalog = new ProviderCatalog(
            path,
            [
                Profile("main", "https://main.test/v1", "model-main", "AgentTeam.Main"),
                Profile("alt", "https://alt.test/v1", "model-alt", "AgentTeam.Alt")
            ]);

        Assert.True(File.Exists(path), "首次装配应把默认档位落盘，用户打开设置即可见");
        Assert.Equal(2, catalog.List().Count);
        Assert.Equal("main", catalog.ActiveProviderId);

        // 新增第三个档位（含一个无工具能力档位，供判据 3 使用）。
        catalog.Upsert(Profile("local", "http://127.0.0.1:11434/v1", "local-model", "AgentTeam.Local", toolCalling: false));
        Assert.Equal(3, catalog.List().Count);

        // 编辑同一档位的模型。
        catalog.Upsert(Profile("local", "http://127.0.0.1:11434/v1", "local-model-v2", "AgentTeam.Local", toolCalling: false));
        Assert.Equal("local-model-v2", catalog.Get("local")!.Model);

        // 设为当前；不存在的档位不得改变当前档位。
        Assert.True(catalog.SetActive("local"));
        Assert.Equal("local", catalog.ActiveProviderId);
        Assert.Equal("local-model-v2", catalog.Active!.Model);
        Assert.False(catalog.SetActive("does-not-exist"));
        Assert.Equal("local", catalog.ActiveProviderId);

        // 删除。
        Assert.True(catalog.Remove("alt"));
        Assert.Null(catalog.Get("alt"));

        // 重新装载：增删改与当前档位都持久化。
        var reloaded = new ProviderCatalog(path);
        Assert.Equal(2, reloaded.List().Count);
        Assert.Equal("local", reloaded.ActiveProviderId);
        Assert.Equal("local-model-v2", reloaded.Get("local")!.Model);
        Assert.False(reloaded.Get("local")!.Capabilities.ToolCalling);

        // 至少保留一个档位：删掉最后一个应失败，避免出现“无档位可用”。
        Assert.True(reloaded.Remove("main"));
        Assert.Single(reloaded.List());
        Assert.False(reloaded.Remove("local"));
        Assert.Single(reloaded.List());
    }

    /// <summary>
    /// 判据 1（D4 的界面入口）：设置面板能新增、编辑、删除与设为当前，且从磁盘重载后一致。
    /// </summary>
    [Fact]
    public void Criterion1_SettingsPanel_AddsEditsDeletesAndActivatesProfiles()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "AgentTeam.Main"));
        var viewModel = CreateViewModel(new NeverCalledRunner(), catalog);

        viewModel.OpenSettings();
        Assert.True(viewModel.IsSettingsOpen);

        viewModel.BeginNewProvider();
        Assert.True(viewModel.IsNewProvider);
        viewModel.EditProviderId = "alt";
        viewModel.EditEndpoint = "https://alt.test/v1";
        viewModel.EditModel = "model-alt";
        viewModel.EditCredentialRef = "AgentTeam.Alt";
        viewModel.EditToolCalling = true;

        Assert.True(viewModel.SaveProvider());
        Assert.False(viewModel.HasSettingsError);
        Assert.Equal(2, viewModel.Providers.Count);
        // 保存不改变当前档位：当前档位只由下拉或“设为当前”决定。
        Assert.Equal("main", catalog.ActiveProviderId);

        // 编辑：选中后改模型并保存。
        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "alt");
        Assert.Equal("model-alt", viewModel.EditModel);
        viewModel.EditModel = "model-alt-v2";
        Assert.True(viewModel.SaveProvider());
        Assert.Equal("model-alt-v2", catalog.Get("alt")!.Model);

        // 设为当前。
        Assert.True(viewModel.SetActiveProvider("alt"));
        Assert.Equal("alt", catalog.ActiveProviderId);
        Assert.Equal("alt", viewModel.SelectedProvider?.Id);

        // 删除非当前档位。
        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "main");
        Assert.True(viewModel.DeleteProvider());
        Assert.Single(viewModel.Providers);

        // 不允许删除最后一个档位。
        Assert.False(viewModel.DeleteProvider());
        Assert.True(viewModel.HasSettingsError);

        // 磁盘重载后与界面一致。
        var reloaded = new ProviderCatalog(catalog.FilePath);
        Assert.Single(reloaded.List());
        Assert.Equal("alt", reloaded.ActiveProviderId);
        Assert.Equal("model-alt-v2", reloaded.Get("alt")!.Model);
    }

    // ---------------------------------------------------------------- 判据 2

    /// <summary>
    /// 判据 2（R29 / §8-4）：同一会话内切换档位后，下一次模型调用走新档位的端点与模型，
    /// 既有历史条目不被改写或丢弃；编辑档位后同样只影响下一次调用。
    /// </summary>
    [Fact]
    public async Task Criterion2_SwitchingProfileMidSession_RoutesNextCallToNewProfile_AndKeepsHistory()
    {
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));

        var server = new ScriptedServer()
            .Reply("answer-one")
            .Reply("answer-two")
            .Reply("answer-three");
        using var http = new HttpClient(server);
        var runner = new CatalogLoopRunner(catalog, CreateLoop(catalog, http));
        var viewModel = CreateViewModel(runner, catalog);
        await viewModel.InitializeAsync();

        // 第一轮：默认档位 main。
        viewModel.InputText = "first question";
        await viewModel.SendAsync();
        Assert.Equal(1, server.Calls);
        Assert.Equal("https://main.test/v1/chat/completions", server.RequestUris[0]);
        Assert.Contains("\"model\":\"model-main\"", server.RequestBodies[0]);

        // 界面顶部下拉切换档位（D4 的入口），等价于“设为当前”。
        viewModel.SelectedProvider = viewModel.Providers.Single(row => row.Id == "alt");
        Assert.Equal("alt", catalog.ActiveProviderId);

        // 第二轮：下一次调用走 alt 的端点与模型，且请求里仍带第一轮的用户与助手内容。
        viewModel.InputText = "second question";
        await viewModel.SendAsync();
        Assert.Equal(2, server.Calls);
        Assert.Equal("https://alt.test/v1/chat/completions", server.RequestUris[1]);
        Assert.Contains("\"model\":\"model-alt\"", server.RequestBodies[1]);
        Assert.Contains("first question", server.RequestBodies[1]);
        Assert.Contains("answer-one", server.RequestBodies[1]);
        Assert.Contains("second question", server.RequestBodies[1]);

        // 编辑当前档位的模型：只改下一次调用的模型，不改历史。
        viewModel.OpenSettings();
        viewModel.SelectedSettingProvider = viewModel.Providers.Single(row => row.Id == "alt");
        viewModel.EditModel = "model-alt-v2";
        Assert.True(viewModel.SaveProvider());

        viewModel.InputText = "third question";
        await viewModel.SendAsync();
        Assert.Equal(3, server.Calls);
        Assert.Equal("https://alt.test/v1/chat/completions", server.RequestUris[2]);
        Assert.Contains("\"model\":\"model-alt-v2\"", server.RequestBodies[2]);
        Assert.Contains("first question", server.RequestBodies[2]);
        Assert.Contains("second question", server.RequestBodies[2]);
        Assert.Contains("answer-two", server.RequestBodies[2]);

        // 既有上下文不丢：3 次运行、每条运行 2 条条目，第一轮条目仍在。
        var runs = await _store.ListRunsAsync(session.Id);
        Assert.Equal(3, runs.Count);
        foreach (var run in runs)
        {
            Assert.Equal(RunStatus.Completed, run.Status);
        }

        var itemsPerRun = new List<int>();
        foreach (var run in runs)
        {
            itemsPerRun.Add((await _store.ListItemsAsync(run.Id)).Count);
        }

        Assert.Equal(new[] { 2, 2, 2 }, itemsPerRun);
    }

    // ---------------------------------------------------------------- 判据 3

    /// <summary>
    /// 判据 3（R30 / §8-4）：档位声明不支持工具调用时，提交即拒绝、原因可读、
    /// 不发起运行、不发出 HTTP 请求；输入保留，切回有能力的档位后可直接重发。
    /// </summary>
    [Fact]
    public async Task Criterion3_SubmitOnNonToolProfile_IsRejectedBeforeRunnerAndHttp()
    {
        var session = await CreateSessionAsync();
        // 默认选中第一个档位：chat-only。
        var catalog = CreateCatalog(
            Profile("chat-only", "https://chat.test/v1", "model-chat", "cred-chat", toolCalling: false),
            Profile("main", "https://main.test/v1", "model-main", "cred-main"));

        var server = new ScriptedServer().Reply("ok");
        using var http = new HttpClient(server);
        var runner = new CatalogLoopRunner(catalog, CreateLoop(catalog, http));
        var viewModel = CreateViewModel(runner, catalog);
        await viewModel.InitializeAsync();
        Assert.Equal("chat-only", viewModel.SelectedProvider?.Id);
        Assert.True(viewModel.ShowProviderCapabilityWarning);

        viewModel.InputText = "read the workspace";
        await viewModel.SendAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Equal(0, server.Calls);
        Assert.Empty(await _store.ListRunsAsync(session.Id));
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.HasError);
        // 原因可读：必须点明是哪个档位、缺的是工具调用能力。
        Assert.Contains("chat-only", viewModel.ErrorText);
        Assert.Contains("工具调用", viewModel.ErrorText);
        Assert.Contains("拒绝", viewModel.StatusText);
        // 输入保留，用户切档后可直接重发。
        Assert.Equal("read the workspace", viewModel.InputText);

        // 切回支持工具调用的档位后可正常提交。
        viewModel.SelectedProvider = viewModel.Providers.Single(row => row.Id == "main");
        Assert.False(viewModel.ShowProviderCapabilityWarning);
        await viewModel.SendAsync();

        Assert.Equal(1, runner.Calls);
        Assert.Equal(1, server.Calls);
        Assert.Single(await _store.ListRunsAsync(session.Id));
    }

    /// <summary>
    /// 判据 3 的运行时兜底：即使绕过界面直接发起运行，运行时也必须在发 HTTP 前拒绝，
    /// 不得静默降级为纯聊天（契约 §6.3）。
    /// </summary>
    [Fact]
    public async Task Criterion3_RuntimeRejectsNonToolProfile_BeforeAnyHttp()
    {
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("chat-only", "https://chat.test/v1", "model-chat", "cred-chat", toolCalling: false));

        var server = new ScriptedServer().Reply("should-not-be-reached");
        using var http = new HttpClient(server);
        var loop = CreateLoop(catalog, http);

        var run = await loop.RunAsync(new LoopRequest(session.Id, "chat-only", "do work", "sys"));

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(0, server.Calls);
    }

    // ---------------------------------------------------------------- 判据 4

    /// <summary>
    /// 判据 4（R31）：配置持久化与导出只含非敏感字段白名单，不含密钥明文；
    /// 密钥确实被用于请求头，但从未落入文件。
    /// </summary>
    [Fact]
    public async Task Criterion4_PersistedAndExportedConfig_ContainNoSecretPlaintext()
    {
        const string secret = "sk-d4-acceptance-2f9c1b";
        var session = await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "AgentTeam.OpenAI.Main"));

        var server = new ScriptedServer().Reply("ok");
        using var http = new HttpClient(server);
        var loop = CreateLoop(catalog, http, new FixedSecret(secret));

        var run = await loop.RunAsync(new LoopRequest(session.Id, "main", "hello", "sys"));
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(1, server.Calls);
        // 密钥确实参与了调用（证明“不含密钥”不是因为没用到密钥）。
        Assert.Equal(secret, server.Authorizations[0]);

        var viewModel = CreateViewModel(new NeverCalledRunner(), catalog);
        var exportedPath = viewModel.ExportProviders();
        Assert.NotNull(exportedPath);
        Assert.True(File.Exists(exportedPath));

        var persisted = await File.ReadAllTextAsync(catalog.FilePath);
        var exported = await File.ReadAllTextAsync(exportedPath!);

        foreach (var text in new[] { persisted, exported })
        {
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain("sk-", text);

            var unexpected = CollectPropertyNames(text)
                .Where(name => !NonSensitivePropertyNames.Contains(name))
                .ToArray();
            Assert.Empty(unexpected);
        }

        // 凭据只以引用名出现，端点与模型保留。
        using var document = JsonDocument.Parse(exported);
        var providers = document.RootElement.GetProperty("providers");
        Assert.Equal(1, providers.GetArrayLength());
        var profile = providers[0];
        Assert.Equal("AgentTeam.OpenAI.Main", profile.GetProperty("credentialRef").GetString());
        Assert.Equal("https://main.test/v1", profile.GetProperty("baseUrl").GetString());
        Assert.Equal("model-main", profile.GetProperty("model").GetString());
        Assert.Contains("不含密钥", viewModel.SettingsStatusText);
    }

    // ---------------------------------------------------------------- 判据 5

    /// <summary>
    /// 判据 5（D1 修复不回退）：后台线程触发的档位切换不得就地改集合或抛通知，
    /// 必须全部经 UI 调度；回到 UI 线程后状态正确。
    /// </summary>
    [Fact]
    public void Criterion5_BackgroundProviderSwitch_MarshalsAllUpdatesToUiDispatcher()
    {
        var catalog = CreateCatalog(
            Profile("main", "https://main.test/v1", "model-main", "cred-main"),
            Profile("alt", "https://alt.test/v1", "model-alt", "cred-alt"));
        var dispatcher = new GatedDispatcher();
        var viewModel = CreateViewModel(new NeverCalledRunner(), catalog, dispatcher);

        // 构造期的档位装载同样必须排到 UI 线程。
        dispatcher.IsOnUiThread = true;
        dispatcher.Drain();
        Assert.Equal(2, viewModel.Providers.Count);

        var notifications = new List<string>();
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? string.Empty);

        dispatcher.IsOnUiThread = false;
        Assert.True(viewModel.SetActiveProvider("alt"));

        // 尚未回到 UI 线程：不得就地通知，也不得就地改集合快照。
        Assert.Empty(notifications);
        Assert.True(dispatcher.Pending > 0);
        Assert.True(viewModel.Providers.Single(row => row.Id == "main").IsActive);

        dispatcher.IsOnUiThread = true;
        dispatcher.Drain();

        Assert.Contains(nameof(MainWindowViewModel.SelectedProvider), notifications);
        Assert.Contains(nameof(MainWindowViewModel.ProviderSummaryText), notifications);
        Assert.Equal("alt", viewModel.SelectedProvider?.Id);
        Assert.True(viewModel.Providers.Single(row => row.Id == "alt").IsActive);
        Assert.All(dispatcher.ExecutedOnUiThread, onUi => Assert.True(onUi));
    }

    /// <summary>
    /// 判据 5 续：后台线程提交被拒时的界面通知同样不得跨线程。
    /// </summary>
    [Fact]
    public async Task Criterion5_BackgroundRejectedSubmit_RaisesNoCrossThreadNotification()
    {
        await CreateSessionAsync();
        var catalog = CreateCatalog(
            Profile("chat-only", "https://chat.test/v1", "model-chat", "cred-chat", toolCalling: false));
        var dispatcher = new GatedDispatcher();
        var viewModel = CreateViewModel(new NeverCalledRunner(), catalog, dispatcher);
        await viewModel.InitializeAsync();
        dispatcher.IsOnUiThread = true;
        dispatcher.Drain();

        var notifications = new List<string>();
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? string.Empty);

        dispatcher.IsOnUiThread = false;
        viewModel.InputText = "do work";
        await viewModel.SendAsync();

        Assert.Empty(notifications);
        Assert.True(dispatcher.Pending > 0);
        Assert.True(viewModel.HasError);

        dispatcher.IsOnUiThread = true;
        dispatcher.Drain();

        Assert.Contains(nameof(MainWindowViewModel.ErrorText), notifications);
        Assert.Contains(nameof(MainWindowViewModel.StatusText), notifications);
        Assert.All(dispatcher.ExecutedOnUiThread, onUi => Assert.True(onUi));
    }

    // ---------------------------------------------------------------- 辅助

    private static readonly HashSet<string> NonSensitivePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // 顶层
        "activeProviderId", "providers",
        // 档位字段（契约 §6.2 白名单）
        "id", "protocol", "baseUrl", "model", "credentialRef", "capabilities", "settings",
        // 能力声明
        "toolCalling", "streaming", "parallelToolCalls", "maxContextTokens",
        // 调用默认值
        "temperature", "maxOutputTokens", "maxRetries", "retryBaseDelayMs", "timeoutSeconds"
    };

    private static HashSet<string> CollectPropertyNames(string json)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        Visit(document.RootElement);
        return names;

        void Visit(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        names.Add(property.Name);
                        Visit(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Visit(item);
                    }

                    break;
            }
        }
    }

    private async Task<Session> CreateSessionAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new Session(Guid.NewGuid().ToString("N"), "d4", _root, now, now);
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
        HttpClient http,
        ICredentialResolver? credentials = null)
        => new(
            new OpenAiModelClient(http, catalog, credentials ?? new FixedSecret()),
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
        => new(
            _store,
            runner,
            new TempSessionCreator(_store, _root),
            "读取档位：DenyOutside",
            new NoApprovals(),
            new StoreChangeSets(_store, new ChangeSetService(_store, _artifacts)),
            ui,
            new CatalogSettingsGateway(catalog));

    /// <summary>
    /// 运行入口的档位解析：每次调用都重新读目录的当前档位。
    /// 生产实现（AgentTeam.App 的 AppComposition）为 internal，测试不可直接引用，
    /// 故此处镜像其单行语义；该一行的真实行为由桌面冒烟另证。
    /// </summary>
    private sealed class CatalogLoopRunner(ProviderCatalog catalog, AgentLoop loop) : ISessionRunner, IContinuationRunner
    {
        public int Calls { get; private set; }

        public Task<Run> RunAsync(string sessionId, string userPrompt, CancellationToken cancellationToken = default)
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

    private sealed class NeverCalledRunner : ISessionRunner
    {
        public Task<Run> RunAsync(string sessionId, string userPrompt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("本用例不应发起运行");
    }

    private sealed class CatalogSettingsGateway(ProviderCatalog catalog) : IProviderSettingsGateway
    {
        public IReadOnlyList<ProviderProfile> Profiles => catalog.List();

        public ProviderProfile? ActiveProvider => catalog.Active;

        public string? ActiveProviderId => catalog.ActiveProviderId;

        public bool SetActive(string providerId) => catalog.SetActive(providerId);

        public void Save(ProviderProfile profile) => catalog.Upsert(profile);

        public bool Remove(string providerId) => catalog.Remove(providerId);

        public string ExportConfig() => catalog.ExportToFile();
    }

    private sealed class FixedSecret(string? value = null) : ICredentialResolver
    {
        public string? Resolve(string credentialRef) => value ?? $"key-for-{credentialRef}";
    }

    /// <summary>受控模型端：记录 URI/请求体/授权头，按队列返回文本增量。</summary>
    private sealed class ScriptedServer : HttpMessageHandler
    {
        private readonly Queue<string> _replies = new();

        public int Calls { get; private set; }

        public List<string> RequestUris { get; } = [];

        public List<string> RequestBodies { get; } = [];

        public List<string?> Authorizations { get; } = [];

        public ScriptedServer Reply(string text)
        {
            _replies.Enqueue(text);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            RequestUris.Add(request.RequestUri!.ToString());
            Authorizations.Add(request.Headers.Authorization?.Parameter);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            if (_replies.Count == 0)
            {
                throw new InvalidOperationException("测试未预置模型回复");
            }

            var text = _replies.Dequeue();
            var payload =
                $"{{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}},\"finish_reason\":\"stop\"}}],"
                + "\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"data: {payload}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        }
    }

    private sealed class NoApprovals : IApprovalGateway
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

    private sealed class TempSessionCreator(SqliteAgentStore store, string root) : ISessionCreator
    {
        public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new Session(Guid.NewGuid().ToString("N"), title, root, now, now);
            await store.CreateSessionAsync(session, cancellationToken);
            return session;
        }
    }

    /// <summary>
    /// 可控 UI 调度替身：Post 只入队；Drain 前把 IsOnUiThread 置真，
    /// 用来证明“通知只在 UI 线程上落地”。
    /// </summary>
    private sealed class GatedDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool IsOnUiThread { get; set; } = true;

        public int Pending => _queue.Count;

        public List<bool> ExecutedOnUiThread { get; } = [];

        public void Post(Action action) => _queue.Enqueue(action);

        public void Drain()
        {
            while (_queue.TryDequeue(out var action))
            {
                ExecutedOnUiThread.Add(IsOnUiThread);
                action();
            }
        }
    }
}
