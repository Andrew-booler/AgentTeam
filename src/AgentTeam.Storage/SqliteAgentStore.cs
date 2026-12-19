using System.Globalization;
using System.Text.Json;
using AgentTeam.Core;
using Microsoft.Data.Sqlite;

namespace AgentTeam.Storage;

/// <summary>
/// SQLite 实现：事件、条目、工具调用、审批只追加；runs 的状态字段允许更新。
/// 本类不做业务判断（例如是否允许转移状态、是否需要审批），这些由 Runtime 负责。
/// </summary>
public sealed class SqliteAgentStore : IAgentStore
{
    private const string SessionColumns =
        "id, title, workspace_root, created_at, updated_at, archived, last_event_seq";

    private const string RunColumns =
        "id, session_id, parent_run_id, agent_id, status, stop_reason, started_at, ended_at, steps, tokens_in, tokens_out, cost_estimate";

    private const string ItemColumns =
        "id, run_id, seq, role, kind, payload_json, payload_version, token_est, agent_id, origin_invocation_id, context_status, compacted_by_item_id, created_at";

    private const string InvocationColumns =
        "id, run_id, item_id, approval_id, tool, args_json, risk, decision, outcome, attempt, duration_ms, exit_code, error_code, output_ref, step";

    private const string ApprovalColumns =
        "id, run_id, tool, risk, scope_tool, scope_path, scope_operation, args_json, args_hash, decision, requested_at, decided_at";

    private const string EventColumns =
        "session_id, seq, run_id, agent_id, type, payload_json, payload_version, ts";

    private readonly StoreOptions _options;

