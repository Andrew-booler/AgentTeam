using System.Text;
using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Tools;

/// <summary>文件类工具的公共入口：先按 schema 校验参数，再执行；IO 失败统一映射为 IoError。</summary>
public abstract class FileToolBase : IAgentTool
{
    protected static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public abstract string Name { get; }

    public abstract string Description { get; }

    public abstract ToolRisk Risk { get; }

    public virtual bool RequiresApproval => Risk != ToolRisk.ReadOnly;

    public abstract string ParametersSchema { get; }

    public virtual ApprovalIntent? DescribeIntent(ToolContext context, JsonElement arguments)
    {
        return null;
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        if (!ToolSchemaValidator.TryValidate(ParametersSchema, arguments, out var errors))
        {
            return ToolResult.Failure(ToolErrorCode.InvalidArguments, string.Join("；", errors));
        }

        try
        {
            return await ExecuteCoreAsync(context, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            return ToolResult.Failure(ToolErrorCode.IoError, exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ToolResult.Failure(ToolErrorCode.IoError, exception.Message);
        }
    }

    protected abstract Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken);

    protected static bool TryResolve(
        ToolContext context,
        JsonElement arguments,
        string propertyName,
        out string fullPath,
        out ToolResult failure)
    {
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot);
        var raw = ToolArgs.String(arguments, propertyName);

        if (!resolver.TryResolve(raw, out fullPath, out var error, out var message))
        {
            failure = ToolResult.Failure(error, message);
            return false;
        }

        failure = ToolResult.Success();
        return true;
    }

    protected static bool TryResolveRead(
        ToolContext context,
        JsonElement arguments,
        string propertyName,
        out string fullPath,
        out ToolResult failure)
        => TryResolveRead(context, ToolArgs.String(arguments, propertyName), out fullPath, out failure);

    /// <summary>只读工具专用：按读取档位解析；发生越界读取时写审计记录，由 Runtime 落事件。</summary>
    protected static bool TryResolveRead(
        ToolContext context,
        string rawPath,
        out string fullPath,
        out ToolResult failure)
    {
        var boundary = context.ReadBoundary
            ?? new ReadBoundary(context.WorkspaceRoot, ReadPolicySnapshot.Default);

        if (!boundary.TryResolve(rawPath, out fullPath, out var error, out var message, out var outside))
        {
            failure = ToolResult.Failure(error, message);
            return false;
        }

        if (outside is not null)
        {
            context.OutsideReadSink?.Record(outside);
        }

        failure = ToolResult.Success();
        return true;
    }

    protected static string Relative(ToolContext context, string fullPath)
    {
        return Path.GetRelativePath(Path.GetFullPath(context.WorkspaceRoot), fullPath).Replace('\\', '/');
    }

    /// <summary>
    /// 原子覆盖：同目录临时文件写完后替换目标。替换失败保留原文件并清理临时文件；
    /// 覆盖已存在文件时保留 Unix 文件模式（Windows 由 File.Replace 保留目标元数据）。
    /// </summary>
    protected static Task WriteFileAtomicAsync(string path, string content, CancellationToken cancellationToken)
        => WriteFileAtomicAsync(path, Utf8NoBom.GetBytes(content), cancellationToken);

    protected static async Task WriteFileAtomicAsync(
        string path,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var temp = TempPathFor(path);

        try
        {
            await using (var stream = CreateTempStream(temp))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            PreserveUnixMode(temp, path);
            ReplaceFile(temp, path);
        }
        finally
        {
            TryDeleteTemp(temp);
        }
    }

    /// <summary>原子追加：原文件字节原样复制后追加 UTF-8 内容，再替换；原文件不存在时等价新建。</summary>
    protected static async Task AppendFileAtomicAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var temp = TempPathFor(path);

        try
        {
            await using (var stream = CreateTempStream(temp))
            {
                if (File.Exists(path))
                {
                    await using var source = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read);
                    await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                }

                await stream.WriteAsync(Utf8NoBom.GetBytes(content), cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            PreserveUnixMode(temp, path);
            ReplaceFile(temp, path);
        }
        finally
        {
            TryDeleteTemp(temp);
        }
    }

