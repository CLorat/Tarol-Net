using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tarol.Validations.Generators.Tests;

/// <summary>One test per diagnostic (and its negative), with the severity agreed in V-5.</summary>
public class DiagnosticTests
{
    private const string Usings = "using System.Collections.Generic; using Tarol.Options; using Tarol.StronglyTypedId; using Tarol.Validations;\n";

    private static Diagnostic[] Of(string id, params string[] sources)
        => [.. GeneratorTestHost.Diagnose([.. sources.Select(s => Usings + s)]).Where(d => d.Id == id)];

    private static string Message(Diagnostic d) => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void TVAL001_A_Value_Object_Or_Input_Must_Be_Partial()
    {
        var found = Of("TVAL001",
            "public readonly record struct Zip([Length(5, 5)] string Value);",
            "public sealed record Cmd(string Name) : IValidatable { public void Validate(ref ValidationErrors e) { } }",
            "public static class Outer { public readonly partial record struct Inner([Range(1, 2)] int Value); }");

        found.Length.ShouldBe(2);                                           // a hand-written Validate needs no partial
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
        found.Select(Message).ShouldContain(m => m.Contains("'Zip' must be declared partial", StringComparison.Ordinal));
        found.Select(Message).ShouldContain(m => m.Contains("'Outer'", StringComparison.Ordinal) && m.Contains("'Inner'", StringComparison.Ordinal));
    }

