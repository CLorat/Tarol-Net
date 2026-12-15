using Tarol.Persistence;

namespace Tarol.Audit.Tests;

/// <summary>Tarol Atlas 57: every aggregate of a module, without naming each, and one left out again.</summary>
public sealed class RegistryTests
{
    private static readonly TarolModule DayCare = new("DayCare") { Json = AuditJson.Default, Aggregates = static codec => codec.Add<Child>() };

    [Fact]
    public void AddModule_audits_every_aggregate_the_module_registers()
    {
        var registry = new AuditRegistry().AddModule(DayCare);

        registry.StreamTypes.ShouldBe([Child.StreamType]);
        registry.StreamTypes.ShouldBe(new AuditRegistry().Add<Child>().StreamTypes);
    }

    [Fact]
    public void Remove_leaves_an_aggregate_out_again()
    {
        new AuditRegistry().AddModule(DayCare).Remove<Child>().StreamTypes.ShouldBeEmpty();
        new AuditRegistry().Remove<Child>().StreamTypes.ShouldBeEmpty();                     // not added: nothing to remove
    }

    [Fact]
    public void A_module_without_aggregates_adds_none_and_one_without_a_JSON_context_is_refused()
    {
        new AuditRegistry().AddModule(new TarolModule("Empty")).StreamTypes.ShouldBeEmpty();

        Should.Throw<InvalidOperationException>(() => new AuditRegistry().AddModule(new TarolModule("NoJson") { Aggregates = static codec => codec.Add<Child>() }))
            .Message.ShouldContain("NoJson");
    }
}
