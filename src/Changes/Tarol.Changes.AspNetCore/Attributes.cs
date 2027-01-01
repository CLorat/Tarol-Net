using Tarol.Primitives;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// An HTTP entry (docs/architecture/rest.md §2): on a change record (<c>"POST /auctions/{auction}/bids"</c>; POST, PUT,
/// PATCH or DELETE), on a view record (<c>"GET /auctions/{auction}"</c>, an <see cref="IView{TAggregate, TSelf}"/>) or on the
/// class of an operation (<see cref="IOperation{TInput, TResult}"/>).
/// The generator writes one <c>RequestDelegate</c> per entry and <c>MapChanges()</c>.
/// </summary>
/// <param name="route">The verb, a space and the route pattern; route values bind the input members of the same name.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class EndpointAttribute(string route) : Attribute
{
    /// <summary>The verb and pattern.</summary>
    public string Route { get; } = route;

    /// <summary>The endpoint policy (<c>RequireAuthorization(Policy)</c>), e.g. a scope; absent: the default policy (an
    /// authenticated caller). The change is still authorized on its aggregate (Tarol.Security).</summary>
    public string? Policy { get; init; }

    /// <summary>Lets unauthenticated callers reach the entry; the change is still authorized for the anonymous principal.</summary>
    public bool Anonymous { get; init; }

    /// <summary>
    /// A capability link (TN-50, owner decision S-1): an invitation, a confirmation, a magic link. The caller is not signed in; the
    /// route names the tenant and a token, <c>"POST /invitations/{tenant}/{token}/accept"</c>, and the registered
    /// <see cref="ICapabilityCheck"/> checks the token and names the actor and the one aggregate the link opens. No principal reaches the
    /// pipeline (the token is the authorization, not the role map). For changes and creations, no <see cref="Policy"/> (TWEB002), and
    /// the route has <c>{tenant}</c> and <c>{token}</c> (TWEB003). An input member <c>Token</c> or <c>Tenant</c> binds the route value like any other.
    /// </summary>
    public bool Capability { get; init; }

    /// <summary>
    /// For a list or row query: an <see cref="IListScope{TQuery}"/> must be registered (startup fails without one), so a list whose rows
    /// depend on the caller can never answer unfiltered (TN-6). Without it, a registered scope still applies.
    /// </summary>
    public bool RequiresScope { get; init; }

    /// <summary>
    /// For a view, list or row query: it needs its own grant, <c>roles.Role(…).MayRead&lt;TAggregate, TView&gt;()</c>;
    /// <c>Read&lt;TAggregate&gt;</c> alone does not grant it (TN-43, owner decision VA-2a: opt-in). Row rules still run.
    /// </summary>
    public bool Restricted { get; init; }

    /// <summary>
    /// For a view, list or row query: every granted read is reported to the registered <c>Tarol.Security.IAccessObserver</c>s
    /// (TN-59, VA-4: a 304 counts, the person saw the data again); denials are reported for every endpoint. Ids, codes and
    /// types only, never the view's data.
    /// </summary>
    public bool Sensitive { get; init; }

    /// <summary>
    /// For an operation (<see cref="IOperation{TInput, TResult}"/>): the error codes it may answer that its own code does not name as
    /// constants, for the OpenAPI document's <c>x-tarol-errors</c>. A code it answers without declaring it is logged (1006).
    /// </summary>
    public string[] Raises { get; init; } = [];

    /// <summary>For an operation that answers a <see cref="FileAnswer"/>: its content type, e.g. <c>"application/pdf"</c>.</summary>
    public string? Produces { get; init; }

    /// <summary>
    /// The largest body this entry reads (bytes, at least 1), e.g. <c>512 * 1024</c> for one with a long text; a larger one gets 413.
    /// Absent: <see cref="ChangeEndpointOptions.MaxBody"/>, the limit of every other entry. With files it is the limit of the
    /// <c>input</c> part; each file keeps its own (<c>[File(MaxBytes = …)]</c>). A lower limit of the server
    /// (<c>KestrelServerLimits.MaxRequestBodySize</c>) is raised for this entry's requests. For entries that read a body (TWEB002).
    /// </summary>
    public int MaxBody { get; init; }
}

/// <summary>
/// Binds a member of a list query record (<c>IQuery&lt;TRow&gt;</c>) to a claim of the caller, never to the request (QR-6):
/// <c>[FromClaim("sub")] string Seller</c> lists the caller's own rows. A request without the claim is refused (403).
/// </summary>
/// <param name="type">The claim type, e.g. <c>"sub"</c>.</param>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class FromClaimAttribute(string type) : Attribute
{
    /// <summary>The claim type.</summary>
    public string Type { get; } = type;
}

