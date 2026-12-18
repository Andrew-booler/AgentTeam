using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeam.Core;

namespace AgentTeam.Runtime;

/// <summary>写入前快照：原文 artifact 引用、哈希与内存中的原字节（用于计算行差异）。</summary>
public sealed record WriteSnapshot(
    bool ExistedBefore,
    string? SnapshotRef,
    string? BeforeHash,
    byte[]? BeforeBytes);

/// <summary>写入估算：在落盘前判断是否超过自动写入阈值。</summary>
public sealed record WriteEstimate(
    WriteOperation Operation,
    bool ExistedBefore,
    long AfterBytes,
    int AddedLines,
    int DeletedLines);

public sealed record WithdrawFileResult(string Path, string Outcome, string? Reason);

public sealed record WithdrawResult(string ChangeSetId, IReadOnlyList<WithdrawFileResult> Files)
{
    public bool AllRestored => Files.All(file => file.Outcome is "restored" or "deleted");
}

/// <summary>
/// 先写后审：快照、变更集、复核与撤回。写入前保存原文 artifact，写入后按文件记录哈希与行数；
/// 撤回前逐文件校验当前哈希，不一致即报告冲突，不覆盖外部修改。
/// </summary>
public sealed class ChangeSetService
{
    private readonly IAgentStore _store;
    private readonly IArtifactStore? _artifacts;
    private readonly TimeProvider _timeProvider;

