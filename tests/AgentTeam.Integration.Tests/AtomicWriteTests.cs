using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;

namespace AgentTeam.Integration.Tests;

/// <summary>
/// 写入原子性：同目录临时文件 + 替换；成功不留临时文件，替换失败保留原文件/原目标并清理临时文件。
/// </summary>
public sealed class AtomicWriteTests : IDisposable
{
    private readonly string _root;
    private readonly ToolRegistry _registry = ToolRegistry.CreateDefault();

    public AtomicWriteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "agentteam-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task CreateFile_WritesContent_WithoutLeavingTempFiles()
    {
        var result = await RunAsync("create_file", new { path = "nested/new.txt", content = "hello" });

        Assert.True(result.Ok, result.ErrorMessage);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_root, "nested", "new.txt")));
        AssertNoTempFiles();
    }

    [Fact]
    public async Task WriteFile_Overwrite_And_Append_Work_WithoutTempFiles()
    {
        var overwrite = await RunAsync("write_file", new { path = "w.txt", content = "one" });
        var append = await RunAsync("write_file", new { path = "w.txt", content = "two", mode = "append" });
        var edit = await RunAsync(
            "edit_file",
            new { path = "w.txt", oldText = "onetwo", newText = "three" });

        Assert.True(overwrite.Ok, overwrite.ErrorMessage);
        Assert.True(append.Ok, append.ErrorMessage);
        Assert.True(edit.Ok, edit.ErrorMessage);
        Assert.Equal("three", await File.ReadAllTextAsync(Path.Combine(_root, "w.txt")));
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Append_PreservesExistingBytes_BeforeAppendingUtf8()
    {
        var path = Path.Combine(_root, "bytes.txt");
        byte[] original = [0xEF, 0xBB, 0xBF, (byte)'A'];
        await File.WriteAllBytesAsync(path, original);

        var result = await RunAsync("write_file", new { path = "bytes.txt", content = "B", mode = "append" });

        Assert.True(result.Ok, result.ErrorMessage);
        var actual = await File.ReadAllBytesAsync(path);
        Assert.Equal(original.Concat(Encoding.UTF8.GetBytes("B")).ToArray(), actual);
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Atomic_overwrite_preserves_unix_file_mode()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows 走 File.Replace 保留目标 ACL，Unix 文件模式不适用。
            return;
        }

        var path = Path.Combine(_root, "mode.txt");
        await File.WriteAllTextAsync(path, "old");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var result = await RunAsync("write_file", new { path = "mode.txt", content = "new" });

        Assert.True(result.Ok, result.ErrorMessage);
        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Failed_replace_keeps_target_and_cleans_temp_file()
    {
        // 目标是目录：替换必然失败，用来验证失败路径不留下临时文件、也不破坏目标。
        Directory.CreateDirectory(Path.Combine(_root, "blocked"));

        var write = await RunAsync("write_file", new { path = "blocked", content = "x" });
        var create = await RunAsync("create_file", new { path = "blocked", content = "y" });

        Assert.False(write.Ok);
        Assert.Equal(ToolErrorCode.IoError, write.ErrorCode);
        Assert.False(create.Ok);
        Assert.Equal(ToolErrorCode.IoError, create.ErrorCode);
        Assert.True(Directory.Exists(Path.Combine(_root, "blocked")));
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Failed_write_in_read_only_directory_keeps_original_content()
    {
        if (OperatingSystem.IsWindows())
        {
            // 只读目录在 Windows 上不阻止创建文件，改用目录 ACL 才可控；本用例只覆盖 Unix。
            return;
        }

        var directory = Path.Combine(_root, "readonly");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "a.txt");
        await File.WriteAllTextAsync(path, "original");

        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // 以 root 运行时只读位不生效，无法制造写入失败；此时不把用例伪装成通过，直接跳过断言。
            var probe = Path.Combine(directory, ".probe");
            try
            {
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                // 只读目录生效，继续验证失败路径。
            }

            var result = await RunAsync("write_file", new { path = "readonly/a.txt", content = "changed" });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IoError, result.ErrorCode);
            Assert.Equal("original", await File.ReadAllTextAsync(path));
            AssertNoTempFiles();
        }
        finally
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果。
        }
    }

    private void AssertNoTempFiles()
    {
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    private async Task<ToolResult> RunAsync(string toolName, object arguments)
    {
        var tool = _registry.Find(toolName)
            ?? throw new InvalidOperationException($"工具不存在：{toolName}");

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        return await tool.ExecuteAsync(new ToolContext(_root, "run-atomic"), document.RootElement);
    }
}
