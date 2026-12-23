using Hisab.Api.Auth;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

public sealed record RegisterRequest(string Email, string Password, string WorkspaceName);
public sealed record LoginRequest(string Email, string Password);

public static class AuthEndpoints
{
    // Verified against when the email is unknown, so login timing does not
    // reveal whether an account exists.
    private const string DummyHash =
        "pbkdf2-sha256$600000$AAECAwQFBgcICQoLDA0ODw==$Ms/oN8gYzXCuftK2Widi9r2kFDJEVvo1yIX+IN7OcL8=";

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/auth").WithTags("Auth");

        auth.MapPost("/register", async (RegisterRequest req, IAuthStore store,
            JwtTokenService tokens, CancellationToken ct) =>
        {
            if (!Validation.IsEmail(req.Email))
                return Results.Problem("A valid email is required.", statusCode: 400);
            if (req.Password is null || req.Password.Length < 10)
                return Results.Problem("Password must be at least 10 characters.", statusCode: 400);
            if (!Validation.IsWorkspaceName(req.WorkspaceName))
                return Results.Problem("Workspace name must be 2–80 characters.", statusCode: 400);

            try
            {
                var (user, workspace) = await store.RegisterAsync(
                    req.Email.Trim(), PasswordHasher.Hash(req.Password), req.WorkspaceName.Trim(), ct);
                var (token, expires) = tokens.CreateToken(user);
                return Results.Created($"/api/workspaces/{workspace.Id}", new
                {
                    token, expiresAt = expires,
                    user = new { user.Id, user.Email },
                    workspace = WorkspaceView.Of(workspace)
                });
            }
            catch (EmailTakenException)
            {
                return Results.Problem("An account with this email already exists.", statusCode: 409);
            }
        }).AllowAnonymous();

        auth.MapPost("/login", async (LoginRequest req, IAuthStore store,
            JwtTokenService tokens, CancellationToken ct) =>
        {
            var user = Validation.IsEmail(req.Email)
                ? await store.GetUserByEmailAsync(req.Email.Trim(), ct)
                : null;

            var passwordOk = PasswordHasher.Verify(req.Password ?? "", user?.PasswordHash ?? DummyHash);
            if (user is null || !passwordOk)
                return Results.Problem("Invalid email or password.", statusCode: 401);

            var (token, expires) = tokens.CreateToken(user);
            var workspaces = await store.ListWorkspacesAsync(user.Id, ct);
            return Results.Ok(new
            {
                token, expiresAt = expires,
                user = new { user.Id, user.Email },
                workspaces = workspaces.Select(WorkspaceView.Of)
            });
        }).AllowAnonymous();

        auth.MapGet("/me", async (HttpContext http, IAuthStore store, CancellationToken ct) =>
        {
            var userId = CurrentUser.Id(http.User);
            var user = await store.GetUserByIdAsync(userId, ct);
            if (user is null) return Results.Problem("User no longer exists.", statusCode: 401);
            var workspaces = await store.ListWorkspacesAsync(userId, ct);
            return Results.Ok(new
            {
                user = new { user.Id, user.Email },
                workspaces = workspaces.Select(WorkspaceView.Of)
            });
        }).RequireAuthorization();
    }
}

public static class WorkspaceView
{
    public static object Of(WorkspaceRecord w) => new { w.Id, w.Name, w.Role, w.CreatedAt };
}

public static class Validation
{
    public static bool IsEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254) return false;
        var at = email.IndexOf('@');
        return at > 0 && at < email.Length - 3 && email.IndexOf('.', at) > at + 1
               && !email.Any(char.IsWhiteSpace);
    }

    public static bool IsWorkspaceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length is >= 2 and <= 80;
}
