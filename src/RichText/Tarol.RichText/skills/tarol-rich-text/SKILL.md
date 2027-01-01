---
name: tarol-rich-text
description: >-
  Use when an aggregate, a command, an event or a view of a Tarol application holds a formatted text: headings, lists, tables,
  pictures, links to the application's own things, blocks of its own. Covers FormattedText, TextPart, TextRun, TextRules, TextCheck
  (NewTargets, Check, ToDos), TextErrors.ToInvalid, TextComparer, TextWords (Plain, Search, Markdown), TextKind. Do not store HTML
  or Markdown, do not write a sanitizer or a diff, do not put names of linked things into a text, and do not change its JSON by hand.
---
# Formatted text (Tarol.RichText)

## Rules

1. **A text is a member like any other**: `FormattedText Text` (starts as `FormattedText.Empty`) or `FormattedText? Note` in an event, a
   command, a state, a view. Nothing to register; its JSON is the same whatever the application's `JsonSerializerOptions` are. It never
   changes: `With(parts)` makes a new one. `==` compares the normal form.
2. **`IValidatable` on the command isn't the check.** It refuses only a text of another version and one above 400,000 bytes. The rest depends on the
   field's `TextRules` and on the **stored** text: `TextCheck.Check` in the aggregate, with the text in the store as `stored`.
   Never pass `null` for `stored` when there is one: parts that aren't allowed any more would block every save.
3. **What isn't in `TextRules` is refused** in a new part: headings by rank (`Headings = [1, 2]`), lists, tables, pictures, bold, italic, web links,
   targets, styles and own kinds by name. What a stored part had may stay; `TextCheck.ToDos` lists it for whoever may change the text
   (its `known`: what is there and this reader may see, as in a save).
4. **Targets and pictures are looked up before the check.** `TextCheck.NewTargets(text, stored)` says which; load those that are there **and
   that this writer may see**, in one query, and pass them as `known`. More than `TextLimits.MaxNewTargets`: look none up, the check refuses it.
   A picture is `new TextTarget("image", fileId)`: known only if it belongs to this field, or this writer has just uploaded it
   (`IScopedFileStore.Usable`, skill `tarol-files`).
5. **Refuse a save over somebody else's**: the page sends the `Mark()` of the text it started from; compare it with the stored text's.
6. **A text never holds a name.** Send the names this reader may see beside it; `TextWords.Plain(text, names)` and `Markdown(text, names)` take
   a `TextNames`, and say `[asset]` where it answers `null`. `TextWords.Search(text)` leaves names out: an index is one for all readers.
7. **Compare on the server**: `TextComparer.Compare(before, after)` is a view's member as it is. It holds both texts, so take out first what this
   reader may not see, and say so. Nothing changed: `Changed` is 0 **and** `Rough` is `false`.
8. **Blocks of your own** are a `TextKind`, the same name on the page. `Targets(data)` gets data nobody has checked: never let it throw.
9. **An assistant or an import** builds a text with `FormattedText.Create(parts)` (ids may be left out) and goes through the same check.

## Example

```csharp
public partial class Procedure : AggregateRoot<Procedure>
{
    private static readonly TextRules Rules = new() { Headings = [1, 2], Lists = true, Bold = true, Targets = ["machine"], Max = 5_000 };

    public FormattedText Text { get; private set; } = FormattedText.Empty;

    public Result Write(FormattedText text, string from, IReadOnlySet<TextTarget> known)
    {
        if (from != Text.Mark())
            return Error.Conflict("Procedure.TextChanged");                   // somebody saved meanwhile
        if (TextCheck.Check(Rules, text, Text, known).ToInvalid("text") is { } invalid)
            return invalid;                                                   // 400: "text.wep004": ["Text.NotAllowed"]
        return text == Text ? Result.Success() : Raise(new TextWritten(text));
    }

    public sealed record TextWritten(FormattedText Text) : Event;
    private void On(TextWritten e) => Text = e.Text;
}

// the command loads the new targets with the aggregate (skill tarol-changes, ILoads<T, TData>)
var fresh = TextCheck.NewTargets(text, procedure.Text);
IReadOnlySet<TextTarget> known = fresh.Count <= TextLimits.MaxNewTargets ? await machines.VisibleTo(actor, fresh) : new HashSet<TextTarget>();

// a view, a search column, a comparison
var words = TextWords.Search(procedure.Text);
var markdown = TextWords.Markdown(procedure.Text, target => names.GetValueOrDefault(target.Id));
TextComparison changes = TextComparer.Compare(published, procedure.Text);     // changes.Changed parts are different

// a text made in code
var text = FormattedText.Create([
    new TextPart { Kind = TextPartKinds.Heading, Level = 1, Runs = [new TextRun { Text = "Receiving goods" }] },
    new TextPart { Kind = TextPartKinds.Number, Level = 1, Runs = [new TextRun { Text = "Scan at " }, new TextRun { Target = "machine", Id = id }] },
]);
```

## Common mistakes

| Mistake | Result |
|---|---|
| `Check(rules, text, null, known)` on a text that is stored | parts allowed once are refused: nobody can save any more |
| a new target that isn't in `known`: not there, or not for this writer | `Text.TargetUnknown` at the part, the same for both on purpose |
| all targets looked up, not only the new ones | a target deleted since blocks every save |
| a `TextPart` of kind `number` without `Level = 1` | `Text.Level`, detail `1..1`: an item has a level, a paragraph has none |
| two runs `Text` and `Target` in one `TextRun` | `Text.Shape`, detail `run`: exactly one of `Text`, `Target`, `Inline` |
| data with a wrong member in a kind of your own | `Text.Data` with the word its `Check` answered; an `Alt` other than `AltOf` says: `Text.Alt` |
| `With(…)` on a text of a newer version | `InvalidOperationException`; the check says `Text.Version` |
| `null` in the parts, or `Data` that is no object | `ArgumentException` from `Create`; `JsonException` when it is read |
| a long text and `AddEndpoints()` as it is | 413 above 64 KiB, before the check runs: `[Endpoint("PUT /…", MaxBody = 512 * 1024)]` on the command with the text |

## AOT

No reflection, `IsAotCompatible`. `FormattedText`, `TextPart` and `TextRun` have their own converters; list the record that holds them in your
`JsonSerializerContext`. OpenAPI names them with `x-tarol-type` and says with `x-tarol-import` that their types are in
`@clorat/tarol-richtext`.