    /// <summary>原子新建：临时文件写完后移动到目标；目标已存在时失败，不覆盖。</summary>
    protected static async Task CreateFileAtomicAsync(
        string path,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var temp = TempPathFor(path);

        try
        {
            await using (var stream = CreateTempStream(temp))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path);
        }
        finally
        {
            TryDeleteTemp(temp);
        }
    }

    private static FileStream CreateTempStream(string temp)
        => new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    private static string TempPathFor(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            throw new IOException($"无法确定目标目录：{path}");
        }

        return Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Windows 已存在目标时用 File.Replace 保留目标元数据，其余情况用同卷 Move 覆盖。</summary>
    private static void ReplaceFile(string temp, string path)
    {
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.Replace(temp, path, destinationBackupFileName: null);
            return;
        }

        File.Move(temp, path, overwrite: true);
    }

    private static void PreserveUnixMode(string temp, string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }

        File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
    }

    private static void TryDeleteTemp(string temp)
    {
        try
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        catch (IOException)
        {
            // 临时文件清理是尽力而为：原始写入异常已由调用方映射为 IoError。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected static async Task<ToolResult> WithArtifactAsync(
        ToolContext context,
        string content,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes <= context.MaxInlineBytes || context.Artifacts is null)
        {
            return ToolResult.Success(content, bytes);
        }

        var raw = Encoding.UTF8.GetBytes(content);
        var artifact = await context.Artifacts
            .SaveAsync(context.RunId, raw, BuildPreview(content), cancellationToken)
            .ConfigureAwait(false);

        return ToolResult.Success(
            BuildPreview(content),
            bytes,
            artifact.Id,
            new Dictionary<string, string> { ["truncated"] = "true" });
    }

    private static string BuildPreview(string content)
    {
        const int previewLimit = 4096;
        return content.Length <= previewLimit ? content : content[..previewLimit];
    }
}

internal static class ToolArgs
{
    public static string String(JsonElement arguments, string name)
    {
        return arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    public static string? OptionalString(JsonElement arguments, string name)
    {
        return arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    public static bool Boolean(JsonElement arguments, string name, bool fallback = false)
    {
        return arguments.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.True
            : fallback;
    }

    public static int Integer(JsonElement arguments, string name, int fallback)
    {
        return arguments.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : fallback;
    }
}

public sealed class ReadFileTool : FileToolBase
{
    public override string Name => "read_file";

    public override string Description => "读取工作区内文本文件的完整内容；超过内联上限时返回预览与 artifact 引用。";

    public override ToolRisk Risk => ToolRisk.ReadOnly;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": { "path": { "type": "string", "minLength": 1 } },
          "required": ["path"],
          "additionalProperties": false
        }
        """;

    protected override async Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (!TryResolveRead(context, arguments, "path", out var fullPath, out var failure))
        {
            return failure;
        }

        if (!File.Exists(fullPath))
        {
            return ToolResult.Failure(ToolErrorCode.NotFound, "文件不存在");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return ToolResult.Failure(ToolErrorCode.Unsupported, "疑似二进制文件，暂不支持读取");
        }

        var text = Encoding.UTF8.GetString(bytes);
        return await WithArtifactAsync(context, text, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class ListDirectoryTool : FileToolBase
{
    private const int EntryLimit = 500;

    public override string Name => "list_directory";

    public override string Description => "列出工作区目录下的文件与子目录，可递归；最多返回 500 项。";

    public override ToolRisk Risk => ToolRisk.ReadOnly;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string" },
            "recursive": { "type": "boolean" }
          },
          "additionalProperties": false
        }
        """;

    protected override Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var rawPath = ToolArgs.OptionalString(arguments, "path") ?? ".";

        if (!TryResolveRead(context, rawPath, out var fullPath, out var failure))
        {
            return Task.FromResult(failure);
        }

        if (!Directory.Exists(fullPath))
        {
            return Task.FromResult(File.Exists(fullPath)
                ? ToolResult.Failure(ToolErrorCode.InvalidArguments, "目标是文件，不是目录")
                : ToolResult.Failure(ToolErrorCode.NotFound, "目录不存在"));
        }

        var recursive = ToolArgs.Boolean(arguments, "recursive");
        var entries = new List<object>();
        var truncated = false;

        foreach (var entry in Enumerate(Directory.EnumerateFileSystemEntries(fullPath), context, recursive))
        {
            if (entries.Count >= EntryLimit)
            {
                truncated = true;
                break;
            }

            entries.Add(entry);
        }

        var content = JsonSerializer.Serialize(entries);
        var metadata = new Dictionary<string, string> { ["count"] = entries.Count.ToString() };
        if (truncated)
        {
            metadata["truncated"] = "true";
        }

        return Task.FromResult(ToolResult.Success(content, Encoding.UTF8.GetByteCount(content), null, metadata));
    }

