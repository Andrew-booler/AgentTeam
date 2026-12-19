namespace AgentTeam.Tools;

/// <summary>
/// 工作区路径约束：只接受相对路径；逐级解析每个路径分量（中间目录链接、叶子链接、悬空链接、
/// 相对分量 <c>..</c>）的真实目标，目标仍须位于工作区内。
/// 越界、符号链接循环或解析失败一律返回 <see cref="ToolErrorCode.PathEscape"/>。
/// 路径比较跟随平台：Windows 不区分大小写，其他平台区分大小写。
/// </summary>
public sealed class WorkspacePathResolver
{
    private const int MaxLinkHops = 40;

    private static readonly char[] Separators = Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
        ? [Path.DirectorySeparatorChar]
        : [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private readonly string _root;

    public WorkspacePathResolver(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("工作区根目录不能为空", nameof(workspaceRoot));
        }

        _root = ResolveRoot(workspaceRoot);
    }

    public string Root => _root;

    /// <summary>平台相关的路径比较规则。</summary>
    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public bool TryResolve(string relativePath, out string fullPath, out ToolErrorCode error, out string message)
    {
        fullPath = string.Empty;
        error = default;
        message = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = ToolErrorCode.InvalidArguments;
            message = "路径不能为空";
            return false;
        }

        if (Path.IsPathRooted(relativePath))
        {
            error = ToolErrorCode.PathEscape;
            message = "只接受工作区内的相对路径";
            return false;
        }

        if (!TryResolveRealPath(Path.Combine(_root, relativePath), out var resolved, out message))
        {
            error = ToolErrorCode.PathEscape;
            return false;
        }

        if (!IsInside(_root, resolved))
        {
            error = ToolErrorCode.PathEscape;
            message = "路径越出工作区";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    /// <summary>把任意路径逐级解析为真实目标（悬空链接按其指向解析）；失败表示越界、循环或无法解析。</summary>
    public static bool TryResolveRealPath(string path, out string resolved)
        => TryResolveRealPath(path, out resolved, out _);

    /// <summary>把任意路径逐级解析为真实目标；失败时给出可审计的原因。</summary>
    internal static bool TryResolveRealPath(string path, out string resolved, out string message)
    {
        resolved = string.Empty;
        message = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            message = "路径不能为空";
            return false;
        }

        try
        {
            var absolute = Path.IsPathRooted(path) ? path : Path.GetFullPath(path);
            var pathRoot = Path.GetPathRoot(absolute);
            if (string.IsNullOrEmpty(pathRoot))
            {
                message = "无法解析路径根";
                return false;
            }

            var pending = new Queue<string>(Split(absolute[pathRoot.Length..]));
            var current = Path.EndsInDirectorySeparator(pathRoot)
                ? pathRoot
                : pathRoot + Path.DirectorySeparatorChar;
            var hops = 0;

            while (pending.Count > 0)
            {
                var segment = pending.Dequeue();

                if (segment.Length == 0 || segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
                    if (string.IsNullOrEmpty(parent))
                    {
                        message = "相对路径越出文件系统根";
                        return false;
                    }

                    current = parent;
                    continue;
                }

                var candidate = Path.Combine(current, segment);
                var probe = ProbeLink(candidate, out var target, out var probeMessage);

                if (probe == LinkProbe.Failed)
                {
                    message = probeMessage;
                    return false;
                }

                if (probe == LinkProbe.NotLink)
                {
                    current = candidate;
                    continue;
                }

                if (++hops > MaxLinkHops)
                {
                    message = "符号链接层级超过上限，疑似循环";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(target))
                {
                    message = "符号链接目标为空，无法解析";
                    return false;
                }

                var parentPath = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(parentPath))
                {
                    message = "无法定位符号链接所在目录";
                    return false;
                }

                var targetPath = Path.GetFullPath(
                    Path.IsPathRooted(target) ? target : Path.Combine(parentPath, target));
                var targetRoot = Path.GetPathRoot(targetPath);
                if (string.IsNullOrEmpty(targetRoot))
                {
                    message = "无法解析符号链接目标";
                    return false;
                }

                // 链接目标本身也可能包含链接：把目标分量放回队首，从目标根重新逐级解析。
                var replay = new Queue<string>(Split(targetPath[targetRoot.Length..]));
                foreach (var remaining in pending)
                {
                    replay.Enqueue(remaining);
                }

                pending = replay;
                current = Path.EndsInDirectorySeparator(targetRoot)
                    ? targetRoot
                    : targetRoot + Path.DirectorySeparatorChar;
            }

            resolved = current;
            return true;
        }
        catch (ArgumentException exception)
        {
            message = $"路径不合法：{exception.Message}";
            return false;
        }
        catch (IOException exception)
        {
            message = $"路径解析失败：{exception.Message}";
            return false;
        }
        catch (UnauthorizedAccessException exception)
        {
            message = $"路径解析失败：{exception.Message}";
            return false;
        }
    }

    /// <summary>工作区根自身也解析到真实目标，避免根目录是链接时比较基准漂移。</summary>
    internal static string ResolveRoot(string workspaceRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        return TryResolveRealPath(full, out var resolved, out _)
            ? Path.TrimEndingDirectorySeparator(resolved)
            : full;
    }

    internal static bool IsInside(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        return path.Equals(normalizedRoot, PathComparison)
            || path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, PathComparison);
    }

    private static string[] Split(string path) => path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>用 lstat 语义读取链接目标：悬空链接同样返回目标，普通缺失路径返回 null。</summary>
    private static LinkProbe ProbeLink(string path, out string? target, out string message)
    {
        target = null;
        message = string.Empty;

        try
        {
            target = new FileInfo(path).LinkTarget;
            return target is null ? LinkProbe.NotLink : LinkProbe.Link;
        }
        catch (IOException exception)
        {
            message = $"无法解析符号链接：{exception.Message}";
            return LinkProbe.Failed;
        }
        catch (UnauthorizedAccessException exception)
        {
            message = $"无法解析符号链接：{exception.Message}";
            return LinkProbe.Failed;
        }
    }

    private enum LinkProbe
    {
        NotLink,
        Link,
        Failed
    }
}
