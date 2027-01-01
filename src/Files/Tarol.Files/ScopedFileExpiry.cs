using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tarol.Persistence;

namespace Tarol.Files;

/// <summary>Deletes uploads no event has kept, when the host starts and every <see cref="ScopedFileOptions.Interval"/>.</summary>
internal sealed partial class ScopedFileExpiry(IServiceProvider services, ScopedFileOptions options, ILogger<ScopedFileExpiry>? logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<IScopedFileStore>();                   // a wrong registration stops the start: nothing would ever be kept
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var infrastructure = InfrastructureClock.Of(services);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnce(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // a failed run (the database is down) must not stop the host; the next interval tries again
            catch (Exception e)
#pragma warning restore CA1031
            {
                if (logger is not null)
                    Failed(logger, e);
            }

            try
            {
                await Task.Delay(options.Interval, infrastructure, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task<int> RunOnce(CancellationToken cancellationToken)
    {
        var blobs = services.GetRequiredService<IScopedBlobStore>();
        var olderThan = services.GetRequiredService<TimeProvider>().GetUtcNow() - options.Expiry;
        var total = 0;
        int deleted;
        do
        {
            deleted = await blobs.DeleteUnkept(olderThan, options.Batch, cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == options.Batch);
        if (total > 0 && logger is not null)
            Expired(logger, total);
        return total;
    }

    [LoggerMessage(1, LogLevel.Information, "{Count} uploads that no event has kept were deleted after their time.")]
    private static partial void Expired(ILogger logger, int count);

    [LoggerMessage(2, LogLevel.Error, "Deleting expired uploads failed; it runs again after its interval.")]
    private static partial void Failed(ILogger logger, Exception exception);
}
