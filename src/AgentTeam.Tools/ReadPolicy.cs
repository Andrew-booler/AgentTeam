using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeam.Core;

namespace AgentTeam.Tools;

/// <summary>读取策略快照：档位 + 用户显式添加的只读目录。</summary>
public sealed record ReadPolicySnapshot(
    ReadAccessMode Mode,
    IReadOnlyList<string> AllowlistDirectories)
{
    public static ReadPolicySnapshot Default { get; } =
        new(ReadAccessMode.DenyOutside, Array.Empty<string>());
}

/// <summary>一次越界读取的审计记录，由工具写入、由 Runtime 落为事件。</summary>
public sealed record OutsideReadRecord(
    string TargetPath,
    ReadAccessMode Mode,
    string? MatchedDirectory);

public interface IOutsideReadSink
{
    void Record(OutsideReadRecord record);
}

/// <summary>
/// 受信任的用户级设置存储（默认 %LOCALAPPDATA%\AgentTeam\settings.json）。
/// 只由组合根与用户设置操作使用；不读取工作区内的配置文件，也不读环境变量。
/// </summary>
public sealed class TrustedReadPolicyStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();

    private readonly string _path;

    public TrustedReadPolicyStore(string settingsFilePath) => _path = settingsFilePath;

    public string FilePath => _path;

    public ReadPolicySnapshot Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return ReadPolicySnapshot.Default;
            }

            var settings = JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(_path), JsonOptions);
            var mode = settings?.ReadAccess?.Mode ?? ReadAccessMode.DenyOutside;
            var directories = settings?.ReadAccess?.AllowlistDirectories ?? [];

            return new ReadPolicySnapshot(mode, directories.ToArray());
        }
        catch (JsonException)
        {
            return ReadPolicySnapshot.Default;
        }
        catch (IOException)
        {
            return ReadPolicySnapshot.Default;
        }
        catch (UnauthorizedAccessException)
        {
            return ReadPolicySnapshot.Default;
        }
    }

    public void Save(ReadPolicySnapshot snapshot)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var settings = new SettingsFile
        {
            ReadAccess = new ReadAccessSection
            {
                Mode = snapshot.Mode,
                AllowlistDirectories = snapshot.AllowlistDirectories.ToList()
            }
        };

        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private sealed class SettingsFile
    {
        public ReadAccessSection? ReadAccess { get; set; }
    }

    private sealed class ReadAccessSection
    {
        public ReadAccessMode Mode { get; set; } = ReadAccessMode.DenyOutside;

        public List<string>? AllowlistDirectories { get; set; }
    }
}

/// <summary>
/// 读取档位的唯一写入口，只供用户设置界面/命令使用；不注册为工具，模型不可见、不可调用。
/// 档位变更、清单增删都会写事件到独立的设置审计会话。
/// </summary>
public sealed class ReadPolicyService
{
    public const string AuditSessionId = "settings-audit";

    private readonly TrustedReadPolicyStore _settings;
    private readonly IAgentStore _store;
    private readonly TimeProvider _time;

    public ReadPolicyService(TrustedReadPolicyStore settings, IAgentStore store, TimeProvider? timeProvider = null)
    {
        _settings = settings;
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
        Current = settings.Load();
    }

