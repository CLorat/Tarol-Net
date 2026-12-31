using System.Text.Json.Serialization;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.RichText.Changes.Tests;

/// <summary>What a procedure's text can lead to.</summary>
public partial class Machine : AggregateRoot<Machine>
{
    public string Name { get; private set; } = "";

    public static Result<Machine> Buy(string name)
    {
        var machine = new Machine(Id<Machine>.New());
        machine.Raise(new Bought(name));
        return machine;
    }

    public sealed record Bought(string Name) : Event;

    private void On(Bought e) => Name = e.Name;
}

/// <summary>A procedure with a text, and a note that may be missing: the two ways an aggregate has one.</summary>
public partial class Procedure : AggregateRoot<Procedure>
{
    public string Title { get; private set; } = "";
    public FormattedText Text { get; private set; } = FormattedText.Empty;
    public FormattedText? Note { get; private set; }
    public FormattedText Published { get; private set; } = FormattedText.Empty;
    public TextRules Rules { get; private set; } = new();

    public static Result<Procedure> Start(string title, TextRules rules)
    {
        var procedure = new Procedure(Id<Procedure>.New());
        procedure.Raise(new Started(title, rules));
        return procedure;
    }

    /// <param name="text">The new text.</param>
    /// <param name="from">The mark of the text the writer started from.</param>
    /// <param name="known">The new targets that are there for the writer.</param>
    public Result Write(FormattedText text, string from, IReadOnlySet<TextTarget> known)
    {
        if (from != Text.Mark())
            return Error.Conflict("Procedure.TextChanged");
        if (TextCheck.Check(Rules, text, Text, known).ToInvalid("text") is { } invalid)
            return invalid;
        return text == Text ? Result.Success() : Raise(new TextWritten(text));
    }

    public Result Remark(FormattedText? note) => Raise(new Remarked(note));

    public Result Restrict(TextRules rules) => Raise(new Restricted(rules));

    public Result Publish() => Raise(new Issued());

    public sealed record Started(string Title, TextRules Rules) : Event;
    public sealed record TextWritten(FormattedText Text) : Event;
    public sealed record Remarked(FormattedText? Note) : Event;
    public sealed record Restricted(TextRules Rules) : Event;
    public sealed record Issued : Event;

    private void On(Started e) => (Title, Rules) = (e.Title, e.Rules);
    private void On(TextWritten e) => Text = e.Text;
    private void On(Remarked e) => Note = e.Note;
    private void On(Restricted e) => Rules = e.Rules;
    private void On(Issued _) => Published = Text;
}

[Endpoint("POST /machines")]
public sealed partial record BuyMachine(string Name) : ICreation<Machine>
{
    public Result<Machine> Execute(ChangeContext context) => Machine.Buy(Name);
}

[Endpoint("POST /procedures")]
public sealed partial record StartProcedure(string Title, TextRules Rules) : ICreation<Procedure>
{
    public Result<Procedure> Execute(ChangeContext context) => Procedure.Start(Title, Rules);
}

/// <summary>The save of a text: its new targets are looked up before the check, for this tenant.</summary>
[Endpoint("PUT /procedures/{procedure}/text")]
public sealed partial record WriteText(Id<Procedure> Procedure, FormattedText Text, string From) : ILoads<Procedure, IReadOnlySet<TextTarget>>, IValidatable
{
    public async ValueTask<Result<Loaded<Procedure, IReadOnlySet<TextTarget>>>> Load(IAggregateReader reader, ChangeContext context, CancellationToken cancellationToken)
    {
        if (!(await reader.Load(Procedure, context.Operation, cancellationToken)).TryGetValue(out Procedure? procedure))
            return Error.NotFound("Procedure.NotFound");
        var known = new HashSet<TextTarget>();
        var fresh = TextCheck.NewTargets(Text, procedure.Text);
        if (fresh.Count <= TextLimits.MaxNewTargets)
            foreach (var target in fresh)
                if (target.Kind == "machine" && Id<Machine>.TryParse(target.Id, null, out var id) && (await reader.Load(id, context.Operation, cancellationToken)).IsSome)
                    known.Add(target);
        return new Loaded<Procedure, IReadOnlySet<TextTarget>>(procedure, known);
    }

