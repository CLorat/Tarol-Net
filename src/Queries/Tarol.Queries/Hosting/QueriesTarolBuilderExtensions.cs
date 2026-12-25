using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tarol.Persistence;

namespace Tarol.Queries;

/// <summary>The projections a process hosts (<see cref="QueriesTarolBuilderExtensions.AddProjections"/>).</summary>
public sealed class ProjectionsBuilder
{
    internal ProjectionsBuilder(IServiceCollection services)
    {
        Services = services;
        services.TryAddSingleton(static _ => new ProjectionConcurrency());
    }

    /// <summary>The application's services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The options every projection starts from (batch, poll, backoff).</summary>
    public ProjectionOptions Defaults { get; } = new();

    /// <summary>Hosts the row projection <typeparamref name="TRow"/> (a <see cref="ProjectionHost{TRow}"/> hosted service, told
    /// to the <see cref="IProjectionObserver"/>s in DI).</summary>
    /// <typeparam name="TRow">The <see cref="ProjectionAttribute"/> row record.</typeparam>
    /// <param name="configure">Options of this projection, after <see cref="Defaults"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The projection is hosted already, its rows are an SQL projection's (<see cref="ProjectionAttribute.Sql"/>),
    /// or its copies (<see cref="FromAttribute{TFrom}"/>) form a cycle.</exception>
    public ProjectionsBuilder Add<TRow>(Action<ProjectionOptions>? configure = null)
        where TRow : class, IProjection<TRow>
    {
        if (TRow.Sql)
            throw new InvalidOperationException($"The rows of '{TRow.Name}' v{TRow.Version} are written by an ISqlProjection<{typeof(TRow).Name}> (Sql = true): add that projection, not the row.");
        ProjectionCopies<TRow>.ThrowOnCycle();
        ProjectionRollups<TRow>.Register();                                         // §23: before any host of a referencing projection writes
        Once(TRow.Name, TRow.Version);
        Services.AddSingleton(provider => new ProjectionHost<TRow>(
            provider.GetRequiredService<IEventFeed>(),
            provider.GetRequiredService<IReadModels>().Store<TRow>(),
            Options(configure),
            InfrastructureClock.Of(provider),
            provider.GetService<ILogger<ProjectionHost<TRow>>>(),
            provider.GetService<IFeedSignal>(),
            provider.GetService<IProjectionGate>(),
            provider.GetService<IMeterFactory>())
        {
            Observers = [.. provider.GetServices<IProjectionObserver>()],
            Concurrency = provider.GetService<ProjectionConcurrency>(),
            Quarantine = provider.GetService<IProjectionQuarantine>(),
            Siblings = provider.GetServices<ProjectionHost>,
        });
        Services.AddSingleton<ProjectionHost>(static provider => provider.GetRequiredService<ProjectionHost<TRow>>());
        Services.AddSingleton<IHostedService>(static provider => provider.GetRequiredService<ProjectionHost<TRow>>());
        Services.AddSingleton<ErasureParticipant>(static provider => new ProjectionEraser<TRow>(provider));   // step 16C (DP-5)
        Services.TryAddSingleton(static provider => new ProjectionHosts(provider.GetServices<ProjectionHost>()));
        return this;
    }

    /// <summary>
    /// How many projection batches of this process run at once, and so how many pooled connections the projections hold at
    /// most (<see cref="ProjectionConcurrency"/>; default <see cref="ProjectionConcurrency.DefaultMax"/>, 8). A feed
    /// <c>NOTIFY</c> wakes every projection at once: without the limit an app with 96 projections borrowed 96 connections.
    /// Raise it for faster parallel catch-up when the pool and <c>max_connections</c> allow; the last call wins.
    /// </summary>
    /// <param name="max">The limit (≥ 1).</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is less than 1.</exception>
    public ProjectionsBuilder MaxConcurrentBatches(int max)
    {
        var concurrency = new ProjectionConcurrency(max);
        Services.RemoveAll<ProjectionConcurrency>();
        Services.AddSingleton(concurrency);
        return this;
    }

    /// <summary>Adds the projections of every module <c>AddTarol(modules)</c> registered (<see cref="ProjectionModule"/>, TN-8).</summary>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">The application was not registered with modules.</exception>
    public ProjectionsBuilder AddModules() => Add(Tarol.Persistence.TarolModules.In(Services));

