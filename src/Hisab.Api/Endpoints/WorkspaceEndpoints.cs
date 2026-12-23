using Hisab.Api.Auth;
using Hisab.Domain;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

public sealed record CreateWorkspaceRequest(string Name);
public sealed record AddMemberRequest(string Email, string Role);
public sealed record UpdateMemberRoleRequest(string Role);

public static class WorkspaceEndpoints
{
    public static void MapWorkspaceEndpoints(this WebApplication app)
    {
        var ws = app.MapGroup("/api/workspaces").WithTags("Workspaces").RequireAuthorization();

        ws.MapPost("/", async (CreateWorkspaceRequest req, HttpContext http,
            IAuthStore store, CancellationToken ct) =>
        {
            if (!Validation.IsWorkspaceName(req.Name))
                return Results.Problem("Workspace name must be 2–80 characters.", statusCode: 400);
            var workspace = await store.CreateWorkspaceAsync(CurrentUser.Id(http.User), req.Name.Trim(), ct);
            return Results.Created($"/api/workspaces/{workspace.Id}", WorkspaceView.Of(workspace));
        });

        ws.MapGet("/", async (HttpContext http, IAuthStore store, CancellationToken ct) =>
        {
            var workspaces = await store.ListWorkspacesAsync(CurrentUser.Id(http.User), ct);
            return Results.Ok(workspaces.Select(WorkspaceView.Of));
        });

        // Non-members get 404, not 403: workspace existence is not leaked.
        ws.MapGet("/{workspaceId:guid}", async (Guid workspaceId, HttpContext http,
            IAuthStore store, CancellationToken ct) =>
        {
            var workspace = await store.GetWorkspaceForUserAsync(workspaceId, CurrentUser.Id(http.User), ct);
            return workspace is null
                ? Results.Problem("Workspace not found.", statusCode: 404)
                : Results.Ok(WorkspaceView.Of(workspace));
        });

        ws.MapGet("/{workspaceId:guid}/members", async (Guid workspaceId, HttpContext http,
            IAuthStore store, CancellationToken ct) =>
        {
            var workspace = await store.GetWorkspaceForUserAsync(workspaceId, CurrentUser.Id(http.User), ct);
            if (workspace is null) return Results.Problem("Workspace not found.", statusCode: 404);
            var members = await store.ListMembersAsync(workspaceId, ct);
            return Results.Ok(members.Select(m => new { m.UserId, m.Email, m.Role }));
        });

        ws.MapPost("/{workspaceId:guid}/members", async (Guid workspaceId, AddMemberRequest req,
            HttpContext http, IAuthStore store, CancellationToken ct) =>
        {
            var caller = await RequireOwnerAsync(store, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (!Validation.IsEmail(req.Email))
                return Results.Problem("A valid email is required.", statusCode: 400);
            if (!WorkspaceRoles.TryParse(req.Role, out var role))
                return Results.Problem("Role must be owner, finance or viewer.", statusCode: 400);

            // MVP: members must already have a Hisab account. Email invites
            // (pending membership + token) are a Weekend 2 item.
            return await store.AddMemberAsync(workspaceId, req.Email.Trim(), role, ct) switch
            {
                AddMemberResult.Added => Results.Created(
                    $"/api/workspaces/{workspaceId}/members",
                    new { email = req.Email.Trim(), role = role.ToDbString() }),
                AddMemberResult.UserNotFound => Results.Problem(
                    "No Hisab account with this email yet. Ask them to register first.", statusCode: 404),
                _ => Results.Problem("Already a member of this workspace.", statusCode: 409)
            };
        });

        ws.MapPatch("/{workspaceId:guid}/members/{userId:guid}", async (Guid workspaceId, Guid userId,
            UpdateMemberRoleRequest req, HttpContext http, IAuthStore store, CancellationToken ct) =>
        {
            var caller = await RequireOwnerAsync(store, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (!WorkspaceRoles.TryParse(req.Role, out var role))
                return Results.Problem("Role must be owner, finance or viewer.", statusCode: 400);

            return await store.UpdateMemberRoleAsync(workspaceId, userId, role, ct) switch
            {
                MemberChangeResult.Done => Results.Ok(new { userId, role = role.ToDbString() }),
                MemberChangeResult.NotMember => Results.Problem("Not a member of this workspace.", statusCode: 404),
                _ => Results.Problem("A workspace must keep at least one owner.", statusCode: 409)
            };
        });

        ws.MapDelete("/{workspaceId:guid}/members/{userId:guid}", async (Guid workspaceId, Guid userId,
            HttpContext http, IAuthStore store, CancellationToken ct) =>
        {
            var caller = await RequireOwnerAsync(store, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (userId == CurrentUser.Id(http.User))
                return Results.Problem("You cannot remove yourself. Transfer ownership first.", statusCode: 409);

            return await store.RemoveMemberAsync(workspaceId, userId, ct) switch
            {
                MemberChangeResult.Done => Results.NoContent(),
                MemberChangeResult.NotMember => Results.Problem("Not a member of this workspace.", statusCode: 404),
                _ => Results.Problem("A workspace must keep at least one owner.", statusCode: 409)
            };
        });
    }

    private static async Task<(WorkspaceRecord? Workspace, IResult? Error)> RequireOwnerAsync(
        IAuthStore store, Guid workspaceId, HttpContext http, CancellationToken ct)
    {
        var workspace = await store.GetWorkspaceForUserAsync(workspaceId, CurrentUser.Id(http.User), ct);
        if (workspace is null)
            return (null, Results.Problem("Workspace not found.", statusCode: 404));
        if (workspace.Role != "owner")
            return (null, Results.Problem("Only workspace owners can manage members.", statusCode: 403));
        return (workspace, null);
    }
}