    private static IEnumerable<object> Enumerate(
        IEnumerable<string> paths,
        ToolContext context,
        bool recursive)
    {
        foreach (var path in paths)
        {
            var isDirectory = Directory.Exists(path);
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);

            yield return new
            {
                path = Path.GetRelativePath(context.WorkspaceRoot, path).Replace('\\', '/'),
                type = isDirectory ? "directory" : "file",
                size = isDirectory ? 0 : ((FileInfo)info).Length
            };

            if (!recursive || !isDirectory || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            foreach (var nested in Enumerate(Directory.EnumerateFileSystemEntries(path), context, recursive: true))
            {
                yield return nested;
            }
        }
    }
}

public sealed class SearchTextTool : FileToolBase
{
    private const long MaxFileBytes = 1024 * 1024;
    private static readonly string[] SkippedDirectories = [".git", "bin", "obj", "node_modules"];

    public override string Name => "search_text";

    public override string Description => "在工作区内按字面量搜索文本，可限定文件名 glob；返回 路径:行号: 内容。";

    public override ToolRisk Risk => ToolRisk.ReadOnly;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "minLength": 1 },
            "glob": { "type": "string" },
            "caseSensitive": { "type": "boolean" },
            "maxResults": { "type": "integer", "minimum": 1, "maximum": 500 }
          },
          "required": ["query"],
          "additionalProperties": false
        }
        """;

    protected override async Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var query = ToolArgs.String(arguments, "query");
        var glob = ToolArgs.OptionalString(arguments, "glob");
        var caseSensitive = ToolArgs.Boolean(arguments, "caseSensitive");
        var maxResults = ToolArgs.Integer(arguments, "maxResults", 50);
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var results = new List<string>();
        var truncated = false;

        foreach (var file in EnumerateFiles(Path.GetFullPath(context.WorkspaceRoot)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (glob is not null
                && !System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    glob,
                    Path.GetFileName(file),
                    ignoreCase: !caseSensitive))
            {
                continue;
            }

            var info = new FileInfo(file);
            if (info.Length > MaxFileBytes)
            {
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                continue;
            }

            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index].TrimEnd('\r');
                var position = line.IndexOf(query, comparison);
                if (position < 0)
                {
                    continue;
                }

                if (results.Count >= maxResults)
                {
                    truncated = true;
                    break;
                }

                var relative = Path.GetRelativePath(context.WorkspaceRoot, file).Replace('\\', '/');
                results.Add($"{relative}:{index + 1}: {line.Trim()}");
            }

            if (truncated)
            {
                break;
            }
        }

        var content = results.Count == 0 ? "未找到匹配内容" : string.Join('\n', results);
        var metadata = new Dictionary<string, string> { ["matches"] = results.Count.ToString() };
        if (truncated)
        {
            metadata["truncated"] = "true";
        }

        return ToolResult.Success(content, Encoding.UTF8.GetByteCount(content), null, metadata);
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (new DirectoryInfo(child).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                pending.Push(child);
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                yield return file;
            }
        }
    }
}

public sealed class CreateFileTool : FileToolBase
{
    public override string Name => "create_file";

    public override string Description => "在工作区内新建文本文件；目标已存在时失败，不会覆盖。";

    public override ToolRisk Risk => ToolRisk.Write;

    public override bool RequiresApproval => false;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "minLength": 1 },
            "content": { "type": "string" }
          },
          "required": ["path", "content"],
          "additionalProperties": false
        }
        """;

    public override ApprovalIntent? DescribeIntent(ToolContext context, JsonElement arguments)
    {
        return new ApprovalIntent("create", ResolveForIntent(context, arguments));
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(context, arguments, "path", out var fullPath, out var failure))
        {
            return failure;
        }

        if (File.Exists(fullPath))
        {
            return ToolResult.Failure(ToolErrorCode.AlreadyExists, "文件已存在，请改用 write_file");
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var content = ToolArgs.String(arguments, "content");
        if (Encoding.UTF8.GetByteCount(content) > context.MaxFileBytes)
        {
            return ToolResult.Failure(
                ToolErrorCode.TooLarge,
                $"内容超过单文件上限 {context.MaxFileBytes} 字节");
        }

        await CreateFileAtomicAsync(fullPath, Utf8NoBom.GetBytes(content), cancellationToken)
            .ConfigureAwait(false);

        return ToolResult.Success(null, Encoding.UTF8.GetByteCount(content));
    }

    internal static string ResolveForIntent(ToolContext context, JsonElement arguments)
    {
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot);
        var raw = ToolArgs.String(arguments, "path");
        return resolver.TryResolve(raw, out var fullPath, out _, out _) ? fullPath : raw;
    }
}

