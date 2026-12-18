namespace AgentTeam.Tools;

/// <summary>
/// 工作区路径约束：只接受相对路径，规范化后必须落在工作区内；
/// 已存在的路径会解析符号链接最终目标，指向工作区外即判定逃逸。
/// </summary>
public sealed class WorkspacePathResolver
{
    private readonly string _root;

    public WorkspacePathResolver(string workspaceRoot)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
    }

    public string Root => _root;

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

        var combined = Path.GetFullPath(Path.Combine(_root, relativePath));

        if (!IsInside(_root, combined))
        {
            error = ToolErrorCode.PathEscape;
            message = "路径越出工作区";
            return false;
        }

        if (!TryResolveExistingAncestor(combined, out var resolvedAncestor)
            || !IsInside(_root, resolvedAncestor))
        {
            error = ToolErrorCode.PathEscape;
            message = "路径通过符号链接指向工作区外";
            return false;
        }

        fullPath = combined;
        return true;
    }

    /// <summary>从目标向上找到第一个已存在的节点并解析其最终目标；用于识别“中间目录是链接”的逃逸。</summary>
    public static bool TryResolveFinalTarget(string path, out string resolved)
        => TryResolveExistingAncestor(path, out resolved);

    /// <summary>从目标向上找到第一个已存在的节点并解析其最终目标；用于识别“中间目录是链接”的逃逸。</summary>
    private static bool TryResolveExistingAncestor(string path, out string resolved)
    {
        resolved = path;
        var probe = path;

        while (!File.Exists(probe) && !Directory.Exists(probe))
        {
            var parent = Path.GetDirectoryName(probe);
            if (parent is null)
            {
                return true;
            }

            probe = parent;
        }

        try
        {
            FileSystemInfo info = Directory.Exists(probe) ? new DirectoryInfo(probe) : new FileInfo(probe);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                resolved = Path.GetFullPath(target.FullName);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
