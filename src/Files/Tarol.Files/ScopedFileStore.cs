using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>The <see cref="IScopedFileStore"/>: checks, cleans, hashes and encrypts like <see cref="FileStore"/>, then writes through the <see cref="IScopedBlobStore"/>.</summary>
public sealed class ScopedFileStore : IScopedFileStore
{
    /// <summary>The most characters a scope has.</summary>
    public const int MaxScopeLength = 400;

    private readonly IScopedBlobStore _blobs;
    private readonly FileSealer _sealer;

    /// <summary>Creates the store.</summary>
    /// <param name="blobs">The storage provider.</param>
    /// <param name="keys">The key store that holds the tenants' files keys.</param>
    /// <param name="time">The clock for file ids and the expiry.</param>
    public ScopedFileStore(IScopedBlobStore blobs, IKeyStore keys, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(time);
        _blobs = blobs;
        _sealer = new FileSealer(keys, time);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="scope"/> is empty, too long or holds a NUL.</exception>
    public async ValueTask<Result<StoredFile>> Put(OperationContext context, string scope, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(rules);
        CheckScope(scope);
        if (UploaderOf(context) is not { } uploader)
            return FileErrors.NoUploader();
        var sealing = await _sealer.Seal(FileStore.TenantOf(context), content, declaredType, rules, measured: true, cancellationToken).ConfigureAwait(false);
        if (sealing.TryGetValue(out Violation? refused))
            return refused;
        var (info, ciphertext, size) = sealing.GetValueOrThrow();
        using (var stream = new MemoryStream(ciphertext, writable: false))
            await _blobs.Put(info, size, scope, uploader, stream, cancellationToken).ConfigureAwait(false);
        return new StoredFile(FileSealer.Ref(info), size);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="scope"/> is empty, too long or holds a NUL.</exception>
    public async ValueTask<Option<ScopedFile>> Open(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckScope(scope);
        if (await _blobs.Open(FileStore.TenantOf(context), scope, UploaderOf(context) ?? "", id.Value, cancellationToken).ConfigureAwait(false) is not var (blob, size, kept))
            return Option.None;
        return await _sealer.Open(blob.Info, blob.Ciphertext, cancellationToken).ConfigureAwait(false) is { } content
            ? new ScopedFile(FileSealer.Ref(blob.Info), size, kept, content)
            : Option.None;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="scope"/> is empty, too long or holds a NUL.</exception>
    public async ValueTask<IReadOnlyList<StoredFile>> Usable(OperationContext context, string scope, IReadOnlyCollection<Id<IFile>> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ids);
        CheckScope(scope);
        if (ids.Count == 0)
            return [];
        Guid[] wanted = [.. ids.Select(static id => id.Value).Distinct()];
        var found = (await _blobs.Find(FileStore.TenantOf(context), scope, UploaderOf(context) ?? "", wanted, cancellationToken).ConfigureAwait(false)).ToDictionary(static file => file.Info.Id);
        return [.. wanted.Where(found.ContainsKey).Select(id => new StoredFile(FileSealer.Ref(found[id].Info), found[id].Size))];
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="scope"/> is empty, too long or holds a NUL.</exception>
    public ValueTask<bool> Delete(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckScope(scope);
        return _blobs.Delete(FileStore.TenantOf(context), scope, UploaderOf(context) ?? "", id.Value, cancellationToken);
    }

    /// <summary>Whose upload a file is, for a storage provider: whom the actor acts for, else the actor itself.</summary>
    /// <param name="context">The operation.</param>
    /// <returns>The uploader, or <see langword="null"/> for an anonymous actor.</returns>
    public static string? UploaderOf(OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var actor = context.Actor;
        if (actor.OnBehalfOf.TryGetValue(out string? person))
            return $"{ActorKind.User}:{person}";
        return actor.Kind == ActorKind.Anonymous ? null : $"{actor.Kind}:{actor.Id}";
    }

    internal static void CheckScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (scope.Length > MaxScopeLength || scope.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException($"A file's scope has at most {MaxScopeLength} characters and no NUL.", nameof(scope));
    }
}
