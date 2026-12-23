using Hisab.Api.Auth;
using Hisab.Domain;
using Hisab.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Hisab.Api.Endpoints;

public static class FileEndpoints
{
    public static void MapFileEndpoints(this WebApplication app)
    {
        var files = app.MapGroup("/api/workspaces/{workspaceId:guid}/files")
            .WithTags("Files").RequireAuthorization();

        // Multipart upload. The file streams to hash-addressed storage while
        // its SHA-256 is computed; re-uploading identical content is a
        // visible no-op (200 + duplicate:true), never a second copy.
        // Antiforgery is disabled: auth is a Bearer token, not a cookie,
        // so there is no ambient credential for CSRF to abuse.
        files.MapPost("/", async (Guid workspaceId, IFormFile file,
            [FromForm] string sourceType, [FromForm] string? gateway,
            HttpContext http, IAuthStore auth, ISourceFileStore store,
            IFileStorage storage, IConfiguration config, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;

            if (!SourceTypes.TryParse(sourceType, out var type))
                return Results.Problem(
                    "sourceType must be gateway_settlement, bank_statement or orders.", statusCode: 400);

            gateway = string.IsNullOrWhiteSpace(gateway) ? null : gateway.Trim().ToLowerInvariant();
            if (type == SourceType.GatewaySettlement)
            {
                if (gateway is null || !SourceTypes.KnownGateways.Contains(gateway))
                    return Results.Problem(
                        $"gateway is required for gateway_settlement and must be one of: {string.Join(", ", SourceTypes.KnownGateways)}.",
                        statusCode: 400);
            }
            else
            {
                gateway = null;
            }

            if (file.Length == 0)
                return Results.Problem("File is empty.", statusCode: 400);
            if (!file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                return Results.Problem("Only .csv files are accepted.", statusCode: 400);

            var maxBytes = config.GetValue("Uploads:MaxBytes", 200_000_000L);
            StoredUpload upload;
            try
            {
                await using var stream = file.OpenReadStream();
                upload = await storage.SaveTempAsync(stream, maxBytes, ct);
            }
            catch (FileTooLargeException)
            {
                return Results.Problem($"File exceeds the {maxBytes / 1_000_000} MB upload limit.",
                    statusCode: 413);
            }

            try
            {
                var existing = await store.GetByHashAsync(workspaceId, upload.Sha256, ct);
                if (existing is not null)
                {
                    storage.Discard(upload);
                    return Results.Ok(FileView.Of(existing, duplicate: true));
                }

                var storageKey = storage.Commit(upload, workspaceId);
                var (record, inserted) = await store.InsertAsync(
                    workspaceId, type, gateway, Path.GetFileName(file.FileName),
                    storageKey, upload.Sha256, upload.SizeBytes, CurrentUser.Id(http.User), ct);

                return inserted
                    ? Results.Created($"/api/workspaces/{workspaceId}/files/{record.Id}",
                        FileView.Of(record, duplicate: false))
                    : Results.Ok(FileView.Of(record, duplicate: true));
            }
            catch
            {
                storage.Discard(upload);
                throw;
            }
        }).DisableAntiforgery();

        files.MapGet("/", async (Guid workspaceId, HttpContext http,
            IAuthStore auth, ISourceFileStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var list = await store.ListAsync(workspaceId, ct);
            return Results.Ok(list.Select(f => FileView.Of(f, duplicate: false)));
        });

        files.MapGet("/{fileId:guid}", async (Guid workspaceId, Guid fileId, HttpContext http,
            IAuthStore auth, ISourceFileStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var file = await store.GetAsync(workspaceId, fileId, ct);
            return file is null
                ? Results.Problem("File not found.", statusCode: 404)
                : Results.Ok(FileView.Of(file, duplicate: false));
        });
    }
}

public static class FileView
{
    public static object Of(SourceFileRecord f, bool duplicate) => new
    {
        f.Id, f.SourceType, f.Gateway, f.OriginalFilename, f.Sha256,
        f.SizeBytes, f.RowCount, f.Status, f.CreatedAt, duplicate
    };
}
