using System.Buffers;
using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// A file view (files.md FI-4, step FI-B): <c>[Endpoint("GET …")]</c> on a record implementing it serves the file an aggregate
/// refers to. The aggregate is loaded and authorized like a view's (<c>Read&lt;TAggregate&gt;</c>, <c>Restricted</c>,
/// <c>Sensitive</c>); the answer is the decrypted content with its type, <c>ETag</c> = its SHA-256, or 404 <c>File.NotFound</c>.
/// </summary>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
/// <typeparam name="TSelf">The file view.</typeparam>
public interface IFileView<TAggregate, TSelf>
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
    where TSelf : IFileView<TAggregate, TSelf>
{
    /// <summary>The file of the loaded (and authorized) aggregate. Implement this or the overload with a <see cref="ViewContext"/>.</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns>The file, or <c>None</c> (404 <c>File.NotFound</c>).</returns>
    static virtual Option<FileRef> From(TAggregate aggregate)
        => throw new InvalidOperationException($"{typeof(TSelf).Name} implements From(aggregate, ViewContext); the endpoint calls that one.");

    /// <summary>The file of the loaded aggregate for its reader (who reads, and when).</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <param name="context">Who reads, and when.</param>
    /// <returns>The file, or <c>None</c> (404 <c>File.NotFound</c>).</returns>
    static virtual Option<FileRef> From(TAggregate aggregate, ViewContext context) => TSelf.From(aggregate);
}

/// <summary>A file member of a change input (step FI-B): what the generated endpoint reads from the multipart request.</summary>
/// <param name="Part">The name of its <c>multipart/form-data</c> part: the member's JSON name.</param>
/// <param name="Field">The path a refusal is reported at (the member's name, converted like every error path).</param>
/// <param name="Rules">What it accepts (its <see cref="FileAttribute"/>).</param>
/// <param name="Optional">Whether it may be left out (<c>FileRef?</c>).</param>
public sealed record FileField(string Part, string Field, FileRules Rules, bool Optional);

/// <summary>
/// The files of one request, stored before the change runs (step FI-B). Generated code binds the input from <see cref="Json"/> and
/// <see cref="Files"/>, runs the change with <see cref="Context"/> and <see cref="Options"/>, then calls <see cref="Settle"/>, which
/// deletes the files again when the change did not commit them.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class FileUpload
{
    private readonly IFileStore _files;
    private readonly FileRef?[] _stored;

    internal FileUpload(IFileStore files, OperationContext context, int count)
    {
        _files = files;
        Context = context;
        _stored = new FileRef?[count];
    }

    /// <summary>The <c>input</c> part (<c>{}</c> when the request had none).</summary>
    public byte[] Json { get; internal set; } = [];

    /// <summary>The stored files, in the order of the entry's <see cref="FileField"/>s; <see langword="null"/> for a part not sent.</summary>
    public IReadOnlyList<FileRef?> Files => _stored;

    /// <summary>The operation the files were stored for; the change runs with it.</summary>
    public OperationContext Context { get; }

    /// <summary>The change options (<c>Idempotency-Key</c> with a fingerprint over the JSON and the files' hashes, <c>If-Match</c>, …).</summary>
    public ChangeOptions Options { get; internal set; }

    internal void Set(int index, FileRef file) => _stored[index] = file;

    internal bool Has(int index) => _stored[index] is not null;

    /// <summary>Deletes the stored files (an invalid input; the request failed before the change ran).</summary>
    /// <returns>The deletion.</returns>
    public async ValueTask Discard()
    {
        for (var i = 0; i < _stored.Length; i++)
        {
            if (_stored[i] is { } file)
                await _files.Delete(Context, file.Id, CancellationToken.None).ConfigureAwait(false);    // also when the caller went away
            _stored[i] = null;
        }
    }

    /// <summary>Deletes the stored files unless the change committed them: a failure, or a replayed <c>Idempotency-Key</c> (the first request's files are the referenced ones).</summary>
    /// <param name="result">The change's result.</param>
    /// <returns>The deletion.</returns>
    public ValueTask Settle(Result<ChangeOutcome> result)
        => result.TryGetValue(out ChangeOutcome outcome) && !outcome.Replayed ? ValueTask.CompletedTask : Discard();
}

public sealed partial class ChangeEndpoints
{
    /// <summary>
    /// The request of a change with files (step FI-B): the edge (tenant, headers), then every part of the <c>multipart/form-data</c>
    /// body: <c>input</c> (the JSON of the other members) and one part per file, each checked and stored with its rules. Answers
    /// itself and returns <see langword="null"/> on a refusal: 415 (not multipart), 413 (<c>input</c> larger than
    /// <see cref="ChangeEndpointOptions.MaxBody"/>), 400 (a refused file at its member's path, an unknown or repeated part), 409
    /// (<c>File.TenantErased</c>), or the edge's answer. Files stored before a refusal are deleted. No part is read after
    /// <see cref="MaxErrors"/> errors.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="fields">The entry's file members.</param>
    /// <returns>The stored files, or <see langword="null"/> when the answer is written.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<FileUpload?> Receive(HttpContext http, IReadOnlyList<FileField> fields) => Receive(http, fields, null);

