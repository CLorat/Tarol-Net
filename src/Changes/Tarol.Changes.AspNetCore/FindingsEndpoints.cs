using System.Buffers;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// Which findings of <typeparamref name="TAggregate"/> the caller may see, beyond <c>Read&lt;TAggregate&gt;</c>: filters on
/// the findings' rows, as an <see cref="IListScope{TQuery}"/> answers for a list (a rider sees the findings of their own rentals:
/// <c>ListScope.Where("rider", sub)</c>). Row rules do not run on findings. Without a registration a caller holding
/// <c>Read&lt;TAggregate&gt;</c> sees every finding about it. Register it in the services
/// (<c>services.AddScoped&lt;IFindingScope&lt;Rental&gt;, RentalFindingScope&gt;()</c>).
/// </summary>
/// <typeparam name="TAggregate">The aggregate the findings are about.</typeparam>
public interface IFindingScope<TAggregate>
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
{
    /// <summary>The caller's scope, after the access check (<c>Read&lt;TAggregate&gt;</c>) passed.</summary>
    /// <param name="context">The caller's operation context (tenant, actor) and the time.</param>
    /// <param name="principal">The caller.</param>
    /// <param name="cancellationToken">The request's abort.</param>
    /// <returns><see cref="ListScope.All"/>, <see cref="ListScope.None"/> (no finding) or the filters.</returns>
    ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken);
}

/// <summary>
/// The findings entry: <c>GET {pattern}</c> lists the findings (<see cref="IFindings"/>, registered by <c>AddFindings</c>) the
/// caller may see, in the caller's tenant, evaluated at the request's <c>today</c>, with the edge of a list (tenant from the
/// claim, cache headers, problems, <c>Tarol-Read-After</c>, <c>Tarol-Position</c>, a weak <c>ETag</c>, 503 while a
/// projection builds). The OpenAPI document describes it as a list (<c>x-tarol-kind: list</c>) whose rows are findings, with the
/// codes as an enum.
/// </summary>
public static class FindingsEndpoints
{
    /// <summary>
    /// Maps <c>GET {pattern}</c>: <c>code</c>, <c>severity</c> and <c>aggregate</c> (each repeatable), <c>id</c> (one item's
    /// findings), <c>limit</c> (≤ 200), <c>after</c> (the previous page's <c>next</c>), <c>offset</c> (≤ 1,000) and
    /// <c>count</c>. Answers <c>{ "items": [{code, severity, aggregate, id, values}], "next", "total" }</c>, errors first.
    /// A finding about <c>T</c> is listed only to a caller holding <c>Read&lt;T&gt;</c>, within its <see cref="IFindingScope{TAggregate}"/>.
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route (default <c>/findings</c>).</param>
    /// <param name="policy">An authorization policy on top of the per-aggregate grants, or <see langword="null"/>.</param>
    /// <returns>The endpoint's builder.</returns>
    /// <exception cref="InvalidOperationException"><c>AddFindings</c> registered no findings.</exception>
    public static IEndpointConventionBuilder MapTarolFindings(this IEndpointRouteBuilder endpoints, string pattern = "/findings", string? policy = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var registry = endpoints.ServiceProvider.GetService<IFindings>()?.Registry
                       ?? throw new InvalidOperationException("MapTarolFindings needs AddFindings(f => f.Add(…)) on the Tarol builder.");
        var codes = registry.Rules.Select(static r => r.Code).Order(StringComparer.Ordinal).ToArray();
        var aggregates = registry.Rules.Select(static r => r.Aggregate).Distinct().Order(StringComparer.Ordinal).ToArray();
        var builder = endpoints.MapGet(pattern, List).WithName("TarolFindings").WithMetadata(
            ((RequestDelegate)List).Method,                                     // OpenAPI describes endpoints that carry a MethodInfo (BC-3)
            new ProducesResponseTypeMetadata(StatusCodes.Status200OK),
            new TarolEndpointMetadata("list", typeof(Finding), [], [], policy,
            [
                new("code", "enum", codes, "Only these findings") { Multiple = true },
                new("severity", "enum", [.. Enum.GetNames<FindingSeverity>()], "Only these severities") { Multiple = true },
                new("aggregate", "enum", aggregates, "Only findings about these aggregates") { Multiple = true },
                new("id", "uuid", [], "Only the findings of this item"),
                new("after", "string", [], "The cursor of the previous page (its next)"),
                new("limit", "int32", [], $"The page size (1 to {ListQuery.MaxLimit})"),
                new("offset", "int32", [], $"Findings to skip (at most {ListQuery.MaxOffset})"),
                new("count", "boolean", [], "Also answer the total"),
            ])
            { Errors = [ChangeEndpoints.BuildingCode, "Findings.TooMany", "Auth.Forbidden", "Tenant.NotFound"] });
        if (policy is not null)
            builder.RequireAuthorization(policy);
        return builder;
    }

    private sealed class Access(IServiceProvider services, IChangeAuthorization authorization, ChangeContext context, ClaimsPrincipal principal) : IFindingAccess
    {
        public async ValueTask<ListScope?> Scope<TAggregate>(CancellationToken cancellationToken)
            where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
        {
            if (!(await authorization.CheckList<TAggregate>(context, principal, cancellationToken).ConfigureAwait(false)).IsSuccess)
                return null;
            return services.GetService<IFindingScope<TAggregate>>() is { } scope
                ? await scope.Scope(context, principal, cancellationToken).ConfigureAwait(false)
                : ListScope.All;
        }
    }

