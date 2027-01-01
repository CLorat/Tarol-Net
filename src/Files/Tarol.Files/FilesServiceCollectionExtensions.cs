using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>What a module says about its own files. The host adds the store: <see cref="FilesTarolBuilderExtensions.AddScopedFiles"/>.</summary>
public static class FilesServiceCollectionExtensions
{
    /// <summary>
    /// Files <typeparamref name="TEvent"/> names are kept from its commit on, in the same transaction: afterwards everybody the application
    /// lets into the scope reads and uses them, and time never deletes them. The commit is refused
    /// (<see cref="FileErrors.NotUsable"/>, 409) when one of them isn't there, is of another scope, or is somebody else's upload that was never kept.
    /// </summary>
    /// <remarks>
    /// Every module says it for its own events, before or after <see cref="FilesTarolBuilderExtensions.AddScopedFiles"/>, which the host calls once. Without that
    /// call the host doesn't start, and <see cref="TarolStore.Prepare"/> throws in a program that fills the store without starting a host. The same event
    /// named twice keeps what both name: it may hold two texts, and keeping a file twice is keeping it.
    /// </remarks>
    /// <example><code>
    /// services.KeepFiles&lt;Machine, Machine.ManualWritten&gt;((machine, e) => [new KeptFiles($"machine/{machine}/manual", e.Pictures)]);
    /// </code></example>
    /// <typeparam name="TAggregate">The aggregate that raises the event.</typeparam>
    /// <typeparam name="TEvent">The event, of the aggregate or of an entity in it.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="files">The files of an event, by scope; every one it names, also those kept before. It runs inside the commit: no I/O.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection KeepFiles<TAggregate, TEvent>(this IServiceCollection services, Func<Id<TAggregate>, TEvent, IEnumerable<KeptFiles>> files)
        where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
        where TEvent : DomainEvent
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(files);
        services.AddSingleton(new FileKeeper((commit, change) => commit.Aggregate == typeof(TAggregate) && change.Event is TEvent found
            ? files((Id<TAggregate>)commit.Stream.Id, found)
            : []));
        if (services.Any(static d => d.ServiceType == typeof(FileKeepers)))    // another module said so before
            return services;
        services.AddSingleton(static provider => new FileKeepers(provider.GetServices<FileKeeper>()));
        services.AddSingleton<IHostedService, KeptFilesCheck>();
        services.AddSingleton(new StorePreparation("kept files", static (provider, _) => CheckStore(provider)));
        return services;
    }

    private static Task CheckStore(IServiceProvider services)
        => services.GetService<ScopedFileOptions>() is not null && services.GetService<IScopedBlobStore>() is not null ? Task.CompletedTask
            : throw new InvalidOperationException(
                "Events of this application keep files (KeepFiles), but the host has no store for them: call AddScopedFiles() on the Tarol builder, once, with a blob store "
                + "(UseNpgsqlBlobStore() of Tarol.Files.Npgsql, or UseInMemoryBlobStore()).");

    /// <summary>Stops the start of a host whose modules keep files that it doesn't store.</summary>
    private sealed class KeptFilesCheck(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => CheckStore(services);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
