using Hisab.Api.Auth;
using Hisab.Domain;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

/// Demo-mode only (Demo:Seed=true): one-click load of the bundled sample
/// files so a fresh demo shows real numbers instead of zeros.
public static class DemoEndpoints
{
    private static readonly (string File, SourceType Type, string? Gateway)[] Samples =
    [
        ("orders.csv", SourceType.Orders, null),
        ("razorpay_settlements.csv", SourceType.GatewaySettlement, "razorpay"),
        ("bank_statement.csv", SourceType.BankStatement, null)
    ];

    public static void MapDemoEndpoints(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Demo:Seed", false)) return;

        app.MapPost("/api/workspaces/{workspaceId:guid}/demo/load", async (
            Guid workspaceId, HttpContext http, IAuthStore auth,
            ISourceFileStore store, IFileStorage storage, IConfiguration config,
            IWebHostEnvironment env, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;

            var dir = FindSamplesDir(config, env);
            if (dir is null)
                return Results.Problem("Sample files not found on server.", statusCode: 500);

            var results = new List<object>();
            foreach (var (file, type, gateway) in Samples)
            {
                var path = Path.Combine(dir, file);
                await using var stream = File.OpenRead(path);
                var upload = await storage.SaveTempAsync(stream, 200_000_000, ct);
                var existing = await store.GetByHashAsync(workspaceId, upload.Sha256, ct);
                if (existing is not null)
                {
                    storage.Discard(upload);
                    results.Add(new { file, duplicate = true });
                    continue;
                }
                var key = storage.Commit(upload, workspaceId);
                var (_, inserted) = await store.InsertAsync(
                    workspaceId, type, gateway, file, key, upload.Sha256,
                    upload.SizeBytes, CurrentUser.Id(http.User), ct);
                results.Add(new { file, duplicate = !inserted });
            }
            return Results.Ok(new { loaded = results });
        }).RequireAuthorization().WithTags("Demo");
    }

    private static string? FindSamplesDir(IConfiguration config, IWebHostEnvironment env)
    {
        var candidates = new[]
        {
            config["Demo:SamplesPath"],
            Path.Combine(AppContext.BaseDirectory, "samples"),
            Path.Combine(env.ContentRootPath, "samples"),
            Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "samples"))
        };
        return candidates.FirstOrDefault(c =>
            c is not null && File.Exists(Path.Combine(c, "orders.csv")));
    }
}
