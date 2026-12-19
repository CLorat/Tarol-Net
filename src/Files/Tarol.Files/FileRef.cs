using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>The marker of a stored file's id (<see cref="Id{T}"/> of <see cref="IFile"/>).</summary>
public interface IFile;

/// <summary>
/// A stored file as an event or a view keeps it: its id, the type sniffed from its content, its length and the SHA-256 of its
/// content. The content itself is in the blob store, never in the event (files.md FI-1).
/// </summary>
/// <param name="Id">The file's id.</param>
/// <param name="ContentType">The media type sniffed from the content (<see cref="FileTypes"/>).</param>
/// <param name="Length">The content's length in bytes.</param>
/// <param name="Sha256">The SHA-256 of the content, lowercase hex (an ETag for downloads).</param>
public sealed record FileRef(Id<IFile> Id, string ContentType, long Length, string Sha256);
