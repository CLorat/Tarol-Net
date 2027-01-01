# Formatted text

`Tarol.RichText` is a formatted text as a value: a member of an event, a command, a state or a view (step note
[migration/richtext.md](../migration/richtext.md)). The editor is `@clorat/tarol-richtext` in Tarol-Svelte; it supports current Chrome and Edge, on
desktop and Android, others are not yet tested. Both packages run the same samples
(`tests/RichText/Tarol.RichText.Tests/corpus`), so they agree on the form, the check and the words.

## Concepts

* **One form.** A text is `{"v":1,"parts":[…]}`: a flat list of headings, paragraphs, items, pictures, tables and blocks of the application, each with
  an id that stays. `FormattedText` is always in normal form. Page and server write the same bytes, so they count the same size and get the same
  `Mark()`. The application's `JsonSerializerOptions` can't change it.
* **Runs, not markup.** A line is a list of runs: text with its look, a target (`machine` and an id), or an own inline. There is no HTML, so nothing
  in a text can run on a page.
* **No names.** A text says what it leads to, not what that is called. Names and rights change, texts stay.
* **What a newer version wrote is kept**, on every level: `Unknown` holds it.

## Saving a text

1. **The command** has `FormattedText Text` and the mark the page started from. `IValidatable` refuses a text of another version, and one above
   400,000 bytes.
2. **Load** the aggregate, ask `TextCheck.NewTargets(text, stored)`, and load those that are there and that this writer may see. One query for all;
   more than 200 are never looked up. A change that loads two things is an `ILoads<T, TData>`.
3. **In the aggregate**: another mark than the stored text's is a conflict. `TextCheck.Check(rules, text, stored, known).ToInvalid("text")` is a
   refusal with each error at its part (`text.wep004`, `text.wep005/ra0001/ca0001`), or `null`.
4. **An equal text writes no event.** `==` compares normal forms.

`tests/RichText/Tarol.RichText.Changes.Tests/Domain.cs` is such an aggregate with its commands, views and a projection.

### What the check allows

What isn't in the field's `TextRules` is refused in a **new** part. A part equal to the stored one isn't looked at; a changed one may keep the kind, the
styles, the links and the targets it had. So when rules become stricter, or a target is deleted, nobody loses anything and
nobody is locked out. A wrong level that an import stored unchecked stays too, until something above it changes. `TextCheck.ToDos` lists what couldn't be
written anew today: something to do for who may change the text, never a refusal.

Tell a writer the same for a target that isn't there and one they may not see: `known` leaves both out, and the answer is `Text.TargetUnknown`. That holds
for `ToDos` as well: with everything that is there as `known`, the list would tell which hidden thing still exists. A report for somebody who may see
everything is another list, and is shown to nobody else.
**A picture** is known only when its file belongs to this field already, or when this writer has uploaded it and nobody else's field has it.
Otherwise somebody could show a picture of a closed field in an open one. [Files with a scope](../files/README.md#the-pictures-of-a-text-step-fi-g) answer
exactly that: `Usable(context, scope, ids, ct)` names the known ones.

### The request's size

A text at the limit has 200,000 bytes, and an endpoint reads 64 KiB by default (413 above). Give the command that takes the text a limit of its own; every
other command keeps the 64 KiB:

```csharp
[Endpoint("PUT /machines/{machine}/manual", MaxBody = 512 * 1024)]
public sealed partial record WriteManual(Id<Machine> Machine, FormattedText Text) : IChange<Machine> { … }
```

## Showing two versions

`TextComparer.Compare(before, after)` pairs the parts by what they say first, then by their ids. Text that was cut and pasted has moved, not been
removed and written again, and a table pasted from Word is the same table. For a changed line it says which words are gone and new, and which only look
different; for a table, its rows, columns and cells. Another web address or target is always "removed and added": who approves a text must see where
it leads now.

**Nothing changed** means `Changed` is 0 and `Rough` is `false`. `Rough` says that not everything is named: something was too long and is shown as replaced, a
text is of another version, or something a newer version wrote beside the parts changed. Say so to who approves.

The result is a record a view can return. It holds both texts: **take out what this reader may not see before you compare, and say so.**

## Blocks of the application

```csharp
public sealed class CheckItem() : TextKind("demo.check", TextKindPlace.Line)
{
    public override string? Check(JsonElement data)
        => data.EnumerateObject().All(m => m is { Name: "done", Value.ValueKind: JsonValueKind.True }) ? null : "done";

    public override string? AltOf(JsonElement data) => data.TryGetProperty("done", out _) ? "[x]" : "[ ]";
}

var kinds = new TextKinds(new CheckItem());
var errors = TextCheck.Check(new TextRules { Blocks = ["demo.check"] }, text, stored, known, kinds);
```

The name is the application, a dot and the kind; Tarol's own kinds never have a dot. A **line** has a text the writer edits, an **object** has none, an
**inline** stands in a line. The data is an object nobody else reads. `Alt` says in words what it is, for a search, an export and a
page that doesn't know the kind; `AltOf` makes sure the words fit the data. Remove a kind from the application and its blocks stay where they are; new ones are
refused.

## Words

| | |
|---|---|
| `TextWords.Plain(text, names)` | one line for each part, numbers and dots in front; for the clipboard, a notification, an export |
| `TextWords.Search(text)` | words only; **no names of targets**, because one index serves readers with different rights |
| `TextWords.Markdown(text, names)` | for an assistant. Targets are `[Name](machine:id)`, so an answer can refer to them. It isn't read back: an assistant writes parts. What the writer typed is escaped, so it makes no picture, code or rule; bold or italic between a sign and a letter is `<b>`, `<i>` |
| `TextWords.Numbers(parts)` | the numbers of the items, the same everywhere |

## In lists, logs and models

A `FormattedText` can be a member of a projection's row; it isn't a column to sort or filter by. Store `TextWords.Search(text)` for that.
`ToString()` says how many parts a text has and its mark, never what it says, so a logged command leaks nothing.

The change log (`Tarol.Audit`) keeps the before and the after of each member of an event: for a text, its whole JSON twice for every save. Leave a long text
out with `[property: NotAudited(Reason = "…")]` on the event's member; the events have it anyway, and `TextComparer` says better what changed.
