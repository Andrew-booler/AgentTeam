using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Runtime;
using AgentTeam.Storage;
using AgentTeam.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentTeam.Cli;

/// <summary>
/// 最小真实链路验证入口，与正式 UI 解耦。
/// 凭据只通过引用名从 Windows 凭据管理器读取，命令行参数与输出都不含密钥。
/// 结构化日志统一写 stderr，stdout 只保留可解析的运行摘要。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var loggerFactory = CreateLoggerFactory();
        var logger = loggerFactory.CreateLogger("AgentTeam.Cli");

        if (args.Length > 0 && string.Equals(args[0], "eval", StringComparison.OrdinalIgnoreCase))
        {
            return await RunEvalAsync(args[1..]);
        }

        if (!CliOptions.TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine($"参数错误：{error}");
            Console.Error.WriteLine(
                "用法：AgentTeam.Cli --base-url <url> --model <name> --credential-ref <target> --prompt <text> "
                + "[--workspace <dir>] [--storage <dir>] [--resume <runId>] "
                + "[--max-output-tokens 64] [--max-steps 3] [--tools default|none]");
            return 2;
        }

        var root = options.Storage is null
            ? Path.Combine(
                Path.GetTempPath(),
                "agentteam-smoke",
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"))
            : Path.GetFullPath(options.Storage);

        var workspace = options.Workspace ?? root;
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(root);

        var storeOptions = new StoreOptions(root);
        var store = new SqliteAgentStore(storeOptions);
        await store.InitializeAsync();
        var artifacts = new SqliteArtifactStore(storeOptions);
        var replayService = new RunReplayService(store);

        // 启动恢复：先标记上次异常退出遗留的未完成运行，再装载会话；同一进程只执行一次。
        // 恢复失败不阻塞主流程（例如并发恢复抢占失败或库暂时繁忙），只记结构化日志。
        IReadOnlyList<Run> recovered;
        try
        {
            recovered = await new RunStartupRecovery(store).RunAsync();
        }
        catch (Exception exception)
        {
            recovered = [];
            logger.LogError(
                "startup.recoveryFailed errorCode={ErrorCode} exceptionType={ExceptionType} message={Message}",
                DiagnosticCodes.UnhandledException,
                exception.GetType().Name,
                DiagnosticSanitizer.Sanitize(exception.Message));
        }

        if (recovered.Count > 0)
        {
            logger.LogWarning(
                "startup.recovery count={Count} runIds={RunIds}",
                recovered.Count,
                string.Join(",", recovered.Select(item => item.Id)));
        }

        Console.WriteLine($"RECOVERY recovered={recovered.Count}");

        Session session;
        string? parentRunId = null;

        if (options.ResumeRunId is not null)
        {
            var parent = await store.GetRunAsync(options.ResumeRunId);
            if (parent is null)
            {
                Console.Error.WriteLine($"RESUME 找不到父运行：{options.ResumeRunId}");
                return 2;
            }

            if (parent.Status != RunStatus.Interrupted)
            {
                Console.Error.WriteLine($"RESUME 父运行状态为 {parent.Status}，只有 Interrupted 可续跑");
                return 2;
            }

            var existing = await store.GetSessionAsync(parent.SessionId);
            if (existing is null)
            {
                Console.Error.WriteLine($"RESUME 会话不存在：{parent.SessionId}");
                return 2;
            }

            session = existing;
            parentRunId = parent.Id;
            workspace = session.WorkspaceRoot;
            Directory.CreateDirectory(workspace);
            Console.WriteLine($"RESUME parent={parent.Id} session={session.Id} workspace={workspace}");
        }
        else
        {
            var now = DateTimeOffset.UtcNow;
            session = new Session(Guid.NewGuid().ToString("N"), "smoke", workspace, now, now);
            await store.CreateSessionAsync(session);
        }

        var registry = new InMemoryProviderRegistry();
        registry.Upsert(new ProviderProfile(
            "smoke",
            ProviderProtocol.OpenAiChat,
            options.BaseUrl,
            options.Model,
            options.CredentialRef,
            new ProviderCapabilities(ToolCalling: true),
            new ProviderSettings(
                Temperature: 0,
                MaxOutputTokens: options.MaxOutputTokens,
                MaxRetries: 0,
                Timeout: TimeSpan.FromSeconds(90))));

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var model = new OpenAiModelClient(http, registry, new WindowsCredentialResolver());
        var approvals = new ApprovalService(store, new ApprovalOptions(TimeSpan.FromMinutes(1)));
        var definitions = options.UseTools ? ToolRegistry.CreateDefault() : new ToolRegistry([]);

        var loop = new AgentLoop(
            model,
            definitions,
            store,
            approvals,
            artifacts: artifacts,
            options: new LoopOptions(MaxSteps: options.MaxSteps, MaxTokens: 20_000, MaxCost: 1m),
            logger: loggerFactory.CreateLogger<AgentLoop>(),
            providers: registry);

        Console.WriteLine($"provider={options.Model} workspace={workspace} tools={options.UseTools}");

        try
        {
            var run = await loop.RunAsync(new LoopRequest(
                session.Id,
                "smoke",
                options.Prompt,
                SystemPrompt: "你是最小验证助手。严格按用户要求执行，不要额外发挥。",
                ParentRunId: parentRunId,
                AgentId: "smoke"));

            Console.WriteLine(
                $"RUN status={run.Status} stop={run.StopReason} steps={run.Steps} "
                + $"tokensIn={run.TokensIn} tokensOut={run.TokensOut}");

            var cost = await store.GetRunCostSummaryAsync(run.Id);
            Console.WriteLine(cost is null
                ? "COST 未记录"
                : $"COST status={cost.PriceStatus} calls={cost.Calls} priced={cost.PricedCalls} "
                    + $"unpriced={cost.UnpricedCalls} input={cost.InputTokens} "
                    + $"cachedRead={cost.CachedReadTokens} cacheWrite={cost.CacheWriteTokens} "
                    + $"output={cost.OutputTokens} estimated={Usd(cost.CostEstimatedUsd)} "
                    + $"settled={Usd(cost.CostSettledUsd)} compaction={Usd(cost.CostCompactionUsd)}");

            foreach (var item in (await replayService.LoadRunAsync(run.Id))?.Items ?? [])
            {
                if (item.Kind is not (ItemKind.AssistantMessage or ItemKind.ToolResult or ItemKind.Approval))
                {
                    continue;
                }

                var payload = item.PayloadJson.Length <= 500
                    ? item.PayloadJson
                    : item.PayloadJson[..500] + "...";

                Console.WriteLine($"ITEM kind={item.Kind} seq={item.Seq} payload={payload}");
            }

            foreach (var invocation in await store.ListInvocationsAsync(run.Id))
            {
                Console.WriteLine(
                    $"INVOCATION tool={invocation.Tool} outcome={invocation.Outcome} "
                    + $"error={invocation.ErrorCode ?? "-"} durationMs={invocation.DurationMs}");
            }

            if (run.Status == RunStatus.Completed)
            {
                return 0;
            }

            // 退出码 3：运行未完成。stderr 必须给出可诊断原因，字段与 RunFinished 载荷一致。
            var failure = await ReadRunFailureAsync(store, run);
            logger.LogWarning(
                "run.finished runId={RunId} provider={ProviderId} model={Model} status={Status} "
                + "stopReason={StopReason} errorCode={ErrorCode}",
                run.Id,
                "smoke",
                options.Model,
                run.Status,
                run.StopReason,
                failure.ErrorCode);
            Console.Error.WriteLine(
                $"RUN_FAILED code={failure.ErrorCode} message={failure.Message} runId={run.Id}");
            return 3;
        }
        catch (ModelException exception)
        {
            logger.LogError(
                "cli.modelError errorCode={ErrorCode} exceptionType={ExceptionType} message={Message}",
                DiagnosticCodes.ModelError(exception.Kind),
                exception.GetType().Name,
                DiagnosticSanitizer.Sanitize(exception.Message));
            Console.Error.WriteLine(
                $"MODEL_ERROR kind={exception.Kind} retryable={exception.Retryable} "
                + $"status={exception.StatusCode?.ToString() ?? "-"} message={exception.Message}");
            return 1;
        }
        catch (Exception exception)
        {
            logger.LogError(
                "cli.unexpected errorCode={ErrorCode} exceptionType={ExceptionType} message={Message}",
                DiagnosticCodes.UnhandledException,
                exception.GetType().Name,
                DiagnosticSanitizer.Sanitize(exception.Message));
            Console.Error.WriteLine($"UNEXPECTED {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    /// <summary>从该运行的 RunFinished 载荷读取诊断；旧载荷没有字段时降级为按 StopReason 生成的错误码。</summary>
    private static async Task<RunFailure> ReadRunFailureAsync(IAgentStore store, Run run)
    {
        var events = await store.ListEventsAsync(run.SessionId).ConfigureAwait(false);
        var payload = events
            .LastOrDefault(item => item.Type == EventType.RunFinished && item.RunId == run.Id)
            ?.PayloadJson;

        if (payload is not null
            && RunFinishedPayload.TryReadDiagnostic(payload, out var errorCode, out var message)
            && !string.IsNullOrWhiteSpace(errorCode))
        {
            return new RunFailure(errorCode!, message ?? string.Empty);
        }

        return new RunFailure(DiagnosticCodes.RunStop(run.StopReason), "运行未正常完成，详见轨迹事件");
    }

    /// <summary>
    /// 组合根的日志装配：单行、无颜色、全部写 stderr，保证 stdout 的 RUN/ITEM 摘要不被日志污染。
    /// </summary>
    private static ILoggerFactory CreateLoggerFactory()
    {
        return LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddSimpleConsole(console =>
            {
                console.SingleLine = true;
                console.TimestampFormat = "HH:mm:ss ";
                console.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
            });
            builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                console => console.LogToStandardErrorThreshold = LogLevel.Trace);
        });
    }

    /// <summary>
    /// 评测入口：`eval --suite &lt;path&gt; --providers &lt;json&gt; [--repeats 3] [--report &lt;md&gt;] [--storage &lt;dir&gt;]`。
    /// providers 为 JSON 数组：[{"id","baseUrl","model","credentialRef"}]。
    /// </summary>
    private static async Task<int> RunEvalAsync(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"无法识别的参数：{args[index]}");
                return 2;
            }

            var key = args[index][2..];
            values[key] = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++index]
                : string.Empty;
        }

        if (!values.TryGetValue("suite", out var suitePath) || !File.Exists(suitePath))
        {
            Console.Error.WriteLine("缺少 --suite 或文件不存在");
            return 2;
        }

        if (!values.TryGetValue("providers", out var providersPath) || !File.Exists(providersPath))
        {
            Console.Error.WriteLine("缺少 --providers 或文件不存在");
            return 2;
        }

        var storage = values.TryGetValue("storage", out var storageValue) && !string.IsNullOrWhiteSpace(storageValue)
            ? storageValue
            : Path.Combine(Path.GetTempPath(), "agentteam-eval", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));

        var repeats = 0;
        if (values.TryGetValue("repeats", out var repeatsValue)
            && (!int.TryParse(repeatsValue, out repeats) || repeats <= 0))
        {
            Console.Error.WriteLine("--repeats 必须是正整数");
            return 2;
        }

        var storeOptions = new StoreOptions(storage);
        var store = new SqliteAgentStore(storeOptions);
        await store.InitializeAsync();
        var artifacts = new SqliteArtifactStore(storeOptions);

        var document = await EvalSuiteLoader.LoadDocumentAsync(suitePath);
        var (suite, tasks) = EvalSuiteLoader.ToRecords(document, suitePath);

        if (await store.GetEvalSuiteAsync(suite.Id) is null)
        {
            await store.CreateEvalSuiteAsync(suite);
            foreach (var task in tasks)
            {
                await store.AppendEvalTaskAsync(task);
            }
        }

        var profiles = JsonSerializer.Deserialize<List<CliProvider>>(
            await File.ReadAllTextAsync(providersPath))
            ?? throw new InvalidOperationException("providers 文件解析失败");

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var registry = new InMemoryProviderRegistry();
        var modelNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var profile in profiles)
        {
            registry.Upsert(new ProviderProfile(
                profile.Id,
                ProviderProtocol.OpenAiChat,
                profile.BaseUrl,
                profile.Model,
                profile.CredentialRef,
                new ProviderCapabilities(ToolCalling: true),
                new ProviderSettings(Temperature: 0, MaxRetries: 1, Timeout: TimeSpan.FromMinutes(5))));
            modelNames[profile.Id] = profile.Model;
        }

        var client = new OpenAiModelClient(http, registry, new WindowsCredentialResolver());
        var sources = new CliEvalModels(client, modelNames);
        var runner = new EvalRunner(store, sources, artifacts, scripts: EvalSampleScripts.Create());

        var runs = new List<(EvalRun Run, IReadOnlyList<EvalTaskResult> Results, EvalRunStatistics Statistics)>();
        foreach (var profile in profiles)
        {
            var evalRun = await runner.RunAsync(
                suite,
                tasks,
                profile.Id,
                new EvalRunOptions(storage, repeats == 0 ? null : repeats));
            var results = await store.ListEvalTaskResultsAsync(evalRun.Id);
            runs.Add((evalRun, results, EvalRunStatistics.Summarize(results)));
            Console.WriteLine(
                $"EVAL provider={profile.Id} model={profile.Model} tasks={evalRun.TaskCount} "
                + $"success={runs[^1].Statistics.SuccessTasks} passAll={runs[^1].Statistics.PassAllTasks}");
        }

        var markdown = EvalReport.RenderMarkdown(suite, runs);
        var reportPath = values.TryGetValue("report", out var reportValue) && !string.IsNullOrWhiteSpace(reportValue)
            ? reportValue
            : Path.Combine("docs", "eval", $"{document.SuiteId}-{document.Version}.md");

        await EvalReport.WriteAsync(reportPath, markdown);
        Console.WriteLine($"REPORT {reportPath}");
        foreach (var (_, _, statistics) in runs)
        {
            Console.WriteLine(
                $"STATS successRate={statistics.SuccessRate:0.###} passAllRate={statistics.PassAllRate:0.###} "
                + $"avgSteps={statistics.AvgSteps:0.##} avgCost={Usd(statistics.AvgCostUsd)} "
                + $"cpst={Cpst(statistics.CpstUsd)} unpriced={statistics.UnpricedCalls}");
        }

        return 0;
    }

    private sealed record CliProvider(string Id, string BaseUrl, string Model, string CredentialRef);

    private sealed class CliEvalModels(IModelClient client, IReadOnlyDictionary<string, string> models)
        : IEvalModelSource
    {
        public string Model(string providerId)
            => models.TryGetValue(providerId, out var model) ? model : providerId;

        public IModelClient CreateAgent(string providerId, EvalTask task) => client;

        public IModelClient? CreateJudge(string providerId) => client;
    }

    private static string Usd(decimal? value)
        => value is null
            ? "未定价"
            : "$" + value.Value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    private static string Cpst(decimal? value)
        => value is null ? "不可计算" : Usd(value);

    private sealed record CliOptions(
        string BaseUrl,
        string Model,
        string CredentialRef,
        string Prompt,
        string? Workspace,
        int MaxOutputTokens,
        int MaxSteps,
        bool UseTools,
        string? Storage = null,
        string? ResumeRunId = null)
    {
        public static bool TryParse(string[] args, out CliOptions options, out string error)
        {
            options = new CliOptions(string.Empty, string.Empty, string.Empty, string.Empty, null, 64, 3, true);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var index = 0; index < args.Length; index++)
            {
                if (!args[index].StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"无法识别的参数：{args[index]}";
                    return false;
                }

                var key = args[index][2..];
                var value = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++index]
                    : string.Empty;

                values[key] = value;
            }

            if (!values.TryGetValue("base-url", out var baseUrl) || string.IsNullOrWhiteSpace(baseUrl))
            {
                error = "缺少 --base-url";
                return false;
            }

            if (!values.TryGetValue("model", out var modelName) || string.IsNullOrWhiteSpace(modelName))
            {
                error = "缺少 --model";
                return false;
            }

            if (!values.TryGetValue("credential-ref", out var credentialRef) || string.IsNullOrWhiteSpace(credentialRef))
            {
                error = "缺少 --credential-ref";
                return false;
            }

            if (!values.TryGetValue("prompt", out var prompt) || string.IsNullOrWhiteSpace(prompt))
            {
                error = "缺少 --prompt";
                return false;
            }

            var maxOutputTokens = 64;
            if (values.TryGetValue("max-output-tokens", out var tokensValue)
                && (!int.TryParse(tokensValue, out maxOutputTokens) || maxOutputTokens <= 0))
            {
                error = "--max-output-tokens 必须是正整数";
                return false;
            }

            var maxSteps = 3;
            if (values.TryGetValue("max-steps", out var stepsValue)
                && (!int.TryParse(stepsValue, out maxSteps) || maxSteps <= 0))
            {
                error = "--max-steps 必须是正整数";
                return false;
            }

            var useTools = !values.TryGetValue("tools", out var toolsValue)
                || !string.Equals(toolsValue, "none", StringComparison.OrdinalIgnoreCase);

            values.TryGetValue("workspace", out var workspace);
            values.TryGetValue("storage", out var storage);
            values.TryGetValue("resume", out var resume);

            options = new CliOptions(
                baseUrl,
                modelName,
                credentialRef,
                prompt,
                string.IsNullOrWhiteSpace(workspace) ? null : workspace,
                maxOutputTokens,
                maxSteps,
                useTools,
                string.IsNullOrWhiteSpace(storage) ? null : storage,
                string.IsNullOrWhiteSpace(resume) ? null : resume);

            error = string.Empty;
            return true;
        }
    }
}
