using System.Buffers.Text;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// Signed links to files (files.md FI-4, step FI-D), for <c>&lt;img src&gt;</c> and downloads that cannot send a bearer token.
/// Bind it from configuration: <c>services.Configure&lt;FileLinkOptions&gt;(configuration.GetSection("Tarol:Files:Links"))</c>.
/// </summary>
public sealed class FileLinkOptions
{
    /// <summary>The smallest key, in UTF-8 bytes (an HMAC-SHA256 key of 256 bits).</summary>
    public const int MinKeyLength = 32;

    /// <summary>
    /// The HMAC-SHA256 keys, at least <see cref="MinKeyLength"/> UTF-8 bytes each: the first signs, every one verifies (the new
    /// key first and the old one second during a rotation). Every instance of the application needs the same keys.
    /// </summary>
    public IList<string> Keys { get; } = [];

    /// <summary>How long a link is valid (default 5 minutes).</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>A signed link to a file (step FI-D): what a file view answers to <c>?link</c>.</summary>
/// <param name="Url">The path of the content, with the signature in its query; valid without a principal until <paramref name="ExpiresAt"/>.</param>
/// <param name="ExpiresAt">When the link stops working (410 <c>File.LinkExpired</c>).</param>
public sealed record FileLink(string Url, DateTimeOffset ExpiresAt);

public sealed partial class ChangeEndpoints
{
    /// <summary>The route pattern of signed links.</summary>
    public const string FileLinkPattern = "/tarol/files/{tenant:guid}/{id:guid}";

    /// <summary>The code of a link whose signature does not verify (403).</summary>
    public const string FileLinkInvalidCode = "File.LinkInvalid";

    /// <summary>The code of a link past its expiry (410): ask the file view for a new one.</summary>
    public const string FileLinkExpiredCode = "File.LinkExpired";

    /// <summary>
    /// Maps the route signed links point to (generated <c>MapChanges</c> calls it once when the application has a file view):
    /// anonymous, since the signature authorizes it, and not in the OpenAPI document.
    /// </summary>
    /// <param name="app">Where the file views are mapped.</param>
    /// <param name="name">The endpoint name (the file views link to it by name).</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void MapFileLinks(IEndpointRouteBuilder app, string name)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(name);
        var endpoint = app.MapGet(FileLinkPattern, (RequestDelegate)(static http => Of(http).ServeFileLink(http)));
        endpoint.WithName(name).AllowAnonymous().ExcludeFromDescription();
    }

    private async Task WriteFileLink(HttpContext http, FileRef file)
    {
        var name = http.GetEndpoint()?.Metadata.GetMetadata<TarolEndpointMetadata>()?.FileLink
            ?? throw new InvalidOperationException("This file view has no signed-link route: map it with the generated MapChanges().");
        var options = LinkOptions(http);
        var tenant = TenantOf(ViewContextOf(http).Operation);
        var expires = _time.GetUtcNow().Add(options.Lifetime).ToUnixTimeSeconds();
        var path = http.RequestServices.GetRequiredService<LinkGenerator>().GetPathByName(http, name,
            new RouteValueDictionary { ["tenant"] = tenant.ToString("D"), ["id"] = file.Id.Value.ToString("D") })
            ?? throw new InvalidOperationException($"The signed-link route '{name}' is not mapped.");
        var url = path + "?t=" + Uri.EscapeDataString(file.ContentType) + "&n=" + file.Length.ToString(CultureInfo.InvariantCulture)
            + "&h=" + file.Sha256 + "&exp=" + expires.ToString(CultureInfo.InvariantCulture)
            + "&sig=" + Signature(options.Keys[0], tenant, file, expires);
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/json; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        await using var json = new Utf8JsonWriter(http.Response.Body);
        json.WriteStartObject();
        json.WriteString("url", url);
        json.WriteString("expiresAt", DateTimeOffset.FromUnixTimeSeconds(expires));
        json.WriteEndObject();
        await json.FlushAsync(http.RequestAborted).ConfigureAwait(false);
    }

    private async Task ServeFileLink(HttpContext http)
    {
        var query = http.Request.Query;
        if (!Guid.TryParse(http.Request.RouteValues["tenant"] as string, out var tenant) || !Guid.TryParse(http.Request.RouteValues["id"] as string, out var id)
            || query["t"].ToString() is not { Length: > 0 } type
            || !long.TryParse(query["n"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || query["h"].ToString() is not { Length: 64 } sha256
            || !long.TryParse(query["exp"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            await Problem(http, Error.Forbidden(FileLinkInvalidCode)).ConfigureAwait(false);
            return;
        }
        var file = new FileRef(Id<IFile>.From(id), type, length, sha256);
        var given = query["sig"].ToString();
        var valid = false;
        foreach (var key in LinkOptions(http).Keys)                            // every key, so the time does not tell which
            valid |= CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Signature(key, tenant, file, expires)), Encoding.ASCII.GetBytes(given));
        if (!valid)
        {
            await Problem(http, Error.Forbidden(FileLinkInvalidCode)).ConfigureAwait(false);
            return;
        }
        var left = expires - _time.GetUtcNow().ToUnixTimeSeconds();
        if (left <= 0)
        {
            await Problem(http, Error.Gone(FileLinkExpiredCode)).ConfigureAwait(false);
            return;
        }
        var etag = "\"" + sha256 + "\"";
        if (EntityTags.Matches(http.Request.Headers.IfNoneMatch, etag))
        {
            http.Response.Headers.ETag = etag;
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        var files = http.RequestServices.GetService<IFileStore>()
            ?? throw new InvalidOperationException("A file link needs an IFileStore: call AddFiles() (Tarol.Files) and register a blob store.");
        Option<Id<ITenant>> owner = tenant == Guid.Empty ? Option.None : Id<ITenant>.From(tenant);
        var context = OperationContext.Start(Actor.Service("file-link"), owner, _time);
        if (!(await files.Open(context, file, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out Stream? content))
        {
            await Problem(http, FileErrors.NotFound(id.ToString())).ConfigureAwait(false);
            return;
        }
        await WriteContent(http, file, etag, content, cacheSeconds: left).ConfigureAwait(false);
    }

    private static FileLinkOptions LinkOptions(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptionsMonitor<FileLinkOptions>>().CurrentValue;
        if (options.Keys.Count == 0 || options.Keys.Any(static k => Encoding.UTF8.GetByteCount(k) < FileLinkOptions.MinKeyLength))
            throw new InvalidOperationException($"Signed file links need FileLinkOptions.Keys (configuration Tarol:Files:Links:Keys:0), each at least {FileLinkOptions.MinKeyLength} bytes.");
        if (options.Lifetime <= TimeSpan.Zero)
            throw new InvalidOperationException("FileLinkOptions.Lifetime must be positive.");
        return options;
    }

    private static Guid TenantOf(OperationContext context) => context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty;

    /// <summary>HMAC-SHA256 over everything the link opens, base64url without padding.</summary>
    private static string Signature(string key, Guid tenant, FileRef file, long expires)
    {
        var payload = string.Create(CultureInfo.InvariantCulture,
            $"tarol-file-link-1\n{tenant:D}\n{file.Id.Value:D}\n{file.ContentType}\n{file.Length}\n{file.Sha256}\n{expires}");
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload), mac);
        return Base64Url.EncodeToString(mac);
    }
}
