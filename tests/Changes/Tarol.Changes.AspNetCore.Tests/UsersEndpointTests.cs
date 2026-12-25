using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.StronglyTypedId;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>The users directory (S-15): names recorded from the claims once per user, GET /users per tenant, the OpenAPI document.</summary>
public sealed class UsersEndpointTests
{
    private static Action<System.Net.Http.Headers.HttpRequestHeaders> Named(string? name = null, string? preferred = null) => h =>
    {
        if (name is not null)
            h.Add("X-Name", name);
        if (preferred is not null)
            h.Add("X-Preferred", preferred);
    };

    private static (string Id, string Name)[] Items(Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Body);
        return [.. JsonElement.Parse(answer.Body).GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("id").GetString()!, i.GetProperty("name").GetString()!))];
    }

    [Fact]
    public async Task Users_answers_the_names_from_the_claims_in_the_order_asked_within_the_tenant()
    {
        await using var app = await Start(users: _ => { });

        (await app.Get("/me", Alice, Named("Alice Example", "alice.e"))).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", Bob, Named(preferred: "bob.b"))).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", Rita)).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", Carol, Named("Carol of B"))).Status.ShouldBe(HttpStatusCode.OK);

        Items(await app.Get("/users?id=rita&id=nobody&id=alice&id=bob&id=alice&id=carol", Alice))
            .ShouldBe([("alice", "Alice Example"), ("bob", "bob.b")]);  // rita has no name claim; unknown ids and other tenants' users left out
        Items(await app.Get("/users?id=carol&id=alice", Carol)).ShouldBe([("carol", "Carol of B")]);
        Items(await app.Get("/users", Alice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_user_is_written_once_per_process_and_again_when_the_name_changes()
    {
        var store = new Counting();
        await using var app = await Start(users: _ => { }, store: t =>
        {
            t.UseInMemoryStore();
            t.Services.AddSingleton<IUserNames>(store);
        });

        for (var i = 0; i < 3; i++)
            (await app.Get("/me", Alice, Named("Alice"))).Status.ShouldBe(HttpStatusCode.OK);
        store.Writes.ShouldBe(1);
        (await app.Get("/me", Alice, Named("Alice Renamed"))).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", new Caller("billing-sa", TenantA, Client: "billing-sa"), Named("A service"))).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);

        store.Writes.ShouldBe(2);                                                             // services and anonymous callers are not users
        Items(await app.Get("/users?id=alice", Bob)).ShouldBe([("alice", "Alice Renamed")]);
    }

    [Fact]
    public async Task A_failed_write_never_fails_the_request_and_waits_before_it_is_tried_again()
    {
        var store = new Counting { Fail = true };
        await using var app = await Start(users: o => o.RetryAfter = TimeSpan.FromHours(1), store: t =>
        {
            t.UseInMemoryStore();
            t.Services.AddSingleton<IUserNames>(store);
        });

        (await app.Get("/me", Alice, Named("Alice"))).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get("/me", Alice, Named("Alice"))).Status.ShouldBe(HttpStatusCode.OK);

        store.Attempts.ShouldBe(1);
        store.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task Users_refuses_anonymous_callers_too_many_ids_and_malformed_ones()
    {
        await using var app = await Start(users: _ => { });
        var many = string.Join('&', Enumerable.Range(0, UsersEndpoint.MaxIds + 1).Select(i => "id=u" + i));

        (await app.Get("/users?id=alice", Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        var tooMany = await app.Get("/users?" + many, Alice);
        var empty = await app.Get("/users?id=", Alice);
        var tooLong = await app.Get("/users?id=" + new string('x', UserNames.MaxIdLength + 1), Alice);

        tooMany.Status.ShouldBe(HttpStatusCode.BadRequest);
        tooMany.Body.ShouldContain("\"Length\"");
        empty.Status.ShouldBe(HttpStatusCode.BadRequest);
        tooLong.Status.ShouldBe(HttpStatusCode.BadRequest);
        Items(await app.Get("/users?" + string.Join('&', Enumerable.Range(0, UsersEndpoint.MaxIds).Select(i => "id=u" + i)), Alice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_openapi_document_types_users_as_an_identity_read()
    {
        await using var app = await Start(users: _ => { });

        var get = JsonElement.Parse((await app.Get("/openapi/v1.json", Nobody)).Body).GetProperty("paths").GetProperty("/users").GetProperty("get");

        get.GetProperty("operationId").GetString().ShouldBe("TarolUsers");
        get.GetProperty("x-tarol-kind").GetString().ShouldBe("me");
        var id = get.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "id");
        id.GetProperty("in").GetString().ShouldBe("query");
        id.GetProperty("schema").GetProperty("type").GetString().ShouldBe("array");
        id.GetProperty("schema").GetProperty("maxItems").GetInt32().ShouldBe(UsersEndpoint.MaxIds);
        var schema = get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["items"]);
        schema.GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("required").EnumerateArray().Select(r => r.GetString())
            .ShouldBe(["id", "name"], ignoreOrder: true);
        get.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldBe(["200", "400", "401", "403"], ignoreOrder: true);
    }

    [Fact]
    public async Task MapTarolUsers_and_UseTarolUserNames_fail_at_startup_without_AddUserNames()
    {
        await using var app = await Start();

        Should.Throw<InvalidOperationException>(() => app.App.MapTarolUsers()).Message.ShouldContain("AddUserNames");
        Should.Throw<InvalidOperationException>(() => app.App.UseTarolUserNames()).Message.ShouldContain("AddUserNames");
    }

    private sealed class Counting : IUserNames
    {
        private readonly InMemoryUserNames _names = new();
        private int _attempts;
        private int _writes;

        public bool Fail { get; init; }

        public int Attempts => _attempts;

        public int Writes => _writes;

        public async ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            if (Fail)
                throw new InvalidOperationException("the database is down");
            await _names.Record(tenant, id, name, cancellationToken);
            Interlocked.Increment(ref _writes);
        }

        public ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
            => _names.Find(tenant, ids, cancellationToken);

        public ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken) => _names.Forget(tenant, id, cancellationToken);
    }
}
