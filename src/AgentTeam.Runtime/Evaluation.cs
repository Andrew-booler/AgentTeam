using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeam.Core;
using AgentTeam.Model;
using AgentTeam.Tools;

namespace AgentTeam.Runtime;

/// <summary>评测模型来源：按 provider 档位创建被测 Agent 与 judge 客户端，并给出模型快照名。</summary>
public interface IEvalModelSource
{
    string Model(string providerId);

    IModelClient CreateAgent(string providerId, EvalTask task);

    IModelClient? CreateJudge(string providerId);
}

public sealed record EvalRunOptions(
    string WorkspaceRoot,
    int? Repeats = null,
    string? PriceBookId = null);

/// <summary>判定结果：IsGate=false 表示仅参考（纯 rubric / 判定器不可用时的降级），不计入成功。</summary>
public sealed record EvalVerdict(
    bool Passed,
    EvalJudgeKind Kind,
    bool IsGate,
    string Summary,
    string? OutputRef = null);

/// <summary>任务清单文档（JSON 可版本化）；夹具可用文本或 base64 表示，便于覆盖二进制文件场景。</summary>
public sealed class EvalSuiteDocument
{
    public string SuiteId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string? Notes { get; set; }

    public List<EvalTaskDocument> Tasks { get; set; } = [];
}

public sealed class EvalTaskDocument
{
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Prompt { get; set; } = string.Empty;

    public string Judge { get; set; } = "fileHash";

    public Dictionary<string, string>? Fixture { get; set; }

    public Dictionary<string, string>? FixtureBase64 { get; set; }

    public List<EvalExpectationDocument>? Expect { get; set; }

    public List<string>? AllowedTools { get; set; }

    public decimal MaxCostUsd { get; set; } = 0.5m;

    public int MaxDurationSeconds { get; set; } = 600;

    public int Repeats { get; set; } = 3;

    public string? Script { get; set; }

    public string? Rubric { get; set; }

    public string? ReferenceAnswer { get; set; }
}

public sealed class EvalExpectationDocument
{
    public string Path { get; set; } = string.Empty;

    public string? Sha256 { get; set; }

    public string? Content { get; set; }

    public bool? Exists { get; set; }
}

/// <summary>任务清单加载：套件 ID 取 `suiteId@version`，不同版本互不覆盖。</summary>
public static class EvalSuiteLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<EvalSuiteDocument> LoadDocumentAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var document = JsonSerializer.Deserialize<EvalSuiteDocument>(json, Options)
            ?? throw new InvalidOperationException($"任务清单解析失败：{path}");

        if (string.IsNullOrWhiteSpace(document.SuiteId) || string.IsNullOrWhiteSpace(document.Version))
        {
            throw new InvalidOperationException("任务清单缺少 suiteId 或 version");
        }

        if (document.Tasks.Count == 0)
        {
            throw new InvalidOperationException("任务清单没有任何任务");
        }

        return document;
    }

    public static (EvalSuite Suite, IReadOnlyList<EvalTask> Tasks) ToRecords(
        EvalSuiteDocument document,
        string sourcePath)
    {
        var suiteId = $"{document.SuiteId}@{document.Version}";
        var suite = new EvalSuite(
            suiteId,
            document.Name.Length == 0 ? document.SuiteId : document.Name,
            document.Version,
            DateTimeOffset.UtcNow,
            sourcePath,
            null,
            document.Notes);

        var tasks = document.Tasks.Select(task => ToRecord(suiteId, task)).ToArray();
        return (suite, tasks);
    }

    private static EvalTask ToRecord(string suiteId, EvalTaskDocument task)
    {
        var fixture = JsonSerializer.Serialize(new
        {
            text = task.Fixture ?? new Dictionary<string, string>(),
            base64 = task.FixtureBase64 ?? new Dictionary<string, string>()
        });

        var expect = JsonSerializer.Serialize(task.Expect ?? []);
        var tools = JsonSerializer.Serialize(task.AllowedTools ?? []);

        return new EvalTask(
            task.Id,
            suiteId,
            task.Title,
            task.Prompt,
            ParseKind(task.Judge),
            fixture,
            expect,
            tools,
            task.MaxCostUsd,
            task.MaxDurationSeconds,
            Math.Max(1, task.Repeats),
            task.Script,
            task.Rubric,
            task.ReferenceAnswer);
    }

    public static EvalJudgeKind ParseKind(string value) => value.ToLowerInvariant() switch
    {
        "filehash" => EvalJudgeKind.FileHash,
        "testscript" => EvalJudgeKind.TestScript,
        "judge" => EvalJudgeKind.Judge,
        "rubric" => EvalJudgeKind.Rubric,
        _ => throw new InvalidOperationException($"未知判定方式：{value}")
    };
}

