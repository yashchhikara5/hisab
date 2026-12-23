using System.Text.Json;
using Dapper;
using Hisab.Domain;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record SourceFileRecord(
    Guid Id, Guid WorkspaceId, string SourceType, string? Gateway,
    string OriginalFilename, string StorageKey, string Sha256,
    long SizeBytes, int? RowCount, string Status, DateTimeOffset CreatedAt);

/// Uploaded-file persistence. Dedupe is enforced by the
/// UNIQUE (workspace_id, sha256) constraint: inserting the same file twice
/// is a no-op that returns the original row, even under concurrent uploads.
public interface ISourceFileStore
{
    Task<SourceFileRecord?> GetByHashAsync(Guid workspaceId, string sha256, CancellationToken ct = default);
    /// Inserts the file row + a file.uploaded outbox event in one transaction.
    /// Returns the row and whether it was newly inserted (false = duplicate).
    Task<(SourceFileRecord File, bool Inserted)> InsertAsync(
        Guid workspaceId, SourceType sourceType, string? gateway, string originalFilename,
        string storageKey, string sha256, long sizeBytes, Guid uploadedBy, CancellationToken ct = default);
    Task<IReadOnlyList<SourceFileRecord>> ListAsync(Guid workspaceId, CancellationToken ct = default);
    Task<SourceFileRecord?> GetAsync(Guid workspaceId, Guid fileId, CancellationToken ct = default);
}

public sealed class SourceFileStore(string connectionString) : ISourceFileStore
{
    static SourceFileStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    private const string Select = """
        SELECT id AS Id, workspace_id AS WorkspaceId, source_type AS SourceType,
               gateway AS Gateway, original_filename AS OriginalFilename,
               storage_key AS StorageKey, sha256 AS Sha256, size_bytes AS SizeBytes,
               row_count AS RowCount, status AS Status, created_at AS CreatedAt
        FROM source_files
        """;

    public async Task<SourceFileRecord?> GetByHashAsync(
        Guid workspaceId, string sha256, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<SourceFileRecord>(new CommandDefinition(
            Select + " WHERE workspace_id = @workspaceId AND sha256 = @sha256",
            new { workspaceId, sha256 }, cancellationToken: ct));
    }

    public async Task<(SourceFileRecord, bool)> InsertAsync(
        Guid workspaceId, SourceType sourceType, string? gateway, string originalFilename,
        string storageKey, string sha256, long sizeBytes, Guid uploadedBy, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var inserted = await conn.QuerySingleOrDefaultAsync<SourceFileRecord>(new CommandDefinition("""
            INSERT INTO source_files
                (workspace_id, source_type, gateway, original_filename, storage_key,
                 sha256, size_bytes, uploaded_by)
            VALUES (@workspaceId, @sourceType, @gateway, @originalFilename, @storageKey,
                    @sha256, @sizeBytes, @uploadedBy)
            ON CONFLICT (workspace_id, sha256) DO NOTHING
            RETURNING id AS Id, workspace_id AS WorkspaceId, source_type AS SourceType,
                      gateway AS Gateway, original_filename AS OriginalFilename,
                      storage_key AS StorageKey, sha256 AS Sha256, size_bytes AS SizeBytes,
                      row_count AS RowCount, status AS Status, created_at AS CreatedAt
            """,
            new
            {
                workspaceId, sourceType = sourceType.ToDbString(), gateway,
                originalFilename, storageKey, sha256, sizeBytes, uploadedBy
            }, tx, cancellationToken: ct));

        if (inserted is null)
        {
            // Lost a concurrent-upload race: the identical file is already in.
            await tx.RollbackAsync(ct);
            var existing = await GetByHashAsync(workspaceId, sha256, ct)
                ?? throw new InvalidOperationException("Duplicate file vanished during insert.");
            return (existing, false);
        }

        var payload = JsonSerializer.Serialize(new
        {
            fileId = inserted.Id, workspaceId, sourceType = inserted.SourceType,
            gateway, sha256, sizeBytes
        });
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO outbox_events (workspace_id, type, payload)
            VALUES (@workspaceId, 'file.uploaded', @payload::jsonb)
            """, new { workspaceId, payload }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (inserted, true);
    }

    public async Task<IReadOnlyList<SourceFileRecord>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<SourceFileRecord>(new CommandDefinition(
            Select + " WHERE workspace_id = @workspaceId ORDER BY created_at DESC LIMIT 200",
            new { workspaceId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<SourceFileRecord?> GetAsync(Guid workspaceId, Guid fileId, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<SourceFileRecord>(new CommandDefinition(
            Select + " WHERE workspace_id = @workspaceId AND id = @fileId",
            new { workspaceId, fileId }, cancellationToken: ct));
    }
}