    public ReadPolicySnapshot Current { get; private set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await _store.GetSessionAsync(AuditSessionId, cancellationToken).ConfigureAwait(false) is null)
        {
            var now = _time.GetUtcNow();
            await _store.CreateSessionAsync(
                new Session(AuditSessionId, "设置审计", string.Empty, now, now, Archived: true),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetModeAsync(
        ReadAccessMode mode,
        string source = "user-settings",
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var updated = Current with { Mode = mode };

        await ApplyAsync(
            updated,
            EventType.ReadPolicyChanged,
            new { oldMode = Current.Mode, newMode = mode, source, changedAt = now },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task AddDirectoryAsync(
        string directory,
        string source = "user-settings",
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeExistingDirectory(directory);

        if (Current.AllowlistDirectories.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var updated = Current with
        {
            AllowlistDirectories = [.. Current.AllowlistDirectories, normalized]
        };

        var now = _time.GetUtcNow();
        await ApplyAsync(
            updated,
            EventType.AllowlistEntryAdded,
            new { directory = normalized, source, mode = updated.Mode, changedAt = now },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveDirectoryAsync(
        string directory,
        string source = "user-settings",
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeExistingDirectory(directory);
        var remaining = Current.AllowlistDirectories
            .Where(item => !string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (remaining.Length == Current.AllowlistDirectories.Count)
        {
            return;
        }

        var updated = Current with { AllowlistDirectories = remaining };
        var now = _time.GetUtcNow();

        await ApplyAsync(
            updated,
            EventType.AllowlistEntryRemoved,
            new { directory = normalized, source, mode = updated.Mode, changedAt = now },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAsync(
        ReadPolicySnapshot updated,
        EventType eventType,
        object payload,
        CancellationToken cancellationToken)
    {
        _settings.Save(updated);
        Current = updated;

        var agentEvent = new AgentEvent(
            AuditSessionId,
            0,
            string.Empty,
            "settings",
            eventType,
            AgentTeamJson.Serialize(payload),
            _time.GetUtcNow());

        await _store.AppendEventAsync(agentEvent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>规范化并解析符号链接，清单里存的是最终目标，避免用链接绕过。</summary>
    private static string NormalizeExistingDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("目录不能为空", nameof(directory));
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"只读目录不存在：{full}");
        }

        return WorkspacePathResolver.TryResolveFinalTarget(full, out var resolved)
            ? Path.TrimEndingDirectorySeparator(resolved)
            : full;
    }
}

/// <summary>
/// 读取边界：工作区内始终可读；工作区外按档位判定。
/// 路径先规范化，再解析已存在祖先的符号链接最终目标，防止借链接绕过。
/// </summary>
public sealed class ReadBoundary
{
    private readonly string _root;
    private readonly ReadAccessMode _mode;
    private readonly string[] _allowed;

    public ReadBoundary(string workspaceRoot, ReadPolicySnapshot policy)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        _mode = policy.Mode;
        _allowed = policy.AllowlistDirectories
            .Select(NormalizeAllowlistEntry)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public ReadAccessMode Mode => _mode;

    public IReadOnlyList<string> AllowedDirectories => _allowed;

    public bool TryResolve(
        string rawPath,
        out string fullPath,
        out ToolErrorCode error,
        out string message,
        out OutsideReadRecord? outside)
    {
        outside = null;
        fullPath = string.Empty;
        error = default;
        message = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = ToolErrorCode.InvalidArguments;
            message = "路径不能为空";
            return false;
        }

        var combined = Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(_root, rawPath));

        if (!WorkspacePathResolver.TryResolveFinalTarget(combined, out var resolved))
        {
            error = ToolErrorCode.PathEscape;
            message = "无法解析路径的最终目标";
            return false;
        }

        if (IsInside(_root, combined))
        {
            if (!IsInside(_root, resolved))
            {
                error = ToolErrorCode.PathEscape;
                message = "路径通过符号链接指向工作区外";
                return false;
            }

            fullPath = combined;
            return true;
        }

        switch (_mode)
        {
            case ReadAccessMode.DenyOutside:
                error = ToolErrorCode.PathEscape;
                message = "读取档位 DenyOutside 不允许访问工作区外路径";
                return false;

            case ReadAccessMode.Allowlist:
                var matched = _allowed.FirstOrDefault(
                    directory => IsInside(directory, resolved) || IsInside(directory, combined));

                if (matched is null)
                {
                    error = ToolErrorCode.PathEscape;
                    message = "路径不在用户添加的只读目录清单内";
                    return false;
                }

                outside = new OutsideReadRecord(combined, _mode, matched);
                fullPath = combined;
                return true;

            case ReadAccessMode.AllowAll:
                outside = new OutsideReadRecord(combined, _mode, MatchedDirectory: null);
                fullPath = combined;
                return true;

            default:
                error = ToolErrorCode.PathEscape;
                message = "未知读取档位，按拒绝处理";
                return false;
        }
    }

    public bool IsInsideWorkspace(string path) => IsInside(_root, Path.GetFullPath(path));

    private static string NormalizeAllowlistEntry(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return WorkspacePathResolver.TryResolveFinalTarget(full, out var resolved)
            ? Path.TrimEndingDirectorySeparator(resolved)
            : full;
    }

    private static bool IsInside(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
