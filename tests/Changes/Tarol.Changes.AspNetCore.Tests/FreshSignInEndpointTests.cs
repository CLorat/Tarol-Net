using System.Globalization;
using System.Net;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>TM-3 over HTTP: the challenge of RFC 9470 for a change and an operation that need a sign-in just now.</summary>
public sealed class FreshSignInEndpointTests
{
    private static string SecondsAgo(int seconds) => TimeProvider.System.GetUtcNow().AddSeconds(-seconds).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(3600, "pwd mfa", "Auth.SignInAgain")]
    [InlineData(0, "pwd", "Auth.SecondFactor")]
    [InlineData(0, "pwd mfa", null)]
    public async Task A_change_answers_the_challenge_and_runs_after_the_sign_in(int seconds, string amr, string? code)
    {
        await using var app = await Start(more: static roles =>
        {
            roles.FreshSignIn<Tests.CreateAuction>(TimeSpan.FromMinutes(5), secondFactor: true);
            roles.SignIn.AcrValues = "urn:mfa";
        });

        var answer = await app.Post("/auctions", Auction(), Alice, h => { h.Add("X-Auth-Time", SecondsAgo(seconds)); h.Add("X-Amr", amr); });

        answer.Status.ShouldBe(code is null ? HttpStatusCode.Created : HttpStatusCode.Unauthorized, answer.Body);
        if (code is null)
            return;
        answer.Body.ShouldBeEmpty();
        answer.Response.Headers.WwwAuthenticate.ToString()
            .ShouldBe($"Bearer error=\"insufficient_user_authentication\", error_description=\"{code}\", max_age=\"300\", acr_values=\"urn:mfa\"");
    }

    [Fact]
    public async Task An_operation_asks_too_and_a_token_without_auth_time_is_403_with_its_code()
    {
        await using var app = await Start(more: static roles => roles.FreshSignIn<AppraiseLot>(TimeSpan.FromMinutes(5)));

        var old = await app.Post("/appraisals", """{"title":"Sunflowers"}""", Alice, h => h.Add("X-Auth-Time", SecondsAgo(3600)));
        var none = await app.Post("/appraisals", """{"title":"Sunflowers"}""", Alice);

        old.Status.ShouldBe(HttpStatusCode.Unauthorized, old.Body);
        old.Response.Headers.WwwAuthenticate.ToString().ShouldContain("insufficient_user_authentication");
        none.Status.ShouldBe(HttpStatusCode.Forbidden, none.Body);
        none.Body.ShouldContain("Auth.NoSignInTime");
    }
}
