namespace Hisab.Infrastructure;

/// Resolves the local storage root identically for API and worker,
/// regardless of the working directory each was launched from.
/// An absolute Storage:LocalPath always wins. Otherwise the solution
/// root is found by walking up to Hisab.sln, preferring a data/files
/// directory that already contains uploads.
public static class StoragePath
{
    public static string Resolve(string? configured, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured))
            return configured;

        var solutionRoot = FindSolutionRoot(contentRoot)
                           ?? FindSolutionRoot(Directory.GetCurrentDirectory())
                           ?? FindSolutionRoot(AppContext.BaseDirectory);
        if (solutionRoot is null)
            return Path.GetFullPath(Path.Combine(contentRoot, configured ?? "data/files"));

        var candidates = new[]
        {
            Path.Combine(solutionRoot, "src", "Hisab.Api", "data", "files"),
            Path.Combine(solutionRoot, "data", "files")
        };
        return candidates.FirstOrDefault(c =>
                   Directory.Exists(c) && Directory.EnumerateFileSystemEntries(c).Any())
               ?? candidates[0];
    }

    private static string? FindSolutionRoot(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hisab.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