    public Result Execute(Procedure aggregate, IReadOnlySet<TextTarget> data, ChangeContext context) => aggregate.Write(Text, From, data);
}

[Endpoint("PUT /procedures/{procedure}/note")]
public sealed partial record RemarkProcedure(Id<Procedure> Procedure, FormattedText? Note = null) : IChange<Procedure>, IValidatable
{
    public Result Execute(Procedure aggregate, ChangeContext context) => aggregate.Remark(Note);
}

[Endpoint("PUT /procedures/{procedure}/rules")]
public sealed partial record RestrictProcedure(Id<Procedure> Procedure, TextRules Rules) : IChange<Procedure>
{
    public Result Execute(Procedure aggregate, ChangeContext context) => aggregate.Restrict(Rules);
}

[Endpoint("POST /procedures/{procedure}/publish")]
public sealed partial record PublishProcedure(Id<Procedure> Procedure) : IChange<Procedure>
{
    public Result Execute(Procedure aggregate, ChangeContext context) => aggregate.Publish();
}

/// <summary>What the page needs: the text, its mark, and what is to do in it.</summary>
[Endpoint("GET /procedures/{procedure}")]
public sealed record ProcedureView(string Title, FormattedText Text, FormattedText? Note, string Mark, IReadOnlyList<TextError> ToDos) : IView<Procedure, ProcedureView>
{
    public static ProcedureView From(Procedure p) => new(p.Title, p.Text, p.Note, p.Text.Mark(), TextCheck.ToDos(p.Rules, p.Text, TextWords.Targets(p.Text)));
}

/// <summary>What was changed since the procedure was published.</summary>
[Endpoint("GET /procedures/{procedure}/changes")]
public sealed record ProcedureChanges(TextComparison Changes, IReadOnlyList<TextPart> Parts) : IView<Procedure, ProcedureChanges>
{
    public static ProcedureChanges From(Procedure p) => new(TextComparer.Compare(p.Published, p.Text), p.Text.Parts);
}

/// <summary>A row of a list: the text lies in its JSON, what it says in a column of words.</summary>
[Projection("procedures")]
public sealed partial record ProcedureRow(Guid Id, string Title, string Words, FormattedText Text)
{
    public static ProcedureRow When(Procedure.Started e, RecordedEvent r) => new(r.StreamId, e.Title, "", FormattedText.Empty);

    public ProcedureRow When(Procedure.TextWritten e) => this with { Text = e.Text, Words = TextWords.Search(e.Text) };
}

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BuyMachine)), JsonSerializable(typeof(StartProcedure)), JsonSerializable(typeof(WriteText)), JsonSerializable(typeof(RemarkProcedure))]
[JsonSerializable(typeof(RestrictProcedure)), JsonSerializable(typeof(PublishProcedure)), JsonSerializable(typeof(ProcedureView)), JsonSerializable(typeof(ProcedureChanges)), JsonSerializable(typeof(ProcedureRow))]
[JsonSerializable(typeof(Machine.Bought)), JsonSerializable(typeof(Procedure.Started)), JsonSerializable(typeof(Procedure.TextWritten)), JsonSerializable(typeof(Procedure.Remarked))]
[JsonSerializable(typeof(Procedure.Restricted)), JsonSerializable(typeof(Procedure.Issued)), JsonSerializable(typeof(string)), JsonSerializable(typeof(Guid))]
public sealed partial class ProcedureJson : JsonSerializerContext;

/// <summary>The same types in an application that chose otherwise, wherever System.Text.Json lets it choose.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true,
    NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Machine.Bought)), JsonSerializable(typeof(Procedure.Started)), JsonSerializable(typeof(Procedure.TextWritten)), JsonSerializable(typeof(Procedure.Remarked))]
[JsonSerializable(typeof(Procedure.Restricted)), JsonSerializable(typeof(Procedure.Issued)), JsonSerializable(typeof(string)), JsonSerializable(typeof(Guid)), JsonSerializable(typeof(ProcedureRow))]
[JsonSerializable(typeof(ProcedureView)), JsonSerializable(typeof(ProcedureChanges)), JsonSerializable(typeof(WriteText))]
public sealed partial class OtherJson : JsonSerializerContext;
