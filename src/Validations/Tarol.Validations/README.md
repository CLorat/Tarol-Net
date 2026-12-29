# Tarol.Validations

Rules declared once, on value objects. A bundled source generator turns a one-line `record struct` into a validated
value object, and validates every input (command, query, request) that uses it, collecting all field errors with their
input paths as a `Tarol.Results` `Invalid`. Native-AOT ready; the valid path allocates nothing.

## Install

```bash
dotnet add package Tarol.Validations
```

It brings `Tarol.Results`, `Tarol.Options` and `Tarol.StronglyTypedId`.

## 30 seconds

```csharp
using Tarol.Validations;

// the domain: every rule once, one line per concept
public readonly partial record struct Title([Length(3, 80)] string Value);
public readonly partial record struct Quantity([Range(1, 100)] int Value);
public readonly partial record struct Money([Range(Min = 0)] decimal Amount, Currency Currency);

// inputs: the types carry the rules
public sealed partial record AddLine(Id<Order> Order, Id<Product> Product, Quantity Quantity, Option<Title> Note) : IValidatable;

// edge or handler: parse before load
if (command.Validated() is Invalid invalid) return invalid;     // 400: Order: Required; Quantity: Range "1..100"; …
Result<Title> title = Title.Create(request.Title);              // Invalid { : Length "3..80" } or the value

// it still reads like the underlying value
int total = line.Quantity + 1;   string text = title.GetValueOrThrow();
```

What the generator writes for a value object: `Create(…) : Result<T>`, `Check(T, ref ValidationErrors)`, limit constants
(`Quantity.Min`, `Title.MaxLength`), and for one field a conversion to the field, `IComparable<T>` and `<`/`>`,
`ToString` (invariant), and a JSON converter that writes the bare value (`"quantity":3`). For an `IValidatable` record:
`Validate(ref ValidationErrors)`, used by `Validated()`.

## Rules

* **Rules**: `[Range]` (numbers; decimal bounds as strings, `Min =`/`Max =` for one side), `[Length]` (strings),
  `[Pattern]` (regex with a 100 ms timeout, run after the value's other rules; a timeout is a field error; `$` is the end of the text, as in JavaScript), `[Email]`, `[NotEmpty]` (blank text, `Guid.Empty`,
  `Id.Empty`), `[Count]` (arrays, `IReadOnlyList<T>`). Codes in `ValidationCodes`; limits in the error's detail. An enum needs no
  rule: as a constructor parameter of a value object or an `IValidatable` input, a number without a member is a `Format` error (JSON may write an enum
  as a number, or as `"Medium, Large"`, whose numbers are combined). Not checked: a `[Flags]` enum, an enum in an init-only property, and any
  input that is not `IValidatable`.
* **Custom rule**: `static void Validate(T value, ref ValidationErrors errors)` in the value object; it runs after the
  attribute rules when they passed.
* **The type decides what is required**: `Option<T>` (and `T?`) is optional and its value is validated when present;
  every other member is required (`null`, `Id<T>.Empty`, a missing string value object → `Required`).
* **Paths are input paths** in C# member names: `Lines[1].Quantity`, `Total.Amount`. One error per value (the first
  failing rule).
* **One run is bounded**: the elements of a list that fails its `[Count]` are not looked at, a run keeps 100 errors
  (`ValidationErrors.MaxErrors`), and all patterns of one input share 500 ms (`ValidationErrors.PatternBudget`; 1 ms more
  per match while nothing is refused), after which a further value is a `Pattern` error unmatched. The detail `Budget` marks an error without a verdict: the time ran out. In a rule of your own call `errors.Matches(regex, value)`, and end a loop
  over the input when `errors.Stopped`. Without a `[Count]` a list is still as long as the request allows.
* **Every member JSON can set is a constructor parameter.** An init-only property in the body of an input would be read without
  its rules, so it does not compile when it would need one (TVAL012).
* **Constructors trust, factories validate.** `new Quantity(500)` and JSON reading do not validate, so old events and
  snapshots always load under stricter rules; live code calls `Create` or `Validated()` (TVAL006 warns on `new`).
* **Name by concept, scoped by namespace**: `Bidders.Name` (3–60) and `Experts.Name` (3–120) are two types with plain
  names; a rule that only one request has (page size, search text) goes on that input's primitive parameter:
  `record SearchAuctions([Length(Max = 100)] string Text, [Range(1, 50)] int PageSize) : IValidatable`.

## JSON

The generated converter is on the type, which reflection and source-generated contexts **in other assemblies** see. A
source-generated context **in the same assembly** cannot see it (generators do not see each other's output) and would
write `{"value":40}`. Give such a context two things:

```csharp
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]   // TVAL011
[JsonSerializable(typeof(OrderPlaced))]
public partial class ShopJson : JsonSerializerContext;

var options = ValueObjectJson.Options(ShopJson.Default);                                                        // TVAL009
```

The default `GenerationMode` also generates a serialization fast path, which System.Text.Json takes even with these
options when a value object is reached through a type the context resolves itself (`Option<T>`, a list); it writes that
member with the context's own options as `{"value":40}`, and the event cannot be read back. On options you own:
`options.AddValueObjects()`.

## Diagnostics

| Id | Severity | Meaning |
|---|---|---|
| TVAL001 | Error | value object or input (or a containing type) not `partial` |
| TVAL002 | Error | generic or file-local type, or an input inheriting `IValidatable` that adds a member: name `IValidatable` again and declare `new Validate`, or `[JsonIgnore]` the member |
| TVAL003 | Error | rule attribute outside a record's primary constructor |
| TVAL004 | Error | rule does not fit the type (or is on a value-object / input member) |
| TVAL005 | Error | invalid rule arguments (`Min > Max`, a bound the type cannot hold, a pattern that does not parse) |
| TVAL006 | Warning | `new X(…)` / `with` on a value object outside it: use `Create` (not reported inside a static entry factory such as `[OnEvent<T>]` of an `IValidatable` change: the pipeline validates its result) |
| TVAL007 | Warning | DataAnnotations attribute on a value object or input: no effect |
| TVAL008 | Warning | input member type that cannot be validated (only `null` is checked) |
| TVAL009 | Warning | same-assembly source-generated context used directly: use `ValueObjectJson.Options` |
| TVAL010 | Warning | a `[Pattern]` a JavaScript `RegExp` reads differently (`\A`, `\z`, `(?>…)`, `(?i)`, …): browser clients check the same rule from OpenAPI's `x-tarol-rules` |
| TVAL011 | Warning | same-assembly context with value objects not metadata-only: its fast path writes `{"value":…}`; the code fix sets `GenerationMode = JsonSourceGenerationMode.Metadata` |
| TVAL012 | Error | a member of an input (or of a value object with several fields) that JSON sets outside the primary constructor (`{ get; init; }` in the body, inherited, `[JsonInclude]`) and that would need a check: declare it as a parameter, or `[JsonIgnore]` it (without `required`). A parameter needs its own default: `string Country = "DE"` |

## Not here

Aggregate invariants (`[Invariant]` methods returning `Result`) come with `Tarol.Primitives`; preconditions of a change
are guard clauses in the aggregate's behaviour returning `Result` (`now` as a parameter); permissions are
`Tarol.Security`. Validation never runs in event application, replay, snapshots or deserialization.

Licence: AGPL-3.0-only, see `LICENSE`; a commercial licence is available from the owner (`NOTICE`).
