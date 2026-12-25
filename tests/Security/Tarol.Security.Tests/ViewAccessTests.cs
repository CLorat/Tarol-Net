using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;

namespace Tarol.Security.Tests;

public sealed record AuctionCard;

public sealed record AuctionAccounts;

/// <summary>Only on weekdays (a row rule for one view): denies the accounts view to everyone on a Sunday.</summary>
public sealed class AccountsOnWeekdays : ViewHandler<AuctionAccounts, Auction>
{
    protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, Auction aggregate)
    {
        if (requirement.Context.Now.DayOfWeek == DayOfWeek.Sunday)
            Deny(context, "Auction.AccountsClosed");
        return Task.CompletedTask;
    }
}

/// <summary>TN-43 (VA-2): grants and row rules per view.</summary>
public sealed class ViewAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Sunday = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Monday = Sunday.AddDays(1);

    private static ClaimsPrincipal User(string subject, params string[] roles)
        => new(new ClaimsIdentity([new Claim("sub", subject), .. roles.Select(r => new Claim("role", r))], "test", "sub", "role"));

    private static async Task<Result> Read(IChangeAuthorization authorization, ClaimsPrincipal user, Type view, bool restricted, DateTimeOffset now)
    {
        var auction = Auction.Create("alice", 100, now);
        var context = new ChangeContext(OperationContext.Start(Actor.User(user.FindFirst("sub")!.Value), Option.None, TimeProvider.System), now);
        return await authorization.Check(Read<Auction>.Instance, auction, context, user, new ReadScope(view, restricted), Ct);
    }

    [Fact]
    public async Task Read_grants_unrestricted_views_MayRead_one_view_and_a_view_rule_runs_for_its_view_only()
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore().AddSecurity(roles =>
        {
            roles.Role("reader").May<Read<Auction>>();
            roles.Role("accountant").MayRead<Auction, AuctionAccounts>();
        });
        services.AddSingleton<IAuthorizationHandler, AccountsOnWeekdays>();
        await using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();
        var reader = User("rita", "reader");
        var accountant = User("anna", "accountant");

        (await Read(authorization, reader, typeof(AuctionCard), restricted: false, Monday)).IsSuccess.ShouldBeTrue();
        (await Read(authorization, reader, typeof(AuctionAccounts), restricted: true, Monday)).IsSuccess.ShouldBeFalse();
        (await Read(authorization, accountant, typeof(AuctionAccounts), restricted: true, Monday)).IsSuccess.ShouldBeTrue();
        (await Read(authorization, accountant, typeof(AuctionCard), restricted: false, Monday)).IsSuccess.ShouldBeFalse();
        var sunday = await Read(authorization, accountant, typeof(AuctionAccounts), restricted: true, Sunday);
        sunday.TryGetValue(out Violation? closed).ShouldBeTrue();
        closed.ShouldBe(Error.Forbidden("Auction.AccountsClosed"));
        (await Read(authorization, reader, typeof(AuctionCard), restricted: false, Sunday)).IsSuccess.ShouldBeTrue();   // another view
    }

    /// <summary>The ownership grant of rest.md §3: the seller may read their own auction without a role; <c>nightly</c> refuses.</summary>
    private sealed class ReadOwn : ChangeHandler<Read<Auction>, Auction>
    {
        protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, Read<Auction> change, Auction aggregate)
        {
            if (context.User.FindFirst("sub")?.Value == "nightly")
                Deny(context, "Auction.Night");
            else if (context.User.FindFirst("sub")?.Value == aggregate.Seller)
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    /// <summary>The same grant, for the accounts view by name.</summary>
    private sealed class OwnAccounts : ViewHandler<AuctionAccounts, Auction>
    {
        protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, Auction aggregate)
        {
            if (context.User.FindFirst("sub")?.Value == aggregate.Seller)
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider Accounts(params IAuthorizationHandler[] rules)
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore()
            .AddSecurity(roles => roles.Role("accountant").MayRead<Auction, AuctionAccounts>());
        foreach (var rule in rules)
            services.AddSingleton(rule);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_rule_that_grants_every_read_does_not_grant_a_restricted_view()
    {
        await using var provider = Accounts(new ReadOwn());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        (await Read(authorization, User("alice"), typeof(AuctionCard), restricted: false, Monday)).IsSuccess.ShouldBeTrue();      // the ownership grant
        (await Read(authorization, User("alice"), typeof(AuctionAccounts), restricted: true, Monday)).ShouldBe(Result.Failure(Error.Forbidden("Auth.Forbidden")));
        (await Read(authorization, User("alice", "accountant"), typeof(AuctionAccounts), restricted: true, Monday)).IsSuccess.ShouldBeTrue();
        // its denial still counts, also over MayRead
        (await Read(authorization, User("nightly", "accountant"), typeof(AuctionAccounts), restricted: true, Monday)).ShouldBe(Result.Failure(Error.Forbidden("Auction.Night")));
    }

    [Fact]
    public async Task A_rule_for_the_restricted_view_itself_may_grant_it()
    {
        await using var provider = Accounts(new OwnAccounts());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        (await Read(authorization, User("alice"), typeof(AuctionAccounts), restricted: true, Monday)).IsSuccess.ShouldBeTrue();
        (await Read(authorization, User("bob"), typeof(AuctionAccounts), restricted: true, Monday)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_rule_of_every_read_does_not_cover_a_restricted_view_for_the_startup_check()
    {
        await using var provider = Accounts(new ReadOwn());
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGranted(typeof(Read<Auction>), new ReadScope(typeof(AuctionCard), false)).ShouldBe(true);
        authorization.MayBeGranted(typeof(Read<Auction>), new ReadScope(typeof(AuctionCard), true)).ShouldBe(false);
    }
}

/// <summary>TN-43 (VA-3): whether anything could grant an intent, asked once per endpoint at startup.</summary>
public sealed class GrantCoverageTests
{
    [Fact]
    public async Task The_role_map_and_the_row_rules_cover_intents_and_nothing_else_does()
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore().AddSecurity(roles =>
        {
            roles.Role("seller").May<CreateAuction>();
            roles.Role("accountant").MayRead<Auction, AuctionAccounts>();
            roles.Authenticated().May<WatchAuction>();
        });
        services.AddSingleton<IAuthorizationHandler, CloseAuctionRule>();
        services.AddSingleton<IAuthorizationHandler, AccountsOnWeekdays>();
        await using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.MayBeGranted(typeof(CreateAuction), null).ShouldBe(true);           // a role
        authorization.MayBeGranted(typeof(WatchAuction), null).ShouldBe(true);            // authenticated
        authorization.MayBeGranted(typeof(CloseAuction), null).ShouldBe(true);            // a row rule
        authorization.MayBeGranted(typeof(TouchAuction), null).ShouldBe(false);           // nobody
        authorization.MayBeGranted(typeof(Read<Auction>), new ReadScope(typeof(AuctionAccounts), true)).ShouldBe(true);
        authorization.MayBeGranted(typeof(Read<Auction>), new ReadScope(typeof(AuctionCard), false)).ShouldBe(false);   // no Read<Auction>
        authorization.MayBeGranted(typeof(Read<Auction>), new ReadScope(typeof(AuctionCard), true)).ShouldBe(false);
    }

    private sealed class EveryRead : ChangeHandler<Read<Auction>, Auction>
    {
        protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, Read<Auction> change, Auction aggregate) => Task.CompletedTask;
    }

    private sealed class Everything : ChangeHandler<object, Auction>
    {
        protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, object change, Auction aggregate) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_rules_of_a_read_are_those_of_every_read_or_those_of_one_view()
    {
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore().AddSecurity(_ => { });
        foreach (var rule in new IAuthorizationHandler[] { new CloseAuctionRule(), new AccountsOnWeekdays(), new EveryRead(), new Everything() })
            services.AddSingleton(rule);
        await using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();

        authorization.ReadRules(typeof(Read<Auction>), null).ShouldBe([typeof(EveryRead), typeof(Everything)]);
        authorization.ReadRules(typeof(Read<Auction>), typeof(AuctionAccounts)).ShouldBe([typeof(AccountsOnWeekdays)]);
        authorization.ReadRules(typeof(Read<Auction>), typeof(AuctionCard)).ShouldBeEmpty();
        authorization.ReadRules(typeof(Read<AuctionCard>), null).ShouldBeEmpty();                  // another aggregate's reads
        authorization.ReadRules(typeof(Read<AuctionCard>), typeof(AuctionAccounts)).ShouldBeEmpty();
        authorization.ReadRules(null, typeof(AuctionAccounts)).ShouldBe([typeof(AccountsOnWeekdays)]);         // whatever the aggregate
    }

    [Fact]
    public void An_authorization_without_the_role_map_cannot_tell()
        => new ChangeAuthorization(new ServiceCollection().AddAuthorizationCore().AddLogging().BuildServiceProvider().GetRequiredService<IAuthorizationService>())
            .MayBeGranted(typeof(TouchAuction), null).ShouldBeNull();
}

/// <summary>TN-59 (VA-4): denials and sensitive reads reach the access observers; an observer never changes the answer.</summary>
public sealed class AccessObserverTests
{
    private sealed class Recorder : IAccessObserver
    {
        public List<AccessRecord> Seen { get; } = [];

        public ValueTask Observed(AccessRecord access, CancellationToken cancellationToken)
        {
            Seen.Add(access);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Broken : IAccessObserver
    {
        public ValueTask Observed(AccessRecord access, CancellationToken cancellationToken) => throw new InvalidOperationException("disk full");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static ClaimsPrincipal User(string subject, params string[] roles)
        => new(new ClaimsIdentity([new Claim("sub", subject), .. roles.Select(r => new Claim("role", r))], "test", "sub", "role"));

    private static ChangeContext Context(ClaimsPrincipal user) => new(OperationContext.Start(Actor.User(user.FindFirst("sub")!.Value), Option.None, TimeProvider.System), Now);

    [Fact]
    public async Task Denials_and_granted_sensitive_reads_are_observed_other_grants_are_not()
    {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore().AddSecurity(roles => roles.Role("reader").May<Read<Auction>>());
        services.AddSingleton<IAccessObserver, Broken>();
        services.AddSingleton<IAccessObserver>(recorder);
        await using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IChangeAuthorization>();
        var auction = Auction.Create("alice", 100, Now);
        var reader = User("rita", "reader");
        var stranger = User("sam");
        var sensitive = new ReadScope(typeof(AuctionAccounts), false) { Sensitive = true };

        (await authorization.Check(Read<Auction>.Instance, auction, Context(reader), reader, new ReadScope(typeof(AuctionCard), false), Ct)).IsSuccess.ShouldBeTrue();
        (await authorization.Check(Read<Auction>.Instance, auction, Context(reader), reader, sensitive, Ct)).IsSuccess.ShouldBeTrue();
        (await authorization.Check(Read<Auction>.Instance, auction, Context(stranger), stranger, sensitive, Ct)).IsSuccess.ShouldBeFalse();
        (await authorization.CheckList<Auction>(Context(stranger), stranger, new ReadScope(typeof(AuctionCard), false), Ct)).IsSuccess.ShouldBeFalse();
        (await authorization.Check(new CloseAuction(auction.Id), auction, Context(stranger), stranger, Ct)).IsSuccess.ShouldBeFalse();

        recorder.Seen.Select(a => (a.Decision, a.Intent, a.View, a.Code, a.Actor.Id)).ShouldBe([
            (AccessDecision.Allowed, "Read<Auction>", "AuctionAccounts", null, "rita"),
            (AccessDecision.Denied, "Read<Auction>", "AuctionAccounts", "Auth.Forbidden", "sam"),
            (AccessDecision.Denied, "List<Auction>", "AuctionCard", "Auth.Forbidden", "sam"),
            (AccessDecision.Denied, "CloseAuction", null, "Auth.Forbidden", "sam"),
        ]);
        recorder.Seen[0].Id.ShouldBe(auction.Id.Value);
        recorder.Seen[2].Id.ShouldBeNull();
        recorder.Seen.ShouldAllBe(a => a.At == Now && a.Aggregate == "Auction");
    }
}
