using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Tarol.Changes.AspNetCore;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.Results;

namespace Tarol.Audit;

/// <summary>The list endpoint of the change log (TN-64, AU-4).</summary>
public static class AuditEndpoints
{
    /// <summary>
    /// Maps <c>GET {pattern}</c>: the caller's tenant's change log, newest first, with the optional filters <c>target</c> (repeat it for
    /// several objects in one list, at most <see cref="AuditQuery.MaxTargets"/>), <c>actor</c>,
    /// <c>streamType</c>, <c>field</c>, <c>item</c> (an item of a list inside the object, by its key), <c>kind</c> (<c>Created</c>, <c>Changed</c>, <c>Removed</c>, <c>Read</c>, <c>Denied</c>; repeat it
    /// for several, e.g. the changes without reads and refusals), <c>from</c>, <c>to</c> (RFC 3339) and the paging keys <c>after</c>
    /// and <c>limit</c>. The answer is <c>{ "items": [<see cref="AuditRow"/>…], "next": "…" | null }</c>;
    /// a bad value is 400 with the field. Who may read the log is the policy's: name one (it holds personal data).
    /// Like a generated list entry it waits for <c>Tarol-Read-After</c> (then <c>Tarol-Stale: true</c>), answers the log's
    /// <c>Tarol-Position</c> and a weak <c>ETag</c> (304 for a matching <c>If-None-Match</c>), and 503 with <c>Retry-After</c> while the
    /// log's version is being built; the OpenAPI document describes it as a list (<c>x-tarol-kind: list</c>, operation <c>Tarol.Audit</c>).
    /// </summary>
    /// <param name="app">The routes.</param>
    /// <param name="pattern">The route, e.g. <c>/protokoll</c>.</param>
    /// <param name="policy">The authorization policy.</param>
    /// <returns>The endpoint, for more conventions.</returns>
    public static IEndpointConventionBuilder MapAudit(this IEndpointRouteBuilder app, string pattern, string policy)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy);
        _ = app.ServiceProvider.GetRequiredService<IAuditLog>();                                // fail at startup without AddAudit
        return app.MapGet(pattern, (RequestDelegate)List).RequireAuthorization(policy).WithName("Tarol.Audit").WithMetadata(
            ((RequestDelegate)List).Method,                                                     // OpenAPI describes endpoints that carry a MethodInfo
            new ProducesResponseTypeMetadata(StatusCodes.Status200OK, typeof(AuditRow), ["application/json"]),   // the row; the transformer wraps it in the page
            new TarolEndpointMetadata("list", typeof(AuditRow), [], [], policy, Parameters) { Errors = Errors });
    }

    /// <summary>The query-string parameters, as the OpenAPI document lists them.</summary>
    private static readonly QueryParameter[] Parameters =
    [
        new("target", "uuid", [], $"One object's rows (the entity of an entity event, else the stream); repeat it for several objects in one list (at most {AuditQuery.MaxTargets})") { Multiple = true, MaxItems = AuditQuery.MaxTargets },
        new("actor", "string", [], "One actor's rows (its id)"),
        new("streamType", "string", [], "One aggregate type's rows"),
        new("field", "string", [], "One field's rows"),
        new("item", "string", [], "The rows of one item of a list inside the object, as a row's item names it"),
        new("kind", "enum", Enum.GetNames<AuditKind>(), "One kind of row; repeat it for several, e.g. Created, Changed and Removed for the changes only") { Multiple = true },
        new("from", "date-time", [], "Rows recorded at or after this time (RFC 3339)"),
        new("to", "date-time", [], "Rows recorded at or before this time (RFC 3339)"),
        new("after", "string", [], "The cursor of the previous page (its next)"),
        new("limit", "int32", [], $"The page size (1 to {AuditQuery.MaxLimit}, default 50)") { Minimum = 1, Maximum = AuditQuery.MaxLimit },
    ];

    /// <summary>The problem codes the entry answers (the OpenAPI document's <c>x-tarol-errors</c>).</summary>
    private static readonly string[] Errors = ["Auth.Forbidden", "Auth.Tenant"];

    private static async Task List(HttpContext http)
    {
        var web = http.RequestServices.GetRequiredService<ChangeEndpoints>();
        CacheHeaders.Apply(http);                                                               // as a list: browsers revalidate, shared caches do not store
        var (context, _, refused) = web.Edge(http);
        if (refused is not null)
        {
            await web.Problem(http, refused).ConfigureAwait(false);
            return;
        }
        var (query, errors) = Parse(http.Request.Query);
        if (errors.Count > 0)
        {
            await web.Problem(http, new Invalid(errors)).ConfigureAwait(false);
            return;
        }
        var host = http.RequestServices.GetRequiredService<AuditHost>();
        var time = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        if (http.Request.Headers[Positions.ReadAfterHeader].ToString() is { Length: > 0 } readAfter)
        {
            if (!Positions.TryParse(readAfter, out var position))
            {
                await web.Problem(http, Invalid.Field(Positions.ReadAfterHeader, "Format")).ConfigureAwait(false);
                return;
            }
            if (!await Passed(host, position, web.Options.Queries.ReadAfterTimeout, time, http.RequestAborted).ConfigureAwait(false))
                http.Response.Headers[Positions.StaleHeader] = "true";
        }
        // the stored checkpoint, not this process's host: in an API process the host may not be the runner
        var checkpoint = await host.Store.Checkpoint(host.LogVersion, http.RequestAborted).ConfigureAwait(false);
        if (checkpoint.State == ProjectionState.Building)
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(web.Options.Queries.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await web.Problem(http, Error.Unavailable(ChangeEndpoints.BuildingCode, $"The change log v{host.LogVersion} is being built.")).ConfigureAwait(false);
            return;
        }
        var result = await http.RequestServices.GetRequiredService<IAuditLog>().Query(query, context, http.RequestAborted).ConfigureAwait(false);
        if (result.TryGetValue(out Violation? invalid))
        {
            await web.Problem(http, invalid).ConfigureAwait(false);
            return;
        }
        var page = result.GetValueOrThrow();
        http.Response.Headers[Positions.PositionHeader] = Positions.Format(checkpoint.Position);
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, page);
        // a weak ETag of the body: the same rows and cursor are the same tag (an erased value changes it)
        var etag = "W/\"" + Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan).AsSpan(0, 12)) + "\"";
        http.Response.Headers.ETag = etag;
        if (Matches(http.Request.Headers.IfNoneMatch, etag))
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        http.Response.ContentType = "application/json; charset=utf-8";
        http.Response.ContentLength = buffer.WrittenCount;
        await http.Response.Body.WriteAsync(buffer.WrittenMemory, http.RequestAborted).ConfigureAwait(false);
    }

    // waits until the log's stored checkpoint passes the position (polling every 5 ms, as the search entry)
    private static async Task<bool> Passed(AuditHost host, GlobalPosition position, TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + timeout;
        while (true)
        {
            if ((await host.Store.Checkpoint(host.LogVersion, cancellationToken).ConfigureAwait(false)).Position >= position)
                return true;
            if (time.GetUtcNow() >= until)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(5), time, cancellationToken).ConfigureAwait(false);
        }
    }

    // If-None-Match (RFC 9110 §13.1.2) against a weak tag of hex digits: *, or one of a comma-separated list, W/ ignored
    private static bool Matches(StringValues ifNoneMatch, string etag)
    {
        var opaque = etag[2..];
        foreach (var header in ifNoneMatch)
            foreach (var tag in (header ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (tag == "*" || (tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag) == opaque)
                    return true;
        return false;
    }

    private static (AuditQuery Query, List<FieldError> Errors) Parse(IQueryCollection q)
    {
        var errors = new List<FieldError>();
        var query = new AuditQuery();
        string? One(string name) => q.TryGetValue(name, out var v) && v.Count > 0 ? v[^1] : null;
        if (q.TryGetValue("target", out var targets) && targets.Count > 0)
        {
            // ?target=a&target=b: several objects in one list (one value stays the single Target)
            var ids = new List<Guid>(targets.Count);
            foreach (var target in targets)
                if (Guid.TryParse(target, out var id))
                    ids.Add(id);
            if (ids.Count < targets.Count)
                query = Bad("target");
            else
                query = ids.Count == 1 ? query with { Target = ids[0] } : query with { Targets = ids };
        }
        if (One("actor") is { } actor)
            query = query with { Actor = actor };
        if (One("streamType") is { } streamType)
            query = query with { StreamType = streamType };
        if (One("field") is { } field)
            query = query with { Field = field };
        if (One("item") is { } item)
            query = query with { Item = item };
        if (q.TryGetValue("kind", out var names) && names.Count > 0)
        {
            // ?kind=Created&kind=Changed: several kinds in one list (one value stays the single Kind)
            var kinds = new List<AuditKind>(names.Count);
            foreach (var name in names)
                if (Enum.TryParse<AuditKind>(name, ignoreCase: true, out var k) && k.ToString().Equals(name, StringComparison.OrdinalIgnoreCase))   // no number, no list
                    kinds.Add(k);
            if (kinds.Count < names.Count)
                query = Bad("kind");
            else
                query = kinds.Count == 1 ? query with { Kind = kinds[0] } : query with { Kinds = kinds };
        }
        if (One("from") is { } from)
            query = Time(from) is { } f ? query with { From = f } : Bad("from");
        if (One("to") is { } to)
            query = Time(to) is { } t ? query with { To = t } : Bad("to");
        if (One("after") is { } after)
            query = query with { After = after };
        if (One("limit") is { } limit)
            query = int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? query with { Limit = n } : Bad("limit");
        return (query, errors);

        AuditQuery Bad(string name)
        {
            errors.Add(new FieldError(name, "Format"));
            return query;
        }
    }

    private static DateTimeOffset? Time(string text)
        => text.Contains('T', StringComparison.Ordinal) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private static void Write(Utf8JsonWriter writer, AuditPage page)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("items"u8);
        foreach (var e in page.Items)
        {
            writer.WriteStartObject();
            writer.WriteString("id"u8, e.Id);
            writer.WriteString("at"u8, e.At);
            writer.WriteString("kind"u8, e.Kind.ToString());
            writer.WriteStartObject("actor"u8);
            writer.WriteString("kind"u8, e.Actor.Kind.ToString());
            writer.WriteString("id"u8, e.Actor.Id);
            if (e.Actor.OnBehalfOf.TryGetValue(out string? onBehalfOf))
                writer.WriteString("onBehalfOf"u8, onBehalfOf);
            writer.WriteEndObject();
            writer.WriteString("streamType"u8, e.StreamType);
            writer.WriteString("target"u8, e.Target);
            writer.WriteString("stream"u8, e.Stream);
            Optional(writer, "event"u8, e.Event);
            Optional(writer, "field"u8, e.Field);
            Optional(writer, "item"u8, e.Item);
            Value(writer, "before"u8, e.Before);
            Value(writer, "after"u8, e.After);
            if (e.CapturedAt is { } captured)
                writer.WriteString("capturedAt"u8, captured);
            Optional(writer, "device"u8, e.Device);
            Optional(writer, "client"u8, e.Client);
            Optional(writer, "view"u8, e.View);
            Optional(writer, "code"u8, e.Code);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (page.Next is { } next)
            writer.WriteString("next"u8, next);
        else
            writer.WriteNull("next"u8);
        writer.WriteEndObject();
    }

    private static void Optional(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }

    // before and after are JSON values (the member as the event stored it)
    private static void Value(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? json)
    {
        writer.WritePropertyName(name);
        if (json is null)
            writer.WriteNullValue();
        else
            writer.WriteRawValue(json, skipInputValidation: false);
    }
}
