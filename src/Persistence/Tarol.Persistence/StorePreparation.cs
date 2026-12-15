using Microsoft.Extensions.DependencyInjection;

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
}
