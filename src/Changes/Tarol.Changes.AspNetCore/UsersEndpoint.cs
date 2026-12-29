using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Changes.AspNetCore;

/// <summary><c>GET /users</c> (S-15, opt-in): the display names of user ids, so a UI shows a person's name where an event recorded their id.</summary>
public static class UsersEndpoint
{
    /// <summary>The most ids one request may ask for (100).</summary>
    public const int MaxIds = 100;

    /// <summary>
    /// Maps <c>GET {pattern}?id=a&amp;id=b</c> for authenticated callers: <c>{ "items": [ { "id", "name" } ] }</c>, in the order
    /// asked (each id once), with the names the users directory (<see cref="UserNamesTarolBuilderExtensions.AddUserNames"/>)
    /// knows in the caller's tenant; unknown ids are left out. 400 for more than <see cref="MaxIds"/> ids or an empty or
    /// too long one or one with U+0000, 401 anonymously. A caller of <see cref="UserNameOptions.ProfilePolicy"/> also gets <c>userName</c>, <c>email</c>,
    /// <c>firstName</c> and <c>lastName</c>, where known. The OpenAPI document names it <c>TarolUsers</c> (<c>x-tarol-kind: me</c>, Tarol's identity reads).
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route (default <c>/users</c>).</param>
    /// <returns>The endpoint's builder.</returns>
    /// <exception cref="InvalidOperationException"><c>AddUserNames</c> was not called.</exception>
    public static IEndpointConventionBuilder MapTarolUsers(this IEndpointRouteBuilder endpoints, string pattern = "/users")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (endpoints.ServiceProvider.GetService<UserNameRecorder>() is null)
            throw new InvalidOperationException("MapTarolUsers needs AddUserNames() on the Tarol builder.");
        var builder = endpoints.MapGet(pattern, Users).WithName("TarolUsers").WithMetadata(
            ((RequestDelegate)Users).Method,                                    // OpenAPI describes endpoints that carry a MethodInfo
            new ProducesResponseTypeMetadata(StatusCodes.Status200OK),
            new TarolEndpointMetadata("me", typeof(UsersEndpoint), [], [], null,
            [
                new("id", "string", [], "The user ids (each an Actor.User id, the identity provider's subject)") { Multiple = true, MaxItems = MaxIds },
            ])
            { Errors = [ChangeEndpoints.TenantCode, ChangeEndpoints.SubjectCode, "Auth.Required"] });
        builder.RequireAuthorization();
        return builder;
    }

    private static async Task Users(HttpContext http)
    {
        var entries = ChangeEndpoints.Of(http);
        CacheHeaders.Apply(http);
        var (context, _, refused) = entries.Edge(http);
        if (refused is not null)
        {
            await entries.Problem(http, refused).ConfigureAwait(false);
            return;
        }
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await entries.Problem(http, Error.Unauthorized("Auth.Required")).ConfigureAwait(false);
            return;
        }
        var asked = http.Request.Query["id"];
        if (asked.Count > MaxIds)
        {
            await entries.Problem(http, Invalid.Field("id", "Length", $"At most {MaxIds} ids.")).ConfigureAwait(false);
            return;
        }
        var ids = new List<string>(asked.Count);
        foreach (var id in asked)
        {
            if (string.IsNullOrEmpty(id) || id.Length > UserNames.MaxIdLength || id.Contains('\0', StringComparison.Ordinal))      // PostgreSQL refuses U+0000 (22021)
            {
                await entries.Problem(http, Invalid.Field("id", "Format", $"A user id of 1 to {UserNames.MaxIdLength} characters, none of them U+0000.")).ConfigureAwait(false);
                return;
            }
            if (!ids.Contains(id, StringComparer.Ordinal))
                ids.Add(id);
        }
        var store = http.RequestServices.GetRequiredService<UserNameRecorder>().Store;
        var found = ids.Count == 0 ? [] : await store.Profiles(context.Tenant, ids, http.RequestAborted).ConfigureAwait(false);
        var byId = new Dictionary<string, UserProfile>(StringComparer.Ordinal);
        foreach (var user in found)
            byId[user.Id] = user;
        var whole = byId.Count > 0 && http.RequestServices.GetRequiredService<UserNameOptions>().ProfilePolicy is { } policy
            && (await http.RequestServices.GetRequiredService<IAuthorizationService>().AuthorizeAsync(http.User, policy).ConfigureAwait(false)).Succeeded;
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var id in ids)
            {
                if (!byId.TryGetValue(id, out var user))
                    continue;
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteString("name", user.Name);
                if (whole)
                {
                    Write(writer, "userName", user.UserName);
                    Write(writer, "email", user.Email);
                    Write(writer, "firstName", user.FirstName);
                    Write(writer, "lastName", user.LastName);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/json";
        await http.Response.Body.WriteAsync(buffer.WrittenMemory, http.RequestAborted).ConfigureAwait(false);

        static void Write(Utf8JsonWriter writer, string name, string? value)
        {
            if (value is not null)
                writer.WriteString(name, value);
        }
    }
}
