using Microsoft.Extensions.DependencyInjection;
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
        builder.Services.AddSingleton<ErasureParticipant>(static provider => new FilesEraser(provider.GetRequiredService<NpgsqlBlobStore>()));
        if (ensureSchema)
            builder.Services.AddSingleton(new StorePreparation("files", static (provider, cancellationToken)
                => provider.GetRequiredService<NpgsqlBlobStore>().Prepare(cancellationToken)));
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
