using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Security.Tests;

/// <summary>N-16: a grant on the aggregates a caller is related to, through one relation service.</summary>
public sealed class RelationGrantTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ServiceProvider _provider;
    private readonly InMemoryAggregateStore _store;
    private readonly ChangePipeline _pipeline;
    private readonly IChangeAuthorization _authorization;
    private readonly Assigned _assigned = new();

    public RelationGrantTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_assigned);
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>().Add<Artwork>())
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("assistant").MayRelated<CloseAuction, Auction, Assigned>(static (_, auction) => auction.Id.Value, "Auction.NotAssigned");
                roles.Role("seller").May<CloseAuction, Auction>(static (_, auction, user) => auction.Seller == user.FindFirst("sub")?.Value, "Auction.NotSeller");
                roles.Role("admin").May<CloseAuction>();
                roles.Authenticated().MayRelated<Read<Auction>, Auction, Assigned>(static (_, auction) => auction.Id.Value, "Auction.NotYours");
            });
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _store = _provider.GetRequiredService<InMemoryAggregateStore>();
        _pipeline = _provider.GetRequiredService<ChangePipeline>();
        _authorization = _provider.GetRequiredService<IChangeAuthorization>();
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private sealed class Assigned : IRelation
    {
        public Dictionary<string, HashSet<Guid>> To { get; } = new(StringComparer.Ordinal);

        public ValueTask<IReadOnlySet<Guid>> Related(ClaimsPrincipal user, OperationContext operation, CancellationToken cancellationToken)
        {
            IReadOnlySet<Guid> related = To.TryGetValue(user.FindFirst("sub")!.Value, out var set) ? set : new HashSet<Guid>();
            return ValueTask.FromResult(related);
        }
    }

    private static ClaimsPrincipal User(string subject, params string[] roles)
        => new(new ClaimsIdentity([new Claim("sub", subject), .. roles.Select(r => new Claim("role", r))], "test", "sub", "role"));

    private static OperationContext As(string subject) => OperationContext.Start(Actor.User(subject), Option.None, TimeProvider.System);

    private static ChangeContext Context(string subject) => new(As(subject), TimeProvider.System.GetUtcNow());

    private async Task<Auction> Seeded(string seller = "alice")
    {
        var auction = Auction.Create(seller, 100, TimeProvider.System.GetUtcNow());
        (await _store.Append(auction, 0, As(seller), Option.None, Ct)).IsSuccess.ShouldBeTrue();
        return auction;
    }

    private async Task<Result<ChangeOutcome>> Close(Auction auction, ClaimsPrincipal user)
        => await _pipeline.Run(new CloseAuction(auction.Id), As(user.FindFirst("sub")!.Value), new ChangeOptions(Principal: user), Ct);

    private static Violation Failure(Result<ChangeOutcome> result)
        => result.TryGetValue(out Violation? violation) ? violation : throw new InvalidOperationException($"Expected a failure, got {result}.");

    [Fact]
    public async Task The_relation_grants_on_a_related_aggregate()
    {
        var auction = await Seeded();
        _assigned.To["anna"] = [auction.Id.Value];

        (await Close(auction, User("anna", "assistant"))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task On_another_aggregate_the_refusal_has_its_code()
    {
        var auction = await Seeded();
        _assigned.To["anna"] = [Guid.NewGuid()];

        Failure(await Close(auction, User("anna", "assistant"))).ShouldBe(Error.Forbidden("Auction.NotAssigned"));
        Failure(await Close(auction, User("ann", "assistant"))).ShouldBe(Error.Forbidden("Auction.NotAssigned"));   // related to nothing
    }

    [Fact]
    public async Task It_never_overrides_another_grant_and_a_condition_grants_without_the_relation()
    {
        var auction = await Seeded();

        (await Close(auction, User("bob", "assistant", "admin"))).IsSuccess.ShouldBeTrue();
        (await Close(await Seeded(), User("alice", "assistant", "seller"))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task When_a_condition_and_a_relation_both_fail_the_condition_code_comes_first()
    {
        var auction = await Seeded();

        Failure(await Close(auction, User("bob", "seller", "assistant"))).ShouldBe(Error.Forbidden("Auction.NotSeller"));
    }

    [Fact]
    public async Task A_caller_without_the_role_gets_the_plain_refusal_and_the_relation_is_not_asked()
    {
        var auction = await Seeded();
        _assigned.To["anna"] = [auction.Id.Value];

        Failure(await Close(auction, User("anna", "bidder"))).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
    }

    [Fact]
    public async Task A_read_relation_grants_unrestricted_views_but_not_restricted_ones_nor_lists()
    {
        var auction = await Seeded();
        _assigned.To["anna"] = [auction.Id.Value];
        var view = new ReadScope(typeof(object), Restricted: false);

        (await _authorization.Check(Read<Auction>.Instance, auction, Context("anna"), User("anna"), view, Ct)).IsSuccess.ShouldBeTrue();
        (await _authorization.Check(Read<Auction>.Instance, auction, Context("bob"), User("bob"), view, Ct)).ShouldBe(Error.Forbidden("Auction.NotYours"));
        (await _authorization.Check(Read<Auction>.Instance, auction, Context("anna"), User("anna"), view with { Restricted = true }, Ct))
            .ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
        (await _authorization.CheckList<Auction>(Context("anna"), User("anna"), Ct)).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
    }

    [Fact]
    public void A_relation_grant_counts_as_a_grant_for_the_startup_check()     // VA-3
    {
        _authorization.MayBeGranted(typeof(CloseAuction), null).ShouldBe(true);
        _authorization.MayBeGranted(typeof(WatchAuction), null).ShouldBe(false);
    }

    [Fact]
    public void A_grant_needs_a_key_and_a_code()
    {
        var roles = new ChangeRoles();
        Should.Throw<ArgumentNullException>(() => roles.Role("assistant").MayRelated<CloseAuction, Auction, Assigned>(null!, "Auction.NotAssigned"));
        Should.Throw<ArgumentException>(() => roles.Role("assistant").MayRelated<CloseAuction, Auction, Assigned>(static (_, a) => a.Id.Value, " "));
    }
}
