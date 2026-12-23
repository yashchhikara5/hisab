using Dapper;
using Hisab.Domain;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record UserRecord(Guid Id, string Email, string PasswordHash, DateTimeOffset CreatedAt);
public sealed record WorkspaceRecord(Guid Id, string Name, string Role, DateTimeOffset CreatedAt);
public sealed record MemberRecord(Guid UserId, string Email, string Role);

public sealed class EmailTakenException(string email)
    : Exception($"Email already registered: {email}");

public enum AddMemberResult { Added, UserNotFound, AlreadyMember }
public enum MemberChangeResult { Done, NotMember, LastOwner }

/// Persistence for users, workspaces and memberships. Every workspace-scoped
/// read joins workspace_members, so a user can never see a workspace they do
/// not belong to — tenancy is enforced in SQL, not just in the API layer.
public interface IAuthStore
{
    Task<(UserRecord User, WorkspaceRecord Workspace)> RegisterAsync(
        string email, string passwordHash, string workspaceName, CancellationToken ct = default);
    Task<UserRecord?> GetUserByEmailAsync(string email, CancellationToken ct = default);
    Task<UserRecord?> GetUserByIdAsync(Guid userId, CancellationToken ct = default);
    Task<WorkspaceRecord> CreateWorkspaceAsync(Guid userId, string name, CancellationToken ct = default);
    Task<IReadOnlyList<WorkspaceRecord>> ListWorkspacesAsync(Guid userId, CancellationToken ct = default);
    Task<WorkspaceRecord?> GetWorkspaceForUserAsync(Guid workspaceId, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<MemberRecord>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default);
    Task<AddMemberResult> AddMemberAsync(Guid workspaceId, string email, WorkspaceRole role, CancellationToken ct = default);
    Task<MemberChangeResult> UpdateMemberRoleAsync(Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken ct = default);
    Task<MemberChangeResult> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default);
}

public sealed class AuthStore(string connectionString) : IAuthStore
{
    static AuthStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    private const string WorkspaceSelect = """
        SELECT w.id AS Id, w.name AS Name, m.role AS Role, w.created_at AS CreatedAt
        FROM workspaces w
        JOIN workspace_members m ON m.workspace_id = w.id
        """;

