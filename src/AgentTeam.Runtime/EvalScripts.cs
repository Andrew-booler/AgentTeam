using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>
/// 已注册的评测测试脚本：只保存可执行文件与固定参数，不接受自由命令行、shell 开关或
/// <c>ExecutionPolicy</c>/<c>Bypass</c> 之类的策略绕过值。任务清单里的 <c>script</c> 只是注册 ID。
/// </summary>
public sealed class EvalScriptDefinition
{
    public EvalScriptDefinition(string id, string executablePath, IReadOnlyList<string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.Any(char.IsWhiteSpace)
            || id.Contains('/')
            || id.Contains('\\'))
        {
            throw new ArgumentException("脚本 ID 不能为空，且不能包含空白或路径分隔符", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("可执行文件路径不能为空", nameof(executablePath));
        }

        if (!Path.IsPathRooted(executablePath))
        {
            throw new ArgumentException("可执行文件必须是绝对路径，禁止按 PATH 解析", nameof(executablePath));
        }

        var fixedArguments = arguments?.ToArray() ?? [];
        foreach (var argument in fixedArguments)
        {
            if (string.IsNullOrEmpty(argument))
            {
                throw new ArgumentException("固定参数不能是空字符串", nameof(arguments));
            }

            if (argument[0] == '-')
            {
                throw new ArgumentException($"固定参数禁止以 - 开头的开关：{argument}", nameof(arguments));
            }

            if (argument.Contains("ExecutionPolicy", StringComparison.OrdinalIgnoreCase)
                || argument.Contains("Bypass", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"固定参数禁止包含 ExecutionPolicy/Bypass：{argument}", nameof(arguments));
            }

            if (argument.Contains('\0') || argument.Contains('\n') || argument.Contains('\r'))
            {
                throw new ArgumentException("固定参数禁止包含控制字符", nameof(arguments));
            }
        }

        Id = id;
        ExecutablePath = executablePath;
        Arguments = fixedArguments;
    }

    public string Id { get; }

    public string ExecutablePath { get; }

    public IReadOnlyList<string> Arguments { get; }
}

/// <summary>测试脚本注册表：判定器只按 ID 查找，未注册的 ID 不启动任何进程。</summary>
public sealed class EvalScriptRegistry
{
    private readonly Dictionary<string, EvalScriptDefinition> _scripts = new(StringComparer.Ordinal);

    public static EvalScriptRegistry Empty { get; } = new();

    public IReadOnlyList<EvalScriptDefinition> All
        => _scripts.Values.OrderBy(script => script.Id, StringComparer.Ordinal).ToArray();

    public void Register(EvalScriptDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (!_scripts.TryAdd(definition.Id, definition))
        {
            throw new InvalidOperationException($"脚本 ID 已注册：{definition.Id}");
        }
    }

    public bool TryGet(string? id, out EvalScriptDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(id) && _scripts.TryGetValue(id, out var found))
        {
            definition = found;
            return true;
        }

        definition = null!;
        return false;
    }
}

/// <summary>
/// 内置样例脚本注册表：CLI 组合根与样例任务包共用，
/// 样例 `testScript` 只引用注册 ID，避免回退成自由命令文本。
/// </summary>
public static class EvalSampleScripts
{
    /// <summary>样例判定：工作区根下存在可读的 ok.txt 即通过（退出码 0）。</summary>
    public const string FileExistsId = "sample-file-exists";

    public static EvalScriptRegistry Create()
    {
        var registry = new EvalScriptRegistry();

        if (OperatingSystem.IsWindows())
        {
            var shell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            registry.Register(new EvalScriptDefinition(FileExistsId, shell, ["/c", "type", "ok.txt"]));
        }
        else
        {
            registry.Register(new EvalScriptDefinition(FileExistsId, FirstExisting("/bin/cat", "/usr/bin/cat"), ["ok.txt"]));
        }

        return registry;
    }

    private static string FirstExisting(params string[] candidates)
        => candidates.FirstOrDefault(File.Exists) ?? candidates[0];
}

/// <summary>一次测试脚本执行的审计记录；phase 为 started / completed / failed / canceled。</summary>
public sealed record EvalScriptAuditRecord(
    string RunId,
    string ScriptId,
    string Phase,
    int? ExitCode,
    string Detail,
    DateTimeOffset At);

/// <summary>测试脚本审计落点；没有落点时判定器拒绝执行脚本。</summary>
public interface IEvalScriptAuditSink
{
    Task RecordAsync(EvalScriptAuditRecord record, CancellationToken cancellationToken = default);
}

/// <summary>把审计记录写入 artifact 存储；写入失败向上抛出，由判定器按“无审计落点”处理。</summary>
internal sealed class ArtifactEvalScriptAuditSink(IArtifactStore artifacts) : IEvalScriptAuditSink
{
    public Task RecordAsync(EvalScriptAuditRecord record, CancellationToken cancellationToken = default)
    {
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, AgentTeamJson.Options));
        return artifacts.SaveAsync(
            record.RunId,
            payload,
            $"eval-script:{record.ScriptId}:{record.Phase}",
            cancellationToken);
    }
}

/// <summary>
/// 执行已注册脚本：可执行文件与参数分开传递（<see cref="ProcessStartInfo.ArgumentList"/>），
/// 不经过 shell、不做字符串拼接，因此任务文本无法注入命令。
/// </summary>
internal static class EvalScriptExecutor
{
    public static async Task<(int ExitCode, string Output)> RunAsync(
        EvalScriptDefinition definition,
        string workspace,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(definition.ExecutablePath)
        {
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in definition.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("无法启动测试脚本进程");

        try
        {
            // 并发读取两个流，避免子进程写满 stderr 缓冲区后阻塞。
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (process.ExitCode, await stdoutTask.ConfigureAwait(false) + await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // 进程已退出或无法终止，取消路径不再抛出二次异常。
        }
    }
}
