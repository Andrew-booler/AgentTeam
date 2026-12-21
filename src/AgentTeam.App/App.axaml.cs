using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Presentation;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AgentTeam.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var composition = new AppComposition();
            var viewModel = new MainWindowViewModel(
                composition.Store,
                composition,
                composition,
                composition.ReadPolicyText,
                composition,
                composition,
                new AvaloniaUiDispatcher(),
                composition,
                composition);

            desktop.MainWindow = new MainWindow { DataContext = viewModel };
            desktop.Exit += (_, _) => composition.Dispose();

            _ = viewModel.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>组合根：唯一同时接触 Storage/Model/Tools 的位置，表现层只依赖 Core 与 Runtime。</summary>
internal sealed class AppComposition :
    ISessionRunner,
    IContinuationRunner,
    ISessionCreator,
    IApprovalGateway,
    IChangeSetGateway,
    IProviderSettingsGateway,
    IWriteThresholdGateway,
    IDisposable
{
    private const string SystemPrompt =
        "你是运行在 Windows 桌面上的 AgentTeam 编程助手。使用工作区内的文件工具完成任务，"
        + "回复简洁中文；不要编造未读取到的文件内容。";

    private readonly HttpClient _http;
    private readonly AgentLoop _loop;
    private readonly string _workspaceRoot;
    private readonly ProviderCatalog _providers;
    private readonly TrustedSettingsStore _settings;

    public AppComposition()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _workspaceRoot = Path.Combine(local, "AgentTeam", "workspace");
        Directory.CreateDirectory(_workspaceRoot);

        var storeOptions = new StoreOptions(Path.Combine(local, "AgentTeam", "data"));
        Store = new SqliteAgentStore(storeOptions);
        Store.InitializeAsync().GetAwaiter().GetResult();

        // 启动恢复先于界面装载：上次异常退出遗留的运行先被标记为 Interrupted，界面读到的就是终态。
        // 恢复失败不阻塞启动：数据保持原样，界面按库中现状展示，下次启动可重试。
        try
        {
            new RunStartupRecovery(Store).RunAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            System.Diagnostics.Debug.WriteLine("startup.recoveryFailed");
        }

        var artifacts = new SqliteArtifactStore(storeOptions);

        var settings = new TrustedSettingsStore(Path.Combine(local, "AgentTeam", "settings.json"));
        _settings = settings;
        var readPolicy = new ReadPolicyService(settings, Store);
        readPolicy.InitializeAsync().GetAwaiter().GetResult();
        ReadPolicyText = $"读取档位：{readPolicy.Current.Mode}";

        // 档位目录由用户设置维护；首次启动落到默认档位。密钥只保留引用名，配置与导出都不含密钥。
        _providers = new ProviderCatalog(
            Path.Combine(local, "AgentTeam", "providers.json"),
            [CreateDefaultProvider()]);

        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var model = new OpenAiModelClient(_http, _providers, new WindowsCredentialResolver());
        Approvals = new ApprovalService(Store, new ApprovalOptions(TimeSpan.FromMinutes(5)));
        ChangeSets = new ChangeSetService(Store, artifacts);

        _loop = new AgentLoop(
            model,
            ToolRegistry.CreateDefault(),
            Store,
            Approvals,
            artifacts: artifacts,
            options: new LoopOptions(),
            readBoundary: new ReadBoundary(_workspaceRoot, readPolicy.Current),
            providers: _providers,
            writeThresholdSource: settings);
    }

    /// <summary>首装默认档位；与旧版硬编码档位保持一致，避免升级后失去可用端点。</summary>
    private static ProviderProfile CreateDefaultProvider()
        => new(
            "main",
            ProviderProtocol.OpenAiChat,
            "https://ws-8mf1tjg3auks3710.cn-beijing.maas.aliyuncs.com/compatible-mode/v1",
            "qwen3.8-27b",
            "AgentTeam.OpenAI.Main",
            new ProviderCapabilities(ToolCalling: true),
            new ProviderSettings(
                Temperature: 0.2,
                MaxOutputTokens: 2048,
                MaxRetries: 2,
                Timeout: TimeSpan.FromMinutes(2)));

    public SqliteAgentStore Store { get; }

    public ApprovalService Approvals { get; }

    public ChangeSetService ChangeSets { get; }

    public string ReadPolicyText { get; }

    /// <summary>每次运行都读当前档位，切换只影响下一次模型调用；会话上下文仍从存储回放。</summary>
    public IReadOnlyList<ProviderProfile> Profiles => _providers.List();

    public ProviderProfile? ActiveProvider => _providers.Active;

    public string? ActiveProviderId => _providers.ActiveProviderId;

    public bool SetActive(string providerId) => _providers.SetActive(providerId);

    public void Save(ProviderProfile profile) => _providers.Upsert(profile);

    public bool Remove(string providerId) => _providers.Remove(providerId);

    public string ExportConfig() => _providers.ExportToFile();

    /// <summary>设置页读取写入阈值：只读当前值，不写盘；缺失或非法字段由 store 回退默认并给出字段名。</summary>
    public WriteApprovalLoadResult Load() => _settings.LoadWriteApproval();

    /// <summary>设置页保存写入阈值：只更新阈值段，保留读取档位等其余段。</summary>
    public bool TrySave(WriteApprovalThresholds thresholds, out string? errorMessage)
        => _settings.TrySaveWriteApproval(thresholds, out errorMessage);

    public IReadOnlyList<ApprovalRequest> Pending => Approvals.Pending;

    public Task<bool> DecideAsync(
        string approvalId,
        ApprovalDecision decision,
        CancellationToken cancellationToken = default)
        => Approvals.DecideAsync(approvalId, decision, cancellationToken);

    public Task<int> CancelPendingAsync(string runId, CancellationToken cancellationToken = default)
        => Approvals.CancelPendingAsync(runId, cancellationToken);

    public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
        => ChangeSets.GetAsync(runId, cancellationToken);

    public Task<IReadOnlyList<ChangeSetFile>> ListFilesAsync(
        string changeSetId,
        CancellationToken cancellationToken = default)
        => Store.ListChangeSetFilesAsync(changeSetId, cancellationToken);

    public Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
        => ChangeSets.WithdrawAsync(runId, cancellationToken);

    public Task<Run> RunAsync(
        string sessionId,
        string userPrompt,
        CancellationToken cancellationToken = default)
        => _loop.RunAsync(
            new LoopRequest(sessionId, ResolveProviderId(), userPrompt, SystemPrompt, AgentId: "main"),
            cancellationToken);

    /// <summary>续跑：新运行记录 ParentRunId，旧运行保持 Interrupted，不复活。</summary>
    public Task<Run> RunContinuationAsync(
        string sessionId,
        string parentRunId,
        string userPrompt,
        CancellationToken cancellationToken = default)
        => _loop.RunAsync(
            new LoopRequest(
                sessionId,
                ResolveProviderId(),
                userPrompt,
                SystemPrompt,
                ParentRunId: parentRunId,
                AgentId: "main"),
            cancellationToken);

    /// <summary>运行入口的档位解析：始终取当前档位，不在组合根缓存，避免切换后仍用旧档位。</summary>
    private string ResolveProviderId()
        => _providers.ActiveProviderId
            ?? _providers.List().FirstOrDefault()?.Id
            ?? "main";

    public async Task<Session> CreateAsync(string title, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_workspaceRoot);
        var now = DateTimeOffset.UtcNow;
        var session = new Session(Guid.NewGuid().ToString("N"), title, _workspaceRoot, now, now);
        await Store.CreateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        return session;
    }

    public void Dispose() => _http.Dispose();
}
