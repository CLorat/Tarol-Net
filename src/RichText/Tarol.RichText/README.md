# Tarol.RichText

Formatted text for [Tarol](https://github.com/CLorat/Tarol-Net): a value that an event, a command, a state or a view holds as a member.
Headings, lists, tables, pictures, links to your application's own things, and blocks of your own. It is stored as Tarol's own JSON: no
HTML, no Markdown, and no editor library's format. Native-AOT ready, no registration, no service.

The editor for it is `@clorat/tarol-richtext` (Tarol-Svelte), which supports current Chrome and Edge, on desktop and Android; others are not yet
tested. The server needs no browser: an import or an assistant writes a text through the same check.

## Install

```bash
dotnet add package Tarol.RichText     # brings Tarol.Validations and Tarol.Results
```

## 30 seconds

```csharp
// the member of an event, a command, a state, a view
public sealed record TextWritten(FormattedText Text) : Event;

// in the aggregate: may this text replace the stored one?
var errors = TextCheck.Check(rules, text, Text, known);       // [{ path: "wep004", code: "Text.NotAllowed", detail: "table" }]
if (errors.ToInvalid("text") is { } invalid)
    return invalid;                                           // 400, each error at its part: "text.wep004"

// what became of it
TextComparison changes = TextComparer.Compare(published, Text);
string words = TextWords.Search(Text);
```

## The form

```json
{"v":1,"parts":[
  {"id":"wep001","kind":"heading","level":1,"runs":[{"text":"Receiving goods"}]},
  {"id":"wep002","kind":"number","level":1,"runs":[{"text":"Check the "},{"text":"seal","bold":true}]},
  {"id":"wep003","kind":"image","level":1,"image":"0197a000-0000-7000-8000-0000000000aa","alt":"Hall 2"},
  {"id":"wep004","kind":"number","level":1,"runs":[{"text":"Scan at "},{"target":"machine","id":"0197a000-0000-7000-8000-000000000001"}]}
]}
```

A **flat list of parts**, each with an id that stays. `level` says how deep an item stands, and to which item a picture or a table belongs, so a step
can hold a table and the numbers go on. A target is a kind and an id, **never a name**: what a thing is called, and whether this reader may know,
is asked when the text is shown.

| Piece | What it does |
|---|---|
| `FormattedText` | always in **normal form**: one text, one JSON, the same bytes the page writes, whatever the application's JSON settings are. `Parse`, `Create`, `With`, `ToJson`, `Mark` (a short hash for "somebody saved meanwhile"), `IsFilled`, `==` |
| `TextPart`, `TextRun`, `TextRow`, … | records with the members of the form; `Unknown` holds what a newer version wrote, and it is written back |
| `TextRules` | what a field allows: heading ranks, lists, tables, pictures, styles, targets, own kinds, the most characters |
| `TextCheck` | `NewTargets` (what to look up), `Check` (a new text against rules and stored text), `ToDos` (what couldn't be written anew today) |
| `TextErrors` | the 26 codes, and `ToInvalid` |
| `TextComparer` | added, removed, moved, changed; words, looks, rows, columns and cells. It pairs by content before ids, so text cut and pasted is one that moved |
| `TextWords` | `Plain`, `Search` (without the names of targets), `Markdown` (for an assistant to read), `Numbers`, `Targets`, `Length` |
| `TextKind`, `TextKinds` | blocks and inlines of the application: name, data check, the words they say, what they lead to |

## Rules worth knowing

* **What is there may stay.** An unchanged part isn't checked again, and a changed one may keep what it had. So stricter rules lose nothing and block
  nobody. This is why the check needs the stored text.
* **Reading never refuses a text that was stored once.** Unknown kinds and members are kept on every level; a part that has one can stay, move or
  go, and is never changed. A text of a newer version is kept whole.
* **Only what somebody can see may be saved.** Control characters, direction marks, zero-width characters outside the scripts that need them and
  half characters are refused; so is any address but `http(s)` with a host and without a user, and `mailto`.
* **Markdown says only what the text is.** What a writer typed is escaped: no picture, no code, no rule comes from it.
* **Limits** (`TextLimits`): 200,000 bytes, 1,500 parts, 50 pictures, tables of 12 by 200. For a text at these limits the check takes about 4 ms and the
  comparison 5 to 20 ms; the worst text found takes the comparison 45 ms. What is too long to be compared word by word is shown as replaced (`Rough`).
* **Two texts are the same** when `Changed` is 0 and `Rough` is `false`. `Rough` alone says that something differs which this version can't name.

What isn't here: storing styles, the names and rights of targets, files (`Tarol.Files`; a picture is a file's id), a request's size, PDF.

The user guide is [docs/richtext](https://github.com/CLorat/Tarol-Net/blob/main/docs/richtext/README.md).
