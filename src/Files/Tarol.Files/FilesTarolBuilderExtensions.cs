using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    /// <summary>
    /// Registers the <see cref="IScopedFileStore"/>: files with a scope the application names, such as the pictures of a text. Say which
    /// events keep them; what no event keeps is deleted after <see cref="ScopedFileOptions.Expiry"/> by a hosted service. Needs a key
    /// store and a blob store like <see cref="AddFiles"/>, and the event store of the same kind: the mark is set in its transaction.
    /// </summary>
    /// <example><code>
    /// builder.UseNpgsqlStore(…).UseNpgsqlKeyStore().UseNpgsqlBlobStore()
    ///     .AddScopedFiles(o => o.KeepOn&lt;Machine, Machine.ManualWritten&gt;((machine, e) => [new KeptFiles($"machine/{machine}/manual", e.Pictures)]));
    /// </code></example>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">What keeps files, and after which time the others are deleted.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">No event keeps files, a time is out of range, or it was called before.</exception>
    public static TarolBuilder AddScopedFiles(this TarolBuilder builder, Action<ScopedFileOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (builder.Services.Any(static d => d.ServiceType == typeof(ScopedFileOptions)))
            throw new InvalidOperationException("AddScopedFiles was called before: name every event that keeps files in one call.");
        var options = new ScopedFileOptions();
        configure(options);
        options.Check();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IScopedFileStore>(static provider =>
        {
            var blobs = provider.GetService<IScopedBlobStore>() ?? throw new InvalidOperationException(
                "AddScopedFiles needs a blob store that holds files with a scope: call UseInMemoryBlobStore(), or UseNpgsqlBlobStore() of Tarol.Files.Npgsql.");
            if (blobs.CannotKeep(provider) is { } problem)
                throw new InvalidOperationException(problem);
            return new ScopedFileStore(blobs, provider.GetService<IKeyStore>() ?? throw new InvalidOperationException(
                "Tarol.Files encrypts every file and needs a key store: call UseNpgsqlKeyStore() of Tarol.Persistence.Npgsql, or AddDataProtection() and UseInMemoryKeyStore() of Tarol.DataProtection."),
                provider.GetRequiredService<TimeProvider>());
        });
        builder.Services.AddSingleton<IHostedService>(static provider => new ScopedFileExpiry(provider,
            provider.GetRequiredService<ScopedFileOptions>(), provider.GetService<ILogger<ScopedFileExpiry>>()));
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
        builder.Services.AddSingleton<IScopedBlobStore>(static provider => provider.GetRequiredService<InMemoryBlobStore>());
        builder.Services.AddSingleton<IInMemoryCommitPart>(static provider => new InMemoryKeptFiles(provider));
        return builder;
    }
}
