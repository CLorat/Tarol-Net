using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>What both file stores do with a content: check it against its rules, clean a picture, hash and encrypt it, and open it again.</summary>
internal sealed class FileSealer(IKeyStore keys, TimeProvider time, UploadGate gate)
{
    private static readonly Guid[] Subjects = [FileStore.TenantFilesSubject];

    public static FileRef Ref(BlobInfo info) => new((Id<IFile>)info.Id, info.ContentType, info.Length, info.Sha256);

    /// <summary>
    /// Receives a content into a temporary file, checks it, cleans a picture and hands the encrypted file to <paramref name="store"/>. With <paramref name="measured"/> a
    /// picture the rules don't read gets its size too. Nothing of it is left afterwards, however it ends.
    /// </summary>
    public async ValueTask<Result<StoredFile>> Seal(OperationContext context, Stream content, string? declaredType, FileRules rules, bool measured,
        Func<BlobInfo, PictureSize?, Stream, CancellationToken, ValueTask> store, CancellationToken cancellationToken)
    {
        var tenant = FileStore.TenantOf(context);
        using var place = await gate.Enter(new UploadGate.Caller(tenant, ScopedFileStore.UploaderOf(context)), rules.MaxBytes, cancellationToken).ConfigureAwait(false);
        if (place is null)
            return FileErrors.Busy();
        using var upload = new SealedUpload(gate.Create(), tenant, time);
        await upload.Receive(content, rules.MaxBytes, cancellationToken).ConfigureAwait(false);
        if (upload.Length == 0)
            return FileErrors.Empty();
        if (upload.Length > rules.MaxBytes)
            return FileErrors.TooLarge(rules.MaxBytes);
        var sniffed = FileTypes.Sniff(upload.Head);
        if (sniffed is null || !rules.Types.Contains(sniffed, StringComparer.Ordinal))
            return FileErrors.TypeNotAllowed(sniffed, rules.Types);
        if (declaredType is { Length: > 0 } && FileTypes.Normalize(declaredType) is var declared && declared != "application/octet-stream" && declared != sniffed)
            return FileErrors.TypeMismatch(declared, sniffed);

        PictureSize? size;
        if (PictureCleaner.Reads(sniffed) && (rules.Picture is not null || measured))
        {
            using var turn = await gate.Clean(cancellationToken).ConfigureAwait(false);
            if (Read(upload, sniffed, rules.Picture, out size) is { } refused)
                return refused;
        }
        else
        {
            size = measured ? PictureCleaner.Measure(sniffed, upload.Head, null) : null;
        }

        var ring = await keys.Keys(tenant, Subjects, create: true, cancellationToken).ConfigureAwait(false);
        if (!ring.TryGet(FileStore.TenantFilesSubject, out var tenantKey) || tenantKey.IsErased)
            return FileErrors.TenantErased();
        var envelope = new byte[Envelope.MaxLength(SubjectKey.KeySize)];
        var sealedKey = Encoding.UTF8.GetString(envelope, 0, Envelope.Seal(tenantKey, upload.Key, envelope));
        var info = new BlobInfo(tenant, upload.Id, sniffed, upload.Length, upload.Sha256, sealedKey, time.GetUtcNow());
        var stored = upload.Stored();
        await using (stored.ConfigureAwait(false))
            await store(info, size, stored, cancellationToken).ConfigureAwait(false);
        return new StoredFile(Ref(info), size);
    }

    /// <summary>Reads a whole picture: cleans it with <paramref name="rules"/>, else only measures it.</summary>
    private Violation? Read(SealedUpload upload, string type, PictureRules? rules, out PictureSize? size)
    {
        var length = checked((int)upload.Length);
        var buffers = gate.Rent();
        try
        {
            buffers.Fit(length);
            var file = buffers.Upload.AsSpan(0, length);
            upload.Open(file);
            using var picture = new PictureBuffer(buffers.Cleaned);
            var refused = rules is null ? null : PictureCleaner.Clean(type, file, rules, picture);
            size = rules is null ? PictureCleaner.Measure(type, file, picture) : picture.Size;
            if (rules is not null && refused is null)
                upload.Replace(picture.Memory.Span);
            return refused;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffers.Upload.AsSpan(0, Math.Min(length, buffers.Upload.Length)));
            gate.Return(buffers);
        }
    }

    /// <summary>The content, decrypted while it is read; <see langword="null"/> (and the ciphertext disposed) when the tenant's keys are erased.</summary>
    public async ValueTask<Stream?> Open(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken)
    {
        var fileKey = new byte[SubjectKey.KeySize];
        try
        {
            var ring = await keys.Keys(info.Tenant, Subjects, create: false, cancellationToken).ConfigureAwait(false);
            var opened = new ArrayBufferWriter<byte>(SubjectKey.KeySize);
            if (!Envelope.TryOpen(ring, Encoding.UTF8.GetBytes(info.SealedKey), opened))
            {
                await ciphertext.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            if (opened.WrittenCount != SubjectKey.KeySize)
                throw new CryptographicException("The stored file key has the wrong size.");
            opened.WrittenSpan.CopyTo(fileKey);
            opened.Clear();
            return new DecryptingStream(ciphertext, fileKey, info.Tenant, info.Id, info.Length);
        }
        catch
        {
            await ciphertext.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }
}