    public SqliteAgentStore(StoreOptions options)
    {
        _options = options;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_options.RootPath);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        await StorageSchema.MigrateAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>供测试与诊断确认迁移是否已推进。</summary>
    public async Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await StorageSchema.GetVersionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateSessionAsync(Session session, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO sessions (id, title, workspace_root, created_at, updated_at, archived, last_event_seq)
            VALUES ($id, $title, $root, $created, $updated, $archived, $seq);
            """;
        command.Parameters.AddWithValue("$id", session.Id);
        command.Parameters.AddWithValue("$title", session.Title);
        command.Parameters.AddWithValue("$root", session.WorkspaceRoot);
        command.Parameters.AddWithValue("$created", ToText(session.CreatedAt));
        command.Parameters.AddWithValue("$updated", ToText(session.UpdatedAt));
        command.Parameters.AddWithValue("$archived", session.Archived ? 1 : 0);
        command.Parameters.AddWithValue("$seq", session.LastEventSeq);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Session?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionColumns} FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", sessionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    public async Task<IReadOnlyList<Session>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionColumns} FROM sessions ORDER BY updated_at DESC;";

        var sessions = new List<Session>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions;
    }

    public async Task CreateRunAsync(Run run, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO runs (id, session_id, parent_run_id, agent_id, status, stop_reason, started_at, ended_at, steps, tokens_in, tokens_out, cost_estimate)
            VALUES ($id, $sid, $parent, $agent, $status, $stop, $started, $ended, $steps, $tin, $tout, $cost);
            """;
        BindRun(command, run);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateRunAsync(Run run, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE runs SET
                parent_run_id = $parent,
                agent_id = $agent,
                status = $status,
                stop_reason = $stop,
                started_at = $started,
                ended_at = $ended,
                steps = $steps,
                tokens_in = $tin,
                tokens_out = $tout,
                cost_estimate = $cost
            WHERE id = $id;
            """;
        BindRun(command, run);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 0)
        {
            throw new InvalidOperationException($"运行不存在：{run.Id}");
        }
    }

    public async Task<Run?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RunColumns} FROM runs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", runId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRun(reader) : null;
    }

    public async Task<IReadOnlyList<Run>> ListRunsAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RunColumns} FROM runs WHERE session_id = $sid ORDER BY started_at;";
        command.Parameters.AddWithValue("$sid", sessionId);

        return await ReadRunsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Run>> ListUnfinishedRunsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT {RunColumns} FROM runs
            WHERE status IN ('idle', 'planning', 'approving', 'acting')
            ORDER BY started_at;
            """;

        return await ReadRunsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Run>> TryMarkRunsInterruptedAsync(
        IReadOnlyList<Run> candidates,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // 条件更新按受影响行数抢占：只有仍处于非终态的运行才会被改写。
        command.CommandText =
            """
            UPDATE runs
            SET status = $status, stop_reason = $stop, ended_at = $ended
            WHERE id = $id AND status IN ('idle', 'planning', 'approving', 'acting');
            """;
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var stop = command.Parameters.Add("$stop", SqliteType.Text);
        var ended = command.Parameters.Add("$ended", SqliteType.Text);
        var id = command.Parameters.Add("$id", SqliteType.Text);

        var claimed = new List<Run>(candidates.Count);
        foreach (var run in candidates)
        {
            status.Value = EnumText(run.Status);
            stop.Value = EnumText(run.StopReason);
            ended.Value = run.EndedAt is null ? DBNull.Value : ToText(run.EndedAt.Value);
            id.Value = run.Id;

            var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (affected > 0)
            {
                claimed.Add(run);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claimed;
    }

    public async Task<AgentEvent> AppendEventAsync(AgentEvent agentEvent, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        long seq;
        await using (var bump = connection.CreateCommand())
        {
            bump.Transaction = transaction;
            bump.CommandText =
                """
                UPDATE sessions
                SET last_event_seq = last_event_seq + 1, updated_at = $ts
                WHERE id = $sid
                RETURNING last_event_seq;
                """;
            bump.Parameters.AddWithValue("$sid", agentEvent.SessionId);
            bump.Parameters.AddWithValue("$ts", ToText(agentEvent.Timestamp));

            var allocated = await bump.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (allocated is null or DBNull)
            {
                throw new InvalidOperationException($"会话不存在：{agentEvent.SessionId}");
            }

            seq = Convert.ToInt64(allocated, CultureInfo.InvariantCulture);
        }

        var stored = agentEvent with { Seq = seq };

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                INSERT INTO events ({EventColumns})
                VALUES ($sid, $seq, $rid, $agent, $type, $payload, $version, $ts);
                """;
            insert.Parameters.AddWithValue("$sid", stored.SessionId);
            insert.Parameters.AddWithValue("$seq", stored.Seq);
            insert.Parameters.AddWithValue("$rid", stored.RunId);
            insert.Parameters.AddWithValue("$agent", stored.AgentId);
            insert.Parameters.AddWithValue("$type", EnumText(stored.Type));
            insert.Parameters.AddWithValue("$payload", stored.PayloadJson);
            insert.Parameters.AddWithValue("$version", stored.PayloadVersion);
            insert.Parameters.AddWithValue("$ts", ToText(stored.Timestamp));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return stored;
    }

    public async Task<IReadOnlyList<AgentEvent>> ListEventsAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT {EventColumns} FROM events
            WHERE session_id = $sid AND seq > $after
            ORDER BY seq;
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        command.Parameters.AddWithValue("$after", afterSeq);

        var events = new List<AgentEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new AgentEvent(
                SessionId: reader.GetString(0),
                Seq: reader.GetInt64(1),
                RunId: reader.GetString(2),
                AgentId: reader.GetString(3),
                Type: ParseEnum<EventType>(reader.GetString(4)),
                PayloadJson: reader.GetString(5),
                PayloadVersion: reader.GetInt32(6),
                Timestamp: ToTime(reader.GetString(7))));
        }

        return events;
    }

    public async Task AppendItemAsync(Item item, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            INSERT INTO items ({ItemColumns})
            VALUES ($id, $rid, $seq, $role, $kind, $payload, $version, $tokens, $agent, $origin, $status, $compactedBy, $created);
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$rid", item.RunId);
        command.Parameters.AddWithValue("$seq", item.Seq);
        command.Parameters.AddWithValue("$role", item.Role);
        command.Parameters.AddWithValue("$kind", EnumText(item.Kind));
        command.Parameters.AddWithValue("$payload", item.PayloadJson);
        command.Parameters.AddWithValue("$version", item.PayloadVersion);
        command.Parameters.AddWithValue("$tokens", item.TokenEstimate);
        command.Parameters.AddWithValue("$agent", item.AgentId);
        command.Parameters.AddWithValue("$origin", (object?)item.OriginInvocationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", EnumText(item.ContextStatus));
        command.Parameters.AddWithValue("$compactedBy", (object?)item.CompactedByItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", ToText(item.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Item> AppendItemNextSeqAsync(Item item, CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AppendItemNextSeqOnceAsync(item, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (IsUniqueViolation(exception) && attempt < maxAttempts)
            {
                // 另一个写入者先占了同一个 seq：重新计算后再试。
            }
        }
    }

    private async Task<Item> AppendItemNextSeqOnceAsync(Item item, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        long seq;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT COALESCE(MAX(seq), 0) + 1 FROM items WHERE run_id = $rid;";
            read.Parameters.AddWithValue("$rid", item.RunId);
            var value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            seq = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        var stored = item with { Seq = seq };
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                INSERT INTO items ({ItemColumns})
                VALUES ($id, $rid, $seq, $role, $kind, $payload, $version, $tokens, $agent, $origin, $status, $compactedBy, $created);
                """;
            insert.Parameters.AddWithValue("$id", stored.Id);
            insert.Parameters.AddWithValue("$rid", stored.RunId);
            insert.Parameters.AddWithValue("$seq", stored.Seq);
            insert.Parameters.AddWithValue("$role", stored.Role);
            insert.Parameters.AddWithValue("$kind", EnumText(stored.Kind));
            insert.Parameters.AddWithValue("$payload", stored.PayloadJson);
            insert.Parameters.AddWithValue("$version", stored.PayloadVersion);
            insert.Parameters.AddWithValue("$tokens", stored.TokenEstimate);
            insert.Parameters.AddWithValue("$agent", stored.AgentId);
            insert.Parameters.AddWithValue("$origin", (object?)stored.OriginInvocationId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$status", EnumText(stored.ContextStatus));
            insert.Parameters.AddWithValue("$compactedBy", (object?)stored.CompactedByItemId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$created", ToText(stored.CreatedAt));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return stored;
    }

    private static bool IsUniqueViolation(SqliteException exception)
        => exception.SqliteErrorCode == 19; // SQLITE_CONSTRAINT

    public Task<IReadOnlyList<Item>> ListItemsAsync(string runId, CancellationToken cancellationToken = default)
    {
        return QueryItemsAsync(runId, activeOnly: false, cancellationToken);
    }

    public Task<IReadOnlyList<Item>> ListActiveItemsAsync(string runId, CancellationToken cancellationToken = default)
    {
        return QueryItemsAsync(runId, activeOnly: true, cancellationToken);
    }

    public async Task MarkItemsCompactedAsync(
        IReadOnlyCollection<string> itemIds,
        string summaryItemId,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;

        var placeholders = new List<string>();
        var index = 0;
        foreach (var itemId in itemIds)
        {
            var parameter = $"$id{index++}";
            placeholders.Add(parameter);
            command.Parameters.AddWithValue(parameter, itemId);
        }

        command.Parameters.AddWithValue("$summary", summaryItemId);
        command.CommandText =
            $"""
            UPDATE items
            SET context_status = 'compacted', compacted_by_item_id = $summary
            WHERE id IN ({string.Join(", ", placeholders)});
            """;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AppendToolInvocationAsync(
        ToolInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            INSERT INTO tool_invocations ({InvocationColumns})
            VALUES ($id, $rid, $item, $approval, $tool, $args, $risk, $decision, $outcome, $attempt, $duration, $exit, $error, $output, $step);
            """;
        command.Parameters.AddWithValue("$id", invocation.Id);
        command.Parameters.AddWithValue("$rid", invocation.RunId);
        command.Parameters.AddWithValue("$item", invocation.ItemId);
        command.Parameters.AddWithValue("$approval", (object?)invocation.ApprovalId ?? DBNull.Value);
        command.Parameters.AddWithValue("$tool", invocation.Tool);
        command.Parameters.AddWithValue("$args", invocation.ArgumentsJson);
        command.Parameters.AddWithValue("$risk", EnumText(invocation.Risk));
        command.Parameters.AddWithValue("$decision", EnumText(invocation.Decision));
        command.Parameters.AddWithValue("$outcome", EnumText(invocation.Outcome));
        command.Parameters.AddWithValue("$attempt", invocation.Attempt);
        command.Parameters.AddWithValue("$duration", invocation.DurationMs);
        command.Parameters.AddWithValue("$exit", (object?)invocation.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)invocation.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$output", (object?)invocation.OutputRef ?? DBNull.Value);
        command.Parameters.AddWithValue("$step", invocation.Step);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ToolInvocation>> ListInvocationsAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {InvocationColumns} FROM tool_invocations WHERE run_id = $rid ORDER BY rowid;";
        command.Parameters.AddWithValue("$rid", runId);

        var invocations = new List<ToolInvocation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            invocations.Add(new ToolInvocation(
                Id: reader.GetString(0),
                RunId: reader.GetString(1),
                ItemId: reader.GetString(2),
                ApprovalId: reader.IsDBNull(3) ? null : reader.GetString(3),
                Tool: reader.GetString(4),
                ArgumentsJson: reader.GetString(5),
                Risk: ParseEnum<ToolRisk>(reader.GetString(6)),
                Decision: ParseEnum<ApprovalDecision>(reader.GetString(7)),
                Outcome: ParseEnum<ToolOutcome>(reader.GetString(8)),
                Attempt: reader.GetInt32(9),
                DurationMs: reader.GetInt64(10),
                ExitCode: reader.IsDBNull(11) ? null : reader.GetInt32(11),
                ErrorCode: reader.IsDBNull(12) ? null : reader.GetString(12),
                OutputRef: reader.IsDBNull(13) ? null : reader.GetString(13),
                Step: reader.GetInt32(14)));
        }

        return invocations;
    }

    public async Task AppendApprovalAsync(Approval approval, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            INSERT INTO approvals ({ApprovalColumns})
            VALUES ($id, $rid, $tool, $risk, $scopeTool, $scopePath, $scopeOp, $args, $hash, $decision, $requested, $decided);
            """;
        BindApproval(command, approval);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateApprovalAsync(Approval approval, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE approvals SET decision = $decision, decided_at = $decided WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", approval.Id);
        command.Parameters.AddWithValue("$decision", EnumText(approval.Decision));
        command.Parameters.AddWithValue("$decided", (object?)ToText(approval.DecidedAt) ?? DBNull.Value);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 0)
        {
            throw new InvalidOperationException($"审批不存在：{approval.Id}");
        }
    }

    public async Task<IReadOnlyList<Approval>> ListApprovalsAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {ApprovalColumns} FROM approvals WHERE run_id = $rid ORDER BY requested_at, rowid;";
        command.Parameters.AddWithValue("$rid", runId);

        var approvals = new List<Approval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            approvals.Add(new Approval(
                Id: reader.GetString(0),
                RunId: reader.GetString(1),
                Tool: reader.GetString(2),
                Risk: ParseEnum<ToolRisk>(reader.GetString(3)),
                Scope: new ApprovalScope(
                    ToolName: reader.GetString(4),
                    PathScope: reader.GetString(5),
                    Operation: reader.GetString(6)),
                ArgumentsJson: reader.GetString(7),
                ArgumentsHash: reader.GetString(8),
                Decision: ParseEnum<ApprovalDecision>(reader.GetString(9)),
                RequestedAt: ToTime(reader.GetString(10)),
                DecidedAt: reader.IsDBNull(11) ? null : ToTime(reader.GetString(11))));
        }

        return approvals;
    }

    public async Task CreateChangeSetAsync(ChangeSet changeSet, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO change_sets
                (id, run_id, session_id, status, file_count, added_lines, deleted_lines, bytes, created_at, reviewed_at, review_note)
            VALUES
                ($id, $run, $session, $status, $files, $added, $deleted, $bytes, $created, $reviewed, $note);
            """;
        command.Parameters.AddWithValue("$id", changeSet.Id);
        command.Parameters.AddWithValue("$run", changeSet.RunId);
        command.Parameters.AddWithValue("$session", changeSet.SessionId);
        command.Parameters.AddWithValue("$status", EnumText(changeSet.Status));
        command.Parameters.AddWithValue("$files", changeSet.FileCount);
        command.Parameters.AddWithValue("$added", changeSet.AddedLines);
        command.Parameters.AddWithValue("$deleted", changeSet.DeletedLines);
        command.Parameters.AddWithValue("$bytes", changeSet.Bytes);
        command.Parameters.AddWithValue("$created", ToText(changeSet.CreatedAt));
        command.Parameters.AddWithValue("$reviewed", (object?)ToText(changeSet.ReviewedAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$note", (object?)changeSet.ReviewNote ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateChangeSetAsync(ChangeSet changeSet, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE change_sets
            SET status = $status, file_count = $files, added_lines = $added, deleted_lines = $deleted,
                bytes = $bytes, reviewed_at = $reviewed, review_note = $note
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", changeSet.Id);
        command.Parameters.AddWithValue("$status", EnumText(changeSet.Status));
        command.Parameters.AddWithValue("$files", changeSet.FileCount);
        command.Parameters.AddWithValue("$added", changeSet.AddedLines);
        command.Parameters.AddWithValue("$deleted", changeSet.DeletedLines);
        command.Parameters.AddWithValue("$bytes", changeSet.Bytes);
        command.Parameters.AddWithValue("$reviewed", (object?)ToText(changeSet.ReviewedAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$note", (object?)changeSet.ReviewNote ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChangeSet?> GetChangeSetAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, run_id, session_id, status, file_count, added_lines, deleted_lines, bytes,
                   created_at, reviewed_at, review_note
            FROM change_sets WHERE run_id = $run;
            """;
        command.Parameters.AddWithValue("$run", runId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ChangeSet(
            Id: reader.GetString(0),
            RunId: reader.GetString(1),
            SessionId: reader.GetString(2),
            Status: ParseEnum<ChangeSetStatus>(reader.GetString(3)),
            FileCount: reader.GetInt32(4),
            AddedLines: reader.GetInt32(5),
            DeletedLines: reader.GetInt32(6),
            Bytes: reader.GetInt64(7),
            CreatedAt: ToTime(reader.GetString(8)),
            ReviewedAt: reader.IsDBNull(9) ? null : ToTime(reader.GetString(9)),
            ReviewNote: reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    public async Task AppendChangeSetFileAsync(ChangeSetFile file, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO change_set_files
                (id, change_set_id, path, operation, existed_before, snapshot_ref, before_hash, after_hash,
                 added_lines, deleted_lines, bytes, created_at)
            VALUES
                ($id, $set, $path, $operation, $existed, $snapshot, $before, $after,
                 $added, $deleted, $bytes, $created);
            """;
        command.Parameters.AddWithValue("$id", file.Id);
        command.Parameters.AddWithValue("$set", file.ChangeSetId);
        command.Parameters.AddWithValue("$path", file.Path);
        command.Parameters.AddWithValue("$operation", EnumText(file.Operation));
        command.Parameters.AddWithValue("$existed", file.ExistedBefore ? 1 : 0);
        command.Parameters.AddWithValue("$snapshot", (object?)file.SnapshotRef ?? DBNull.Value);
        command.Parameters.AddWithValue("$before", (object?)file.BeforeHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$after", file.AfterHash);
        command.Parameters.AddWithValue("$added", file.AddedLines);
        command.Parameters.AddWithValue("$deleted", file.DeletedLines);
        command.Parameters.AddWithValue("$bytes", file.Bytes);
        command.Parameters.AddWithValue("$created", ToText(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChangeSetFile>> ListChangeSetFilesAsync(
        string changeSetId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, change_set_id, path, operation, existed_before, snapshot_ref, before_hash, after_hash,
                   added_lines, deleted_lines, bytes
            FROM change_set_files WHERE change_set_id = $set ORDER BY created_at, path;
            """;
        command.Parameters.AddWithValue("$set", changeSetId);

        var files = new List<ChangeSetFile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            files.Add(new ChangeSetFile(
                Id: reader.GetString(0),
                ChangeSetId: reader.GetString(1),
                Path: reader.GetString(2),
                Operation: ParseEnum<WriteOperation>(reader.GetString(3)),
                ExistedBefore: reader.GetInt32(4) != 0,
                SnapshotRef: reader.IsDBNull(5) ? null : reader.GetString(5),
                BeforeHash: reader.IsDBNull(6) ? null : reader.GetString(6),
                AfterHash: reader.GetString(7),
                AddedLines: reader.GetInt32(8),
                DeletedLines: reader.GetInt32(9),
                Bytes: reader.GetInt64(10)));
        }

        return files;
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var artifactPaths = new List<string>();

        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var query = connection.CreateCommand())
            {
                query.CommandText =
                    """
                    SELECT a.relative_path FROM artifacts a
                    JOIN runs r ON a.run_id = r.id
                    WHERE r.session_id = $sid;
                    """;
                query.Parameters.AddWithValue("$sid", sessionId);

                await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    artifactPaths.Add(reader.GetString(0));
                }
            }

            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM sessions WHERE id = $sid;";
            delete.Parameters.AddWithValue("$sid", sessionId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var relativePath in artifactPaths)
        {
            var fullPath = Path.Combine(
                _options.RootPath,
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                File.Delete(fullPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task CreatePriceBookAsync(PriceBook priceBook, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO price_books (id, effective_from, currency, source_url, verified_at, notes)
            VALUES ($id, $from, $currency, $source, $verified, $notes);
            """;
        command.Parameters.AddWithValue("$id", priceBook.Id);
        command.Parameters.AddWithValue("$from", ToText(priceBook.EffectiveFrom));
        command.Parameters.AddWithValue("$currency", priceBook.Currency);
        command.Parameters.AddWithValue("$source", priceBook.SourceUrl);
        command.Parameters.AddWithValue("$verified", ToText(priceBook.VerifiedAt));
        command.Parameters.AddWithValue("$notes", (object?)priceBook.Notes ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AppendModelPriceAsync(ModelPrice price, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO model_prices
                (id, price_book_id, provider_id, model_pattern, input_per_mtok, output_per_mtok,
                 cache_read_per_mtok, cache_write_5m_per_mtok, cache_write_1h_per_mtok, batch_multiplier,
                 long_context_threshold, long_context_multiplier, min_cacheable_tokens)
            VALUES
                ($id, $book, $provider, $pattern, $input, $output,
                 $read, $write5m, $write1h, $batch, $threshold, $longMultiplier, $minCache);
            """;
        command.Parameters.AddWithValue("$id", price.Id);
        command.Parameters.AddWithValue("$book", price.PriceBookId);
        command.Parameters.AddWithValue("$provider", price.ProviderId);
        command.Parameters.AddWithValue("$pattern", price.ModelPattern);
        command.Parameters.AddWithValue("$input", Money(price.InputPerMTok));
        command.Parameters.AddWithValue("$output", Money(price.OutputPerMTok));
        command.Parameters.AddWithValue("$read", Money(price.CacheReadPerMTok));
        command.Parameters.AddWithValue("$write5m", Money(price.CacheWrite5mPerMTok));
        command.Parameters.AddWithValue("$write1h", Money(price.CacheWrite1hPerMTok));
        command.Parameters.AddWithValue("$batch", Money(price.BatchMultiplier));
        command.Parameters.AddWithValue("$threshold", (object?)price.LongContextThreshold ?? DBNull.Value);
        command.Parameters.AddWithValue("$longMultiplier", Money(price.LongContextMultiplier));
        command.Parameters.AddWithValue("$minCache", (object?)price.MinCacheableTokens ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PriceBook>> ListPriceBooksAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, effective_from, currency, source_url, verified_at, notes
            FROM price_books ORDER BY effective_from DESC, rowid DESC;
            """;

        var books = new List<PriceBook>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            books.Add(new PriceBook(
                Id: reader.GetString(0),
                EffectiveFrom: ToTime(reader.GetString(1)),
                Currency: reader.GetString(2),
                SourceUrl: reader.GetString(3),
                VerifiedAt: ToTime(reader.GetString(4)),
                Notes: reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return books;
    }

    public async Task<IReadOnlyList<ModelPrice>> ListModelPricesAsync(
        string priceBookId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, price_book_id, provider_id, model_pattern, input_per_mtok, output_per_mtok,
                   cache_read_per_mtok, cache_write_5m_per_mtok, cache_write_1h_per_mtok, batch_multiplier,
                   long_context_threshold, long_context_multiplier, min_cacheable_tokens
            FROM model_prices WHERE price_book_id = $book ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$book", priceBookId);

        var prices = new List<ModelPrice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            prices.Add(new ModelPrice(
                Id: reader.GetString(0),
                PriceBookId: reader.GetString(1),
                ProviderId: reader.GetString(2),
                ModelPattern: reader.GetString(3),
                InputPerMTok: ParseMoney(reader.GetString(4))!.Value,
                OutputPerMTok: ParseMoney(reader.GetString(5))!.Value,
                CacheReadPerMTok: reader.IsDBNull(6) ? null : ParseMoney(reader.GetString(6)),
                CacheWrite5mPerMTok: reader.IsDBNull(7) ? null : ParseMoney(reader.GetString(7)),
                CacheWrite1hPerMTok: reader.IsDBNull(8) ? null : ParseMoney(reader.GetString(8)),
                BatchMultiplier: reader.IsDBNull(9) ? null : ParseMoney(reader.GetString(9)),
                LongContextThreshold: reader.IsDBNull(10) ? null : reader.GetInt32(10),
                LongContextMultiplier: reader.IsDBNull(11) ? null : ParseMoney(reader.GetString(11)),
                MinCacheableTokens: reader.IsDBNull(12) ? null : reader.GetInt32(12)));
        }

        return prices;
    }

    public async Task AppendModelCallAsync(ModelCallRecord call, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO model_calls
                (id, run_id, step, purpose, provider_id, model, request_digest,
                 input_tokens, cached_read_tokens, cache_write_tokens, output_tokens, reasoning_tokens,
                 price_book_id, price_row_id, cost_estimated_usd, cost_settled_usd, usage_incomplete,
                 latency_ms, attempts, created_at)
            VALUES
                ($id, $run, $step, $purpose, $provider, $model, $digest,
                 $input, $read, $write, $output, $reasoning,
                 $book, $row, $estimated, $settled, $incomplete,
                 $latency, $attempts, $created);
            """;
        command.Parameters.AddWithValue("$id", call.Id);
        command.Parameters.AddWithValue("$run", call.RunId);
        command.Parameters.AddWithValue("$step", call.Step);
        command.Parameters.AddWithValue("$purpose", EnumText(call.Purpose));
        command.Parameters.AddWithValue("$provider", call.ProviderId);
        command.Parameters.AddWithValue("$model", call.Model);
        command.Parameters.AddWithValue("$digest", call.RequestDigest);
        command.Parameters.AddWithValue("$input", call.InputTokens);
        command.Parameters.AddWithValue("$read", call.CachedReadTokens);
        command.Parameters.AddWithValue("$write", call.CacheWriteTokens);
        command.Parameters.AddWithValue("$output", call.OutputTokens);
        command.Parameters.AddWithValue("$reasoning", call.ReasoningTokens);
        command.Parameters.AddWithValue("$book", (object?)call.PriceBookId ?? DBNull.Value);
        command.Parameters.AddWithValue("$row", (object?)call.PriceRowId ?? DBNull.Value);
        command.Parameters.AddWithValue("$estimated", Money(call.CostEstimatedUsd));
        command.Parameters.AddWithValue("$settled", Money(call.CostSettledUsd));
        command.Parameters.AddWithValue("$incomplete", call.UsageIncomplete ? 1 : 0);
        command.Parameters.AddWithValue("$latency", call.LatencyMs);
        command.Parameters.AddWithValue("$attempts", call.Attempts);
        command.Parameters.AddWithValue("$created", ToText(call.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ModelCallRecord>> ListModelCallsAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, run_id, step, purpose, provider_id, model, request_digest,
                   input_tokens, cached_read_tokens, cache_write_tokens, output_tokens, reasoning_tokens,
                   price_book_id, price_row_id, cost_estimated_usd, cost_settled_usd, usage_incomplete,
                   latency_ms, attempts, created_at
            FROM model_calls WHERE run_id = $run ORDER BY step, rowid;
            """;
        command.Parameters.AddWithValue("$run", runId);

        var calls = new List<ModelCallRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            calls.Add(new ModelCallRecord(
                Id: reader.GetString(0),
                RunId: reader.GetString(1),
                Step: reader.GetInt32(2),
                Purpose: ParseEnum<ModelCallPurpose>(reader.GetString(3)),
                ProviderId: reader.GetString(4),
                Model: reader.GetString(5),
                RequestDigest: reader.GetString(6),
                InputTokens: reader.GetInt64(7),
                CachedReadTokens: reader.GetInt64(8),
                CacheWriteTokens: reader.GetInt64(9),
                OutputTokens: reader.GetInt64(10),
                ReasoningTokens: reader.GetInt64(11),
                PriceBookId: reader.IsDBNull(12) ? null : reader.GetString(12),
                PriceRowId: reader.IsDBNull(13) ? null : reader.GetString(13),
                CostEstimatedUsd: reader.IsDBNull(14) ? null : ParseMoney(reader.GetString(14)),
                CostSettledUsd: reader.IsDBNull(15) ? null : ParseMoney(reader.GetString(15)),
                UsageIncomplete: reader.GetInt32(16) != 0,
                LatencyMs: reader.GetInt64(17),
                Attempts: reader.GetInt32(18),
                CreatedAt: ToTime(reader.GetString(19))));
        }

        return calls;
    }

    public async Task<int> SettleModelCallsAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE model_calls
            SET cost_settled_usd = cost_estimated_usd
            WHERE run_id = $run AND cost_settled_usd IS NULL;
            """;
        command.Parameters.AddWithValue("$run", runId);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertRunCostSummaryAsync(
        RunCostSummary summary,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO run_cost_summary
                (run_id, calls, priced_calls, unpriced_calls, input_tokens, cached_read_tokens,
                 cache_write_tokens, output_tokens, reasoning_tokens, cost_estimated_usd, cost_settled_usd,
                 cost_compaction_usd, price_status, outcome, step_costs_json, tool_costs_json, created_at)
            VALUES
                ($run, $calls, $priced, $unpriced, $input, $read, $write, $output, $reasoning,
                 $estimated, $settled, $compaction, $status, $outcome, $steps, $tools, $created)
            ON CONFLICT(run_id) DO UPDATE SET
                calls = excluded.calls,
                priced_calls = excluded.priced_calls,
                unpriced_calls = excluded.unpriced_calls,
                input_tokens = excluded.input_tokens,
                cached_read_tokens = excluded.cached_read_tokens,
                cache_write_tokens = excluded.cache_write_tokens,
                output_tokens = excluded.output_tokens,
                reasoning_tokens = excluded.reasoning_tokens,
                cost_estimated_usd = excluded.cost_estimated_usd,
                cost_settled_usd = excluded.cost_settled_usd,
                cost_compaction_usd = excluded.cost_compaction_usd,
                price_status = excluded.price_status,
                outcome = excluded.outcome,
                step_costs_json = excluded.step_costs_json,
                tool_costs_json = excluded.tool_costs_json,
                created_at = excluded.created_at;
            """;
        command.Parameters.AddWithValue("$run", summary.RunId);
        command.Parameters.AddWithValue("$calls", summary.Calls);
        command.Parameters.AddWithValue("$priced", summary.PricedCalls);
        command.Parameters.AddWithValue("$unpriced", summary.UnpricedCalls);
        command.Parameters.AddWithValue("$input", summary.InputTokens);
        command.Parameters.AddWithValue("$read", summary.CachedReadTokens);
        command.Parameters.AddWithValue("$write", summary.CacheWriteTokens);
        command.Parameters.AddWithValue("$output", summary.OutputTokens);
        command.Parameters.AddWithValue("$reasoning", summary.ReasoningTokens);
        command.Parameters.AddWithValue("$estimated", Money(summary.CostEstimatedUsd));
        command.Parameters.AddWithValue("$settled", Money(summary.CostSettledUsd));
        command.Parameters.AddWithValue("$compaction", Money(summary.CostCompactionUsd));
        command.Parameters.AddWithValue("$status", summary.PriceStatus);
        command.Parameters.AddWithValue("$outcome", summary.Outcome);
        command.Parameters.AddWithValue("$steps", AgentTeamJson.Serialize(summary.Steps));
        command.Parameters.AddWithValue("$tools", AgentTeamJson.Serialize(summary.Tools));
        command.Parameters.AddWithValue("$created", ToText(summary.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<RunCostSummary?> GetRunCostSummaryAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT run_id, calls, priced_calls, unpriced_calls, input_tokens, cached_read_tokens,
                   cache_write_tokens, output_tokens, reasoning_tokens, cost_estimated_usd, cost_settled_usd,
                   cost_compaction_usd, price_status, outcome, step_costs_json, tool_costs_json, created_at
            FROM run_cost_summary WHERE run_id = $run;
            """;
        command.Parameters.AddWithValue("$run", runId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var steps = AgentTeamJson.Deserialize<List<StepCost>>(reader.GetString(14)) ?? [];
        var tools = AgentTeamJson.Deserialize<List<ToolCost>>(reader.GetString(15)) ?? [];

        return new RunCostSummary(
            RunId: reader.GetString(0),
            Calls: reader.GetInt32(1),
            PricedCalls: reader.GetInt32(2),
            UnpricedCalls: reader.GetInt32(3),
            InputTokens: reader.GetInt64(4),
            CachedReadTokens: reader.GetInt64(5),
            CacheWriteTokens: reader.GetInt64(6),
            OutputTokens: reader.GetInt64(7),
            ReasoningTokens: reader.GetInt64(8),
            CostEstimatedUsd: reader.IsDBNull(9) ? null : ParseMoney(reader.GetString(9)),
            CostSettledUsd: reader.IsDBNull(10) ? null : ParseMoney(reader.GetString(10)),
            CostCompactionUsd: ParseMoney(reader.GetString(11))!.Value,
            PriceStatus: reader.GetString(12),
            Outcome: reader.GetString(13),
            Steps: steps,
            Tools: tools,
            CreatedAt: ToTime(reader.GetString(16)));
    }

    public async Task CreateEvalSuiteAsync(EvalSuite suite, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO eval_suites (id, name, version, created_at, source_path, price_book_id, notes)
            VALUES ($id, $name, $version, $created, $source, $book, $notes);
            """;
        command.Parameters.AddWithValue("$id", suite.Id);
        command.Parameters.AddWithValue("$name", suite.Name);
        command.Parameters.AddWithValue("$version", suite.Version);
        command.Parameters.AddWithValue("$created", ToText(suite.CreatedAt));
        command.Parameters.AddWithValue("$source", suite.SourcePath);
        command.Parameters.AddWithValue("$book", (object?)suite.PriceBookId ?? DBNull.Value);
        command.Parameters.AddWithValue("$notes", (object?)suite.Notes ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<EvalSuite?> GetEvalSuiteAsync(string suiteId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, version, created_at, source_path, price_book_id, notes
            FROM eval_suites WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", suiteId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEvalSuite(reader) : null;
    }

    public async Task<IReadOnlyList<EvalSuite>> ListEvalSuitesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, version, created_at, source_path, price_book_id, notes
            FROM eval_suites ORDER BY created_at DESC, rowid DESC;
            """;

        var suites = new List<EvalSuite>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            suites.Add(ReadEvalSuite(reader));
        }

        return suites;
    }

    public async Task AppendEvalTaskAsync(EvalTask task, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO eval_tasks
                (id, suite_id, title, prompt, judge_kind, fixture_json, expect_json, allowed_tools_json,
                 max_cost_usd, max_duration_seconds, repeats, script, rubric, reference_answer)
            VALUES
                ($id, $suite, $title, $prompt, $judge, $fixture, $expect, $tools,
                 $cost, $duration, $repeats, $script, $rubric, $reference);
            """;
        command.Parameters.AddWithValue("$id", task.Id);
        command.Parameters.AddWithValue("$suite", task.SuiteId);
        command.Parameters.AddWithValue("$title", task.Title);
        command.Parameters.AddWithValue("$prompt", task.Prompt);
        command.Parameters.AddWithValue("$judge", EnumText(task.JudgeKind));
        command.Parameters.AddWithValue("$fixture", task.FixtureJson);
        command.Parameters.AddWithValue("$expect", task.ExpectJson);
        command.Parameters.AddWithValue("$tools", task.AllowedToolsJson);
        command.Parameters.AddWithValue("$cost", Money(task.MaxCostUsd));
        command.Parameters.AddWithValue("$duration", task.MaxDurationSeconds);
        command.Parameters.AddWithValue("$repeats", task.Repeats);
        command.Parameters.AddWithValue("$script", (object?)task.Script ?? DBNull.Value);
        command.Parameters.AddWithValue("$rubric", (object?)task.Rubric ?? DBNull.Value);
        command.Parameters.AddWithValue("$reference", (object?)task.ReferenceAnswer ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EvalTask>> ListEvalTasksAsync(
        string suiteId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, suite_id, title, prompt, judge_kind, fixture_json, expect_json, allowed_tools_json,
                   max_cost_usd, max_duration_seconds, repeats, script, rubric, reference_answer
            FROM eval_tasks WHERE suite_id = $suite ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$suite", suiteId);

        var tasks = new List<EvalTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tasks.Add(new EvalTask(
                Id: reader.GetString(0),
                SuiteId: reader.GetString(1),
                Title: reader.GetString(2),
                Prompt: reader.GetString(3),
                JudgeKind: ParseEnum<EvalJudgeKind>(reader.GetString(4)),
                FixtureJson: reader.GetString(5),
                ExpectJson: reader.GetString(6),
                AllowedToolsJson: reader.GetString(7),
                MaxCostUsd: ParseMoney(reader.GetString(8))!.Value,
                MaxDurationSeconds: reader.GetInt32(9),
                Repeats: reader.GetInt32(10),
                Script: reader.IsDBNull(11) ? null : reader.GetString(11),
                Rubric: reader.IsDBNull(12) ? null : reader.GetString(12),
                ReferenceAnswer: reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return tasks;
    }

    public async Task CreateEvalRunAsync(EvalRun evalRun, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO eval_runs
                (id, suite_id, suite_version, provider_id, model, toolset_hash, price_book_id,
                 config_digest, repeats, task_count, started_at, ended_at)
            VALUES
                ($id, $suite, $version, $provider, $model, $tools, $book,
                 $digest, $repeats, $tasks, $started, $ended);
            """;
        BindEvalRun(command, evalRun);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateEvalRunAsync(EvalRun evalRun, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE eval_runs SET ended_at = $ended, task_count = $tasks
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", evalRun.Id);
        command.Parameters.AddWithValue("$tasks", evalRun.TaskCount);
        command.Parameters.AddWithValue("$ended", (object?)ToText(evalRun.EndedAt) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<EvalRun?> GetEvalRunAsync(string evalRunId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, suite_id, suite_version, provider_id, model, toolset_hash, price_book_id,
                   config_digest, repeats, task_count, started_at, ended_at
            FROM eval_runs WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", evalRunId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEvalRun(reader) : null;
    }

    public async Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(
        string? suiteId = null,
        string? providerId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var clauses = new List<string>();
        if (suiteId is not null)
        {
            clauses.Add("suite_id = $suite");
            command.Parameters.AddWithValue("$suite", suiteId);
        }

        if (providerId is not null)
        {
            clauses.Add("provider_id = $provider");
            command.Parameters.AddWithValue("$provider", providerId);
        }

        if (from is not null)
        {
            clauses.Add("started_at >= $from");
            command.Parameters.AddWithValue("$from", ToText(from.Value));
        }

        if (to is not null)
        {
            clauses.Add("started_at <= $to");
            command.Parameters.AddWithValue("$to", ToText(to.Value));
        }

        var where = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses) + " ";
        command.CommandText =
            $"""
            SELECT id, suite_id, suite_version, provider_id, model, toolset_hash, price_book_id,
                   config_digest, repeats, task_count, started_at, ended_at
            FROM eval_runs {where}ORDER BY started_at;
            """;

        var runs = new List<EvalRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(ReadEvalRun(reader));
        }

        return runs;
    }

    public async Task AppendEvalAttemptAsync(EvalAttempt attempt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO eval_attempts
                (id, eval_run_id, task_id, attempt, run_id, passed, judge_kind, is_gate,
                 summary, output_ref, cost_usd, steps, duration_ms, error, unpriced_calls)
            VALUES
                ($id, $run, $task, $attempt, $agentRun, $passed, $judge, $gate,
                 $summary, $output, $cost, $steps, $duration, $error, $unpriced);
            """;
        command.Parameters.AddWithValue("$id", attempt.Id);
        command.Parameters.AddWithValue("$run", attempt.EvalRunId);
        command.Parameters.AddWithValue("$task", attempt.TaskId);
        command.Parameters.AddWithValue("$attempt", attempt.Attempt);
        command.Parameters.AddWithValue("$agentRun", attempt.RunId);
        command.Parameters.AddWithValue("$passed", attempt.Passed ? 1 : 0);
        command.Parameters.AddWithValue("$judge", EnumText(attempt.JudgeKind));
        command.Parameters.AddWithValue("$gate", attempt.IsGate ? 1 : 0);
        command.Parameters.AddWithValue("$summary", attempt.Summary);
        command.Parameters.AddWithValue("$output", (object?)attempt.OutputRef ?? DBNull.Value);
        command.Parameters.AddWithValue("$cost", Money(attempt.CostUsd));
        command.Parameters.AddWithValue("$steps", attempt.Steps);
        command.Parameters.AddWithValue("$duration", attempt.DurationMs);
        command.Parameters.AddWithValue("$error", (object?)attempt.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$unpriced", attempt.UnpricedCalls);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EvalAttempt>> ListEvalAttemptsAsync(
        string evalRunId,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = taskId is null
            ? """
              SELECT id, eval_run_id, task_id, attempt, run_id, passed, judge_kind, is_gate,
                     summary, output_ref, cost_usd, steps, duration_ms, error, unpriced_calls
              FROM eval_attempts WHERE eval_run_id = $run ORDER BY task_id, attempt;
              """
            : """
              SELECT id, eval_run_id, task_id, attempt, run_id, passed, judge_kind, is_gate,
                     summary, output_ref, cost_usd, steps, duration_ms, error, unpriced_calls
              FROM eval_attempts WHERE eval_run_id = $run AND task_id = $task ORDER BY attempt;
              """;
        command.Parameters.AddWithValue("$run", evalRunId);
        if (taskId is not null)
        {
            command.Parameters.AddWithValue("$task", taskId);
        }

        var attempts = new List<EvalAttempt>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attempts.Add(new EvalAttempt(
                Id: reader.GetString(0),
                EvalRunId: reader.GetString(1),
                TaskId: reader.GetString(2),
                Attempt: reader.GetInt32(3),
                RunId: reader.GetString(4),
                Passed: reader.GetInt32(5) != 0,
                JudgeKind: ParseEnum<EvalJudgeKind>(reader.GetString(6)),
                IsGate: reader.GetInt32(7) != 0,
                Summary: reader.GetString(8),
                OutputRef: reader.IsDBNull(9) ? null : reader.GetString(9),
                CostUsd: reader.IsDBNull(10) ? null : ParseMoney(reader.GetString(10)),
                Steps: reader.GetInt32(11),
                DurationMs: reader.GetInt64(12),
                Error: reader.IsDBNull(13) ? null : reader.GetString(13),
                UnpricedCalls: reader.GetInt32(14)));
        }

        return attempts;
    }

    public async Task UpsertEvalTaskResultAsync(
        EvalTaskResult result,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO eval_task_results
                (id, eval_run_id, task_id, attempts, passed_attempts, pass_all, success,
                 avg_cost_usd, avg_steps, unpriced_calls, judge_kind, is_gate)
            VALUES
                ($id, $run, $task, $attempts, $passed, $passAll, $success,
                 $cost, $steps, $unpriced, $judge, $gate)
            ON CONFLICT(eval_run_id, task_id) DO UPDATE SET
                attempts = excluded.attempts,
                passed_attempts = excluded.passed_attempts,
                pass_all = excluded.pass_all,
                success = excluded.success,
                avg_cost_usd = excluded.avg_cost_usd,
                avg_steps = excluded.avg_steps,
                unpriced_calls = excluded.unpriced_calls,
                judge_kind = excluded.judge_kind,
                is_gate = excluded.is_gate;
            """;
        command.Parameters.AddWithValue("$id", result.Id);
        command.Parameters.AddWithValue("$run", result.EvalRunId);
        command.Parameters.AddWithValue("$task", result.TaskId);
        command.Parameters.AddWithValue("$attempts", result.Attempts);
        command.Parameters.AddWithValue("$passed", result.PassedAttempts);
        command.Parameters.AddWithValue("$passAll", result.PassAll ? 1 : 0);
        command.Parameters.AddWithValue("$success", result.Success ? 1 : 0);
        command.Parameters.AddWithValue("$cost", Money(result.AvgCostUsd));
        command.Parameters.AddWithValue("$steps", result.AvgSteps);
        command.Parameters.AddWithValue("$unpriced", result.UnpricedCalls);
        command.Parameters.AddWithValue("$judge", EnumText(result.JudgeKind));
        command.Parameters.AddWithValue("$gate", result.IsGate ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EvalTaskResult>> ListEvalTaskResultsAsync(
        string evalRunId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, eval_run_id, task_id, attempts, passed_attempts, pass_all, success,
                   avg_cost_usd, avg_steps, unpriced_calls, judge_kind, is_gate
            FROM eval_task_results WHERE eval_run_id = $run ORDER BY task_id;
            """;
        command.Parameters.AddWithValue("$run", evalRunId);

        var results = new List<EvalTaskResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new EvalTaskResult(
                Id: reader.GetString(0),
                EvalRunId: reader.GetString(1),
                TaskId: reader.GetString(2),
                Attempts: reader.GetInt32(3),
                PassedAttempts: reader.GetInt32(4),
                PassAll: reader.GetInt32(5) != 0,
                Success: reader.GetInt32(6) != 0,
                AvgCostUsd: reader.IsDBNull(7) ? null : ParseMoney(reader.GetString(7)),
                AvgSteps: reader.GetDouble(8),
                UnpricedCalls: reader.GetInt32(9),
                JudgeKind: ParseEnum<EvalJudgeKind>(reader.GetString(10)),
                IsGate: reader.GetInt32(11) != 0));
        }

        return results;
    }

    private async Task<IReadOnlyList<Item>> QueryItemsAsync(
        string runId,
        bool activeOnly,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = activeOnly
            ? $"SELECT {ItemColumns} FROM items WHERE run_id = $rid AND context_status = 'active' ORDER BY seq;"
            : $"SELECT {ItemColumns} FROM items WHERE run_id = $rid ORDER BY seq;";
        command.Parameters.AddWithValue("$rid", runId);

        var items = new List<Item>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new Item(
                Id: reader.GetString(0),
                RunId: reader.GetString(1),
                Seq: reader.GetInt64(2),
                Role: reader.GetString(3),
                Kind: ParseEnum<ItemKind>(reader.GetString(4)),
                PayloadJson: reader.GetString(5),
                PayloadVersion: reader.GetInt32(6),
                TokenEstimate: reader.GetInt32(7),
                AgentId: reader.GetString(8),
                OriginInvocationId: reader.IsDBNull(9) ? null : reader.GetString(9),
                ContextStatus: ParseEnum<ItemContextStatus>(reader.GetString(10)),
                CompactedByItemId: reader.IsDBNull(11) ? null : reader.GetString(11),
                CreatedAt: ToTime(reader.GetString(12))));
        }

        return items;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };

        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;", cancellationToken)
            .ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Run>> ReadRunsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var runs = new List<Run>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(ReadRun(reader));
        }

        return runs;
    }

    private static EvalSuite ReadEvalSuite(SqliteDataReader reader)
    {
        return new EvalSuite(
            Id: reader.GetString(0),
            Name: reader.GetString(1),
            Version: reader.GetString(2),
            CreatedAt: ToTime(reader.GetString(3)),
            SourcePath: reader.GetString(4),
            PriceBookId: reader.IsDBNull(5) ? null : reader.GetString(5),
            Notes: reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    private static EvalRun ReadEvalRun(SqliteDataReader reader)
    {
        return new EvalRun(
            Id: reader.GetString(0),
            SuiteId: reader.GetString(1),
            SuiteVersion: reader.GetString(2),
            ProviderId: reader.GetString(3),
            Model: reader.GetString(4),
            ToolsetHash: reader.GetString(5),
            PriceBookId: reader.IsDBNull(6) ? null : reader.GetString(6),
            ConfigDigest: reader.GetString(7),
            Repeats: reader.GetInt32(8),
            TaskCount: reader.GetInt32(9),
            StartedAt: ToTime(reader.GetString(10)),
            EndedAt: reader.IsDBNull(11) ? null : ToTime(reader.GetString(11)));
    }

    private static void BindEvalRun(SqliteCommand command, EvalRun evalRun)
    {
        command.Parameters.AddWithValue("$id", evalRun.Id);
        command.Parameters.AddWithValue("$suite", evalRun.SuiteId);
        command.Parameters.AddWithValue("$version", evalRun.SuiteVersion);
        command.Parameters.AddWithValue("$provider", evalRun.ProviderId);
        command.Parameters.AddWithValue("$model", evalRun.Model);
        command.Parameters.AddWithValue("$tools", evalRun.ToolsetHash);
        command.Parameters.AddWithValue("$book", (object?)evalRun.PriceBookId ?? DBNull.Value);
        command.Parameters.AddWithValue("$digest", evalRun.ConfigDigest);
        command.Parameters.AddWithValue("$repeats", evalRun.Repeats);
        command.Parameters.AddWithValue("$tasks", evalRun.TaskCount);
        command.Parameters.AddWithValue("$started", ToText(evalRun.StartedAt));
        command.Parameters.AddWithValue("$ended", (object?)ToText(evalRun.EndedAt) ?? DBNull.Value);
    }

    private static Session ReadSession(SqliteDataReader reader)
    {
        return new Session(
            Id: reader.GetString(0),
            Title: reader.GetString(1),
            WorkspaceRoot: reader.GetString(2),
            CreatedAt: ToTime(reader.GetString(3)),
            UpdatedAt: ToTime(reader.GetString(4)),
            Archived: reader.GetInt32(5) != 0,
            LastEventSeq: reader.GetInt64(6));
    }

    private static Run ReadRun(SqliteDataReader reader)
    {
        return new Run(
            Id: reader.GetString(0),
            SessionId: reader.GetString(1),
            Status: ParseEnum<RunStatus>(reader.GetString(4)),
            StartedAt: ToTime(reader.GetString(6)),
            EndedAt: reader.IsDBNull(7) ? null : ToTime(reader.GetString(7)),
            StopReason: ParseEnum<StopReason>(reader.GetString(5)),
            Steps: reader.GetInt32(8),
            TokensIn: reader.GetInt64(9),
            TokensOut: reader.GetInt64(10),
            CostEstimate: decimal.Parse(reader.GetString(11), CultureInfo.InvariantCulture),
            AgentId: reader.GetString(3),
            ParentRunId: reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static void BindRun(SqliteCommand command, Run run)
    {
        command.Parameters.AddWithValue("$id", run.Id);
        command.Parameters.AddWithValue("$sid", run.SessionId);
        command.Parameters.AddWithValue("$parent", (object?)run.ParentRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$agent", run.AgentId);
        command.Parameters.AddWithValue("$status", EnumText(run.Status));
        command.Parameters.AddWithValue("$stop", EnumText(run.StopReason));
        command.Parameters.AddWithValue("$started", ToText(run.StartedAt));
        command.Parameters.AddWithValue("$ended", (object?)ToText(run.EndedAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$steps", run.Steps);
        command.Parameters.AddWithValue("$tin", run.TokensIn);
        command.Parameters.AddWithValue("$tout", run.TokensOut);
        command.Parameters.AddWithValue("$cost", run.CostEstimate.ToString(CultureInfo.InvariantCulture));
    }

    private static void BindApproval(SqliteCommand command, Approval approval)
    {
        command.Parameters.AddWithValue("$id", approval.Id);
        command.Parameters.AddWithValue("$rid", approval.RunId);
        command.Parameters.AddWithValue("$tool", approval.Tool);
        command.Parameters.AddWithValue("$risk", EnumText(approval.Risk));
        command.Parameters.AddWithValue("$scopeTool", approval.Scope.ToolName);
        command.Parameters.AddWithValue("$scopePath", approval.Scope.PathScope);
        command.Parameters.AddWithValue("$scopeOp", approval.Scope.Operation);
        command.Parameters.AddWithValue("$args", approval.ArgumentsJson);
        command.Parameters.AddWithValue("$hash", approval.ArgumentsHash);
        command.Parameters.AddWithValue("$decision", EnumText(approval.Decision));
        command.Parameters.AddWithValue("$requested", ToText(approval.RequestedAt));
        command.Parameters.AddWithValue("$decided", (object?)ToText(approval.DecidedAt) ?? DBNull.Value);
    }

    private static string EnumText<T>(T value)
        where T : struct, Enum
    {
        return JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    }

    /// <summary>金额统一按不变量字符串存取，避免浮点误差。</summary>
    private static object Money(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static object Money(decimal? value) => value is null ? DBNull.Value : Money(value.Value);

    private static decimal? ParseMoney(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static T ParseEnum<T>(string value)
        where T : struct, Enum
    {
        return Enum.Parse<T>(value, ignoreCase: true);
    }

    private static string ToText(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    private static string? ToText(DateTimeOffset? value)
    {
        return value is null ? null : ToText(value.Value);
    }

    private static DateTimeOffset ToTime(string value)
    {
        return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }
}
