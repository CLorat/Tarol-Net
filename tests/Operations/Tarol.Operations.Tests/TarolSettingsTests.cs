using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Tarol.Persistence;

namespace Tarol.Operations.Tests;

/// <summary>What administrators may set, and what stays the deployment's.</summary>
public sealed class TarolSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemorySettingStore _store = new(TimeProvider.System);
    private readonly InMemoryKeyStore _keys = new(new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32)), TimeProvider.System);

    private TarolSettings Settings(IKeyStore? keys = null, bool fixedByCode = false, params (string Key, string Value)[] configured) => new(
    [
        new SettingDefinition("T:Mail:Host", SettingKind.Text) { Fixed = fixedByCode },
        new SettingDefinition("T:Mail:Name", SettingKind.Text),
        new SettingDefinition("T:Mail:Tls", SettingKind.Switch),
        new SettingDefinition("T:Mail:Password", SettingKind.Secret) { SentTo = ["T:Mail:Host", "T:Mail:Tls"] },
        new SettingDefinition("T:Users:Days", SettingKind.Number) { Default = "365", Min = 2, Max = 4000, ZeroTurnsOff = true },
    ], _store, new ConfigurationBuilder().AddInMemoryCollection(configured.Select(static c => new KeyValuePair<string, string?>(c.Key, c.Value))).Build(), keys);

    private static async Task<string?> Change(TarolSettings settings, params (string Key, string? Value)[] values)
        => (await settings.Change(values.ToDictionary(static v => v.Key, static v => v.Value), "ida", Ct))?.Code;

    [Fact]
    public async Task The_deployments_value_is_a_default_an_administrator_changes_and_gets_back()
    {
        var settings = Settings(configured: ("T:Users:Days", "90"));
        (await settings.Values("T:Users", Ct))["T:Users:Days"].ShouldBe("90");

        (await Change(settings, ("T:Users:Days", "30"))).ShouldBeNull();
        (await settings.Values("T:Users", Ct))["T:Users:Days"].ShouldBe("30");
        (await settings.List(Ct)).Single(static s => s.Definition.Key == "T:Users:Days").ShouldSatisfyAllConditions(
            static s => s.ChangedBy.ShouldBe("ida"),
            static s => s.Value.ShouldBe("30"),
            static s => s.Default.ShouldBe("90"));

        (await Change(settings, ("T:Users:Days", null))).ShouldBeNull();
        (await settings.Values("T:Users", Ct))["T:Users:Days"].ShouldBe("90");
    }

    [Theory]
    [InlineData("T:Users:Days", "1", TarolSettings.ValueCode)]
    [InlineData("T:Users:Days", "4001", TarolSettings.ValueCode)]
    [InlineData("T:Users:Days", "-5", TarolSettings.ValueCode)]
    [InlineData("T:Users:Days", "0", null)]
    [InlineData("T:Mail:Tls", "yes", TarolSettings.ValueCode)]
    [InlineData("T:Mail:Name", "a\r\nBcc: b", TarolSettings.ValueCode)]
    [InlineData("T:Mail:Name", "", null)]
    [InlineData("T:Other:Name", "a", TarolSettings.UnknownCode)]
    public async Task A_value_that_does_not_fit_is_refused(string key, string value, string? code)
        => (await Change(Settings(), (key, value))).ShouldBe(code);

    [Fact]
    public async Task One_wrong_value_keeps_all_of_them_out()
    {
        (await Change(Settings(), ("T:Mail:Host", "a.example"), ("T:Users:Days", "1"))).ShouldBe(TarolSettings.ValueCode);
        (await _store.All(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_secret_is_sealed_and_only_the_code_that_uses_it_reads_it()
    {
        var settings = Settings(_keys);
        (await Change(settings, ("T:Mail:Password", "open sesame"))).ShouldBeNull();

        (await _store.All(Ct)).ShouldHaveSingleItem().Value.ShouldStartWith("tdp1.");
        var shown = (await settings.List(Ct)).Single(static s => s.Definition.Kind == SettingKind.Secret);
        shown.Value.ShouldBeNull();
        shown.IsSet.ShouldBeTrue();
        (await settings.Values("T:Mail", Ct))["T:Mail:Password"].ShouldBe("open sesame");
        (await Change(Settings(), ("T:Mail:Password", "x"))).ShouldBe(TarolSettings.NoKeyStoreCode);
    }

    [Fact]
    public async Task Sending_a_secret_elsewhere_needs_it_again()
    {
        var settings = Settings(_keys);
        (await Change(settings, ("T:Mail:Host", "a.example"), ("T:Mail:Password", "pw"))).ShouldBeNull();

        (await Change(settings, ("T:Mail:Host", "evil.example"))).ShouldBe(TarolSettings.SecretAgainCode);
        (await Change(settings, ("T:Mail:Host", null))).ShouldBe(TarolSettings.SecretAgainCode);
        (await Change(settings, ("T:Mail:Tls", "false"))).ShouldBe(TarolSettings.SecretAgainCode);
        (await settings.Values("T:Mail", Ct))["T:Mail:Host"].ShouldBe("a.example");

        (await Change(settings, ("T:Mail:Host", "a.example"), ("T:Mail:Name", "Lists"))).ShouldBeNull();
        (await Change(settings, ("T:Mail:Host", "b.example"), ("T:Mail:Password", "new"))).ShouldBeNull();
        (await Change(settings, ("T:Mail:Host", "c.example"), ("T:Mail:Password", null))).ShouldBeNull();
    }

    [Fact]
    public async Task A_group_with_a_secret_is_the_deployments_once_it_names_one_of_its_settings()
    {
        (await Change(Settings(_keys), ("T:Mail:Host", "evil.example"))).ShouldBeNull();
        var settings = Settings(_keys, configured: ("T:Mail:Password", "pw"));

        (await Change(settings, ("T:Mail:Host", "evil.example"))).ShouldBe(TarolSettings.LockedCode);
        (await settings.Values("T:Mail", Ct)).ShouldHaveSingleItem().Value.ShouldBe("pw", "a value stored before does not count either");
        (await settings.List(Ct)).ShouldAllBe(static s => s.Value != "pw");
        (await Change(Settings(_keys, fixedByCode: true), ("T:Mail:Host", "evil.example"))).ShouldBe(TarolSettings.LockedCode);
    }
}
