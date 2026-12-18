using System.Text;
using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Tools;
using Xunit;

namespace AgentTeam.Integration.Tests;

public sealed class FileToolTests : IDisposable
{
    private readonly string _root;
    private readonly ToolContext _context;
    private readonly ToolRegistry _registry = ToolRegistry.CreateDefault();

    public FileToolTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "agentteam-tools", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _context = new ToolContext(_root, "run-1");
    }

    [Fact]
    public async Task ReadFile_ReturnsContent_AndMissingIsNotFound()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "hello\nworld");

        var found = await RunAsync("read_file", new { path = "a.txt" });
        var missing = await RunAsync("read_file", new { path = "missing.txt" });

        Assert.True(found.Ok);
        Assert.Equal("hello\nworld", found.Content);
        Assert.False(missing.Ok);
        Assert.Equal(ToolErrorCode.NotFound, missing.ErrorCode);
    }

    [Fact]
    public async Task ReadFile_AllowsAbsoluteInsideWorkspace_AndRejectsOutsideByDefault()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "x");
        var outside = Path.Combine(
            Path.GetTempPath(),
            "agentteam-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(outside, "outside");

        try
        {
            var escape = await RunAsync("read_file", new { path = "../outside.txt" });
            var absoluteInside = await RunAsync("read_file", new { path = Path.Combine(_root, "a.txt") });
            var absoluteOutside = await RunAsync("read_file", new { path = outside });

            Assert.Equal(ToolErrorCode.PathEscape, escape.ErrorCode);
            Assert.True(absoluteInside.Ok);
            Assert.Equal(ToolErrorCode.PathEscape, absoluteOutside.ErrorCode);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task ReadFile_BinaryIsRejected()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "bin.dat"), [1, 0, 2, 0]);

        var result = await RunAsync("read_file", new { path = "bin.dat" });

        Assert.Equal(ToolErrorCode.Unsupported, result.ErrorCode);
    }

    [Fact]
    public async Task CreateFile_CreatesNestedPath_AndRefusesOverwrite()
    {
        var created = await RunAsync("create_file", new { path = "nested/dir/a.txt", content = "hi" });
        var again = await RunAsync("create_file", new { path = "nested/dir/a.txt", content = "hi" });

        Assert.True(created.Ok);
        Assert.Equal("hi", await File.ReadAllTextAsync(Path.Combine(_root, "nested", "dir", "a.txt")));
        Assert.Equal(ToolErrorCode.AlreadyExists, again.ErrorCode);
    }

    [Fact]
    public async Task WriteFile_SupportsOverwriteAndAppend()
    {
        var overwrite = await RunAsync("write_file", new { path = "w.txt", content = "one" });
        var append = await RunAsync("write_file", new { path = "w.txt", content = "two", mode = "append" });

        Assert.True(overwrite.Ok);
        Assert.True(append.Ok);
        Assert.Equal("onetwo", await File.ReadAllTextAsync(Path.Combine(_root, "w.txt")));
    }

    [Fact]
    public async Task EditFile_RequiresUniqueMatch_UnlessReplaceAll()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "e.txt"), "alpha alpha");

        var conflict = await RunAsync("edit_file", new { path = "e.txt", oldText = "alpha", newText = "beta" });
        var all = await RunAsync("edit_file", new { path = "e.txt", oldText = "alpha", newText = "beta", replaceAll = true });

        Assert.Equal(ToolErrorCode.Conflict, conflict.ErrorCode);
        Assert.True(all.Ok);
        Assert.Equal("beta beta", await File.ReadAllTextAsync(Path.Combine(_root, "e.txt")));
    }

    [Fact]
    public async Task ListDirectory_SupportsRecursive()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "a");
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "b.txt"), "bb");

        var flat = await RunAsync("list_directory", new { path = "." });
        var recursive = await RunAsync("list_directory", new { path = ".", recursive = true });

        Assert.True(flat.Ok);
        Assert.Contains("a.txt", flat.Content);
        Assert.DoesNotContain("sub/b.txt", flat.Content);
        Assert.Contains("sub/b.txt", recursive.Content);
    }

    [Fact]
    public async Task SearchText_FindsMatches_AndSkipsGitDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".git", "secret.txt"), "Needle");
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "app.cs"), "// needle here");

        var result = await RunAsync("search_text", new { query = "needle" });

        Assert.True(result.Ok);
        Assert.Contains("src/app.cs:1:", result.Content);
        Assert.DoesNotContain(".git", result.Content);
    }

    [Fact]
    public async Task InvalidArguments_AreRejectedBySchema()
    {
        var missingRequired = await RunAsync("create_file", new { path = "a.txt" });
        var unknownProperty = await RunAsync("create_file", new { path = "a.txt", content = "x", extra = 1 });
        var wrongType = await RunAsync("list_directory", new { recursive = "yes" });

        Assert.Equal(ToolErrorCode.InvalidArguments, missingRequired.ErrorCode);
        Assert.Equal(ToolErrorCode.InvalidArguments, unknownProperty.ErrorCode);
        Assert.Equal(ToolErrorCode.InvalidArguments, wrongType.ErrorCode);
    }

    [Fact]
    public async Task LargeOutput_IsSavedAsArtifact()
    {
        var artifacts = new FakeArtifactStore();
        var context = _context with { Artifacts = artifacts, MaxInlineBytes = 32 };
        await File.WriteAllBytesAsync(
            Path.Combine(_root, "big.txt"),
            Encoding.ASCII.GetBytes(new string('x', 256)));

        using var document = JsonDocument.Parse("""{"path":"big.txt"}""");
        var result = await Tool("read_file").ExecuteAsync(context, document.RootElement);

        Assert.True(result.Ok);
        Assert.Equal("artifact-1", result.ArtifactRef);
        Assert.Equal("true", result.Metadata!["truncated"]);
        var saved = Assert.Single(artifacts.Saved);
        Assert.Equal(256, saved.Content.Length);
    }

    [Fact]
    public async Task SymlinkPointingOutsideWorkspace_IsRejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), "agentteam-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(_root, "link");

        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        var result = await RunAsync("read_file", new { path = "link/secret.txt" });

        Assert.Equal(ToolErrorCode.PathEscape, result.ErrorCode);
    }

    [Fact]
    public void WriteTools_ExposeApprovalIntent()
    {
        using var document = JsonDocument.Parse("""{"path":"a.txt","content":"x"}""");
        var intent = Tool("write_file").DescribeIntent(_context, document.RootElement);

        Assert.NotNull(intent);
        Assert.Equal("create", intent.Operation);
        Assert.EndsWith("a.txt", intent.PathScope);
        Assert.Equal(ToolRisk.Write, Tool("write_file").Risk);
        Assert.Equal(ToolRisk.ReadOnly, Tool("read_file").Risk);
        Assert.Null(Tool("read_file").DescribeIntent(_context, document.RootElement));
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

    private IAgentTool Tool(string name)
    {
        return _registry.Find(name) ?? throw new InvalidOperationException($"工具不存在：{name}");
    }

    private async Task<ToolResult> RunAsync(string toolName, object arguments)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        return await Tool(toolName).ExecuteAsync(_context, document.RootElement);
    }

    private sealed class FakeArtifactStore : IArtifactStore
    {
        public List<(string RunId, byte[] Content, string? Preview)> Saved { get; } = [];

        public Task<Artifact> SaveAsync(
            string runId,
            ReadOnlyMemory<byte> content,
            string? preview = null,
            CancellationToken cancellationToken = default)
        {
            Saved.Add((runId, content.ToArray(), preview));
            return Task.FromResult(new Artifact(
                "artifact-1",
                runId,
                "artifacts/artifact-1.bin",
                content.Length,
                "sha",
                preview,
                DateTimeOffset.UtcNow));
        }

        public Task<Artifact?> GetAsync(string artifactId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Artifact?>(null);
        }

        public Task<byte[]> ReadAsync(string artifactId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Array.Empty<byte>());
        }
    }
}
