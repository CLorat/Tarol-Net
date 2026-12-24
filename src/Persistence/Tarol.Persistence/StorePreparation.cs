using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tarol.Persistence;

/// <summary>
/// What a store needs done before it is used (N-40, Tarol Atlas 54): a package registers one as a singleton, e.g.
/// <c>UseNpgsqlStore</c> its <c>EnsureSchema</c>. The host does the same when it starts; <see cref="TarolStore.Prepare"/> does
/// it for code that uses the store before the host starts, such as a seed.
/// </summary>
/// <param name="Name">What is prepared, e.g. <c>schema</c>.</param>
/// <param name="Prepare">Services and a cancellation token in; idempotent, since the host prepares again when it starts.</param>
public sealed record StorePreparation(string Name, Func<IServiceProvider, CancellationToken, Task> Prepare);

/// <summary>The store as a whole, before the host starts (N-40, Tarol Atlas 54).</summary>
public static class TarolStore
{
    /// <summary>Runs every <see cref="StorePreparation"/>, in registration order.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="cancellationToken">Cancels the preparation.</param>
    /// <returns>A task.</returns>
    public static async Task Prepare(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var preparation in services.GetServices<StorePreparation>())
            await preparation.Prepare(services, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the store holds no event yet, also before the host starts: prepares the store (<see cref="Prepare"/>), then
    /// reads one event of the feed. A seed fills an empty store only, never one in use.
    /// </summary>
    /// <param name="services">The application's services, with an <see cref="IEventFeed"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="true"/> when the feed has no event.</returns>
    public static async Task<bool> IsEmpty(IServiceProvider services, CancellationToken cancellationToken)
    {
        await Prepare(services, cancellationToken).ConfigureAwait(false);
        await foreach (var _ in services.GetRequiredService<IEventFeed>().ReadAll(GlobalPosition.Start, 1, cancellationToken).ConfigureAwait(false))
            return false;
        return true;
    }

    /// <summary>
    /// Says that the application runs on the in-memory store (<see cref="TarolBuilder.UseInMemoryStore"/>) in a host whose
    /// environment is not Development: every event is lost when the process stops. The store logs this text as a warning when
    /// it is created, and the <c>tarol-store</c> health check of <c>Tarol.Operations</c> reports it as Degraded.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <returns>The text, or <see langword="null"/> with another store, in Development, or without an <see cref="IHostEnvironment"/>
    /// (a bare service collection in a test).</returns>
    public static string? InMemoryOutsideDevelopment(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<InMemoryStoreMarker>() is not null && services.GetService<IHostEnvironment>() is { } environment
            && !environment.IsDevelopment()
            ? $"the store is in memory in the environment '{environment.EnvironmentName}': every event is lost when the process stops (the in-memory store is for Development and tests; register a durable store such as UseNpgsqlStore)"
            : null;
    }
}

/// <summary>Registered by <see cref="TarolBuilder.UseInMemoryStore"/>: the store of this application is in memory.</summary>
internal sealed class InMemoryStoreMarker;

/// <summary>Logs <see cref="TarolStore.InMemoryOutsideDevelopment"/> when the in-memory store is created (once: it is a singleton).</summary>
internal static partial class InMemoryStoreNotice
{
    internal static void Warn(IServiceProvider services)
    {
        if (TarolStore.InMemoryOutsideDevelopment(services) is { } problem && services.GetService<ILoggerFactory>() is { } loggers)
            InMemory(loggers.CreateLogger("Tarol.Persistence.InMemoryStore"), problem);
    }

    [LoggerMessage(EventId = 8020, Level = LogLevel.Warning, Message = "Tarol: {Problem}")]
    private static partial void InMemory(ILogger logger, string problem);
}
