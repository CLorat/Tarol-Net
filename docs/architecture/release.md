# Release

Concept note for step 17 (see [migration/release.md](../migration/release.md)): **a tag `v*` turns a green commit on `main`
into 25 packages (24 and the meta-package `Tarol`) and a GitHub release, with nothing done by hand except creating the tag.**
* The release workflow re-runs CI on the tagged commit, packs once (MinVer reads the tag), verifies the packages, checks
  that the release ships its API and diagnostics, writes the release notes from `CHANGELOG.md` and the
  `AnalyzerReleases.Shipped.md` files, and only then pushes to the owner's GitHub Packages feed (public like the repository, RL-9) and to nuget.org (RL-11, §2.3).
* Every runtime package records its public API in `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`, generated from the
  code by the analyzer itself (D-6). A change to the public surface is a build error until the file says so.
* Every action is pinned to a full commit SHA, kept current by Dependabot (D-13).
* CodeQL scans C# where GitHub allows it for this repository (RL-1, RL-7).

Labels as in the [conventions](conventions.md): **[verified]** means reproduced here (probe and output in
[`probes/releasing/`](../migration/probes/releasing/)); **[verified by reading]** means read in the named code, not run;
**[unverified]** means reasoned or read elsewhere, not run here.

**Status: designed** (owner decisions RL-1 … RL-9, [migration/release.md](../migration/release.md) §9 and §5): the repository stays
public under AGPL-3.0, PDBs embedded, `0.1.0` first tagged `v0.1.0-preview.1`, a meta-package `Tarol` of 17 packages. Built in
PRs 17A–17F (§11 there).

## 1. What exists today **[verified by reading]**

| Piece | Where | State |
|---|---|---|
| Versions | MinVer 8.0.0, `MinVerTagPrefix=v`, `alpha.0` default pre-release | today's builds are `0.0.0-alpha.0.<height>` |
| Packing | `eng/Tarol.Packaging.targets`, `IncludeSymbols` + `snupkg`, `EnablePackageValidation`, `LICENSE` packed | 24 `.nupkg` + 24 `.snupkg` |
| Package check | `eng/verify-packages.sh`: contents, generators under `analyzers/`, 24 consumer apps | runs in CI `build` |
| CI | `ci.yml`: `build`, `integration`, `aot-smoke`; actions by major tag (`@v5`, `@v4`) | green on `main` |
| Dependabot | NuGet and GitHub Actions, daily, grouped; minor and patch updates of packages merge themselves (§6.1) | |
| Diagnostics | 10 generators, 83 rules, all in `AnalyzerReleases.Unshipped.md`, every `Shipped.md` empty | |
| Public API | no analyzer, no files | |
| Release, CodeQL | none | |
| Repository | **public** (`CLorat/Tarol-Net`); the plan says "keep the repository private so the packages stay private" | RL-1 |

## 2. The release flow (RL-6)

```
tag v1.2.3[-pre] ──► release.yml
   ├─ ci (workflow_call of ci.yml on the tag): build + unit, integration, aot-smoke
   ├─ pack (needs ci)
   │    dotnet pack -c Release                    MinVer: 1.2.3[-pre] from the tag
   │    eng/verify-packages.sh --no-pack          contents + 24 consumer apps
   │    eng/release.py check <version>            the version is shipped (§4); fails before anything leaves
   │    eng/sbom.py <feed> <version>              > tarol-net-<version>.cdx.json (§2.2)
   │    eng/release.py notes <version>            > release-notes.md
   │    upload artifact: packages + SBOM + notes
   └─ publish (needs pack; environment "release"; skipped on a dry run)
        dotnet nuget push *.nupkg  --source https://nuget.pkg.github.com/CLorat/index.json  (GITHUB_TOKEN, packages: write)
        gh release create v1.2.3 *.cdx.json --notes-file release-notes.md [--prerelease]  (+ symbol assets, RL-2)
```

* **Permissions**: the workflow default is `contents: read`. Only `publish` gets `packages: write` and `contents: write` (the
  GitHub release), and only `publish-nuget-org` gets `id-token: write` (§2.3). No other secret exists or is needed: `GITHUB_TOKEN`
  pushes to the repository owner's feed.
* **One artifact**: the packages pushed are the bytes `pack` verified; `publish` downloads them, it does not rebuild.
* **Dry run**: `workflow_dispatch` with `dry_run` (default `true`) and a `pull_request` trigger limited to the release files
  run everything except `publish`. A `workflow_dispatch` can only be started once the file is on the default branch
  **[unverified]**, so the PR that adds the workflow proves itself through its `pull_request` run.
* **Idempotent**: `dotnet nuget push --skip-duplicate`, so a re-run after a failed release step does not fail on the
  packages that already went up. A version is never pushed twice with different bytes: MinVer derives it from the tag.