    [Fact]
    public void TVAL002_Generic_File_Local_And_Derived_Inputs_Are_Unsupported()
    {
        var found = Of("TVAL002",
            "public readonly partial record struct Box<T>([Range(1, 2)] int Value);",
            "file readonly partial record struct Local([Range(1, 2)] int Value);",
            "public partial record BaseCmd(string A) : IValidatable; public sealed partial record Derived(string A, string B) : BaseCmd(A), IValidatable;",
            // not naming IValidatable again: still an input whose new parameter the inherited Validate would not check
            "public partial record BaseOrder(string A) : IValidatable; public sealed partial record Order(string A, [Range(1, 10)] int B) : BaseOrder(A);");

        found.Length.ShouldBe(4);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_Derived_Input_Without_Parameters_Of_Its_Own_Inherits_The_Bases_Validate()
        => GeneratorTestHost.Diagnose([Usings + "public partial record BaseQuery([Length(1, 5)] string A) : IValidatable; public sealed partial record Query(string A) : BaseQuery(A);"])
            .Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

    [Fact]
    public void TVAL003_Rules_Outside_A_Record_Primary_Constructor()
    {
        var found = Of("TVAL003",
            "public static class Api { public static void Search([Length(1, 5)] string text) { } }",
            "public sealed class Holder([Range(1, 2)] int value) { public int Value => value; }");

        found.Length.ShouldBe(2);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
        Of("TVAL003", "public readonly partial record struct Ok([Range(1, 2)] int Value);").ShouldBeEmpty();
    }

    [Fact]
    public void TVAL004_A_Rule_That_Does_Not_Fit_The_Type()
    {
        var found = Of("TVAL004",
            "public readonly partial record struct A([Length(1, 2)] int Value);",
            "public readonly partial record struct B([Range(1, 2)] string Value);",
            "public readonly partial record struct C([Email] System.Guid Value);",
            "public readonly partial record struct S([Scale(2)] double Value);",
            "public readonly partial record struct Q([Range(1, 2)] int Value); public sealed partial record Cmd([Range(1, 2)] Q Q, [Length(1, 2)] List<string> Tags) : IValidatable;");

        found.Length.ShouldBe(6);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
        found.Select(Message).ShouldContain(m => m.Contains("[Scale] applies to decimal", StringComparison.Ordinal));   // TN-53
        found.Select(Message).ShouldContain(m => m.Contains("'Q' is a value object", StringComparison.Ordinal));
    }

    [Fact]
    public void TVAL005_Invalid_Arguments()
    {
        var found = Of("TVAL005",
            "public readonly partial record struct A([Range(5, 1)] int Value);",
            "public readonly partial record struct B([Range(0, 300)] byte Value);",
            "public readonly partial record struct C([Range(0.5, 2)] int Value);",
            "public readonly partial record struct D([Range(\"x\", \"1\")] decimal Value);",
            "public readonly partial record struct E([Length(9, 3)] string Value);",
            "public readonly partial record struct F([Pattern(\"(unclosed\")] string Value);",
            "public readonly partial record struct G([Range] int Value);");

        found.Length.ShouldBe(7);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    private const string Zip = "public readonly partial record struct Zip([Length(5, 5)] string Value);\n";

    [Theory]
    [InlineData("public sealed partial record Line(int A) : IValidatable { public Zip? Extra { get; init; } }")]
    [InlineData("public sealed partial record Line : IValidatable { public required Zip Extra { get; init; } }")]                      // no constructor at all
    [InlineData("public sealed partial record Line(int A) : IValidatable { public Zip Extra { get; set; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { public Option<Zip> Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { public IReadOnlyList<Zip>? Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { public Id<Zip> Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { public string Extra { get; init; } = \"\"; }")]             // null from JSON
    [InlineData("public sealed partial record Line(int A) : IValidatable { public Part? Extra { get; init; } } public sealed partial record Part(Zip Zip) : IValidatable;")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { [JsonInclude] public Zip Extra { get; private set; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { [JsonInclude] internal Zip Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { [JsonInclude] public Zip Extra; }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Zip Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(int A) : IValidatable { [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public List<Zip> Extra { get; } = []; }")]
    [InlineData("public abstract record Base { public Zip? Extra { get; init; } } public sealed partial record Line(int A) : Base, IValidatable;")]
    [InlineData("public abstract record Base<T> { public T? Extra { get; init; } } public sealed partial record Line(int A) : Base<Zip>, IValidatable;")]
    [InlineData("public abstract record Base(Zip Extra); public sealed partial record Line(int A) : Base(new Zip()), IValidatable;")]
    [InlineData("public sealed partial record Line : IValidatable { public Line(Zip extra) => Extra = extra; public Zip Extra { get; } }")]  // JSON calls it
    [InlineData("public sealed partial record Line([Range(1, 2)] int A, int B) { public Zip? Extra { get; init; } }")]                      // a value object written as an object
    public void TVAL012_A_Member_JSON_Sets_Is_Validated_Or_Refused(string source)
    {
        var found = Of("TVAL012", Json + Zip + source).ShouldHaveSingleItem();

        found.Severity.ShouldBe(DiagnosticSeverity.Error);
        Message(found).ShouldStartWith("JSON can set 'Extra' of 'Line'");
        found.Location.GetLineSpan().Path.ShouldBe("Source0.cs");
    }

    [Theory]
    [InlineData("public sealed partial record Line(Zip Extra) : IValidatable { public Zip Extra { get; init; } = Extra; }")]                 // the parameter's own property
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { public string Extra => A.Value; }")]
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { public Zip Extra { get; } = A; }")]
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { public Zip Extra { get; private set; } }")]
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { [JsonIgnore] public Zip Extra { get; init; } }")]
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { public bool Extra { get; init; } public string? Note { get; init; } public int Count { get; set; } }")]  // no rule to miss
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { public static Zip Extra { get; set; } }")]
    [InlineData("public abstract record Base(Zip Extra); public sealed partial record Line(Zip Extra) : Base(Extra), IValidatable;")]
    [InlineData("public sealed partial record Line : IValidatable { public Zip? Extra { get; init; } public void Validate(ref ValidationErrors errors) { } }")]   // by hand
    [InlineData("public sealed partial record Line([Length(1, 2)] string A) { public Zip? Extra { get; init; } }")]                          // its converter reads the bare value
    [InlineData("public sealed partial record Line(Zip A) : IValidatable { [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement> Extra { get; init; } = []; }")]   // what no member takes: no rule fits
    public void TVAL012_Is_Silent_When_Nothing_Is_Missed(string source)
    {
        Of("TVAL012", Json + Zip + source).ShouldBeEmpty();
        Of("TVAL002", Json + Zip + source).ShouldBeEmpty();
    }

    [Fact]
    public void TVAL012_Comes_Alone()                                                   // the code is generated, so no CS0535 hides it
        => GeneratorTestHost.Diagnose([Usings + Json + Zip + "public sealed partial record Line(int A) : IValidatable { public Zip? Extra { get; init; } }"])
            .Ids().ShouldBe(["TVAL012"]);

    [Fact]
    public void TVAL008_Also_Names_A_Settable_Member_That_Cannot_Be_Validated()
        => Of("TVAL008", "public sealed partial record Line(int A) : IValidatable { public Dictionary<string, int>? Extra { get; init; } }").ShouldHaveSingleItem();

    [Fact]
    public void TVAL002_A_Derived_Input_That_Adds_A_Settable_Member()
        => Of("TVAL002", Zip + "public partial record BaseCmd(string A) : IValidatable; public sealed partial record Derived(string A) : BaseCmd(A) { public Zip? Extra { get; init; } }")
            .ShouldHaveSingleItem();

    private const string HandWritten = Zip + "public abstract record HandBase : IValidatable { public void Validate(ref ValidationErrors errors) => Rules(ref errors); protected abstract void Rules(ref ValidationErrors errors); }\n";

    [Fact]
    public void TVAL002_A_Derived_Input_Names_The_Member_And_The_Remedy()                // at once: no TVAL001 first, partial does not help
    {
        var found = GeneratorTestHost.Diagnose([Usings + HandWritten + "public sealed record Order : HandBase { public Zip Extra { get; init; } protected override void Rules(ref ValidationErrors errors) { } }"])
            .ShouldHaveSingleItem();

        found.Id.ShouldBe("TVAL002");
        Message(found).ShouldBe("'Order' cannot be validated by the generator: the Validate of its base 'HandBase' does not know 'Extra'; keep JSON from setting 'Extra' ([JsonIgnore]), "
            + "do not derive inputs, or declare Validate by hand ('Order : HandBase, IValidatable' with 'public new void Validate(ref ValidationErrors errors)' that calls 'base.Validate(ref errors)' first, or an override that does)");
        Message(Of("TVAL002", "public partial record BaseOrder(string A) : IValidatable; public sealed partial record Order(string A, int B) : BaseOrder(A);").ShouldHaveSingleItem())
            .ShouldNotContain("JsonIgnore");                                             // no way out for a parameter
    }

    [Theory]
    [InlineData("HandBase, IValidatable { public Zip Extra { get; init; } public new void Validate(ref ValidationErrors errors) { Rules(ref errors); Zip.Check(Extra, ref errors); }")]
    [InlineData("HandBase, IValidatable { public Zip Extra { get; init; } public new void Validate(ref ValidationErrors errors) { base.Validate(ref errors); Zip.Check(Extra, ref errors); }")]
    [InlineData("HandBase { [JsonIgnore] public Zip Extra { get; init; }")]
    public void The_Remedies_Of_TVAL002_Compile(string order)
        => GeneratorTestHost.Diagnose([Usings + Json + HandWritten + "public sealed record Order : " + order + " protected override void Rules(ref ValidationErrors errors) { } }"]).ShouldBeEmpty();

    [Theory]
    [InlineData("public sealed partial record Line([Pattern(\"^[0-9]{4}$\")] string Zip, [Pattern(\"^[A-Z]+$\")] string? Code = null) : IValidatable;")]
    [InlineData("public sealed partial record Line([Length(2, 10)] string Street, [Pattern(\"^[0-9]{4}$\")] Option<string> Zip) : IValidatable; public sealed partial record Place(Line Line, IReadOnlyList<Line> More) : IValidatable;")]
    [InlineData("public static partial class Outer { public sealed partial record Line([Pattern(\"^[0-9]{4}$\", IgnoreCase = true)] string Zip) : IValidatable; }")]
    public void A_Pattern_On_An_Input_Compiles(string source)                             // CS0103 TarolPattern_…: only value objects got the field
        => GeneratorTestHost.Diagnose([Usings + source]).ShouldBeEmpty();

    private const string Json = "using System.Text.Json.Serialization;\n";

    [Fact]
    public void TVAL010_A_Pattern_JavaScript_Reads_Otherwise_Warns()                  // BC-4
    {
        var found = Of("TVAL010",
            """public readonly partial record struct A([Pattern(@"\Aabc\z")] string Value);""",
            """public readonly partial record struct B([Pattern("(?>a+)b")] string Value);""",
            """public readonly partial record struct C([Pattern("(?i)abc")] string Value);""",
            """public readonly partial record struct D([Pattern(@"\p{L}+")] string Value);""",
            """public readonly partial record struct Ok([Pattern(@"^[A-Z]{3}-\d{2}$", IgnoreCase = true)] string Value);""",
            """public readonly partial record struct Escaped([Pattern(@"^a\\Ab$")] string Value);""");

        found.Select(Message).ShouldBe([
            "The [Pattern] of 'Value' is not ECMAScript-compatible: \\A is .NET-only (use ^ and $); a browser client cannot check the same rule (x-tarol-rules)",
            "The [Pattern] of 'Value' is not ECMAScript-compatible: atomic groups (?>…) are .NET-only; a browser client cannot check the same rule (x-tarol-rules)",
            "The [Pattern] of 'Value' is not ECMAScript-compatible: inline options (?i…) are .NET-only (use IgnoreCase); a browser client cannot check the same rule (x-tarol-rules)",
        ], ignoreOrder: true, customMessage: string.Join("\n", found.Select(Message)));
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Theory]
    [InlineData("^a$", @"^a\z")]
    [InlineData(@"^\$[$][^]$][]$][a-z-[$]]$|b$", @"^\$[$][^]$][]$][a-z-[$]]\z|b\z")]     // an escaped $, and one in a set, is the character
    [InlineData(@"^\\$", @"^\\\z")]                                                   // an escaped backslash before it
    [InlineData("(?m)^a$", "(?m)^a$")]                                               // the end of each line is meant
    [InlineData("a$|(?m:b$)", "a$|(?m:b$)")]
    [InlineData(@"^\(?m:\d+$", @"^\(?m:\d+\z")]                                        // an optional bracket and then "m:", no option
    [InlineData("^[(?m:]$", @"^[(?m:]\z")]
    [InlineData(@"^[\w\-[]$", @"^[\w\-[]\z")]                                         // after an escaped - the [ opens no set
    public void A_Dollar_Is_The_End_Of_The_Text_On_The_Server(string pattern, string expected)
        => GeneratorTestHost.Run(GeneratorTestHost.Compile($$"""
                using Tarol.Validations;
                public readonly partial record struct A([Pattern({{SymbolDisplay.FormatLiteral(pattern, quote: true)}})] string Value);
                """)).Generated("A")
            .ShouldContain("Regex TarolPattern_Value_0 = new(" + SymbolDisplay.FormatLiteral(expected, quote: true) + ", ");

    [Fact]
    public void TVAL006_Construction_Outside_The_Value_Object()
    {
        var found = Of("TVAL006", """
            public readonly partial record struct Q([Range(1, 2)] int Value)
            {
                public static Q One => new(1);                       // inside: fine
            }
            public readonly record struct HandMade(int Value)          // hand-written Check, no rule attribute: its own constructor
            {
                public static void Check(HandMade value, ref ValidationErrors errors) { }
            }
            // Tatalu FB-F15.1-6: one context knows a value object, the type used through it does not reach one
            [JsonSerializable(typeof(Placed)), JsonSerializable(typeof(Unrelated))]
            public partial class BothJson() : JsonSerializerContext(null)
            {
                public static BothJson Default { get; } = new();
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Placed> Placed => null!;
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Unrelated> Unrelated => null!;
                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
            }
            public static class Use
            {
                public static string BothBad(Placed p) => JsonSerializer.Serialize(p, BothJson.Default.Placed);
                public static string BothFine(Unrelated u) => JsonSerializer.Serialize(u, BothJson.Default.Unrelated);
                public static Q Make() => new Q(500);
                public static Q Change(Q q) => q with { Value = 7 };
                public static HandMade Hand() => new HandMade(1);
            }
            """);

        found.Length.ShouldBe(2);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
        found.Select(Message).ShouldContain(m => m.Contains("'new Q(…)'", StringComparison.Ordinal));
        found.Select(Message).ShouldContain(m => m.Contains("'with' expression", StringComparison.Ordinal));
    }

    [Fact]
    public void TVAL006_Exempt_In_A_Static_Entry_Factory_Of_A_Validated_Change()
    {
        // C-13: the factory maps an event; the pipeline validates the change it returns before any read.
        var found = Of("TVAL006", """
            namespace Tarol.Changes { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class OnEventAttribute<T> : System.Attribute; }
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed record Won(int Amount);
            public sealed partial record Validated(Q Amount) : IValidatable
            {
                [Tarol.Changes.OnEvent<Won>]
                public static Validated From(Won e) => new(new Q(e.Amount));                         // exempt
                [Tarol.Changes.OnEvent<Won>]
                public static Validated Lambda(Won e) => new(((System.Func<Q>)(() => new Q(e.Amount)))());   // exempt (inside)
                public static Validated NotAnEntry(Won e) => new(new Q(e.Amount));                    // reported
            }
            public sealed record Unvalidated(Q Amount)
            {
                [Tarol.Changes.OnEvent<Won>]
                public static Unvalidated From(Won e) => new(new Q(e.Amount));                       // reported: nothing validates it
            }
            """);

        found.Length.ShouldBe(2);
        found.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).Order().ShouldBe([10, 15]);   // NotAnEntry, Unvalidated.From (line 0: usings)
    }

    [Fact]
    public void TVAL006_Exempt_In_A_Webhook_Factory_Of_The_Http_Entries()
    {
        // step 10: [Webhook] ships in Tarol.Changes.AspNetCore; the factory maps a foreign payload, the pipeline validates it.
        var found = Of("TVAL006", """
            namespace Tarol.Changes.AspNetCore { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class WebhookAttribute(string s, string t) : System.Attribute; }
            namespace Elsewhere { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class WebhookAttribute(string s, string t) : System.Attribute; }
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed record Paid(int Amount);
            public sealed partial record Validated(Q Amount) : IValidatable
            {
                [Tarol.Changes.AspNetCore.Webhook("payments", "paid")]
                public static Validated From(Paid p) => new(new Q(p.Amount));                       // exempt
                [Elsewhere.Webhook("payments", "paid")]
                public static Validated Foreign(Paid p) => new(new Q(p.Amount));                    // reported: not Tarol's attribute
            }
            """);

        found.Length.ShouldBe(1);
        found[0].Location.GetLineSpan().StartLinePosition.Line.ShouldBe(10);
    }

    [Fact]
    public void TVAL006_Exempt_In_A_Scheduled_Factory_Of_A_Job()
    {
        // step 14A: [Scheduled] ships in Tarol.Changes; the factory maps an occurrence, the pipeline validates the change.
        var found = Of("TVAL006", """
            namespace Tarol.Changes { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class ScheduledAttribute(string c) : System.Attribute; public sealed record JobOccurrence(int Day); }
            namespace Elsewhere { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class ScheduledAttribute(string c) : System.Attribute; }
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed partial record Validated(Q Amount) : IValidatable
            {
                [Tarol.Changes.Scheduled("0 2 * * *")]
                public static Validated From(Tarol.Changes.JobOccurrence o) => new(new Q(o.Day));    // exempt
                [Elsewhere.Scheduled("0 2 * * *")]
                public static Validated Foreign(Tarol.Changes.JobOccurrence o) => new(new Q(o.Day)); // reported: not Tarol's attribute
            }
            """);

        found.Length.ShouldBe(1);
        found[0].Location.GetLineSpan().StartLinePosition.Line.ShouldBe(9);
    }

    [Fact]
    public void TVAL006_Exempt_In_A_Consumer_Factory_Of_Messaging()
    {
        // step 11: [Consumes] ships in Tarol.Messaging; the factory maps another system's contract, the pipeline validates it.
        var found = Of("TVAL006", """
            namespace Tarol.Messaging { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class ConsumesAttribute(string c, int v) : System.Attribute; }
            namespace Elsewhere { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class ConsumesAttribute(string c, int v) : System.Attribute; }
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed record PaidV1(int Amount);
            public sealed partial record Validated(Q Amount) : IValidatable
            {
                [Tarol.Messaging.Consumes("billing.invoice-paid", 1)]
                public static Validated From(PaidV1 p) => new(new Q(p.Amount));                     // exempt
                [Elsewhere.Consumes("billing.invoice-paid", 1)]
                public static Validated Foreign(PaidV1 p) => new(new Q(p.Amount));                  // reported: not Tarol's attribute
            }
            """);

        found.Length.ShouldBe(1);
        found[0].Location.GetLineSpan().StartLinePosition.Line.ShouldBe(10);
    }

    [Fact]
    public void TVAL006_Exempt_In_A_Publication_Method_Of_Messaging()
    {
        // step 11B: a [Publishes<T>] method maps a committed event (its values were validated when it was raised) to a contract.
        var found = Of("TVAL006", """
            namespace Tarol.Messaging { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class PublishesAttribute<T>(string c, int v) : System.Attribute; }
            namespace Elsewhere { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class PublishesAttribute<T>(string c, int v) : System.Attribute; }
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed record Settled(int Amount);
            public sealed record SettledV1(Q Amount);
            public static class Publications
            {
                [Tarol.Messaging.Publishes<Settled>("artflow.settled", 1)]
                public static SettledV1 V1(Settled e) => new(new Q(e.Amount));                        // exempt
                [Elsewhere.Publishes<Settled>("artflow.settled", 1)]
                public static SettledV1 Foreign(Settled e) => new(new Q(e.Amount));                   // reported: not Tarol's attribute
            }
            """);

        found.Length.ShouldBe(1);
        found[0].Location.GetLineSpan().StartLinePosition.Line.ShouldBe(11);
    }

    [Fact]
    public void TVAL007_DataAnnotations_Attributes_Have_No_Effect()
    {
        var found = Of("TVAL007",
            "public readonly partial record struct Name([Length(1, 9)][System.ComponentModel.DataAnnotations.MaxLength(5)] string Value);",
            "public sealed partial record Cmd([property: System.ComponentModel.DataAnnotations.Required] string Text) : IValidatable;",
            "public sealed record PlainDto([System.ComponentModel.DataAnnotations.Required] string Text);");

        found.Length.ShouldBe(2);                                            // the plain DTO is Microsoft.Extensions.Validation's
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
        found.Select(Message).ShouldContain(m => m.Contains("Use Tarol.Validations.Length", StringComparison.Ordinal));
    }

    [Fact]
    public void TVAL008_An_Input_Member_The_Generator_Cannot_Validate()
    {
        var found = Of("TVAL008",
            "public sealed class Blob; public sealed partial record Cmd(Dictionary<string, int> Map, Blob Data, List<List<int>> Nested, int Count, string Text) : IValidatable;");

        found.Select(d => Message(d).Split('\'')[1]).ShouldBe(["Map", "Data", "Nested"], ignoreOrder: true);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void TVAL008_Not_For_A_File_Member()                        // Tarol.Files (FI-B): checked where it enters
    {
        var found = Of("TVAL008", """
            public sealed partial record Cmd(Tarol.Files.FileRef Photo, Tarol.Files.FileRef? Manual, Blob Data) : IValidatable;
            public sealed class Blob;
            """, "namespace Tarol.Files { public sealed record FileRef(System.Guid Id); }");

        found.Select(d => Message(d).Split('\'')[1]).ShouldBe(["Data"]);
    }

    [Fact]
    public void TVAL009_A_Same_Assembly_Context_Used_Directly()
    {
        var found = Of("TVAL009", """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            public readonly partial record struct Q([Range(1, 2)] int Value);
            public sealed record Placed(Option<Q> Total);
            public sealed record Unrelated(int Count);
            // What the System.Text.Json generator would add (it does not run in this test compilation).
            [JsonSerializable(typeof(Placed))]
            public partial class PlacedJson() : JsonSerializerContext(null)
            {
                public static PlacedJson Default { get; } = new();
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Placed> Placed => null!;
                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
            }
            [JsonSerializable(typeof(Unrelated))]
            public partial class UnrelatedJson() : JsonSerializerContext(null)
            {
                public static UnrelatedJson Default { get; } = new();
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Unrelated> Unrelated => null!;
                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
            }
            // Tatalu FB-F15.1-6: one context knows a value object, the type used through it does not reach one
            [JsonSerializable(typeof(Placed)), JsonSerializable(typeof(Unrelated))]
            public partial class BothJson() : JsonSerializerContext(null)
            {
                public static BothJson Default { get; } = new();
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Placed> Placed => null!;
                public System.Text.Json.Serialization.Metadata.JsonTypeInfo<Unrelated> Unrelated => null!;
                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
            }
            public static class Use
            {
                public static string BothBad(Placed p) => JsonSerializer.Serialize(p, BothJson.Default.Placed);
                public static string BothFine(Unrelated u) => JsonSerializer.Serialize(u, BothJson.Default.Unrelated);
                public static string Bad(Placed p) => JsonSerializer.Serialize(p, PlacedJson.Default.Placed);
                public static string AlsoBad(Placed p) => JsonSerializer.Serialize(p, typeof(Placed), PlacedJson.Default);
                public static string Good(Placed p) => JsonSerializer.Serialize(p, ValueObjectJson.Options(PlacedJson.Default));
                public static JsonSerializerOptions Composed() => new JsonSerializerOptions { TypeInfoResolver = PlacedJson.Default }.AddValueObjects();
                public static string Fine(Unrelated u) => JsonSerializer.Serialize(u, UnrelatedJson.Default.Unrelated);
            }
            """);

        found.Length.ShouldBe(3);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
        found.Select(Message).Count(m => m.Contains("ValueObjectJson.Options(PlacedJson.Default)", StringComparison.Ordinal)).ShouldBe(2);
        found.Select(Message).Count(m => m.Contains("ValueObjectJson.Options(BothJson.Default)", StringComparison.Ordinal)).ShouldBe(1);
    }

    // A stand-in for what the System.Text.Json generator adds (it does not run in this test compilation).
    private const string ContextBody = """
        {
            public NAME() : this(null) { }
            public NAME(JsonSerializerOptions? options) : base(options) { }
            protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
        }
        """;

    private static string Context(string name, string attributes) => "using System.Text.Json; using System.Text.Json.Serialization;\n" + attributes + "\npublic partial class " + name + " : JsonSerializerContext\n" + ContextBody.Replace("NAME", name, StringComparison.Ordinal);

    [Fact]
    public void TVAL011_A_Context_Of_The_Value_Objects_Assembly_Keeps_The_Fast_Path()
    {
        var found = Of("TVAL011", """
            using System.Text.Json;
            using System.Text.Json.Serialization;
            public readonly partial record struct Owner([Length(1, 100)] string Value);
            public sealed record OwnerChanged(Option<Owner> Owner);
            public sealed record Unrelated(int Count);
            """,
            // Tarol-Atlas upstream request 02: the default mode, written or not
            Context("DefaultJson", "[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]\n[JsonSerializable(typeof(OwnerChanged))]"),
            Context("NoOptionsJson", "[JsonSerializable(typeof(System.Collections.Generic.List<Owner>))]"),
            Context("SerializationJson", "[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]\n[JsonSerializable(typeof(OwnerChanged))]"),
            // an entry's own mode wins over the context's
            Context("EntryJson", "[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]\n[JsonSerializable(typeof(OwnerChanged), GenerationMode = JsonSourceGenerationMode.Default)]"),
            // not reported: metadata-only, no value object, or an entry made metadata-only
            Context("MetadataJson", "[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]\n[JsonSerializable(typeof(OwnerChanged))]"),
            Context("UnrelatedJson", "[JsonSerializable(typeof(Unrelated))]"),
            Context("MetadataEntryJson", "[JsonSerializable(typeof(OwnerChanged), GenerationMode = JsonSourceGenerationMode.Metadata)]\n[JsonSerializable(typeof(Unrelated))]"));

        found.Select(Message).Select(m => m[..m.IndexOf('\'', 1)].Trim('\'')).Order(StringComparer.Ordinal)
            .ShouldBe(["DefaultJson", "EntryJson", "NoOptionsJson", "SerializationJson"]);
        found.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning);
        found.Select(Message).ShouldAllBe(m => m.Contains("'Owner'", StringComparison.Ordinal) && m.Contains("GenerationMode = JsonSourceGenerationMode.Metadata", StringComparison.Ordinal));
        found.Single(d => Message(d).StartsWith("'EntryJson'", StringComparison.Ordinal)).AdditionalLocations.Count.ShouldBe(1);
        found.Single(d => Message(d).StartsWith("'NoOptionsJson'", StringComparison.Ordinal)).Properties[JsonContextModeAnalyzer.HasOptionsKey].ShouldBe("false");
    }

    [Fact]
    public void TVAL011_A_Context_In_Another_Assembly_Than_The_Value_Object_Is_Not_Reported()
        // Tarol.Options' Option<T> and the BCL's types are not this assembly's value objects
        => Of("TVAL011", Context("ForeignJson", "[JsonSerializable(typeof(Option<string>))]\n[JsonSerializable(typeof(System.Guid))]"))
            .ShouldBeEmpty();
}
