using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentTeam.Core;

namespace AgentTeam.Tools;

/// <summary>阈值读取结果：实际生效值 + 因缺失/非法而回退默认的字段名（供界面提示，不回写文件）。</summary>
public sealed record WriteApprovalLoadResult(
    WriteApprovalThresholds Thresholds,
    IReadOnlyList<string> InvalidFields)
{
    public bool HasInvalidFields => InvalidFields.Count > 0;

    public string? Warning => HasInvalidFields
        ? $"写入阈值配置无效，已回退默认值：{string.Join("、", InvalidFields)}"
        : null;
}

/// <summary>
/// 写入审批阈值的来源：组合根注入，每次 Run 入口取一次快照，Run 进行中不重读。
/// 未注入来源的入口（测试 / Eval / CLI）使用显式 <c>LoopOptions</c>，不读设置文件。
/// </summary>
public interface IWriteApprovalThresholdSource
{
    WriteApprovalThresholds GetCurrent();
}

/// <summary>
/// 受信任的用户级设置存储（默认 %LOCALAPPDATA%\AgentTeam\settings.json）。
/// 只由组合根与用户设置操作使用；不读取工作区内的配置文件，也不读环境变量。
/// 读取档位与写入阈值两段按段读-改-写：保存一段不会抹掉另一段，未知段原样保留。
/// </summary>
public sealed class TrustedSettingsStore : IWriteApprovalThresholdSource
{
    public const string ReadAccessSection = "readAccess";
    public const string WriteApprovalSection = "writeApproval";
    public const string FilesField = "maxAutoWriteFiles";
    public const string LinesField = "maxAutoWriteLines";
    public const string BytesField = "maxAutoWriteBytes";

    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();

    private readonly string _path;

    public TrustedSettingsStore(string settingsFilePath) => _path = settingsFilePath;

    public string FilePath => _path;

    public WriteApprovalThresholds GetCurrent() => LoadWriteApproval().Thresholds;

    public ReadPolicySnapshot LoadReadPolicy()
    {
        try
        {
            var root = ReadRoot(out _);
            if (root?[ReadAccessSection] is not JsonObject section)
            {
                return ReadPolicySnapshot.Default;
            }

            var mode = ReadAccessMode.DenyOutside;
            if (section["mode"] is JsonValue modeValue
                && modeValue.TryGetValue<string>(out var rawMode)
                && Enum.TryParse<ReadAccessMode>(rawMode, ignoreCase: true, out var parsedMode))
            {
                mode = parsedMode;
            }

            var directories = section["allowlistDirectories"] is JsonArray array
                ? array
                    .Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                    .Where(text => !string.IsNullOrEmpty(text))
                    .Select(text => text!)
                    .ToArray()
                : [];

            return new ReadPolicySnapshot(mode, directories);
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

    public void SaveReadPolicy(ReadPolicySnapshot snapshot)
    {
        var root = ReadRootForWrite();
        root[ReadAccessSection] = JsonSerializer.SerializeToNode(
            new
            {
                mode = snapshot.Mode,
                allowlistDirectories = snapshot.AllowlistDirectories
            },
            JsonOptions);

        Write(root);
    }

    /// <summary>
    /// 读阈值：段缺失 → 三项全取默认；单字段缺失或非法 → 只回退该字段；
    /// 文件不是合法 JSON 对象 → 三项全取默认。不抛异常、不写盘。
    /// </summary>
    public WriteApprovalLoadResult LoadWriteApproval()
    {
        try
        {
            var root = ReadRoot(out var corrupted);
            if (corrupted)
            {
                return InvalidAll();
            }

            var section = root?[WriteApprovalSection];
            if (section is not null && section is not JsonObject)
            {
                return InvalidAll();
            }

            var values = section as JsonObject;
            var invalid = new List<string>();
            var files = ReadInt(
                values,
                FilesField,
                WriteApprovalThresholds.DefaultMaxAutoWriteFiles,
                WriteApprovalThresholds.MaxAllowedAutoWriteFiles,
                invalid);
            var lines = ReadInt(
                values,
                LinesField,
                WriteApprovalThresholds.DefaultMaxAutoWriteLines,
                WriteApprovalThresholds.MaxAllowedAutoWriteLines,
                invalid);
            var bytes = ReadLong(
                values,
                BytesField,
                WriteApprovalThresholds.DefaultMaxAutoWriteBytes,
                WriteApprovalThresholds.MaxAllowedAutoWriteBytes,
                invalid);

            return new WriteApprovalLoadResult(new WriteApprovalThresholds(files, lines, bytes), invalid);
        }
        catch (IOException)
        {
            return new WriteApprovalLoadResult(WriteApprovalThresholds.Default, []);
        }
        catch (UnauthorizedAccessException)
        {
            return new WriteApprovalLoadResult(WriteApprovalThresholds.Default, []);
        }
    }

    /// <summary>保存阈值：先校验，非法值不写文件；合法时只更新 <c>writeApproval</c> 段，保留其余段。</summary>
    public bool TrySaveWriteApproval(WriteApprovalThresholds thresholds, out string? errorMessage)
    {
        if (!WriteApprovalThresholds.TryValidate(thresholds, out errorMessage))
        {
            return false;
        }

        try
        {
            var root = ReadRootForWrite();
            root[WriteApprovalSection] = JsonSerializer.SerializeToNode(
                new
                {
                    maxAutoWriteFiles = thresholds.MaxAutoWriteFiles,
                    maxAutoWriteLines = thresholds.MaxAutoWriteLines,
                    maxAutoWriteBytes = thresholds.MaxAutoWriteBytes
                },
                JsonOptions);

            Write(root);
            return true;
        }
        catch (IOException)
        {
            errorMessage = WriteApprovalThresholds.SaveFailedMessage;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            errorMessage = WriteApprovalThresholds.SaveFailedMessage;
            return false;
        }
    }

    private static WriteApprovalLoadResult InvalidAll()
        => new(
            WriteApprovalThresholds.Default,
            [FilesField, LinesField, BytesField]);

    /// <summary>按字段各自的范围上限校验，不能把文件数上限套用到行数等其他维度。</summary>
    private static int ReadInt(JsonObject? section, string field, int fallback, int max, List<string> invalid)
    {
        if (section is null || !section.TryGetPropertyValue(field, out var node))
        {
            return fallback;
        }

        if (node is JsonValue value
            && value.TryGetValue<int>(out var parsed)
            && parsed >= 0
            && parsed <= max)
        {
            return parsed;
        }

        invalid.Add(field);
        return fallback;
    }

    private static long ReadLong(JsonObject? section, string field, long fallback, long max, List<string> invalid)
    {
        if (section is null || !section.TryGetPropertyValue(field, out var node))
        {
            return fallback;
        }

        if (node is JsonValue value
            && value.TryGetValue<long>(out var parsed)
            && parsed >= 0
            && parsed <= max)
        {
            return parsed;
        }

        invalid.Add(field);
        return fallback;
    }

    /// <summary>读取文件为 JSON 对象；文件缺失或空白视为“没有设置”，不是损坏。</summary>
    private JsonObject? ReadRoot(out bool corrupted)
    {
        corrupted = false;

        if (!File.Exists(_path))
        {
            return null;
        }

        var text = File.ReadAllText(_path);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            corrupted = true;
            return null;
        }

        if (node is JsonObject root)
        {
            return root;
        }

        corrupted = true;
        return null;
    }

    private JsonObject ReadRootForWrite() => ReadRoot(out _) ?? new JsonObject();

    private void Write(JsonObject root)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = _path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(JsonOptions));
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
}
