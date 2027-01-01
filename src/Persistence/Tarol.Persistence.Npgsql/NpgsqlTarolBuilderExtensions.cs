using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tarol.Persistence.Npgsql;

/// <summary>The PostgreSQL store on the <see cref="TarolBuilder"/>.</summary>
public static class NpgsqlTarolBuilderExtensions
{
    /// <summary>
    /// The PostgreSQL store on a data source built from <paramref name="connectionString"/> (slim, arrays enabled, Npgsql spans
    /// only inside an activity unless <see cref="NpgsqlStoreOptions.TraceRootCommands"/>; registered as the
    /// <see cref="NpgsqlDataSource"/>, disposed with the container). The builder's reactions and JSON options are used unless
    /// <paramref name="options"/> sets them.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="options">Schema, lookups, notify, …</param>
    /// <param name="ensureSchema">Run <see cref="NpgsqlAggregateStore.EnsureSchema(CancellationToken)"/> when the host starts, ahead of every other hosted service, also those registered before the store (upgrade, or verify with <see cref="NpgsqlStoreOptions.SchemaMode"/>), and register it as a <see cref="StorePreparation"/>, so <see cref="TarolStore.IsEmpty"/> works before the host starts.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder UseNpgsqlStore(this TarolBuilder builder, string connectionString, NpgsqlStoreOptions? options = null, bool ensureSchema = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var traceRoots = options?.TraceRootCommands ?? false;
        builder.Services.AddSingleton(_ =>
        {
            var source = new NpgsqlSlimDataSourceBuilder(connectionString).EnableArrays().AutoPrepareUnlessSet();
            if (!traceRoots)
                source.TraceOnlyInActivities();                                                     // O-6: no root spans from idle polls
            return source.Build();
        });
        return builder.UseNpgsqlStore(static provider => provider.GetRequiredService<NpgsqlDataSource>(), options, ensureSchema);
    }

    /// <summary>
    /// The PostgreSQL store on a data source the application provides (e.g. from Aspire's integration). Registers it as the
    /// <see cref="NpgsqlDataSource"/> unless one is registered already (step 15), so the read models and the dead letters find it.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="dataSource">Resolves the data source; it needs arrays enabled.</param>
    /// <param name="options">Schema, lookups, notify, …</param>
    /// <param name="ensureSchema">Run <see cref="NpgsqlAggregateStore.EnsureSchema(CancellationToken)"/> when the host starts, ahead of every other hosted service, also those registered before the store (upgrade, or verify with <see cref="NpgsqlStoreOptions.SchemaMode"/>), and register it as a <see cref="StorePreparation"/>, so <see cref="TarolStore.IsEmpty"/> works before the host starts.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder UseNpgsqlStore(this TarolBuilder builder, Func<IServiceProvider, NpgsqlDataSource> dataSource, NpgsqlStoreOptions? options = null,
        bool ensureSchema = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSource);
        // the read models (UseNpgsqlReadModels) and the dead letters (UseNpgsqlDeadLetters) resolve NpgsqlDataSource: register
        // the store's unless the application (or Aspire's integration) did (operations.md §5 item 13)
        builder.Services.TryAddSingleton(dataSource);
        builder.UseStore(provider =>
        {
            var configured = options ?? new NpgsqlStoreOptions();
            return new NpgsqlAggregateStore(dataSource(provider), builder.Codec, provider.GetRequiredService<TimeProvider>(), configured with
            {
                Reactions = configured.Reactions ?? builder.OutboxTable,
                StateOptions = configured.StateOptions ?? builder.Json,
                Keys = configured.Keys ?? provider.GetService<IKeyStore>(),   // step 16: UseNpgsqlKeyStore or AddDataProtection
                InfrastructureTime = configured.InfrastructureTime ?? InfrastructureClock.Of(provider),
                Parts = [.. configured.Parts, .. provider.GetServices<INpgsqlCommitPart>()],
            }, provider.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlAggregateStore>());
        }, static store => store.Outbox, static store => store.Jobs);
        // S-15: the users directory in the store's schema, unless the application registered one
        builder.Services.TryAddSingleton<IUserNames>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().Users);
        builder.Services.TryAddSingleton<ISignInCodes>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().SignInCodes);
        builder.Services.TryAddSingleton<ISettingStore>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().Settings);
        // DATA-4: a seed asks the store itself whether it is empty, runs once and is recorded
        builder.Services.TryAddSingleton<IStoreSeed>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().Seed);
        foreach (var signal in NpgsqlStoreSignals.All)
            builder.Services.AddSingleton(signal);
        builder.Services.AddSingleton<IDeadLetterRetention>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().Outbox);
        builder.Services.AddSingleton<IDeadLetterRetention>(static provider => provider.GetRequiredService<NpgsqlAggregateStore>().Jobs);
        if (ensureSchema)
            builder.Services.AddSingleton(new ReadinessCheck("schema", static provider => provider.GetRequiredService<NpgsqlAggregateStore>() is { Ensured: null } store
                ? $"the schema '{store.Schema}' is not ensured yet"
                : null));
        if (ensureSchema)
        {
            // N-40: code that uses the store before the host starts (a seed) prepares it through TarolStore.Prepare or IsEmpty
            builder.Services.AddSingleton(new StorePreparation("schema", static (provider, cancellationToken)
                => provider.GetRequiredService<NpgsqlAggregateStore>().EnsureSchema(cancellationToken)));
            EnsureSchemaFirst(builder.Services);
        }

        return builder;
    }

    /// <summary>
    /// The store where the application runs: PostgreSQL with <paramref name="connectionString"/> (as
    /// <see cref="UseNpgsqlStore(TarolBuilder, string, NpgsqlStoreOptions?, bool)"/>), else the in-memory store, which loses every
    /// event when the process stops and is therefore registered only in Development, or with <paramref name="allowInMemory"/>
    /// (a demo that starts from its seed). A missing or misspelt connection string elsewhere stops the start instead of
    /// answering healthy without a database. Read <see cref="TarolBuilder.UsesInMemoryStore"/> afterwards to register the read
    /// models, the history and the search index where the store is.
    /// </summary>
    /// <param name="builder">The Tarol builder.</param>
    /// <param name="connectionString">The connection string; <see langword="null"/>, empty or white space = none configured.</param>
    /// <param name="environment">The host's environment (<c>builder.Environment</c>).</param>
    /// <param name="options">Schema, lookups (also the in-memory store's), outbox reactions, state options.</param>
    /// <param name="allowInMemory">Register the in-memory store without a connection string outside Development too. It still
    /// logs its warning and <c>tarol-store</c> stays Degraded.</param>
    /// <param name="setting">The name of the missing setting for the error's text, e.g. <c>ConnectionStrings:Shop</c>.</param>
    /// <param name="ensureSchema">As for <see cref="UseNpgsqlStore(TarolBuilder, string, NpgsqlStoreOptions?, bool)"/>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">No connection string outside Development, and <paramref name="allowInMemory"/> is <see langword="false"/>.</exception>
    public static TarolBuilder UseNpgsqlOrInMemoryStore(this TarolBuilder builder, string? connectionString, IHostEnvironment environment,
        NpgsqlStoreOptions? options = null, bool allowInMemory = false, string? setting = null, bool ensureSchema = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.IsNullOrWhiteSpace(connectionString))
            return builder.UseNpgsqlStore(connectionString, options, ensureSchema);
        if (!allowInMemory && !environment.IsDevelopment())
            throw new InvalidOperationException(
                $"No connection string for the store ({setting ?? "none was passed"}) in the environment '{environment.EnvironmentName}'. " +
                "The in-memory store loses every event when the process stops, so it is registered only in Development. " +
                "Set the connection string, or pass allowInMemory: true for an installation that may start empty.");
        return builder.UseInMemoryStore(options?.Lookups);
    }

    /// <summary>
    /// Registers the schema's hosted service ahead of every hosted service registered so far (N-36): the host starts its services
    /// in registration order, so the projection, search, audit and reaction hosts read the feed only after the schema is ensured,
    /// also those registered before the store (<c>AddSearch</c> before <c>UseNpgsqlStore</c>).
    /// </summary>
    private static void EnsureSchemaFirst(IServiceCollection services)
    {
        var descriptor = ServiceDescriptor.Singleton<IHostedService, EnsureSchemaService>(
            static provider => new EnsureSchemaService(provider.GetRequiredService<NpgsqlAggregateStore>()));
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(IHostedService))
            {
                services.Insert(i, descriptor);
                return;
            }
        }
        services.Add(descriptor);
    }

    /// <summary>
    /// Registers an <see cref="NpgsqlKeyStore"/> on the store's data source as the <see cref="IKeyStore"/> (step 16, DP-1): the
    /// store then seals <c>[PersonalData]</c>. It needs an <see cref="IKeyEncryptionKey"/> in the container (the master key;
    /// <c>Tarol.DataProtection</c>'s <c>AddDataProtection</c> registers one from configuration).
    /// </summary>
    /// <param name="builder">The Tarol builder (after <c>UseNpgsqlStore</c>).</param>
    /// <param name="options">Schema (the store's) and cache bounds; <see langword="null"/> = defaults.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder UseNpgsqlKeyStore(this TarolBuilder builder, NpgsqlKeyStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton(provider => new NpgsqlKeyStore(provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<IKeyEncryptionKey>(),
            provider.GetRequiredService<TimeProvider>(), options, provider.GetService<ILoggerFactory>()?.CreateLogger<NpgsqlKeyStore>()));
        builder.Services.TryAddSingleton<IKeyStore>(static provider => provider.GetRequiredService<NpgsqlKeyStore>());
        // every process listens from the start: a process that never loads a key still drops its page cache on an erasure
        builder.Services.AddHostedService(static provider => new KeyListenerService(provider.GetRequiredService<NpgsqlKeyStore>()));
        return builder;
    }

    private sealed class KeyListenerService(NpgsqlKeyStore keys) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = keys.StartListening(CancellationToken.None); // not awaited: a database that is not up yet must not stop the host
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EnsureSchemaService(NpgsqlAggregateStore store) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => store.EnsureSchema(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