    /// <summary>Adds the projections of the given modules (<see cref="ProjectionModule"/>, TN-8).</summary>
    /// <param name="modules">The modules.</param>
    /// <returns>The builder.</returns>
    public ProjectionsBuilder Add(IEnumerable<Tarol.Persistence.TarolModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        foreach (var module in modules)
            module.Part<ProjectionModule>()?.Add(this);
        return this;
    }

    /// <summary>Hosts an <see cref="ISqlProjection"/> (needs a store implementing <see cref="ISqlProjectionStore"/>: <c>UseNpgsqlReadModels</c>).</summary>
    /// <param name="projection">The projection.</param>
    /// <param name="configure">Options of this projection, after <see cref="Defaults"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The projection is hosted already.</exception>
    public ProjectionsBuilder Add(ISqlProjection projection, Action<ProjectionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        Once(projection.Name, projection.Version);
        var host = new HostSlot();
        Services.AddSingleton<ProjectionHost>(provider => host.Get(provider, projection, Options(configure)));
        Services.AddSingleton<IHostedService>(provider => host.Get(provider, projection, Options(configure)));
        Services.TryAddSingleton(static provider => new ProjectionHosts(provider.GetServices<ProjectionHost>()));
        return this;
    }

    /// <summary>
    /// Makes the process ready (the <c>ready</c> health group of <c>AddOperations</c>) only when every projection it hosts is
    /// current (TN-26, Tatalu FB-INT2-3). Opt-in: a worker that rebuilds a new projection version is not ready meanwhile.
    /// </summary>
    /// <returns>This builder.</returns>
    public ProjectionsBuilder ReadyWhenCurrent()
    {
        Services.TryAddSingleton(static provider => new ProjectionHosts(provider.GetServices<ProjectionHost>()));
        Services.AddSingleton(new ReadinessCheck("projections", static provider =>
            Readiness(provider.GetRequiredService<ProjectionHosts>())));
        return this;
    }

    private static string? Readiness(ProjectionHosts hosts)
    {
        var building = hosts.Building;
        if (building.Count == 0)
            return null;
        var failing = hosts.Failing;
        return "building: " + string.Join(", ", building) + (failing.Count > 0 ? "; failing: " + string.Join("; ", failing) : "");
    }

    private readonly HashSet<(string, int)> _added = [];

    private void Once(string name, int version)
    {
        if (!_added.Add((name, version)))
            throw new InvalidOperationException($"The projection '{name}' v{version} is added twice.");
    }

    private ProjectionOptions Options(Action<ProjectionOptions>? configure)
    {
        var options = Defaults.Copy();
        configure?.Invoke(options);
        options.Validate();
        return options;
    }

    private sealed class HostSlot
    {
        private readonly Lock _gate = new();
        private SqlProjectionHost? _host;

        public SqlProjectionHost Get(IServiceProvider provider, ISqlProjection projection, ProjectionOptions options)
        {
            lock (_gate)
                return _host ??= new SqlProjectionHost(projection,
                    provider.GetRequiredService<IEventFeed>(),
                    provider.GetService<ISqlProjectionStore>()
                        ?? throw new InvalidOperationException($"The SQL projection '{projection.Name}' needs a store that runs SQL: UseNpgsqlReadModels()."),
                    options,
                    InfrastructureClock.Of(provider),
                    provider.GetService<ILogger<SqlProjectionHost>>(),
                    provider.GetService<IFeedSignal>(),
                    provider.GetService<IProjectionGate>(),
                    provider.GetService<IMeterFactory>())
                {
                    Observers = [.. provider.GetServices<IProjectionObserver>()],
                    Concurrency = provider.GetService<ProjectionConcurrency>(),
                    Quarantine = provider.GetService<IProjectionQuarantine>(),
                    Siblings = provider.GetServices<ProjectionHost>,
                };
        }
    }
}

