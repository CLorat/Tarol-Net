using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>
/// Stores and reads files of the operation's tenant (files.md FI-1). The one implementation, <see cref="FileStore"/>, checks
/// the rules, sniffs the type, hashes and encrypts, then writes through the registered <see cref="IBlobStore"/>.
/// </summary>
public interface IFileStore
{
    /// <summary>Stores a content after checking it against <paramref name="rules"/>.</summary>
    /// <param name="context">The operation; its tenant owns the file.</param>
    /// <param name="content">The content, read up to <see cref="FileRules.MaxBytes"/> + 1 bytes; not disposed.</param>
    /// <param name="declaredType">The client's <c>Content-Type</c>, a hint compared with the sniffed type; <see langword="null"/> when none was sent.</param>
    /// <param name="rules">What is accepted.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The stored file, or <see cref="FileErrors"/>' refusals.</returns>
    ValueTask<Result<FileRef>> Put(OperationContext context, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken);

    /// <summary>Opens a file of the operation's tenant.</summary>
    /// <param name="context">The operation.</param>
    /// <param name="file">The file as an event or view keeps it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// A stream of the content that decrypts while it is read (the caller disposes it; it throws
    /// <see cref="System.Security.Cryptography.CryptographicException"/> on tampered content), or <see cref="Option.None"/> when the
    /// tenant holds no such file, its header disagrees with <paramref name="file"/>, or the tenant's keys are erased.
    /// </returns>
    ValueTask<Option<Stream>> Open(OperationContext context, FileRef file, CancellationToken cancellationToken);

    /// <summary>Deletes a file of the operation's tenant.</summary>
    /// <param name="context">The operation.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> when the tenant held no such file.</returns>
    ValueTask<bool> Delete(OperationContext context, Id<IFile> id, CancellationToken cancellationToken);
}
