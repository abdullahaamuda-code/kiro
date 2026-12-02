using Microsoft.Data.Sqlite;

namespace PersonalPcAgent.Memory;

/// <summary>
/// Performs atomic WAL-safe database backups using VACUUM INTO and verifies integrity.
/// </summary>
public sealed class SqliteDatabaseBackupService
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public SqliteDatabaseBackupService(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<string> CreateBackupAsync(string backupDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(backupDirectory);
        var fileName = $"agent-backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db";
        var targetPath = Path.Combine(Path.GetFullPath(backupDirectory), fileName);

        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "VACUUM INTO $target;";
        cmd.Parameters.AddWithValue("$target", targetPath);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        return targetPath;
    }

    public async Task<bool> VerifyIntegrityAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        var factory = new SqliteConnectionFactory(databasePath);
        await using var conn = await factory.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
    }
}
