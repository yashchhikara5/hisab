using Hisab.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Database=hisab;Username=hisab;Password=hisab";
var storagePath = builder.Configuration["Storage:LocalPath"] ?? "../Hisab.Api/data/files";
if (!Path.IsPathRooted(storagePath))
    storagePath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, storagePath));

builder.Services.AddSingleton(new ProcessingStore(connectionString));
builder.Services.AddSingleton<ILeaseLock>(_ => new PostgresLeaseLock(connectionString));
builder.Services.AddSingleton<IFileStorage>(_ => new LocalFileStorage(storagePath));
builder.Services.AddSingleton(sp => new FileProcessor(
    sp.GetRequiredService<ProcessingStore>(),
    sp.GetRequiredService<ILeaseLock>(),
    sp.GetRequiredService<IFileStorage>(),
    sp.GetRequiredService<ILogger<FileProcessor>>(),
    instanceId: $"{Environment.MachineName}-{Guid.NewGuid():N}"));
builder.Services.AddHostedService<ProcessingWorker>();

await builder.Build().RunAsync();

/// Polls for claimable files and processes them with bounded concurrency
/// (backpressure: at most Worker:MaxConcurrentFiles large files in flight).
/// The lease lock, not the transport, is what makes processing
/// effectively-once — SQS can replace polling later without changing
/// FileProcessor. See docs/adr/0007-worker-claim-and-lease.md.
public sealed class ProcessingWorker(
    ProcessingStore store,
    FileProcessor processor,
    IConfiguration config,
    ILogger<ProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maxConcurrent = Math.Max(1, config.GetValue("Worker:MaxConcurrentFiles", 2));
        var pollSeconds = Math.Max(1, config.GetValue("Worker:PollSeconds", 2));
        using var gate = new SemaphoreSlim(maxConcurrent);
        logger.LogInformation("Hisab worker started (max {Max} files in flight)", maxConcurrent);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var files = await store.GetClaimableFilesAsync(maxConcurrent * 4, stoppingToken);
                if (files.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
                    continue;
                }

                var tasks = files.Select(async file =>
                {
                    await gate.WaitAsync(stoppingToken);
                    try { await processor.ProcessAsync(file, stoppingToken); }
                    finally { gate.Release(); }
                });
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Worker poll failed; retrying in {PollSeconds}s", pollSeconds);
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
            }
        }
    }
}
