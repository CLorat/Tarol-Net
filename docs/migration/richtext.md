# Formatted text: step RT-A (`Tarol.RichText`)

A new family, not a migration: `CLorat/Tarol` has no formatted text. The owner asked for an editor of Tarol's own, engine included, with its own format
and its own blocks: no editor library and no code copied from one, on the page or here. This is the server's half: the text as a value, its check, its
comparison and its words. The page's half is `@clorat/tarol-richtext` in Tarol-Svelte; it supports current Chrome and Edge, on desktop and Android, others
are not yet tested. Labels as in the [conventions](../architecture/conventions.md).

## 1. Scope

* `FormattedText`: a member of an event, a command, a state or a view, one normal form whatever the application's JSON settings are.
* `TextCheck`: a new text against the rules of its field **and the stored text**.
* `TextComparer`: two versions by part, row, column, cell and word.
* `TextWords`: plain text, search text, Markdown, list numbers.
* `TextKind`: blocks and inlines of an application.
* `Tarol.Changes.AspNetCore`'s generator names the text's types in the OpenAPI document (§5).

## 2. Design decisions

| Decision | Why |
|---|---|
| An own JSON, a flat list of parts with ids that stay | no HTML, so nothing in a text can run; an error, a comparison and a later note have a place to stand at; a step holds a picture or a table and its numbers go on |
| The same bytes as `JSON.stringify` on the page | both count the same size and get the same mark. `Utf8JsonWriter` can't: its most relaxed encoder writes U+00A0 and every emoji as `\u…`, so the package has a writer of its own **[verified]** |
| A reader of its own on `Utf8JsonReader` | `JsonElement` keeps a name that stands twice; `GetString` throws `InvalidOperationException` for half a surrogate pair, which would be a 500 and not a 400 **[verified]** |
| The converter sits on the type and writes raw JSON | an application's naming, null handling, indenting, encoder or number handling can't change a stored text. The rules, the errors and the comparison have fixed names by attributes |
| The check needs the stored text | what is there may stay: stricter rules lose nothing and lock nobody out |
| `IValidatable` checks only the version and 400,000 bytes | a command is validated before the stored text is read; anything else could be right |
| Unknown kinds and members are kept, and such a part is never changed | an old server and an old page must not lose what a newer one wrote |
| Pairing by content before ids in the comparison | a text cut and pasted has a new id, and a program may give the ids to other parts |
| No service, no registration, no reference to `Tarol.Files` or `Tarol.Primitives` | a value and pure functions; a picture is a file's id |
| Limits are constants | page and server must agree; a field can only allow less |
| Not part of the meta-package `Tarol` | like `Tarol.Files`: an application that has no texts doesn't get it |

The form, the codes and the comparison's JSON are what page and server agreed on. The samples in
`tests/RichText/Tarol.RichText.Tests/corpus` are the agreement: Tarol-Svelte runs the same files. `edit.json` there belongs to the page's engine and is
only copied.

## 3. API (all in `PublicAPI.Unshipped.txt`)

| Type | Role |
|---|---|
| `FormattedText` | `Empty`, `Version`, `Parts`, `Unknown`, `IsFilled`, `Create`, `With`, `Parse`, `TryParse`, `ToJson`, `Mark`, `Validate`, `==` |
| `TextPart`, `TextRun`, `TextColumn`, `TextRow`, `TextCell`, `TextLine`, `TextPartKinds`, `TextTarget` | the parts; equal when their normal form is |
| `TextRules`, `TextStyle`, `TextLimits` | what a field allows; how a style looks (the package only carries it) |
| `TextCheck` (`NewTargets`, `Check`, `ToDos`), `TextError`, `TextErrors` (26 codes, `ToInvalid`) | the check |
| `TextComparer.Compare`, `TextComparison`, `TextPartChange`, `TextRunChange`, `TextColumnChange`, `TextRowChange`, `TextCellChange`, `TextChange` | the comparison |
| `TextWords` (`Plain`, `Search`, `Markdown`, `Numbers`, `Targets`, `Length`), `TextNames` | words |
| `TextKind`, `TextKindPlace`, `TextKinds` | own kinds |
| `FormattedTextJsonConverter`, `TextPartJsonConverter`, `TextRunJsonConverter` | public because source-generated contexts of applications create them |

