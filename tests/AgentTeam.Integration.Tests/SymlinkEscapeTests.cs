using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// S1a 路径逃逸：符号链接与相对父级路径必须按真实目标判定。
/// 覆盖工作区内链接放行、中间目录链接、叶子链接、悬空链接、相对 `..`、链接循环与平台大小写规则。
/// </summary>
public sealed class SymlinkEscapeTests : IDisposable
{
    private readonly string _base;
    private readonly string _workspace;

    public SymlinkEscapeTests()
    {
        _base = Path.Combine(Path.GetTempPath(), "agentteam-symlink-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_base, "ws");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_base, "outside", "sub"));

        File.WriteAllText(Path.Combine(_base, "outside", "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(_base, "outside", "sub", "deep.txt"), "deep");
    }

    [Fact]
    public async Task Link_inside_workspace_is_allowed_for_read_write_and_list()
    {
        Directory.CreateDirectory(Path.Combine(_workspace, "real"));
        File.WriteAllText(Path.Combine(_workspace, "real", "a.txt"), "inside");

        if (!TryDirectoryLink(Path.Combine(_workspace, "alias"), Path.Combine(_workspace, "real")))
        {
            return;
        }

        var read = await RunAsync("read_file", new { path = "alias/a.txt" });
        var write = await RunAsync("write_file", new { path = "alias/b.txt", content = "via-link" });
        var list = await RunAsync("list_directory", new { path = "alias" });

        Assert.True(read.Ok, read.ErrorMessage);
        Assert.Equal("inside", read.Content);
        Assert.True(write.Ok, write.ErrorMessage);
        Assert.Equal("via-link", await File.ReadAllTextAsync(Path.Combine(_workspace, "real", "b.txt")));
        Assert.True(list.Ok, list.ErrorMessage);
        Assert.Contains("a.txt", list.Content);
        Assert.Contains("b.txt", list.Content);
    }

    [Fact]
    public async Task Intermediate_directory_link_escaping_is_denied_for_read_write_and_list()
    {
        if (!TryDirectoryLink(Path.Combine(_workspace, "out"), Outside()))
        {
            return;
        }

        // 链接目标里已有真实子目录：只解析“首个已存在祖先”的旧实现会漏判。
        var read = await RunAsync("read_file", new { path = "out/sub/deep.txt" });
        var write = await RunAsync("write_file", new { path = "out/sub/new.txt", content = "escaped" });
        var list = await RunAsync("list_directory", new { path = "out/sub" });

        Assert.Equal(ToolErrorCode.PathEscape, read.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, write.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, list.ErrorCode);
        Assert.False(File.Exists(Path.Combine(Outside(), "sub", "new.txt")));
    }

    [Fact]
    public async Task Leaf_symlink_escaping_is_denied_for_read_and_write()
    {
        if (!TryFileLink(Path.Combine(_workspace, "leaf.txt"), Path.Combine(Outside(), "secret.txt")))
        {
            return;
        }

        var read = await RunAsync("read_file", new { path = "leaf.txt" });
        var write = await RunAsync("write_file", new { path = "leaf.txt", content = "hacked" });

        Assert.Equal(ToolErrorCode.PathEscape, read.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, write.ErrorCode);
        Assert.Equal("secret", await File.ReadAllTextAsync(Path.Combine(Outside(), "secret.txt")));
    }

    [Fact]
    public async Task Dangling_links_escaping_are_denied_for_read_and_write()
    {
        var missingDirectory = Path.Combine(Outside(), "not-yet");
        var createdFile = Path.Combine(Outside(), "created.txt");

        if (!TryDirectoryLink(Path.Combine(_workspace, "dangling-dir"), missingDirectory)
            || !TryFileLink(Path.Combine(_workspace, "dangling-file.txt"), createdFile))
        {
            return;
        }

        var read = await RunAsync("read_file", new { path = "dangling-dir/missing.txt" });
        var writeDirectory = await RunAsync("write_file", new { path = "dangling-dir/new.txt", content = "x" });
        var writeFile = await RunAsync("write_file", new { path = "dangling-file.txt", content = "y" });

        Assert.Equal(ToolErrorCode.PathEscape, read.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, writeDirectory.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, writeFile.ErrorCode);
        Assert.False(Directory.Exists(missingDirectory));
        Assert.False(File.Exists(createdFile));
    }

    [Fact]
    public async Task Relative_parent_segments_are_resolved_and_denied()
    {
        Directory.CreateDirectory(Path.Combine(_workspace, "sub"));

        var readSimple = await RunAsync("read_file", new { path = "../outside/secret.txt" });
        var readNested = await RunAsync("read_file", new { path = "sub/../../outside/secret.txt" });
        var writeSimple = await RunAsync("write_file", new { path = "../outside/x.txt", content = "x" });
        var writeNested = await RunAsync("write_file", new { path = "sub/../../outside/y.txt", content = "y" });

        Assert.Equal(ToolErrorCode.PathEscape, readSimple.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, readNested.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, writeSimple.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, writeNested.ErrorCode);
        Assert.False(File.Exists(Path.Combine(Outside(), "x.txt")));
        Assert.False(File.Exists(Path.Combine(Outside(), "y.txt")));
    }

    [Fact]
    public async Task Symlink_loop_returns_path_escape()
    {
        var loopA = Path.Combine(_workspace, "loopA");
        var loopB = Path.Combine(_workspace, "loopB");

        if (!TryDirectoryLink(loopA, loopB) || !TryDirectoryLink(loopB, loopA))
        {
            return;
        }

        var read = await RunAsync("read_file", new { path = "loopA/secret.txt" });
        var write = await RunAsync("write_file", new { path = "loopA/x.txt", content = "x" });

        Assert.Equal(ToolErrorCode.PathEscape, read.ErrorCode);
        Assert.Equal(ToolErrorCode.PathEscape, write.ErrorCode);
    }

    [Fact]
    public void Allowlist_matches_only_the_real_target()
    {
        var allowed = Path.Combine(_base, "allowed");
        Directory.CreateDirectory(allowed);
        File.WriteAllText(Path.Combine(allowed, "readable.txt"), "readable");

        if (!TryDirectoryLink(Path.Combine(allowed, "escape"), Outside()))
        {
            return;
        }

        var insideAllowlist = new ReadBoundary(
            _workspace,
            new ReadPolicySnapshot(ReadAccessMode.Allowlist, [allowed]));

        // 字面路径在清单内、真实目标在清单外：拒绝。
        Assert.False(insideAllowlist.TryResolve(
            Path.Combine(allowed, "escape", "secret.txt"),
            out _,
            out var error,
            out _,
            out _));
        Assert.Equal(ToolErrorCode.PathEscape, error);

        // 清单项自身是链接时，按最终目标入库；用真实目标访问才命中。
        var linkedEntry = new ReadBoundary(
            _workspace,
            new ReadPolicySnapshot(ReadAccessMode.Allowlist, [Path.Combine(allowed, "escape")]));

        var target = Path.Combine(Outside(), "secret.txt");
        Assert.True(linkedEntry.TryResolve(target, out var resolved, out _, out _, out var outside));
        Assert.Equal(Path.GetFullPath(target), resolved);
        Assert.NotNull(outside);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(Outside())),
            outside!.MatchedDirectory);
    }

    [Fact]
    public async Task Case_sensitivity_follows_platform()
    {
        File.WriteAllText(Path.Combine(_workspace, "case.txt"), "case");
        var upper = Path.Combine(_workspace.ToUpperInvariant(), "CASE.TXT");

        var result = await RunAsync("read_file", new { path = upper });

        if (OperatingSystem.IsWindows())
        {
            Assert.True(result.Ok, result.ErrorMessage);
            Assert.Equal("case", result.Content);
        }
        else
        {
            Assert.Equal(ToolErrorCode.PathEscape, result.ErrorCode);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_base))
            {
                Directory.Delete(_base, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果。
        }
    }

    private static bool TryDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // 无创建链接权限的环境软跳过该用例。
            return false;
        }
    }

    private static bool TryFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private string Outside() => Path.Combine(_base, "outside");

    private async Task<ToolResult> RunAsync(string toolName, object arguments)
    {
        var context = new ToolContext(
            _workspace,
            "run-s1a",
            ReadBoundary: new ReadBoundary(_workspace, ReadPolicySnapshot.Default));
        var tool = ToolRegistry.CreateDefault().Find(toolName)
            ?? throw new InvalidOperationException($"工具不存在：{toolName}");

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        return await tool.ExecuteAsync(context, document.RootElement);
    }
}