    private static async Task List(HttpContext http)
    {
        var entries = ChangeEndpoints.Of(http);
        CacheHeaders.Apply(http);
        var (context, _, refused) = entries.Edge(http);
        if (refused is not null)
        {
            await entries.Problem(http, refused).ConfigureAwait(false);
            return;
        }
        var principal = http.User ?? new ClaimsPrincipal(new ClaimsIdentity());
        if (principal.Identity?.IsAuthenticated != true)
        {
            await entries.Problem(http, Error.Unauthorized("Auth.Required")).ConfigureAwait(false);
            return;
        }
        var findings = http.RequestServices.GetRequiredService<IFindings>();
        var time = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = time.GetUtcNow();
        List<FieldError>? errors = null;
        var query = Read(http, findings.Registry, new FindingsQuery(context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty,
            FindingClock.At(now, findings.Registry.TimeZone)), ref errors);
        if (errors is not null)
        {
            await entries.Problem(http, new Invalid([.. errors])).ConfigureAwait(false);
            return;
        }

        if (http.Request.Headers[Positions.ReadAfterHeader].ToString() is { Length: > 0 } readAfter)
        {
            if (!Positions.TryParse(readAfter, out var position))
            {
                await entries.Problem(http, Invalid.Field(Positions.ReadAfterHeader, "Format")).ConfigureAwait(false);
                return;
            }
            if (!await findings.WaitFor(position, entries.Options.Queries.ReadAfterTimeout, http.RequestAborted).ConfigureAwait(false))
                http.Response.Headers[Positions.StaleHeader] = "true";
        }

        var access = new Access(http.RequestServices, http.RequestServices.GetRequiredService<IChangeAuthorization>(), new ChangeContext(context, now), principal);
        var result = await findings.List(query, access, http.RequestAborted).ConfigureAwait(false);
        if (!result.TryGetValue(out FindingsPage? page))
        {
            await entries.Problem(http, result.TryGetValue(out Violation? violation) ? violation : Error.Internal("Findings.Failed")).ConfigureAwait(false);
            return;
        }
        if (page.State == ProjectionState.Building)
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(entries.Options.Queries.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await entries.Problem(http, Error.Unavailable(ChangeEndpoints.BuildingCode, "A projection of the findings is being built.")).ConfigureAwait(false);
            return;
        }
        http.Response.Headers[Positions.PositionHeader] = Positions.Format(page.Position);
        http.Response.Headers.ETag = page.ETag;
        if (EntityTags.Matches(http.Request.Headers.IfNoneMatch, page.ETag))
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/json";
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, page);
        await http.Response.Body.WriteAsync(buffer.WrittenMemory, http.RequestAborted).ConfigureAwait(false);
    }

    private static FindingsQuery Read(HttpContext http, FindingRegistry registry, FindingsQuery query, ref List<FieldError>? errors)
    {
        var q = http.Request.Query;
        if (q["code"] is { Count: > 0 } codes)
        {
            if (codes.FirstOrDefault(c => registry.Rules.All(r => r.Code != c)) is { } unknown)
                (errors ??= []).Add(new FieldError("code", "Format", $"'{unknown}' is not a finding."));
            query = query with { Codes = [.. codes.OfType<string>()] };
        }
        if (q["severity"] is { Count: > 0 } severities)
        {
            var parsed = new List<FindingSeverity>();
            foreach (var s in severities)
                if (ChangeEndpoints.TryEnumName(s, out FindingSeverity severity))
                    parsed.Add(severity);
                else
                    (errors ??= []).Add(new FieldError("severity", "Format", "Error, Warning or Info."));
            query = query with { Severities = parsed };
        }
        if (q["aggregate"] is { Count: > 0 } aggregates)
        {
            if (aggregates.FirstOrDefault(a => registry.Rules.All(r => r.Aggregate != a)) is { } unknown)
                (errors ??= []).Add(new FieldError("aggregate", "Format", $"No finding is about '{unknown}'."));
            query = query with { Aggregates = [.. aggregates.OfType<string>()] };
        }
        if (q["id"].ToString() is { Length: > 0 } id)
        {
            if (q["id"].Count != 1 || !Guid.TryParse(id, CultureInfo.InvariantCulture, out var guid))
                (errors ??= []).Add(new FieldError("id", "Format", "One UUID."));
            else
                query = query with { Id = guid };
        }
        if (q["after"].ToString() is { Length: > 0 } after)
            query = query with { After = after };
        query = query with
        {
            Limit = Number(q, "limit", ref errors) ?? ListQuery.DefaultLimit,
            Offset = Number(q, "offset", ref errors),
        };
        if (q["count"].ToString() is { Length: > 0 } count)
        {
            if (bool.TryParse(count, out var flag))
                query = query with { Count = flag };
            else
                (errors ??= []).Add(new FieldError("count", "Format", "true or false"));
        }
        return query;
    }

    private static int? Number(IQueryCollection q, string name, ref List<FieldError>? errors)
    {
        if (q[name].ToString() is not { Length: > 0 } text)
            return null;
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            return n;
        (errors ??= []).Add(new FieldError(name, "Format", "A whole number."));
        return null;
    }

    private static void Write(Utf8JsonWriter writer, FindingsPage page)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("items");
        foreach (var finding in page.Items)
        {
            writer.WriteStartObject();
            writer.WriteString("code", finding.Code);
            writer.WriteString("severity", finding.Severity.ToString());
            writer.WriteString("aggregate", finding.Aggregate);
            writer.WriteString("id", finding.Id);
            writer.WriteStartObject("values");
            foreach (var (key, value) in finding.Values.OrderBy(static v => v.Key, StringComparer.Ordinal))
                writer.WriteString(key, value);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (page.Next is { } next)
            writer.WriteString("next", next);
        else
            writer.WriteNull("next");
        if (page.Total is { } total)
            writer.WriteNumber("total", total);
        writer.WriteEndObject();
    }
}