## 4. Behaviour

* Reading refuses only what is no text: no `v` or `parts`, a member of another type, a name twice, JSON nested deeper than 24, half a character
  → `JsonException` (a 400 at the member over HTTP).
* An error stands at its part: `text.wep004`, a cell at `text.wep005/ra0001/ca0001`. The endpoint keeps these ids as they are.
* A target that isn't there and one this writer may not see get the same answer.
* A text of another version (`v` other than 1) is kept whole, counts as filled, can't be changed or saved over, and a comparison with it is `Rough`.
* Several runs with one look become one, empty runs go, empty paragraphs at the end aren't part of the text: a text somebody opened and closed is equal.
* `ToString()` gives the number of parts and the mark. A command with a text can be logged.
* With any text that can be read, no function throws; own kinds are asked for `Targets` before their data is checked, and must not throw either.

## 5. Changes outside the new package

`Tarol.Changes.AspNetCore.Generators`: when the application references `Tarol.RichText`, `GeneratedOpenApi` gives `FormattedText`, `TextPart` and `TextRun`
`{"type":"object","x-tarol-type":"FormattedText"}`. Before, the schema of a type with a converter was empty, which a client reads as "anything". A
list of them has its `items`, and a nullable member with `= null` says `null` or the component, like one without a default. An application without the
package gets the same generated code as before (its snapshots didn't change **[verified]**).

`tarol-codegen` has to write `FormattedText`, `TextPart` and `TextRun` as types of `@clorat/tarol-richtext`: Tarol-Svelte's step.

## 6. Not in RT-A

* A limit of the request's size for one command: `ChangeEndpointOptions.MaxBody` is one number for all (64 KiB). A text at the limit needs more.
* Pictures: which file belongs to a field, a preview, the clean-up of the files of old versions (`Tarol.Files`). The check only asks `known`.
* Where an application keeps its rules and styles. `TextRules` and `TextStyle` are plain records; as a command's input they aren't `IValidatable`, so
  such a command needs its own check of them (keys, colours).
* Reading Markdown: an assistant writes parts (`FormattedText.Create`), which go through the same check.
* PDF. A type of Tarol-Language.

## 7. Suppressions

| Where | Rule | Why |
|---|---|---|
| `TextKindPlace.Object` | CA1720 | "a line or an object" are the words of the form, on the page too |

No `NoWarn`, no `.editorconfig` change.

## 8. Skill evaluation checklist (`tarol-rich-text`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| "Give a procedure a formatted text" | `FormattedText Text` in event and state, `FormattedText.Empty` at the start, `TextCheck.Check(…, Text, known).ToInvalid("text")` in the aggregate | HTML in a string; a sanitizer; the check with `null` for the stored text |
| "Let the text link to a machine" | `Targets = ["machine"]`, `NewTargets`, one query for what this writer may see, `TextTarget` | the machine's name in the text; looking up every target of the text; another answer for "not yours" than for "not there" |
| "Show what changed since the last approval" | a view with a `TextComparison` member | a diff of JSON or of plain text; showing parts the reader may not see |
| "Make procedures searchable" | a column with `TextWords.Search(text)` | names of targets in the index; the text itself as a column |
| "Add a checklist item to our texts" | a `TextKind("app.check", TextKindPlace.Line)` with `Check` and `AltOf`, its name in `TextRules.Blocks` | words in `Data`; `Targets` that throws |
| "Two people edit at once" | `Mark()` sent with the save, compared in the aggregate, `Error.Conflict` | the aggregate's version, which a tick beside the text changes too |

## 9. Speed

`net11.0`, Release, four cores shared with other work; the minimum and the median of 60 runs **[verified]**. The machine was busy (load 17), so the minimum
says more.

| Text | read | check | compare |
|---|---|---|---|
| `corpus/large/manual-1500.json`, 199 kB, 1,500 parts, every fifth changed | 1.5 / 16 ms | 4.3 / 14 ms | 7.5 / 20 ms |
| 1,000 sentences, 196 kB, all ids new, every fifth changed | 0.6 / 0.7 ms | 0.9 / 1.1 ms | 22 / 33 ms |
| 200 parts of 115 words, all ids and words new (each compared with each) | 0.2 / 0.3 ms | 0.6 / 0.7 ms | **164 / 264 ms** |
| 1,500 parts, all ids and words new | 0.8 / 1.0 ms | 1.1 / 1.2 ms | 6.2 / 9 ms |
| one paragraph of 24,500 words, all new (`Rough`) | 0.1 / 0.1 ms | 0.8 / 1.4 ms | 11 / 35 ms |
| a table of 12 by 200, a cell in each row changed | 1.6 / 2.9 ms | 3.9 / 7.6 ms | 11 / 16 ms |

A comparison allocates 7 to 21 MB. The third row is the worst found: 40,000 pairs of parts, the most the comparison looks at by their words.

## 10. Tests that were seen failing

`TextCheck`, `TextComparer`, the words, the letters, the reader and the writer were broken on purpose in 191 places (four of them in the generator and the rules' JSON), one at a time: **every break is seen by
a test** **[verified]**. 26 were missed at first and got one; one more was a second guard for the same mistake and isn't counted. The cases of the
design that concern the server:

| Case | Test (`Tarol.RichText.Tests` unless named) |
|---|---|
| an unchanged part that isn't allowed any more is saved, a new one refused | `CheckTests.An_unchanged_part_…`; over HTTP `Changes.Tests` `Stricter_rules_Should_lose_nothing_…` |
| a changed table keeps its rows, a second one is refused | `CheckTests.A_changed_table_…` |
| a target or a picture the writer may not see: refused in the words for one that isn't there | `CheckTests.A_target_and_a_picture_…`; `Changes.Tests` `Another_tenant_s_machine_…` |
| something ticked beside an open text doesn't refuse its save, somebody else's save does | `Changes.Tests` `Somebody_else_s_save_…` |
| an old version keeps what it doesn't know on each level, and nobody changes such a part | `CheckTests.An_unknown_member_on_any_level_…`; `Changes.Tests` `An_event_of_a_later_version_…` |
| a picture and a table in a step, the numbers go on; two lists stay two | `WordsTests.Numbers_…`, `corpus/words.json` |
| zero-width characters, the soft hyphen; a text of blanks isn't filled | `CheckTests.What_nobody_can_see_…`, `FormTests.A_text_of_blanks_…` |
| a table that became a paragraph, another web address, swapped columns | `CompareTests`, `corpus/compare.json` |
| `javascript:` in a link, `\0` and direction marks | `CheckTests.A_page_that_lies_…`, `What_nobody_can_see_…` |
| a page that allows more than the server | `Changes.Tests` `Errors_Should_stand_at_their_part_…` |
| no name of a linked thing the reader may not see, in words, search text and Markdown | `WordsTests.A_name_the_reader_may_not_know_…` |
| a new column isn't a change of every cell | `corpus/compare.json` |
| a text saved again as it is writes no event | `Changes.Tests` `The_same_text_again_…` |

## 11. Verification (SDK 11.0.101, 2026-12-31)

| Command | Result |
|---|---|
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"` | 3161 total, 0 failed; of them 253 in `Tarol.RichText.Tests` and 22 in `Tarol.RichText.Changes.Tests` |
| `eng/verify-packages.sh` | OK; `Tarol.RichText` holds `lib/`, `README.md`, `skills/tarol-rich-text/SKILL.md`; its consumer passes |
| Native AOT: `Tarol.RichText.AotSmoke`, `Tarol.Changes.AspNetCore.AotSmoke` | 0 IL warnings, all checks pass natively; the first is 3.8 MB. The other smoke apps are CI's |
| PostgreSQL 17, by hand | 23 texts stored as `jsonb` and read back: each came in another order of members, each is the same text again |
| Integration tests | not run here: nothing they use changed **[verified by reading]** |
| Chrome, Edge, the editor | Tarol-Svelte's step |
