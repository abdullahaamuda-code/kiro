using Microsoft.Data.Sqlite;

namespace PersonalPcAgent.Memory.Migrations;

public sealed record SchemaMigration(int Version, string Name, string Sql);

/// <summary>
/// Applies ordered transactional SQLite schema migrations.
/// </summary>
public sealed class MigrationRunner
{
    private readonly SqliteConnectionFactory _connectionFactory;

    private static readonly IReadOnlyList<SchemaMigration> Migrations =
    [
        new SchemaMigration(1, "001_InitialSchema", InitialSchemaSql),
        new SchemaMigration(2, "002_SessionSearchIndex", SessionSearchIndexSql)
    ];

    public MigrationRunner(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<int> ApplyMigrationsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);

        await using (var initCmd = conn.CreateCommand())
        {
            initCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    applied_at_utc TEXT NOT NULL
                );
                """;
            await initCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var applied = new HashSet<int>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.CommandText = "SELECT version FROM schema_migrations;";
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetInt32(0));
            }
        }

        var count = 0;
        foreach (var migration in Migrations.OrderBy(m => m.Version))
        {
            if (applied.Contains(migration.Version))
            {
                continue;
            }

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
            try
            {
                await using var applyCmd = conn.CreateCommand();
                applyCmd.Transaction = tx;
                applyCmd.CommandText = migration.Sql;
                await applyCmd.ExecuteNonQueryAsync(cancellationToken);

                await using var recordCmd = conn.CreateCommand();
                recordCmd.Transaction = tx;
                recordCmd.CommandText = """
                    INSERT INTO schema_migrations (version, name, applied_at_utc)
                    VALUES ($version, $name, $applied_at);
                    """;
                recordCmd.Parameters.AddWithValue("$version", migration.Version);
                recordCmd.Parameters.AddWithValue("$name", migration.Name);
                recordCmd.Parameters.AddWithValue("$applied_at", DateTimeOffset.UtcNow.ToString("O"));
                await recordCmd.ExecuteNonQueryAsync(cancellationToken);

                await tx.CommitAsync(cancellationToken);
                count++;
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
                throw;
            }
        }

        return count;
    }

    private const string InitialSchemaSql = """
        CREATE TABLE workspaces (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            kind TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            status TEXT NOT NULL DEFAULT 'Active',
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE TABLE workspace_roots (
            id TEXT PRIMARY KEY,
            workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
            canonical_path TEXT NOT NULL,
            permission_profile TEXT NOT NULL DEFAULT 'ReadOnly',
            include_rules_json TEXT NOT NULL,
            exclude_rules_json TEXT NOT NULL,
            registered_at_utc TEXT NOT NULL
        );
        CREATE INDEX idx_workspace_roots_workspace ON workspace_roots(workspace_id);

        CREATE TABLE sessions (
            id TEXT PRIMARY KEY,
            started_at_utc TEXT NOT NULL,
            ended_at_utc TEXT NULL,
            status TEXT NOT NULL,
            mode TEXT NOT NULL,
            primary_workspace_id TEXT NULL REFERENCES workspaces(id) ON DELETE SET NULL,
            pinned_workspace_id TEXT NULL REFERENCES workspaces(id) ON DELETE SET NULL,
            summary_id TEXT NULL,
            retention_days INTEGER NOT NULL DEFAULT 30
        );
        CREATE INDEX idx_sessions_started ON sessions(started_at_utc DESC);

        CREATE TABLE session_events (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            timestamp_utc TEXT NOT NULL,
            event_type TEXT NOT NULL,
            source TEXT NOT NULL,
            workspace_id TEXT NULL REFERENCES workspaces(id) ON DELETE SET NULL,
            redacted_payload_json TEXT NOT NULL
        );
        CREATE INDEX idx_session_events_session ON session_events(session_id, timestamp_utc);

        CREATE TABLE session_summaries (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL UNIQUE REFERENCES sessions(id) ON DELETE CASCADE,
            summary_text TEXT NOT NULL,
            associated_workspaces_json TEXT NOT NULL,
            referenced_tasks_json TEXT NOT NULL,
            created_at_utc TEXT NOT NULL
        );

        CREATE TABLE memories (
            id TEXT PRIMARY KEY,
            scope_type TEXT NOT NULL,
            scope_id TEXT NULL,
            category TEXT NOT NULL,
            content TEXT NOT NULL,
            source_type TEXT NOT NULL,
            source_id TEXT NULL,
            confidence REAL NOT NULL DEFAULT 1.0,
            sensitivity TEXT NOT NULL DEFAULT 'Internal',
            status TEXT NOT NULL DEFAULT 'Candidate',
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            last_confirmed_at_utc TEXT NULL
        );
        CREATE INDEX idx_memories_scope ON memories(scope_type, scope_id, status);

        CREATE VIRTUAL TABLE memories_fts USING fts5(
            memory_id UNINDEXED,
            scope_id UNINDEXED,
            content,
            tokenize='unicode61'
        );

        CREATE TRIGGER memories_ai AFTER INSERT ON memories WHEN new.status != 'Deleted' BEGIN
            INSERT INTO memories_fts(memory_id, scope_id, content) VALUES (new.id, COALESCE(new.scope_id, ''), new.content);
        END;

        CREATE TRIGGER memories_ad AFTER DELETE ON memories BEGIN
            DELETE FROM memories_fts WHERE memory_id = old.id;
        END;

        CREATE TRIGGER memories_au AFTER UPDATE ON memories BEGIN
            DELETE FROM memories_fts WHERE memory_id = old.id;
            INSERT INTO memories_fts(memory_id, scope_id, content)
            SELECT new.id, COALESCE(new.scope_id, ''), new.content WHERE new.status != 'Deleted';
        END;

        CREATE TABLE decisions (
            id TEXT PRIMARY KEY,
            workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
            title TEXT NOT NULL,
            decision TEXT NOT NULL,
            rationale TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'Active',
            source_session_id TEXT NULL REFERENCES sessions(id) ON DELETE SET NULL,
            supersedes_id TEXT NULL REFERENCES decisions(id) ON DELETE SET NULL,
            created_at_utc TEXT NOT NULL
        );

        CREATE TABLE documents (
            id TEXT PRIMARY KEY,
            workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
            canonical_path TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            metadata_json TEXT NOT NULL,
            indexed_at_utc TEXT NOT NULL,
            exclusion_status TEXT NOT NULL DEFAULT 'Included'
        );

        CREATE TABLE tasks (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            original_instruction TEXT NOT NULL,
            status TEXT NOT NULL,
            primary_workspace_id TEXT NULL REFERENCES workspaces(id) ON DELETE SET NULL,
            related_workspaces_json TEXT NOT NULL,
            plan_version INTEGER NOT NULL DEFAULT 1,
            background_capable INTEGER NOT NULL DEFAULT 0,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            checkpoint_json TEXT NULL,
            outcome_summary TEXT NULL
        );
        CREATE INDEX idx_tasks_status ON tasks(status, updated_at_utc DESC);

        CREATE TABLE task_steps (
            id TEXT PRIMARY KEY,
            task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            step_order INTEGER NOT NULL,
            operation_id TEXT NOT NULL,
            tool_name TEXT NOT NULL,
            input_json TEXT NOT NULL,
            status TEXT NOT NULL,
            required_permission TEXT NOT NULL,
            approval_state TEXT NULL,
            result_json TEXT NULL,
            verification_result TEXT NULL,
            started_at_utc TEXT NULL,
            completed_at_utc TEXT NULL
        );
        CREATE INDEX idx_task_steps_task ON task_steps(task_id, step_order);

        CREATE TABLE activity_events (
            id TEXT PRIMARY KEY,
            session_id TEXT NULL,
            task_id TEXT NULL,
            action_id TEXT NULL,
            timestamp_utc TEXT NOT NULL,
            event_type TEXT NOT NULL,
            severity TEXT NOT NULL DEFAULT 'Info',
            redacted_payload_json TEXT NOT NULL
        );
        CREATE INDEX idx_activity_events_time ON activity_events(timestamp_utc DESC);

        CREATE TABLE provider_profiles (
            id TEXT PRIMARY KEY,
            provider_type TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            settings_json TEXT NOT NULL,
            capabilities_json TEXT NOT NULL,
            health_status TEXT NOT NULL DEFAULT 'Unknown',
            updated_at_utc TEXT NOT NULL
        );
        """;

    private const string SessionSearchIndexSql = """
        CREATE VIRTUAL TABLE IF NOT EXISTS session_events_fts USING fts5(
            event_id UNINDEXED,
            session_id UNINDEXED,
            event_type UNINDEXED,
            content_text,
            tokenize='unicode61'
        );

        CREATE TRIGGER IF NOT EXISTS session_events_ai AFTER INSERT ON session_events
        WHEN new.event_type IN ('UserInput', 'AgentReply')
        BEGIN
            INSERT INTO session_events_fts(event_id, session_id, event_type, content_text)
            VALUES (
                new.id,
                new.session_id,
                new.event_type,
                COALESCE(json_extract(new.redacted_payload_json, '$.text'), '')
            );
        END;

        CREATE TRIGGER IF NOT EXISTS session_events_ad AFTER DELETE ON session_events
        WHEN old.event_type IN ('UserInput', 'AgentReply')
        BEGIN
            DELETE FROM session_events_fts WHERE event_id = old.id;
        END;

        INSERT INTO session_events_fts(event_id, session_id, event_type, content_text)
        SELECT id, session_id, event_type, COALESCE(json_extract(redacted_payload_json, '$.text'), '')
        FROM session_events
        WHERE event_type IN ('UserInput', 'AgentReply');
        """;
}