* **The tag** is created by the owner only. A tag ruleset (Settings → Rules) restricting `v*` to the owner is recommended;
  the workflow cannot enforce it.

### 2.1 Tagging without git (tag.yml)

`tag.yml` (Actions → Tag → Run workflow, on `main`, input `version` without the `v`) cuts a release where no local git is at
hand: a phone, or a cloud agent session, whose git proxy only pushes the session's branch.
1. checks the version (`1.2.3[-pre]`), that `v<version>` does not exist, and `eng/release.py check <version>` on `main`'s head;
2. creates the annotated tag `v<version>` ("Tarol <version>", tagger `github-actions[bot]`, the starting user in the message) on
   that commit and pushes it with `GITHUB_TOKEN` (`contents: write`);
3. dispatches `release.yml` on the tag (`actions: write`): a tag pushed with `GITHUB_TOKEN` starts no `push` run, so `publish`
   runs on `push` **or** `workflow_dispatch` when the ref is a `v*` tag.

Only users with write access can start it. `publish` still runs in the `release` environment, so a required reviewer there
(the owner) approves every release however the tag was made. A tag ruleset restricting `v*` must let GitHub Actions bypass it,
or step 2 is refused. Dispatching `release.yml` by hand on an existing tag re-runs the release (`--skip-duplicate`; the GitHub
release step fails if the release exists).

### 2.2 The SBOM

Every GitHub release has `tarol-net-<version>.cdx.json`, a CycloneDX 1.6 SBOM that `eng/sbom.py` writes from what was packed:
* each package with the SHA-512 of the `.nupkg` that `publish` pushes, and the dependencies its `.nuspec` names;
* each third-party package NuGet resolved for it (`project.assets.json`), with version, licence and the hash of its file. What
  the shared framework provides is not a package and not listed.

