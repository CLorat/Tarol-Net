using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Files;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>What a caller wants to do with the files of a scope.</summary>
public enum ScopedFileAccess
{
    /// <summary>Read one.</summary>
    Read,

    /// <summary>Upload one.</summary>
    Upload,
}

/// <summary>The application's question of rights before a scope's files are touched.</summary>
/// <param name="http">The request, with the route's values; don't answer it.</param>
/// <param name="access">What the caller wants.</param>
/// <param name="cancellationToken">Cancelled when the caller goes away.</param>
/// <returns>The scope this caller may do it in; <see langword="null"/> when there is none, or the caller may not.</returns>
public delegate ValueTask<string?> FileScope(HttpContext http, ScopedFileAccess access, CancellationToken cancellationToken);

/// <summary>The routes of a scope's files (<see cref="IScopedFileStore"/>): one to upload a file, one to read it.</summary>
public static class ScopedFileEndpoints
{
    /// <summary>The route value with the file's id: <c>file</c>.</summary>
    public const string FileValue = "file";

    /// <summary>
    /// Maps <c>POST {pattern}</c>, whose body is the file and whose <c>Content-Type</c> says what it is, and <c>GET {pattern}/{file}</c>, for authenticated callers.
    /// <paramref name="scope"/> is asked first, before anything is read, stored or compared. The upload answers 200 with <c>{ "file": { "id", "contentType", "length", "sha256" }, "size": { "width", "height" } | null }</c>, or 400 with the refusals of
    /// <see cref="IFileStore.Put"/>, 503 <see cref="FileErrors.BusyCode"/> with <c>Retry-After</c>; the read answers like <see cref="ChangeEndpoints.WriteScopedFile"/>. A caller who may not, a file that isn't there, one of another scope
    /// and an id that is none get the same 404 <see cref="FileErrors.NotFoundCode"/>.
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route of the scope's files, e.g. <c>/records/{record}/pictures</c>.</param>
    /// <param name="scope">The application's question of rights.</param>
    /// <param name="rules">What may be uploaded; <see cref="FileRules.Pictures"/> when left out.</param>
    /// <returns>Both endpoints, e.g. for a policy or a limit of requests.</returns>
    /// <exception cref="InvalidOperationException"><c>AddScopedFiles</c> was not called.</exception>
    public static IEndpointConventionBuilder MapTarolScopedFiles(this IEndpointRouteBuilder endpoints, string pattern, FileScope scope, FileRules? rules = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(scope);
        if (endpoints.ServiceProvider.GetService<IScopedFileStore>() is null)
            throw new InvalidOperationException("MapTarolScopedFiles needs AddScopedFiles() on the Tarol builder, and a blob store.");
        rules ??= FileRules.Pictures;
        var group = endpoints.MapGroup(pattern);
        group.MapPost("", (RequestDelegate)(http => Upload(http, scope, rules)));
        group.MapGet("{" + FileValue + "}", (RequestDelegate)(http => Read(http, scope)));
        return group.RequireAuthorization();
    }

    private static async Task Upload(HttpContext http, FileScope scope, FileRules rules)
    {
        var web = ChangeEndpoints.Of(http);
        CacheHeaders.Apply(http);
        var (context, _, refused) = web.Edge(http);
        if (refused is null && await scope(http, ScopedFileAccess.Upload, http.RequestAborted).ConfigureAwait(false) is { } found)
        {
            ChangeEndpoints.AllowBody(http, rules.MaxBytes);
            var put = await http.RequestServices.GetRequiredService<IScopedFileStore>()
                .Put(context, found, http.Request.Body, http.Request.ContentType, rules, http.RequestAborted).ConfigureAwait(false);
            if (!put.TryGetValue(out refused))
            {
                await Write(http, put.GetValueOrThrow()).ConfigureAwait(false);
                return;
            }
        }

        await web.Problem(http, refused ?? FileErrors.NotFound()).ConfigureAwait(false);
    }

    private static async Task Read(HttpContext http, FileScope scope)
    {
        var web = ChangeEndpoints.Of(http);
        CacheHeaders.Apply(http);
        var (context, _, refused) = web.Edge(http);
        if (refused is null && await scope(http, ScopedFileAccess.Read, http.RequestAborted).ConfigureAwait(false) is { } found
            && Id<IFile>.TryParse(http.Request.RouteValues[FileValue] as string, null, out var id))
            await web.WriteScopedFile(http, await http.RequestServices.GetRequiredService<IScopedFileStore>().Open(context, found, id, http.RequestAborted).ConfigureAwait(false))
                .ConfigureAwait(false);
        else
            await web.Problem(http, refused ?? FileErrors.NotFound()).ConfigureAwait(false);
    }

    private static async Task Write(HttpContext http, StoredFile stored)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartObject("file"u8);
            json.WriteString("id"u8, stored.File.Id.Value);
            json.WriteString("contentType"u8, stored.File.ContentType);
            json.WriteNumber("length"u8, stored.File.Length);
            json.WriteString("sha256"u8, stored.File.Sha256);
            json.WriteEndObject();
            if (stored.Size is { } size)
            {
                json.WriteStartObject("size"u8);
                json.WriteNumber("width"u8, size.Width);
                json.WriteNumber("height"u8, size.Height);
                json.WriteEndObject();
            }
            else
                json.WriteNull("size"u8);
            json.WriteEndObject();
        }

        http.Response.ContentType = "application/json";
        http.Response.ContentLength = buffer.WrittenCount;
        await http.Response.Body.WriteAsync(buffer.WrittenMemory, http.RequestAborted).ConfigureAwait(false);
    }
}