/// <summary>
/// 判定器：严格按 文件哈希/终态 > 测试脚本 > 带参考答案的 judge > 纯 rubric 的顺序选取可用项。
/// 纯 rubric 与判定器不可用时的降级结果一律 IsGate=false，只作参考，不计入成功。
/// </summary>
public sealed class EvalJudge
{
    private static readonly EvalJudgeKind[] Priority =
    [
        EvalJudgeKind.FileHash,
        EvalJudgeKind.TestScript,
        EvalJudgeKind.Judge,
        EvalJudgeKind.Rubric
    ];

    private readonly IArtifactStore? _artifacts;
    private readonly CostService _costs;
    private readonly EvalScriptRegistry _scripts;
    private readonly IEvalScriptAuditSink? _audit;
    private readonly TimeProvider _timeProvider;

    public EvalJudge(
        CostService costs,
        IArtifactStore? artifacts = null,
        EvalScriptRegistry? scripts = null,
        TimeProvider? timeProvider = null)
    {
        _costs = costs;
        _artifacts = artifacts;
        _scripts = scripts ?? EvalScriptRegistry.Empty;
        _audit = artifacts is null ? null : new ArtifactEvalScriptAuditSink(artifacts);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<EvalVerdict> EvaluateAsync(
        EvalTask task,
        string workspace,
        Run run,
        string providerId,
        IModelClient? judgeModel,
        CancellationToken cancellationToken = default)
    {
        var start = Array.IndexOf(Priority, task.JudgeKind);
        var notes = new List<string>();

        for (var index = start < 0 ? 0 : start; index < Priority.Length; index++)
        {
            var kind = Priority[index];
            switch (kind)
            {
                case EvalJudgeKind.FileHash when HasExpectations(task):
                    return await EvaluateExpectationsAsync(task, workspace, run, cancellationToken)
                        .ConfigureAwait(false);

                case EvalJudgeKind.TestScript when !string.IsNullOrWhiteSpace(task.Script):
                    return await EvaluateScriptAsync(task, workspace, run, cancellationToken).ConfigureAwait(false);

                case EvalJudgeKind.Judge when judgeModel is not null
                    && !string.IsNullOrWhiteSpace(task.Rubric)
                    && !string.IsNullOrWhiteSpace(task.ReferenceAnswer):
                    return await EvaluateWithModelAsync(
                        task, workspace, run, providerId, judgeModel, isGate: true, cancellationToken)
                        .ConfigureAwait(false);

                case EvalJudgeKind.Rubric when !string.IsNullOrWhiteSpace(task.Rubric):
                    if (judgeModel is null)
                    {
                        return new EvalVerdict(
                            false,
                            EvalJudgeKind.Rubric,
                            IsGate: false,
                            "判定器不可用：缺少 judge 模型，已降级为纯 rubric（仅参考，不计成功）");
                    }

                    return await EvaluateWithModelAsync(
                        task, workspace, run, providerId, judgeModel, isGate: false, cancellationToken)
                        .ConfigureAwait(false);
            }

            notes.Add($"{kind} 不可用");
        }

        return new EvalVerdict(
            false,
            EvalJudgeKind.Rubric,
            IsGate: false,
            "无可用判定器（" + string.Join("；", notes) + "），记为参考失败");
    }

    private static bool HasExpectations(EvalTask task)
    {
        try
        {
            using var document = JsonDocument.Parse(task.ExpectJson);
            return document.RootElement.ValueKind == JsonValueKind.Array
                && document.RootElement.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<EvalVerdict> EvaluateExpectationsAsync(
        EvalTask task,
        string workspace,
        Run run,
        CancellationToken cancellationToken)
    {
        var expectations = JsonSerializer.Deserialize<List<EvalExpectationDocument>>(task.ExpectJson) ?? [];
        var details = new List<string>();
        var passed = true;

        foreach (var expectation in expectations)
        {
            // 终态比对：$run.status / $run.stopReason 直接比较运行结果，不读文件。
            if (expectation.Path is "$run.status" or "$run.stopReason")
            {
                var actual = expectation.Path == "$run.status"
                    ? run.Status.ToString()
                    : run.StopReason.ToString();
                var matched = string.Equals(actual, expectation.Content?.Trim(), StringComparison.OrdinalIgnoreCase);
                details.Add($"{expectation.Path}: {(matched ? "匹配" : $"不匹配（实际 {actual}）")}");
                passed &= matched;
                continue;
            }

            var fullPath = Path.Combine(workspace, expectation.Path.Replace('/', Path.DirectorySeparatorChar));
            var exists = File.Exists(fullPath);

            if (expectation.Exists == false)
            {
                details.Add($"{expectation.Path}: {(exists ? "不应存在但存在" : "不存在（符合预期）")}");
                passed &= !exists;
                continue;
            }

            if (!exists)
            {
                details.Add($"{expectation.Path}: 文件不存在");
                passed = false;
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(expectation.Sha256))
            {
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var matched = string.Equals(hash, expectation.Sha256, StringComparison.OrdinalIgnoreCase);
                details.Add($"{expectation.Path}: sha256 {(matched ? "匹配" : $"不匹配（实际 {hash[..12]}…）")}");
                passed &= matched;
            }

            if (expectation.Content is not null)
            {
                var actual = Normalize(Encoding.UTF8.GetString(bytes));
                var expected = Normalize(expectation.Content);
                var matched = string.Equals(actual, expected, StringComparison.Ordinal);
                details.Add($"{expectation.Path}: 内容 {(matched ? "匹配" : "不匹配")}");
                passed &= matched;
            }
        }

        var summary = string.Join("；", details);
        var outputRef = await SaveRawAsync(run.Id, task.Id, "filehash", summary, CancellationToken.None)
            .ConfigureAwait(false);
        return new EvalVerdict(passed, EvalJudgeKind.FileHash, IsGate: true, summary, outputRef);
    }

    private async Task<EvalVerdict> EvaluateScriptAsync(
        EvalTask task,
        string workspace,
        Run run,
        CancellationToken cancellationToken)
    {
        // 只认注册表里的 ID：未注册不启动进程，直接降级为参考失败。
        if (!_scripts.TryGet(task.Script, out var definition))
        {
            return new EvalVerdict(
                false,
                EvalJudgeKind.TestScript,
                IsGate: false,
                $"测试脚本未注册：{task.Script}（未启动进程，记为参考失败）");
        }

        if (!await TryAuditAsync(
                run.Id,
                definition.Id,
                "started",
                exitCode: null,
                $"可执行文件 {definition.ExecutablePath}",
                cancellationToken).ConfigureAwait(false))
        {
            return new EvalVerdict(
                false,
                EvalJudgeKind.TestScript,
                IsGate: false,
                "缺少测试脚本审计落点，拒绝执行脚本（记为参考失败）");
        }

        int exitCode;
        string output;

        try
        {
            (exitCode, output) = await EvalScriptExecutor
                .RunAsync(definition, workspace, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TryAuditAsync(
                run.Id,
                definition.Id,
                "canceled",
                exitCode: null,
                "脚本执行被取消",
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await TryAuditAsync(
                run.Id,
                definition.Id,
                "failed",
                exitCode: null,
                exception.Message,
                CancellationToken.None).ConfigureAwait(false);

            return new EvalVerdict(
                false,
                EvalJudgeKind.TestScript,
                IsGate: false,
                $"测试脚本执行失败：{exception.Message}（记为参考失败）");
        }

        var ended = await TryAuditAsync(
            run.Id,
            definition.Id,
            exitCode == 0 ? "completed" : "failed",
            exitCode,
            Truncate(output, 300),
            CancellationToken.None).ConfigureAwait(false);

        var summary = $"脚本 {definition.Id} 退出码 {exitCode}；输出：{Truncate(output, 600)}";
        if (!ended)
        {
            summary += "（结束审计写入失败）";
        }

        var outputRef = await SaveRawAsync(run.Id, task.Id, "testscript", output, CancellationToken.None)
            .ConfigureAwait(false);
        return new EvalVerdict(exitCode == 0, EvalJudgeKind.TestScript, IsGate: true, summary, outputRef);
    }

    /// <summary>写一条脚本审计；没有落点或写入失败都返回 false，调用方据此拒绝执行或降级。</summary>
    private async Task<bool> TryAuditAsync(
        string runId,
        string scriptId,
        string phase,
        int? exitCode,
        string detail,
        CancellationToken cancellationToken)
    {
        if (_audit is null)
        {
            return false;
        }

        try
        {
            await _audit.RecordAsync(
                new EvalScriptAuditRecord(
                    runId,
                    scriptId,
                    phase,
                    exitCode,
                    detail,
                    _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<EvalVerdict> EvaluateWithModelAsync(
        EvalTask task,
        string workspace,
        Run run,
        string providerId,
        IModelClient judgeModel,
        bool isGate,
        CancellationToken cancellationToken)
    {
        var produced = await CollectProducedAsync(workspace, cancellationToken).ConfigureAwait(false);
        var prompt =
            "你是评测判定器。请依据评分规则与参考答案判断产出是否通过。\n"
            + "只输出 JSON：{\"pass\":true|false,\"reason\":\"...\"}，不要输出其他内容。\n\n"
            + $"【评分规则】\n{task.Rubric}\n\n【参考答案】\n{task.ReferenceAnswer}\n\n【产出】\n{produced}";

        var text = new StringBuilder();
        var stopwatch = Stopwatch.StartNew();
        ModelUsage? usage = null;
        var attempts = 1;
        var modelName = string.Empty;

        try
        {
            await foreach (var modelEvent in judgeModel
                .StreamAsync(new ModelRequest(
                    providerId,
                    [new ModelMessage("user", prompt)],
                    Temperature: 0,
                    MaxOutputTokens: 512), cancellationToken)
                .ConfigureAwait(false))
            {
                switch (modelEvent)
                {
                    case ModelTextDelta delta:
                        text.Append(delta.Text);
                        break;
                    case ModelAttempt attempt:
                        attempts = Math.Max(1, attempt.Attempts);
                        modelName = attempt.Model;
                        break;
                    case ModelUsage value:
                        usage = value;
                        break;
                }
            }
        }
        catch (ModelException exception)
        {
            return new EvalVerdict(
                false,
                isGate ? EvalJudgeKind.Judge : EvalJudgeKind.Rubric,
                isGate,
                $"judge 调用失败：{exception.Kind}");
        }

        stopwatch.Stop();
        await _costs.RecordAsync(
            run,
            Math.Max(1, run.Steps),
            ModelCallPurpose.Judge,
            providerId,
            modelName,
            Sha256(prompt),
            usage,
            stopwatch.ElapsedMilliseconds,
            attempts,
            cancellationToken).ConfigureAwait(false);

        var raw = text.ToString();
        var parsed = TryParseVerdict(raw);
        var summary = parsed is null
            ? $"judge 输出不可解析：{Truncate(raw, 300)}"
            : (parsed.Value.Pass ? "judge 通过：" : "judge 未通过：") + Truncate(parsed.Value.Reason, 300);
        if (!isGate)
        {
            summary = "参考（纯 rubric）：" + summary;
        }

        var outputRef = await SaveRawAsync(run.Id, task.Id, isGate ? "judge" : "rubric", raw, CancellationToken.None)
            .ConfigureAwait(false);

        return new EvalVerdict(
            parsed?.Pass == true,
            isGate ? EvalJudgeKind.Judge : EvalJudgeKind.Rubric,
            isGate,
            summary,
            outputRef);
    }

    private static (bool Pass, string Reason)? TryParseVerdict(string raw)
    {
        var startIndex = raw.IndexOf('{');
        var endIndex = raw.LastIndexOf('}');
        if (startIndex < 0 || endIndex <= startIndex)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(raw[startIndex..(endIndex + 1)]);
            if (!document.RootElement.TryGetProperty("pass", out var pass)
                || pass.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            var reason = document.RootElement.TryGetProperty("reason", out var reasonElement)
                         && reasonElement.ValueKind == JsonValueKind.String
                ? reasonElement.GetString() ?? string.Empty
                : string.Empty;

            return (pass.GetBoolean(), reason);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string> CollectProducedAsync(string workspace, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var files = Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories).Take(20);

        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(workspace, file).Replace('\\', '/');
            builder.AppendLine($"--- {relative} ---");
            try
            {
                var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                builder.AppendLine(Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096)));
            }
            catch (IOException)
            {
                builder.AppendLine("（读取失败）");
            }
        }

        return builder.ToString();
    }

    private async Task<string?> SaveRawAsync(
        string runId,
        string taskId,
        string kind,
        string raw,
        CancellationToken cancellationToken)
    {
        if (_artifacts is null)
        {
            return null;
        }

        try
        {
            var artifact = await _artifacts
                .SaveAsync(runId, Encoding.UTF8.GetBytes(raw), $"eval-judge:{taskId}:{kind}", cancellationToken)
                .ConfigureAwait(false);
            return artifact.Id;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string Normalize(string text)
        => text.Replace("\r\n", "\n").TrimEnd();

    private static string Truncate(string text, int limit)
        => text.Length <= limit ? text : text[..limit] + "…";

    private static string Sha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
