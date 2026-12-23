using System.Security.Cryptography;

namespace Hisab.Infrastructure;

public sealed class FileTooLargeException(long maxBytes)
    : Exception($"File exceeds the {maxBytes} byte upload limit.")
{
    public long MaxBytes { get; } = maxBytes;
}

public sealed record StoredUpload(string TempPath, string Sha256, long SizeBytes);

/// Raw-file storage. Uploads stream to a temp file while their SHA-256 is
/// computed incrementally — the file is never held in memory — then commit
/// to a hash-addressed key. Local disk for dev/demo; an S3 implementation
/// (pre-signed URLs) slots in behind this interface for production.
/// See docs/adr/0006-hash-dedupe-and-storage.md.
public interface IFileStorage
{
    Task<StoredUpload> SaveTempAsync(Stream source, long maxBytes, CancellationToken ct = default);
    /// Moves the temp file to its hash-addressed key and returns that key.
    /// If the key already exists (same content), the temp copy is discarded.
    string Commit(StoredUpload upload, Guid workspaceId);
    void Discard(StoredUpload upload);
    Stream OpenRead(string storageKey);
}

public sealed class LocalFileStorage(string rootPath) : IFileStorage
{
    private string TempDir => Path.Combine(rootPath, ".tmp");

    public async Task<StoredUpload> SaveTempAsync(Stream source, long maxBytes, CancellationToken ct = default)
    {
        Directory.CreateDirectory(TempDir);
        var tempPath = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".upload");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            var buffer = new byte[81920];
            await using (var file = new FileStream(tempPath, FileMode.CreateNew,
                             FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > maxBytes) throw new FileTooLargeException(maxBytes);
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return new StoredUpload(tempPath, sha256, size);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public string Commit(StoredUpload upload, Guid workspaceId)
    {
        var key = $"{workspaceId}/{upload.Sha256}.csv";
        var destination = Path.Combine(rootPath, workspaceId.ToString(), upload.Sha256 + ".csv");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
        {
            // Identical content already stored (hash-addressed): keep one copy.
            TryDelete(upload.TempPath);
        }
        else
        {
            File.Move(upload.TempPath, destination);
        }
        return key;
    }

    public void Discard(StoredUpload upload) => TryDelete(upload.TempPath);

    public Stream OpenRead(string storageKey) =>
        new FileStream(Path.Combine(rootPath, storageKey), FileMode.Open,
            FileAccess.Read, FileShare.Read, 81920, useAsync: true);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* temp cleanup is best-effort */ }
    }
}
