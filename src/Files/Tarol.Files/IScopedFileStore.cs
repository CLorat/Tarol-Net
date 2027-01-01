using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>
/// Files with a scope: a name the application chooses, e.g. for the pictures of one text. The store knows nothing about rights: the
/// application asks whether the caller may read or change what the scope stands for, then names the scope here. A file of another
/// scope answers like one that doesn't exist. Until an event of the application keeps a file
/// (<see cref="FilesServiceCollectionExtensions.KeepFiles"/>), only its uploader sees it, and it is deleted after
/// <see cref="ScopedFileOptions.Expiry"/>. <see cref="IFileStore"/> does not see these files.
/// </summary>
/// <remarks>
/// The uploader is <see cref="Actor.OnBehalfOf"/> when the actor acts for somebody, else the actor itself; an anonymous actor is nobody's
/// uploader. A scope is compared as it is written: 1 to <see cref="ScopedFileStore.MaxScopeLength"/> characters.
/// </remarks>
public interface IScopedFileStore
{
    /// <summary>Stores a content after checking it against <paramref name="rules"/> (<see cref="FileRules.Pictures"/> for the pictures of a text).</summary>
    /// <param name="context">The operation: its tenant owns the file, its actor uploads it.</param>
    /// <param name="scope">What the file is for. The caller's right to it is the application's to ask, before this call.</param>
    /// <param name="content">The content, read up to <see cref="FileRules.MaxBytes"/> + 1 bytes; not disposed.</param>
    /// <param name="declaredType">The client's <c>Content-Type</c>; <see langword="null"/> when none was sent.</param>
    /// <param name="rules">What is accepted.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The stored file, or the refusals of <see cref="IFileStore.Put"/>, or <see cref="FileErrors.NoUploader"/>.</returns>
    ValueTask<Result<StoredFile>> Put(OperationContext context, string scope, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken);

    /// <summary>Opens a file by its id.</summary>
    /// <param name="context">The operation.</param>
    /// <param name="scope">What the caller may read, as the application found.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The file (the caller disposes it), or <see cref="Option.None"/>: no such file, one of another scope, somebody else's upload that was never kept, or the tenant's keys are erased.</returns>
    ValueTask<Option<ScopedFile>> Open(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken);

    /// <summary>
    /// The files among <paramref name="ids"/> this caller may use in <paramref name="scope"/>: kept ones, and the caller's own uploads. To refuse an
    /// input early, and to get a <see cref="FileRef"/> and a picture's size from an id; the commit checks again.
    /// </summary>
    /// <param name="context">The operation.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="ids">The ids the input names.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The usable files, in the order of <paramref name="ids"/>, each once; the others are missing.</returns>
    ValueTask<IReadOnlyList<StoredFile>> Usable(OperationContext context, string scope, IReadOnlyCollection<Id<IFile>> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file this caller may use (<see cref="Usable"/>), a kept one too: the application decides who may, e.g. when it erases what the
    /// scope stands for. Only events name the files of a scope, so read the ids before the events are deleted. An event that names a file
    /// again afterwards is refused.
    /// </summary>
    /// <param name="context">The operation.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> when there is no such file for this caller.</returns>
    ValueTask<bool> Delete(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken);
}

/// <summary>
/// How large a browser shows a picture, in pixels, so a page can keep its place free before it is there: a JPEG or PNG turned as its camera
/// says, a WebP as it lies, because no browser turns one. The server reads it from the picture's file. What a client sends may be anything: take
/// the size from <see cref="IScopedFileStore.Usable"/>, by the file's id.
/// </summary>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public sealed record PictureSize(int Width, int Height);

/// <summary>A stored file with a scope.</summary>
/// <param name="File">Its id, type, length and hash.</param>
/// <param name="Size">A picture's size; <see langword="null"/> for another file, and for a picture whose file is broken (only rules without <see cref="FileRules.Picture"/> let it in).</param>
public sealed record StoredFile(FileRef File, PictureSize? Size);

/// <summary>An opened file with a scope.</summary>
/// <param name="File">Its type, length and hash.</param>
/// <param name="Size">A picture's size, as in <see cref="StoredFile"/>.</param>
/// <param name="Kept">Whether an event keeps it; else it is the caller's own upload.</param>
/// <param name="Content">The content, decrypted while it is read; the caller disposes it.</param>
public sealed record ScopedFile(FileRef File, PictureSize? Size, bool Kept, Stream Content);

/// <summary>Files one event keeps in one scope.</summary>
/// <param name="Scope">The scope they were uploaded for.</param>
/// <param name="Files">Their ids; repeated ones count once.</param>
public sealed record KeptFiles(string Scope, IEnumerable<Id<IFile>> Files);
