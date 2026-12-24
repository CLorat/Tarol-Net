using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;

namespace Tarol.Security.Tests;

/// <summary>Whether anything could grant an entry to a caller, asked before its input is read (Workbook WS-26).</summary>
public sealed class EntryGrantTests
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static ClaimsPrincipal User(string subject, params string[] roles)
        => new(new ClaimsIdentity([new Claim("sub", subject), .. roles.Select(r => new Claim("role", r))], "test", "sub", "role"));

    private static ServiceProvider Services(Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>().Add<Artwork>())
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("seller").May<CreateAuction>();
                roles.Role("curator").May<TouchAuction, Auction>(static (_, auction, user) => auction.Seller == user.FindFirst("sub")?.Value, "Auction.NotSeller");
                roles.Role("assistant").MayRelated<TouchAuction, Auction, Nothing>(static (_, auction) => auction.Id.Value, "Auction.NotAssigned");
                roles.Authenticated().May<WatchAuction>();
            });
        services.AddSingleton<Nothing>();
        services.AddSingleton<IAuthorizationHandler, CloseAuctionRule>();
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_grant_of_the_callers_roles_may_grant_it_another_roles_does_not()
    {
        await using var provider = Services();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGrantedTo(typeof(CreateAuction), User("alice", "seller")).ShouldBe(true);
        authorization.MayBeGrantedTo(typeof(CreateAuction), User("bob", "curator")).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(CreateAuction), Anonymous).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(WatchAuction), User("zoe")).ShouldBe(true);          // authenticated
        authorization.MayBeGrantedTo(typeof(WatchAuction), Anonymous).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(AuctionArtwork), User("alice", "seller")).ShouldBe(false);   // granted to nobody
    }

    [Fact]
    public async Task A_condition_a_relation_or_a_row_rule_may_still_grant_it_on_the_aggregate()
    {
        await using var provider = Services();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGrantedTo(typeof(TouchAuction), User("cora", "curator")).ShouldBe(true);      // N-5: judged on the loaded auction
        authorization.MayBeGrantedTo(typeof(TouchAuction), User("ann", "assistant")).ShouldBe(true);     // N-16
        authorization.MayBeGrantedTo(typeof(TouchAuction), User("alice", "seller")).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(CloseAuction), User("zoe")).ShouldBe(true);                  // CloseAuctionRule may succeed for anyone
        authorization.MayBeGrantedTo(typeof(CloseAuction), Anonymous).ShouldBe(true);
    }

    [Fact]
    public async Task It_cannot_tell_with_a_handler_of_the_applications_own_or_without_the_role_map()
    {
        await using var provider = Services(static services => services.AddSingleton<IAuthorizationHandler, OwnHandler>());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBeNull();
        (await authorization.CheckEntry(typeof(CreateAuction), Context("zoe"), User("zoe"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        new ChangeAuthorization(provider.GetRequiredService<IAuthorizationService>()).MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBeNull();
        IChangeAuthorization unknown = new Unknown();
        unknown.MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBeNull();
        (await unknown.CheckEntry(typeof(CreateAuction), Context("zoe"), User("zoe"), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_row_rule_over_a_base_type_of_the_input_may_grant_it()
    {
        // ChangeHandler runs for every change that is a TChange, so a rule over a base type or an interface covers the input
        await using var provider = Services(static services => services.AddSingleton<IAuthorizationHandler, EveryChangeRule>());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBe(true);
        authorization.MayBeGrantedTo(typeof(AuctionArtwork), User("zoe")).ShouldBe(true);
    }

    [Fact]
    public async Task It_cannot_tell_with_a_handler_that_sees_every_requirement()
    {
        // a class that implements IAuthorizationHandler itself, and a handler of a type the change requirement is assignable to
        foreach (var handler in new IAuthorizationHandler[] { new DirectHandler(), new AnyRequirementHandler() })
        {
            await using var provider = Services(services => services.AddSingleton(handler));
            provider.GetRequiredService<IChangeAuthorization>().MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBeNull(handler.GetType().Name);
        }
    }

    [Fact]
    public async Task A_handler_of_another_requirement_does_not_stop_it_telling()
    {
        await using var provider = Services(static services => services.AddSingleton<IAuthorizationHandler, OtherHandler>());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGrantedTo(typeof(CreateAuction), User("zoe")).ShouldBe(false);
        authorization.MayBeGrantedTo(typeof(CreateAuction), User("alice", "seller")).ShouldBe(true);
    }

    [Fact]
    public async Task The_refusal_is_401_or_403_and_reported_without_an_aggregate()
    {
        var recorder = new Recorder();
        await using var provider = Services(services => services.AddSingleton<IAccessObserver>(recorder));
        var authorization = provider.GetRequiredService<IChangeAuthorization>();
        var ct = TestContext.Current.CancellationToken;

        (await authorization.CheckEntry(typeof(CreateAuction), Context("alice"), User("alice", "seller"), ct)).IsSuccess.ShouldBeTrue();
        recorder.Seen.ShouldBeEmpty();
        (await authorization.CheckEntry(typeof(CreateAuction), Context("zoe"), User("zoe"), ct)).ShouldBe(Result.Failure(Error.Forbidden(ChangeAuthorization.ForbiddenCode)));
        (await authorization.CheckEntry(typeof(CreateAuction), Context("x"), Anonymous, ct)).ShouldBe(Result.Failure(Error.Unauthorized(ChangeAuthorization.RequiredCode)));
        recorder.Seen.Select(static seen => (seen.Intent, seen.Aggregate, seen.Id, seen.Decision, seen.Code)).ShouldBe(
        [
            ("CreateAuction", "", null, AccessDecision.Denied, ChangeAuthorization.ForbiddenCode),
            ("CreateAuction", "", null, AccessDecision.Denied, ChangeAuthorization.RequiredCode),
        ]);
    }

    private static ChangeContext Context(string subject)
        => new(OperationContext.Start(Actor.User(subject), Option.None, TimeProvider.System), TimeProvider.System.GetUtcNow());

    private sealed class Nothing : IRelation
    {
        public ValueTask<IReadOnlySet<Guid>> Related(ClaimsPrincipal user, OperationContext operation, CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
    }

    private sealed class OwnHandler : AuthorizationHandler<ChangeRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ChangeRequirement requirement) => Task.CompletedTask;
    }

    private sealed class EveryChangeRule : ChangeHandler<object, Auction>
    {
        protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, object change, Auction aggregate) => Task.CompletedTask;
    }

    private sealed class DirectHandler : IAuthorizationHandler
    {
        public Task HandleAsync(AuthorizationHandlerContext context) => Task.CompletedTask;
    }

    private sealed class AnyRequirementHandler : AuthorizationHandler<IAuthorizationRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, IAuthorizationRequirement requirement) => Task.CompletedTask;
    }

    private sealed class OtherRequirement : IAuthorizationRequirement;

    private sealed class OtherHandler : AuthorizationHandler<OtherRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, OtherRequirement requirement) => Task.CompletedTask;
    }

    private sealed class Unknown : IChangeAuthorization
    {
        public ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
            where T : Tarol.Primitives.AggregateRoot<T>, Tarol.Primitives.IAggregateRoot<T>
            => ValueTask.FromResult(Result.Success());
    }

    private sealed class Recorder : IAccessObserver
    {
        public List<AccessRecord> Seen { get; } = [];

        public ValueTask Observed(AccessRecord access, CancellationToken cancellationToken)
        {
            Seen.Add(access);
            return ValueTask.CompletedTask;
        }
    }
}
