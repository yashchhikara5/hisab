using Hisab.Api.Auth;
using Hisab.Domain;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

/// Shared workspace authorisation. Non-members always get 404 (existence is
/// not leaked); members without the needed role get 403.
public static class WorkspaceAccess
{
    public static async Task<(WorkspaceRecord? Workspace, IResult? Error)> RequireMemberAsync(
        IAuthStore store, Guid workspaceId, HttpContext http, CancellationToken ct)
    {
        var workspace = await store.GetWorkspaceForUserAsync(workspaceId, CurrentUser.Id(http.User), ct);
        return workspace is null
            ? (null, Results.Problem("Workspace not found.", statusCode: 404))
            : (workspace, null);
    }

    /// Owner or finance — viewers are read-only.
    public static async Task<(WorkspaceRecord? Workspace, IResult? Error)> RequireWriterAsync(
        IAuthStore store, Guid workspaceId, HttpContext http, CancellationToken ct)
    {
        var (workspace, error) = await RequireMemberAsync(store, workspaceId, http, ct);
        if (error is not null) return (null, error);
        return WorkspaceRoles.TryParse(workspace!.Role, out var role) && role.CanWrite()
            ? (workspace, null)
            : (null, Results.Problem("Viewers are read-only in this workspace.", statusCode: 403));
    }

    public static async Task<(WorkspaceRecord? Workspace, IResult? Error)> RequireOwnerAsync(
        IAuthStore store, Guid workspaceId, HttpContext http, CancellationToken ct)
    {
        var (workspace, error) = await RequireMemberAsync(store, workspaceId, http, ct);
        if (error is not null) return (null, error);
        return workspace!.Role == "owner"
            ? (workspace, null)
            : (null, Results.Problem("Only workspace owners can do this.", statusCode: 403));
    }
}