    /// <summary><see cref="Receive(HttpContext, IReadOnlyList{FileField})"/> for an entry with its own limit (<see cref="EndpointAttribute.MaxBody"/>).</summary>
    /// <param name="http">The request.</param>
    /// <param name="fields">The entry's file members.</param>
    /// <param name="maxBody">The limit of the <c>input</c> part in bytes; <see langword="null"/>: <see cref="ChangeEndpointOptions.MaxBody"/>.</param>
    /// <returns>The stored files, or <see langword="null"/> when the answer is written.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async Task<FileUpload?> Receive(HttpContext http, IReadOnlyList<FileField> fields, int? maxBody)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(fields);
        if (maxBody is { } own)
            AllowBody(http, fields.Aggregate((long)own, static (sum, field) => Math.Min(field.Rules.MaxBytes, long.MaxValue / 8 - sum) + sum));
        var (context, _, refused) = Edge(http);
        if (refused is not null)
        {
            await Problem(http, refused).ConfigureAwait(false);
            return null;
        }
        var files = http.RequestServices.GetService<IFileStore>()
            ?? throw new InvalidOperationException("A change with files needs an IFileStore: call AddFiles() (Tarol.Files) and register a blob store.");
        var upload = new FileUpload(files, context, fields.Count);
        byte[]? json = null;
        List<FieldError>? errors = null;
        Violation? failed = null;
        var status = 0;
        try
        {
            if (!Multipart(http.Request.ContentType, out var boundary))
            {
                if (http.Request.ContentLength is not 0 || http.Request.ContentType is not null)
                    status = StatusCodes.Status415UnsupportedMediaType;      // an empty body without a type: nothing sent, the binder answers what is missing
            }
            else
            {
                var reader = new MultipartReader(boundary, http.Request.Body);
                while (failed is null && status == 0 && !Full(errors) && await reader.ReadNextSectionAsync(http.RequestAborted).ConfigureAwait(false) is { } section)
                {
                    var name = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                        ? HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? ""
                        : "";
                    if (name == "input")
                    {
                        if (json is not null)
                        {
                            (errors ??= []).Add(new FieldError("input", "Multiple"));
                            continue;
                        }
                        if (section.ContentType is { } type && !IsJson(type))
                        {
                            status = StatusCodes.Status415UnsupportedMediaType;
                            break;
                        }
                        json = await Part(section.Body, maxBody ?? Options.MaxBody, http.RequestAborted).ConfigureAwait(false);
                        if (json is null)
                            status = StatusCodes.Status413PayloadTooLarge;
                        continue;
                    }
                    var index = IndexOf(fields, name);
                    if (index < 0)
                    {
                        (errors ??= []).Add(new FieldError(name, "Unknown"));
                        continue;
                    }
                    var field = fields[index];
                    if (upload.Has(index) || errors?.Exists(e => e.Field == field.Field) == true)
                    {
                        (errors ??= []).Add(new FieldError(field.Field, "Multiple"));
                        continue;
                    }
                    var put = await files.Put(context, section.Body, section.ContentType, field.Rules, http.RequestAborted).ConfigureAwait(false);
                    if (put.TryGetValue(out FileRef? stored))
                        upload.Set(index, stored);
                    else if (put.TryGetValue(out Violation? violation) && violation is Invalid invalid)
                    {
                        foreach (var error in invalid.Errors)                   // the owner (2026-12-19): 400 at the member, not 413/415
                            (errors ??= []).Add(new FieldError(error.Field.Length == 0 ? field.Field : field.Field + "." + error.Field, error.Code, error.Detail));
                        if (invalid.Errors.Any(static e => e.Code == FileErrors.TooLargeCode))
                            break;                                              // the rest of a too large part is not read any further
                    }
                    else
                        failed = violation;                                     // File.TenantErased (409)
                }
            }
        }
        catch (InvalidDataException)
        {
            failed = Invalid.Field("", "Multipart");                            // a malformed multipart body
        }
        catch
        {
            await upload.Discard().ConfigureAwait(false);
            throw;
        }
        if (status != 0 || errors is not null || failed is not null)
        {
            await upload.Discard().ConfigureAwait(false);
            if (status != 0)
                http.Response.StatusCode = status;
            else
                await Problem(http, failed ?? new Invalid(errors!)).ConfigureAwait(false);
            return null;
        }
        upload.Json = json ?? "{}"u8.ToArray();
        // the key's fingerprint covers the JSON and every file's hash: the same key with another photo is KeyReused
        var print = new ArrayBufferWriter<byte>(upload.Json.Length + 72 * fields.Count);
        print.Write(upload.Json);
        foreach (var file in upload.Files)
            print.Write(System.Text.Encoding.UTF8.GetBytes("\n" + (file?.Sha256 ?? "-")));
        var (_, options, refusedHeaders) = Headers(http, context, $"http:{context.Actor.Kind}:{context.Actor.Id}:{http.Request.Method} {http.Request.Path}",
            print.WrittenSpan, http.User ?? NoOne);
        if (refusedHeaders is not null)
        {
            await upload.Discard().ConfigureAwait(false);
            await Problem(http, refusedHeaders).ConfigureAwait(false);
            return null;
        }
        upload.Options = options;
        return upload;
    }

    private static int IndexOf(IReadOnlyList<FileField> fields, string part)
    {
        for (var i = 0; i < fields.Count; i++)
            if (string.Equals(fields[i].Part, part, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private static bool Multipart(string? contentType, out string boundary)
    {
        boundary = "";
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media) || !media.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return false;
        boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value ?? "";
        return boundary.Length is > 0 and <= 70;                                // RFC 2046 §5.1.1
    }

    // the input part, at most maxBody bytes (else null)
    private static async ValueTask<byte[]?> Part(Stream body, int maxBody, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        while (true)
        {
            var read = await body.ReadAsync(buffer.GetMemory(4096), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return buffer.WrittenSpan.ToArray();
            buffer.Advance(read);
            if (buffer.WrittenCount > maxBody)
                return null;
        }
    }

    /// <summary>
    /// Writes the file of a file view (step FI-B) after a contextual <c>Load</c>: <c>ETag</c> = the content's SHA-256 (304 for a
    /// matching <c>If-None-Match</c>), the stored type, <c>Content-Length</c>, <c>X-Content-Type-Options: nosniff</c>,
    /// <c>Content-Security-Policy: sandbox</c>, <c>Content-Disposition</c> <c>inline</c> for images and <c>attachment</c> otherwise.
    /// <c>None</c>, a missing blob and an erased tenant are 404 <c>File.NotFound</c>.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="file">The view's file.</param>
    /// <returns>The write.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async Task WriteFile(HttpContext http, Option<FileRef> file)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!file.TryGetValue(out FileRef? found))
        {
            await Problem(http, FileErrors.NotFound()).ConfigureAwait(false);
            return;
        }
        if (http.Request.Query.ContainsKey("link"))
        {
            await WriteFileLink(http, found).ConfigureAwait(false);
            return;
        }
        var etag = "\"" + found.Sha256 + "\"";
        var files = http.RequestServices.GetService<IFileStore>()
            ?? throw new InvalidOperationException("A file view needs an IFileStore: call AddFiles() (Tarol.Files) and register a blob store.");
        if (!(await files.Open(ViewContextOf(http).Operation, found, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out Stream? content))
        {
            await Problem(http, FileErrors.NotFound(found.Id.ToString())).ConfigureAwait(false);
            return;
        }
        await WriteContent(http, found, etag, content, cacheSeconds: null).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers an application's own GET with a file of a scope (<see cref="IScopedFileStore.Open"/>): its type and length, <c>ETag</c> = the
    /// content's SHA-256 (304 for a matching <c>If-None-Match</c>), <c>Cache-Control: private, no-cache</c>, <c>Vary: Authorization</c>,
    /// <c>nosniff</c>, a sandbox, and <c>inline</c> for pictures, else <c>attachment</c>. <c>None</c> is 404 <c>File.NotFound</c>, whatever
    /// the reason: refuse a caller who may not read the scope the same way.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="file">The opened file; its content is disposed here.</param>
    /// <returns>The write.</returns>
    public async Task WriteScopedFile(HttpContext http, Option<ScopedFile> file)
    {
        ArgumentNullException.ThrowIfNull(http);
        CacheHeaders.Apply(http);
        if (file.TryGetValue(out ScopedFile? found))
            await WriteContent(http, found.File, "\"" + found.File.Sha256 + "\"", found.Content, cacheSeconds: null).ConfigureAwait(false);
        else
            await Problem(http, FileErrors.NotFound()).ConfigureAwait(false);
    }

    internal static async Task WriteContent(HttpContext http, FileRef found, string etag, Stream content, long? cacheSeconds)
    {
        await using (content.ConfigureAwait(false))
        {
            var headers = http.Response.Headers;
            headers.ETag = etag;
            if (EntityTags.Matches(http.Request.Headers.IfNoneMatch, etag))      // only now: a deleted or erased file is a 404
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "sandbox";
            headers.ContentDisposition = found.ContentType.StartsWith("image/", StringComparison.Ordinal) ? "inline" : "attachment";
            if (cacheSeconds is { } seconds)
                headers.CacheControl = "private, max-age=" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = found.ContentType;
            http.Response.ContentLength = found.Length;
            await content.CopyToAsync(http.Response.Body, http.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>Fails at startup when an entry takes or serves files and no <see cref="IFileStore"/> is registered.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="entry">The entry, for the message.</param>
    /// <exception cref="InvalidOperationException">No <see cref="IFileStore"/>.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireFiles(IServiceProvider services, string entry)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IFileStore>() is null)
            throw new InvalidOperationException($"The entry {entry} takes or serves files: call AddFiles() (Tarol.Files) and register a blob store (UseInMemoryBlobStore(), or a provider such as Tarol.Files.Npgsql).");
    }
}