public sealed class WriteFileTool : FileToolBase
{
    public override string Name => "write_file";

    public override string Description => "写入工作区内文本文件，支持覆盖或追加；父目录不存在时会创建。";

    public override ToolRisk Risk => ToolRisk.Write;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "minLength": 1 },
            "content": { "type": "string" },
            "mode": { "type": "string", "enum": ["overwrite", "append"] }
          },
          "required": ["path", "content"],
          "additionalProperties": false
        }
        """;

    public override ApprovalIntent? DescribeIntent(ToolContext context, JsonElement arguments)
    {
        var path = CreateFileTool.ResolveForIntent(context, arguments);
        var mode = ToolArgs.OptionalString(arguments, "mode") ?? "overwrite";
        var operation = mode == "append" ? "append" : (File.Exists(path) ? "overwrite" : "create");
        return new ApprovalIntent(operation, path);
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(context, arguments, "path", out var fullPath, out var failure))
        {
            return failure;
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var content = ToolArgs.String(arguments, "content");
        if (Encoding.UTF8.GetByteCount(content) > context.MaxFileBytes)
        {
            return ToolResult.Failure(
                ToolErrorCode.TooLarge,
                $"内容超过单文件上限 {context.MaxFileBytes} 字节");
        }

        var append = ToolArgs.OptionalString(arguments, "mode") == "append";

        if (append)
        {
            await AppendFileAtomicAsync(fullPath, content, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await WriteFileAtomicAsync(fullPath, content, cancellationToken).ConfigureAwait(false);
        }

        return ToolResult.Success(null, Encoding.UTF8.GetByteCount(content));
    }
}

public sealed class EditFileTool : FileToolBase
{
    private const long MaxFileBytes = 1024 * 1024;

    public override string Name => "edit_file";

    public override string Description => "按精确文本替换编辑工作区文件；默认要求匹配唯一，可用 replaceAll 替换全部。";

    public override ToolRisk Risk => ToolRisk.Write;

    public override string ParametersSchema =>
        """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "minLength": 1 },
            "oldText": { "type": "string", "minLength": 1 },
            "newText": { "type": "string" },
            "replaceAll": { "type": "boolean" }
          },
          "required": ["path", "oldText", "newText"],
          "additionalProperties": false
        }
        """;

    public override ApprovalIntent? DescribeIntent(ToolContext context, JsonElement arguments)
    {
        return new ApprovalIntent("edit", CreateFileTool.ResolveForIntent(context, arguments));
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(
        ToolContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(context, arguments, "path", out var fullPath, out var failure))
        {
            return failure;
        }

        if (!File.Exists(fullPath))
        {
            return ToolResult.Failure(ToolErrorCode.NotFound, "文件不存在");
        }

        if (new FileInfo(fullPath).Length > context.MaxFileBytes)
        {
            return ToolResult.Failure(ToolErrorCode.TooLarge, "文件超过可编辑上限");
        }

        var oldText = ToolArgs.String(arguments, "oldText");
        var newText = ToolArgs.String(arguments, "newText");
        var replaceAll = ToolArgs.Boolean(arguments, "replaceAll");
        var text = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);

        var occurrences = CountOccurrences(text, oldText);
        if (occurrences == 0)
        {
            return ToolResult.Failure(ToolErrorCode.Conflict, "未找到要替换的文本");
        }

        if (occurrences > 1 && !replaceAll)
        {
            return ToolResult.Failure(
                ToolErrorCode.Conflict,
                $"匹配到 {occurrences} 处，请提供更精确的上下文或开启 replaceAll");
        }

        var index = text.IndexOf(oldText, StringComparison.Ordinal);
        var updated = replaceAll
            ? text.Replace(oldText, newText, StringComparison.Ordinal)
            : string.Concat(text.AsSpan(0, index), newText, text.AsSpan(index + oldText.Length));

        if (Encoding.UTF8.GetByteCount(updated) > context.MaxFileBytes)
        {
            return ToolResult.Failure(ToolErrorCode.TooLarge, "编辑后文件超过上限");
        }

        await WriteFileAtomicAsync(fullPath, updated, cancellationToken).ConfigureAwait(false);

        return ToolResult.Success(
            null,
            Encoding.UTF8.GetByteCount(updated),
            null,
            new Dictionary<string, string> { ["replacements"] = occurrences.ToString() });
    }

    private static int CountOccurrences(string text, string target)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(target, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += target.Length;
        }

        return count;
    }
}
