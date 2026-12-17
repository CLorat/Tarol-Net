namespace Tarol.Security.EntraId;

/// <summary>The Entra ID directory (or directories) and the API app registration an application trusts.</summary>
public sealed class EntraIdOptions
{
    /// <summary>The value of <see cref="TenantId"/> for an app registration that accepts work and school accounts of any
    /// directory: the tokens' directories must then be listed in <see cref="AllowedTenants"/>.</summary>
    public const string Organizations = "organizations";

    /// <summary>
    /// The login host, default <c>https://login.microsoftonline.com/</c>. A national cloud has its own
    /// (<c>https://login.microsoftonline.us/</c>, <c>https://login.chinacloudapi.cn/</c>); a test provider its URL.
    /// </summary>
    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>
    /// The directory (tenant) id, a Guid, for a single-tenant app registration; or <see cref="Organizations"/> for a
    /// multi-tenant one. <c>common</c> and <c>consumers</c> are refused: personal Microsoft accounts have no directory to map
    /// to a Tarol tenant.
    /// </summary>
    public string TenantId { get; set; } = "";

    /// <summary>
    /// The API's app registration (Application, client id): the <c>aud</c> of its v2.0 access tokens. Set
    /// <c>"requestedAccessTokenVersion": 2</c> in the registration's manifest: v1.0 tokens (issuer
    /// <c>https://sts.windows.net/…</c>) are refused.
    /// </summary>
    public string ClientId { get; set; } = "";

    /// <summary>More accepted audiences, e.g. the App ID URI <c>api://&lt;client id&gt;</c> (empty by default).</summary>
    public IList<string> Audiences { get; } = [];

    /// <summary>
    /// With <see cref="TenantId"/> = <see cref="Organizations"/>: the directories whose tokens are accepted (their tenant ids).
    /// Required then, so that no other organisation's users get in by consenting to the app. Ignored for a single tenant.
    /// </summary>
    public ISet<string> AllowedTenants { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Security groups (object ids, the <c>groups</c> claim) that grant a Tarol role, e.g.
    /// <c>GroupRoles["0b1c…"] = "seller"</c>. Prefer app roles (the <c>roles</c> claim): a user in more than 200 groups gets no
    /// <c>groups</c> claim at all (Entra's overage), and then no role from this map.
    /// </summary>
    public IDictionary<string, string> GroupRoles { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Metadata over HTTPS only (default); a local test provider without TLS needs <see langword="false"/>.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>
    /// The path of the message hub (<c>Tarol.Messaging.SignalR</c>'s <c>UiPushOptions.HubPath</c>, default
    /// <c>/tarol/messages</c>), where the bearer token is also read from the query string <c>access_token</c>: a browser cannot
    /// set headers on a WebSocket or an EventSource. Everywhere else a token in the URL is ignored. <see langword="null"/>: never.
    /// </summary>
    public string? HubPath { get; set; } = "/tarol/messages";

    /// <summary>The tolerance for the token's lifetime; <see langword="null"/> keeps JwtBearer's default of 5 minutes.</summary>
    public TimeSpan? ClockSkew { get; set; }

    /// <summary>Whether <see cref="TenantId"/> is <see cref="Organizations"/>.</summary>
    internal bool MultiTenant => string.Equals(TenantId, Organizations, StringComparison.OrdinalIgnoreCase);

    /// <summary><see cref="Instance"/> with one trailing slash.</summary>
    internal string Host => Instance.TrimEnd('/') + "/";

    /// <summary>The authority whose discovery document and signing keys JwtBearer reads.</summary>
    internal string Authority => Host + (MultiTenant ? Organizations : TenantId) + "/v2.0";

    /// <summary>The issuer of a v2.0 token of a directory.</summary>
    internal string IssuerOf(string tenant) => Host + tenant + "/v2.0";

    internal void Validate()
    {
        if (!Uri.TryCreate(Instance, UriKind.Absolute, out _))
            throw new InvalidOperationException("EntraIdOptions.Instance must be an absolute URL, e.g. https://login.microsoftonline.com/.");
        if (ClockSkew < TimeSpan.Zero)
            throw new InvalidOperationException("EntraIdOptions.ClockSkew is not negative.");
        if (HubPath is not null && !HubPath.StartsWith('/'))
            throw new InvalidOperationException("EntraIdOptions.HubPath starts with '/' (or is null: no token from the query string).");
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("EntraIdOptions.ClientId is the API's app registration (its Application id).");
        if (MultiTenant)
        {
            if (AllowedTenants.Count == 0)
                throw new InvalidOperationException("EntraIdOptions.TenantId is 'organizations': list the accepted directories in AllowedTenants.");
            foreach (var tenant in AllowedTenants)
            {
                if (!Guid.TryParse(tenant, out _))
                    throw new InvalidOperationException($"EntraIdOptions.AllowedTenants: '{tenant}' is not a directory (tenant) id.");
            }
        }
        else if (!Guid.TryParse(TenantId, out _))
        {
            throw new InvalidOperationException(
                "EntraIdOptions.TenantId must be the directory (tenant) id, or 'organizations' with AllowedTenants ('common' and 'consumers' are not supported).");
        }
    }

    /// <summary>Whether a directory may sign in.</summary>
    internal bool Allows(string tenant)
        => MultiTenant ? AllowedTenants.Contains(tenant) : string.Equals(tenant, TenantId, StringComparison.OrdinalIgnoreCase);
}
