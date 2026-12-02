using System.Text.Json;
using Microsoft.Data.Sqlite;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Memory;

/// <summary>
/// SQLite persistence store for workspaces, sessions, tasks, memories and activity audit logs.
/// </summary>
public sealed class AgentStore
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public AgentStore(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task SaveWorkspaceAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO workspaces (id, name, kind, description, status, created_at_utc, updated_at_utc)
            VALUES ($id, $name, $kind, $description, $status, $created, $updated)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                kind = excluded.kind,
                description = excluded.description,
                status = excluded.status,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$id", workspace.Id);
        cmd.Parameters.AddWithValue("$name", workspace.Name);
        cmd.Parameters.AddWithValue("$kind", workspace.Kind.ToString());
        cmd.Parameters.AddWithValue("$description", workspace.Description);
        cmd.Parameters.AddWithValue("$status", workspace.Status);
        cmd.Parameters.AddWithValue("$created", workspace.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", workspace.UpdatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, kind, description, status, created_at_utc, updated_at_utc
            FROM workspaces
            ORDER BY updated_at_utc DESC;
            """;

        var list = new List<Workspace>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new Workspace
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                Kind = Enum.Parse<WorkspaceKind>(reader.GetString(2)),
                Description = reader.GetString(3),
                Status = reader.GetString(4),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(5)),
                UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(6))
            });
        }

        return list;
    }

    public async Task AddWorkspaceRootAsync(WorkspaceRoot root, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO workspace_roots (id, workspace_id, canonical_path, permission_profile, include_rules_json, exclude_rules_json, registered_at_utc)
            VALUES ($id, $workspace_id, $path, $profile, $include, $exclude, $registered);
            """;
        cmd.Parameters.AddWithValue("$id", root.Id);
        cmd.Parameters.AddWithValue("$workspace_id", root.WorkspaceId);
        cmd.Parameters.AddWithValue("$path", Path.GetFullPath(root.CanonicalPath));
        cmd.Parameters.AddWithValue("$profile", root.PermissionProfile);
        cmd.Parameters.AddWithValue("$include", JsonSerializer.Serialize(root.IncludeRules));
        cmd.Parameters.AddWithValue("$exclude", JsonSerializer.Serialize(root.ExcludeRules));
        cmd.Parameters.AddWithValue("$registered", root.RegisteredAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceRoot>> GetWorkspaceRootsAsync(string? workspaceId = null, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = workspaceId is null
            ? "SELECT id, workspace_id, canonical_path, permission_profile, include_rules_json, exclude_rules_json, registered_at_utc FROM workspace_roots;"
            : "SELECT id, workspace_id, canonical_path, permission_profile, include_rules_json, exclude_rules_json, registered_at_utc FROM workspace_roots WHERE workspace_id = $wid;";
        if (workspaceId is not null)
        {
            cmd.Parameters.AddWithValue("$wid", workspaceId);
        }

        var list = new List<WorkspaceRoot>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new WorkspaceRoot
            {
                Id = reader.GetString(0),
                WorkspaceId = reader.GetString(1),
                CanonicalPath = reader.GetString(2),
                PermissionProfile = reader.GetString(3),
                IncludeRules = JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? [],
                ExcludeRules = JsonSerializer.Deserialize<List<string>>(reader.GetString(5)) ?? [],
                RegisteredAtUtc = DateTimeOffset.Parse(reader.GetString(6))
            });
        }

        return list;
    }

    public async Task RemoveWorkspaceRootAsync(string rootId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM workspace_roots WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateWorkspaceRootPermissionAsync(string rootId, string permissionProfile, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE workspace_roots SET permission_profile = $profile WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", rootId);
        cmd.Parameters.AddWithValue("$profile", permissionProfile);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateSessionAsync(InteractionSession session, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions (id, started_at_utc, ended_at_utc, status, mode, primary_workspace_id, pinned_workspace_id, summary_id, retention_days)
            VALUES ($id, $started, $ended, $status, $mode, $primary_ws, $pinned_ws, $summary_id, $retention);
            """;
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.Parameters.AddWithValue("$started", session.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$ended", (object?)session.EndedAtUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", session.Status.ToString());
        cmd.Parameters.AddWithValue("$mode", session.Mode.ToString());
        cmd.Parameters.AddWithValue("$primary_ws", (object?)session.PrimaryWorkspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pinned_ws", (object?)session.PinnedWorkspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$summary_id", (object?)session.SummaryId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$retention", session.RetentionDays);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AppendSessionEventAsync(SessionEvent evt, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_events (id, session_id, timestamp_utc, event_type, source, workspace_id, redacted_payload_json)
            VALUES ($id, $session_id, $ts, $type, $source, $ws_id, $payload);
            """;
        cmd.Parameters.AddWithValue("$id", evt.Id);
        cmd.Parameters.AddWithValue("$session_id", evt.SessionId);
        cmd.Parameters.AddWithValue("$ts", evt.TimestampUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$type", evt.EventType);
        cmd.Parameters.AddWithValue("$source", evt.Source);
        cmd.Parameters.AddWithValue("$ws_id", (object?)evt.WorkspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$payload", evt.RedactedPayloadJson);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CheckpointSessionAsync(
        string sessionId,
        SessionStatus finalStatus,
        string? primaryWorkspaceId,
        SessionSummary summary,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var summaryCmd = conn.CreateCommand();
            summaryCmd.Transaction = tx;
            summaryCmd.CommandText = """
                INSERT INTO session_summaries (id, session_id, summary_text, associated_workspaces_json, referenced_tasks_json, created_at_utc)
                VALUES ($id, $session_id, $text, $ws_json, $tasks_json, $created)
                ON CONFLICT(session_id) DO UPDATE SET
                    summary_text = excluded.summary_text,
                    associated_workspaces_json = excluded.associated_workspaces_json,
                    referenced_tasks_json = excluded.referenced_tasks_json;
                """;
            summaryCmd.Parameters.AddWithValue("$id", summary.Id);
            summaryCmd.Parameters.AddWithValue("$session_id", summary.SessionId);
            summaryCmd.Parameters.AddWithValue("$text", summary.SummaryText);
            summaryCmd.Parameters.AddWithValue("$ws_json", JsonSerializer.Serialize(summary.AssociatedWorkspaceIds));
            summaryCmd.Parameters.AddWithValue("$tasks_json", JsonSerializer.Serialize(summary.ReferencedTaskIds));
            summaryCmd.Parameters.AddWithValue("$created", summary.CreatedAtUtc.ToString("O"));
            await summaryCmd.ExecuteNonQueryAsync(cancellationToken);

            await using var sessionCmd = conn.CreateCommand();
            sessionCmd.Transaction = tx;
            sessionCmd.CommandText = """
                UPDATE sessions
                SET status = $status,
                    ended_at_utc = $ended,
                    primary_workspace_id = $primary_ws,
                    summary_id = $summary_id
                WHERE id = $id;
                """;
            sessionCmd.Parameters.AddWithValue("$id", sessionId);
            sessionCmd.Parameters.AddWithValue("$status", finalStatus.ToString());
            sessionCmd.Parameters.AddWithValue("$ended", DateTimeOffset.UtcNow.ToString("O"));
            sessionCmd.Parameters.AddWithValue("$primary_ws", (object?)primaryWorkspaceId ?? DBNull.Value);
            sessionCmd.Parameters.AddWithValue("$summary_id", summary.Id);
            await sessionCmd.ExecuteNonQueryAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<InteractionSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, started_at_utc, ended_at_utc, status, mode, primary_workspace_id, pinned_workspace_id, summary_id, retention_days
            FROM sessions WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new InteractionSession
        {
            Id = reader.GetString(0),
            StartedAtUtc = DateTimeOffset.Parse(reader.GetString(1)),
            EndedAtUtc = reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2)),
            Status = Enum.Parse<SessionStatus>(reader.GetString(3)),
            Mode = Enum.Parse<InteractionMode>(reader.GetString(4)),
            PrimaryWorkspaceId = reader.IsDBNull(5) ? null : reader.GetString(5),
            PinnedWorkspaceId = reader.IsDBNull(6) ? null : reader.GetString(6),
            SummaryId = reader.IsDBNull(7) ? null : reader.GetString(7),
            RetentionDays = reader.GetInt32(8)
        };
    }

    public async Task SaveTaskAsync(TaskRecord task, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tasks (id, title, original_instruction, status, primary_workspace_id, related_workspaces_json, plan_version, background_capable, created_at_utc, updated_at_utc, checkpoint_json, outcome_summary)
            VALUES ($id, $title, $instruction, $status, $primary_ws, $related_ws, $plan_version, $bg, $created, $updated, $checkpoint, $outcome)
            ON CONFLICT(id) DO UPDATE SET
                status = excluded.status,
                updated_at_utc = excluded.updated_at_utc,
                checkpoint_json = excluded.checkpoint_json,
                outcome_summary = excluded.outcome_summary;
            """;
        cmd.Parameters.AddWithValue("$id", task.Id);
        cmd.Parameters.AddWithValue("$title", task.Title);
        cmd.Parameters.AddWithValue("$instruction", task.OriginalInstruction);
        cmd.Parameters.AddWithValue("$status", task.Status.ToString());
        cmd.Parameters.AddWithValue("$primary_ws", (object?)task.PrimaryWorkspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$related_ws", JsonSerializer.Serialize(task.RelatedWorkspaceIds));
        cmd.Parameters.AddWithValue("$plan_version", task.PlanVersion);
        cmd.Parameters.AddWithValue("$bg", task.BackgroundCapable ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", task.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", task.UpdatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$checkpoint", (object?)task.CheckpointJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome", (object?)task.OutcomeSummary ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TaskRecord>> ListTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, original_instruction, status, primary_workspace_id, related_workspaces_json, plan_version, background_capable, created_at_utc, updated_at_utc, checkpoint_json, outcome_summary
            FROM tasks ORDER BY updated_at_utc DESC;
            """;

        var list = new List<TaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadTaskRecord(reader));
        }

        return list;
    }

    public async Task<TaskRecord?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, original_instruction, status, primary_workspace_id, related_workspaces_json, plan_version, background_capable, created_at_utc, updated_at_utc, checkpoint_json, outcome_summary
            FROM tasks WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", taskId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadTaskRecord(reader);
    }

    public async Task<IReadOnlyList<TaskRecord>> ListRecoverableTasksAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, original_instruction, status, primary_workspace_id, related_workspaces_json, plan_version, background_capable, created_at_utc, updated_at_utc, checkpoint_json, outcome_summary
            FROM tasks
            WHERE status IN ('Running', 'Verifying', 'AwaitingApproval', 'Paused', 'CancelRequested', 'RecoveryRequired', 'UnknownOutcome')
            ORDER BY updated_at_utc DESC;
            """;

        var list = new List<TaskRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadTaskRecord(reader));
        }

        return list;
    }

    public async Task SaveTaskStepAsync(TaskStep step, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO task_steps (id, task_id, step_order, operation_id, tool_name, input_json, status, required_permission, approval_state, result_json, verification_result, started_at_utc, completed_at_utc)
            VALUES ($id, $task_id, $order, $op_id, $tool, $input, $status, $perm, $approval, $result, $verify, $started, $completed)
            ON CONFLICT(id) DO UPDATE SET
                status = excluded.status,
                approval_state = excluded.approval_state,
                result_json = excluded.result_json,
                verification_result = excluded.verification_result,
                started_at_utc = COALESCE(task_steps.started_at_utc, excluded.started_at_utc),
                completed_at_utc = excluded.completed_at_utc;
            """;
        cmd.Parameters.AddWithValue("$id", step.Id);
        cmd.Parameters.AddWithValue("$task_id", step.TaskId);
        cmd.Parameters.AddWithValue("$order", step.StepOrder);
        cmd.Parameters.AddWithValue("$op_id", step.OperationId);
        cmd.Parameters.AddWithValue("$tool", step.ToolName);
        cmd.Parameters.AddWithValue("$input", step.InputJson);
        cmd.Parameters.AddWithValue("$status", step.Status.ToString());
        cmd.Parameters.AddWithValue("$perm", step.RequiredPermission);
        cmd.Parameters.AddWithValue("$approval", (object?)step.ApprovalState ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$result", (object?)step.ResultJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$verify", (object?)step.VerificationResult ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$started", (object?)step.StartedAtUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completed", (object?)step.CompletedAtUtc?.ToString("O") ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TaskStep>> ListTaskStepsAsync(string taskId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_id, step_order, operation_id, tool_name, input_json, status, required_permission, approval_state, result_json, verification_result, started_at_utc, completed_at_utc
            FROM task_steps
            WHERE task_id = $task_id
            ORDER BY step_order ASC;
            """;
        cmd.Parameters.AddWithValue("$task_id", taskId);

        var list = new List<TaskStep>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new TaskStep
            {
                Id = reader.GetString(0),
                TaskId = reader.GetString(1),
                StepOrder = reader.GetInt32(2),
                OperationId = reader.GetString(3),
                ToolName = reader.GetString(4),
                InputJson = reader.GetString(5),
                Status = Enum.Parse<TaskStepStatus>(reader.GetString(6)),
                RequiredPermission = reader.GetString(7),
                ApprovalState = reader.IsDBNull(8) ? null : reader.GetString(8),
                ResultJson = reader.IsDBNull(9) ? null : reader.GetString(9),
                VerificationResult = reader.IsDBNull(10) ? null : reader.GetString(10),
                StartedAtUtc = reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11)),
                CompletedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
            });
        }

        return list;
    }

    private static TaskRecord ReadTaskRecord(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            OriginalInstruction = reader.GetString(2),
            Status = Enum.Parse<AgentTaskStatus>(reader.GetString(3)),
            PrimaryWorkspaceId = reader.IsDBNull(4) ? null : reader.GetString(4),
            RelatedWorkspaceIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(5)) ?? [],
            PlanVersion = reader.GetInt32(6),
            BackgroundCapable = reader.GetInt32(7) == 1,
            CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(8)),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(9)),
            CheckpointJson = reader.IsDBNull(10) ? null : reader.GetString(10),
            OutcomeSummary = reader.IsDBNull(11) ? null : reader.GetString(11)
        };

    public async Task SaveMemoryAsync(MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO memories (id, scope_type, scope_id, category, content, source_type, source_id, confidence, sensitivity, status, created_at_utc, updated_at_utc, last_confirmed_at_utc)
            VALUES ($id, $scope_type, $scope_id, $category, $content, $source_type, $source_id, $confidence, $sensitivity, $status, $created, $updated, $confirmed)
            ON CONFLICT(id) DO UPDATE SET
                content = excluded.content,
                status = excluded.status,
                source_id = COALESCE(memories.source_id, excluded.source_id),
                updated_at_utc = excluded.updated_at_utc,
                last_confirmed_at_utc = excluded.last_confirmed_at_utc;
            """;
        cmd.Parameters.AddWithValue("$id", memory.Id);
        cmd.Parameters.AddWithValue("$scope_type", memory.ScopeType);
        cmd.Parameters.AddWithValue("$scope_id", (object?)memory.ScopeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$category", memory.Category.ToString());
        cmd.Parameters.AddWithValue("$content", memory.Content);
        cmd.Parameters.AddWithValue("$source_type", memory.SourceType);
        cmd.Parameters.AddWithValue("$source_id", (object?)memory.SourceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$confidence", memory.Confidence);
        cmd.Parameters.AddWithValue("$sensitivity", memory.Sensitivity.ToString());
        cmd.Parameters.AddWithValue("$status", memory.Status.ToString());
        cmd.Parameters.AddWithValue("$created", memory.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", memory.UpdatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$confirmed", (object?)memory.LastConfirmedAtUtc?.ToString("O") ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryRecord>> SearchMemoriesAsync(
        string query,
        string? scopeId = null,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.scope_type, m.scope_id, m.category, m.content, m.source_type, m.source_id, m.confidence, m.sensitivity, m.status, m.created_at_utc, m.updated_at_utc, m.last_confirmed_at_utc
            FROM memories m
            JOIN memories_fts f ON m.id = f.memory_id
            WHERE memories_fts MATCH $query
              AND m.status != 'Deleted'
              AND ($scope_id IS NULL OR m.scope_id IS NULL OR m.scope_id = $scope_id)
            ORDER BY CASE WHEN m.scope_id = $scope_id THEN 0 ELSE 1 END, bm25(memories_fts)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$query", query);
        cmd.Parameters.AddWithValue("$scope_id", (object?)scopeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<MemoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new MemoryRecord
            {
                Id = reader.GetString(0),
                ScopeType = reader.GetString(1),
                ScopeId = reader.IsDBNull(2) ? null : reader.GetString(2),
                Category = Enum.Parse<MemoryCategory>(reader.GetString(3)),
                Content = reader.GetString(4),
                SourceType = reader.GetString(5),
                SourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
                Confidence = reader.GetDouble(7),
                Sensitivity = Enum.Parse<SensitivityLevel>(reader.GetString(8)),
                Status = Enum.Parse<MemoryStatus>(reader.GetString(9)),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(10)),
                UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(11)),
                LastConfirmedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
            });
        }

        return list;
    }

    public async Task DeleteMemoryAsync(string memoryId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM memories WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", memoryId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteSessionSummaryAsync(string summaryId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM session_summaries WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", summaryId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteEmptySessionSummariesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM session_summaries
            WHERE TRIM(summary_text) = ''
               OR summary_text = 'Empty interaction session closed.'
               OR NOT EXISTS (
                   SELECT 1 FROM session_events se
                   WHERE se.session_id = session_summaries.session_id
                     AND se.event_type IN ('UserInput', 'AgentReply')
               );
            """;
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CloseEmptySessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var delSummary = conn.CreateCommand();
            delSummary.Transaction = tx;
            delSummary.CommandText = """
                DELETE FROM session_summaries
                WHERE session_id = $id
                  AND (TRIM(summary_text) = '' OR summary_text = 'Empty interaction session closed.');
                """;
            delSummary.Parameters.AddWithValue("$id", sessionId);
            await delSummary.ExecuteNonQueryAsync(cancellationToken);

            await using var updateSession = conn.CreateCommand();
            updateSession.Transaction = tx;
            updateSession.CommandText = """
                UPDATE sessions
                SET status = $status,
                    ended_at_utc = $ended
                WHERE id = $id;
                """;
            updateSession.Parameters.AddWithValue("$id", sessionId);
            updateSession.Parameters.AddWithValue("$status", SessionStatus.Closed.ToString());
            updateSession.Parameters.AddWithValue("$ended", DateTimeOffset.UtcNow.ToString("O"));
            await updateSession.ExecuteNonQueryAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task RecordActivityAsync(ActivityEvent evt, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO activity_events (id, session_id, task_id, action_id, timestamp_utc, event_type, severity, redacted_payload_json)
            VALUES ($id, $session_id, $task_id, $action_id, $ts, $type, $severity, $payload);
            """;
        cmd.Parameters.AddWithValue("$id", evt.Id);
        cmd.Parameters.AddWithValue("$session_id", (object?)evt.SessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$task_id", (object?)evt.TaskId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$action_id", (object?)evt.ActionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", evt.TimestampUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$type", evt.EventType);
        cmd.Parameters.AddWithValue("$severity", evt.Severity);
        cmd.Parameters.AddWithValue("$payload", evt.RedactedPayloadJson);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ActivityEvent>> ListRecentActivityAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, task_id, action_id, timestamp_utc, event_type, severity, redacted_payload_json
            FROM activity_events
            ORDER BY timestamp_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<ActivityEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ActivityEvent
            {
                Id = reader.GetString(0),
                SessionId = reader.IsDBNull(1) ? null : reader.GetString(1),
                TaskId = reader.IsDBNull(2) ? null : reader.GetString(2),
                ActionId = reader.IsDBNull(3) ? null : reader.GetString(3),
                TimestampUtc = DateTimeOffset.Parse(reader.GetString(4)),
                EventType = reader.GetString(5),
                Severity = reader.GetString(6),
                RedactedPayloadJson = reader.GetString(7)
            });
        }

        return list;
    }

    public async Task SaveDecisionAsync(DecisionRecord decision, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO decisions (id, workspace_id, title, decision, rationale, status, source_session_id, supersedes_id, created_at_utc)
            VALUES ($id, $ws_id, $title, $decision, $rationale, $status, $session_id, $supersedes, $created)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                decision = excluded.decision,
                rationale = excluded.rationale,
                status = excluded.status;
            """;
        cmd.Parameters.AddWithValue("$id", decision.Id);
        cmd.Parameters.AddWithValue("$ws_id", decision.WorkspaceId);
        cmd.Parameters.AddWithValue("$title", decision.Title);
        cmd.Parameters.AddWithValue("$decision", decision.Decision);
        cmd.Parameters.AddWithValue("$rationale", decision.Rationale);
        cmd.Parameters.AddWithValue("$status", decision.Status);
        cmd.Parameters.AddWithValue("$session_id", (object?)decision.SourceSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$supersedes", (object?)decision.SupersedesId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", decision.CreatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DecisionRecord>> ListDecisionsAsync(string workspaceId, int limit = 20, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, workspace_id, title, decision, rationale, status, source_session_id, supersedes_id, created_at_utc
            FROM decisions
            WHERE workspace_id = $ws_id
            ORDER BY created_at_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ws_id", workspaceId);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<DecisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new DecisionRecord
            {
                Id = reader.GetString(0),
                WorkspaceId = reader.GetString(1),
                Title = reader.GetString(2),
                Decision = reader.GetString(3),
                Rationale = reader.GetString(4),
                Status = reader.GetString(5),
                SourceSessionId = reader.IsDBNull(6) ? null : reader.GetString(6),
                SupersedesId = reader.IsDBNull(7) ? null : reader.GetString(7),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(8))
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<SessionSummary>> ListRecentSummariesAsync(string? workspaceId = null, int limit = 5, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ss.id, ss.session_id, ss.summary_text, ss.associated_workspaces_json, ss.referenced_tasks_json, ss.created_at_utc
            FROM session_summaries ss
            JOIN sessions s ON s.id = ss.session_id
            WHERE ($ws_id IS NULL OR s.primary_workspace_id = $ws_id)
            ORDER BY ss.created_at_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ws_id", (object?)workspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<SessionSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new SessionSummary
            {
                Id = reader.GetString(0),
                SessionId = reader.GetString(1),
                SummaryText = reader.GetString(2),
                AssociatedWorkspaceIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? [],
                ReferencedTaskIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? [],
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(5))
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<MemoryRecord>> ListMemoriesAsync(string? scopeId = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, scope_type, scope_id, category, content, source_type, source_id, confidence, sensitivity, status, created_at_utc, updated_at_utc, last_confirmed_at_utc
            FROM memories
            WHERE status != 'Deleted'
              AND ($scope_id IS NULL OR scope_id IS NULL OR scope_id = $scope_id)
            ORDER BY updated_at_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$scope_id", (object?)scopeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<MemoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new MemoryRecord
            {
                Id = reader.GetString(0),
                ScopeType = reader.GetString(1),
                ScopeId = reader.IsDBNull(2) ? null : reader.GetString(2),
                Category = Enum.Parse<MemoryCategory>(reader.GetString(3)),
                Content = reader.GetString(4),
                SourceType = reader.GetString(5),
                SourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
                Confidence = reader.GetDouble(7),
                Sensitivity = Enum.Parse<SensitivityLevel>(reader.GetString(8)),
                Status = Enum.Parse<MemoryStatus>(reader.GetString(9)),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(10)),
                UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(11)),
                LastConfirmedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
            });
        }

        return list;
    }

    public async Task SaveProviderSettingsJsonAsync(string profileId, string providerType, string providerId, string settingsJson, string capabilitiesJson, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO provider_profiles (id, provider_type, provider_id, settings_json, capabilities_json, health_status, updated_at_utc)
            VALUES ($id, $ptype, $pid, $settings, $caps, 'Configured', $updated)
            ON CONFLICT(id) DO UPDATE SET
                provider_id = excluded.provider_id,
                settings_json = excluded.settings_json,
                capabilities_json = excluded.capabilities_json,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$id", profileId);
        cmd.Parameters.AddWithValue("$ptype", providerType);
        cmd.Parameters.AddWithValue("$pid", providerId);
        cmd.Parameters.AddWithValue("$settings", settingsJson);
        cmd.Parameters.AddWithValue("$caps", capabilitiesJson);
        cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> GetProviderSettingsJsonAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT settings_json FROM provider_profiles WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", profileId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result as string;
    }

    public async Task UpsertSessionSummaryAsync(
        SessionSummary summary,
        string? primaryWorkspaceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var summaryCmd = conn.CreateCommand();
            summaryCmd.Transaction = tx;
            summaryCmd.CommandText = """
                INSERT INTO session_summaries (id, session_id, summary_text, associated_workspaces_json, referenced_tasks_json, created_at_utc)
                VALUES ($id, $session_id, $text, $ws_json, $tasks_json, $created)
                ON CONFLICT(session_id) DO UPDATE SET
                    summary_text = excluded.summary_text,
                    associated_workspaces_json = excluded.associated_workspaces_json,
                    referenced_tasks_json = excluded.referenced_tasks_json;
                """;
            summaryCmd.Parameters.AddWithValue("$id", summary.Id);
            summaryCmd.Parameters.AddWithValue("$session_id", summary.SessionId);
            summaryCmd.Parameters.AddWithValue("$text", summary.SummaryText);
            summaryCmd.Parameters.AddWithValue("$ws_json", JsonSerializer.Serialize(summary.AssociatedWorkspaceIds));
            summaryCmd.Parameters.AddWithValue("$tasks_json", JsonSerializer.Serialize(summary.ReferencedTaskIds));
            summaryCmd.Parameters.AddWithValue("$created", summary.CreatedAtUtc.ToString("O"));
            await summaryCmd.ExecuteNonQueryAsync(cancellationToken);

            await using var sessionCmd = conn.CreateCommand();
            sessionCmd.Transaction = tx;
            sessionCmd.CommandText = """
                UPDATE sessions
                SET primary_workspace_id = COALESCE($primary_ws, primary_workspace_id),
                    summary_id = COALESCE(summary_id, $summary_id)
                WHERE id = $id;
                """;
            sessionCmd.Parameters.AddWithValue("$id", summary.SessionId);
            sessionCmd.Parameters.AddWithValue("$primary_ws", (object?)primaryWorkspaceId ?? DBNull.Value);
            sessionCmd.Parameters.AddWithValue("$summary_id", summary.Id);
            await sessionCmd.ExecuteNonQueryAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<SessionCatalogEntry>> ListSessionCatalogAsync(
        int limit = 15,
        string? excludeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                s.id,
                MAX(se.timestamp_utc) AS last_ts,
                COUNT(se.id) AS turn_count,
                COALESCE(
                    NULLIF(NULLIF(TRIM(ss.summary_text), ''), 'Empty interaction session closed.'),
                    (SELECT json_extract(se2.redacted_payload_json, '$.text')
                     FROM session_events se2
                     WHERE se2.session_id = s.id AND se2.event_type IN ('UserInput', 'AgentReply')
                     ORDER BY se2.timestamp_utc ASC
                     LIMIT 1),
                    ''
                ) AS preview
            FROM sessions s
            JOIN session_events se
                ON se.session_id = s.id AND se.event_type IN ('UserInput', 'AgentReply')
            LEFT JOIN session_summaries ss ON ss.session_id = s.id
            WHERE ($exclude IS NULL OR s.id != $exclude)
            GROUP BY s.id
            ORDER BY last_ts DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$exclude", (object?)excludeSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<SessionCatalogEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var rawPreview = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            var cleanPreview = NormalizeSnippet(rawPreview, maxChars: 150);
            list.Add(new SessionCatalogEntry(
                SessionId: reader.GetString(0),
                LastActivityUtc: DateTimeOffset.Parse(reader.GetString(1)),
                TurnCount: reader.GetInt32(2),
                Preview: cleanPreview));
        }

        return list;
    }

    public async Task<IReadOnlyList<ConversationSearchHit>> SearchConversationHistoryAsync(
        string query,
        int limit = 8,
        string? excludeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        var ftsQuery = BuildSafeFtsQuery(query);
        var hits = new List<ConversationSearchHit>();

        if (!string.IsNullOrEmpty(ftsQuery))
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                        se.session_id,
                        se.timestamp_utc,
                        se.event_type,
                        COALESCE(json_extract(se.redacted_payload_json, '$.text'), f.content_text) AS txt
                    FROM session_events_fts f
                    JOIN session_events se ON se.id = f.event_id
                    WHERE session_events_fts MATCH $query
                      AND ($exclude IS NULL OR se.session_id != $exclude)
                    ORDER BY bm25(session_events_fts), se.timestamp_utc DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$query", ftsQuery);
                cmd.Parameters.AddWithValue("$exclude", (object?)excludeSessionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$limit", limit);

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var role = reader.GetString(2) == "AgentReply" ? "assistant" : "user";
                    hits.Add(new ConversationSearchHit(
                        SessionId: reader.GetString(0),
                        TimestampUtc: DateTimeOffset.Parse(reader.GetString(1)),
                        Role: role,
                        ContentSnippet: NormalizeSnippet(reader.GetString(3), maxChars: 320)));
                }
            }
            catch
            {
                hits.Clear();
            }
        }

        if (hits.Count == 0)
        {
            var terms = ExtractSearchTerms(query, minTokenLength: 2, maxTerms: 4);
            await using var likeCmd = conn.CreateCommand();
            var whereClauses = new List<string>();
            if (terms.Count > 0)
            {
                for (var i = 0; i < terms.Count; i++)
                {
                    var paramName = $"$p{i}";
                    whereClauses.Add($"LOWER(COALESCE(json_extract(redacted_payload_json, '$.text'), '')) LIKE LOWER({paramName}) ESCAPE '\\'");
                    likeCmd.Parameters.AddWithValue(paramName, $"%{EscapeSqlLike(terms[i])}%");
                }
            }
            else
            {
                whereClauses.Add("LOWER(COALESCE(json_extract(redacted_payload_json, '$.text'), '')) LIKE LOWER($p0) ESCAPE '\\'");
                likeCmd.Parameters.AddWithValue("$p0", $"%{EscapeSqlLike(query.Trim())}%");
            }

            likeCmd.CommandText = $"""
                SELECT
                    session_id,
                    timestamp_utc,
                    event_type,
                    COALESCE(json_extract(redacted_payload_json, '$.text'), '') AS txt
                FROM session_events
                WHERE event_type IN ('UserInput', 'AgentReply')
                  AND ($exclude IS NULL OR session_id != $exclude)
                  AND ({string.Join(" AND ", whereClauses)})
                ORDER BY timestamp_utc DESC
                LIMIT $limit;
                """;
            likeCmd.Parameters.AddWithValue("$exclude", (object?)excludeSessionId ?? DBNull.Value);
            likeCmd.Parameters.AddWithValue("$limit", limit);

            await using var reader = await likeCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var role = reader.GetString(2) == "AgentReply" ? "assistant" : "user";
                hits.Add(new ConversationSearchHit(
                    SessionId: reader.GetString(0),
                    TimestampUtc: DateTimeOffset.Parse(reader.GetString(1)),
                    Role: role,
                    ContentSnippet: NormalizeSnippet(reader.GetString(3), maxChars: 320)));
            }
        }

        return hits;
    }

    public async Task<string?> ResolveSessionIdAsync(string sessionIdOrPrefix, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionIdOrPrefix))
        {
            return null;
        }

        var trimmed = sessionIdOrPrefix.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id FROM sessions
            WHERE id = $exact OR id LIKE $prefix ESCAPE '\'
            ORDER BY CASE WHEN id = $exact THEN 0 ELSE 1 END, started_at_utc DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$exact", trimmed);
        cmd.Parameters.AddWithValue("$prefix", $"{EscapeSqlLike(trimmed)}%");
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<IReadOnlyList<MemoryRecord>> ListMemoriesBySessionAsync(string sessionIdOrPrefix, CancellationToken cancellationToken = default)
    {
        var resolvedId = await ResolveSessionIdAsync(sessionIdOrPrefix, cancellationToken) ?? sessionIdOrPrefix.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(resolvedId))
        {
            return [];
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, scope_type, scope_id, category, content, source_type, source_id, confidence, sensitivity, status, created_at_utc, updated_at_utc, last_confirmed_at_utc
            FROM memories
            WHERE status != 'Deleted'
              AND (source_id = $sid OR source_id LIKE $prefix ESCAPE '\')
            ORDER BY updated_at_utc DESC
            LIMIT 25;
            """;
        cmd.Parameters.AddWithValue("$sid", resolvedId);
        cmd.Parameters.AddWithValue("$prefix", $"{EscapeSqlLike(resolvedId)}%");

        var list = new List<MemoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new MemoryRecord
            {
                Id = reader.GetString(0),
                ScopeType = reader.GetString(1),
                ScopeId = reader.IsDBNull(2) ? null : reader.GetString(2),
                Category = Enum.Parse<MemoryCategory>(reader.GetString(3)),
                Content = reader.GetString(4),
                SourceType = reader.GetString(5),
                SourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
                Confidence = reader.GetDouble(7),
                Sensitivity = Enum.Parse<SensitivityLevel>(reader.GetString(8)),
                Status = Enum.Parse<MemoryStatus>(reader.GetString(9)),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(10)),
                UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(11)),
                LastConfirmedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<DecisionRecord>> ListDecisionsBySessionAsync(string sessionIdOrPrefix, CancellationToken cancellationToken = default)
    {
        var resolvedId = await ResolveSessionIdAsync(sessionIdOrPrefix, cancellationToken) ?? sessionIdOrPrefix.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(resolvedId))
        {
            return [];
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, workspace_id, title, decision, rationale, status, source_session_id, supersedes_id, created_at_utc
            FROM decisions
            WHERE source_session_id = $sid OR source_session_id LIKE $prefix ESCAPE '\'
            ORDER BY created_at_utc DESC
            LIMIT 25;
            """;
        cmd.Parameters.AddWithValue("$sid", resolvedId);
        cmd.Parameters.AddWithValue("$prefix", $"{EscapeSqlLike(resolvedId)}%");

        var list = new List<DecisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new DecisionRecord
            {
                Id = reader.GetString(0),
                WorkspaceId = reader.GetString(1),
                Title = reader.GetString(2),
                Decision = reader.GetString(3),
                Rationale = reader.GetString(4),
                Status = reader.GetString(5),
                SourceSessionId = reader.IsDBNull(6) ? null : reader.GetString(6),
                SupersedesId = reader.IsDBNull(7) ? null : reader.GetString(7),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(8))
            });
        }

        return list;
    }

    public async Task<MemoryRecord?> FindActiveMemoryByContentAsync(string content, string? scopeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, scope_type, scope_id, category, content, source_type, source_id, confidence, sensitivity, status, created_at_utc, updated_at_utc, last_confirmed_at_utc
            FROM memories
            WHERE status != 'Deleted'
              AND LOWER(TRIM(content)) = LOWER(TRIM($content))
              AND (($scope_id IS NULL AND scope_id IS NULL) OR scope_id = $scope_id)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$content", content.Trim());
        cmd.Parameters.AddWithValue("$scope_id", (object?)scopeId ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new MemoryRecord
        {
            Id = reader.GetString(0),
            ScopeType = reader.GetString(1),
            ScopeId = reader.IsDBNull(2) ? null : reader.GetString(2),
            Category = Enum.Parse<MemoryCategory>(reader.GetString(3)),
            Content = reader.GetString(4),
            SourceType = reader.GetString(5),
            SourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
            Confidence = reader.GetDouble(7),
            Sensitivity = Enum.Parse<SensitivityLevel>(reader.GetString(8)),
            Status = Enum.Parse<MemoryStatus>(reader.GetString(9)),
            CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(10)),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(11)),
            LastConfirmedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
        };
    }

    public async Task<IReadOnlyList<ConversationSearchHit>> GetSessionTranscriptAsync(
        string sessionId,
        int maxMessages = 40,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        var resolvedId = await ResolveSessionIdAsync(sessionId, cancellationToken) ?? sessionId.Trim().TrimStart('#');
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                session_id,
                timestamp_utc,
                event_type,
                COALESCE(json_extract(redacted_payload_json, '$.text'), '') AS txt
            FROM session_events
            WHERE session_id = $sid
              AND event_type IN ('UserInput', 'AgentReply')
            ORDER BY timestamp_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$sid", resolvedId);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(maxMessages, 1, 200));

        var list = new List<ConversationSearchHit>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var role = reader.GetString(2) == "AgentReply" ? "assistant" : "user";
            list.Add(new ConversationSearchHit(
                SessionId: reader.GetString(0),
                TimestampUtc: DateTimeOffset.Parse(reader.GetString(1)),
                Role: role,
                ContentSnippet: reader.GetString(3)));
        }

        list.Reverse();
        return list;
    }

    public static string BuildSafeFtsQuery(string input, int minTokenLength = 2)
    {
        var tokens = ExtractSearchTerms(input, minTokenLength, maxTerms: 8);
        return tokens.Count == 0
            ? string.Empty
            : string.Join(" OR ", tokens.Select(t => $"\"{t}\""));
    }

    private static List<string> ExtractSearchTerms(string input, int minTokenLength, int maxTerms)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return [];
        }

        char[] separators =
        [
            ' ', '\t', '\r', '\n', '.', ',', ';', ':', '?', '!', '"', '\'',
            '(', ')', '[', ']', '{', '}', '/', '\\', '*', '^', '~', '+', '-',
            '=', '<', '>', '|', '`', '@', '#', '$', '%', '&'
        ];

        return input
            .Split(separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Replace("\"", string.Empty).Trim())
            .Where(t => t.Length >= minTokenLength && t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxTerms)
            .ToList();
    }

    private static string EscapeSqlLike(string value) =>
        value
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");

    private static string NormalizeSnippet(string raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var singleLine = string.Join(" ", raw.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return singleLine.Length > maxChars ? singleLine[..maxChars].TrimEnd() + "..." : singleLine;
    }
}
