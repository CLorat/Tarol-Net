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
    /// Registers the <see cref="IScopedFileStore"/>: files with a scope the application names, such as the pictures of a text. The host calls
    /// it once; which events keep them, each module says with <see cref="FilesServiceCollectionExtensions.KeepFiles"/>, before or after. What no event keeps is
    /// deleted after <see cref="ScopedFileOptions.Expiry"/> by a hosted service, so without one <c>KeepFiles</c> the host doesn't start. Needs a key
    /// store and a blob store like <see cref="AddFiles"/>, and the event store of the same kind: the mark is set in its transaction.
    /// </summary>
    /// <example><code>
    /// builder.UseNpgsqlStore(…).UseNpgsqlKeyStore().UseNpgsqlBlobStore().AddScopedFiles();
    /// services.KeepFiles&lt;Machine, Machine.ManualWritten&gt;((machine, e) => [new KeptFiles($"machine/{machine}/manual", e.Pictures)]);
    /// </code></example>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">After which time files that no event keeps are deleted, and how often they are looked for.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A time is out of range, or it was called before.</exception>
    public static TarolBuilder AddScopedFiles(this TarolBuilder builder, Action<ScopedFileOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(static d => d.ServiceType == typeof(ScopedFileOptions)))
            throw new InvalidOperationException("AddScopedFiles was called before: the host calls it once, and each module names its events that keep files with services.KeepFiles<TAggregate, TEvent>(…).");
        var options = new ScopedFileOptions();
        configure?.Invoke(options);
        options.Check();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IScopedFileStore>(static provider =>
        {
            var blobs = provider.GetService<IScopedBlobStore>() ?? throw new InvalidOperationException(
                "AddScopedFiles needs a blob store that holds files with a scope: call UseInMemoryBlobStore(), or UseNpgsqlBlobStore() of Tarol.Files.Npgsql.");
            if (provider.GetService<FileKeepers>() is null)
                throw new InvalidOperationException("No event keeps files with a scope, so every one would be deleted after its time: name those that do with services.KeepFiles<TAggregate, TEvent>(…).");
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
