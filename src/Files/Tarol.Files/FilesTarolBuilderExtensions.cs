using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tarol.Persistence;

namespace Tarol.Files;

/// <summary>Files on the one Tarol builder: the <see cref="IFileStore"/> and one storage provider.</summary>
public static class FilesTarolBuilderExtensions
{
    /// <summary>
    /// Registers the <see cref="IFileStore"/> (<see cref="FileStore"/>). It needs a key store, because every file is encrypted
    /// (<c>UseNpgsqlKeyStore()</c> of Tarol.Persistence.Npgsql, or <c>UseInMemoryKeyStore()</c> of Tarol.DataProtection), and
    /// one blob store (<see cref="UseInMemoryBlobStore"/>, or <c>UseNpgsqlBlobStore()</c> of Tarol.Files.Npgsql).
    /// </summary>
    /// <example><code>builder.UseNpgsqlKeyStore().AddFiles().UseInMemoryBlobStore();</code></example>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the store is resolved without a key store or a blob store.</exception>
    public static TarolBuilder AddFiles(this TarolBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<IFileStore>(static provider => new FileStore(
            provider.GetService<IBlobStore>() ?? throw new InvalidOperationException(
                "Tarol.Files needs a blob store: call UseInMemoryBlobStore(), or UseNpgsqlBlobStore() of Tarol.Files.Npgsql."),
            provider.GetService<IKeyStore>() ?? throw new InvalidOperationException(
                "Tarol.Files encrypts every file and needs a key store: call UseNpgsqlKeyStore() of Tarol.Persistence.Npgsql, or AddDataProtection() and UseInMemoryKeyStore() of Tarol.DataProtection."),
            provider.GetRequiredService<TimeProvider>()));
        return builder;
    }

    /// <summary>Stores files in this process's memory (<see cref="InMemoryBlobStore"/>; tests and samples).</summary>
    /// <param name="builder">The builder.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Another blob store is registered already: register one provider.</exception>
    public static TarolBuilder UseInMemoryBlobStore(this TarolBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(static d => d.ServiceType == typeof(IBlobStore)))
            throw new InvalidOperationException("A blob store is registered already: register one provider (files are not copied between providers).");
        builder.Services.AddSingleton<InMemoryBlobStore>();
        builder.Services.AddSingleton<IBlobStore>(static provider => provider.GetRequiredService<InMemoryBlobStore>());
        return builder;
    }
}
