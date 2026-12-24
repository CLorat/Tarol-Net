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
    /// Whether the store holds no event yet, also before the host starts: prepares the store (<see cref="Prepare"/>), then asks
    /// the store's <see cref="IStoreSeed"/> (both stores of Tarol register one). A store without one is asked through its feed,
    /// which does not show an event behind the feed's horizon (a long-running transaction holds it back).
    /// </summary>
    /// <param name="services">The application's services, with an <see cref="IStoreSeed"/> or an <see cref="IEventFeed"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="true"/> when the store has no event.</returns>
    public static async Task<bool> IsEmpty(IServiceProvider services, CancellationToken cancellationToken)
    {
        await Prepare(services, cancellationToken).ConfigureAwait(false);
        return await HoldsNoEvent(services, services.GetService<IStoreSeed>(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fills an empty store once, also before the host starts (DATA-4): prepares the store (<see cref="Prepare"/>), then runs
    /// <paramref name="fill"/> through the store's <see cref="IStoreSeed"/>: only into a store with no event and no recorded
    /// seed, one caller at a time (a second starting instance waits, then finds the seed done), and recorded, so a seed that
    /// stopped half-way is refused at every later start instead of being taken for data in use. A store without an
    /// <see cref="IStoreSeed"/> gets <paramref name="fill"/> when its feed is empty, unrecorded and unlocked.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="name">The seed's name in the record and in the refusal, e.g. the context's name.</param>
    /// <param name="fill">Writes the seed through the application's commands.</param>
    /// <param name="cancellationToken">Cancels the wait and the seed.</param>
    /// <returns><see langword="true"/> when the seed ran now, <see langword="false"/> when the store held data or a finished seed.</returns>
    /// <exception cref="SeedIncompleteException">An earlier seed started and did not finish: the store holds a part of it.</exception>
    public static async Task<bool> SeedIfEmpty(IServiceProvider services, string name, Func<CancellationToken, Task> fill, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fill);
        await Prepare(services, cancellationToken).ConfigureAwait(false);
        if (services.GetService<IStoreSeed>() is { } seed)
            return await seed.Fill(name, fill, cancellationToken).ConfigureAwait(false);
        if (!await HoldsNoEvent(services, null, cancellationToken).ConfigureAwait(false))
            return false;
        await fill(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async ValueTask<bool> HoldsNoEvent(IServiceProvider services, IStoreSeed? seed, CancellationToken cancellationToken)
    {
        if (seed is not null)
            return await seed.IsEmpty(cancellationToken).ConfigureAwait(false);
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
