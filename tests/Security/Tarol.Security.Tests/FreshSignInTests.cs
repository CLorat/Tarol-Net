using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Security.Tests;

/// <summary>TM-3: a change that needs a sign-in just now, with a second factor or without.</summary>
public sealed class FreshSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);

    private static ClaimsPrincipal User(TimeSpan? age, string[]? amr = null, string role = "seller")
    {
        Claim[] time = age is { } a ? [new Claim("auth_time", (Now - a).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))] : [];
        return new(new ClaimsIdentity([new Claim("sub", "alice"), new Claim("role", role), .. time, .. (amr ?? []).Select(v => new Claim("amr", v))], "test", "sub", "role"));
    }

    private static async Task<Violation?> Close(Action<ChangeRoles> rule, ClaimsPrincipal? user)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new Fixed());
        services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>().Add<Artwork>()).UseInMemoryStore().AddSecurity(roles =>
        {
            roles.Role("seller").May<CloseAuction>();
            rule(roles);
        });
        await using var provider = services.BuildServiceProvider();
        var alice = OperationContext.Start(Actor.User("alice"), Option.None, provider.GetRequiredService<TimeProvider>());
        var auction = Auction.Create("alice", 100, Now);
        (await provider.GetRequiredService<InMemoryAggregateStore>().Append(auction, 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var result = await provider.GetRequiredService<ChangePipeline>().Run(new CloseAuction(auction.Id), alice, new ChangeOptions(Principal: user), Ct);
        return result.TryGetValue(out Violation? violation) ? violation : null;
    }

    private static void FiveMinutes(ChangeRoles roles) => roles.FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5));

    private static void WithSecondFactor(ChangeRoles roles) => roles.FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), secondFactor: true);

    private static string? Code(Violation? violation) => (violation as Error)?.Code;

    [Theory]
    [InlineData(0, null)]
    [InlineData(300, null)]
    [InlineData(301, SignInAgain.RequiredCode)]
    [InlineData(-300, null)]                                       // the provider's clock runs ahead
    [InlineData(-301, SignInAgain.RequiredCode)]
    public async Task The_sign_in_is_at_most_that_old(int seconds, string? code)
        => Code(await Close(FiveMinutes, User(TimeSpan.FromSeconds(seconds)))).ShouldBe(code);

    [Theory]
    [InlineData(null, SignInAgain.SecondFactorCode)]
    [InlineData("pwd", SignInAgain.SecondFactorCode)]
    [InlineData("hwk", SignInAgain.SecondFactorCode)]              // not by default
    [InlineData("pwd otp", null)]
    [InlineData("pwd mfa", null)]
    public async Task A_second_factor_is_asked_of_amr(string? amr, string? code)
        => Code(await Close(WithSecondFactor, User(TimeSpan.Zero, amr?.Split(' ')))).ShouldBe(code);

    [Fact]
    public async Task An_old_sign_in_with_a_second_factor_is_still_old()
        => Code(await Close(WithSecondFactor, User(TimeSpan.FromHours(1), ["mfa"]))).ShouldBe(SignInAgain.RequiredCode);

    [Theory]
    [InlineData("hwk", null)]
    [InlineData("pwd mfa", null)]
    [InlineData("pwd otp", SignInAgain.SecondFactorCode)]          // the application's default does not count here
    [InlineData(null, SignInAgain.SecondFactorCode)]
    public async Task A_change_names_the_factors_it_accepts(string? amr, string? code)
        => Code(await Close(static roles => roles.FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), "hwk", "mfa"), User(TimeSpan.Zero, amr?.Split(' ')))).ShouldBe(code);

    [Fact]
    public async Task Factors_said_twice_are_those_of_both()
    {
        static void Both(ChangeRoles roles) => roles.FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), "hwk", "mfa").FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), "mfa", "otp");
        (await Close(Both, User(TimeSpan.Zero, ["mfa"]))).ShouldBeNull();
        Code(await Close(Both, User(TimeSpan.Zero, ["hwk"]))).ShouldBe(SignInAgain.SecondFactorCode);
        Should.Throw<InvalidOperationException>(() => new ChangeRoles().FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), "hwk").FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), "otp"));
        Should.Throw<ArgumentException>(() => new ChangeRoles().FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(5), " "));
    }

    [Fact]
    public async Task The_application_names_its_second_factors()
        => (await Close(roles => { WithSecondFactor(roles); roles.SignIn.SecondFactors.Add("hwk"); }, User(TimeSpan.Zero, ["hwk"]))).ShouldBeNull();

    [Fact]
    public async Task A_token_without_auth_time_is_refused_and_not_sent_to_sign_in_again()
        => (await Close(FiveMinutes, User(null))).ShouldBe(Error.Forbidden(SignInRules.NoSignInTimeCode));

    [Fact]
    public async Task Said_twice_the_stricter_of_each_holds()
    {
        static void Both(ChangeRoles roles) => roles.FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(1), secondFactor: true).FreshSignIn<CloseAuction>(TimeSpan.FromMinutes(9));
        Code(await Close(Both, User(TimeSpan.FromMinutes(2), ["mfa"]))).ShouldBe(SignInAgain.RequiredCode);
        Code(await Close(Both, User(TimeSpan.Zero))).ShouldBe(SignInAgain.SecondFactorCode);
    }

    [Fact]
    public async Task It_grants_nothing_and_is_asked_after_the_grant()
    {
        (await Close(FiveMinutes, User(TimeSpan.Zero, role: "bidder"))).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
        (await Close(FiveMinutes, User(TimeSpan.FromHours(1), role: "bidder"))).ShouldBe(Error.Forbidden(ChangeAuthorization.ForbiddenCode));
    }

    [Fact]
    public async Task The_system_and_internal_runs_are_not_asked()
    {
        (await Close(WithSecondFactor, null)).ShouldBeNull();
        (await Close(WithSecondFactor, SystemPrincipal.For(Actor.System("Jobs"), "seller"))).ShouldBeNull();
    }

    [Fact]
    public void The_challenge_carries_the_age_and_the_classes_and_nothing_else_is_one()
    {
        SignInAgain.TryChallenge(SignInAgain.Refuse(SignInAgain.SecondFactorCode, TimeSpan.FromMinutes(5), "a \"b"), out var challenge).ShouldBeTrue();
        challenge.ShouldBe("Bearer error=\"insufficient_user_authentication\", error_description=\"Auth.SecondFactor\", max_age=\"300\", acr_values=\"a \\\"b\"");
        SignInAgain.TryChallenge(Error.Unauthorized(ChangeAuthorization.RequiredCode), out _).ShouldBeFalse();
    }

    [Fact]
    public void Misconfiguration_is_refused()
    {
        var roles = new ChangeRoles();
        Should.Throw<ArgumentOutOfRangeException>(() => roles.FreshSignIn<CloseAuction>(TimeSpan.Zero));
        Should.Throw<ArgumentOutOfRangeException>(() => roles.FreshSignIn<CloseAuction>(TimeSpan.FromDays(2)));
        Should.Throw<ArgumentException>(() => roles.FreshSignIn<Read<Auction>>(TimeSpan.FromMinutes(5)));
        Should.Throw<ArgumentException>(() => roles.SignIn.AcrValues = "a\"b");
    }

    private sealed class Fixed : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
