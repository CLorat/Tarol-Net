using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Contract;

/// <summary>The <see cref="ISignInCodes"/> contract, run against every store.</summary>
public abstract class SignInCodesContract
{
    private const int Tries = 3;
    private static readonly Option<Id<ITenant>> TenantA = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-00000000000a");
    private static readonly DateTimeOffset Noon = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a store of codes of its own.</summary>
    protected abstract Task<ISignInCodes> Create();

    private static SignInCode Code(string user = "ada", string id = "id-1", string code = "123456", DateTimeOffset? at = null)
        => new(TenantA, user, SignInCodes.HashId(id), SignInCodes.HashCode(id, code), "Release:7", at ?? Noon, (at ?? Noon).AddMinutes(5));

    private static ValueTask<string?> Check(ISignInCodes codes, string code, string user = "ada", string id = "id-1", Option<Id<ITenant>>? tenant = null, double minutes = 1)
        => codes.Check(tenant ?? TenantA, user, SignInCodes.HashId(id), SignInCodes.HashCode(id, code), Tries, Noon.AddMinutes(minutes), Ct);

    [Fact]
    public async Task A_right_code_says_what_it_is_for_until_it_expires()
    {
        var codes = await Create();
        (await codes.Add(Code(), 10, Ct)).ShouldBeTrue();

        (await Check(codes, "123456")).ShouldBe("Release:7");
        (await Check(codes, "123456")).ShouldBe("Release:7");                                  // a request sent again
        (await Check(codes, "123456", user: "bob")).ShouldBeNull();
        (await Check(codes, "123456", id: "id-2")).ShouldBeNull();
        (await Check(codes, "123456", tenant: Option.None)).ShouldBeNull();
        (await Check(codes, "123456", minutes: 5)).ShouldBeNull();
    }

    [Fact]
    public async Task After_so_many_wrong_tries_the_right_code_is_dead_also_when_they_come_at_once()
    {
        var codes = await Create();
        await codes.Add(Code(), 10, Ct);
        await codes.Add(Code(id: "id-2"), 10, Ct);

        for (var i = 1; i < Tries; i++)
            (await Check(codes, "000000")).ShouldBeNull();
        (await Check(codes, "123456")).ShouldBe("Release:7");
        (await Check(codes, "000000")).ShouldBeNull();
        (await Check(codes, "123456")).ShouldBeNull();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () => await Check(codes, "000000", id: "id-2"), Ct)));
        (await Check(codes, "123456", id: "id-2")).ShouldBeNull();
    }

    [Fact]
    public async Task A_user_gets_only_so_many_codes_an_hour_also_when_asked_at_once()
    {
        var codes = await Create();

        var added = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () => await codes.Add(Code(id: "id-" + i), 4, Ct), Ct)));

        added.Count(static a => a).ShouldBe(4);
        (await codes.Add(Code(user: "bob", id: "bob"), 4, Ct)).ShouldBeTrue();
        (await codes.Add(Code(id: "later", at: Noon.AddMinutes(61)), 4, Ct)).ShouldBeTrue();
    }
}
