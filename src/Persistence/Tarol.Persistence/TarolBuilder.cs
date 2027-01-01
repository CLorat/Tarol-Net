using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tarol.Persistence;

/// <summary>
/// One registration for a Tarol application (docs/architecture/rest.md §10, R-14): <c>services.AddTarol(…)</c>
/// (<c>Tarol.Changes</c>) creates it with the codec and the JSON options; each package adds its part:
/// <see cref="UseInMemoryStore"/> here, <c>UseNpgsqlStore</c> (<c>Tarol.Persistence.Npgsql</c>), <c>AddReactionWorker</c>
/// (<c>Tarol.Sagas</c>), <c>AddSecurity</c> (<c>Tarol.Security</c>). Stores read <see cref="Reactions"/> when they are
/// resolved, so <see cref="WithReactions"/> may follow the store; the worker needs the reactions when it is added.
/// </summary>
public sealed class TarolBuilder
{
    private readonly List<IOutboxReactions> _rows = [];

    /// <summary>Creates the builder; called by <c>AddTarol</c>.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="json">The JSON options of the event payloads and the stored state (the app's context, value objects first).</param>
    /// <param name="codec">The event codec with the application's aggregates.</param>
    public TarolBuilder(IServiceCollection services, JsonSerializerOptions json, EventCodec codec)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(codec);
        Services = services;
        Json = json;
        Codec = codec;
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(codec);
    }

    /// <summary>The application's services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The JSON options of payloads and stored state.</summary>
    public JsonSerializerOptions Json { get; }

    /// <summary>The event codec.</summary>
    public EventCodec Codec { get; }

    /// <summary>The modules the application was registered with (<c>AddTarol(modules)</c>, TN-8); empty without modules.</summary>
    public IReadOnlyList<TarolModule> Modules { get; init; } = [];

    /// <summary>The reactions the store writes outbox rows for, if any (<see cref="WithReactions"/>).</summary>
    public IOutboxReactions? Reactions { get; private set; }

    /// <summary>
    /// Everything the store writes outbox rows for: <see cref="Reactions"/> and the rows other packages add with
    /// <see cref="WithOutboxRows"/> (publications and effects of <c>Tarol.Messaging</c>). Stores read it when they are resolved.
    /// </summary>
    public IOutboxReactions? OutboxTable => OutboxReactions.Combine([Reactions, .. _rows]);

    /// <summary>
    /// The rows added with <see cref="WithOutboxRows"/>, in order (BC-25: the UI push of <c>Tarol.Messaging.SignalR</c> reads the
    /// publications among them to describe its topics). Read it when services are resolved: rows may be added after a package.
    /// </summary>
    public IReadOnlyList<IOutboxReactions> OutboxRows => _rows;

    /// <summary>Whether a store was registered.</summary>
    public bool HasStore { get; private set; }

    /// <summary>
    /// Whether the registered store is the in-memory one (<see cref="UseInMemoryStore"/>): what an application asks to register
    /// its read models, history and search index where the store is.
    /// </summary>
    public bool UsesInMemoryStore { get; private set; }

    /// <summary>The store writes an outbox row per (event, reaction) in each commit; the API process needs this too, the
    /// worker (<c>AddReactionWorker</c>) runs the rows.</summary>
    /// <param name="reactions">The reactions (<c>GeneratedReactions.Set</c>).</param>
    /// <returns>The builder.</returns>
    public TarolBuilder WithReactions(IOutboxReactions reactions)
    {
        ArgumentNullException.ThrowIfNull(reactions);
        Reactions = reactions;
        return this;
    }

    /// <summary>
    /// Adds outbox rows next to the reactions (publications, effects): the store writes them in the same commit and the
    /// reaction worker runs them with the handler the package registers. Order-independent with <see cref="WithReactions"/>.
    /// </summary>
    /// <param name="rows">The rows' table.</param>
    /// <returns>The builder.</returns>
    public TarolBuilder WithOutboxRows(IOutboxReactions rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _rows.Add(rows);
        return this;
    }

    /// <summary>
    /// Runs polling, retry backoffs and leases on <paramref name="time"/> instead of business time (N-24, <see cref="InfrastructureClock"/>):
    /// a test or training installation can then pause, slow or jump its business <see cref="TimeProvider"/>. Usually
    /// <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <param name="time">The infrastructure's clock.</param>
    /// <returns>The builder.</returns>
    public TarolBuilder UseInfrastructureTime(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        Services.RemoveAll<InfrastructureClock>();
        Services.AddSingleton(new InfrastructureClock(time));
        return this;
    }

    /// <summary>The in-memory store (tests, prototypes): <see cref="IAggregateStore"/>, <see cref="IAggregateReader"/>,
    /// <see cref="IEventFeed"/>, <see cref="IOutbox"/>, <see cref="IJobRows"/> and, unless one is registered, the users
    /// directory (<see cref="IUserNames"/>, an <see cref="InMemoryUserNames"/>) and the store's seed (<see cref="IStoreSeed"/>). It loses every event when the process stops:
    /// in a host whose environment is not Development it logs a warning when the store is created (event id 8020; the workers
    /// and the operations snapshot create it when the host starts, an API alone with its first request), and
    /// <see cref="TarolStore.InMemoryOutsideDevelopment"/> answers the same text (the <c>tarol-store</c> health check of
    /// <c>Tarol.Operations</c> reports it as Degraded). Without an <see cref="Microsoft.Extensions.Hosting.IHostEnvironment"/> (a bare service collection in a
    /// test) nothing is reported.</summary>
    /// <param name="lookups">The unique lookups, if any.</param>
    /// <returns>The builder.</returns>
    public TarolBuilder UseInMemoryStore(StoreLookups? lookups = null)
    {
        Services.TryAddSingleton<IUserNames>(static provider => new InMemoryUserNames(provider.GetRequiredService<TimeProvider>()));
        Services.TryAddSingleton<ISignInCodes>(new InMemorySignInCodes());
        Services.TryAddSingleton<ISettingStore>(static provider => new InMemorySettingStore(provider.GetRequiredService<TimeProvider>()));
        UseInMemoryStoreCore(lookups);
        Services.TryAddSingleton<IStoreSeed>(static provider => provider.GetRequiredService<InMemoryAggregateStore>().Seed);
        UsesInMemoryStore = true;
        Services.AddSingleton<InMemoryStoreMarker>();
        return this;
    }

    /// <summary>
    /// Lets administrators change technical settings while the application runs (<see cref="TarolSettings"/>), e.g. the mail server and how long
    /// users are remembered; <c>MapTarolAdmin</c> of <c>Tarol.Operations</c> then serves them. What the deployment's configuration sets is the
    /// default they may change, except where a password belongs to it. Without this call only the configuration counts.
    /// </summary>
    /// <returns>The builder.</returns>
    public TarolBuilder AddAdminSettings()
    {
        Services.TryAddSingleton(static provider => new TarolSettings(provider.GetServices<SettingDefinition>(),
            provider.GetService<ISettingStore>() ?? throw new InvalidOperationException("AddAdminSettings needs a store: call UseNpgsqlStore or UseInMemoryStore."),
            provider.GetService<Microsoft.Extensions.Configuration.IConfiguration>(), provider.GetService<IKeyStore>()));
        return this;
    }

    private TarolBuilder UseInMemoryStoreCore(StoreLookups? lookups)
        => UseStore(provider =>
        {
            InMemoryStoreNotice.Warn(provider);
            return new InMemoryAggregateStore(provider.GetRequiredService<TimeProvider>(), Options(provider, lookups));
        }, static store => store.Outbox, static store => store.Jobs).WithInMemorySignals();

    private InMemoryStoreOptions Options(IServiceProvider provider, StoreLookups? lookups)
        => new()
        {
            Codec = Codec,
            StateOptions = Json,
            Reactions = OutboxTable,
            Lookups = lookups ?? new StoreLookups(),
            Keys = provider.GetService<IKeyStore>(),   // step 16: AddDataProtection with an in-memory key store seals in tests
            InfrastructureTime = InfrastructureClock.Of(provider),
            Parts = [.. provider.GetServices<IInMemoryCommitPart>()],
        };

    private TarolBuilder WithInMemorySignals()
    {
        foreach (var signal in InMemorySignals.All)
            Services.AddSingleton(signal);
        return this;
    }

    /// <summary>Registers a store: itself, <see cref="IAggregateStore"/>, <see cref="IAggregateReader"/>, its
    /// <see cref="IOutbox"/>, and <see cref="IEventFeed"/> / <see cref="IIdempotencyKeyPurge"/> / <see cref="IDataProtectionStore"/> /
    /// <see cref="IUniqueClaims"/> (with its <see cref="UniqueClaimsEraser"/>) when it implements them.</summary>
    /// <typeparam name="TStore">The store type.</typeparam>
    /// <param name="factory">Creates the store (once, as a singleton).</param>
    /// <param name="outbox">The store's outbox.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A store was registered already.</exception>
    public TarolBuilder UseStore<TStore>(Func<IServiceProvider, TStore> factory, Func<TStore, IOutbox> outbox)
        where TStore : class, IAggregateStore
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(outbox);
        return Register(factory, outbox, null);
    }

    /// <summary>Registers a store with its job rows (step 14): as <see cref="UseStore{TStore}(Func{IServiceProvider, TStore}, Func{TStore, IOutbox})"/>,
    /// and <see cref="IJobRows"/> for the job host (<c>AddJobs</c>, <c>Tarol.Jobs</c>).</summary>
    /// <typeparam name="TStore">The store type.</typeparam>
    /// <param name="factory">Creates the store (once, as a singleton).</param>
    /// <param name="outbox">The store's outbox.</param>
    /// <param name="jobs">The store's job rows.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A store was registered already.</exception>
    public TarolBuilder UseStore<TStore>(Func<IServiceProvider, TStore> factory, Func<TStore, IOutbox> outbox, Func<TStore, IJobRows> jobs)
        where TStore : class, IAggregateStore
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(jobs);
        return Register(factory, outbox, jobs);
    }

    private TarolBuilder Register<TStore>(Func<IServiceProvider, TStore> factory, Func<TStore, IOutbox> outbox, Func<TStore, IJobRows>? jobs)
        where TStore : class, IAggregateStore
    {
        if (HasStore)
            throw new InvalidOperationException("A store is registered already; a Tarol application has one store.");
        HasStore = true;
        Services.AddSingleton(factory);
        Services.AddSingleton<IAggregateStore>(static provider => provider.GetRequiredService<TStore>());
        Services.AddSingleton<IAggregateReader>(static provider => provider.GetRequiredService<TStore>());
        Services.AddSingleton(provider => outbox(provider.GetRequiredService<TStore>()));
        // the admin entry's dead letters (step 15, O-3): the store's own source when it has one (it audits), else the port
        Services.AddSingleton<IDeadLetterSource>(static provider => provider.GetRequiredService<IOutbox>() is IDeadLetterSource own
            ? own
            : new OutboxDeadLetterSource(provider.GetRequiredService<IOutbox>()));
        if (jobs is not null)
        {
            Services.AddSingleton(provider => jobs(provider.GetRequiredService<TStore>()));
            Services.AddSingleton<IDeadLetterSource>(static provider => provider.GetRequiredService<IJobRows>() is IDeadLetterSource own
                ? own
                : new JobDeadLetterSource(provider.GetRequiredService<IJobRows>()));
        }
        if (typeof(IEventFeed).IsAssignableFrom(typeof(TStore)))
            Services.AddSingleton(static provider => (IEventFeed)provider.GetRequiredService<TStore>());
        if (typeof(IIdempotencyKeyPurge).IsAssignableFrom(typeof(TStore)))
            Services.AddSingleton(static provider => (IIdempotencyKeyPurge)provider.GetRequiredService<TStore>());
        if (typeof(IDataProtectionStore).IsAssignableFrom(typeof(TStore)))
            Services.AddSingleton(static provider => (IDataProtectionStore)provider.GetRequiredService<TStore>());
        // C-16: the rebuild command, and erasing a tenant frees its unique keys
        if (typeof(IUniqueClaims).IsAssignableFrom(typeof(TStore)))
        {
            Services.AddSingleton(static provider => (IUniqueClaims)provider.GetRequiredService<TStore>());
            Services.AddSingleton<ErasureParticipant>(static provider => new UniqueClaimsEraser(provider.GetRequiredService<IUniqueClaims>()));
        }
        return this;
    }
}
