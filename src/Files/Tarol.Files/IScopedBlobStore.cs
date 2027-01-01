namespace Tarol.Files;

/// <summary>
/// The storage provider behind <see cref="IScopedFileStore"/>, next to <see cref="IBlobStore"/> and apart from it. Besides header and
/// ciphertext it holds a picture's size, the scope, the uploader and when the file was kept, and it sets that mark in the event store's commit, for
/// the files <see cref="FileKeepers.Kept"/> names: every method that names a scope and an uploader answers only for a file that is kept in this scope or this uploader's.
/// </summary>
public interface IScopedBlobStore
{
    /// <summary>Stores a blob that is not kept yet.</summary>
    /// <param name="info">The header.</param>
    /// <param name="size">A picture's size, or <see langword="null"/>; stored beside the header and given back as it is.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="uploader">Who uploaded it.</param>
    /// <param name="ciphertext">The encrypted content, read to its end.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the blob is durable.</returns>
    ValueTask Put(BlobInfo info, PictureSize? size, string scope, string uploader, Stream ciphertext, CancellationToken cancellationToken);

    /// <summary>Opens a blob.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="uploader">Who asks.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The blob, its picture's size and whether it is kept, or <see langword="null"/>.</returns>
    ValueTask<(StoredBlob Blob, PictureSize? Size, bool Kept)?> Open(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken);

    /// <summary>The headers of the blobs among <paramref name="ids"/> that may be used.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="uploader">Who asks.</param>
    /// <param name="ids">The files' ids.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The headers and the pictures' sizes, in any order.</returns>
    ValueTask<IReadOnlyList<(BlobInfo Info, PictureSize? Size)>> Find(Guid tenant, string scope, string uploader, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Deletes a blob, a kept one too.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="uploader">Who asks.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> when there is none to delete.</returns>
    ValueTask<bool> Delete(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken);

    /// <summary>Deletes blobs of every tenant that were stored before <paramref name="olderThan"/> and never kept.</summary>
    /// <param name="olderThan">The oldest creation time that stays.</param>
    /// <param name="batch">The most blobs to delete.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many were deleted.</returns>
    ValueTask<int> DeleteUnkept(DateTimeOffset olderThan, int batch, CancellationToken cancellationToken);

    /// <summary>
    /// Why this provider can't keep files in the application's event store (another kind of store: nothing would ever be kept, and
    /// everything deleted after its time); <see langword="null"/> when it can.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <returns>The problem and its remedy.</returns>
    string? CannotKeep(IServiceProvider services);
}