/// <summary>
/// A webhook entry on a static factory <c>From(TPayload)</c> of a change: the sender's event type (and contract version)
/// mapped to the change (anti-corruption layer). Served at <c>POST /webhooks/{sender}</c> and
/// <c>POST /webhooks/{sender}/{tenant}</c>; configured in <see cref="WebhookOptions"/>.
/// </summary>
/// <param name="sender">The sender's name, e.g. <c>"payments"</c>.</param>
/// <param name="type">The envelope's <c>type</c>, e.g. <c>"payment.succeeded"</c>.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class WebhookAttribute(string sender, string type) : Attribute
{
    /// <summary>The sender.</summary>
    public string Sender { get; } = sender;

    /// <summary>The event type.</summary>
    public string Type { get; } = type;

    /// <summary>The envelope's contract <c>version</c> this factory reads; absent: deliveries without a version.</summary>
    public string? Version { get; init; }
}

/// <summary>A read model of one aggregate, returned by <c>GET</c> by id (R-8): the API's contract, not the stored state.</summary>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
/// <typeparam name="TSelf">The view.</typeparam>
public interface IView<TAggregate, TSelf>
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
    where TSelf : IView<TAggregate, TSelf>
{
    /// <summary>Builds the view from the loaded (and authorized) aggregate. Implement this or one of the overloads with a <see cref="ViewContext"/>.</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns>The view.</returns>
    static virtual TSelf From(TAggregate aggregate)
        => throw new InvalidOperationException($"{typeof(TSelf).Name} implements From(aggregate, ViewContext); the endpoint calls that one.");

    /// <summary>
    /// Builds the view for the reader (TN-43, owner decision VA-1: the actor and the time, not the roles; Tatalu FB-E07-3 "the
    /// substitute sees the last 14 days", FB-F01.1-6). Its ETag is <c>"&lt;version&gt;-&lt;hash&gt;"</c> (VA-1b): the view can
    /// change without a new version (another day, another reader).
    /// </summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <param name="context">Who reads, and when.</param>
    /// <returns>The view.</returns>
    static virtual TSelf From(TAggregate aggregate, ViewContext context) => TSelf.From(aggregate);

    /// <summary>
    /// Builds the view for the reader and asks what it shows of other bounded contexts (N-32, Tarol-Language D-46: a contract
    /// query's port, resolved from <see cref="ViewContext.Services"/>). Its ETag is a contextual view's (VA-1b): what the other
    /// contexts answer changes without a new version of this aggregate.
    /// </summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <param name="context">Who reads, when, and the request's services.</param>
    /// <param name="cancellationToken">The request's abort.</param>
    /// <returns>The view.</returns>
    static virtual ValueTask<TSelf> From(TAggregate aggregate, ViewContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(TSelf.From(aggregate, context));
}

/// <summary>What a view built for its reader gets (TN-43, VA-1): the operation (actor, tenant) and the request's time.</summary>
/// <param name="Operation">Who reads, for which tenant.</param>
/// <param name="Now">The time of the request, read once from the application's <see cref="TimeProvider"/>.</param>
public readonly record struct ViewContext(Tarol.Kernel.OperationContext Operation, DateTimeOffset Now)
{
    /// <summary>
    /// The request's services, for a view that asks another bounded context (N-32): set by the endpoint, <see langword="null"/>
    /// for a context built elsewhere (a test).
    /// </summary>
    public IServiceProvider? Services { get; init; }
}

/// <summary>What the generator knows about an entry, as endpoint metadata (read by the generated OpenAPI transformers).</summary>
/// <param name="Kind">"change", "creation", "view", "file" (a file view), "list", "search", "operation" or "webhook" (the OpenAPI document's <c>x-tarol-kind</c>).</param>
/// <param name="Input">The input (change or view) type.</param>
/// <param name="RouteValues">The route values the input binds.</param>
/// <param name="BodyMembers">The JSON names of the members read from the body (empty: no body).</param>
/// <param name="Policy">The endpoint policy, if any.</param>
/// <param name="Query">The query-string parameters of a list (filters, <c>sort</c>, <c>after</c>, <c>limit</c>, <c>offset</c>, <c>count</c>) or of an operation read with GET.</param>
public sealed record TarolEndpointMetadata(string Kind, Type Input, IReadOnlyList<RouteValue> RouteValues, IReadOnlyList<string> BodyMembers, string? Policy,
    IReadOnlyList<QueryParameter>? Query = null)
{
    /// <summary>The problem codes the entry can answer that are known at compile time (the OpenAPI document's
    /// <c>x-tarol-errors</c>): Tarol's own for the kind, and the literal codes of <c>Error.*("…")</c> calls in the input and the
    /// aggregate methods it calls. Codes built at run time are not listed.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>A change that may start its stream (load-or-create, <c>IOrStart&lt;T&gt;</c>): 201 with <c>{id, version}</c> then (TN-42).</summary>
    public bool MayCreate { get; init; }

    /// <summary>The aggregate a creation, change or view is about (<c>Id&lt;Auction&gt;</c>: <c>Auction</c>), else <see langword="null"/>;
    /// the <c>id</c> of a 201 answer carries it as <c>x-tarol-id</c>, like an id route value (BC-19).</summary>
    public string? Aggregate { get; init; }

    /// <summary>
    /// The assembly whose generated <c>MapChanges</c> mapped the entry; its generated OpenAPI transformer completes the operation
    /// (TN-9). <see langword="null"/> for Tarol's own entries (<c>GET /me</c>, search): the first transformer completes them.
    /// </summary>
    public System.Reflection.Assembly? Owner { get; init; }

    /// <summary>The file members of a change that takes files (step FI-B; its body is <c>multipart/form-data</c>), else empty.</summary>
    public IReadOnlyList<FileField> Files { get; init; } = [];

    /// <summary>The endpoint name of the signed-link route a file view links to (step FI-D; <c>?link</c>), else <see langword="null"/>.</summary>
    public string? FileLink { get; init; }

    /// <summary>A list or row query whose rows an <see cref="IListScope{TQuery}"/> restricts to the caller's (the OpenAPI document's <c>x-tarol-scoped</c>).</summary>
    public bool Scoped { get; init; }

    /// <summary>The content type of the file an operation makes (<see cref="FileAnswer"/>), else <see langword="null"/>.</summary>
    public string? Produces { get; init; }
}

/// <summary>A query-string parameter of a list entry, or of an operation read with GET.</summary>
/// <param name="Name">Its key (<c>status</c>, <c>sort</c>).</param>
/// <param name="Kind"><c>"string"</c>, <c>"uuid"</c>, <c>"boolean"</c>, <c>"int32"</c>, <c>"int64"</c>, <c>"number"</c>, <c>"date-time"</c>, <c>"date"</c>, <c>"time"</c> or <c>"enum"</c>.</param>
/// <param name="Values">The allowed values of an enum (its member names).</param>
/// <param name="Description">What it does.</param>
public sealed record QueryParameter(string Name, string Kind, IReadOnlyList<string> Values, string Description)
{
    /// <summary>A set filter (N-19): the key is repeated for several values (<c>?tags=a&amp;tags=b</c>; OpenAPI <c>type: array</c>,
    /// <c>style: form</c>, <c>explode: true</c>).</summary>
    public bool Multiple { get; init; }

    /// <summary>The most values a <see cref="Multiple"/> parameter takes (OpenAPI <c>maxItems</c> on the array), or <see langword="null"/>.</summary>
    public int? MaxItems { get; init; }

    /// <summary>The least value of an <c>"int32"</c>, <c>"int64"</c> or <c>"number"</c> parameter (OpenAPI <c>minimum</c>), or <see langword="null"/>.</summary>
    public long? Minimum { get; init; }

    /// <summary>The greatest value of an <c>"int32"</c>, <c>"int64"</c> or <c>"number"</c> parameter (OpenAPI <c>maximum</c>), or <see langword="null"/>.</summary>
    public long? Maximum { get; init; }

    /// <summary>The most characters of a <c>"string"</c> parameter (OpenAPI <c>maxLength</c>), or <see langword="null"/>.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Whether the request must have it (OpenAPI <c>required</c>): an operation's member without a default.</summary>
    public bool Required { get; init; }

    /// <summary>The aggregate of an <c>Id&lt;T&gt;</c> parameter (OpenAPI <c>x-tarol-id</c>), or <see langword="null"/>.</summary>
    public string? Aggregate { get; init; }
}

/// <summary>A route value of an entry.</summary>
/// <param name="Name">Its name in the pattern (<c>auction</c>).</param>
/// <param name="Kind"><c>"id"</c> (an <c>Id&lt;T&gt;</c>, a UUID), <c>"guid"</c>, <c>"string"</c>, <c>"int"</c> or <c>"long"</c>.</param>
/// <param name="Property">The JSON name of the input member it binds (not read from the body).</param>
public sealed record RouteValue(string Name, string Kind, string Property)
{
    /// <summary>The aggregate of an <c>"id"</c> route value (<c>Id&lt;Auction&gt;</c>: <c>Auction</c>; the OpenAPI document's
    /// <c>x-tarol-id</c>), else <see langword="null"/>.</summary>
    public string? Aggregate { get; init; }

    /// <summary>The names of an <c>"enum"</c> route value (TN-34; matched case-insensitively), else <see langword="null"/>.</summary>
    public IReadOnlyList<string>? Values { get; init; }
}
