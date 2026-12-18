using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Tools;

public enum ToolErrorCode
{
    InvalidArguments,
    PathEscape,
    NotFound,
    AlreadyExists,
    Conflict,
    TooLarge,
    LimitExceeded,
    Unsupported,
    IoError
}

/// <summary>工具结果：成功给出内容或 artifact 引用，失败给出可判定的错误码。</summary>
public sealed record ToolResult(
    bool Ok,
    string? Content = null,
    ToolErrorCode? ErrorCode = null,
    string? ErrorMessage = null,
    string? ArtifactRef = null,
    long Bytes = 0,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static ToolResult Success(
        string? content = null,
        long bytes = 0,
        string? artifactRef = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ToolResult(true, content, null, null, artifactRef, bytes, metadata);
    }

    public static ToolResult Failure(ToolErrorCode code, string message)
    {
        return new ToolResult(false, null, code, message, null, 0, null);
    }
}

/// <summary>工具执行上下文：工作区根、所属运行、artifact 落盘、内联输出上限与读取边界。</summary>
public sealed record ToolContext(
    string WorkspaceRoot,
    string RunId,
    IArtifactStore? Artifacts = null,
    int MaxInlineBytes = 8 * 1024,
    long MaxFileBytes = 2 * 1024 * 1024,
    ReadBoundary? ReadBoundary = null,
    IOutsideReadSink? OutsideReadSink = null);

/// <summary>写操作的审批范围：操作类型 + 解析后的绝对路径，供豁免与熔断按同一键匹配。</summary>
public sealed record ApprovalIntent(string Operation, string PathScope);

/// <summary>可由模型调用的工具；schema 用于参数校验，intent 用于审批范围。</summary>
public interface IAgentTool
{
    string Name { get; }

    string Description { get; }

    ToolRisk Risk { get; }

    /// <summary>是否需要审批；create_file 这类“只新建不覆盖”的写入默认自动执行，仅留痕。</summary>
    bool RequiresApproval { get; }

    string ParametersSchema { get; }

    /// <summary>只读工具返回 null；写工具必须给出审批范围。</summary>
    ApprovalIntent? DescribeIntent(ToolContext context, JsonElement arguments);

    Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken cancellationToken = default);
}

public sealed class ToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools;

    public ToolRegistry(IEnumerable<IAgentTool> tools)
    {
        _tools = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<IAgentTool> All => _tools.Values.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public IAgentTool? Find(string name)
    {
        return _tools.GetValueOrDefault(name);
    }

    public static ToolRegistry CreateDefault()
    {
        return new ToolRegistry(new IAgentTool[]
        {
            new ReadFileTool(),
            new ListDirectoryTool(),
            new SearchTextTool(),
            new CreateFileTool(),
            new WriteFileTool(),
            new EditFileTool()
        });
    }
}