    public async Task<(UserRecord, WorkspaceRecord)> RegisterAsync(
        string email, string passwordHash, string workspaceName, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var user = await conn.QuerySingleAsync<UserRecord>(new CommandDefinition("""
                INSERT INTO users (email, password_hash) VALUES (@email, @passwordHash)
                RETURNING id AS Id, email AS Email, password_hash AS PasswordHash, created_at AS CreatedAt
                """, new { email, passwordHash }, tx, cancellationToken: ct));

            var workspace = await InsertWorkspaceAsync(conn, tx, user.Id, workspaceName, ct);
            await tx.CommitAsync(ct);
            return (user, workspace);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(ct);
            throw new EmailTakenException(email);
        }
    }

    public async Task<UserRecord?> GetUserByEmailAsync(string email, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<UserRecord>(new CommandDefinition("""
            SELECT id AS Id, email AS Email, password_hash AS PasswordHash, created_at AS CreatedAt
            FROM users WHERE email = @email
            """, new { email }, cancellationToken: ct));
    }

    public async Task<UserRecord?> GetUserByIdAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<UserRecord>(new CommandDefinition("""
            SELECT id AS Id, email AS Email, password_hash AS PasswordHash, created_at AS CreatedAt
            FROM users WHERE id = @userId
            """, new { userId }, cancellationToken: ct));
    }

    public async Task<WorkspaceRecord> CreateWorkspaceAsync(Guid userId, string name, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var workspace = await InsertWorkspaceAsync(conn, tx, userId, name, ct);
        await tx.CommitAsync(ct);
        return workspace;
    }

    private static async Task<WorkspaceRecord> InsertWorkspaceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid ownerId, string name, CancellationToken ct)
    {
        var workspace = await conn.QuerySingleAsync<WorkspaceRecord>(new CommandDefinition("""
            INSERT INTO workspaces (name) VALUES (@name)
            RETURNING id AS Id, name AS Name, 'owner' AS Role, created_at AS CreatedAt
            """, new { name }, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO workspace_members (workspace_id, user_id, role)
            VALUES (@workspaceId, @ownerId, 'owner')
            """, new { workspaceId = workspace.Id, ownerId }, tx, cancellationToken: ct));

        return workspace;
    }

    public async Task<IReadOnlyList<WorkspaceRecord>> ListWorkspacesAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<WorkspaceRecord>(new CommandDefinition(
            WorkspaceSelect + " WHERE m.user_id = @userId ORDER BY w.created_at",
            new { userId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<WorkspaceRecord?> GetWorkspaceForUserAsync(
        Guid workspaceId, Guid userId, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<WorkspaceRecord>(new CommandDefinition(
            WorkspaceSelect + " WHERE w.id = @workspaceId AND m.user_id = @userId",
            new { workspaceId, userId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<MemberRecord>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<MemberRecord>(new CommandDefinition("""
            SELECT u.id AS UserId, u.email AS Email, m.role AS Role
            FROM workspace_members m JOIN users u ON u.id = m.user_id
            WHERE m.workspace_id = @workspaceId
            ORDER BY CASE m.role WHEN 'owner' THEN 0 WHEN 'finance' THEN 1 ELSE 2 END, u.email
            """, new { workspaceId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<AddMemberResult> AddMemberAsync(
        Guid workspaceId, string email, WorkspaceRole role, CancellationToken ct = default)
    {
        await using var conn = Open();
        var userId = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM users WHERE email = @email", new { email }, cancellationToken: ct));
        if (userId is null) return AddMemberResult.UserNotFound;

        var inserted = await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO workspace_members (workspace_id, user_id, role)
            VALUES (@workspaceId, @userId, @role)
            ON CONFLICT (workspace_id, user_id) DO NOTHING
            """, new { workspaceId, userId, role = role.ToDbString() }, cancellationToken: ct));
        return inserted == 1 ? AddMemberResult.Added : AddMemberResult.AlreadyMember;
    }

    public Task<MemberChangeResult> UpdateMemberRoleAsync(
        Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken ct = default) =>
        ChangeMemberAsync(workspaceId, userId, role, ct);

    public Task<MemberChangeResult> RemoveMemberAsync(
        Guid workspaceId, Guid userId, CancellationToken ct = default) =>
        ChangeMemberAsync(workspaceId, userId, null, ct);

    /// Role change / removal with a last-owner guard: a workspace must always
    /// keep at least one owner. Member rows are locked FOR UPDATE so two
    /// concurrent demotions cannot both slip past the count check.
    private async Task<MemberChangeResult> ChangeMemberAsync(
        Guid workspaceId, Guid userId, WorkspaceRole? newRole, CancellationToken ct)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var members = (await conn.QueryAsync<MemberRecord>(new CommandDefinition("""
            SELECT u.id AS UserId, u.email AS Email, m.role AS Role
            FROM workspace_members m JOIN users u ON u.id = m.user_id
            WHERE m.workspace_id = @workspaceId
            FOR UPDATE OF m
            """, new { workspaceId }, tx, cancellationToken: ct))).AsList();

        var target = members.FirstOrDefault(m => m.UserId == userId);
        if (target is null)
        {
            await tx.RollbackAsync(ct);
            return MemberChangeResult.NotMember;
        }

        var losingOwner = target.Role == "owner" && newRole != WorkspaceRole.Owner;
        if (losingOwner && members.Count(m => m.Role == "owner") <= 1)
        {
            await tx.RollbackAsync(ct);
            return MemberChangeResult.LastOwner;
        }

        if (newRole is { } role)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE workspace_members SET role = @role
                WHERE workspace_id = @workspaceId AND user_id = @userId
                """, new { workspaceId, userId, role = role.ToDbString() }, tx, cancellationToken: ct));
        }
        else
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                DELETE FROM workspace_members
                WHERE workspace_id = @workspaceId AND user_id = @userId
                """, new { workspaceId, userId }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return MemberChangeResult.Done;
    }
}