/// <summary>Registers read stores and projection hosts on the one Tarol builder (R-14).</summary>
public static class QueriesTarolBuilderExtensions
{
    /// <summary>
    /// The in-memory read stores (<see cref="InMemoryReadModels"/>, tests and prototypes) as <see cref="IReadModels"/>, and
    /// <see cref="IProjectionPositions"/>. Register them in every process that reads or hosts projections.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder UseInMemoryReadModels(this TarolBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<InMemoryReadModels>();
        builder.Services.TryAddSingleton<IReadModels>(static provider => provider.GetRequiredService<InMemoryReadModels>());
        if (!builder.Services.Any(static d => d.ServiceType == typeof(IProjectionQuarantine)))
            builder.UseProjectionQuarantine(static _ => new InMemoryProjectionQuarantine());
        return builder.AddProjectionPositions();
    }

    /// <summary>
    /// Where the projections and the search index hosted here set streams aside whose data they cannot apply
    /// (<see cref="ProjectionHost.Quarantine"/>), with its dead letters (<see cref="DeadLetterKinds.Projections"/>) and the signal
    /// <see cref="OperationsSignals.ProjectionsQuarantined"/>. The read stores call it; call it yourself only with a read store of
    /// your own. The last call wins.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="quarantine">Creates the quarantine.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder UseProjectionQuarantine(this TarolBuilder builder, Func<IServiceProvider, IProjectionQuarantine> quarantine)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(quarantine);
        var first = !builder.Services.Any(static d => d.ServiceType == typeof(IProjectionQuarantine));
        builder.Services.RemoveAll<IProjectionQuarantine>();
        builder.Services.AddSingleton(quarantine);
        if (!first)
            return builder;
        builder.Services.AddSingleton<IDeadLetterSource>(static provider => provider.GetRequiredService<IProjectionQuarantine>());
        builder.Services.AddSingleton(new OperationsSignal(OperationsSignals.Meter, OperationsSignals.ProjectionsQuarantined, "{stream}",
            "Streams the projections set aside because their data cannot be applied.", static (provider, ct) => provider.GetRequiredService<IProjectionQuarantine>().Count(ct)));
        return builder;
    }

    /// <summary>
    /// Registers <see cref="IProjectionPositions"/> over the registered <see cref="IReadModels"/> and this process's hosts
    /// (read stores call it; call it yourself only with a read store of your own).
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder AddProjectionPositions(this TarolBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<IProjectionPositions>(static provider => new ProjectionPositions(
            provider.GetRequiredService<IReadModels>(), provider.GetServices<ProjectionHost>(), InfrastructureClock.Of(provider)));
        return builder;
    }

    /// <summary>
    /// Registers findings over the read stores (<see cref="IFindings"/>; served by <c>MapTarolFindings</c>): rules a generator
    /// writes (<see cref="FindingRule{TRow, TAggregate}"/>). Register it in the process that reads; the rows' projections are
    /// hosted like any (<see cref="AddProjections"/>). Calls add to one registry.
    /// </summary>
    /// <example><code>builder.AddFindings(f =&gt; f.Add(LandscapeFindings.Rules));</code></example>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Adds the rules and sets the zone of <c>today</c>.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder AddFindings(this TarolBuilder builder, Action<FindingRegistry> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var registry = builder.Services.FirstOrDefault(static d => d.ServiceType == typeof(FindingRegistry))?.ImplementationInstance as FindingRegistry;
        if (registry is null)
        {
            registry = new FindingRegistry();
            builder.Services.AddSingleton(registry);
            builder.Services.TryAddSingleton<IFindings>(static provider => new Findings(provider.GetRequiredService<FindingRegistry>(),
                provider.GetRequiredService<IReadModels>(), provider.GetRequiredService<IProjectionPositions>()));
        }
        configure(registry);
        return builder;
    }

    /// <summary>
    /// Hosts projections in this process (the worker): one <see cref="ProjectionHost"/> per projection, reading the store's
    /// <see cref="IEventFeed"/> and writing to the registered <see cref="IReadModels"/>.
    /// </summary>
    /// <example><code>builder.UseNpgsqlStore(cs).UseNpgsqlReadModels().AddProjections(p => p.Add&lt;AuctionRow&gt;());</code></example>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Adds the projections.</param>
    /// <returns>The builder.</returns>
    public static TarolBuilder AddProjections(this TarolBuilder builder, Action<ProjectionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        configure(new ProjectionsBuilder(builder.Services));
        return builder;
    }
}
