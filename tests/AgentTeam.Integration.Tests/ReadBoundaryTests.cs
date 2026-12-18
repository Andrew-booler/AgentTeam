using System.Text.Json;
using AgentTeam.Core;
using AgentTeam.Storage;
using AgentTeam.Tools;

namespace AgentTeam.Integration.Tests;

/// <summary>三档读取边界、审计事件与“设置不可被工具修改”的约束。</summary>
public sealed class ReadBoundaryTests : IDisposable
{
    private readonly string _base =
        Path.Combine(Path.GetTempPath(), "agentteam-boundary-" + Guid.NewGuid().ToString("N"));

    private readonly string _workspace;
    private readonly string _allowed;
    private readonly string _blocked;

    public ReadBoundaryTests()
    {
        _workspace = Path.Combine(_base, "ws");
        _allowed = Path.Combine(_base, "allowed");
        _blocked = Path.Combine(_base, "blocked");

        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_allowed);
        Directory.CreateDirectory(_blocked);

        File.WriteAllText(Path.Combine(_workspace, "inside.txt"), "inside");
        File.WriteAllText(Path.Combine(_allowed, "readable.txt"), "readable");
        File.WriteAllText(Path.Combine(_blocked, "secret.txt"), "secret");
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
        }
    }

    [Fact]
    public async Task Default_mode_denies_reads_outside_workspace_without_audit()
    {
        var collector = new Collector();
        var context = Context(ReadPolicySnapshot.Default, collector);

        var result = await new ReadFileTool().ExecuteAsync(context, Args(new { path = Secret() }));

        Assert.False(result.Ok);
        Assert.Equal(ToolErrorCode.PathEscape, result.ErrorCode);
        Assert.Empty(collector.Records);
    }

    [Fact]
    public async Task Allowlist_allows_listed_directory_and_records_audit()
    {
        var policy = new ReadPolicySnapshot(ReadAccessMode.Allowlist, [Path.Combine(_allowed, ".")]);
        var collector = new Collector();
        var context = Context(policy, collector);

        var allowed = await new ReadFileTool().ExecuteAsync(
            context,
            Args(new { path = Path.Combine(_allowed, "readable.txt") }));
        var denied = await new ReadFileTool().ExecuteAsync(context, Args(new { path = Secret() }));

        Assert.True(allowed.Ok);
        Assert.Equal("readable", allowed.Content);
        Assert.Equal(ToolErrorCode.PathEscape, denied.ErrorCode);

        var record = Assert.Single(collector.Records);
        Assert.Equal(ReadAccessMode.Allowlist, record.Mode);
        Assert.Equal(Path.GetFullPath(Path.Combine(_allowed, "readable.txt")), record.TargetPath);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(_allowed)),
            record.MatchedDirectory);
    }

    [Fact]
    public async Task Allow_all_permits_reads_and_records_mode_without_directory()
    {
        var collector = new Collector();
        var context = Context(new ReadPolicySnapshot(ReadAccessMode.AllowAll, []), collector);

        var result = await new ReadFileTool().ExecuteAsync(context, Args(new { path = Secret() }));

        Assert.True(result.Ok);
        Assert.Equal("secret", result.Content);

        var record = Assert.Single(collector.Records);
        Assert.Equal(ReadAccessMode.AllowAll, record.Mode);
        Assert.Null(record.MatchedDirectory);
    }

    [Theory]
    [InlineData(ReadAccessMode.DenyOutside)]
    [InlineData(ReadAccessMode.Allowlist)]
    [InlineData(ReadAccessMode.AllowAll)]
    public async Task Writes_never_escape_workspace_in_any_mode(ReadAccessMode mode)
    {
        var target = Path.Combine(_blocked, "written.txt");
        var context = Context(new ReadPolicySnapshot(mode, [Path.GetFullPath(_allowed)]), new Collector());

        var result = await new WriteFileTool().ExecuteAsync(
            context,
            Args(new { path = target, content = "should not be written" }));

        Assert.False(result.Ok);
        Assert.Equal(ToolErrorCode.PathEscape, result.ErrorCode);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Policy_change_and_allowlist_edits_emit_auditable_events()
    {
        var storeRoot = Path.Combine(_base, "store");
        var store = new SqliteAgentStore(new StoreOptions(storeRoot));
        await store.InitializeAsync();

        var settingsPath = Path.Combine(_base, "settings", "settings.json");
        var service = new ReadPolicyService(new TrustedReadPolicyStore(settingsPath), store);
        await service.InitializeAsync();

        await service.SetModeAsync(ReadAccessMode.Allowlist);
        await service.AddDirectoryAsync(_allowed);
        var normalized = service.Current.AllowlistDirectories.Single();
        await service.RemoveDirectoryAsync(_allowed);

        var events = await store.ListEventsAsync(ReadPolicyService.AuditSessionId);
        Assert.Equal(3, events.Count);
        Assert.Equal(EventType.ReadPolicyChanged, events[0].Type);
        Assert.Contains("\"oldMode\":\"denyOutside\"", events[0].PayloadJson);
        Assert.Contains("\"newMode\":\"allowlist\"", events[0].PayloadJson);
        Assert.Contains("\"source\":\"user-settings\"", events[0].PayloadJson);
        Assert.Contains("\"changedAt\"", events[0].PayloadJson);

        Assert.Equal(EventType.AllowlistEntryAdded, events[1].Type);
        using (var added = JsonDocument.Parse(events[1].PayloadJson))
        {
            Assert.Equal(normalized, added.RootElement.GetProperty("directory").GetString());
            Assert.Equal("user-settings", added.RootElement.GetProperty("source").GetString());
        }

        Assert.Equal(EventType.AllowlistEntryRemoved, events[2].Type);
        using (var removed = JsonDocument.Parse(events[2].PayloadJson))
        {
            Assert.Equal(normalized, removed.RootElement.GetProperty("directory").GetString());
        }

        var reloaded = new TrustedReadPolicyStore(settingsPath).Load();
        Assert.Equal(ReadAccessMode.Allowlist, reloaded.Mode);
        Assert.Empty(reloaded.AllowlistDirectories);
    }

    [Fact]
    public void Registry_exposes_no_settings_tool()
    {
        var registry = ToolRegistry.CreateDefault();

        Assert.Equal(
            ["create_file", "edit_file", "list_directory", "read_file", "search_text", "write_file"],
            registry.All.Select(tool => tool.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());

        Assert.DoesNotContain(
            registry.All,
            tool => tool.Name.Contains("setting", StringComparison.OrdinalIgnoreCase)
                || tool.Name.Contains("policy", StringComparison.OrdinalIgnoreCase)
                || tool.GetType().Name.Contains("Policy", StringComparison.Ordinal)
                || tool.GetType().Name.Contains("Setting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Symlink_inside_allowlist_pointing_outside_is_denied()
    {
        var link = Path.Combine(_allowed, "escape");
        try
        {
            Directory.CreateSymbolicLink(link, _blocked);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // 无创建链接权限的环境跳过该用例；本机实际可运行时覆盖到。
            return;
        }

        var collector = new Collector();
        var context = Context(new ReadPolicySnapshot(ReadAccessMode.Allowlist, [_allowed]), collector);

        var result = await new ReadFileTool().ExecuteAsync(
            context,
            Args(new { path = Path.Combine(link, "secret.txt") }));

        Assert.False(result.Ok);
        Assert.Equal(ToolErrorCode.PathEscape, result.ErrorCode);
        Assert.Empty(collector.Records);
    }

    private ToolContext Context(ReadPolicySnapshot policy, Collector collector)
        => new(
            _workspace,
            "run-boundary",
            Artifacts: null,
            ReadBoundary: new ReadBoundary(_workspace, policy),
            OutsideReadSink: collector);

    private string Secret() => Path.Combine(_blocked, "secret.txt");

    private static JsonElement Args(object value)
        => JsonDocument.Parse(AgentTeamJson.Serialize(value)).RootElement;

    private sealed class Collector : IOutsideReadSink
    {
        public List<OutsideReadRecord> Records { get; } = [];

        public void Record(OutsideReadRecord record) => Records.Add(record);
    }
}
