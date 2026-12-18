using Microsoft.Data.Sqlite;

namespace AgentTeam.Storage;

/// <summary>
/// 基于 PRAGMA user_version 的顺序迁移。新增版本时只追加一条迁移，不改历史脚本。
/// </summary>
internal static class StorageSchema
{
    public const int LatestVersion = 4;

    private static readonly IReadOnlyList<(int Version, string Sql)> Migrations =
    [
        (1, V1),
        (2, V2),
        (3, V3),
        (4, V4)
    ];

    public static async Task<int> MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var current = await GetVersionAsync(connection, cancellationToken).ConfigureAwait(false);

        foreach (var (version, sql) in Migrations)
        {
            if (version <= current)
            {
                continue;
            }

            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var bump = connection.CreateCommand())
            {
                bump.Transaction = transaction;
                bump.CommandText = $"PRAGMA user_version = {version};";
                await bump.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            current = version;
        }

        return current;
    }

    public static async Task<int> GetVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value);
    }

    private const string V1 = """
        CREATE TABLE sessions (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            workspace_root TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            archived INTEGER NOT NULL DEFAULT 0,
            last_event_seq INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE runs (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            parent_run_id TEXT NULL,
            agent_id TEXT NOT NULL,
            status TEXT NOT NULL,
            stop_reason TEXT NOT NULL,
            started_at TEXT NOT NULL,
            ended_at TEXT NULL,
            steps INTEGER NOT NULL,
            tokens_in INTEGER NOT NULL,
            tokens_out INTEGER NOT NULL,
            cost_estimate TEXT NOT NULL
        );
        CREATE INDEX ix_runs_session ON runs(session_id);
        CREATE INDEX ix_runs_status ON runs(status);

        CREATE TABLE items (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            seq INTEGER NOT NULL,
            role TEXT NOT NULL,
            kind TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            payload_version INTEGER NOT NULL,
            token_est INTEGER NOT NULL,
            agent_id TEXT NOT NULL,
            origin_invocation_id TEXT NULL,
            context_status TEXT NOT NULL,
            compacted_by_item_id TEXT NULL,
            created_at TEXT NOT NULL,
            UNIQUE(run_id, seq)
        );
        CREATE INDEX ix_items_run ON items(run_id, seq);

        CREATE TABLE tool_invocations (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            item_id TEXT NOT NULL,
            approval_id TEXT NULL,
            tool TEXT NOT NULL,
            args_json TEXT NOT NULL,
            risk TEXT NOT NULL,
            decision TEXT NOT NULL,
            outcome TEXT NOT NULL,
            attempt INTEGER NOT NULL,
            duration_ms INTEGER NOT NULL,
            exit_code INTEGER NULL,
            error_code TEXT NULL,
            output_ref TEXT NULL
        );
        CREATE INDEX ix_invocations_run ON tool_invocations(run_id);

        CREATE TABLE approvals (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            tool TEXT NOT NULL,
            risk TEXT NOT NULL,
            scope_tool TEXT NOT NULL,
            scope_path TEXT NOT NULL,
            scope_operation TEXT NOT NULL,
            args_json TEXT NOT NULL,
            args_hash TEXT NOT NULL,
            decision TEXT NOT NULL,
            requested_at TEXT NOT NULL,
            decided_at TEXT NULL
        );
        CREATE INDEX ix_approvals_run ON approvals(run_id);

        CREATE TABLE events (
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            seq INTEGER NOT NULL,
            run_id TEXT NOT NULL,
            agent_id TEXT NOT NULL,
            type TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            payload_version INTEGER NOT NULL,
            ts TEXT NOT NULL,
            PRIMARY KEY (session_id, seq)
        );
        CREATE INDEX ix_events_run ON events(run_id);

        CREATE TABLE artifacts (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            relative_path TEXT NOT NULL,
            bytes INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            preview TEXT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_artifacts_run ON artifacts(run_id);

        CREATE TABLE checkpoints (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            seq INTEGER NOT NULL,
            state_json TEXT NOT NULL,
            context_digest TEXT NOT NULL
        );
        CREATE INDEX ix_checkpoints_run ON checkpoints(run_id, seq);

        CREATE TABLE settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    private const string V2 = """
        CREATE TABLE change_sets (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL UNIQUE REFERENCES runs(id) ON DELETE CASCADE,
            session_id TEXT NOT NULL,
            status TEXT NOT NULL,
            file_count INTEGER NOT NULL,
            added_lines INTEGER NOT NULL,
            deleted_lines INTEGER NOT NULL,
            bytes INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            reviewed_at TEXT NULL,
            review_note TEXT NULL
        );
        CREATE INDEX ix_change_sets_session ON change_sets(session_id);

        CREATE TABLE change_set_files (
            id TEXT PRIMARY KEY,
            change_set_id TEXT NOT NULL REFERENCES change_sets(id) ON DELETE CASCADE,
            path TEXT NOT NULL,
            operation TEXT NOT NULL,
            existed_before INTEGER NOT NULL,
            snapshot_ref TEXT NULL,
            before_hash TEXT NULL,
            after_hash TEXT NOT NULL,
            added_lines INTEGER NOT NULL,
            deleted_lines INTEGER NOT NULL,
            bytes INTEGER NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_change_set_files_set ON change_set_files(change_set_id);
        """;

    private const string V3 = """
        CREATE TABLE price_books (
            id TEXT PRIMARY KEY,
            effective_from TEXT NOT NULL,
            currency TEXT NOT NULL,
            source_url TEXT NOT NULL,
            verified_at TEXT NOT NULL,
            notes TEXT NULL
        );

        CREATE TABLE model_prices (
            id TEXT PRIMARY KEY,
            price_book_id TEXT NOT NULL REFERENCES price_books(id) ON DELETE CASCADE,
            provider_id TEXT NOT NULL,
            model_pattern TEXT NOT NULL,
            input_per_mtok TEXT NOT NULL,
            output_per_mtok TEXT NOT NULL,
            cache_read_per_mtok TEXT NULL,
            cache_write_5m_per_mtok TEXT NULL,
            cache_write_1h_per_mtok TEXT NULL,
            batch_multiplier TEXT NULL,
            long_context_threshold INTEGER NULL,
            long_context_multiplier TEXT NULL,
            min_cacheable_tokens INTEGER NULL,
            UNIQUE(price_book_id, provider_id, model_pattern)
        );
        CREATE INDEX ix_model_prices_book ON model_prices(price_book_id, provider_id);

        CREATE TABLE model_calls (
            id TEXT PRIMARY KEY,
            run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            step INTEGER NOT NULL,
            purpose TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            model TEXT NOT NULL,
            request_digest TEXT NOT NULL,
            input_tokens INTEGER NOT NULL,
            cached_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL,
            reasoning_tokens INTEGER NOT NULL DEFAULT 0,
            price_book_id TEXT NULL,
            price_row_id TEXT NULL,
            cost_estimated_usd TEXT NULL,
            cost_settled_usd TEXT NULL,
            usage_incomplete INTEGER NOT NULL DEFAULT 0,
            latency_ms INTEGER NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_model_calls_run ON model_calls(run_id);

        ALTER TABLE tool_invocations ADD COLUMN step INTEGER NOT NULL DEFAULT 0;

        CREATE TABLE run_cost_summary (
            run_id TEXT PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
            calls INTEGER NOT NULL,
            priced_calls INTEGER NOT NULL,
            unpriced_calls INTEGER NOT NULL,
            input_tokens INTEGER NOT NULL,
            cached_read_tokens INTEGER NOT NULL,
            cache_write_tokens INTEGER NOT NULL,
            output_tokens INTEGER NOT NULL,
            reasoning_tokens INTEGER NOT NULL,
            cost_estimated_usd TEXT NULL,
            cost_settled_usd TEXT NULL,
            cost_compaction_usd TEXT NOT NULL,
            price_status TEXT NOT NULL,
            outcome TEXT NOT NULL,
            step_costs_json TEXT NOT NULL,
            tool_costs_json TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        """;

    private const string V4 = """
        CREATE TABLE eval_suites (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            version TEXT NOT NULL,
            created_at TEXT NOT NULL,
            source_path TEXT NOT NULL,
            price_book_id TEXT NULL,
            notes TEXT NULL,
            UNIQUE(name, version)
        );

        CREATE TABLE eval_tasks (
            id TEXT NOT NULL,
            suite_id TEXT NOT NULL REFERENCES eval_suites(id) ON DELETE CASCADE,
            title TEXT NOT NULL,
            prompt TEXT NOT NULL,
            judge_kind TEXT NOT NULL,
            fixture_json TEXT NOT NULL,
            expect_json TEXT NOT NULL,
            allowed_tools_json TEXT NOT NULL,
            max_cost_usd TEXT NOT NULL,
            max_duration_seconds INTEGER NOT NULL,
            repeats INTEGER NOT NULL,
            script TEXT NULL,
            rubric TEXT NULL,
            reference_answer TEXT NULL,
            PRIMARY KEY (suite_id, id)
        );

        CREATE TABLE eval_runs (
            id TEXT PRIMARY KEY,
            suite_id TEXT NOT NULL,
            suite_version TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            model TEXT NOT NULL,
            toolset_hash TEXT NOT NULL,
            price_book_id TEXT NULL,
            config_digest TEXT NOT NULL,
            repeats INTEGER NOT NULL,
            task_count INTEGER NOT NULL,
            started_at TEXT NOT NULL,
            ended_at TEXT NULL
        );
        CREATE INDEX ix_eval_runs_suite ON eval_runs(suite_id, suite_version, started_at);

        CREATE TABLE eval_attempts (
            id TEXT PRIMARY KEY,
            eval_run_id TEXT NOT NULL REFERENCES eval_runs(id) ON DELETE CASCADE,
            task_id TEXT NOT NULL,
            attempt INTEGER NOT NULL,
            run_id TEXT NOT NULL,
            passed INTEGER NOT NULL,
            judge_kind TEXT NOT NULL,
            is_gate INTEGER NOT NULL,
            summary TEXT NOT NULL,
            output_ref TEXT NULL,
            cost_usd TEXT NULL,
            steps INTEGER NOT NULL,
            duration_ms INTEGER NOT NULL,
            error TEXT NULL,
            unpriced_calls INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_eval_attempts_run ON eval_attempts(eval_run_id, task_id);

        CREATE TABLE eval_task_results (
            id TEXT PRIMARY KEY,
            eval_run_id TEXT NOT NULL REFERENCES eval_runs(id) ON DELETE CASCADE,
            task_id TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            passed_attempts INTEGER NOT NULL,
            pass_all INTEGER NOT NULL,
            success INTEGER NOT NULL,
            avg_cost_usd TEXT NULL,
            avg_steps REAL NOT NULL,
            unpriced_calls INTEGER NOT NULL,
            judge_kind TEXT NOT NULL,
            is_gate INTEGER NOT NULL,
            UNIQUE(eval_run_id, task_id)
        );
        """;
}
