using System.Security.Claims;
using System.Text.Json;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>How the HTTP edge builds the operation context and reads bodies (docs/architecture/rest.md §5).</summary>
public sealed class ChangeEndpointOptions
{
    /// <summary>The JSON options inputs and views are read and written with: the application's context with
    /// <c>ValueObjectJson.Resolver</c> first (set by <c>AddEndpoints</c> from <c>AddTarol</c>).</summary>
    public JsonSerializerOptions Json { get; set; } = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The claim of a user's subject (default <c>sub</c>). With the default, <see cref="ClaimTypes.NameIdentifier"/> is read too:
    /// ASP.NET Core's JwtBearer renames <c>sub</c> to it unless <c>MapInboundClaims</c> is <see langword="false"/>.
    /// Any other claim needs <c>MapInboundClaims = false</c>, or it may arrive renamed (<c>email</c> does). A user whose token does not
    /// have it is refused with 403 <c>Auth.Subject</c>, never recorded as the service of its client.
    /// </summary>
    public string SubjectClaim { get; set; } = "sub";

    /// <summary>The claim of a service's client id (default <c>client_id</c>).</summary>
    public string ClientClaim { get; set; } = "client_id";

    /// <summary>The claim of the tenant (default <c>tenant</c>); its value must be an <c>Id&lt;ITenant&gt;</c> unless
    /// <see cref="Tenant"/> maps it. The empty id is no tenant, as a missing claim (<see cref="RequireTenant"/>).</summary>
    public string TenantClaim { get; set; } = "tenant";

    /// <summary>
    /// Whether an authenticated caller must have a tenant (default <see langword="true"/>): one whose token has no
    /// <see cref="TenantClaim"/> is refused with 403 <c>Auth.Tenant</c>. Set it to <see langword="false"/> in an application without
    /// tenants, or where some callers have none on purpose: they then run in no tenant and see the data without a tenant.
    /// Anonymous callers never have a tenant. A message hub has its own setting (<c>UiPushOptions.RequireTenant</c>).
    /// </summary>
    public bool RequireTenant { get; set; } = true;

    /// <summary>The application's actor rule, replacing the default (<c>sub</c> → <c>Actor.User</c>; <c>client_id</c> alone or
    /// equal to <c>sub</c> → <c>Actor.Service</c>; a token with neither, or
    /// without a <see cref="SubjectClaim"/> of the application's own, is refused with 403 <c>Auth.Subject</c>). An identity provider whose
    /// machine users have their own <c>sub</c> needs one (R-16).</summary>
    public Func<ClaimsPrincipal, Actor>? Actor { get; set; }

    /// <summary>
    /// The application's rule for the client id recorded with every change (<c>OperationContext.Client</c>): which application the
    /// caller used, e.g. the web application or an assistant. Absent: <see cref="ClientClaim"/>, else <c>azp</c> (OpenID Connect,
    /// Entra ID v2.0), else <c>appid</c> (Entra ID v1.0). Read it from the token only: a header is the caller's own word.
    /// </summary>
    public Func<ClaimsPrincipal, string?>? Client { get; set; }

    /// <summary>Maps the tenant claim's value to the tenant (R-16), e.g. an identity provider's numeric organisation id;
    /// <c>None</c> refuses the request (401 <c>Auth.Tenant</c>); the empty id is no tenant (<see cref="RequireTenant"/>). Absent: the value must parse as an <c>Id&lt;ITenant&gt;</c>.</summary>
    public Func<string, Option<Id<ITenant>>>? Tenant { get; set; }

    /// <summary>The largest body read (bytes); larger requests get 413. Default 64 KiB. One entry can have its own: <see cref="EndpointAttribute.MaxBody"/>.</summary>
    public int MaxBody { get; set; } = 64 * 1024;

    /// <summary>
    /// What happens to a member of a request's JSON that its type doesn't have (default <see cref="AspNetCore.UnknownMembers.RefusedInRecords"/>). A record that takes any member says so itself, with
    /// <c>[JsonExtensionData]</c> or <c>[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]</c>; what a converter of its own reads, and a polymorphic type, aren't looked into.
    /// </summary>
    public UnknownMembers UnknownMembers { get; set; } = UnknownMembers.RefusedInRecords;

    /// <summary>How far <c>Tarol-Captured-At</c> may lie ahead of the server's clock (default 5 minutes; a device's clock drifts; TN-60).</summary>
    public TimeSpan CaptureSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How old <c>Tarol-Captured-At</c> may be (default 30 days: an outbox that waited longer is refused with 400 <c>TooOld</c>).</summary>
    public TimeSpan CaptureMaxAge { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Write problem details through the application's <c>IProblemDetailsService</c> (<c>AddProblemDetails</c>)
    /// when one is registered; else (or when <see langword="false"/>) they are written directly.</summary>
    public bool UseProblemDetailsService { get; set; } = true;

    /// <summary>Limits and waits of list entries (<c>[Endpoint("GET …")]</c> on an <c>IQuery&lt;TRow&gt;</c> record).</summary>
    public QueryEndpointOptions Queries { get; } = new();

    internal void Validate()
    {
        Queries.Validate();
        ArgumentNullException.ThrowIfNull(Json);
        ArgumentException.ThrowIfNullOrWhiteSpace(SubjectClaim);
        ArgumentException.ThrowIfNullOrWhiteSpace(ClientClaim);
        ArgumentException.ThrowIfNullOrWhiteSpace(TenantClaim);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBody, 1);
        if (!Enum.IsDefined(UnknownMembers))
            throw new InvalidOperationException($"ChangeEndpointOptions.UnknownMembers: {UnknownMembers} is no value of it.");
    }
}

/// <summary>Limits and waits of list entries (QR-4, QR-5).</summary>
public sealed class QueryEndpointOptions
{
    /// <summary>The largest <c>limit</c> (default and at most <see cref="Tarol.Queries.ListQuery.MaxLimit"/>, 200); larger is 400.</summary>
    public int MaxLimit { get; set; } = Tarol.Queries.ListQuery.MaxLimit;

    /// <summary>The page size without <c>limit</c> (default 50).</summary>
    public int DefaultLimit { get; set; } = Tarol.Queries.ListQuery.DefaultLimit;

    /// <summary>The deepest <c>offset</c> (default and at most <see cref="Tarol.Queries.ListQuery.MaxOffset"/>, 1,000); deeper is 400.</summary>
    public int MaxOffset { get; set; } = Tarol.Queries.ListQuery.MaxOffset;

    /// <summary>How long a <c>Tarol-Read-After</c> request waits for the projection (default 2 s); then 200 with <c>Tarol-Stale: true</c>.</summary>
    public TimeSpan ReadAfterTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The <c>Retry-After</c> of a 503 while the projection builds (default 5 s).</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(5);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxLimit, 1, nameof(MaxLimit));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxLimit, Tarol.Queries.ListQuery.MaxLimit, nameof(MaxLimit));
        ArgumentOutOfRangeException.ThrowIfLessThan(DefaultLimit, 1, nameof(DefaultLimit));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DefaultLimit, MaxLimit, nameof(DefaultLimit));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxOffset, nameof(MaxOffset));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxOffset, Tarol.Queries.ListQuery.MaxOffset, nameof(MaxOffset));
        ArgumentOutOfRangeException.ThrowIfLessThan(ReadAfterTimeout, TimeSpan.Zero, nameof(ReadAfterTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RetryAfter, TimeSpan.Zero, nameof(RetryAfter));
    }
}