    public ChangeSetService(IAgentStore store, IArtifactStore? artifacts, TimeProvider? timeProvider = null)
    {
        _store = store;
        _artifacts = artifacts;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>写入前调用：已存在文件落原文快照并记事件；新文件记录“原先不存在”。</summary>
    public async Task<WriteSnapshot> CaptureAsync(
        Run run,
        string path,
        WriteOperation operation,
        CancellationToken cancellationToken)
    {
        var exists = File.Exists(path);
        byte[]? before = exists ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
        var beforeHash = before is null ? null : Hash(before);
        string? snapshotRef = null;

        if (before is not null && _artifacts is not null)
        {
            var artifact = await _artifacts
                .SaveAsync(run.Id, before, preview: $"snapshot:{Path.GetFileName(path)}", cancellationToken)
                .ConfigureAwait(false);
            snapshotRef = artifact.Id;
        }

        await AppendEventAsync(
            run,
            EventType.SnapshotRecorded,
            new
            {
                path,
                operation,
                existedBefore = exists,
                snapshotRef,
                beforeHash,
                bytes = before?.LongLength ?? 0
            },
            cancellationToken).ConfigureAwait(false);

        return new WriteSnapshot(exists, snapshotRef, beforeHash, before);
    }

    /// <summary>写入成功后调用：建立或更新变更集，记录该文件的实际哈希、增删行数与字节数。</summary>
    public async Task RecordAppliedAsync(
        Run run,
        WriteSnapshot snapshot,
        string path,
        WriteEstimate estimate,
        CancellationToken cancellationToken)
    {
        var after = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var afterHash = Hash(after);

        var beforeText = snapshot.BeforeBytes is null
            ? string.Empty
            : Encoding.UTF8.GetString(snapshot.BeforeBytes);
        var afterText = Encoding.UTF8.GetString(after);
        var (added, deleted) = estimate.Operation == WriteOperation.Create
            ? (CountLines(afterText), 0)
            : CountLineDiff(beforeText, afterText);

        var changeSet = await _store.GetChangeSetAsync(run.Id, cancellationToken).ConfigureAwait(false);
        if (changeSet is null)
        {
            changeSet = new ChangeSet(
                Guid.NewGuid().ToString("N"),
                run.Id,
                run.SessionId,
                ChangeSetStatus.PendingReview,
                FileCount: 0,
                AddedLines: 0,
                DeletedLines: 0,
                Bytes: 0,
                CreatedAt: _timeProvider.GetUtcNow());

            await _store.CreateChangeSetAsync(changeSet, cancellationToken).ConfigureAwait(false);
            await AppendEventAsync(
                run,
                EventType.ChangeSetCreated,
                new { changeSetId = changeSet.Id, runId = run.Id },
                cancellationToken).ConfigureAwait(false);
        }

        var file = new ChangeSetFile(
            Guid.NewGuid().ToString("N"),
            changeSet.Id,
            path,
            estimate.Operation,
            snapshot.ExistedBefore,
            snapshot.SnapshotRef,
            snapshot.BeforeHash,
            afterHash,
            added,
            deleted,
            estimate.AfterBytes);

        await _store.AppendChangeSetFileAsync(file, cancellationToken).ConfigureAwait(false);

        var updated = changeSet with
        {
            FileCount = changeSet.FileCount + 1,
            AddedLines = changeSet.AddedLines + added,
            DeletedLines = changeSet.DeletedLines + deleted,
            Bytes = changeSet.Bytes + estimate.AfterBytes
        };

        await _store.UpdateChangeSetAsync(updated, cancellationToken).ConfigureAwait(false);

        await AppendEventAsync(
            run,
            EventType.WriteApplied,
            new
            {
                changeSetId = updated.Id,
                path,
                operation = estimate.Operation,
                existedBefore = snapshot.ExistedBefore,
                snapshotRef = snapshot.SnapshotRef,
                beforeHash = snapshot.BeforeHash,
                afterHash,
                addedLines = added,
                deletedLines = deleted,
                bytes = estimate.AfterBytes
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ChangeSet?> GetAsync(string runId, CancellationToken cancellationToken = default)
        => _store.GetChangeSetAsync(runId, cancellationToken);

    /// <summary>事后复核：记录人工/界面的复核结果，不修改文件。</summary>
    public async Task<bool> ReviewAsync(
        string runId,
        string? note,
        CancellationToken cancellationToken = default)
    {
        var changeSet = await _store.GetChangeSetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (changeSet is null)
        {
            return false;
        }

        var reviewedAt = _timeProvider.GetUtcNow();
        var updated = changeSet with
        {
            Status = ChangeSetStatus.Reviewed,
            ReviewedAt = reviewedAt,
            ReviewNote = note
        };

        await _store.UpdateChangeSetAsync(updated, cancellationToken).ConfigureAwait(false);

        var run = await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run is not null)
        {
            await AppendEventAsync(
                run,
                EventType.ReviewRecorded,
                new { changeSetId = changeSet.Id, reviewedAt, note },
                cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// 整体撤回该 Run 的写入：逐文件校验当前哈希；不一致即报告“已被外部修改”，绝不覆盖。
    /// 新建文件在哈希一致时删除，已存在文件用快照还原。
    /// </summary>
    public async Task<WithdrawResult> WithdrawAsync(string runId, CancellationToken cancellationToken = default)
    {
        var changeSet = await _store.GetChangeSetAsync(runId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"运行没有变更集：{runId}");

        var run = await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"运行不存在：{runId}");

        await AppendEventAsync(
            run,
            EventType.WithdrawRequested,
            new { changeSetId = changeSet.Id },
            cancellationToken).ConfigureAwait(false);

        var files = await _store
            .ListChangeSetFilesAsync(changeSet.Id, cancellationToken)
            .ConfigureAwait(false);

        var results = new List<WithdrawFileResult>();

        foreach (var file in files)
        {
            results.Add(await WithdrawFileAsync(file, cancellationToken).ConfigureAwait(false));
        }

        var status = results.All(result => result.Outcome is "restored" or "deleted")
            ? ChangeSetStatus.Withdrawn
            : ChangeSetStatus.PartiallyWithdrawn;

        await _store.UpdateChangeSetAsync(changeSet with { Status = status }, cancellationToken)
            .ConfigureAwait(false);

        await AppendEventAsync(
            run,
            EventType.WithdrawResult,
            new
            {
                changeSetId = changeSet.Id,
                status = status.ToString(),
                files = results.Select(result => new
                {
                    path = result.Path,
                    outcome = result.Outcome,
                    reason = result.Reason
                }).ToArray()
            },
            cancellationToken).ConfigureAwait(false);

        return new WithdrawResult(changeSet.Id, results);
    }

    private async Task<WithdrawFileResult> WithdrawFileAsync(
        ChangeSetFile file,
        CancellationToken cancellationToken)
    {
        var exists = File.Exists(file.Path);
        var currentHash = exists ? Hash(await File.ReadAllBytesAsync(file.Path, cancellationToken).ConfigureAwait(false)) : null;

        if (!file.ExistedBefore)
        {
            if (currentHash is null)
            {
                return new WithdrawFileResult(file.Path, "deleted", "文件已不存在");
            }

            if (!string.Equals(currentHash, file.AfterHash, StringComparison.OrdinalIgnoreCase))
            {
                return new WithdrawFileResult(file.Path, "conflict", "已被外部修改");
            }

            File.Delete(file.Path);
            return new WithdrawFileResult(file.Path, "deleted", null);
        }

        if (!string.Equals(currentHash, file.AfterHash, StringComparison.OrdinalIgnoreCase))
        {
            return new WithdrawFileResult(file.Path, "conflict", "已被外部修改");
        }

        if (file.SnapshotRef is null || _artifacts is null)
        {
            return new WithdrawFileResult(file.Path, "conflict", "缺少写入前快照");
        }

        var original = await _artifacts.ReadAsync(file.SnapshotRef, cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(file.Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllBytesAsync(file.Path, original, cancellationToken).ConfigureAwait(false);
        return new WithdrawFileResult(file.Path, "restored", null);
    }

    /// <summary>落盘前估算：文件行数、字节数与操作类型，用于阈值判定。</summary>
    public static WriteEstimate Estimate(string toolName, JsonElement arguments, string path)
    {
        var content = GetString(arguments, "content");
        var existed = File.Exists(path);
        var beforeBytes = existed ? new FileInfo(path).Length : 0;

        switch (toolName)
        {
            case "create_file":
            {
                var bytes = Encoding.UTF8.GetByteCount(content);
                return new WriteEstimate(WriteOperation.Create, false, bytes, CountLines(content), 0);
            }

            case "write_file":
            {
                var append = GetString(arguments, "mode") == "append";
                var bytes = Encoding.UTF8.GetByteCount(content);

                if (append)
                {
                    return new WriteEstimate(
                        WriteOperation.Append,
                        existed,
                        beforeBytes + bytes,
                        CountLines(content),
                        0);
                }

                var before = existed ? File.ReadAllText(path) : string.Empty;
                var (added, deleted) = existed ? CountLineDiff(before, content) : (CountLines(content), 0);
                return new WriteEstimate(WriteOperation.Overwrite, existed, bytes, added, deleted);
            }

            case "edit_file":
            {
                var oldText = GetString(arguments, "oldText");
                var newText = GetString(arguments, "newText");
                var delta = Encoding.UTF8.GetByteCount(newText) - Encoding.UTF8.GetByteCount(oldText);
                var afterBytes = Math.Max(0, beforeBytes + delta);
                return new WriteEstimate(
                    WriteOperation.Edit,
                    existed,
                    afterBytes,
                    CountLines(newText),
                    CountLines(oldText));
            }

            default:
                return new WriteEstimate(WriteOperation.Overwrite, existed, beforeBytes, 0, 0);
        }
    }

    private static string GetString(JsonElement arguments, string name)
        => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int CountLines(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines.Length - 1 : lines.Length;
    }

    private static (int Added, int Deleted) CountLineDiff(string before, string after)
    {
        var a = SplitLines(before);
        var b = SplitLines(after);

        var start = 0;
        while (start < a.Length && start < b.Length && string.Equals(a[start], b[start], StringComparison.Ordinal))
        {
            start++;
        }

        var endA = a.Length - 1;
        var endB = b.Length - 1;
        while (endA >= start && endB >= start && string.Equals(a[endA], b[endB], StringComparison.Ordinal))
        {
            endA--;
            endB--;
        }

        var middleA = a[start..(endA + 1)];
        var middleB = b[start..(endB + 1)];

        if (middleA.Length == 0)
        {
            return (middleB.Length, 0);
        }

        if (middleB.Length == 0)
        {
            return (0, middleA.Length);
        }

        if ((long)middleA.Length * middleB.Length > 4_000_000)
        {
            return (middleB.Length, middleA.Length);
        }

        var lcs = LcsLength(middleA, middleB);
        return (middleB.Length - lcs, middleA.Length - lcs);
    }

    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines[..^1] : lines;
    }

    private static int LcsLength(string[] a, string[] b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = string.Equals(a[i - 1], b[j - 1], StringComparison.Ordinal)
                    ? previous[j - 1] + 1
                    : Math.Max(previous[j], current[j - 1]);
            }

            (previous, current) = (current, previous);
            Array.Clear(current);
        }

        return previous[b.Length];
    }

    private static string Hash(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private async Task AppendEventAsync(
        Run run,
        EventType type,
        object payload,
        CancellationToken cancellationToken)
    {
        await _store.AppendEventAsync(
            new AgentEvent(run.SessionId, 0, run.Id, run.AgentId, type, AgentJson(payload), _timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
    }

    private static string AgentJson(object payload)
        => AgentTeamJson.Serialize(payload);
}
