using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Audit.Tests;

// A day-care's child, reduced to what the change log needs: a personal name, a group, a device time, an entity, a removal.

public partial class Child : AggregateRoot<Child>
{
    public EntitySet<Allergy> Allergies { get; } = [];
    public string? FirstName { get; private set; }
    public string Group { get; private set; } = "";
    public bool Gone { get; private set; }
    public int Looks { get; private set; }
    public bool Asleep { get; private set; }

    public static Child Register(Id<Child> id, string firstName, string group)
    {
        var child = new Child(id);
        child.Raise(new Registered(firstName, group, "sum"));
        return child;
    }

    public Result Rename(string firstName) => Raise(new Renamed(firstName));

    public Result Move(string group, DateTimeOffset at) => Raise(new Moved(group, at));

    public Result Look() => Raise(new Looked());

    public Result Sleep() => Raise(new FellAsleep());

    public Allergy Note(string substance) => Raise(new Allergy.Noted(substance));

    public Result Leave() => Raise(new Left());

    public sealed record Registered([property: PersonalData] string? FirstName, string Group,
        [property: NotAudited(Reason = "a checksum, no fact")] string Checksum) : Event;

    public sealed record Renamed([property: PersonalData] string? FirstName) : Event;

    public sealed record Moved(string Group, [property: AuditTime] DateTimeOffset At) : Event;

    [NotAudited(Reason = "a heartbeat")]
    public sealed record Looked : Event;

    [AuditRemoved]
    public sealed record Left : Event;

    // a lifecycle step without members: the fact is the event itself
    public sealed record FellAsleep : Event;

    private void On(Registered e) => (FirstName, Group) = (e.FirstName, e.Group);

    private void On(Renamed e) => FirstName = e.FirstName;

    private void On(Moved e) => Group = e.Group;

    private void On(Looked e) => Looks++;

    private void On(Left e) => Gone = true;

    private void On(FellAsleep e) => Asleep = true;
}

public partial class Allergy : Entity<Child, Allergy>
{
    public string Substance { get; private set; } = "";

    public Success Drop() => Raise(new Dropped());

    public sealed record Noted(string Substance) : Created;

    public sealed record Dropped : Deleted;

    private void On(Noted e) => Substance = e.Substance;
}

// An object with a list inside: its fields are named by a key (a person wrote it), or by a type of its own.
public partial class Form : AggregateRoot<Form>
{
    public int Steps { get; private set; }

    public bool Retired { get; private set; }

    public static Form Open(Id<Form> id, string title)
    {
        var form = new Form(id);
        form.Raise(new Opened(title));
        return form;
    }

    public Result Retire(bool retired) => Raise(new RetiredSet(retired));

    public Result Define(string key, string label, string? unit = null) => Raise(new FieldDefined(key, label, unit));

    public Result Relabel(string? key, string label) => Raise(new FieldRelabelled(key, label));

    public Result Hide(string key) => Raise(new FieldHidden(key));

    public Result Drop(string key) => Raise(new FieldDropped(key));

    public Result Place(int row, int column, string text) => Raise(new CellWritten(new Cell(row, column), text));

    public Result Discard() => Raise(new Discarded());

    public sealed record Opened(string Title) : Event;

    public sealed record RetiredSet(bool Retired) : Event;

    public sealed record FieldDefined([property: AuditItem] string Key, string Label, string? Unit) : Event;

    public sealed record FieldRelabelled([property: AuditItem] string? Key, string Label) : Event;

    // names the item and says nothing else
    public sealed record FieldHidden([AuditItem] string Key) : Event;

    [AuditRemoved]
    public sealed record FieldDropped([property: AuditItem] string Key) : Event;

    public sealed record CellWritten([property: AuditItem] Cell Cell, string Text) : Event;

    [AuditRemoved]
    public sealed record Discarded : Event;

    private void On(Opened e) => Steps++;

    private void On(RetiredSet e) => Retired = e.Retired;

    private void On(FieldDefined e) => Steps++;

    private void On(FieldRelabelled e) => Steps++;

    private void On(FieldHidden e) => Steps++;

    private void On(FieldDropped e) => Steps++;

    private void On(CellWritten e) => Steps++;

    private void On(Discarded e) => Steps++;
}

/// <summary>A key with two parts.</summary>
public sealed record Cell(int Row, int Column);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Child.Registered))]
[JsonSerializable(typeof(Child.Renamed))]
[JsonSerializable(typeof(Child.Moved))]
[JsonSerializable(typeof(Child.Looked))]
[JsonSerializable(typeof(Child.Left))]
[JsonSerializable(typeof(Child.FellAsleep))]
[JsonSerializable(typeof(Allergy.Noted))]
[JsonSerializable(typeof(Allergy.Dropped))]
[JsonSerializable(typeof(Form.Opened))]
[JsonSerializable(typeof(Form.RetiredSet))]
[JsonSerializable(typeof(Form.FieldDefined))]
[JsonSerializable(typeof(Form.FieldRelabelled))]
[JsonSerializable(typeof(Form.FieldHidden))]
[JsonSerializable(typeof(Form.FieldDropped))]
[JsonSerializable(typeof(Form.CellWritten))]
[JsonSerializable(typeof(Form.Discarded))]
public partial class AuditJson : JsonSerializerContext;
