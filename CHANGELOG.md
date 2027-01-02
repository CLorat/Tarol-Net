# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [Semantic Versioning](https://semver.org/) and are taken from git tags (`v1.2.3`) by MinVer.
Generator diagnostics are tracked per generator in `AnalyzerReleases.Shipped.md` / `Unshipped.md`.

## [Unreleased]

### Changed

* `Tarol.Plans`: `PlaceCheck.ToDo` and `PlaceCheck.Check` look at all the plans of a thing that is passed several times, e.g. a building with a drawing of its rooms and one of its network. The first one decided, so a place on a
  sheet of the second was `Place.SheetGone`. If none has the place, the answer is the most that can be said: beside the picture, then the sheet is gone, then another kind. Upgrade: none; who passes each thing once sees no change, and an application
  that put the sheets of both plans into one `PlanOf` can pass two ([migration/plans.md](docs/migration/plans.md#11-several-plans-of-one-thing)).

## [0.8.0]

Tarol is in beta: 0.8 says that the event store, changes, lists, access, files and the generators are used by real applications,
and that the API may still change before 1.0. The first pre-release is `0.8.0-beta.1`, in lockstep with Tarol-Svelte and
`@clorat/tarol`. Nothing breaks against `0.1.0-preview.36`: upgrading is changing the version.
`0.8.0-beta.2` makes a seed run once and be recorded, refuses or reports an in-memory store outside Development, renews
the lease of a running reaction, and checks the caller's grant before it reads the request (upgrade: PostgreSQL store schema
version 7, additive, the table `seeds`; a caller without a grant gets 403 where a broken request got 400, 404 or 422; a seed
that stopped half-way is refused at the next start; `/health/tarol` has the entry `tarol-store`).
`0.8.0-beta.3` is the same code as `0.8.0-beta.2`, cut for tarol-svelte `0.8.0-beta.3` (the outbox sends a change stored while
a send is running, CLorat/Tarol-Svelte#141) and `@clorat/tarol` of the same version (lockstep; upgrade: none).
`0.8.0-beta.4` closes five security findings of high severity. **Upgrade every application**, and read this first:
rebuild it, because part of the fixes is in generated code (a row endpoint that was not rebuilt answers 500); stop the old
instances of an application that consumes from RabbitMQ before the new ones start; `MapChanges` now throws when a registered
row rule can never run; the projection hosts create the table `projection_quarantine`, so their database role needs the right
to create it or the script run first; text that starts with `tdp1.` and the character U+0000 are refused with 400.
`0.8.0-beta.5` is the same code as `0.8.0-beta.4`; it is the first release with an SBOM (lockstep; upgrade: none).
`0.8.0-beta.6` closes the findings of medium severity in the packages. **Upgrade every application, and replace all of its processes**; the section below says what breaks.
`0.8.0-beta.7` is the same code as `0.8.0-beta.6`, cut for `@clorat/tarol` `0.8.0-beta.7`, which ships the licences of what it bundles
(lockstep; upgrade: none).
`0.8.0-beta.8` is the same code as `0.8.0-beta.7`; it is the first release meant for nuget.org too (upgrade: none).
`0.8.0-beta.9` adds to the test kit of reactions what the generated tests of `@clorat/tarol` `0.8.0-beta.9` need (upgrade: none).
`0.8.0-beta.10` keeps a service that does not answer from holding up the other reactions, effects and timeouts of its host,
and records the application a change came through (upgrade: PostgreSQL store schema version 9 and a column in the audit tables, additive).
`0.8.0-beta.11` is the same code as `0.8.0-beta.10`, cut for tarol-svelte and Tarol Lens `0.8.0-beta.11`: parts of a page in browser windows
of their own, and a movable divider (lockstep; upgrade: none).
`0.8.0-beta.12` is the same code as `0.8.0-beta.10`, cut for tarol-svelte and Tarol Lens `0.8.0-beta.12`: any page of an app in a browser
window of its own, and Tarol Lens starting at once on a large model (lockstep; upgrade: none).
`0.8.0-beta.13` can ask for a fresh sign-in, a second factor or a code by e-mail before a change, keeps the users' profiles sealed and **forgets
users not seen for 365 days**, and has technical settings an administrator changes in the application (upgrade: PostgreSQL store schema
version 10, additive; an `IUserNames` of your own has new members, see below).
`0.8.0-beta.14` fixes projections with rollups that start for the first time at the same moment (upgrade: none).
`0.8.0-beta.15` shows a change in its lists within milliseconds also while other transactions are open, never calls a new list current too early,
and takes a left-out `Option<T>` as none (upgrade: **rebuild the application**; an enum value without a member is refused where it was stored; a new
list, change log or search index answers 503 until older open transactions have ended; a page that doesn't know a new optional member clears it).
`0.8.0-beta.16` searches a list by part of a text, loads several aggregates in one trip, and knows in the change log which item of a list an event is
about (upgrade: the audit tables get the column `item` at the start, so the database role must own them; an `IAuditStore` or `IReadModelStore<TRow>`
of your own has something new to do, see below).
`0.8.0-beta.17` has formatted text with its pictures (`Tarol.RichText`, files with a scope), gives a command its own limit of its request's size, and shows
the rows of one save in the change log in the order of its events (upgrade: the tables `scoped_files` and `scoped_file_chunks` appear at the first start of
an application that stores files in PostgreSQL; an earlier version never touches them).
`0.8.0-beta.18` says where something is: drawings and places on them (`Tarol.Plans`), which the model's types `PlanSheets` and `PlaceOnPlan` and the
default pages use (upgrade: rebuild).
`0.8.0-beta.19` receives uploads in little memory, so that slow senders hold nobody up, refuses a misspelt member inside a nested record, and no longer
reads a stored state from before a new version of an event (upgrade: rebuild; give the temporary directory 320 MiB for uploads; check the pages that send
nested records back; with an event in version 2 or above run `RebuildStates<T>()` for its aggregates before the first requests).

### In 0.8.0-beta.19

#### Added

* `Tarol.Files`: uploads keep memory small, and a slow sender holds up nobody who uploads beside it. `Put` receives the body into a temporary file (encrypted, without a name, gone also when the process is killed) and only then checks, cleans and seals one picture at a time in buffers that are
  used again. In a container of 256 MB, bursts of ten pictures of 10 MB stored 11 of 60 before and all of them now; beside a phone at 50 kB/s a quick upload takes 0.1 s. `LimitUploads(o => …)` sets the numbers (`UploadOptions`). One caller has at most 16 of the
  32 places (`MaxReceivingPerCaller`), so it can't keep the others out; 32 slow senders of several callers can, for as long as they send.
  **Upgrade**: give the temporary directory room for 32 uploads at once (320 MiB with files of 10 MiB), or set `MaxReceiving` or `Directory`; a `tmpfs` counts as memory. With a read-only root and no directory the uploads stay in memory, and only about four of 10 MiB at once in 256 MB. Expect more than 32 slow phones at once: raise `MaxReceiving`. An application's own semaphore around `Put` can go. More than 32 at once wait, 64 of them and 10 seconds at most; the others
  get 503 `File.Busy` with `Retry-After`; rebuild, and generate the client again, which then knows the code ([migration/files.md](docs/migration/files.md#files-step-fi-h-uploads-that-keep-memory-small-2027-01-01)).
* `Tarol.Changes.AspNetCore`: `MapTarolScopedFiles(pattern, scope)` maps the routes to upload and read the files of a scope. The application's question of rights is asked before the store and before `If-None-Match`; not allowed, unknown and another
  scope's are one 404.

#### Changed

* `Tarol.Changes.AspNetCore`: **a member that a record inside an input doesn't have is 400 `Unknown` at its path** (`frame.widht`), in any depth, in lists and dictionaries. It was left out without a word: a misspelt one answered 204 and stored nothing. Beside the command's own
  members it is still left out. Records with a converter of their own are theirs to judge; `[JsonExtensionData]` or `[JsonUnmappedMemberHandling(Skip)]` takes any. A member with `[JsonIgnore]` is refused too; one that is only read (computed) is still left out. **Upgrade**: rebuild, and check the pages that send a nested record back with members only the view
  has. During an update a page that sends a nested member one of the servers doesn't know gets 400 from it instead of losing the value. `ChangeEndpointOptions.UnknownMembers = UnknownMembers.Ignored` brings the old behaviour back, `Refused` is strict for the
  command's own members too ([migration/rest.md](docs/migration/rest.md) §36).

#### Fixed

* `Tarol.Primitives`: an aggregate loaded from its stored state kept the old value when a new version of an event (`[EventType("…", 2)]`) is upcast to another value and no field changed;
  lists and replays showed the new one, and `RebuildStates` passed it over. `StateSchema` now also follows the versions of the events of the aggregate and its entities. Upgrade: rebuild.
  Aggregates whose events are all in version 1 keep their states. The others load by replay once, until each stream's next commit: run `RebuildStates<T>()` before the new version takes
  requests to avoid slow first loads. Check first that every version above 1 has its upcasters: a forgotten one was hidden by the stored state, now the load throws. Two versions of an
  application on one database load the right state, only slower; the older one refuses a stream with an event version it doesn't know. A `[Unique]` key whose value an upcast changes is claimed by
  the version that committed last: don't let both write, and run `RebuildUniqueClaims<T>()` when the old one is gone. Projections, search, the change log, unique keys and a person's export still keep what they were
  built from: what to do for each is in [migration/persistence.md](docs/migration/persistence.md) §46.
* `Tarol.Files.Npgsql`: `SweepNpgsqlFiles` read the stored states as they are, also those of another version of the model, which a load replays. A file that only the replayed state names, by an upcast or a new member,
  was deleted. A tenant with such a state now keeps all its files. Upgrade: after every change that gives an aggregate another `StateSchema`, run `RebuildStates<T>()`, or the sweep deletes nothing for the tenants that still
  have an old state (it logs a warning with the stream type). A type that never holds a file goes into `StreamTypesWithoutFiles`. Who calls `NpgsqlBlobStore.Sweep` or `SweepBlockers` passes
  `EventCodec.StateSchemas`; without it they work as before ([migration/files.md](docs/migration/files.md#the-sweep-keeps-the-files-of-states-of-another-version-of-the-model-n-69-2027-01-01)).
* `Tarol.Messaging` (documentation): messages leave in version order per stream **and contract**; those of two contracts of one stream leave in any order, as before
  ([migration/messaging.md](docs/migration/messaging.md) §44).

### In 0.8.0-beta.18

#### Added

* `Tarol.Plans`: where something is. `PlanSheets` are the drawings of a thing (a floor plan, the sides of a trailer), `PlaceOnPlan` is a point on one of them and
  belongs to the record of what stands there; both are members of an event, a command, a state or a view with one JSON whatever the application's settings are. `PlanCheck`
  checks a new plan against its field's rules, the stored plan and the files, and takes each picture's size from its file; `PlaceCheck` says whether a place counts, and why
  not; `PlanChanges` what happened between two versions. Guide: [docs/plans](docs/plans/README.md), note: [migration/plans.md](docs/migration/plans.md). Upgrade: none.
* `Tarol.Kernel`: `[ClientType("Colour", "@shop/colours")]` on a type that a converter of its own writes and that the client has in an npm package. The OpenAPI document
  names such a type with `x-tarol-type` and, new, `x-tarol-import: {"name", "from"}`. `Tarol.Changes.AspNetCore`'s generator finds the marked types of the application and its
  references: the fixed list of `Tarol.RichText`'s types is gone. An application without a marked type gets the same document; one with
  `Tarol.RichText` the same `x-tarol-type` values. Upgrade: none; a `tarol-codegen` that doesn't know `x-tarol-import` ignores it.

#### Fixed

* `Tarol.Changes.AspNetCore`: an input's record with a `[JsonConverter]` (or `[ClientType]`) of its own is read by that converter alone. The binder looked in its JSON for the record's C#
  members, in the application's naming, and refused what the converter reads with `Required`. Upgrade: rebuild. What such a converter refuses, a missing member too, is now `Json`
  at the input's member; no other input changes.
* `Tarol.Changes.AspNetCore`: two applications in one process (tests, mostly) each have the JSON names of their own options. The generated code kept the names of the first one, so
  a second one with another naming refused its own members as missing. Upgrade: rebuild; nothing changes for one application in a process.

### In 0.8.0-beta.17

#### Added

* `Tarol.RichText`: a formatted text as a member of an event, a command, a state or a view. `FormattedText` is a flat list of parts with stable ids
  (headings, lists, tables, pictures, links to the application's own things, blocks of its own) in one normal form whatever the application's JSON settings are;
  `TextCheck` checks a new text against its field's rules and the stored text, `TextComparer` compares two versions by part, row and word, `TextWords` gives plain
  text, search text and Markdown. The page's half is `@clorat/tarol-richtext`. Guide: [docs/richtext](docs/richtext/README.md), note:
  [migration/richtext.md](docs/migration/richtext.md). Upgrade: none.
* `Tarol.Changes.AspNetCore`: the OpenAPI document of an application that references `Tarol.RichText` names `FormattedText`, `TextPart` and `TextRun` with
  `x-tarol-type`. Others get the same generated code as before.
* `Tarol.Changes.AspNetCore`: a command, creation or operation can have its own limit of its request's size, `[Endpoint("PUT /…", MaxBody = 512 * 1024)]`,
  in place of `ChangeEndpointOptions.MaxBody` (64 KiB for all). With files it is the limit of the `input` part. A lower limit of the server is raised for these
  requests. Every other command stays as it is. Upgrade: none ([migration/rest.md](docs/migration/rest.md) §35).
* `Tarol.Files`, `Tarol.Files.Npgsql`: files with a scope, for pictures that are uploaded while a text is written. `IScopedFileStore`: the
  application names the scope and asks who may read it; a file of another scope answers like one that isn't there; until an event keeps a file (in the
  event's transaction) only its uploader reads and uses it, and it is deleted after 7 days (`Expiry`); a kept one is never deleted by time. Each module says what its
  events keep, `services.KeepFiles<TAggregate, TEvent>(…)`; the host calls `AddScopedFiles()` once and doesn't start without it. `Put`, `Usable` and `Open` say how large a
  picture is shown (`PictureSize`), as the server read it from the file. `IFileStore` and
  the sweep are as before. PostgreSQL gets the tables `scoped_files` and `scoped_file_chunks` at the first start; with `ensureSchema: false` run
  `Script()` again before `AddScopedFiles`; an application without it needs no run. Nothing deletes a whole scope: read the ids from the events before you delete those.
* `Tarol.Files`: `FileRules.Pictures` and `FileRules.Picture`: a JPEG, PNG or WebP names at most 25 million pixels (`MaxPixels`), and the camera's data (place, time,
  maker, comments) is removed before it is stored, without drawing the picture anew; its turning stays. `FileRules.Photos` stores as before.
* `Tarol.Changes.AspNetCore`: `ChangeEndpoints.WriteScopedFile` answers a GET with such a file: `private, no-cache`, `ETag`, `nosniff`, sandbox.
* `Tarol.Persistence`, `Tarol.Persistence.Npgsql`: what a package writes in a commit, `IInMemoryCommitPart` and `INpgsqlCommitPart`, with the events or not at all.
  Notes: [migration/files.md](docs/migration/files.md) step FI-G, [migration/persistence.md](docs/migration/persistence.md) §45. Upgrade: none.

#### Changed

* `Tarol.Audit`: the rows of one save come in the order of its events (the log is newest first: the last event on top, an event's fields in the order of its members).
  They came in any order, because their ids were a hash. Upgrade: none; rows that exist keep their place until `a.Version` is raised
  ([migration/audit.md](docs/migration/audit.md)).

### In 0.8.0-beta.16

#### Added

- `IAggregateReader.Load(ids, …)` loads several aggregates of one type in one trip to PostgreSQL (Tarol.Persistence). It has a default, so a reader of your own compiles.
  A `cref` to `IAggregateReader.Load{T}` must name its parameters now ([docs/migration/persistence.md](docs/migration/persistence.md) §44).
- The change log knows the items of a list inside an object: `[AuditItem]` on the member that names one (Tarol.Primitives), `item` on the rows, `?item=` and `AuditQuery.Item`
  (Tarol.Audit). A field was compared with whichever item came before it. TPRM038 reports an item that is personal. After marking, raise `a.Version`
  ([docs/migration/audit.md](docs/migration/audit.md)).
- A list is searched by part of a text: `[Contains(nameof(Row.Name), nameof(Row.Key))] string? Q` on its query record, `ListQuery.Texts` in code (Tarol.Queries). Upper and lower
  case are equal, in every language; at most 100 characters. PostgreSQL must be built with ICU for it. An `IReadModelStore<TRow>` of your own applies `ListQueryPlan<TRow>.Texts`
  ([docs/migration/queries.md](docs/migration/queries.md) §36).

#### Changed

- **Every event leaves a row in the change log**, also one that repeats every value; it was lost. So a history has more rows, without a field and with the event's name. Past
  events get theirs when `a.Version` is raised. The audit tables get the column `item` at the start, which needs their owner. An `IAuditStore` of your own stores `Item` and
  deletes `AuditBatch.RemovedValues` ([docs/migration/audit.md](docs/migration/audit.md)).
- `RunOnce` and `CatchUp` of a projection, search or change log host wait for a batch of the same host that runs (Tarol.Queries). A `CatchUp` beside the running loop could handle
  events twice.

### In 0.8.0-beta.15

Rebuild the application: the two fixes in Tarol.Validations, the one for U+0000 in a range over a text, and the left-out `Option<T>` are in generated code. A client generated anew passes `kind` of the change log as an array.

#### Added

- The change log lists several kinds at once: `?kind=Created&kind=Changed&kind=Removed`, `AuditQuery.Kinds` (Tarol.Audit). A history of changes asks for them,
  because refused calls, as many as anyone sends, could fill the page and hide every change. One `kind` works as before
  ([docs/migration/audit.md](docs/migration/audit.md)).
- `IEventFeed.Head`: the position of the newest commit, also of one an open transaction still holds back (Tarol.Persistence), and `IFeedSignal.Notifies`
  (Tarol.Queries). Both have a default ([docs/migration/queries.md](docs/migration/queries.md) §35).

#### Changed

- A new list, change log or search index answers 503 until it also has the events that an open transaction of the PostgreSQL server held back when it came to the end of
  the feed; it was "current" without them. So a long transaction, in whatever database, delays the first start of a new version, and `CatchUp` can return while it still builds.
- A write that would take a current list, change log or search index back to `building` is refused, as one from an older position is: with two runners (`SingleRunner = false`)
  a list that answers cannot go back to 503. A store or an `ISearchCheckpoints` of your own should do the same ([docs/migration/queries.md](docs/migration/queries.md) §35).
- An `Option<T>` member that the JSON body of a change, a creation or an operation leaves out is none, in nested records and lists too (Tarol.Changes.AspNetCore); it was
  400 `Required`, only `null` was none. So a page that doesn't know a new optional member clears it
  ([docs/migration/rest.md](docs/migration/rest.md) §34).
- An enum value without a member (`"kind": 99`, or `"Medium, Large"` when the combined number has none) is refused with the code `Format` (Tarol.Validations); it was
  stored. Checked are the constructor parameters of a value object and of an input that is `IValidatable`; any other input is not checked, as before. A number that
  names a member is still read, and a `[Flags]` enum is not checked. An enum that has no member 0 is now refused when JSON leaves it out.
- `$` in a `[Pattern]` is the end of the text, as in JavaScript (Tarol.Validations): the server accepted `"12345\n"` for `^\d{5}$`. The pattern a client gets is unchanged
  ([docs/migration/validations.md](docs/migration/validations.md)).

#### Fixed

- A list no longer misses the word of a commit that lands while its projection reads the feed (Tarol.Queries): the row came with the poll, up to 1 s late.
- With `NotifyFeed`, a list has a row that a short transaction held back within milliseconds after it ended, not with the next poll of 1 s (Tarol.Queries).
- The character U+0000 in a filter, a set or a range of a list, in a search text, in the change log's `actor`, `streamType` or `field`, and in a made-up cursor
  of a list sorted by a text, is 400; it was 500 on PostgreSQL. The same for `name` of the admin entry's dead letters (Tarol.Operations), an `id` of `GET /users`
  and the delivery id of a webhook (Tarol.Changes.AspNetCore).
- `POST /sign-in-codes` and a webhook's delivery whose JSON holds half a surrogate pair (`"\ud800"`), and a delivery whose `version` is not a whole number, are 400;
  they were 500 (Tarol.Changes.AspNetCore).
- `GET /search` with an `after` that is not Base64Url is 400, as any other cursor that is not valid; it was 500 (Tarol.Search).
- Hosts that start together on a new database no longer log or fail with `23505` for the table `projections` or for a schema that does not exist yet
  (Tarol.Queries.Npgsql, Tarol.Audit.Npgsql, Tarol.Search.Npgsql): the script takes the preparation's lock itself.
- Hosts that add the column `client` to an older change log at the same time no longer deadlock (`40P01`, Tarol.Audit.Npgsql).
- A change log, a search index or a list whose tables are complete starts while another list fills a new column; it no longer waits for that list's lock.
- The OpenAPI document of an application that uses `DateOnly` or another plain type only inside `Option<T>` no longer answers 500 (Tarol.Changes.AspNetCore).
- Documented: an open transaction in any database of the PostgreSQL server holds the feed back, and automatic preparation can give a filtered page a bad
  generic plan (Tarol.Persistence.Npgsql).

### In 0.8.0-beta.14

#### Fixed

- Projections with rollups that start for the first time at the same moment no longer fail with `23505` on `pg_class_relname_nsp_index`
  (Tarol.Queries.Npgsql): the rollups' indexes are created under the same lock as the tables.

### In 0.8.0-beta.13: signing in again for a change, users' profiles, technical settings

#### Added

- `roles.FreshSignIn<TChange>(maxAge, secondFactor)`: a change or operation for which the person signed in just now, with a second factor
  or without (Tarol.Security). Refused with 401 and the challenge of RFC 9470; needs `auth_time` (and `amr`) in the access token. See
  [rest.md §32](docs/migration/rest.md). `FreshSignIn<TChange>(maxAge, "hwk", "mfa")` names the factors one change accepts.
- One-time codes by e-mail (Tarol.Changes.AspNetCore), for an identity provider without a second factor: `AddSignInCodes()` with `AddSmtpMail()`
  or your own `IMailSender`, for the changes that name the factor `email`. See [rest.md §33](docs/migration/rest.md).
- The users directory keeps user name, e-mail address, first and last name beside the name, sealed under a key of each user when the store has a
  key store. `UserNameOptions.ProfilePolicy` says who sees them in `GET /users`. See [client-contract.md §37](docs/migration/client-contract.md).
- Technical settings an administrator changes while the application runs (`AddAdminSettings()`): after how many days unseen users are forgotten, and
  the mail server with a test e-mail. `GET`/`PUT {prefix}/settings` and `POST {prefix}/settings/test` of `MapTarolAdmin`. The configuration gives the
  defaults. See [operations.md §21](docs/migration/operations.md).

#### Changed

- **Users nobody saw for 365 days are forgotten** (`AddUserNames`; `UserNameOptions.ForgetAfter`, `Tarol:Users:ForgetAfterDays`, 0 = never): the row
  and the key go, and what they did shows their id. Needs a job host. The time starts with the upgrade.
- Upgrade: PostgreSQL store schema version 10, additive (columns of `user_names`, the tables `sign_in_codes` and `settings`). An `IUserNames` of your own implements
  `Record(tenant, UserProfile, ct)`, `Profiles` and `ForgetUnseen`.

### In 0.8.0-beta.10: a slow call holds up only itself, and the application of a change

- The reaction worker no longer waits for a slow row (Tarol.Sagas). An effect whose service did not answer held back what was claimed
  with it, and four such calls held back every reaction, publication, effect and timeout of the host. A row that takes longer than
  `ReactionOptions.SlowAfter` (new, 250 ms) now goes on beside its worker; while a reaction or effect stays that slow, `Workers` (4)
  of its rows run at once per process and everything else goes on without it. The metric `tarol.reactions.slow` counts them.
- `IOutbox.Claim(OutboxClaim)` claims one reaction's rows or leaves some out (Tarol.Persistence, both stores). An outbox of your own
  compiles unchanged.
- Every change records the application it came through (`OperationContext.Client`): the client id in the caller's token (`client_id`, else
  `azp`, else `appid`; `ChangeEndpointOptions.Client` for another rule). The change log shows it (`AuditEntry.Client`, `client` in
  `MapAudit`'s answer), so a history can say that a person changed something through an assistant. It never decides access. Upgrade:
  PostgreSQL store schema version 9 and a column in the audit tables, both additive; with `SchemaMode.VerifyOnly` run the scripts first.
  Changes made before have no application.

### In 0.8.0-beta.9: tests of people and of the order of reactions

- `ReactionTest` decides access and runs reactions one by one (Tarol.Sagas): `At(now, reactions, ReactionTestOptions)` with an
  `Authorization`, and `When(change, actor, ChangeOptions)` for a change by a principal, as `ChangeTest` has them; `Waiting()` lists
  the rows that are due and have not run, and `Run("IssueInvoice")` runs one reaction's due rows and leaves the others, and what it
  causes, waiting. The generated tests of `@clorat/tarol` use them for `person`, `then waits` and `then runs`.

### In 0.8.0-beta.8: nuget.org, release notes and a logo

- Releases can go to nuget.org as well as GitHub Packages (RL-11): the same files, by Trusted Publishing, once the owner has set it up
  (docs/architecture/release.md §2.3).
- Every package links to the release notes of its version, and the links in the package READMEs work outside the repository.
- Tarol has a logo (`assets/tarol.svg`), and every package has it as its icon.

### In 0.8.0-beta.6: the medium findings of the security review

**Upgrade every application**, and read this first: rebuild it, because part of the fixes is in generated code, and inputs whose rules
did not run no longer compile (TVAL012; TWEB009 warns); an application without tenants must say so (`ChangeEndpointOptions.RequireTenant`,
with Zitadel also `ZitadelOptions.RequireOrganisation`, with a message hub `UiPushOptions.RequireTenant`, all `= false`); an
`ICapabilityCheck` must be changed to compile; empty or short webhook secrets stop the start. The PostgreSQL
store schema is version 8 now (additive, the table `deleted_streams`). A PostgreSQL bus with a role per system runs its scripts again, and
the erasures of the past are run again (both below).

#### Security

- The value rules of one input do a bounded amount of work (Tarol.Validations): a list that fails its `[Count]` is refused without looking at its
  elements, a run keeps its first 100 errors (`ValidationErrors.MaxErrors`), and all `[Pattern]`s of an input share a time budget
  (`ValidationErrors.PatternBudget`): 500 ms, and 1 ms more per match as long as nothing is refused, so a long valid list passes on a busy
  server. Before, each element could use a pattern's whole timeout, so 1 KB of JSON kept a core busy for seconds. A `Pattern` error whose match ran out
  of time now has the detail `Budget`; a wrong value still has none. `[Pattern]` now runs after the value's other rules in any attribute order. Rebuild
  the application: the fix is in the generated code
  ([docs/migration/validations.md](docs/migration/validations.md#one-run-is-bounded-and-no-member-json-sets-stays-unchecked-security-review-dec-25-2026)).
- **Breaking at compile time: TVAL012** (error, Tarol.Validations): a member of an input that JSON sets outside the primary constructor, such as
  `public Zip? Extra { get; init; }` in the body of a nested record, was read without its rules, and nothing said so. Declare it as a
  constructor parameter, with its initializer as the default (`string Country = "DE"`; for one that is not a constant use `Option<T>`), because requests and stored
  events that omit the member no longer get the initializer. Or put `[JsonIgnore]` on it and remove `required`, which would fail at run time. An input that derives from another one
  and adds such a member is TVAL002, which names the member and the ways out. Members without a check (`bool`, numbers, `string?`) and `[JsonExtensionData]` stay as they are.
- TWEB008 (Tarol.Changes.AspNetCore) finds a `FileRef` that JSON can set anywhere in a nested type: a settable property, a class, a dictionary, a
  derived type, at any depth ([docs/migration/files.md](docs/migration/files.md)).
- **TWEB009** (warning, Tarol.Changes.AspNetCore): the input of an operation (`IOperation<TInput, TResult>`) with value objects or rules that is not
  `IValidatable` reached `Run` unchecked, and nothing said so. Declare it `partial record … : IValidatable`; a wrong value is then 400
  ([docs/migration/rest.md](docs/migration/rest.md#30-tweb009-an-operations-input-with-rules-must-be-ivalidatable-2026-12-25)).
- A signed-in caller whose token names no tenant is refused with 403 `Auth.Tenant` instead of running in no tenant
  (Tarol.Changes.AspNetCore), and the message hub refuses it too (Tarol.Messaging.SignalR). The empty id
  (`00000000-0000-0000-0000-000000000000`), in the claim or from the `Tenant` option of either, is no tenant too: the data without a tenant is stored under it. With Zitadel (Tarol.Security.Zitadel) a client that left out the scope `urn:zitadel:iam:user:resourceowner` got such
  a token with the project roles of every organisation; it now has no role and no tenant. **Upgrade**: applications without tenants
  set the options above
  ([docs/migration/rest.md](docs/migration/rest.md#26-a-signed-in-caller-without-a-tenant-or-a-subject-is-refused-2026-12-25),
  [docs/migration/messaging.md](docs/migration/messaging.md#40-the-hub-refuses-a-caller-without-a-tenant-2026-12-25)).
- With a plain `AddJwtBearer()` every user was recorded as the same anonymous actor, because ASP.NET Core renames `sub`, and one
  user's `Idempotency-Key` could replay another's answer. The renamed claim is read now, and a signed-in caller with neither a subject
  nor a client id is 403 `Auth.Subject`, unless the application has its own `ChangeEndpointOptions.Actor`. The same answer goes to a
  user whose token lacks a `SubjectClaim` of the application's own (`email`, which JwtBearer renames too): before, all users of one client were
  recorded as that client's service. **Upgrade**: set `MapInboundClaims = false` with such a claim. Objects stored with the owner
  `anonymous` (or the client's id) no longer match their users in ownership rules: assign them with a change of your own
  ([docs/migration/rest.md](docs/migration/rest.md#26-a-signed-in-caller-without-a-tenant-or-a-subject-is-refused-2026-12-25)).
- **Breaking:** a capability link opens only the aggregate its token was made for (Tarol.Changes.AspNetCore). The holder of one link could
  name any other object of the tenant in the request. `ICapabilityCheck.Check` returns a `CapabilityGrant`: `For(actor, id)`, or
  `ForAny(actor)` for a creation; another aggregate is 404
  ([docs/migration/rest.md](docs/migration/rest.md#28-a-capability-link-opens-one-aggregate-2026-12-25)).
- A webhook secret that is empty or shorter than 32 bytes, in a rotation slot too, stops the start: anyone could sign with an empty one.
  `WebhookSender.MinSecretLength` lowers the minimum for a sender that dictates a shorter secret. An entry for one tenant must set its
  `Tenant`, and a `Tenant` that is the empty id stops the start on every entry
  ([docs/migration/rest.md](docs/migration/rest.md#27-webhook-secrets-are-checked-at-the-start-2026-12-25)).
- A `ChangeHandler<Read<T>, T>` that grants no longer opens a `Restricted` view (Tarol.Security): that needs `MayRead<T, TView>()`, or a
  `ViewHandler<TView, T>` that succeeds. Its refusals still count
  ([docs/migration/rest.md](docs/migration/rest.md#25-a-readt-rule-does-not-grant-a-restricted-view-2026-12-25)).
- A process that does not hear an erasure stops reading the erased data (Tarol.Persistence.Npgsql). Its key cache was evicted by
  `NOTIFY` only: with a `LISTEN` connection that had died silently, or behind a transaction pooler, it opened an erased subject's
  data without limit. A cached key is now read again after 5 minutes (`NpgsqlKeyStoreOptions.MaxAge`), the listener checks its
  session every 30 seconds (`ListenerCheck`), reconnects and reports what it missed (log 8009), and a commit of personal data looks at
  the tombstones itself. The key store needs a direct database session, not a transaction pooler
  ([docs/migration/data-protection.md](docs/migration/data-protection.md#22-fix-a-process-that-does-not-hear-an-erasure-2026-12-25)).
- A deep hierarchy no longer holds up a projection for every tenant (Tarol.Queries, Tarol.Queries.Npgsql): a `[Max]` or `[Min]` with
  `Within` read the rows below once per row above, so an event at the end of a chain of N rows cost about N²/2 rows. It reads each
  row once now, with the same values, and refuses a change more than 10,000 levels deep (its stream is quarantined)
  ([docs/migration/queries.md](docs/migration/queries.md#32-a-hierarchy-rollup-costs-its-tree-once-and-its-depth-is-limited-2026-12-25)).
- Typesense no longer shows restricted documents to a similar name (Tarol.Search.Typesense): it compared `[SearchAudience]` values
  without case and punctuation, so `alicesmith` read what was restricted to `alice.smith`, and `admin` what was for `Admin`.
  New collections hold hashes; the hits of existing ones are compared again exactly, without a rebuild. Replace every process
  ([docs/migration/search.md](docs/migration/search.md#25-audiences-are-compared-exactly-and-a-very-long-document-is-found-2026-12-25)).
- An erasure and a retention reach every stored version of a projection and of the search index, and every copy of a copy (Tarol.Queries, Tarol.Search
  and their stores). The table of a superseded version kept the erased values, and in a rolling deploy the version that answered could be
  the one that was not cleaned. A `[From]` member that copies another row's `[From]` member kept them **in the current version too**. Values gathered by
  `[Collect]`, `[Max]` or `[Min]` are removed whatever their type, and a retention no longer leaves wrong counts and maxima in the other versions. **Run
  the erasures of the past again**, and drop superseded versions. **If a
  retention ever deleted streams whose values reach a copy of a copy, that is not enough**: raise the `Version` of the projection that holds that copy, so
  that it is built again, and drop the old version. New `IReadModelVersions`, `ISearchIndexVersions` (with
  `Use(version)`, which tells an index the version its process runs) and `IReadModelStore.RefreshCopies`.
  **Breaking at compile time**: checkpoints of your own must implement `ISearchCheckpoints.Versions`
  ([docs/migration/data-protection.md](docs/migration/data-protection.md#23-fix-an-erasure-reaches-every-stored-version-of-a-projection-and-of-the-search-index-2026-12-25)).
- A retention finishes what a failed participant left (Tarol.DataProtection, Tarol.Persistence and its stores). `tarol.retention` deleted the streams first; when a
  participant then failed, the later ones did not run and the derived data stayed for good. Now every participant runs, the job fails with
  the names of those that failed (log 16009), deletes nothing more, and its next run gives them the same streams again:
  `ErasureParticipant.Deleted` must be repeatable. **Schema version 8** (compatible from 1, additive): the table `deleted_streams`; with
  `SchemaMode.VerifyOnly` run `NpgsqlSchema.UpgradeScript(schema, from: 7)` first. **Breaking at compile time** for a store of your own:
  `IDataProtectionStore.UnfinishedDeletions` and `FinishDeletions`
  ([docs/migration/persistence.md](docs/migration/persistence.md#38-what-a-retention-deleted-is-remembered-until-it-is-forgotten-everywhere-2026-12-25)).
- After an erasure, a conditional request no longer gets 304 for an answer that held the erased values
  (Tarol.Changes.AspNetCore): views and rows whose version did not change, lists (their `ETag` is now a hash of the answer) and files that
  were deleted ([docs/migration/rest.md](docs/migration/rest.md#29-no-304-for-an-answer-that-held-erased-values-2026-12-25)).
- The UI push and the consumers no longer believe a message's `ce-type` when it arrived on another topic (Tarol.Messaging,
  Tarol.Messaging.SignalR). A system whose contract an application forwards to its UI could send live messages in the application's
  own name to users of every tenant. Such a message is dropped by the push and buried by a consumer (`Messaging.SourceMismatch`).
  The push also forwards only listed contracts, and `UiPushOptions.Forward` refuses a pattern (`artflow.*`). **Upgrade**: a publisher or broker rule of your own must send a message on its `ce-type`; an `IMessageTransport` of your own must
  report the broker's topic, without a prefix it added, in `Incoming.Topic`. It compiles unchanged, but otherwise every message is
  buried and cannot be re-driven
  ([docs/migration/messaging.md](docs/migration/messaging.md#41-fix-the-type-of-a-message-is-the-topic-it-arrived-on-messaging-5-2026-12-25)).
- Presence (Tarol.Messaging.SignalR): a client that stops reading no longer blocks the subscribes of every other user of the node for 10 s
  and more. `SubscribeKey` no longer waits until the first list is sent, and a slow client skips lists, never the last one
  ([docs/migration/messaging.md](docs/migration/messaging.md#42-fix-a-client-that-does-not-read-no-longer-holds-up-presence-messaging-6-2026-12-25)).
- A failure whose message has the character U+0000 (or half a surrogate pair) is retried and dead-lettered as any other
  (Tarol.Persistence, Tarol.Persistence.Npgsql, Tarol.Sagas, Tarol.Jobs, Tarol.Messaging, Tarol.Messaging.Npgsql). PostgreSQL refused the reason, so the
  reaction or job ran again without end and held up the rows claimed with it, also of other tenants. A stored reason has no control
  characters and at most 4000 characters
  ([docs/migration/persistence.md](docs/migration/persistence.md#37-fix-a-failure-is-recorded-whatever-its-reason-says-gapcode-2-2026-12-25)).
- A message can no longer escape `MaxAttempts` (Tarol.Messaging, Tarol.Messaging.Npgsql). A blank actor in `ce-actor`, or U+0000 in
  a header of a message that had to be buried, failed for ever without a dead letter, and on NATS it stopped its subscription. A blank
  actor is ignored now, a control character in `ce-type` or `ce-source` is `Messaging.Malformed`, U+0000 in the other text headers
  reads as U+FFFD, and `messages_dead` takes text the database cannot store. An outage of the dead-letter store still loses nothing:
  the message comes back until the store takes it. Upgrade: none
  ([docs/migration/messaging.md](docs/migration/messaging.md#36-fix-every-message-reaches-the-dead-letters-at-the-attempt-limit-2026-12-25)).
- RabbitMQ (Tarol.Messaging.RabbitMq): with `StampUserId = true` (default) a message without a `user_id` is refused as
  `Messaging.SourceMismatch` (`authenticated user:(none)`). Before, it skipped the source check, and with the documented permissions any
  system could publish it into any other's queue as any trusted source. **Upgrade: every publisher must stamp first** (`StampUserId =
  true`, also your own clients and bridges), let the queues and their `.retry.*` queues run empty (a retry copy waits up to 1 h), then upgrade the consumers. One shared broker user keeps
  `StampUserId = false` ([docs/migration/messaging.md](docs/migration/messaging.md#37-fix-a-rabbitmq-message-without-a-user_id-is-refused-2026-12-25)).
- PostgreSQL bus (Tarol.Messaging.Npgsql): a system's role can no longer write another publisher into `bus.messages`, nor see, delete or
  replay the deliveries of other systems. `GrantScript` leaves out the column `publisher`, `RowLevelSecurityScript` also covers
  `subscriptions` and `deliveries`, and a trigger delivers to other systems. On every transport a message whose `ce-type` is not the
  topic it arrived on is `Messaging.SourceMismatch`. **Upgrade, in this order**: (1) every application must connect as a login role with
  its own name; one with another name receives nothing once the policies are there, without an error. The
  [README](src/Messaging/Tarol.Messaging.Npgsql/README.md#upgrading-from-080-beta5-or-earlier-run-both-scripts-again) has the query that
  finds applications without a role, and the SQL to rename or remove one. (2) Run `RowLevelSecurityScript` and `GrantScript` for every
  role again as the schema's owner (idempotent; PostgreSQL 14 or newer). Applications of either version that are named like their role
  keep running. The policy script changes nothing and fails with a message when it finds an application without a role of its name (one
  that connects as the owner is listed in the new overload `RowLevelSecurityScript(schema, ownerApplications)`), or when the bus was busy
  for 20 s. Until the scripts ran, a consumer with `Roles` warns (11104)
  ([docs/migration/messaging.md](docs/migration/messaging.md#38-fix-a-role-of-the-postgresql-bus-acts-only-for-itself-2026-12-25)).
- NATS (Tarol.Messaging.Nats): the documented permissions (`$JS.API.>`) let any system publish as, read and purge every other. The README
  has a least-privilege template now, and `NatsTransportOptions.EnsureTopology = false` with `InboxPrefix` makes it possible: an
  administrator declares streams and consumers with the same `Prepare`, a system only checks its own. **The administrator's `MaxAge`,
  `DuplicateWindow` and `Prefix` are then the ones that count**: derive its options from the system's (`options with { … }`), otherwise a
  stream that kept messages for ever gets 7 days and loses the older ones. By default a consumer creates another source's stream when it is
  missing, but no longer updates it (its `MaxAge` and `DuplicateWindow` are the publisher's). Upgrade: none needed; **replace the
  permissions where systems do not trust each other**, and use a server that refuses a reply to `$JS.API.>` (2.14.11 does, 2.11.17 does
  not) ([docs/migration/messaging.md](docs/migration/messaging.md#39-least-privilege-nats-users-a-consumer-leaves-another-sources-stream-alone-2026-12-25)).

#### Added

- `ValidationErrors.Matches`, `PatternDetail`, `BudgetDetail`, `Stopped`, `MaxErrors` and `PatternBudget`, for rules of your own that run a pattern or loop over an input.
- `CapabilityGrant`, `WebhookSender.MinSecretLength`, `ChangeEndpoints.TenantCode` and `SubjectCode` (Tarol.Changes.AspNetCore),
  `ChangeOptions.OnlyTarget` (Tarol.Changes).
- `FailureReason.Storable` and `FailureReason.MaxLength` (Tarol.Persistence): what an `IOutbox`, `IJobRows` or `IMessageDeadLetters` of your own needs for the same.
- `NpgsqlBusSchema.RowLevelSecurityScript(schema, ownerApplications)` (Tarol.Messaging.Npgsql): the policies for a bus that some applications
  reach as the schema's owner.

#### Fixed

- A document with a very long title or text is found (Tarol.Search): the engine refused it, so it was missing from the search. The title
  is indexed up to 1,024 characters and the text up to 100,000 (`SearchLimits.MaxTitle`, `MaxDocumentText`); words after that are not found.
- After `s.Version` of the search index was raised, only the process that runs the index answered from the new version (Tarol.Search,
  Tarol.Search.Npgsql, Tarol.Search.OpenSearch, Tarol.Search.Typesense). Every other process kept answering from an older version that nobody
  updated any more: new documents were missing there, and a later change of a `[SearchAudience]` was not applied. Every process now answers
  from the raised version once it is current. Until then `Tarol-Read-After` waits for the new version's checkpoint in every process, as it did in the runner
  ([docs/migration/search.md](docs/migration/search.md#254-every-instance-answers-from-a-raised-version)).
- Two runners of one projection: a data error no longer escapes as a failure of the whole projection when the other runner moved the checkpoint
  while this one looked for a stream that works (Tarol.Queries). The runner logged a failure and waited for its backoff; nothing was lost
  ([docs/migration/queries.md](docs/migration/queries.md#31-one-stream-whose-data-cannot-be-applied-no-longer-stops-the-projection-2026-12-24)).
- A projection with `[From]` members starts behind the page cache (Tarol.Caching). `AddCaching` hid the stores it copies from, and the start failed with
  "its store must come from IReadModels"
  ([docs/migration/data-protection.md](docs/migration/data-protection.md#232-behaviour-changes-and-public-api)).
- A `[Pattern]` on a parameter of an `IValidatable` record, also a nested one, compiles (Tarol.Validations). It failed with CS0103 `TarolPattern_…` in
  generated code; only value objects worked.

### In 0.8.0-beta.5: an SBOM on every release

#### Added

- Every GitHub release has an SBOM (`tarol-net-<version>.cdx.json`, CycloneDX 1.6): the packages with their hashes and the
  third-party packages they bring ([docs/architecture/release.md](docs/architecture/release.md) §2.2). Products move to a new
  version with `tarol upgrade` or the `roll-forward` workflow of Tarol-Language.

### In 0.8.0-beta.4: the fixes of the security review

#### Security

- A small body with a list of empty records no longer keeps a core busy for most of a minute (Tarol.Changes.AspNetCore): the
  search for missing nested members was quadratic in the number of errors, and the error list had no limit, so 64 KB also
  answered megabytes. The binder and the multipart reader stop at 100 errors, and a problem lists at most 100
  (`ChangeEndpoints.MaxErrors`). An entry with `Capability = true` checks its token before it binds the body, so a stranger gets
  the check's refusal where a broken body was 400; an `ICapabilityCheck` that uses the token up in `Check` must leave that to the
  change. Rebuild the application: part of the fix is in the generated code
  ([docs/migration/rest.md](docs/migration/rest.md#23-a-limit-for-field-errors-and-the-token-before-the-body-2026-12-24)).
- RabbitMQ (Tarol.Messaging.RabbitMq): a retry of another system's message is accepted by the broker. The copy kept the
  publisher's `user_id`, which RabbitMQ refuses from the consumer's user, so with one broker user per system the message came
  back at once, without a delay, without reaching `MaxAttempts` and in front of every other message of the queue. The copy
  now carries the consumer's `user_id` and names the authenticated publisher in `x-tarol-publisher`, which counts only on the
  application's own copies. **Upgrade: stop the old instances of a consuming application before the new ones start**; an old
  instance buries a new retry copy as `Messaging.SourceMismatch`. **Rolling back** has the same problem: first keep the new
  version running until the `.retry.*` queues are empty (a copy waits up to 1 h)
  ([docs/migration/messaging.md](docs/migration/messaging.md#35-fix-a-retry-of-another-systems-message-is-accepted-by-rabbitmq-messaging-1-2026-12-24)).
- Text that starts with `tdp1.`, the prefix of a sealed `[PersonalData]` field, no longer passes for a sealed field
  (Tarol.Persistence, Tarol.Persistence.Npgsql). One such value in any string of an event stopped every projection, the search
  index, the change log and the loads of that stream. A store now opens only what it recorded as sealed (the `subjects`
  columns), so rows that already hold such text read as text, also after the erasure of the subject it names (except in an old
  event version, see the note), and `Append` refuses it in a new event with 400 `Text.Reserved` on the member
  ([docs/migration/data-protection.md](docs/migration/data-protection.md#21-fix-text-that-looks-sealed-and-u0000-2026-12-24)).
- `Append` refuses the character U+0000 in an event or a state with 400 `Text.Nul` on the member. In a `[PersonalData]` member it
  was sealed and committed, and then stopped every PostgreSQL projection that copies the member; elsewhere it was a 500. A
  sealed U+0000 that is already stored reads as U+FFFD, so stopped projections go on without a rebuild or an erasure.
- One row by id (`IRowQuery<TRow>`) is judged by the row rules of its aggregate (Tarol.Changes.AspNetCore, Tarol.Security). Before,
  the endpoint asked the role map only: a caller with `Read<T>` read every row of the tenant by its id, although a
  `ChangeHandler<Read<T>, T>` or a `ViewHandler` for the query denied it. Now the aggregate is loaded (for a
  `PerEntity` row the one that holds the entity) and a denial is 403 with the rule's code, also instead of a 304; a row whose aggregate no longer exists is 404. Rebuild every assembly with row endpoints
  ([docs/migration/rest.md](docs/migration/rest.md#24-one-row-by-id-is-judged-by-the-row-rules-2026-12-24)).

#### Added

- `StoreErrors.InvalidText(json, state)`, `NulTextCode` and `ReservedTextCode`, and the overloads of `EventCodec.Decode` and
  `EventCodec.OpenState` that take the recorded `sealedSubjects`: what an `IAggregateStore` of your own needs for the same.
- `RequiresScope` and `IListScope<TQuery>` on row queries: a row outside the caller's scope is 404. It is the way to restrict a row
  that no aggregate backs (an SQL projection's).
- `IChangeAuthorization.ReadRules(intent, view)`: the registered row rules of a read (default member: none).
- `IProjectionQuarantine`, `ProjectionHost.Quarantine`, `ProjectionDataException` (Tarol.Queries), `NpgsqlProjectionQuarantine`
  (Tarol.Queries.Npgsql), `IEventFeed.ReadAll` with `UnreadableEvent`, `DeadLetterKinds.Projections`,
  `OperationsSignals.ProjectionsQuarantined`, `MasterKeyException` (Tarol.Persistence).

#### Changed

- RabbitMQ: a retry copy the broker refuses is held for its backoff (1 s to 1 min) before it is requeued, each redelivery counts
  as an attempt, and the refusal is logged as an error (event 11303). A retry copy no longer keeps a producer's `CC`/`BCC`
  headers.
- `NpgsqlAggregateStore.Find` answers `None` for a key with U+0000 (it threw a `PostgresException`).
- Loads read the `subjects` columns: `NpgsqlAggregateStore` needs schema version 3 or later to load, also without a key store
  (`EnsureSchema` brings it; the feed already needed version 5).
- `MapChanges` throws, in every environment, when a registered row rule can never run: a `ViewHandler` for a list or for a row query
  of an SQL projection, a `ViewHandler` for a view or row query that names another aggregate than the one it reads, and a `Read<T>`
  rule with a row query of an SQL projection that has no `IListScope`. These rules were silent.
- `ChangeEndpoints.Row<TRow>` (hidden, for generated code) is replaced by `Row<TQuery, TAggregate, TRow>`, which cannot be called without
  the check.
- The projection hosts create the additive table `projection_quarantine` next to `projections`; the store's schema version stays.
- The key stores throw `MasterKeyException`, a `CryptographicException`, when a tenant key does not open with the configured master keys.
- The text of the health check `tarol-dead-letters` ends with the number of quarantined projection streams.
- `OpenSearchIndex` and `TypesenseIndex` throw `ProjectionDataException` instead of `HttpRequestException` for documents refused with
  status 400.

#### Fixed

- One event whose data a read table or the search index refuses for good (a sort text too long for its index, a NUL character),
  or that cannot be decoded, no longer stops a projection or search for every tenant. Only its stream is set aside, recorded in
  `<schema>.projection_quarantine`, and reported: log 12005, the gauge `tarol.projections.quarantined`, `tarol-dead-letters`
  Degraded, dead letters of the kind `projections`. A re-drive, a fitting later event or a new projection version brings it back.
  A process with the fix applies what an older one set aside without a re-drive. Transient errors and a missing master key are
  retried as before, and an error that hits every stream still stops the projection
  ([docs/migration/queries.md](docs/migration/queries.md#31-one-stream-whose-data-cannot-be-applied-no-longer-stops-the-projection-2026-12-24)).

### In 0.8.0-beta.2: seeds that run once, the store outside Development, leases, the grant before the input

#### Added

- `TarolStore.SeedIfEmpty(services, name, fill, ct)` and `IStoreSeed` (Tarol.Persistence; `NpgsqlStoreSeed`, `store.Seed`
  in Tarol.Persistence.Npgsql): a seed fills an empty store once, one instance at a time, and is recorded, so one that stopped
  half-way is refused with a `SeedIncompleteException` at every later start
  ([docs/migration/persistence.md](docs/migration/persistence.md#34-a-seed-runs-once-is-recorded-and-asks-the-store-itself-review-finding-data-4-2026-12-24)).

- `UseNpgsqlOrInMemoryStore(connectionString, environment, …)` (Tarol.Persistence.Npgsql): the store of an application that
  takes its connection string from configuration. Without a connection string it registers the in-memory store in Development
  only; elsewhere it refuses to start and names the missing setting, unless `allowInMemory: true`.
  `TarolBuilder.UsesInMemoryStore` says which store was registered
  ([docs/migration/persistence.md](docs/migration/persistence.md#33-an-in-memory-store-outside-development-is-reported-or-refused-review-finding-gap-1-2026-12-24)).

- `IOutbox.Extend(row, lease, ct)` (Tarol.Persistence): the heartbeat of a claimed outbox row, implemented by the in-memory
  and the Npgsql outbox; a default interface member, so another store compiles unchanged (and has no heartbeat).

#### Changed

- `SeedRunner.RunIfEmpty` (Tarol.Changes) no longer leaves a half-filled store that every later start skips as "data in use":
  the seed is recorded under the context's name, and after a seed that stopped (a refused step, a stopped process) the next
  start throws a `SeedIncompleteException` naming the seed, its start and the refusal (a seed that failed before anything
  committed, e.g. a missing file, is not recorded and runs at the next start). Of two instances that start on an empty
  database one seeds; the other waits and skips. Start again on an empty store, or remove the row from `<schema>.seeds` to
  keep the part as it is.
- `TarolStore.IsEmpty` asks the store itself (PostgreSQL: `events`) instead of the feed, whose horizon a long-running or
  idle-in-transaction session holds back: a restart in that state no longer sees "empty" and seeds a second time.
- **Schema version 7** of the PostgreSQL store (compatible from 1, additive): the table `seeds`. `EnsureSchema` adds it; with
  `SchemaMode.VerifyOnly` run `NpgsqlSchema.UpgradeScript(schema, from: 6)` first.

- The reaction worker (Tarol.Sagas) extends the lease of the row it runs every `ReactionOptions.Lease`/3, so a reaction,
  publication or effect that takes longer than the lease (1 min) is no longer claimed again and run a second time alongside
  itself. When the lease is lost all the same, the handler's `CancellationToken` is cancelled and no verdict is recorded
  (`ReactionAttempt.Kept` is `false`, reason `Outbox.LeaseLost…`, log 9003); a heartbeat the store refuses is logged as 9013
  and, when the lease runs out, 9014. `Lease` no longer has to exceed the slowest reaction
  ([docs/migration/sagas.md](docs/migration/sagas.md#23-fix-the-worker-renews-the-lease-of-a-running-row-review-findings-proc-1-atl-8-2026-12-24)).
- An in-memory store outside Development no longer goes unnoticed: `UseInMemoryStore()` logs a warning when the store is created
  (event id 8020) if the host's environment is not Development, and `AddOperations` adds the health check `tarol-store` to
  the `tarol` group, Degraded in that case. `/health/tarol` has one more entry; readiness is unchanged. Tests on a bare
  `ServiceCollection` (no `IHostEnvironment`) are not affected.

- A change or operation checks the caller's grant before it reads the request (Tarol.Changes.AspNetCore, Tarol.Security;
  Workbook WS-26). A signed-in caller whom nothing could grant the entry to (no grant of their roles names the input type, no
  `ChangeHandler` row rule covers it) gets 403 `Auth.Forbidden` before the route values and the body are bound: no longer 400
  with the field errors for a broken body, nor 404 or 422. An operation checks `May<TInput>()` before the input's rules in
  every case. A grant judged on the aggregate (a condition, a relation, a row rule) is decided after the load as before. New:
  `IChangeAuthorization.MayBeGrantedTo` and `CheckEntry` (default members: cannot tell, nothing refused early), log event 1008
  ([docs/migration/rest.md](docs/migration/rest.md#22-the-grant-before-the-input-review-findings-proc-9-rest-1-wb-10-2026-12-24)).

### In 0.8.0-beta.1

#### Added

- Operations (Tarol-Language N-47): `[Endpoint]` on a class that implements `IOperation<TInput, TResult>` or
  `IOperation<TInput>` is an HTTP entry that neither changes an aggregate nor reads stored data, such as calling another
  system or making a document (`FileAnswer`). It has the binding, rules, grants (`May<TInput>()`), `[Read]` ids, problem
  details and OpenAPI metadata (`x-tarol-kind: operation`) of the other entries, and its members are query parameters on `GET`.
  New: `EndpointAttribute.Raises` and `Produces`, `IChangeAuthorization.CheckOperation` (refuses unless implemented), the skill
  `tarol-operation-endpoints` ([docs/migration/rest.md](docs/migration/rest.md#21-operations-2026-12-24)).

#### Fixed

- The OpenAPI document of an application with source-generated JSON only no longer answers 500 when one of its own endpoints
  declares `ProducesProblem` or `ProducesValidationProblem`: `AddEndpoints()` adds the metadata of `ProblemDetails` and
  `HttpValidationProblemDetails`, after the application's own JSON contexts
  ([docs/migration/rest.md](docs/migration/rest.md#20-problem-details-of-an-applications-own-endpoints-in-the-document-2026-12-24)).

#### Changed

- `TarolHeaders.Exposed` (and `WithTarolHeaders()`) lists `Content-Disposition` too.
- Tests: the Typesense integration tests run against Typesense 30.2 (was 28.0), and the contract's snippet tests say what
  the index answered when a hit has no snippet, to find the cause of a failure seen once in CI
  ([docs/migration/search.md](docs/migration/search.md#23-typesense-302-and-snippet-diagnostics-2026-12-19)).

## [0.1.0]

The first release of Tarol-Net: 29 packages (28 and the meta-package `Tarol`), the public API baseline
(`PublicAPI.Shipped.txt`) and 90 diagnostics (below). `0.1.0-preview.1` shipped 25 packages and 83 diagnostics; the
"in 0.1.0-preview.2" sections list what came after it. `0.1.0-preview.3` (2026-11-21) is the same commit as
`0.1.0-preview.2`, cut so that tarol-svelte's `0.1.0-preview.3` has a Tarol-Net release of the same version. `0.1.0-preview.6`
ships 31 packages (30 and the meta-package) and 93 diagnostics: it adds `Tarol.Audit` and `Tarol.Audit.Npgsql` and the rounds 2
and 3 of the Tatalu feedback (upgrade: PostgreSQL store schema
version 5, additive; see [docs/migration/tatalu-round-3.md](docs/migration/tatalu-round-3.md#release-notes-010-preview6-round-3-for-tatalu)). `0.1.0-preview.7`
adds rows per entity, one topic for several events, and reaction fan-out and skip (upgrade: additive; a per-entity
projection's table gets a `stream_id` column when it is created). `0.1.0-preview.8` adds the read endpoints over
an SQL projection's rows and capability links (upgrade: additive; `0.1.0-preview.7` was tagged but not published, its
integration job failed on a test fixed here). `0.1.0-preview.9` adds TPRM035 and TPRM036 (95 diagnostics) with
their code fixes, `Tarol.Primitives.CodeFixes` inside `Tarol.Primitives` (upgrade: an incomplete JSON context now warns). `0.1.0-preview.10` adds
`[Upcasts<TAggregate>]` and cross-member `Validate` on inputs, and fixes four OpenAPI gaps found by Tarol-Language (upgrade:
additive; the OpenAPI document gains schemas and error codes). `0.1.0-preview.11` adds grants with a condition and grants on
related aggregates in the role map (N-5, N-16), and the client-contract fixes BC-19 … BC-22 for tarol-svelte (upgrade: additive;
the authorization middleware's 401 and 403 now carry `Tarol-Request-Id`). `0.1.0-preview.12` adds application events to the UI without an
event store, keyed topics and presence for Tarol Atlas (upgrade: additive; `PushedMessage` and `MessageHub` constructors gained a
parameter, a binary break for code that calls them; the wire of existing messages is unchanged). `0.1.0-preview.13` adds unique keys (`[Unique]`, TPRM037), copied
reference columns (`[From<TRow>]`, TQRY007), set filters from repeated query keys, TVAL011 for JSON contexts with value objects
(98 diagnostics), and the change log's lifecycle rows, OpenAPI description and several targets per query (upgrade: additive, no
schema change; a same-assembly JSON context with value objects now warns, a `MapAudit` read answers 503 while the log's version
builds, a repeated `target` now lists every value)). `0.1.0-preview.14` reads optional references (`[Read] Option<Id<X>>`) and
describes the items of a list of ids in the OpenAPI document (upgrade: additive, no schema change). `0.1.0-preview.15` adds findings (`GET /findings`,
`tarol-findings`) and rollup columns (`[Count]`, `[Collect]`, TQRY008; 99 diagnostics), and publishes the change log's
`target` as an array with its bounds (upgrade: additive; a projection with rollups, or one that is rolled up over, gets an
index on its reference column when it is created, and a page of a row with copies or rollups gets a new ETag once). `0.1.0-preview.16` is the same code as `0.1.0-preview.15`, cut so that `@clorat/tarol` `0.1.0-preview.16` (findings Tarol
Atlas needs, Tarol-Language#15) has a Tarol-Net release of its version (lockstep, D-37 there). `0.1.0-preview.17` is the same code
again, cut for tarol-svelte `0.1.0-preview.17` (a change form of a view with a list, CLorat/Tarol-Svelte#83) and
`@clorat/tarol` of the same version. `0.1.0-preview.18` adds an infrastructure clock for leases, backoffs and polling, entry states for a
creation, and a shorter retry of a reaction's first version conflict (upgrade: additive, no schema change). `0.1.0-preview.19` adds what
contexts of one solution need to work together (Tarol-Language D-46): a view that asks another context, a consumer that fans
out or skips, an event published with its aggregate's state, ids of two aggregates of one name in one OpenAPI document
(upgrade: additive, no schema change; tarol-svelte has no `0.1.0-preview.18`, so this is the version all three parts share
again). `0.1.0-preview.20` fixes `null` in the OpenAPI component of an enum that a row uses as optional
(upgrade: the document changes, answers don't), for Tarol-Language's rollup columns and tarol-svelte's round 2 of Tarol Atlas's
requests of the same version. `0.1.0-preview.21` adds a users directory with `GET /users`, reading reactions over a query's rows
(`QueryRows`) and findings changes pushed to the UI, for ThermoSphere's requests S-15, N-8 and N-10 (upgrade: PostgreSQL store
schema version 6, additive, the table `user_names`). `0.1.0-preview.22` indexes a collection of values in search, ensures the store's schema before every hosted service,
and pins `Microsoft.Bcl.Cryptography` past an advisory, for ThermoSphere's requests N-35 and N-36 (upgrade: additive, no schema
change; an `ImmutableArray` of values is indexed by its values, so raise `s.Version` to re-index).
`0.1.0-preview.23` adds reading changes, a change that counts a projection's rows before it decides, for Tarol-Language's
guards that ask a list (N-37; upgrade: additive, no schema change). `0.1.0-preview.24` is the same code as
`0.1.0-preview.23`, cut for tarol-svelte `0.1.0-preview.24` (a list's filters as chips, CLorat/Tarol-Svelte#99) and
`@clorat/tarol` of the same version (lockstep). `0.1.0-preview.25` is the same code again, cut for tarol-svelte
`0.1.0-preview.25` (several values per filter, a query bar and ListScreen's row rule, CLorat/Tarol-Svelte#101) and
`@clorat/tarol` of the same version (lockstep).
`0.1.0-preview.26` adds max and min rollups (`[Max<TRow>]`, `[Min<TRow>]`) for Tarol Atlas's highest protection need and
Tarol-Language's `max`/`min` columns (D-59; upgrade: additive, no schema change).
`0.1.0-preview.27` adds a max or min within a hierarchy (`Within`, `WithinWhere`) and a list's facet counts
(`?facets=`) for Tarol Atlas, Tarol-Language's `within` and `figures` (D-63, N-42; upgrade: additive, an index on `(tenant, parent)`
for a table with a rollup within a hierarchy).
`0.1.0-preview.28` asks the store whether it is empty before the host starts, audits every aggregate of a module, and matches
a rollup by the row's own columns or rolls up over a rollup, for Tarol Atlas and Tarol-Language's seed and `on` (N-40, D-64;
upgrade: additive, an index on `(tenant, <on>)` for a table with a matched rollup).
`0.1.0-preview.29` adds the seed runner (`SeedRunner`, `SeedCommand<T>`) that Tarol-Language's generated seeds run through
(N-40; upgrade: additive).
`0.1.0-preview.30` lets at most 8 projection batches of a process run at once, for Tarol Atlas, whose 96 projections held
about 97 of PostgreSQL's 100 connections (upgrade: a behaviour change, `MaxConcurrentBatches(n)` sets the limit; no schema change).
`0.1.0-preview.31` adds `Tarol.Security.EntraId`, Microsoft Entra ID as an optional identity provider for Tarol Atlas and
Tarol-Svelte's Entra preset (upgrade: additive, a new package).
`0.1.0-preview.32` is the same code as `0.1.0-preview.31`, cut so that `@clorat/tarol` of the same version (a faster
check, Tarol-Language #47) ships in lockstep.
`0.1.0-preview.33` is maintenance: `RabbitMQ.Client` 7.3.1, Roslyn held at the SDK's compiler, CodeQL off pull requests
and on every release (upgrade: none; no public API, behaviour or schema change).
`0.1.0-preview.34` adds files (`Tarol.Files`, `Tarol.Files.Npgsql`, file members of a change, file views, signed
links and the sweep of unreferenced files; TWEB008) and working days and public holidays in `Tarol.Kernel` for Tarol-Language's tasks (upgrade: additive; two new
packages, `Tarol.Changes.AspNetCore` now depends on `Tarol.Files`, a file view answers JSON when the query has `link`, and
`Tarol.Files.Npgsql` creates its tables on first use).

### In 0.1.0-preview.34: files, working days and public holidays

#### Added

- `Tarol.Kernel.WorkingCalendar`: due times in working days (working days of the week, holidays, a zone), pure and
  AOT-safe; `AddWorkingDays(now, 3)` keeps the local time of day. For Tarol-Language's tasks (N-45). See
  [docs/migration/kernel.md](docs/migration/kernel.md#14-working-days-workingcalendar-2026-12-19).
- `Tarol.Kernel.IHolidayProvider` and `Holiday`: public holidays by region (ISO 3166, `"DE-BY"`), registered by the host;
  `HolidayRules` provides them from the host's rules (fixed days, days from Easter, a subdivision keeps its country's).
  See [docs/migration/kernel.md](docs/migration/kernel.md#15-public-holidays-iholidayprovider-and-holidayrules-2026-12-19).
- `Tarol.Files` (step FI-A, [docs/migration/files.md](docs/migration/files.md)): `IFileStore`/`FileStore` store, open and delete files
  of the operation's tenant; `FileRef` for events; `FileRules` (`Photos`) and `FileTypes` (JPEG, PNG, WebP, GIF, PDF sniffed by
  their signatures); `FileErrors`; every file encrypted with its own AES-256-GCM key sealed under the tenant's files key (a key
  store is required); the provider port `IBlobStore` with `InMemoryBlobStore`; `AddFiles()` and `UseInMemoryBlobStore()`.
- Files over HTTP (step FI-B, [docs/migration/files.md](docs/migration/files.md#files-step-fi-b-endpoints)): a change member
  `[File(Types = […], MaxBytes = …)] FileRef` (or `FileRef?`) makes the generated endpoint read `multipart/form-data` (an
  `input` JSON part and one part per file), store each file before the change runs and delete it again when the change doesn't
  commit it; a refused file is 400 at its member (the owner, 2026-12-19). `IFileView<TAggregate, TSelf>` serves a file with
  `ETag` = its SHA-256, `nosniff` and `Content-Security-Policy: sandbox`. `FileErrors.NotFound` (`File.NotFound`),
  `TarolEndpointMetadata.Files`, `x-tarol-kind: file` and `x-tarol-files` in the OpenAPI document, the skill
  `tarol-file-endpoints`, diagnostic **TWEB008** (a file member that cannot be bound, e.g. a `FileRef` that would come from JSON).
- `Tarol.Files.Npgsql` (step FI-C, [docs/migration/files.md](docs/migration/files.md#files-step-fi-c-postgresql)): the
  PostgreSQL blob store `NpgsqlBlobStore` and `UseNpgsqlBlobStore()`; tables `files` and `file_chunks` (256 KiB `bytea` rows)
  in the event store's schema, created on first use or by `Script()`; one transaction per file; a tenant erasure deletes the
  tenant's files (erasure participant `files`); the skill `tarol-files-npgsql`.
- Signed file links (step FI-D, [docs/migration/files.md](docs/migration/files.md#files-step-fi-d-signed-links)): `GET <file
  view>?link` answers `{url, expiresAt}`; the URL serves the content without a principal until it expires (HMAC-SHA256 over
  tenant, file and expiry, `FileLinkOptions` with rotating keys and a 5-minute lifetime; 403 `File.LinkInvalid`, 410
  `File.LinkExpired`); `x-tarol-file-link` in the OpenAPI document.
- The sweep of unreferenced files (step FI-F, [docs/migration/files.md](docs/migration/files.md#files-step-fi-f-sweep)):
  `SweepNpgsqlFiles()` deletes, every hour, files older than a day that no aggregate's stored state refers to (a replaced or
  cleared photo, the files of a deleted stream); a tenant with a stream it cannot read keeps its files;
  `NpgsqlBlobStore.Sweep` and `SweepBlockers`.

#### Changed

- `Tarol.Changes.AspNetCore` references `Tarol.Files` (FI-B).
- A file view answers a signed link (JSON) instead of the content when the query has `link` (FI-D).
- The validation generator no longer warns TVAL008 on a `FileRef` member of an `IValidatable` input (FI-B).

### In 0.1.0-preview.33: dependencies and CI

#### Changed

* Dependencies: `RabbitMQ.Client` 7.3.1 (was 7.3.0; the dependency of `Tarol.Messaging.RabbitMq`, #196). CI:
  `github/codeql-action` v4.39.6 (#194). `Microsoft.CodeAnalysis.CSharp`, `.CSharp.Workspaces` and `.Analyzers` stay at
  5.12.0: 5.13.0 (#195) is newer than the compiler of SDK 11.0.101, which then refuses the generators (CS9057).
  Dependabot no longer proposes minor or major updates of these three; they move with the SDK. Every other NuGet
  package is already at its latest version of its channel.
* CI: CodeQL no longer runs on pull requests (the longest check, about 15 min against CI's 9). It runs on every merge to
  `main`, weekly, and in `release.yml` before `publish` (docs/migration/release.md §24).
* Tests: the transport contract test `A_dual_publish_keeps_both_versions_and_the_v1_consumer_buries_v2` also waits for both
  deliveries, because a consumer buries a message before the harness records the delivery (a race seen on RabbitMQ).

### In 0.1.0-preview.31: Microsoft Entra ID as an identity provider

#### Added

* `Tarol.Security.EntraId` (new, optional): Microsoft Entra ID as the identity provider. `AddEntraId(o => …)` configures
  JwtBearer against the v2.0 authority of one directory, or `organizations` with `AllowedTenants` checked per token (the
  issuer of the token's own directory); app roles and `GroupRoles` become roles, `tid` the tenant, app-only tokens
  `Actor.Service(azp)`, users `Actor.User(oid)` ([rest.md](docs/migration/rest.md) §19).

### In 0.1.0-preview.30: a limit on projection batches running at once (Tarol Atlas)

#### Changed

* `AddProjections` lets at most 8 projection batches of a process run at once (`ProjectionConcurrency`,
  `ProjectionsBuilder.MaxConcurrentBatches(n)`, `ProjectionHost.Concurrency`; Tarol.Queries, also the search host): a feed
  NOTIFY woke every projection at once and each borrowed a pooled connection, so 96 projections kept about 96 connections
  (Tarol Atlas). Hosts created with `new` are not limited ([queries.md](docs/migration/queries.md) §30).

### In 0.1.0-preview.29: the seed runner (Tarol-Language N-40)

#### Added

* `SeedRunner`, `SeedCommand<TCommand>`, `SeedReference` (Tarol.Changes): run a JSON file of steps through an application's
  commands as `System("Seed")`, items named by their title or `"as"`, only into an empty store with `RunIfEmpty`; what
  Tarol-Language's generated seeds ran themselves (N-40; [changes.md](docs/migration/changes.md) §22).

### In 0.1.0-preview.28: the store before the host starts, every aggregate audited, matched rollups (Tarol Atlas 54, 55, 57)

#### Added

* `TarolStore.IsEmpty(services, ct)` and `TarolStore.Prepare(services, ct)` with `StorePreparation` (Tarol.Persistence):
  whether the store holds no event yet, also before the host starts. `UseNpgsqlStore` registers its `EnsureSchema` as a
  preparation, so a seed on a new PostgreSQL database no longer fails with `42P01: relation "tarol.events" does not exist`
  (Tarol-Language N-40, Tarol Atlas 54; [persistence.md](docs/migration/persistence.md) §32).
* `AuditRegistry.AddModule(module)` audits every aggregate a module registers (the generated `GeneratedModule.Module`), and
  `AuditRegistry.Remove<T>()` leaves one out (Tarol Atlas 57; [audit.md](docs/migration/audit.md)).
* Rollups matched by the row's own columns and rollups over rollups (Tarol Atlas 55; [queries.md](docs/migration/queries.md)
  §29): `On`, `AndReference` and `AndOn` on `[Count]`, `[Collect]`, `[Max]` and `[Min]`; `Reference = "Id"` with `On`; a
  reference, member or second reference may be a rollup of the referencing row, kept in step down the chain, and a cycle is
  refused when registered. TQRY008 checks the new members.

### In 0.1.0-preview.27: rollups within a hierarchy, facet counts (Tarol Atlas 45, 47)

#### Added

* `Tarol.Queries`, `Tarol.Queries.Npgsql`: a max or min within a hierarchy (Tarol Atlas upstream suggestion 45).
  `[Max<TFrom>(…, Within = nameof(Parent), WithinWhere = nameof(IsActive))]` (and `[Min]`) also reads the referencing rows of every
  row below this one through its own parent column, to any depth, entering only rows where `WithinWhere` is true; a loop in the
  hierarchy ends. A move, a retirement or a removal recomputes the old and new chain; PostgreSQL walks it with a recursive query.
  TQRY008 checks both members. Upgrade: additive; a table with such a rollup gets an index on `(tenant, parent)` when it is
  prepared ([docs/migration/queries.md](docs/migration/queries.md) §27).
* `Tarol.Queries`, `Tarol.Queries.Npgsql`, `Tarol.Changes.AspNetCore`: facet counts on lists (Tarol Atlas, Tarol-Svelte
  suggestion 47): `ListQuery.Facets` / `Page<T>.Facets` count every row of the filters and the list scope per value of an id,
  text, boolean or enum column (an array per element), in memory and in PostgreSQL; a generated list takes `?facets=` over its own enum, `bool?` and `Guid?` filters and answers `facets` and
  `facetsCapped`, typed in the OpenAPI document ([queries.md §28](docs/migration/queries.md)).

#### Fixed

* `Tarol.Caching`: a list page's cache key includes its range filters; a ranged and an unranged list no longer share a
  cached page ([caching.md §20](docs/migration/caching.md)).

### In 0.1.0-preview.26: max and min rollups (Tarol Atlas D-21)

#### Added

* `Tarol.Queries`, `Tarol.Queries.Npgsql`: max and min rollups (Tarol Atlas D-21, Tarol-Language upstream suggestion 36).
  `[Max<TFrom>(reference, member, Where = …)]` and `[Min<TFrom>(…)]` on a nullable member keep the highest or lowest value of an
  orderable column (an enum by declaration order, `short`, `int`, `long`, `decimal`, `DateOnly`, `DateTimeOffset`, `string`) of
  the rows that refer to the row, in step on add, change (a copied column changing upstream included), removal and a row that
  stops matching `Where`; `null` when no row has a value. The `Where` may read a copied column. TQRY008 refuses a member the
  store cannot order or keep. Not yet a `[Sort]` (it needs a nullable sort). Upgrade: additive, no schema change
  ([docs/migration/queries.md](docs/migration/queries.md) §26).

### In 0.1.0-preview.23: reading changes (N-37)

#### Added

* `Tarol.Changes`, `Tarol.Persistence`, `Tarol.Queries`: reading changes, a change that reads before it decides (N-37, asked by
  Tarol-Language for Tarol Atlas: "a system is retired only when none of its components is active"). A change implements
  `IReads<T, TReader, TData>`: after the target is loaded, the permission granted and the expected version compared, the pipeline
  creates the reader (`IChangeReader<TSelf>.Create(services, operation)`, `ChangePipeline.Services`), calls `Read(reader,
  aggregate, context, ct)` and passes the data to `Execute(aggregate, data, context)`. `QueryRows` is a change reader of the
  operation's tenant; `QueryRows.Count<TRow>(filters)` counts a projection's rows and answers 503 `Projection.Building` while
  the projection builds (listed in the change's `x-tarol-errors`). A pipeline without services throws
  `InvalidOperationException`; a change that both loads and reads too. In tests, `ProjectionTest<TRow>.Services` and
  `ChangeTest.WithServices(…)` let a change test count the rows a projection test over its store wrote. Upgrade: additive
  ([docs/migration/changes.md](docs/migration/changes.md) §21).

### In 0.1.0-preview.22: a collection of values in search, the schema before hosted services (ThermoSphere N-35, N-36)

#### Added

* `[Searchable]` takes a collection of values (value objects, enums, records, numbers): each value's text is indexed, as for a
  `List<string>`; new `SearchDocuments.TextOf<T>` for the generated code. An `ImmutableArray` of values is now indexed by its
  values, not its type name (N-35; [search.md §22](docs/migration/search.md#22-a-collection-of-values-n-35-thermosphere-2026-12-10)).

#### Fixed

* `UseNpgsqlStore` ensures the schema before every hosted service, also those registered before it: the search host no
  longer logs a failed first batch on a fresh database when `AddSearch` comes before the store (N-36;
  [persistence.md §31](docs/migration/persistence.md#31-the-schema-is-ensured-before-every-hosted-service-n-36-thermosphere-2026-12-10)).

#### Security

* `Microsoft.Bcl.Cryptography` is pinned to 11.0.1: version 10.0.2, which the Zitadel and SignalR packages bring in, is
  flagged by GHSA-jhxf-6qff-p2jg, and NuGet's audit (NU1903) failed the restore of six projects.

#### Changed

* Dependencies: the Microsoft.Extensions, ASP.NET Core and SignalR client packages 11.0.1, Microsoft.Extensions.TimeProvider.Testing
  11.1.0, xunit.v3.mtp-v2 4.0.4 (#175, #176).

### In 0.1.0-preview.21: user names, reading reactions, pushed findings (ThermoSphere S-15, N-8, N-10)

#### Added

* `Tarol.Changes.AspNetCore`, `Tarol.Persistence`, `Tarol.Persistence.Npgsql`: a users directory (S-15). `AddUserNames()`,
  `app.UseTarolUserNames()` records a signed-in user's display name from the `name` (else `preferred_username`) claim, once per
  user and process, into the store's `IUserNames`; `app.MapTarolUsers()` serves `GET /users?id=a&id=b` →
  `{ "items": [ { "id", "name" } ] }` (operationId `TarolUsers`, `x-tarol-kind: me`), the caller's tenant only. Skill
  `tarol-user-names` ([docs/migration/client-contract.md](docs/migration/client-contract.md) §37,
  [docs/migration/persistence.md](docs/migration/persistence.md) §30). Upgrade: PostgreSQL store schema version 6, additive
  (table `user_names`); an application in `SchemaMode.VerifyOnly` runs `NpgsqlSchema.UpgradeScript(schema, 5)` first.
* `Tarol.Changes`, `Tarol.Persistence`, `Tarol.Queries`: reading reactions, one change per row of a query (N-8). An
  `[OnEvent<T>]` factory that takes a reader last (`IReactionReader<TSelf>`, e.g. `QueryRows`) returns `IAsyncEnumerable<X>`;
  `QueryRows.Rows<TRow>(…)` reads the event's tenant after the projection has handled the event (`QueryRowsOptions.Wait`, then
  `TimeoutException` and a retry). New: `ChangePipeline.Services`, `ChangeTestOptions.Services`, `ReactionSet.RunPositioned`,
  `PositionedReactionRunner`; TCHG006 has new messages; a creation cannot read. `ReactionSet.Run` now forwards the feed position
  (`GlobalPosition.Start` without one). Skill `tarol-reactions` ([docs/migration/changes.md](docs/migration/changes.md) §20).
* `Tarol.Queries`, `Tarol.Messaging.SignalR`: findings changed, pushed to the UI (N-10). `AddUiEvents(…, e => e.FindingsChanged())`
  publishes the empty `FindingsChanged` on `<app>.findings-changed` to a tenant's subscribers when a projection a finding reads
  (`FindingRule.Reads`) wrote rows of the tenant in this process: the first at once, a burst as one more at the end of the
  interval (default 1 s), with the batch's position. Findings that only the clock changes are not told: clients keep their timer.
  New in `Tarol.Queries`: `IProjectionObserver`, `ProjectionWritten`, `ProjectionHost.Observers` (set from DI by
  `AddProjections`), `FindingRule.Reads`. `Tarol.Messaging.SignalR` now references `Tarol.Queries`
  ([docs/migration/messaging.md](docs/migration/messaging.md) §34). Upgrade: additive, no schema change.

### In 0.1.0-preview.20: an optional enum in the OpenAPI document

#### Fixed

* `Tarol.Changes.AspNetCore` OpenAPI (Tarol Atlas upstream Net 7): a row, input or view member `E?` of an enum no longer
  puts `null` into the shared component of `E` (`{enum: [..., null]}`), which made a typed client read every use of `E` as
  nullable. The component keeps its members; the member is `oneOf [{type: null}, {$ref E}]` in place
  ([docs/migration/client-contract.md](docs/migration/client-contract.md) §36). Upgrade: the document changes, answers don't.

### In 0.1.0-preview.19: contexts of one solution (Tarol-Language D-46)

#### Added

* `Tarol.Changes.AspNetCore`: `IView<TAggregate, TSelf>.From(aggregate, ViewContext, CancellationToken)`, an asynchronous
  factory with the request's services (`ViewContext.Services`) and abort token, so a view can ask another context through a
  port; the generator awaits it and answers with an ETag by content, as for a contextual view. Views with the older
  factories generate the same code as before.
* `Tarol.Messaging`: a `[Consumes]` factory may return `TChange?` (nothing to do) or `IEnumerable<TChange>` (fan-out); each
  element runs with its own key (`MessageScope.ForElement`), so a redelivery commits each element once.
* `Tarol.Messaging`: a `[Publishes<T>]` method may take the event's aggregate as its last parameter: the worker loads the
  aggregate as it was right after the event and maps it with the event (`PublicationInfo.NeedsState`,
  `StatePublicationMapper`, `PublicationSet.StateAt`). Assemblies without such a publication get the same generated code.
* `Tarol.Persistence`: `IAggregateHistory.LoadAt(id, version, …)`, an aggregate as it was after one of its events (the stored
  state when the event is the stream's last, else a replay up to it), implemented by the in-memory and Npgsql stores. A new
  interface, so readers implemented outside Tarol keep compiling.
* Docs: a contracts project shared by the contexts of one solution ([docs/migration/messaging.md](docs/migration/messaging.md)).

#### Fixed

* OpenAPI: ids of two aggregates with one name (`Id<Rental>` and `Id<Contracts.Rentals.Rental>`) are one schema; the name
  registry refused the document. Any other two types of one name still fail.
* `InMemoryTransport` counts a delivery as pending until it is acknowledged (it stopped counting when a handler claimed it,
  so a simulation's clock could move while the handler ran), and a handler that threw no longer loses the rest of its run
  (Tarol-Language N-31).

### In 0.1.0-preview.18: the infrastructure clock, entry states, the conflict delay

#### Added

* `TarolBuilder.UseInfrastructureTime(TimeProvider)`: leases, retry backoffs and polling run on a clock of their own, so a
  simulation can stop business time without stopping the workers (`InfrastructureClock`; `InfrastructureTime` on the store,
  job and reaction options). `IOutbox.Due` counts the reactions due by business time. Without it nothing changes
  ([docs/migration/sagas.md](docs/migration/sagas.md)).
* `[Entry]` on lifecycle states: a creation may start in any marked state, not only the first
  ([docs/migration/state-transitions.md](docs/migration/state-transitions.md)).
* `DeliveryPolicy.ConflictDelay` (default 50 ms) and `DeliveryPolicy.Backoff(rowId, attempt, versionConflict)`.

#### Changed

* A reaction's first version conflict is retried after `ConflictDelay` instead of the regular backoff, so a hot stream's
  reactions no longer wait a second each (upgrade: no schema change).

### In 0.1.0-preview.15: findings (Tarol-Language 06), rollup columns (Tarol Atlas 07), the change log's targets

#### Added

* `Tarol.Queries`: findings (Tarol-Language 06): `FindingRule<TRow, TAggregate>` (a finding as the filters and ranges of a list
  query over a projection row, with `today` as a parameter), `FindingRegistry`, `AddFindings`, `IFindings` / `Findings`,
  `FindingsQuery`, `FindingsPage`, `Finding`, `FindingSeverity`, `FindingClock`, `FindingValues`, `IFindingAccess`; the
  skill `tarol-findings`. Strict range bounds `RangeBound.Above` (>) and `RangeBound.Below` (<) in both read stores, and
  `RangeBounds` (operator and test, one place for both); `FindingAccess.All` and `ProjectionTest<TRow>.Findings` for tests.
  Upgrade: additive; an existing `RangeFilter` answers as before.
* `Tarol.Changes.AspNetCore`: `MapTarolFindings` (`GET /findings`: the findings the caller may read, filtered by code,
  severity, aggregate and id, a list's edge and OpenAPI with the codes as an enum) and `IFindingScope<TAggregate>`.
* `Tarol.Audit`: the OpenAPI document publishes `MapAudit`'s bounds: `maxItems: 100` on the `target` array
  (`AuditQuery.MaxTargets`) and `minimum: 1`, `maximum: 200` on `limit` (`AuditQuery.MaxLimit`); they were only in the
  descriptions (Tarol-Svelte BC-27).
* `Tarol.Changes.AspNetCore`: `QueryParameter.MaxItems`, `Minimum` and `Maximum`, emitted as `maxItems`, `minimum` and
  `maximum` in a list entry's query parameter; `null` (the default) emits nothing.
* Rollup columns in `Tarol.Queries` (Tarol Atlas 07): `[Count<TRow>(reference)]` and `[Collect<TRow>(reference, member)]`
  on a projection row hold the number of rows of another projection whose reference column (a `Guid` or a list of ids)
  holds this row's id, or the distinct, sorted values of one of their columns, optionally filtered by a `bool` column
  (`Where`). Generated descriptors, no reflection, AOT-clean. Kept in step in the writing batch and transaction by either
  projection's writes (in memory and in PostgreSQL, under an advisory lock per rolled-up table); filterable, sortable and in
  the OpenAPI document like any column. Rebuild and ordering rules: `docs/migration/queries.md` §23.
* TQRY008: a rollup the store cannot keep in step. TQRY007 also refuses a copy of a rollup.
* `ProjectionRollups<TRow>.WaitForSources` and the rollup descriptor types for generated code and stores.

#### Changed

* `Tarol.Audit`: in the OpenAPI document, `MapAudit`'s `target` parameter is an array of UUIDs (form, exploded), as the endpoint
  reads it (up to `AuditQuery.MaxTargets`); it was one `uuid`, so a generated client could pass only one target. Upgrade: a
  regenerated client types `target` as an array (Tarol-Atlas request Net 05, item 1).
* A list of a row with rollups answers 503 while a projection it rolls up over builds; `IProjectionPositions.WaitFor`
  (`Tarol-Read-After`) waits for those projections too.
* A page's ETag of a row with copies or rollups hashes those columns' values: before, a rename re-copied into the rows left
  the ETag unchanged and `If-None-Match` answered 304 with the old value. A row read (`IRowQuery`) of such a row never
  answers 304 (its ETag stays the stream's version).
* `Tarol.Caching` does not cache pages of a row with rollups.
* `ProjectionTest<TRow>.CatchUp` runs the hosts in rounds until none reads more, and hosts the projections the row rolls up
  over.
* PostgreSQL: the re-fold, delete and retention paths of a projection with rollups, or that one rolls up over, run in one
  transaction with the recompute; such a projection's table gets an index `rm_<name>_v<n>_ref_<column>` (additive).

### In 0.1.0-preview.14: Tarol-Language N-21, Tarol Atlas's list-of-ids items

#### Added

* `[Read]` on an optional reference, `Option<Id<X>>` (N-21 from Tarol-Language): none reads nothing and
  `context.TryRead<X>(out var x)` answers `false`; an id is loaded like a required one, so a missing X is 422 `X.NotFound`
  unless `[Read(Optional = true)]`. Before, TCHG004 refused the member, so an optional reference could not be checked. Found by
  Tarol-Atlas (a link's account, a system's vendor). TCHG004's text now says "an Id<X> or an Option<Id<X>>".

#### Fixed

* OpenAPI: a list of ids (`IReadOnlyList<Id<X>>`, `Id<X>[]`) in an input, a view or a row describes its items (`string`,
  `uuid`, `x-tarol-id`); it was an `array` without `items`, which tarol-codegen refuses. Found by Tarol-Atlas (the components a
  certificate is installed on, the vendors that support a system).

### In 0.1.0-preview.13: Tarol Atlas upstream requests 01 … 04, Tarol-Language N-19

#### Added

* TVAL011 (warning) and its code fix (`Tarol.Validations.CodeFixes`, packed into `Tarol.Validations`): a `JsonSerializerContext`
  that reaches a value object of its own assembly must set `GenerationMode = JsonSourceGenerationMode.Metadata`; its default
  fast path writes `{"value":…}` past `ValueObjectJson.Resolver`, and the event codec cannot read it back (Tarol-Atlas
  upstream request 02; docs/migration/validations.md).
* `Tarol.Queries`: `[From<TRow>(reference, member)]` on a row member copies a member of another projection's row, found through
  a `Guid` reference column, and keeps it in step (a rename re-copies into every referencing row in the same batch; chains
  included). The copy is a column (filters, sorts). `IProjection<TRow>.Copies`, `ProjectionCopy<TRow>`,
  `ProjectionCopy<TRow, TFrom, TValue>`, `ProjectionCopies<TRow>`, `ProjectionBatch<TRow>.Referenced`,
  `IReadModelStore<TRow>.ReadModels` / `ClearCopies` / `Referencing` (default members), `ProjectionTest<TRow>.Models` / `Referenced`;
  TQRY007, a `[From]` the store cannot keep in step; `Tarol.Queries.Npgsql`: the re-copy in the batch transaction, an index
  `(tenant, reference)` per reference column (Tarol-Atlas upstream request 03; docs/migration/queries.md §21).
* `Tarol.Changes.AspNetCore`: a list endpoint binds a nullable array query member (`string[]? Tags`, `IReadOnlyList<T>?`) as a
  set filter from the repeated key (`?tags=a&tags=b`): overlap on an array column, IN on a scalar column; a value that does not
  parse is a `Format` field error. `QueryParameter.Multiple`; the OpenAPI parameter is an array of the element's schema. New
  TQRY005 messages for array members (Tarol-Language framework change N-19; docs/migration/queries.md §22).
* `Tarol.Primitives`: `[Unique(members…)]` on an aggregate root (`Name`, `Error`, `ReleasedIn`, `Comparison`), `UniqueComparison`,
  `UniqueKey<T>` and `UniqueKey` (`Compose`), `IAggregateRoot<T>.UniqueKeys` (static abstract, generated for every root);
  diagnostic TPRM037.
  `Tarol.Persistence`: `IUniqueClaims` (`RebuildUniqueClaims<T>`, `DeleteUniqueClaims`), `UniqueClaimsRebuild` (`Choose`),
  `UniqueDuplicate`, `UniqueClaim`, `UniqueClaimsEraser`, `StoreLookups.Stored<T>` and `Taken<T>`; both stores implement
  `IUniqueClaims`: unique keys claimed in the commit (Tarol-Atlas upstream request 01; docs/migration/persistence.md §28).

#### Changed

* `Tarol.Audit`: `MapAudit` is in the OpenAPI document as a list entry (`x-tarol-kind: list`, operation `Tarol.Audit`, its query
  parameters, `{ items: AuditRow[], next }`, `x-tarol-errors`), and answers like one: `Tarol-Read-After`/`Tarol-Stale`,
  `Tarol-Position`, a weak `ETag` with 304, cache headers, 503 `Projection.Building` while the log's version builds. New
  `AuditRow`, `AuditActorView`, `AuditJsonContext`; `AuditKind` is written by name by System.Text.Json. The generated OpenAPI
  transformer describes a `JsonNode` member as any JSON value instead of `{}` (Tarol-Atlas upstream request 04;
  docs/migration/audit.md, client-contract.md §33). Upgrade: a client that reads the log before its version is current gets 503.
* `Tarol.Audit`: an event without an audited member (a lifecycle step such as `Retired`) writes one row without a field, its
  alias in `Event` (`Created` on the object's first event, else `Changed`); before, it wrote none. Upgrade: raise the audit
  `Version` to add the rows for past events (Tarol-Atlas upstream request 04; docs/migration/audit.md).
* `Tarol.Audit`: `AuditQuery.Targets` (at most `AuditQuery.MaxTargets`, 100) lists several objects' rows in one page with one cursor;
  `MapAudit` reads a repeated `target` (before: the last value won). Both stores (Tarol-Atlas upstream request 04;
  docs/migration/audit.md).
* The remarks of `ValueObjectJson` and `EventCodec`, the READMEs and the `tarol-validations`, `tarol-persistence`,
  `tarol-persistence-npgsql` and `tarol-primitives` skills: a same-assembly context with value objects needs metadata-only mode as well as
  `ValueObjectJson.Options(context)`. Upgrade: such a context now warns; apply the code fix.
* A projection with `[From]` copies never reads the feed past the projections it copies from; host both. An erasure or
  retention of a referenced stream clears the copy. Upgrade: additive; adding a `[From]` member needs a new `Version`.
* Both stores claim an aggregate's `[Unique]` keys in the commit (lookups named `unique:<Name>`); a taken key fails the
  commit with the declared `Error.Conflict` (409). `StoreLookups.KeysOf<T>` returns them after the defined lookups,
  `IsDefined<T>` and `Find<T>` accept a key's `Name`, `Define` refuses names starting with `unique:`. `UseStore` registers
  `IUniqueClaims` and an `ErasureParticipant` (`unique-claims`) for a store that implements it: `DataSubjects.Participants`
  lists it before the participants of `AddDataProtection`. The generated `x-tarol-errors` of a change or creation lists the
  conflicts of the aggregate's `[Unique]` keys. Upgrade: additive, no schema change; run `RebuildUniqueClaims<T>` once for an
  aggregate whose streams exist before its `[Unique]`.

### In 0.1.0-preview.12: Tarol Atlas, application events to the UI without an event store (docs/migration/messaging.md §29, §30)

#### Added

* `Tarol.Messaging.SignalR`: `services.AddUiEvents(app, json, e => e.Event<T>(name) / e.Keyed<T>(name))` on a plain service
  collection, `IUiEvents.Publish(data, key?, tenant?)` in-process to the hub, keyed topics (hub `SubscribeKey`/`UnsubscribeKey`,
  groups `<tenant>/<topic>/<key>`, `PushedMessage.Key`, `HubErrors.Key`), `ITopicKeyAuthorizer` (async, fail closed),
  `MessagePushClient.Subscribe(topic, key, handler)`. One hub with `PushToUi`.
* `x-tarol-topics` marks keyed topics (`"keyed": true`; `ContractTopic.Keyed`), and the messaging generator writes
  `GeneratedUiTopics.AddUiTopics(OpenApiOptions)` into an app without generated HTTP entries.
* Presence (messaging.md §30): `UiEventsBuilder.Presence(name, of)` lists who is subscribed to each key of a keyed topic
  (`UiPresence`, `UiPresenceUser`, `SignalRJson.UiPresence`, `UiEvent.PresenceOf`, `UiPushTopic.PresenceOf`); `x-tarol-topics`
  writes `"presence"` (`ContractTopic.Presence`).

#### Changed

* `UiPushOptions.TenantClaim` may be `null` (no tenants). The hub refuses a client's publish to an application event topic.
  `PushedMessage` and `MessageHub` constructors gained a parameter (binary break; source-compatible for `PushedMessage`).
  The wire of existing messages is unchanged (`key` is omitted when `null`).

### In 0.1.0-preview.11: Tarol-Language N-16, a grant on related aggregates

#### Added

* Security: `IRelation` (the ids a caller is related to) and `RoleGrants.MayRelated<TChange, TAggregate, TRelation>(key, code)`:
  grants when the aggregate's key is related to the caller, else (if nothing else grants) a 403 with `code`; listed in
  `x-tarol-errors`.
* Changes.AspNetCore: `RelationScope<TQuery, TRelation>` and `services.AddRelationScope<TQuery, TRelation>(column)`: the list
  restricted to the same related ids.

### In 0.1.0-preview.11: Tarol-Language N-5, a grant with a condition

#### Added

* Security: `RoleGrants.May<TChange, TAggregate>(condition, code)`: a row rule as one line of the role map. It grants when the
  condition holds; otherwise, if nothing else grants, the 403 carries `code`. It never overrides another grant; `Read<T>`
  conditions grant unrestricted views, not lists. The endpoint generator lists the code in `x-tarol-errors`.

### In 0.1.0-preview.11: client contract, Tarol-Svelte BC-19 … BC-22

#### Added

* Changes.AspNetCore: `TarolEndpointMetadata.Aggregate`; the 201 `id` of a creation (and of a change that may start its
  aggregate) carries `x-tarol-id`, like id route values (BC-19).
* Persistence: `SubjectExportDocument`, `SubjectExportEvent`, `SubjectExportState`, the declared shape of a subject export; the
  admin entry's `GET {prefix}/subjects/{id}/export` documents it as its 200 (BC-20). An event's `data` and a state's `state` are
  `JsonObject` (`type: object`), so a typed client can generate them.
* Samples: `POST /auctions/{auction}/notes` and `ARTFLOW_REACTION_ATTEMPTS` (a dead letter in seconds), `bid-count` v1 below v2 (a
  superseded projection version) (BC-22).

#### Changed

* Changes.AspNetCore: `AddEndpoints` registers an `IAuthorizationMiddlewareResultHandler` that stamps `Tarol-Request-Id` on the
  authorization middleware's 401 and 403; an app's own handler is kept (BC-21).

### In 0.1.0-preview.10: Tarol-Language fixes

#### Added

* Persistence: `[Upcasts<TAggregate>]` on an `IEventUpcaster` lets the generated module (`[assembly: GenerateTarolModule]`) register it
  with the codec, so a host of modules needs no registration of its own (N-18, [docs/migration/persistence.md](docs/migration/persistence.md)).

* Application layout (owner decisions AL-1 … AL-9, [docs/migration/application-layout.md](docs/migration/application-layout.md)): the
  convention [docs/architecture/application-layout.md](docs/architecture/application-layout.md) (one folder per aggregate, file names
  `Name.Role.cs`, the safe and unsafe moves with their sources) and the agent skill `tarol-application-layout` in the meta-package
  `Tarol`; `tarol-overview` points to it. Documentation only: no API or behaviour change.

* Validations: an `IValidatable` input may declare `static void Validate(TSelf value, ref ValidationErrors errors)`, a rule across its
  members; the generated `Validate` calls it after the members' own rules (N-17, [docs/migration/validations.md](docs/migration/validations.md)).
  Inputs without it are unchanged.

#### Fixed

* OpenAPI: a value object that only a view shows (no input carries it) is described with its type and rules instead of the
  empty schema `{}`, which `tarol-codegen` refused ("a schema without a type"). Found by Tarol-Language's generated views
  ([docs/migration/client-contract.md](docs/migration/client-contract.md) §25). The document gains schemas; nothing else changes.
* OpenAPI: `x-tarol-errors` also lists a change's lifecycle code `<Enum>.NotAllowed` (a `RequireTransitionTo` in its behaviour)
  and the constant codes its row rules `Deny` with (`ChangeHandler<TChange, TAggregate>`; a `Read<T>` rule for every view of
  `T`, a `ViewHandler<TView, T>` for its view). The generated client's code unions and a catalogue test now see them (§26).
* OpenAPI: a change or creation of a `[PerTenant]` aggregate (and its view without a route value) lists `Tenant.Required`; a
  load-or-start change (`IOrStart<T>`) no longer lists `<T>.NotFound`, which it can't answer (§28).
* OpenAPI: `T?` of a value object or enum beside `T` is `T` or `null` (`oneOf [null, $ref T]`) instead of failing the whole
  document with "schema name … belongs to two types" (§27).

#### Changed

* Application layout after moving all ten Tatalu contexts (decisions AL-10 … AL-13 for review,
  [docs/migration/application-layout.md](docs/migration/application-layout.md)): large roots split by topic as
  `X.Aggregate.<Topic>.cs` / `X.Values.<Topic>.cs` (the generated state writer follows the file order of a `partial` root's
  parts; the schema does not), existing sub-namespaces stay, what `Contracts/` holds, `Projections/`. Convention and skill
  `tarol-application-layout` updated. Documentation only: no API or behaviour change.

### In 0.1.0-preview.9: JSON context checks

#### Added

* JSON context checks (owner decision J-1 (b)): TPRM035 (warning) reports a type Tarol serializes (events and JSON state members
  of codec-registered aggregates, endpoint inputs with a body, views, list and row query rows, webhook payloads) that no
  `JsonSerializerContext` of the assembly generates; TPRM036 (info) reports an entry the context generates anyway through
  another entry. Code fixes in the new `Tarol.Primitives.CodeFixes` assembly (packed into `Tarol.Primitives`) add and remove
  the entries.

### In 0.1.0-preview.8: Tatalu feedback, round 3 after preview.7

#### Added

* Capability links (TN-50, owner decision S-1): `[Endpoint("POST /…/{tenant}/{token}/…", Capability = true)]` on a change or
  a creation is anonymous, takes the tenant from the route and asks the registered `ICapabilityCheck` (`CapabilityRequest`) for
  the actor; no principal reaches the pipeline. `ChangeEndpoints.CapabilityInvalidCode` (`Capability.Invalid`, 404). TWEB002 and
  TWEB003 report a capability entry on a read, with a `Policy`, or without `{tenant}` and `{token}`; a host that maps one without
  a check does not start.
* Rows of an SQL projection that list and row queries read (TN-54, owner decision P-2): `[Projection(…, Sql = true, Aggregate =
  typeof(X))]` (columns only, no `When`; `X` is the aggregate whose `Read<X>` grant the endpoints need), `IProjection<TRow>.Sql`, `ISqlProjection<TRow>` (name and version from the row), `NpgsqlRows<TRow>` (`Prepare`,
  `Write`, `Remove`, `Table` in the batch transaction); `ProjectionsBuilder.Add<TRow>()` refuses such a row, and a module does not
  host it.


### In 0.1.0-preview.7: Tatalu feedback, round 3 after preview.6

#### Added

* Projection rows per entity: `[Projection(…, PerEntity = true)]`, `IProjection<TRow>.PerEntity`, `Versioned<TRow>.Stream`,
  `IReadModelStore<TRow>.RemoveStreams`; a per-entity read table has an indexed `stream_id` column (TN-54, owner decision P-1).
* Several events may publish one contract version with the same record (TN-83, owner decision R-4): TMSG005 reports only two
  records per contract version or two methods for one event; `PublicationInfo.EventTypes`.
* Reaction fan-out and skip (TN-47, owner decisions R-1, R-2): an `[OnEvent<T>]` factory may return `X?` (null: nothing runs) or
  `IEnumerable<X>` (one change per element, keyed per element target); `ChangeOutcome.Skipped`, `ChangeOutcome.Nothing`,
  `ChangeOutcome.Skip(reason)` for `Load`; `ReactionSet.Each`, `Skip`, `Element` and `Options(reaction, recorded, element)`.


### In 0.1.0-preview.6: Tatalu feedback, round 3c (owner decisions 2026-11-26)

#### Added

* `ILoads<T, TData>` and `Loaded<T, TData>`: data from `Load` to `Execute` (TN-41).
* `Id<T>.Derive(scope, parts)`, `IStartable<T>`/`IOrStart<T>` (load or start), `ChangeContext.LocalNow`/`Today` (TN-42).
* `ViewContext` and `From(aggregate, ViewContext)`; `Restricted` views with `MayRead<T, TView>()` and `ViewHandler<TView, T>`;
  `IChangeAuthorization.MayBeGranted` and the startup grant check; `IAccessObserver` and `Sensitive` entries (TN-43, TN-59).
* Range filters: `RangeFilter`, `ListQuery.Ranges`, `[AtLeast]`/`[AtMost]` list members (TN-44).
* `Result.Rejected`: a refusal that commits its events, stored with the idempotency key (TN-46).
* `IStreamIds` and `UseStoreTenants<T>()` (TN-56).
* `OperationContext.Capture` from `Tarol-Device`/`Tarol-Captured-At`, `IDeviceGate` and `UseDeviceGate()` (TN-60).
* Skills `tarol-reactions` and `tarol-list-endpoints` (split from `tarol-changes` and `tarol-queries`).
* `Tarol.Audit` and `Tarol.Audit.Npgsql`: the change log from the event feed, with sensitive reads and denials (TN-64); audit marks
  `[NotAudited]`, `[AuditRemoved]`, `[AuditTime]` in the event catalog; non-generic `EventCodec.TryDescribe`/`Encode`/`SubjectsOf`/`SealStored`.
* The capture of an offline device stored with PostgreSQL events (TN-60b); tarol-client sends the capture headers when a device is set (TS-41).

#### Changed

* A change whose commit started its stream answers 201 (an `ILoads` load-or-create answered 204) (TN-42).
* An endpoint nobody may call stops the host in Development, warning 1003 elsewhere (TN-43).
* PostgreSQL store schema version 5: `idempotency_keys.refusal` (additive) (TN-46).
* The violation JSON writes `reasons` (TN-46).

### In 0.1.0-preview.6: Tatalu feedback, round 3b

#### Added

* `static TRow Empty(RecordedEvent r)` starts a projection row for any instance `When` (TN-54).
* `IRowQuery<TRow>`: a GET answering one projection row, `x-tarol-kind: row` (TN-54).
* Effects with a due time: `EffectSet.Add(name, handler, dueAt)`, `MessagingBuilder.Effect<TEvent, THandler>(name, dueAt)` (TN-63).
* Enums as route values of changes and views, `RouteValue.Values` (TN-34).
* `JobTest.BeforeEachRun` (TN-57).

### In 0.1.0-preview.6: Tatalu feedback, round 3 (TN-69 … TN-83; [docs/migration/tatalu-round-3.md](docs/migration/tatalu-round-3.md))

#### Fixed

* Projection columns named like reserved words (`from`, `order`) are quoted; a projection whose storage cannot be prepared
  logs 12004 and names its failure (TN-69).
* A reaction's due time with an offset is stored as its UTC instant in both stores (TN-70).
* Lazily started Npgsql listeners no longer inherit the first request's trace (TN-71).
* All projection-gate locks of a process share one connection (was one per projection) (TN-72).

#### Added

* `ProjectionHost.LastFailure`, `ProjectionFailure`, `ProjectionHosts.Failing` (TN-69); `NpgsqlProjectionGate.Locks`,
  `UseNpgsqlBus(options)` on the registered data source (TN-72).
* TCHG012: a reaction or job name declared in two assemblies; `DeclaredNamesAttribute` (TN-74).
* `Tarol.Kernel.TimeZones.Find/TryFind` (IANA and Windows ids without ICU); jobs resolve zones with it (TN-75).
* `ChangeTestOptions` (codec, lookups, reactions, `RunReactions`), `ChangeTest.History`, `ChangeTest.StoredStateMatchesReplay`,
  `ReactionRun`, `ChangeTestOutcome.Reactions` (TN-76, TN-15).
* `Error.ConfirmationRequired`, `Error.Confirmable`, `Error.Arguments`, `ChangeContext.Confirmed`, `ChangeOptions.Confirmed`,
  header `Tarol-Confirm`, problem `confirm` (TN-37).
* `[Reads<T>]` (`SameIdAs`, `Optional`), `[Read(Optional = true)]`, TCHG013 (TN-40).
* `[Scale(n)]`, `ValidationCodes.Scale`, `Rules.Scale`, OpenAPI `multipleOf` (TN-53).

#### Changed

* TCHG004 allows a `[Read]` of the target's type next to the target member (TN-40).
* `ChangeTest.When` with a principal but no authorization throws instead of answering `Auth.NotConfigured` (TN-76).
* A view's factory is called through `IView`, so it may be implemented explicitly (TN-77).

### In 0.1.0-preview.6: Tatalu feedback, round 2 (TN-19 … TN-68; [docs/migration/tatalu-round-2.md](docs/migration/tatalu-round-2.md))

#### Fixed

* Several `[PersonalData(Subject = …)]` members with one subject no longer fail on `Append` (TN-19).
* TPRM013 no longer reports `with` expressions and object initializers; TPRM022/023 count deconstructing assignments, and
  TPRM013 reports them in behaviour methods (TN-21, TN-14).
* Two different types with one OpenAPI schema name fail the document instead of overwriting each other (TN-22).
* A member missing in a nested input record is `Required`; `DateOnly`/`TimeOnly` value objects write the bare value (TN-23).
* `x-tarol-topics` is written when only the host references `Tarol.Messaging.SignalR` (TN-24).
* An erasure no longer fails while projections build (TN-25).
* TCHG006 names a type that does not resolve (TN-28); TVAL009 checks the type used, not the whole context (TN-29).
* `x-tarol-errors`: `[Read]` targets' `NotFound`, `Invalid.Field` codes; no unreachable `AlreadyExists` or `ILoads`
  `NotFound` (TN-30, TN-38).
* Enums are described by name when the entries write names, also BCL enums; the HTTP JSON options ask the application's
  contexts first (TN-33, TN-11).

#### Added

* TPRM034 (computed property next to personal data) and `InMemoryAggregateStore.AssertNoPlaintext` (TN-20).
* `[OpenApiSchemaName]`, `[ContractType]` (`x-tarol-types`), `[ContractConstant]` (`x-tarol-constants`) in `Tarol.Kernel`
  (TN-22, TN-35).
* `Option<T>` is written in place as `oneOf [null, $ref T]` (no `OptionOfX` components); value objects of referenced
  assemblies get type and rules; computed non-nullable members are required (TN-31, TN-32, TN-27).
* `ProjectionHosts.WaitUntilCurrent`, `ProjectionHost.WaitUntilCurrent`, `ProjectionsBuilder.ReadyWhenCurrent`,
  `ProjectionOptions.ErasureWait` (TN-26, TN-25).
* `Error.Reasons`, `Error.Conflict(code, reasons, detail)`, problem `reasons` (TN-36).
* `ChangeContext.TryRead`, `Reads.Find` (TN-40); `TopicRules.Subscribe/Publish(topic, params roles)` (TN-61);
  `IContractTopics`, `ContractTopic` (TN-24).
* Design notes: view-access, change-reads, audit, files, web-push, tenant-membership, data-protection-round-2.

#### Changed

* A change without an expected version is loaded and decided again when it loses a race, up to 3 times
  (`ChangePipeline.ConflictAttempts`, TN-45). Before, the conflict was always returned.

### Documentation in 0.1.0-preview.6

* README: consuming the packages from GitHub Packages with `<auditSources>` (nuget.org) against NU1900 (TN-18); the
  `tarol-overview` skill names the error.

### Added in 0.1.0-preview.6

* List scopes (TN-6, from Tatalu): `IListScope<TQuery>` (`Tarol.Changes.AspNetCore`) restricts a list to the rows the
  caller may see, from domain data; `[Endpoint(…, RequiresScope = true)]` makes it mandatory (startup fails without it).
  Set filters (`SetFilter`, `ListScope`, `ListQuery.Sets`, `ListQuery.Within`) in `Tarol.Queries`: `= ANY(…)`, overlap over
  an array column, or the row id; an empty set is an empty page. They bind the cursor and the page cache key; OpenAPI
  marks the list `x-tarol-scoped`.
* Array columns: `T[]` and `IReadOnlyList<T>` members of Guid, string, short, int, long or an int enum
  (`ProjectionArrayColumn<TRow, TElement>`, PostgreSQL arrays with a GIN index).

* `DateOnly` and `TimeOnly` projection columns (TN-7): `date` and `time`, filterable and sortable (`ColumnType.Date`,
  `.Time`, `ColumnValues.Time`); list query strings take `yyyy-MM-dd` and `HH:mm[:ss[.fffffff]]` (`ChangeEndpoints.TryDate`,
  `.TryTime`), OpenAPI formats `date` and `time`.

* Per-tenant singleton aggregates (TN-2): `[PerTenant]` on a root (`Tarol.Primitives`; `IAggregateRoot<T>.PerTenant`); the
  pipeline loads the caller's tenant's one, so a change needs no `Id<T>` member and an entry no `{id}` (`GET /settings`);
  `TenantAggregates.IdOf<T>` (`Tarol.Changes`) gives the id; `ChangeEndpoints.LoadTenant<T>`.
* Modules for applications of several assemblies (TN-8): `[assembly: GenerateTarolModule]` generates `GeneratedModule.Module`
  (`TarolModule`: JSON contexts, aggregates, reactions, jobs, projections, HTTP entries, OpenAPI); `AddTarol(params
  TarolModule[])`, `ProjectionsBuilder.AddModules()`, `JobsBuilder.AddModules()`, `SecurityModule`, `app.MapModules()`,
  `modules.ConfigureOpenApi(o)`. `AddTarol(IReadOnlyList<IJsonTypeInfoResolver>, …)` and
  `ValueObjectJson.Options(IReadOnlyList<IJsonTypeInfoResolver>)` take several JSON contexts (TN-10).

### Changed in 0.1.0-preview.6

* The generated OpenAPI operation transformer completes only its own assembly's operations, once (TN-9): with two
  assemblies no parameter or "Policy" paragraph appears twice.
* `DateOnly` and `TimeOnly` members of a projection row get a column (they were jsonb-only); `Prepare` adds and fills it
  on an existing read table.
* Array members of a projection row get a column. `NpgsqlReadModelStore.Prepare` adds the missing columns to an existing
  read table and fills them from the stored rows (no rebuild). `[Sort]` on an array member reports "takes set filters
  only" (TQRY004).
* `Tarol.Caching`'s `PageKey` includes the set filters.

### Added in 0.1.0-preview.5

* The event's revision and feed position in every published message and UI push (BC-23): `Message.StreamVersion`
  (`ce-streamversion`, the stream version after the event, a view's `ETag`) and `Message.Position` (`ce-position`, the
  event's feed position as `Tarol-Position` writes it), set by `Message.Of` and the new `Message.Of(PositionedEvent, …)`;
  `PushedMessage.Revision` and `PushedMessage.Position` (JSON `revision`, `position`; `null` for a client's publish), so a
  UI client skips a message it already has and re-reads a list with `Tarol-Read-After`. `IOutboxRowHandler.RunPositioned`
  (a default member) gives a row handler the claimed event's position; the reaction worker calls it.
* `x-tarol-topics` in the OpenAPI document (BC-25): with `PushToUi` (`Tarol.Messaging.SignalR`) and the generated
  `AddTarolEndpoints()`, every UI push topic as `{version?, stream?, schema?, subscribe?, publish?}`, the contract record's
  schema in `components/schemas`. New API: `UiPushTopic`, `UiPushTopics` (`Tarol.Messaging.SignalR`);
  `PublicationInfo.ContractType`, `.EventType`, `.Stream` (`Tarol.Messaging`, filled by the generator);
  `TarolBuilder.OutboxRows` (`Tarol.Persistence`).

### Changed in 0.1.0-preview.5

* `PushedMessage`'s constructor and `Deconstruct` take `Revision` and `Position` as two more (optional) parameters: binary
  breaking, recompile callers. Messages without the new headers still read (`null`); a malformed one reads as absent.

### Changed in 0.1.0-preview.4

* Dependencies: `NATS.Net` 3.4.0 (was 3.3.2; the dependency of `Tarol.Messaging.Nats`); `Microsoft.CodeAnalysis.CSharp`
  and `.Analyzers` 5.12.0 (was 5.9.0) for the generators, the compiler of SDK 11.0.100; `Testcontainers`,
  `.PostgreSql`, `.Nats`, `.RabbitMq` 4.17.0 (tests only). CI: `actions/checkout` v7.0.1, `setup-dotnet` v6.1.0, `cache`
  v6.1.0, `upload-artifact` v7.0.2, `download-artifact` v8.0.2, all on Node 24 (the Dependabot PRs #84 … #90 in one).

### Added in 0.1.0-preview.2

* `tag.yml` (Actions → Tag): creates the release tag `v<version>` on `main` after `eng/release.py check` and starts
  `release.yml` on it, for releases without local git. `release.yml` now also publishes when dispatched on a `v*` tag.
  (Listed under `[Unreleased]` until now; it was merged before the `v0.1.0-preview.2` tag, `9b68afc`.)

* `x-tarol-rules` in the OpenAPI document (BC-4): every rule-carrying schema (value objects, members of multi-field and class
  value objects and of `IValidatable` inputs, `Count`) lists `{rule, code, min?, max?, pattern?, flags?}`; `IgnoreCase` is
  `flags: "i"`, Unicode categories `"u"`; `x-tarol-email` describes `[Email]`; a list of value objects gets its `items`.
  TVAL010 (warning) in `Tarol.Validations`: a `[Pattern]` that is not ECMAScript-compatible.

* TWEB007 (warning, CC-5): an entry's input or view member `Option<T>` with a parameter default; ASP.NET's OpenAPI document
  throws on it.

* `MapTarolMe(pattern = "/me")` in `Tarol.Changes.AspNetCore` (BC-13, CC-8): `{subject, actor, tenant, roles}` of the caller by the
  entries' rules, authenticated only, in the OpenAPI document (`x-tarol-kind: me`).

* `Tarol-Request-Id` on every Tarol answer and `traceId` in every problem (BC-11, CC-6): the request activity's trace id, else
  `TraceIdentifier`; exposed by `TarolHeaders.Exposed`, in the OpenAPI document. New: `TarolHeaders.RequestId`,
  `ChangeEndpoints.RequestId`.

* `errorDetails` next to `errors` on every 400 (BC-5): per JSON path `[{code, detail?}]`, the rule's detail such as the bounds
  (`"3..60"`); written directly and through `IProblemDetailsService`; in the `TarolProblem` schema.

* `samples/Sagas` for a browser e2e (BC-9): a PKCE user-agent app and human users in Zitadel, the message hub with the topic
  `artflow.bid-placed`, a `[Range]` rule on `CreateAuction.Reserve`, CORS, short-lived tokens (`ARTFLOW_TOKEN_LIFETIME`), a
  stay-up mode (`ARTFLOW_STAY_UP=1`), and the sample built in CI. `ZitadelOptions.ClockSkew` (default: JwtBearer's 5 minutes).

* OpenAPI for typed clients (BC-3): the generated transformers add the `TarolProblem` component to every problem response,
  `x-tarol-kind`, `x-tarol-errors` (static codes, also the domain's literal `Error.*` codes), `x-tarol-id`, the
  `Tarol-Position`/`Idempotent-Replayed`/`Tarol-Stale` headers, `number` instead of `["number","string"]` + pattern,
  `Option<T>` as `T | null`, and describe `MapTarolSearch` and `MapTarolAdmin`. New: `TarolEndpointMetadata.Errors`,
  `RouteValue.Aggregate`, `TarolAdminEndpoints.OpenApiTag`; `AddOperations` adds `OperationsJson` to the HTTP JSON options.

* `ZitadelOptions.HubPath` (default `/tarol/messages`, BC-2): under the hub's path `AddZitadel` reads the bearer token from the
  query string `access_token`, as browsers' WebSockets need; elsewhere a query token is ignored. `UiPushOptions.CloseOnAuthenticationExpiration`
  (default `true`, BC-15): the hub closes a connection when its token expires.

* `TarolHeaders` in `Tarol.Changes.AspNetCore` (BC-1): the request headers a browser client sends (`Allowed`), the response
  headers it must read (`Exposed`), and `CorsPolicyBuilder.WithTarolHeaders()`; a CORS recipe in the README; the sample's API
  allows `http://localhost:5173`.

* The search guide `docs/search/README.md`; ArtFlow (`samples/Sagas`) searches auctions, bids and bidder profiles (step 18G).
* `Tarol.Search.Typesense` (step 18F): the Typesense adapter (HttpClient, no SDK): a collection per version, English and German
  stemming with folding, Tarol's query syntax through one `multi_search` (OR alternatives, locales, the exact token), the shared
  typo rule, counts, highlights, synchronous writes, a readiness problem while the server does not answer.
* `Tarol.Search.OpenSearch` (step 18E): the OpenSearch adapter (HttpClient, no SDK): an index per version, folding and
  English/German analysers, Tarol's query syntax, a fuzzy typo fallback by the shared rule, exact counts, highlights, a readiness
  problem while the cluster does not answer. `ISearchCheckpoints` in `Tarol.Search`, `NpgsqlSearchCheckpoints` and
  `UseNpgsqlSearchCheckpoints` in `Tarol.Search.Npgsql`. Test-only package `Testcontainers` (MIT) pinned.
* `MapTarolSearch` in `Tarol.Changes.AspNetCore` (step 18D): `GET /search` over every searchable type the caller may read
  (`Read<T>`), in its tenant, its subject and roles as the audience; read-after, 503 while building, weak ETag and 304.
  `ISearchAccess` and `SearchRegistry.Readable` in `Tarol.Search`.
* `Tarol.Search.Npgsql` (step 18C): PostgreSQL full-text search in the store's database: a table per index version, a GIN led by
  the tenant, ranking within the first 1,000 matches, German/English/simple with accents folded, a trigram typo fallback, counts,
  snippets, blind tokens; documents and checkpoint in one transaction; the previous version answers while a new one builds.
* `Tarol.Search` (step 18B): global search over aggregates and their entities: `[Searchable]`, `[SearchTitle]`,
  `[SearchAudience]`, `[SearchLanguage]` with a generator (TSRCH001–TSRCH005), the port `ISearchIndex`, `SearchHost` on the
  projection machinery, `ISearch`, the in-memory index, `SearchTest`, `SearchEraser` (erasure, retention, export); in the
  meta-package `Tarol`.
* Design of step 18, global search: `docs/architecture/search.md`, `docs/migration/search.md` (GS-0 … GS-12) and the probes under
  `docs/migration/probes/search/` (PostgreSQL full-text search and `pg_trgm`, Meilisearch, Typesense, OpenSearch at 10k–1M
  documents). No package code yet.

* `IOutbox.Release` (default member) hands a claimed row back unrun and uncounted; `IPageCache.Clears` (default member) counts
  cache clears; `NpgsqlTracing.AutoPrepareUnlessSet`; `ViolationJsonConverter`.
* Store schema version 4 (compatible from 1): the index `streams_retention` on `streams (type, updated_at)`.

### Changed in 0.1.0-preview.2

* The message hub's refusals are `<code>: <detail>` with documented codes (BC-12, CC-7): `Hub.Forbidden` (was `Forbidden:`),
  `Hub.Topic` (was `Topic:`), `Auth.Tenant`; constants and `CodeOf` in the new `HubErrors`. **Breaking** for clients that
  matched `Forbidden:` or `Topic:`.

* A list answers 400 (`errors.<key>: ["Unknown"]`) for a query key that is not one of its filters, `sort`, `after`, `limit`,
  `offset` or `count` (BC-14); it ignored them, so a typo listed unfiltered rows and `?seller=` on a claim-bound list was
  silently dropped. Keys compare without case. New: `ChangeEndpoints.UnknownKeyCode`.

* `ProjectionHost` can be derived from outside `Tarol.Queries` (step 18A): its constructor and `Prepare`, `LoadCheckpoint` and
  `Write` are `protected` (were `private protected`); `Write`'s last position parameter is named `through`. Behaviour unchanged.

* `NpgsqlSchema.Version` is 4. The data sources Tarol builds set `Max Auto Prepare=64` unless the connection string sets it.
* The data-subject endpoints (`…/subjects/{id}/export|erase`) require `?tenant=` (400 without it).
* `Violation` JSON is read in any member order and accepts only `ErrorType` names for `type`.
* Zitadel: roles come only from this project's claim and only when granted in the user's organisation, which also sets the tenant.

### Fixed in 0.1.0-preview.2

* The search index's erasure participant failed in a process whose `SearchHost` never ran (an API process, where the host stays
  gated): the Npgsql index had no table yet (`42P01`), so every erasure through the admin entry was incomplete (`failed:
  ["search"]`). `SearchHost.Reindex` and `Remove` prepare the index once first.

* A change entry answers 415 for a non-empty body without a JSON `Content-Type` (BC-16); routing refused other media types
  already, but a body with no `Content-Type` was parsed as JSON. New: `ChangeEndpoints.ReadJson`, `ChangeEndpoints.IsJson`;
  the generated entries call `ReadJson`.
* `Idempotency.KeyReused` (422) and `Idempotency.DuplicateKey` (409) name the key only in their detail (BC-17); the scope
  (`http:User:<sub>:POST /auctions`) is logged by the pipeline (events 7004, 7005) instead of answered.
* `samples/Sagas/apphost.sh` passes `?tenant=` to the data-subject export and erase (400 since the tenant fix).

* The admin entry (`MapTarolAdmin`) answers every error as `application/problem+json` with a `code` (`AdminProblems`), and an
  incomplete erasure as 409 `DataProtection.ErasureIncomplete` with the failed participants instead of an unhandled 500 (BC-10).
  **Breaking (wire):** the body was `{"error":"…"}`; `AdminError` is no longer written. Redrive and discard of an unknown id
  have a problem body now. New: `GET {prefix}/dead` lists the kinds; `IIncompleteErasure` in `Tarol.Persistence`, implemented
  by `ErasureIncompleteException`.

* Search snippets are plain text with highlight offsets (BC-8, CC-1): every provider (in-memory, Npgsql, OpenSearch,
  Typesense) returned raw text with `<b>` markers, so markup in a document reached the client unescaped. **Breaking (wire):**
  `GET /search` hits carry `snippet` as text and `highlights: [{start, length}]`. New in `Tarol.Search`: `SearchHit.Highlights`,
  `SearchHighlight`, `SearchSnippets` (`Open`, `Close`, `Parse`, `Hit`) for index implementations.

* Views and search answer 304 for a weak tag (`W/"5"`), a list of tags or `*` in `If-None-Match`, like lists (BC-7): one
  RFC 9110 §13.1.2 matcher for the three; they compared the header verbatim.

* The list page's ETag covers `next` and `total` (BC-6): a row appended behind a full last page answered 304 and hid the new
  page. `Cursor.ETag(rows, next, total)` is new; `Cursor.ETag(rows)` is unchanged (docs/migration/client-contract.md §5).

* Messaging: one failed subscription restarts all of them instead of staying dead; a re-drive never loses its dead letter, and a
  `SourceMismatch` letter stays dead; the Npgsql bus hands a batch's tail back once half its lease has passed; RabbitMQ nacks a
  delivery whose retry copy the broker refused, and its retries go to six fixed delay queues (`.retry.1s` … `.retry.1h`) so a
  short retry never waits behind a long one.
* Jobs: a failed lease extension is retried, and the run is cancelled before its lease could run out.
* Persistence: an undecodable outbox row no longer stalls its batch; commits ignore a late cancellation; an erased key is never
  cached across a read; each SQL text is built once; `RebuildStates` pages in primary-key order.
* Sagas: a slow batch no longer runs its tail after the lease.
* Changes: a concurrent run under the same idempotency key returns the stored outcome instead of a 409.
* Caching: a page read before an erasure is not cached after it.
* Kernel: actor kinds are matched by name only (`"1"`, `"User,Service"` refused); `OperationContext.Actor` is never null.
* Generators and analyzers: no id registration for markers nested in generic types; a record deriving from an input that adds
  parameters is reported (TVAL002); TRES002 does not report the awaited `Tap` extensions.
* CI runs every integration-test project (DataProtection and Operations were left out).
* SignalR: a push connection that closes again during the client's own restart is started again instead of staying disconnected.

### Added

* `Tarol` (step 17C), the meta-package: one reference for the 17 in-process packages (every generator included); the
  store, the read tables, the transports, SignalR and Zitadel are referenced separately. Agent skill `tarol-overview`.
* Release (step 17E, 17F): `release.yml` (a tag `v*` re-runs CI, packs, checks, writes these notes and publishes to
  GitHub Packages), `eng/release.py`; PDBs embedded in the DLLs (no `.snupkg`).
* The public API baseline (step 17B): every runtime package lists its public API in `PublicAPI.Shipped.txt` /
  `PublicAPI.Unshipped.txt` (3,694 lines), checked by `Microsoft.CodeAnalysis.PublicApiAnalyzers`; `eng/public-api.py`
  writes the files from the analyzer's own output.
* CI (step 17A): actions pinned to commit SHAs, CodeQL code scanning for C#, every .NET security rule an error except
  CA2100 and CA5394.
* Repository foundation: layered build configuration, central package management, packaging conventions
  (README, agent skills and bundled generators in every runtime package), CI.
* `Tarol.StronglyTypedId`, migrated from CLorat/Tarol with: open generic JSON converter (no reflection fallback),
  allocation-free JSON reads, `Id<T>.New(TimeProvider)`, `IComparisonOperators`, generator registration of ids
  inherited from generic bases, diagnostic TSID001, agent skill `tarol-strongly-typed-id`.
* `Tarol.Results`, migrated from CLorat/Tarol and redesigned on C# 15 unions: `Result<T>` and `Result` are
  non-boxing `[Union]` structs (16/24/8 B instead of 48–64 B); failures are a closed `Violation` with exactly two
  kinds, `Invalid` (`FieldError`s) and `Error` (`ErrorType`, code, detail); `default` is `Error.Uninitialized`;
  `ValueTask` pipelines with `CancellationToken`; AOT-safe JSON envelope; bundled analyzers TRES001–TRES003;
  agent skill `tarol-results`.
* `Tarol.Options` (step 3), a package of its own with no dependencies: `Option<T>`, a non-boxing `[Union]` struct of
  `T` and `None`, the same API for value and reference types, `default` = `None`; `Map`, `Bind`, `Filter`, `Match`,
  `GetValueOrDefault`, `GetValueOrThrow`; `T?.ToOption()`, `ToNullable()`; JSON = the value or `null` (the `T?` wire
  format); bundled analyzer TOPT001–TOPT004; agent skill `tarol-options`. `Tarol.Results` depends on it and adds
  `option.ToResult(violation)` and `Result<T>.ToOption()`.
* `Tarol.Kernel` (step 4): `Actor` (`Anonymous`, `User`, `Service`, `System` on behalf of a user; no personal data),
  `OperationContext` (actor, `Option<Id<ITenant>>`, `Id<ICorrelation>`, `Option<Id<ICausation>>`; `Start`, `CausedBy`,
  `AsSystem`) with a fixed AOT-safe JSON contract; bundled analyzer TKRN001 (system clock read, inject `TimeProvider`);
  agent skill `tarol-kernel`. Concept notes on time, identity, tracing and security in `docs/architecture/`.
* `Tarol.Validations` (step 5): rule attributes `Range`, `Length`, `Pattern` (timeout), `Email`, `NotEmpty`, `Count`
  declared once on `readonly partial record struct` value objects; the bundled generator writes `Create(…) : Result<T>`,
  `Check`, limit constants, a conversion to the field, comparisons, an invariant `ToString` and a trusting JSON converter
  (old events always load), and implements `IValidatable` on input records (`Validated()`: all field errors with input
  paths such as `Lines[1].Quantity`, 0 B when valid). `ValueObjectJson` for source-generated contexts in the same
  assembly; diagnostics TVAL001–TVAL009; agent skill `tarol-validations`. Concept note `docs/architecture/validation.md`.
* `Tarol.Primitives` (step 6, part A): event-sourced `AggregateRoot<T>` and child `Entity<TRoot, T>` (`EntitySet`,
  `EntityRef`, children with several owner types via `CreatedIn<TParent>`); events are pure-payload records deriving from
  the library's nested `Event`/`Created`/`Deleted` bases (`sealed record Repriced(decimal Price) : Event;`), routed with a
  `StreamEvent` (version, entity id, parent id) beside them; a bundled generator writes the dispatch (target, owners,
  root), identity maps, cascade, strict replay, `Rehydrate`, `EventTypeOf` and the invariant check; `[Invariant]` rules
  returning `Result` run at the hand-off (`AggregateChanges.Prepare`), never on replay; a throwing `On` handler poisons
  the instance; `RecordedEvent` for stored events with Kernel's `OperationContext`; `AggregateTest` given/when/then
  helper; diagnostics TPRM001–TPRM015 (including "state assigned outside an On handler" and "rule, throw, clock or Raise
  inside an On handler"); agent skill `tarol-primitives`. Concept note `docs/architecture/domain-core.md`.
* `Tarol.Primitives` (step 6, part B): stored state. Every aggregate gets generated `StateSchema`,
  `WriteState(Utf8JsonWriter, aggregate, options)` and `ReadState(id, ref Utf8JsonReader, options) : Option<T>` on
  `IAggregateRoot<T>`: every instance field of the root and its entities as queryable camelCase JSON (children nested by
  id, `id`/`version`/`schema` on the root, `null` written, enums by name), read back without running a handler,
  invariant or rule; `StateSchema` is a stable FNV-1a hash of the shape, `None` on another shape (the store replays).
  `AggregateState.Write/Read`, `AggregateTest.StoredStateMatchesReplay`, `[StateName]`, `[LoadByReplay]`; diagnostics
  TPRM024–TPRM027 (a field the state cannot hold, a state name used twice or reserved, a state attribute without effect,
  a `[Transient]` member filled in `On`).
* `Tarol.Primitives` (step 6, part C): lifecycles. `[Lifecycle]` on a state enum and `[To(...)]` on its members declare
  the allowed steps; the generator writes `<Enum>Lifecycle` (`Initial`, Mermaid `Diagram`, `IsEdge`, `IsTerminal`,
  `Edges`, extension members `CanTransitionTo(to) : bool` and `RequireTransitionTo(to) : Result` with
  `Error.Conflict("<Enum>.NotAllowed", "<From> -> <To>")`) and, inside the aggregate's dispatch, a live-only check of
  every step of a lifecycle field: a step no `[To]` allows, or a created root/entity not in the initial state, is
  returned by `AggregateChanges.Prepare` before the invariants as
  `Error.Internal("Lifecycle.ForbiddenStep", "<Type>.<Field>: <From> -> <To> by <Event>")`. Replay and state loads never
  check. `[Transition<TEnum>(from, to)]` labels an edge in the diagram; `LifecycleViolation`; the protected,
  generated-use-only `ApplyLive`/`ApplyRaised`/`ForbiddenStep` on `AggregateRoot<T>`; diagnostics TPRM016–TPRM023;
  suppressor TPRMSPR01 (CS8524 on complete switches over lifecycle enums). Concept note
  `docs/architecture/state-transitions.md`.
* `Tarol.Persistence` (step 7, PR 7A): the aggregate store port `IAggregateReader` (`Load`, `Find` by unique lookup)
  and `IAggregateStore` (`Append` with expected version and `IdempotencyKey`, `Seen`), `StoredOutcome`, `StoreErrors`
  (`Stream.VersionConflict`, `Idempotency.DuplicateKey`, `Lookup.Taken`), and `InMemoryAggregateStore`: tenant
  isolation, atomic appends, `RecordedEvent` with the operation context and commit time, stored-state loads, defined
  lookups; agent skill `tarol-persistence`. Concept and decisions of step 7 in `docs/architecture/changes.md`.
* `Tarol.Changes` (step 7, PR 7B): `IChange<T>`, `ICreation<T>`, `ILoads<T>`, `[Read]`, `ChangeContext`,
  `ChangePipeline` (validation before any read, automatic load, permission hook `IChangeAuthorization`, time read once,
  `Prepare`, append with expected version and idempotency key, discard on failure, version conflicts returned),
  `ChangeOptions`, `ChangeOutcome`, `ChangeTest`; bundled generator (target, `[Read]` loads, typed
  `GeneratedChanges.Dispatch`) with diagnostics TCHG001–TCHG005; agent skill `tarol-changes`.

* Persistence step 8A: generated `T.StreamType` (`[StreamType]`, TPRM028 duplicate, TPRM029 empty) and
  `T.EventTypes` (`EventCatalog`) on every aggregate; `EventCodec` with `IEventUpcaster` chains in `Tarol.Persistence`;
  `IEventFeed.ReadAll(GlobalPosition, limit)`; `StoreLookups` shared by stores; `InMemoryStoreOptions` (state options,
  codec round trip, lookups). Design: docs/architecture/persistence.md, docs/migration/persistence.md §20.

* `Tarol.Persistence.Npgsql` (step 8B): `NpgsqlAggregateStore` (`IAggregateStore`, `IEventFeed`) on plain Npgsql with
  one guarded statement per commit, stored state as queryable JSON, key-function lookups, idempotency keys and
  `PurgeKeys`, `RebuildStates<T>`, the (transaction, position) feed, `NpgsqlSchema.Script` and `EnsureSchema`;
  integration tests on Testcontainers PostgreSQL and the CI `integration` job; agent skill `tarol-persistence-npgsql`.

* Persistence step 8C: `ReactionTable` (`Tarol.Persistence`); outbox rows per (event, reaction) in the commit
  (`NpgsqlStoreOptions.Reactions`) and `NpgsqlAggregateStore.Outbox` (`Claim` with `FOR UPDATE SKIP LOCKED`, the event,
  a lease and a claim id; `Complete`, `Fail`, `Pending`); one stream's rows reach a reaction in version order.

* Changes step 9A (reactions to own events): `[OnEvent<T>]` on a static factory of a change (`Name`, `DueAt`),
  `ReactionSet` (table, schedule, runner, `Combine`, the reaction's `Context` and `Options`: system actor on behalf of
  the user, causation = event id, key (reaction, event id)); the generator emits a public `GeneratedReactions.Set` per
  assembly, diagnostics TCHG006–TCHG008. Validations: TVAL006 no longer fires inside a static entry factory of an
  `IValidatable` change (C-13). Design: docs/architecture/sagas.md, docs/migration/sagas.md §16.

* Persistence step 9B: the outbox port `IOutbox` (`Claim`, `Complete`, `Retry`, `Bury`, `DeadLetters`, `Redrive`,
  `Pending`, `WaitForRows`) on both stores, `IOutboxReactions` (implemented by `ReactionSet`), `DeadLetter`; the
  in-memory store writes outbox rows; the Npgsql claim uses a maintained `head` flag (constant cost per claim), scheduled
  reactions run by due time, dead letters move to `outbox_dead`, claims carry the `traceparent`, `Notify` is opt-in.
  Changed: `OutboxRow` moved to `Tarol.Persistence`; `NpgsqlStoreOptions.Reactions` takes `IOutboxReactions`;
  `NpgsqlOutbox.Fail` is `Retry`. Design: docs/migration/sagas.md §17.

* `Tarol.Sagas` (step 9C): `ReactionWorker` (claim → `ReactionSet.Run` → complete, retry with backoff or bury; a Consumer
  activity per row linked to the committing trace; source-generated logs), `DeliveryPolicy` (C-9 with NotFound retries,
  10 attempts, 1 s … 5 min, deterministic jitter), `ReactionOptions`, `ReactionHost` (`BackgroundService` with the key
  purge), `AddTarolReactions`, `ReactionTest`; agent skill `tarol-sagas`; integration tests on PostgreSQL; an Aspire
  AppHost sample (`samples/Sagas`). Design: docs/architecture/sagas.md, docs/migration/sagas.md §18.

* `Tarol.Security` (step 10A): the change is ASP.NET Core's requirement (`ChangeRequirement` with the run's
  `ChangeContext`), the aggregate the resource; `ChangeRoles` maps the app's roles onto changes and `Read<T>` intents,
  row rules `ChangeHandler<TChange, TAggregate>` grant or `Deny` (deny wins), nothing granted is
  `Error.Forbidden("Auth.Forbidden")`, anonymous `Error.Unauthorized("Auth.Required")`; denials logged (event 1001) and
  counted (`tarol.authorization.denied`); `SystemPrincipal`; `AddSecurity` / `AddTarolSecurity`; agent skill
  `tarol-security`. Design: docs/architecture/rest.md §3, docs/migration/rest.md §14.
* One registration (step 10A): `services.AddTarol(jsonContext, codec => …)` returns a `TarolBuilder` (codec, clock,
  pipeline) with `UseInMemoryStore`, `UseNpgsqlStore` (EnsureSchema as a hosted service), `WithReactions`,
  `AddReactionWorker`, `AddSecurity`; `IIdempotencyKeyPurge` (the worker purges through the store).
* Idempotency keys carry an optional `Fingerprint`, stored with the outcome (`StoredOutcome.Fingerprint`, column
  `idempotency_keys.fingerprint`, added by `EnsureSchema` to existing tables); another fingerprint under the same key is
  `Error.UnprocessableEntity("Idempotency.KeyReused")` (step 10A, R-9).

* `Tarol.Changes.AspNetCore` (step 10B, + generator TWEB001–TWEB006):
  * `[Endpoint]` on change records and `IView<TAggregate, TSelf>` views becomes generated `RequestDelegate`s, mapped by
    `MapChanges(names)`;
  * a generated member binder reports every `Json`/`Required` error;
  * the edge context comes from the principal, with actor and tenant hooks and a `{tenant}` route check;
  * `Idempotency-Key` is fingerprinted, `If-Match` and `ETag`/304 are mapped, problem details are written by hand or
    through `IProblemDetailsService`;
  * `[Webhook]` factories: HMAC-SHA256 with rotation, a timestamp window, a delivery-id key, contract versions and the
    answer table;
  * `GeneratedOpenApi.AddTarolEndpoints` when the app references `Microsoft.AspNetCore.OpenApi`;
  * `AddEndpoints` on the builder; agent skill `tarol-endpoints`.
* `Tarol.Security.Zitadel` (step 10B, optional): `AddZitadel(…)` sets JwtBearer against the Zitadel issuer and
  project and a claims transformation (project roles → roles, organisation → tenant via `ZitadelTenants.Of`, the
  service role → `Actor.Service`); agent skill `tarol-zitadel`.
* `samples/Sagas`: ArtFlow's API and worker with Zitadel under the AppHost.
* `Tarol.Messaging` (step 11A, + generator TMSG001–TMSG003, TMSG006, TMSG007): consumers of other systems' messages.
  `[Consumes(contract, version)]` on a static `From` factory of a change, one per contract version (the anti-corruption
  layer); the generated `GeneratedConsumers.Set` (a switch per consumer, contract and version; malformed data, an unknown
  version and an unknown contract are distinguished); `MessageConsumers` checks the source against the contract prefix
  and the tenant against the source's allow-list (`MessagingOptions.Trust`, `SourceTrust`), runs the change as
  `System("Consumers.<name>")` on behalf of the sender's actor with the key `(tenant, consumer:<name>, message id)` (the
  inbox), classifies with `Delivery.Classify` and the reaction worker's `DeliveryPolicy`, and keeps dead letters with
  their headers and bytes (`IMessageDeadLetters`, `Redrive`); the envelope `Message` is CloudEvents 1.0 binary mode
  (`MessageHeaders`); the transport port `IMessageTransport` with `InMemoryTransport`; `MessagingHost` and
  `AddMessaging(…)` on the `TarolBuilder`; `MessageTest`; `ActivitySource "Tarol.Messaging"`; agent skill
  `tarol-messaging`. TVAL006 is exempt inside `[Consumes]` factories.
* `Tarol.Messaging` (step 11B, + generator TMSG004, TMSG005; TMSG006 also for contract records): publications and
  effects from the outbox. `[Publishes<TEvent>(contract, version)]` on a static mapping method (`null` = not published);
  the generated `GeneratedPublications.Set` (`PublicationSet`, `PublicationInfo`, rows `publish:<contract>@<version>`, the map
  through the app's JSON options); `MessagePublisher` runs the rows on the reaction worker (`Message.Of`: message id = event
  id, `traceparent` = the `publish <contract>` span); effects `IEffect<TEvent>` with `EffectContext` (key = the event id),
  `EffectSet`, rows `effect:<name>`; `AddMessaging(…).Publish(…)`, `.Effect<TEvent, THandler>(name)`; `MessagingTest`
  (several systems in memory). TVAL006 is exempt inside `[Publishes<T>]` methods.
* `Tarol.Messaging.Npgsql` (step 11C): the in-database bus. `NpgsqlBus` (`IMessageTransport`; `EnsureSchema` under an
  advisory lock, publish in one statement deduplicated by (event, contract, version) with one delivery per subscription and
  an opt-in NOTIFY, a claim with `FOR UPDATE SKIP LOCKED` ordered after `RETURNING`, acknowledge and retry presenting the
  claim, the publisher's role stamped by the database and mapped to its source, `PurgeMessages`, `Pending`);
  `NpgsqlBusOptions`; `NpgsqlBusSchema` (`Script`, `RowLevelSecurityScript` with policy `publish_own_prefix`,
  `GrantScript`, `DeadLettersScript`); `NpgsqlMessageDeadLetters`; `UseNpgsqlBus(…)`, `UseNpgsqlDeadLetters(…)`; agent skill
  `tarol-messaging-npgsql`.
* `Tarol.Messaging.Nats` (step 11D): the NATS JetStream transport. `NatsTransport` (a stream per source with a duplicate
  window, `Nats-Msg-Id` = the dedup id and a duplicate counted as success, a durable pull consumer per subscription,
  `Nak(delay)`, the server's permission errors logged, `StreamOf`, `Duplicates`), `NatsTransportOptions` (`Prefix`,
  `PublishTimeout`, …), `UseNats(…)`; agent skill `tarol-messaging-nats`.
* `Tarol.Messaging.RabbitMq` (step 11D): the RabbitMQ transport. `RabbitMqTransport` (a topic exchange per source, quorum
  queues, publisher confirms with `mandatory` publishes: unroutable is logged and counts as delivered, retries through a TTL
  retry queue with `x-tarol-attempt`, `user_id` as `AuthenticatedAs`, a passive declare of another system's exchange,
  `ExchangeOf`, `QueueOf`, `Unroutable`), `RabbitMqTransportOptions` (`Prefix`, `StampUserId`, …), `UseRabbitMq(…)`; agent
  skill `tarol-messaging-rabbitmq`.
* `Tarol.Messaging.SignalR` (step 11E): the UI push. `PushToUi(…)` (`UiPushOptions`: `Forward`, `Rules`, `Name`, `HubPath`,
  claims) with `UiPushForwarder` (a consumer subscription → SignalR groups `<tenant>/<topic>`, trust as for consumers);
  `MessageHub` (a plain `[Authorize]` hub: `Subscribe`, `Unsubscribe`, `Publish`, the tenant from the principal, the sender
  stamped by the server, `Group`), `ITopicAuthorizer`, `TopicRules`, `TopicOperation`, `HubConnections` (connections aborted
  when the application stops), `PushedMessage`, `SignalRJson`; `MapMessageHub()`; the .NET client `MessagePushClient`
  (`Connect`, `Start`, `Subscribe` with handles, `Publish`, `Stop`; replays subscriptions on reconnect); agent skill
  `tarol-messaging-signalr`. Replaces the old Messaging projects (Protocol, Transport, Backplane, Gateway; review findings
  F1–F23, docs/migration/messaging.md §19).
* `samples/Sagas`: billing as a second system (consumes `artflow.auction-settled`, publishes `billing.invoice-paid`), NATS
  JetStream under the AppHost (RabbitMQ with `ARTFLOW_BROKER=rabbitmq`).
* `Tarol.Changes`: `IOutboxRowHandler` (an outbox row kind the reaction worker runs) and `OutboxRows` (handlers joined);
  `ReactionSet` implements it (`ActivityName`), `ReactionSet.Empty`.
* `Tarol.Persistence`: `OutboxReactions.Combine`, `TarolBuilder.WithOutboxRows` and `TarolBuilder.OutboxTable` (the
  store's table: reactions and added rows).

* `Tarol.Queries` (step 12A): projections and read models. `[Projection(name, Version)]` on a `sealed partial record`
  row with static/instance `When(event)` methods and `[Sort]` members; the bundled generator implements
  `IProjection<TRow>` explicitly (`Name`, `Version`, `StreamType`, `Columns`, `Apply`); `ProjectionColumn<TRow>` /
  `ColumnType` / `ColumnValues` (typed columns in snake case, enums as numbers, times in UTC microseconds, uuids in
  PostgreSQL order); `ProjectionHost<TRow>` (`BackgroundService`: feed after the checkpoint, batch 2,000, versions ≤ the
  row's skipped, one guarded write of rows + checkpoint, `Building` → `Current`, backoff, a span per batch of
  `Tarol.Queries`, logs 12001–12003), `ISqlProjection` / `ISqlProjectionStore` / `SqlProjectionHost`, `ProjectionOptions`,
  `IFeedSignal`; `IReadModelStore<TRow>` / `IReadModels`, `RowKey`, `Versioned<TRow>`, `ProjectionCheckpoint`,
  `ProjectionState`, `ProjectionBatch<TRow>`; list queries `ListQuery` (tenant, `ColumnFilter`s, sort, `After` cursor,
  `Offset` ≤ 1,000, `Limit` ≤ 200, `Count`), `ListQueryPlan<TRow>`, `Page<T>` (`Next`, weak `ETag` over (id, version),
  `Position`, `Total`), `Cursor`; `IProjectionPositions` / `ProjectionPositions` (`WaitFor`); `InMemoryReadModels`,
  `InMemoryReadModelStore<TRow>`, `ProjectionTest<TRow>`; `TarolBuilder.UseInMemoryReadModels()`, `AddProjections(…)`,
  `AddProjectionPositions()`; `IQuery<TRow>` and `[Descending]` for the list endpoints of 12C; diagnostics TQRY001–TQRY004;
  agent skill `tarol-queries`.

* `Tarol.Queries.Npgsql` (step 12B): PostgreSQL read tables. `NpgsqlReadModelStore<TRow>` (a table
  `rm_<name>_v<n>` per projection version: tenant, id, version, the typed columns of the generated map with text
  `COLLATE "C"`, the row as `jsonb`, an index (tenant, column, id) per sort; the guarded batch: checkpoint first, then one
  `unnest` upsert above the stored version; list queries, checkpoint and count in one round trip; `NotPreparedCode`),
  `NpgsqlReadModels` (`IReadModels`, `ISqlProjectionStore`, `DropVersion`), `NpgsqlReadModelSchema` (`ProjectionsTable`,
  `Script<TRow>`, `SqlType`), `NpgsqlFeedSignal` (`LISTEN <schema>_feed`), `NpgsqlReadModelOptions`,
  `TarolBuilder.UseNpgsqlReadModels(…)`; the checkpoint table `projections` with the state `building` / `current`;
  agent skill `tarol-queries-npgsql`.
* `Tarol.Persistence.Npgsql`: `NpgsqlStoreOptions.NotifyFeed` (a `NOTIFY` on `NpgsqlAggregateStore.FeedChannel` with
  every commit, off by default), `NpgsqlAggregateStore.FeedChannel`, `NotifiesFeed`.
* `Tarol.Persistence`: `StoreErrors.IsVersionConflict<T>(Result<T>)`.

* `Tarol.Changes.AspNetCore` (step 12C): list entries. `[Endpoint("GET …")]` on an `IQuery<TRow>` record over a
  projection: nullable filter members from the query string, a `Sort` enum over `[Sort]` columns (`[Descending]`, the id
  as tie-break), route members, `[FromClaim(type)]` members from the caller; `limit`/`after`/`offset`/`count`; the page
  as `{items, next, total}` with a weak `ETag` and 304, `Tarol-Position`, `Tarol-Read-After` (waits, then
  `Tarol-Stale: true`), 503 + `Retry-After` while the projection builds; `Positions` (header names, `Format`, `TryParse`),
  `QueryEndpointOptions` (`ChangeEndpointOptions.Queries`: `MaxLimit`, `DefaultLimit`, `MaxOffset`, `ReadAfterTimeout`,
  `RetryAfter`), `FromClaimAttribute`, `QueryParameter`, `TarolEndpointMetadata.Query`, `ChangeEndpoints.BuildingCode`;
  OpenAPI for lists (query parameters with enum values, `Tarol-Read-After`, the page schema, 304, 503); diagnostics
  TQRY005–TQRY006; the queries part of the skill `tarol-queries`.
* `Tarol.Changes`: `ChangeOutcome.Position` (the commit's feed position) and `IChangeAuthorization.CheckList<T>` (a
  default method that refuses); `Tarol.Security`: `ChangeAuthorization.CheckList<T>` (the role map's `Read<T>`, no row rules).

* `samples/Sagas` (step 12D): the auction list: a `[Projection("auction-list")]` row hosted by the worker (feed
  `NOTIFY`), `GET /auctions` and `GET /my/auctions` (claim-bound) in the API, read-your-writes after each bid in
  `apphost.sh`; the user guide `docs/queries/README.md`.

* `Tarol.Queries.Npgsql` (step 13A): pushed checkpoints. `NpgsqlReadModelOptions.PushCheckpoints` makes every
  projection batch (row and SQL projections) send `NOTIFY <schema>_checkpoint, '<name>:<version>:<tx>:<pos>:<state>'`
  in its transaction (delivered after the commit), and registers `NpgsqlProjectionPositions` as `IProjectionPositions`:
  one `LISTEN` connection per process, the checkpoints in memory (`Checkpoint<TRow>` without a round trip), `WaitFor`
  woken by the notification, a 1 s poll and a poll after every reconnect as the fallback, `IsListening`; logs 12101–12103.
* `Tarol.Caching` (step 13B, new): cached list pages. `CachedReadModels` decorates `IReadModels`; its stores answer
  `Search` from an `IPageCache` (`TryGet`, `Put`, `Clear`), keyed by `PageKey` (the tenant, the projection's name and
  version, the canonical query with `[FromClaim]` values as filters) and valid only while
  `IProjectionPositions.Checkpoint<TRow>()` equals the position read before the search; nothing cached while building;
  `Prepare`, `Checkpoint`, `Load`, `Write`, `Find` pass through. `MemoryPageCache` (`CacheOptions`: 10,000 entries,
  64 MB estimated, 5 min idle expiry on `TimeProvider`; no eviction thread), `AddCaching(configure)`, the meter
  `Tarol.Caching` (hits, misses, evictions, entries, bytes); agent skill `tarol-caching`.
* `Tarol.Changes.AspNetCore` (step 13C): `CacheHeaders` (`private, no-cache`, `Authorization`, `Apply`). `samples/Sagas`
  caches the auction list (`AddCaching()` in the API, `PushCheckpoints` in both processes); the guide
  `docs/queries/caching.md` (what is cached, how a request goes, why there is no output caching).
* `Tarol.Changes` (step 14A): scheduled change entries. `[Scheduled(cron, TimeZone, Name, Missed, PerTenant)]` on a static
  `From(JobOccurrence)` factory of a change; the generated `GeneratedJobs.Set` (`JobSet`: `Definitions`, `Run`, `Combine`,
  `Context`, `Key`, `Options`) runs an occurrence as `Actor.System("Jobs.<name>")` with the key (tenant, `job:<name>`,
  occurrence UTC); `JobOccurrence` (whole seconds, `Local`), `JobDefinition`, `Missed` (`Latest`, `All`, `Skip`);
  diagnostics TCHG009 (factory shape), TCHG010 (invalid cron literal), TCHG011 (duplicate job name).
* `Tarol.Persistence` (step 14A): the job rows port `IJobRows` (`Sync`, one-row `Claim` with a lease, `Move`, `Advance`,
  `Extend`, `Retry`, `Bury`, `DeadJobs`, `Redrive`, `Rows`, `Overdue`; records `JobSchedule`, `JobSyncChange`, `JobRow`,
  `JobState`, `DeadJob`), in-memory rows as `InMemoryAggregateStore.Jobs`, `TarolBuilder.UseStore(factory, outbox, jobs)`.
* `Tarol.Persistence.Npgsql` (step 14B): the job rows on PostgreSQL. `jobs` (one row per (tenant, job): schedule text,
  `enabled`, the cursor `next_at`, claim id, lease, attempts, last error) and `jobs_dead` (with a pending `redrive`) in the
  version 1 script; `NpgsqlAggregateStore.Jobs` (`NpgsqlJobRows`): one-row claims with `FOR UPDATE SKIP LOCKED` (a pending
  re-drive first), claim-guarded single statements, `Sync` in one transaction under an advisory lock; `UseNpgsqlStore`
  registers `IJobRows`.
* `Tarol.Jobs` (step 14C, new): scheduled jobs. `IJob` classes (`JobRun.Change`/`Create` keyed by occurrence and target or
  part), `AddJobs(j => j.Add(GeneratedJobs.Set).Add<TJob>(cron), o => …)` (`JobsBuilder`, `JobOptions`: zone, `Missed`,
  `MaxCatchUp`, `Grace`, `PerTenant`, `Enabled`, `Policy`; `JobHostOptions`: workers, poll, lease, tenant sync), `JobHost`
  (syncs the rows at startup, one-row claims, the cursor moved per occurrence, a heartbeat every lease/3, retries with
  `DeliveryPolicy`, dead jobs, re-drives), our own 5-field cron `Cron` (Vixie OR, names, DST: end of the gap, once in the
  repeated hour) and `Schedule.Every`, `ITenantDirectory`, the override `Tarol:Jobs:<name>:Cron`/`:TimeZone`/`:Enabled`
  validated at startup, the system jobs `tarol.purge-keys` and every registered `MaintenanceTask`, `JobTest` (standing clock,
  `Advance`, `Down`, `Runs`, dead jobs, tenants, configuration, drained reactions), logs 14001–14010,
  `ActivitySource "Tarol.Jobs"`; agent skill `tarol-jobs`. `Tarol.Persistence`: `MaintenanceTask`, `IMaintenanceHost`.
  `Tarol.Messaging.Npgsql`: `NpgsqlBusOptions.Retention` (7 days) and `PurgeBatch`, the system job `tarol.purge-messages`.
  `samples/Sagas`: the nightly settlement report in the worker; the guide `docs/jobs/README.md`.

* Step 15A (docs/migration/operations.md §15, O-4): versioned schema upgrades in `Tarol.Persistence.Npgsql`
  (`UpgradeStep`, `NpgsqlSchemaDefinition`, `NpgsqlSchemaUpgrader`, `SchemaMode.VerifyOnly`, `SchemaState`,
  `NpgsqlSchema.Steps/Definition/UpgradeScript/AuditScript`, `NpgsqlStoreOptions.SchemaMode/SchemaLockTimeout`, logs
  8001–8005): a polled session advisory lock per schema, steps with `lock_timeout` and retries, `CONCURRENTLY` steps with
  invalid-index cleanup, `schema_version.compatible_from`. Store schema version 2: `operations_audit`, `dead_at` indexes on
  `outbox_dead` and `jobs_dead`. `Tarol.Messaging.Npgsql`: the bus and `messages_dead` on the same upgrader
  (`NpgsqlBusSchema.Definition/UpgradeScript`, `DeadLettersVersion` 2 with `messages_dead_version`, `NpgsqlBusOptions.SchemaMode`).

* Step 15B (docs/migration/operations.md §16, O-1, O-3, O-6, O-8): operations contracts in `Tarol.Persistence`
  (`OperationsSignal`, `IDeadLetterSource`, `DeadLetterQuery` keyset paging, `DeadLetterPage`); `Discard` and paged dead letters
  on `IOutbox`, `IJobRows`, `IMessageDeadLetters`, `IOutbox.OldestDue`; audited re-drive and discard on PostgreSQL
  (`operations_audit`); meters `Tarol.Changes`, `Tarol.Sagas`, `Tarol.Jobs`, `Tarol.Queries`, `Tarol.Messaging` from
  `IMeterFactory`; `ActivitySource "Tarol.Changes"` (one span per pipeline run) and logs 7001–7003; the snapshot signals of the
  stores, the bus and the read models; `IProjectionGate` and `NpgsqlProjectionGate`; `NpgsqlTracing.TraceOnlyInActivities`.

* Step 15C (docs/migration/operations.md §17, O-1, O-2, O-3, O-5): `Tarol.Operations`, a new package on the ASP.NET Core
  shared framework: `AddOperations` (the snapshot poll and its gauges on the meter `Tarol.Operations`), health checks in the
  groups `live`, `ready` and `tarol` with `MapTarolHealth`, `IDeadLetterAdmin` and `MapTarolAdmin(prefix, policy)` (paged
  lists, re-drive, discard, projection versions, every act audited), the optional `DeadRetention` as `tarol.purge-dead`; logs
  15001–15005; skill `tarol-operations`. `Tarol.Persistence` gains `ReadinessCheck`, `IReadModelAdmin` and
  `IDeadLetterRetention`, which the Npgsql packages implement.

* Step 15D (docs/migration/operations.md §18): the guide `docs/operations/README.md`; `samples/Sagas` with `AddOperations`,
  `MapTarolHealth` in the API and the worker, `MapTarolAdmin` behind the Zitadel role `tarol-admin`, traces with `Tarol.*` and
  `Npgsql`, metrics to OTLP, and the AppHost waiting on `/health/ready`. **Step 15 (operations) done.**

* Step 16A (docs/migration/data-protection.md §15, DP-1 … DP-4):
  * `Tarol.Primitives`: `[PersonalData]` (`Subject`) and `[Retention(Days)]`; the generator emits `PersonalShape` on
    `T.EventTypes` (`EventCatalogEntry.Personal`, `EventCatalog.State`, `RetentionDays`); diagnostics TPRM030–TPRM033;
  * `Tarol.Persistence`:
    * sealed fields in the `EventCodec` (`tdp1.` envelopes, AES-256-GCM bound to tenant and subject; `Seal`/`Decode` with
      a `KeyRing`, `SealState`/`OpenState`);
    * the key-store port `IKeyStore` with `InMemoryKeyStore`, `IKeyEncryptionKey` with `ConfiguredKeyEncryptionKey`;
    * blind-indexed personal lookups (`StoreLookups.DefinePersonal`);
    * `IDataSubjects`, `ErasureParticipant`, `RetentionPolicy`; `InMemoryStoreOptions.Keys`;
    * `DataProtection.SubjectErased`.
* Step 16B (§16, DP-10): `Tarol.Persistence.Npgsql`:
  * schema version 3 (`tenant_keys`, `subject_keys`, `subjects` columns, a GIN index);
  * `NpgsqlKeyStore` (cached keys, the tombstone and `NOTIFY` in one statement, `LISTEN` eviction) and `UseNpgsqlKeyStore`;
  * `NpgsqlStoreOptions.Keys` seals on append and opens on every read;
  * the subject queries, `DeleteStreams` and `SealHistory<T>`; logs 8006–8008.
* Step 16C (§17, DP-5 … DP-7, DP-9): `Tarol.DataProtection`, a new package:
  * `AddDataProtection` (the master key from `Tarol:DataProtection:MasterKey`, retention from
    `Tarol:Retention:<type>:Days`), `UseInMemoryKeyStore`;
  * `DataSubjects`: an erasure writes the tombstone, re-folds the projections, drops the page cache in every process,
    deletes personal lookups and audits; export as one JSON document opened with the subject's key only;
  * the system job `tarol.retention`; the meter `Tarol.DataProtection`; logs 16001–16008; skill `tarol-data-protection`.

  Additions elsewhere: `IDataProtectionStore` (both stores); `IReadModelStore.Replace`/`Remove`, `ProjectionEraser<TRow>`;
  `IPageCache.Clear(tenant)`, `PageCacheEraser`; the admin endpoints `…/subjects/{id}/export|erase`;
  `OperationsOptions.AuditRetention` → `tarol.purge-audit`; `NatsTransportOptions.MaxAge`.
* Step 16D (§18): the guide `docs/data-protection/README.md`; `samples/Sagas` with a `BidderProfile` whose name and email
  are sealed, exported and erased through the admin entry, and a retention on `Payout`. **Step 16 (data protection) done.**

### Fixed

* `Tarol.Messaging.SignalR`: a restart attempt that timed out (`TaskCanceledException`) ended `MessagePushClient`'s restart loop,
  leaving the client disconnected for good; only the client's own stop ends it now (docs/migration/messaging.md §20).
* Step 16: `AllocationTests` measured one loop and failed under the parallel suite when a tier-up landed in it; both
  allocation tests assert the least allocating of five loops (#59).

* Step 15: `PushTests` waited a fixed 300 ms for the SignalR client's replay and an upcast test rewrote events of the shared
  schema (15-0); the `checkpoint-listen` readiness reported a LISTEN that had not started yet as down (15C).
* `Tarol.Sagas`: a reaction that ran while the host was shutting down was not completed (the verdict used the stopping
  token) and ran again after its lease; the verdict is now recorded regardless. Three timing-dependent tests made
  deterministic (docs/migration/sagas.md §18.3).

### Changed

* **Licence** (step 17D): Tarol is licensed under the GNU AGPL-3.0-only (was: proprietary, owner-only); the copyright
  holder also offers a commercial licence (`NOTICE`). Packages declare `PackageLicenseExpression` `AGPL-3.0-only` and carry
  `LICENSE` and `NOTICE`; contributions need a CLA (`CONTRIBUTING.md`).
* Step 16 (announced in docs/migration/data-protection.md §10):
  * the store's schema is version 3. Its steps are compatible from 1; a store with keys raises `compatible_from` to 3,
    so pods from before step 16 refuse such a schema;
  * the outbox claim decodes with keys, so reactions see the fields opened;
  * the plain `EventCodec.Decode` reads sealed fields as `null`;
  * `IReadModelStore` and `IPageCache` gain members (implementers must add them);
  * **NATS JetStream streams keep messages 7 days** (`MaxAge`; they kept them for ever before).

* Step 15B (announced in docs/migration/operations.md §10): the data sources `UseNpgsqlStore(connectionString)` and
  `UseNpgsqlBus(connectionString)` build trace Npgsql commands only inside an activity (`TraceRootCommands` opts out);
  `UseNpgsqlReadModels` lets one host per projection version run (`SingleRunner`, on by default); `DropVersion` gives up
  after its lock timeouts (`TimeoutException`); `UseNpgsqlStore(Func)` registers its data source; the ports `IOutbox`,
  `IJobRows`, `IMessageDeadLetters` gain members (implementers must add them); `tarol.authorization.denied` has the unit
  `{request}`.
* Step 15A (announced in docs/migration/operations.md §10): `EnsureSchema` of the store, the bus and `messages_dead` takes a
  polled advisory lock (6 concurrent first starts no longer fail), runs the version 1 script only on an unversioned schema,
  and **accepts a newer schema while it is compatible** (`compatible_from` ≤ the package's version) instead of refusing any
  newer one. `NpgsqlSchema.Version` is 2; code of step 14 refuses a version 2 schema. `NpgsqlSchema.Script` is the version 1
  baseline (it stores 1); a migration tool runs `NpgsqlSchema.UpgradeScript(schema, 0)`. `Tarol.Messaging.Npgsql` depends on
  `Tarol.Persistence.Npgsql`.
* Step 14C (announced in docs/migration/jobs.md §10, J-9): with a job host (`AddJobs`), `AddReactionWorker` no longer sets
  `ReactionOptions.PurgeKeys` from the store: the system job `tarol.purge-keys` purges once per hour across the cluster
  instead of in every worker process. Without a job host nothing changes.
* Step 14A (announced in docs/migration/jobs.md §10): TVAL006 is not reported inside a static `[Scheduled]` factory of an
  `IValidatable` change (C-13), as for `[OnEvent<T>]`, `[Webhook]` and `[Consumes]`.
* Step 13C (announced in docs/migration/caching.md §10): list answers of `Tarol.Changes.AspNetCore` (200, 304 and the
  problems) and view answers (200, 304) carry `Cache-Control: private, no-cache` and `Vary: Authorization`: shared caches
  no longer store them, browsers revalidate by `ETag`.

* Step 12C (announced in docs/migration/queries.md §10): change answers carry `Tarol-Position`; `ChangeOutcome` gains
  `Position` as a last positional member with a default (source compatible; a replayed outcome has `GlobalPosition.Start`).
  `IChangeAuthorization` gains `CheckList<T>` as a default interface method (existing implementations compile and refuse
  lists). `Tarol.Changes.AspNetCore` depends on `Tarol.Queries`.
* Step 12B (announced in docs/migration/queries.md §10): `IAggregateStore.Append` returns `Result<GlobalPosition>`
  (the commit's position in the feed: its transaction and the position of its last event; `GlobalPosition.Start` when
  nothing was appended) instead of `Result`, in `InMemoryAggregateStore` and `NpgsqlAggregateStore`. Callers that only
  test `IsSuccess` or `TryGetValue(out Violation?)` compile unchanged; `Result` comparisons need `.ToResult()`.

* Step 11B: the reaction worker (`ReactionWorker`, `ReactionHost`) takes an `IOutboxRowHandler` instead of a
  `ReactionSet` (source compatible: a `ReactionSet` is one) and names each row's span by its handler; the hosted worker
  joins every `IOutboxRowHandler` registered in DI with the reactions. `AddReactionWorker()` without reactions runs with
  `ReactionSet.Empty` (it threw). The stores read `TarolBuilder.OutboxTable` (reactions + added rows). `AddMessaging`
  needs a dead-letter store only with consumers. TMSG003's message names the attribute (`[Consumes(…)]` or
  `[Publishes<T>(…)]`). Full list: docs/migration/messaging.md §16.

* Changes (step 10A): `IChangeAuthorization.Check` takes the `ChangeContext` and a non-null principal and is called
  only for runs with `ChangeOptions.Principal`; it runs before the expected version is compared (a refused caller no
  longer gets 409 with the current version); a principal without an authorization is `Error.Forbidden("Auth.NotConfigured")`.
  `Verdict` and the delivery classification moved from `Tarol.Sagas` to `Tarol.Changes` (`Delivery.Classify`;
  `DeliveryPolicy.Classify` forwards). `AddTarolReactions` guards a second call by its own marker. Full list:
  docs/migration/rest.md §14.2.

* Validations: `[GenerateValidation]`, `ValidateValues()`, `ValidateInvariants()`, `[Invariant]` `bool` rules and
  `IPrerequisite`/`IPrerequisiteAsync` are gone. Rules live on value objects and inputs; invariants return to step 6 as
  `[Invariant]` rules returning `Result`; prerequisites are guard clauses returning `Result` with `now` as a parameter.
  Full list: docs/migration/validations.md §10.

* `Tarol.Results`: the typed `Result<T>.Value` is replaced by patterns, `TryGetValue` and `GetValueOrThrow()`
  (C# unions require `object? Value`); `Combine<T1,T2>` now combines failures like `Combine(params)`; `TapError` is
  `TapFailure`. Full list: docs/migration/results.md §7.
* Options: the C# 14 extension members on every `T?` (`IsSome`, `IsNone`, `Value`, `T.Some`, `T.None`, `Or`, `Match`,
  `Map`, `Bind`, `Filter`) are replaced by `Option<T>`. Full list: docs/migration/options.md §8.
* `Tarol.Results` analyzers: new TRES005 (ignored `TryGetValue`) and TRES006 (`ok ? value : default`) for
  `Result<T>`.
* Step 3 follow-up (after PR #5): `Option<T>` moved from `Tarol.Results` (namespace `Tarol.Results`) into
  `Tarol.Options` (namespace `Tarol.Options`); `Option<T>.ToResult` is now an extension in `Tarol.Results`; the Option
  rules TRES003 (Option part), TRES004, TRES005 (Option part) and TRES006 (Option part) are TOPT001–TOPT004.
  Mapping: docs/migration/options.md §7.1.

* Primitives (step 6): the envelope left the event (no `Version`/`Timestamp`/ids on event objects; `StreamEvent` beside
  it), `DomainClock` is gone, deletes are raised by the entity itself, the old generic event bases
  (`DomainEvent<R, X>`, `CreateDomainEvent`, `DeleteDomainEvent`) and the generated `closed` bases are replaced by the
  library's nested bases with the same user syntax. Full list: docs/migration/primitives.md §10.
* `InMemoryAggregateStore` keys streams by `T.StreamType` instead of the CLR name, copies the history only to replay,
  and falls back to a replay when a stored state does not parse (it threw `JsonException`); docs/migration/persistence.md §20.

### Removed

* Kernel (step 4): the ambient `Tarol.Clock`, the markers `IUser` and `ITrace`, `IUserContext`/`ContextUserType`
  and `Security.IAuthorizer` are not carried over (docs/migration/kernel.md §8). `ITenant` stays as a phantom type.
* Primitives (step 6): `Value`, `TarolPrimitivesJson`, `AggregateRootChangeAccessor`, `IDomainEvent*`, the writable
  `FindRef` lookups and `GlobalUsings.cs`; the event codec (`IEventCodec`, `EventColumns`, `IEventUpcaster`) moves to
  step 8 and snapshots become stored state in step 6 part B (docs/migration/primitives.md §10).

* `IdJsonConverterFactory` (see docs/migration/stronglytypedid.md).
* `Tarol.StronlgyTypedId.EntityFrameworkCore` is not carried over: EF Core is not Tarol's persistence provider.
* `Tarol.Results`: `IResult`/`IResult<T>`, `Violation.None`, `ViolationType` (replaced by `Invalid` + `ErrorType`),
  `Violation.Aggregate`, `Switch`, `MatchAsync`, `TryGetError` and every `Task`-based overload.
* The old `Tarol.Options` `T?` extensions are not carried over; neither are `Options.Persistence.Relational` (EF Core)
  and `Options.Serialization.Json`, which were already removed in CLorat/Tarol `e4722c4`.

### Upgrade notes

* **Store schema version 3** (step 16B). `EnsureSchema` applies the version 3 steps (key tables, `subjects` columns), which are
  compatible from version 1: code built before step 16B keeps running on the new schema.
* **Rolling deploys into sealing (DP-10).** A store with keys raises `schema_version.compatible_from` to 3 on its first
  `EnsureSchema`, so pods built before step 16 refuse to start instead of reading sealed envelopes as values. Roll out the new
  version everywhere, then turn keys on.
* **Existing plaintext is not sealed automatically.** Fields written before a member was marked `[PersonalData]` stay plaintext
  until you run `store.SealHistory<T>(500, ct)` once per aggregate, after every pod runs the new version. It is the one rewrite
  of `events` Tarol does (about 4.4 minutes per million events in the measurement).
* **Backups hold the wrapped keys.** An erasure is complete once the backups older than it have expired. Keep the backup
  retention short, or keep the key tables in a database of their own with shorter backups
  (`docs/data-protection/README.md`).
* **Licence**: AGPL-3.0-only from this release on (`LICENSE`, `NOTICE`); a commercial licence is available from the copyright
  holder.

