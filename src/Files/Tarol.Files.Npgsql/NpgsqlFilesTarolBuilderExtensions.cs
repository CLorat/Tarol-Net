using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;

namespace Tarol.Files.Npgsql;

/// <summary>Registers the PostgreSQL blob store of Tarol.Files (FI-C).</summary>
public static class NpgsqlFilesTarolBuilderExtensions
{
    /// <summary>
    /// Keeps files in PostgreSQL (<see cref="NpgsqlBlobStore"/>), by default in the event store's database and schema:
    /// <c>builder.UseNpgsqlStore(…).UseNpgsqlKeyStore().AddFiles().UseNpgsqlBlobStore()</c>. The tables are created on first
    /// use and by <see cref="TarolStore.Prepare"/>; a tenant erasure deletes the tenant's files (the erasure participant <c>files</c>).
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="schema">The schema, or <see langword="null"/> for the event store's (<c>tarol</c> without one).</param>
    /// <param name="dataSource">The database, or <see langword="null"/> for the registered <see cref="NpgsqlDataSource"/>.</param>
    /// <param name="ensureSchema"><see langword="false"/>: a migration tool runs <see cref="NpgsqlBlobStore.Script"/>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Another blob store is registered already: register one provider.</exception>
    public static TarolBuilder UseNpgsqlBlobStore(this TarolBuilder builder, string? schema = null, Func<IServiceProvider, NpgsqlDataSource>? dataSource = null,
        bool ensureSchema = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(static d => d.ServiceType == typeof(IBlobStore)))
            throw new InvalidOperationException("A blob store is registered already: register one provider (files are not copied between providers).");
        dataSource ??= static provider => provider.GetRequiredService<NpgsqlDataSource>();
        builder.Services.AddSingleton(provider => new NpgsqlBlobStore(dataSource(provider),
            schema ?? provider.GetService<NpgsqlAggregateStore>()?.Schema ?? NpgsqlSchema.DefaultSchema, ensureSchema));
        builder.Services.AddSingleton<IBlobStore>(static provider => provider.GetRequiredService<NpgsqlBlobStore>());
        builder.Services.AddSingleton<IScopedBlobStore>(static provider => provider.GetRequiredService<NpgsqlBlobStore>());
        builder.Services.AddSingleton<INpgsqlCommitPart>(static provider => new NpgsqlKeptFiles(provider));
        builder.Services.AddSingleton<ErasureParticipant>(static provider => new FilesEraser(provider.GetRequiredService<NpgsqlBlobStore>()));
        if (ensureSchema)
            builder.Services.AddSingleton(new StorePreparation("files", static (provider, cancellationToken)
                => provider.GetRequiredService<NpgsqlBlobStore>().Prepare(cancellationToken)));
        return builder;
    }

    /// <summary>
    /// Deletes files no current state refers to any more (files.md D3, option 1): a replaced photo, a cleared file, the files of
    /// a stream retention deleted. Every <see cref="NpgsqlFileSweepOptions.Interval"/> a hosted service deletes the files older
    /// than <see cref="NpgsqlFileSweepOptions.Grace"/> that no row of the event store's <c>streams</c> holds in its stored state.
    /// A file only an event refers to (a history view) is deleted too. A tenant with a stored state of another version of the model
    /// keeps its files until <see cref="NpgsqlAggregateStore.RebuildStates{T}"/> rewrote it. Needs <c>UseNpgsqlStore</c> in the same database and
    /// <see cref="UseNpgsqlBlobStore"/>.
    /// </summary>
    /// <example><code>builder.UseNpgsqlStore(…).UseNpgsqlKeyStore().AddFiles().UseNpgsqlBlobStore().SweepNpgsqlFiles();</code></example>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Grace, interval, batch, stream types without files.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">The options are out of range; or, when the host starts, no <see cref="NpgsqlBlobStore"/> or no event store is registered.</exception>
    public static TarolBuilder SweepNpgsqlFiles(this TarolBuilder builder, Action<NpgsqlFileSweepOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new NpgsqlFileSweepOptions();
        configure?.Invoke(options);
        if (options.Grace < TimeSpan.Zero || options.Interval <= TimeSpan.Zero || options.Batch < 1)
            throw new InvalidOperationException("NpgsqlFileSweepOptions: Grace must not be negative, Interval must be positive and Batch at least 1.");
        builder.Services.AddSingleton<IHostedService>(provider => new NpgsqlFileSweeper(
            provider.GetService<NpgsqlBlobStore>() ?? throw new InvalidOperationException("SweepNpgsqlFiles needs UseNpgsqlBlobStore()."),
            provider.GetService<NpgsqlAggregateStore>()?.Schema ?? throw new InvalidOperationException("SweepNpgsqlFiles needs the event store in the same database: UseNpgsqlStore(…)."),
            options, builder.Codec, provider.GetRequiredService<TimeProvider>(), provider.GetService<ILogger<NpgsqlFileSweeper>>()));
        return builder;
    }

    private sealed class FilesEraser(NpgsqlBlobStore store) : ErasureParticipant
    {
        public override string Name => "files";

        // FI-C: files carry no personal data yet (the owner, 2026-12-19); a subject's files come with FI-3's first case
        public override ValueTask Forget(Guid tenant, Guid subject, IReadOnlyList<StreamRef> streams, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public override async ValueTask ForgetTenant(Guid tenant, CancellationToken cancellationToken)
            => await store.ForgetTenant(tenant, cancellationToken).ConfigureAwait(false);
    }
}
