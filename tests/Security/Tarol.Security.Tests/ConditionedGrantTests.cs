using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Security.Tests;

/// <summary>N-5: a grant with a condition on the change and its aggregate, in the role map (no handler class).</summary>
public sealed class ConditionedGrantTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ServiceProvider _provider;
    private readonly InMemoryAggregateStore _store;
    private readonly ChangePipeline _pipeline;
    private readonly IChangeAuthorization _authorization;

    public ConditionedGrantTests()
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>().Add<Artwork>())
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("seller").May<CloseAuction, Auction>(static (_, auction, user) => auction.Seller == user.FindFirst("sub")?.Value, "Auction.NotSeller");
                roles.Role("admin").May<CloseAuction>();
                roles.Authenticated().May<Read<Auction>, Auction>(static (_, auction, user) => auction.Seller == user.FindFirst("sub")?.Value, "Auction.NotYours");
            });
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _store = _provider.GetRequiredService<InMemoryAggregateStore>();
        _pipeline = _provider.GetRequiredService<ChangePipeline>();
        _authorization = _provider.GetRequiredService<IChangeAuthorization>();
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private static ClaimsPrincipal User(string subject, params string[] roles)
        => new(new ClaimsIdentity([new Claim("sub", subject), .. roles.Select(r => new Claim("role", r))], "test", "sub", "role"));

    private static OperationContext As(string subject) => OperationContext.Start(Actor.User(subject), Option.None, TimeProvider.System);

    private static ChangeContext Context(string subject) => new(As(subject), TimeProvider.System.GetUtcNow());

    private async Task<Auction> Seeded(string seller)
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
    public async Task The_condition_grants_when_it_holds()
        => (await Close(await Seeded("alice"), User("alice", "seller"))).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task When_it_does_not_hold_the_refusal_has_its_code()
        => Failure(await Close(await Seeded("alice"), User("bob", "seller"))).ShouldBe(Error.Forbidden("Auction.NotSeller"));

    [Fact]
    public async Task It_never_overrides_another_roles_grant()
        => (await Close(await Seeded("alice"), User("bob", "seller", "admin"))).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task A_caller_without_the_role_gets_the_plain_refusal()
        => Failure(await Close(await Seeded("alice"), User("bob", "bidder"))).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));

    [Fact]
    public async Task A_read_condition_grants_unrestricted_views_but_not_restricted_ones_nor_lists()
    {
        var auction = await Seeded("alice");
        var view = new ReadScope(typeof(object), Restricted: false);

        (await _authorization.Check(Read<Auction>.Instance, auction, Context("alice"), User("alice"), view, Ct)).IsSuccess.ShouldBeTrue();
        (await _authorization.Check(Read<Auction>.Instance, auction, Context("bob"), User("bob"), view, Ct)).ShouldBe(Error.Forbidden("Auction.NotYours"));
        (await _authorization.Check(Read<Auction>.Instance, auction, Context("alice"), User("alice"), view with { Restricted = true }, Ct))
            .ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
        (await _authorization.CheckList<Auction>(Context("alice"), User("alice"), Ct)).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
    }

    [Fact]
    public void A_conditioned_grant_counts_as_a_grant_for_the_startup_check()     // VA-3
    {
        _authorization.MayBeGranted(typeof(CloseAuction), null).ShouldBe(true);
        _authorization.MayBeGranted(typeof(WatchAuction), null).ShouldBe(false);
    }

    [Fact]
    public void A_grant_needs_a_condition_and_a_code()
    {
        var roles = new ChangeRoles();
        Should.Throw<ArgumentNullException>(() => roles.Role("seller").May<CloseAuction, Auction>(null!, "Auction.NotSeller"));
        Should.Throw<ArgumentException>(() => roles.Role("seller").May<CloseAuction, Auction>(static (_, _, _) => true, " "));
    }
}