`pack` checks it against the schema (`cyclonedx-cli`, an image pinned by digest in `eng/images/Dockerfile`); a dry run does
the same. The release is created after the push, so an SBOM on a release also says that its packages are on the feed. `tarol upgrade`
and the `roll-forward` workflow of Tarol-Language, with which products move to a new version, rely on that order:
[roll-forward.md](https://github.com/CLorat/Tarol-Language/blob/main/docs/roll-forward.md). The SBOM is not signed.

### 2.3 nuget.org (RL-11)

The job `publish-nuget-org` pushes the same `.nupkg` files to nuget.org after `publish`. It is a job of its own, so a refusal there
stops neither the GitHub release nor the feed, and can be re-run alone (`--skip-duplicate`). It uses
[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): GitHub's identity token is exchanged for a key
that is valid for one hour, and no key is stored. The exchange is the documented HTTP call, not a third-party action.

It does nothing until the owner has done this once:
1. An account on nuget.org with two-factor login (and an organization there, if one should own the packages).
2. Reserve the prefix: an email to account@nuget.org with the owner name, `Tarol` and `Tarol.*`
   ([ID prefix reservation](https://learn.microsoft.com/nuget/nuget-org/id-prefix-reservation)).
3. nuget.org → Trusted Publishing → add a policy: repository owner `CLorat`, repository `Tarol-Net`, workflow file `release.yml`,
   environment `release`, new packages allowed, glob `Tarol*`.
4. This repository → Settings → Secrets and variables → Actions → Variables: `NUGET_USER` = the nuget.org user name (not the email).

The next release then goes to both. Deleting `NUGET_USER` switches it off. **A version on nuget.org can be unlisted, not deleted.**

**[unverified]**: the login and the push; nothing can run them before steps 1–4.

## 3. The public API baseline (D-6, RL-5)

* `Microsoft.CodeAnalysis.PublicApiAnalyzers` 5.6.0 on every runtime package (`src/*/*`, not the generators, tests or samples:
  generated code in consumer assemblies is the consumer's API). `PublicAPI.Shipped.txt` holds what a release shipped,
  `PublicAPI.Unshipped.txt` what was added since. RS0016 (missing) and RS0017 (removed) are errors like every warning.
* **Generated from the code**: `eng/public-api.py update` builds the 24 packages once with a SARIF log per project and writes
  the exact line the analyzer asks for (`APIName`) **[verified]** (§5.2 of the evaluation). `dotnet format`'s code fix gives
  the same lines but misses the 39 members System.Text.Json generates into the three public `JsonSerializerContext`s
  (`KernelJsonContext`, `SignalRJson`, `OperationsJson`).
* **The baseline**: 3,694 lines in 24 packages, written straight into `PublicAPI.Shipped.txt` (the first release is the
  baseline, D-6); every `PublicAPI.Unshipped.txt` is empty.
* The analyzer adds nothing measurable to the build (6.60 vs 6.58 s, best of 3) **[verified]**.
* Rules that need a decision (RL-5): RS0026/RS0027 (12 overload pairs with optional parameters, differing in a required
  parameter's type) and RS0041 (30 symbols the analyzer reads as nullable-oblivious: generated JSON contexts, and nested
  types of a generic type).

## 4. What "shipped" means at a tag

A release has nothing unshipped. `eng/release.py check <version>` fails when:
* any `PublicAPI.Unshipped.txt` has a line (`eng/public-api.py ship` moves them);
* any `AnalyzerReleases.Unshipped.md` lists a rule (they move to `AnalyzerReleases.Shipped.md` under `## Release <x.y.z>`);
* `CHANGELOG.md` has no `## [<x.y.z>]` section for the tag (a pre-release tag `x.y.z-pre.n` uses the `[x.y.z]` section), or the
  section is empty.

So every release starts with a small PR that ships (17D for the first one). Pre-releases of the same version share the
`Release x.y.z` heading; a rule added between two previews moves into it.

## 5. Release notes

`eng/release.py notes <version>` writes:
1. the `CHANGELOG.md` section for the version, as is;
2. "Diagnostics": the rules of `## Release <x.y.z>` from every `AnalyzerReleases.Shipped.md`, one table;
3. the install line for the private feed.

The first release's CHANGELOG section gets an "Upgrade notes" part, from step 16 (data-protection.md §8): schema version 3 and
the rolling-deploy rule DP-10 (a sealing store raises `compatible_from` to 3; plaintext is sealed only by an explicit
`SealHistory<T>`), and the guide's backup note (backups hold the wrapped keys).

## 6. Action pinning (D-13)

Every `uses:` names a full commit SHA with the tag as a comment (`actions/checkout@<sha> # v5.1.0`). Dependabot's
`github-actions` ecosystem updates SHA pins and their comments **[unverified]**. Only `actions/*` and `github/*` actions are
used: releases go through the preinstalled `gh` CLI, not a third-party action.

### 6.1 Dependabot's updates merge themselves (RL-12)

`dependabot-merge.yml` runs every 30 minutes and merges at most one Dependabot pull request: the oldest whose checks are all green, and
only while `ci.yml` is green on `main`'s head. It then starts `ci.yml` and `codeql.yml` on `main`, so each merge is proved before the
next. `eng/dependabot-merge.mjs` decides, and the run's summary says why a pull request was not taken.

| Merged without a person | Left to a person |
|---|---|
| NuGet minor and patch updates, with `build`, `integration` and `aot-smoke` green | majors, pre-releases |
| minor, patch and digest updates of the images in `eng/images/Dockerfile`, with the jobs that run them green as well | an image's major |
| | updates of actions: workflows hold the rights to publish, and `GITHUB_TOKEN` may not change them |
| | a pull request that is not exactly one commit signed as Dependabot's, or changes more than package manifests or that list |

* Dependabot looks every working day and proposes a release one day after it came out (`cooldown`; unset, it would be 3); security updates do not wait.
* A merge reaches nobody by itself: a release still needs the owner's tag, and runs the whole CI again.
* Each pull request was tested against `main` as it was then. Two that are green alone and red together turn `main` red, and nothing
  more is merged until a person has fixed it.
* `eng/images/Dockerfile` lists the images of the workflows (`eng/image.sh`) and of the integration tests (`ContainerImages`). Not in it:
  NATS 2.11, the older version the transport is tested against, and the sample's Zitadel.
* To stop it: Actions → Dependabot merge → Disable workflow. Started by hand, it is a dry run by default.
* **[unverified]** until its first merge: that `GITHUB_TOKEN` may merge and start the workflows here.

## 7. CodeQL (RL-7)

`codeql.yml`: C#, `build-mode: manual` (the repository's own `dotnet build`, so generators and SDK 11 are used as in CI), on
pushes to `main`, pull requests and weekly; `security-extended` queries. Results go to code scanning. Available only while the
repository is public, or with GitHub Code Security on a private one (RL-1) **[unverified]**.

Beside it, `security.yml` (weekly: advisories, secrets, workflows, the security tests, a probe of the running sample) and
`zap.yml` (nightly: OWASP ZAP against the sample): [migration/release.md](../migration/release.md) §25.

## 8. Meta-package (D-8, RL-4)

Generators already flow to a consumer through package dependencies: a consumer of `Tarol.Sagas` alone gets all seven generators
below it **[verified]**, although every dependency is packed with `exclude="Build,Analyzers"`. A meta-package is therefore a naming convenience. Decided (RL-4): `Tarol` references the 17 packages that are not a specific
implementation (no Npgsql store or read tables, no transports, no SignalR, no Zitadel); an app adds those itself.

## 9. Out of scope

* A public symbol server (the PDBs are embedded, RL-2).
* Package validation against the previous release (`PackageValidationBaselineVersion`): it needs the private feed's
  credentials in every build; the API files cover the same breaks at compile time.
* Signing packages (no certificate; the feed is private).
