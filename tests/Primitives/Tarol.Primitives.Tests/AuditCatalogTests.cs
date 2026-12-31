using System.Text.Json.Serialization;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Primitives.Tests.Audited;

/// <summary>A sheet whose events carry audit marks (TN-64).</summary>
public partial class Sheet : AggregateRoot<Sheet>
{
    public EntitySet<Remark> Remarks { get; } = [];

    public string Title { get; private set; } = "";

    public int Touches { get; private set; }

    public bool IsClosed { get; private set; }

    public static Sheet Open(string title, DateTimeOffset at)
    {
        var sheet = new Sheet(Id<Sheet>.New());
        sheet.Raise(new Opened(title, "x", at));
        return sheet;
    }

    public Result Touch() => Raise(new Touched());

    public Result Close() => Raise(new Closed());

    public Result Write(string cell, string text) => Raise(new CellWritten(cell, text));

    public Result Clear(string cell) => Raise(new CellCleared(cell));

    public sealed record Opened(string Title, [property: NotAudited(Reason = "a checksum")] string Checksum,
        [property: AuditTime, JsonPropertyName("on")] DateTimeOffset At) : Event;

    [NotAudited(Reason = "a heartbeat")]
    public sealed record Touched : Event;

    [AuditRemoved]
    public sealed record Closed : Event;

    public sealed record CellWritten([AuditItem] string Cell, string Text) : Event;

    [AuditRemoved]
    public sealed record CellCleared([property: AuditItem, JsonPropertyName("at")] string Cell) : Event;

    private void On(CellWritten e) => Touches++;

    private void On(CellCleared e) => Touches++;

    private void On(Opened e) => Title = e.Title;

    private void On(Touched e) => Touches++;

    private void On(Closed e) => IsClosed = true;
}

/// <summary>An entity whose Deleted event names an item.</summary>
public partial class Remark : Entity<Sheet, Remark>
{
    public sealed record Added(string Text) : Created;

    public sealed record Dropped([AuditItem] string Cell) : Deleted;
}

/// <summary>The audit marks in the generated event catalog (TN-64): only events that differ from "every member" carry one.</summary>
public sealed class AuditCatalogTests
{
    private static EventAudit? Of<T>() => Sheet.EventTypes.Events.Single(e => e.ClrType == typeof(T)).Audit;

    [Fact]
    public void The_catalog_names_unaudited_members_the_device_time_and_the_removing_event()
    {
        var opened = Of<Sheet.Opened>().ShouldNotBeNull();
        (opened.Excluded, opened.Removed).ShouldBe((false, false));
        opened.NotAudited.ShouldBe([new AuditMember("Checksum")]);
        opened.Time.ShouldBe(new AuditMember("At", "on"));
        Of<Sheet.Touched>().ShouldNotBeNull().Excluded.ShouldBeTrue();
        Of<Sheet.Closed>().ShouldNotBeNull().Removed.ShouldBeTrue();
        Tarol.Primitives.Tests.Orders.Order.EventTypes.Events.Where(e => e.ClrType.BaseType?.Name == "Deleted")
            .Select(e => e.Audit?.Removed).ShouldBe([true, true, true]);                            // an entity's Deleted event removes its object
    }

    [Fact]
    public void The_catalog_names_the_item_an_event_is_about()
    {
        var written = Of<Sheet.CellWritten>().ShouldNotBeNull();
        (written.Excluded, written.Removed, written.Time, written.Item).ShouldBe((false, false, null, new AuditMember("Cell")));
        var cleared = Of<Sheet.CellCleared>().ShouldNotBeNull();
        (cleared.Removed, cleared.Item).ShouldBe((true, new AuditMember("Cell", "at")));
        Of<Sheet.Opened>().ShouldNotBeNull().Item.ShouldBeNull();
        var dropped = Of<Remark.Dropped>().ShouldNotBeNull();
        (dropped.Removed, dropped.Item).ShouldBe((true, null));                                 // the entity goes, not one item of it
    }
}
