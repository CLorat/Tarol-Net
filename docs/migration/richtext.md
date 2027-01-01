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
| Markdown escapes all a writer typed, and says bold as `<b>` where `**` isn't read | who may only link to the web must not get a picture into the text that is loaded from their server; an assistant must not take a sentence for code. The rules were tried with 100,000 random texts: CommonMark's reference parser gave every word, look, link, heading and item back; `marked` made no picture and no other address, and drew 54 of them differently (blanks at an item's end, `~~` right behind a bare web address) **[verified]**. Not tried: lines in a table's cells |
| `ToDos` takes the targets this reader may see, like `Check` | with "all that are there", the list would tell a writer which hidden thing still exists |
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
* A target that isn't there and one this writer may not see get the same answer, in `Check` and in `ToDos`.
* An unchanged part keeps a wrong level while what stands above it has the level it had: an import may have stored it unchecked. A part of an unknown
  kind may get another level only from 0 to one deeper than the part above.
* A web address needs a host: a letter or digit at its start or an address in brackets, no `%`, a port of five digits at most.
* Half a surrogate pair in text made by code is an `ArgumentException`, as it is a `JsonException` in JSON.
* A text of another version (`v` other than 1) is kept whole, counts as filled, can't be changed or saved over, and a comparison with it is `Rough`. So is one of
  two texts that differ beside their parts: nothing changed only when `Changed` is 0 and `Rough` is `false`.
* Several runs with one look become one, empty runs go, empty paragraphs at the end aren't part of the text: a text somebody opened and closed is equal.
* `ToString()` gives the number of parts and the mark. A command with a text can be logged.
* With any text that can be read, no function throws; own kinds are asked for `Targets` before their data is checked, and must not throw either.

## 5. Changes outside the new package

`Tarol.Changes.AspNetCore.Generators`: when the application references `Tarol.RichText`, `GeneratedOpenApi` gives `FormattedText`, `TextPart` and `TextRun`
`{"type":"object","x-tarol-type":"FormattedText"}`. Before, the schema of a type with a converter was empty, which a client reads as "anything". A
list of them has its `items`, and a nullable member with `= null` says `null` or the component, like one without a default. An application without the
package gets the same generated code as before (its snapshots didn't change **[verified]**).

`tarol-codegen` has to write `FormattedText`, `TextPart` and `TextRun` as types of `@clorat/tarol-richtext`: Tarol-Svelte's step.

Since then the types say it themselves: `[ClientType("Part", "@clorat/tarol-richtext")]` on `TextPart`, and the schemas have `x-tarol-import` beside
`x-tarol-type` ([plans.md](plans.md) §5). The package references `Tarol.Kernel` for it, which came with `Tarol.Validations` anyway.

## 6. Not in RT-A

* A limit of the request's size for one command. Since then: `[Endpoint(…, MaxBody = …)]` ([rest.md](rest.md) §35).
* Pictures: which file belongs to a field, a preview, the clean-up of the files of old versions. The check only asks `known`. Since then: files with a scope
  ([files.md](files.md) step FI-G); a preview isn't there.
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

`net11.0`, Release, four cores shared with other work; the minimum and the median of 60 runs **[verified]**. The machine was busy (load 17 to 27), so the
minimum says more. All texts but the last two are ones the check accepts, near the limit of 200 kB.

| Text | compare | allocated |
|---|---|---|
| `corpus/large/manual-1500.json`, 1,500 parts, every fifth changed | 9.5 / 15 ms | 11 MB |
| 1,000 sentences, all ids new, every fifth changed | 9.4 / 18 ms | 13 MB |
| 200 parts of 115 words, all ids and words new | 6.0 / 10 ms | 11 MB |
| 200 parts of 310 two-letter words, all ids new, the words in another order | **44 / 63 ms** | 26 MB |
| 1,500 parts of one word against 17 parts of 3,844 words | 6.1 / 12 ms | 11 MB |
| 1,500 parts, all ids and words new | 4.2 / 8.5 ms | 6 MB |
| one paragraph of 24,500 words, all new (`Rough`) | 17 / 40 ms | 21 MB |
| one paragraph of 990 words, all new: the largest table of word pairs | 20 / 40 ms | 10 MB |
| a table of 12 by 200, a cell in each row changed | 12 / 19 ms | 11 MB |
| 20,000 words in one run with a member of 1 kB nobody knows | 6.4 / 18 ms | 9 MB |
| the same with 100 kB | 9.4 / 16 ms | 13 MB |

The fourth row is the worst found. The review of the first version measured 750 ms for the fifth, and 50 s and 99 GB for the last, although this note
called 164 ms the worst: each old part was compared with each new one word by word, and the look of a run was written as JSON for each of its words. Now
a word costs only where both texts have it, and a look is written once. An answer is bounded too: more than 4 million characters of looks, or a table of
more than 10,000 cells (only a text nobody checked has one), is shown as replaced and `Rough`.

Reading `manual-1500.json` took 1.5 / 16 ms and checking it 4.3 / 14 ms, a table of 12 by 200 1.6 / 2.9 ms and 3.9 / 7.6 ms. That was measured before the
review; the check has since looked up one level more for each part.

## 10. Tests that were seen failing

264 lines of the package were broken one at a time, each once, and the tests run after each **[verified]**: every break is seen by at least one test. The
breaks are the author's and the reviewer's own choice, not every line there is. The review of the first version found twelve rules no test looked at; they
have one now, most as a shared sample, and so do six more that these breaks found.

The cases of the design that concern the server:

| Case | Test (`Tarol.RichText.Tests` unless named) |
|---|---|
| an unchanged part that isn't allowed any more is saved, a new one refused | `CheckTests.An_unchanged_part_…`; over HTTP `Changes.Tests` `Stricter_rules_Should_lose_nothing_…` |
| a changed table keeps its rows, a second one is refused | `CheckTests.A_changed_table_…` |
| a target or a picture the writer may not see: refused in the words for one that isn't there | `CheckTests.A_target_and_a_picture_…`; `Changes.Tests` `Another_tenant_s_machine_…` |
| something ticked beside an open text doesn't refuse its save, somebody else's save does | `Changes.Tests` `Somebody_else_s_save_…` |
| an old version keeps what it doesn't know on each level, and nobody changes such a part | `CheckTests.An_unknown_member_on_any_level_…`; `Changes.Tests` `An_event_of_a_later_version_…` |
| a picture and a table in a step, the numbers go on; two lists stay two | `WordsTests.Numbers_…`, `corpus/words.json` |
| what a writer types is no Markdown, `!` before a link no picture | `WordsTests.What_an_assistant_reads_…`, `A_sign_before_a_name_…`, `corpus/words.json` |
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
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"` | 3214 total, 0 failed; of them 306 in `Tarol.RichText.Tests` and 22 in `Tarol.RichText.Changes.Tests` |
| `eng/verify-packages.sh` | OK; `Tarol.RichText` holds `lib/`, `README.md`, `skills/tarol-rich-text/SKILL.md`; its consumer passes |
| Native AOT, every `*.AotSmoke` as `eng/aot-smoke.sh` does it, one after the other | 35 apps, 0 IL warnings, all checks pass natively; the checks that need a database, a broker or a search server were skipped by the apps themselves |
| PostgreSQL 17, by hand, before the review | 23 texts stored as `jsonb` and read back: each came in another order of members, each is the same text again |
| Integration tests | `Tarol.Changes.AspNetCore.IntegrationTests` 13 total, 0 failed: the only ones on a package this step changes. The others are CI's |
| Chrome, Edge, the editor | Tarol-Svelte's step |
