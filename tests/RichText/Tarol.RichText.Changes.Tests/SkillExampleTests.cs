using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.RichText.Changes.Tests;

/// <summary>The example of skills/tarol-rich-text/SKILL.md, as written there.</summary>
public sealed class SkillExampleTests
{
    private sealed class Machines(params string[] seen)
    {
        public Task<IReadOnlySet<TextTarget>> VisibleTo(string actor, IReadOnlySet<TextTarget> targets)
            => Task.FromResult<IReadOnlySet<TextTarget>>(targets.Where(t => actor == "ann" && seen.Contains(t.Id)).ToHashSet());
    }

    [Fact]
    public async Task The_example_of_the_skill_runs()
    {
        const string id = "0197a000-0000-7000-8000-000000000001", actor = "ann";
        var machines = new Machines(id);
        var procedure = Example.Procedure.Start();
        var published = procedure.Text;
        var names = new Dictionary<string, string> { [id] = "Scale 2" };

        // from the skill
        var text = FormattedText.Create([
            new TextPart { Kind = TextPartKinds.Heading, Level = 1, Runs = [new TextRun { Text = "Receiving goods" }] },
            new TextPart { Kind = TextPartKinds.Number, Level = 1, Runs = [new TextRun { Text = "Scan at " }, new TextRun { Target = "machine", Id = id }] },
        ]);
        var fresh = TextCheck.NewTargets(text, procedure.Text);
        var known = fresh.Count <= TextLimits.MaxNewTargets ? await machines.VisibleTo(actor, fresh) : new HashSet<TextTarget>();

        procedure.Write(text, published.Mark(), known).IsSuccess.ShouldBeTrue();
        procedure.Write(text, published.Mark(), known).TryGetValue(out Violation? conflict).ShouldBeTrue();
        conflict.ShouldBe(Error.Conflict("Procedure.TextChanged"));

        var words = TextWords.Search(procedure.Text);
        var markdown = TextWords.Markdown(procedure.Text, target => names.GetValueOrDefault(target.Id));
        var changes = TextComparer.Compare(published, procedure.Text);

        words.ShouldBe("Receiving goods\nScan at");
        markdown.ShouldBe($"# Receiving goods\n\n1. Scan at [Scale 2](machine:{id})");
        changes.Changed.ShouldBe(2);
    }

    [Fact]
    public void The_mistakes_of_the_skill_Should_give_the_codes_it_names()
    {
        static string Code(TextRun run, int level) => TextCheck.Check(new TextRules { Lists = true }, FormattedText.Create([new TextPart { Kind = TextPartKinds.Number, Level = level, Runs = [run] }]), null, new HashSet<TextTarget>())
            .Select(static e => $"{e.Code} {e.Detail}").ShouldHaveSingleItem();

        Code(new TextRun { Text = "x" }, 0).ShouldBe("Text.Level 1..1");
        Code(new TextRun { Text = "x", Target = "machine", Id = "a" }, 1).ShouldBe("Text.Shape run");
    }
}

/// <summary>The aggregate of the skill.</summary>
public static partial class Example
{
    [StreamType("skill-procedure")]
    public partial class Procedure : AggregateRoot<Procedure>
    {
        private static readonly TextRules Rules = new() { Headings = [1, 2], Lists = true, Bold = true, Targets = ["machine"], Max = 5_000 };

        public FormattedText Text { get; private set; } = FormattedText.Empty;

        public static Procedure Start()
        {
            var procedure = new Procedure(Id<Procedure>.New());
            procedure.Raise(new Started());
            return procedure;
        }

        public Result Write(FormattedText text, string from, IReadOnlySet<TextTarget> known)
        {
            if (from != Text.Mark())
                return Error.Conflict("Procedure.TextChanged");
            if (TextCheck.Check(Rules, text, Text, known).ToInvalid("text") is { } invalid)
                return invalid;
            return text == Text ? Result.Success() : Raise(new TextWritten(text));
        }

        public sealed record Started : Event;

        public sealed record TextWritten(FormattedText Text) : Event;

        private void On(Started _) => Text = FormattedText.Empty;

        private void On(TextWritten e) => Text = e.Text;
    }
}
